using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models.Dps;
using TrustSP.Services.AutoMail;
using TrustSP.Services.Dps.Local;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Net;
using TrustSP.Services.Position.Silver;

namespace TrustSP.Services.Dps.Silver
{
    /// <summary>
    /// 白银之城 DPS 引擎（实现 <see cref="IDpsCoreService"/>，用于替换 NTE 版 DpsLocalEngineV2 的注册）。
    ///
    /// 数据链路：SilverNetKeySource（只读内存取 32B 会话密钥）
    ///   → SilverNetCaptureHub（SharpPcap 抓 TCP/UDP → 流重组 → AES-256-GCM 解密 → CSMsgPkg）
    ///   → SilverDpsEngine（cmd 23800 CS_BATTLE_LOG_REPORT → 按角色/技能聚合）
    ///   → 本类映射成既有的 <see cref="DpsBattleSummaryDto"/> 推给 UI（DpsDashboardViewModel 等原样复用）。
    ///
    /// 为什么必须换实现：旧引擎（DpsLocalEngineV2）解的是 NTE 的 UDP 位域明文协议，白银之城战斗日志
    /// 走 TCP + AES-256-GCM（protobuf 明文），所以 2026-12-20 00:44 的日志一直是“字段=0 请求=0 结算=0”。
    /// 这里只在抓包线程做解码与聚合，事件推送节奏沿用旧引擎的 250ms–1s 级别（每收到新段即推一次）。
    /// </summary>
    public sealed class DpsSilverEngine : IDpsCoreService, IDisposable
    {
        private const string LocalCoreVersion = "silver-battlelog-v1";

        private readonly ILogService _log;
        // 只复用 DpsCaptureSource.Detect()：网卡枚举 + 游戏进程探测 + 推荐网卡，与设置页的检测结果口径一致
        private readonly DpsCaptureSource _probe;

        private readonly object _gate = new();
        private SilverNetService? _net;
        private SilverDpsEngine? _dps;
        private System.Threading.Timer? _idleTimer;
        private bool _captureRunning;
        private bool _disposed;

        private long _messagesSeen;
        private long _reportsSeen;
        private long _lastSessionDecrypted;
        private DateTimeOffset _lastIdleLog = DateTimeOffset.MinValue;
        private DateTimeOffset _lastStatLog = DateTimeOffset.MinValue;
        // 2026-12-20 18:20：排障“UI 没数据但解密正常”——只有总消息数看不出解出来的到底是哪些 cmd
        // （18:17–18:19 解密了 44 条消息却只有 1 条 23800，且是空的结束段）。按 cmd 计数写进 10 秒 TRACE 心跳，
        // 一眼能区分“23800 根本没发 / 23800 解不开被丢 / 全是心跳类其他消息”。
        private readonly Dictionary<uint, int> _cmdCounts = new();
        private readonly object _cmdLock = new();

        // 定位（UDP 30005 → cmd 20002 CS_LocationSync）与 DPS 无关，逻辑独立在 Services\Position\Silver\SilverLocationTracker.cs；
        // 它由 DI 注入单例（定位地图窗口也订阅同一个实例），这里只在抓包启停时 Attach/Detach，不碰定位内部逻辑。
        private readonly SilverLocationTracker _location;
        // 邮件状态跟踪器（20601/20605）也是共享单例：AutoMailService 订阅同一实例决定要不要进邮箱，
        // 这里只在抓包启停时 Attach/Detach，避免邮件自动化自己另起一套抓包/解码链路。
        private readonly SilverMailTracker _mail;

        public bool IsCoreRunning => !_disposed;
        public bool IsCaptureRunning => _captureRunning;
        public string CoreVersion => LocalCoreVersion;

        public event Action<DpsBattleSummaryDto>? BattleSummaryReceived;
        public event Action<DpsCaptureStatusDto>? CaptureStatusReceived;
        public event Action<bool>? CoreStateChanged;
        public event Action<string, string>? DiagnosticReceived;
        /// <summary>阵亡事件（旧 NTE 引擎的阵亡包解析不适用于白银之城；此事件当前不触发，保留接口兼容）。</summary>
        public event Action<DpsCharacterDeathDto>? CharacterDeathDetected;

        public DpsSilverEngine(ILogService log, SilverLocationTracker location, SilverMailTracker mail)
        {
            _log = log;
            _location = location;
            _mail = mail;
            _probe = new DpsCaptureSource(log);
        }

        public Task<DpsCaptureDetectResult> DetectAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = _probe.Detect();
            _log.LogTrace($"[DPS 检测] 游戏={result.GameProcessDetected}，网卡={result.Devices.Count}，推荐={result.RecommendedDevice ?? "(无)"}");
            return Task.FromResult(result);
        }

        public async Task StartCaptureAsync(string? deviceName, CancellationToken cancellationToken)
        {
            if (_captureRunning) return;
            cancellationToken.ThrowIfCancellationRequested();

            ResetState();

            var net = new SilverNetService();
            var dps = net.Dps;
            // 定位/邮件跟踪器是共享单例（定位地图、自动领取邮件各自订阅同一个实例），这里只挂到本次抓包会话上
            _location.Attach(net);
            _mail.Attach(net);
            dps.Updated += OnDpsUpdated;
            net.MessageDecoded += OnMessageDecoded;
            net.Notice += OnNetNotice;

            try
            {
                net.Start(deviceName, "tcp or udp");
            }
            catch (Exception ex)
            {
                // 绑网卡失败（没装 Npcap/网卡名不对）直接把异常抛给调用方，由设置页提示
                _log.LogWarning($"[DPS-SILVER] 抓包启动失败：{ex.Message}");
                _location.Detach();
                _mail.Detach();
                net.Dispose();
                throw;
            }

            lock (_gate)
            {
                _net = net;
                _dps = dps;
            }
            _captureRunning = true;
            _idleTimer = new System.Threading.Timer(_ => TickIdle(), null, 10_000, 10_000);
            RaiseCoreStateChanged(true);
            RaiseCaptureStatus("running", "silver/tcp+aes-gcm/cmd23800");
            _log.LogTrace("[DPS-SILVER] 抓包已启动：白银之城 TCP 解密模式（AES-256-GCM → CS_BATTLE_LOG_REPORT 23800）");
            await Task.CompletedTask;
        }

        public async Task StopCaptureAsync(CancellationToken cancellationToken)
        {
            if (!_captureRunning) return;
            _captureRunning = false;
            try { _idleTimer?.Dispose(); } catch { }
            _idleTimer = null;

            SilverNetService? net;
            SilverDpsEngine? dps;
            lock (_gate) { net = _net; dps = _dps; _net = null; _dps = null; }
            _location.Detach();
            _mail.Detach();
            if (dps != null) dps.Updated -= OnDpsUpdated;
            if (net != null)
            {
                net.MessageDecoded -= OnMessageDecoded;
                net.Notice -= OnNetNotice;
                try { net.Dispose(); }
                catch (Exception ex) { _log.LogWarning($"[DPS-SILVER] 停止抓包异常：{ex.Message}"); }
            }

            RaiseCoreStateChanged(false);
            RaiseCaptureStatus("stopped", "silver/tcp+aes-gcm/cmd23800");
            _log.LogTrace($"[DPS-SILVER] 抓包已停止：消息={Interlocked.Read(ref _messagesSeen)}，23800段={Interlocked.Read(ref _reportsSeen)}");
            await Task.CompletedTask;
        }

        public async Task ResetBattleAsync(CancellationToken cancellationToken)
        {
            SilverDpsEngine? dps;
            lock (_gate) dps = _dps;
            dps?.Reset();
            Interlocked.Exchange(ref _reportsSeen, 0);
            _log.LogTrace("[DPS-SILVER] 战斗数据已重置。");
            await Task.CompletedTask;
        }

        /// <summary>时间轴/分页曲线：白银之城当前版本 UI 未使用（Dashboard/详情页只订阅摘要事件），返回空。</summary>
        public Task<DpsBattleTimelineDto?> GetTimelineAsync(CancellationToken cancellationToken)
            => Task.FromResult<DpsBattleTimelineDto?>(null);

        public Task<DpsBattleAxisPageDto?> GetAxisPageAsync(string? cursor, int limit, CancellationToken cancellationToken)
            => Task.FromResult<DpsBattleAxisPageDto?>(null);

        public async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_captureRunning) await StopCaptureAsync(cancellationToken);
            try { _probe.Dispose(); } catch { }
            _disposed = true;
            RaiseCoreStateChanged(false);
            await Task.CompletedTask;
        }

        private void ResetState()
        {
            Interlocked.Exchange(ref _messagesSeen, 0);
            Interlocked.Exchange(ref _reportsSeen, 0);
            Interlocked.Exchange(ref _lastSessionDecrypted, 0);
            lock (_cmdLock) _cmdCounts.Clear();
            _lastIdleLog = DateTimeOffset.MinValue;
            _lastStatLog = DateTimeOffset.MinValue;
        }

        private void OnMessageDecoded(SilverNetMessage msg)
        {
            Interlocked.Increment(ref _messagesSeen);
            lock (_cmdLock) _cmdCounts[msg.Cmd] = _cmdCounts.TryGetValue(msg.Cmd, out int c) ? c + 1 : 1;
            if (msg.Cmd == SilverCmd.CsBattleLogReport)
                Interlocked.Increment(ref _reportsSeen);
        }

        /// <summary>cmd 直方图摘要（Top 8，按次数降序）：TRACE 心跳里附带的排障字段。</summary>
        private string DescribeCmds()
        {
            lock (_cmdLock)
            {
                if (_cmdCounts.Count == 0) return "无";
                return string.Join(" ", _cmdCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(8)
                    .Select(kv => $"{kv.Key}×{kv.Value}")) + $" (共{_cmdCounts.Count}种)";
            }
        }

        /// <summary>把 Hub 的会话诊断（密钥失效/重建解码会话）透传到 TRACE 日志；否则重协商过程在日志里完全不可见。</summary>
        private void OnNetNotice(string note) => _log.LogTrace($"[DPS-SILVER] {note}");

        /// <summary>
        /// 收到新的战斗日志段（250ms 级别）→ 把 SilverDpsSnapshot 映射成旧 UI 通用的 DpsBattleSummaryDto。
        /// 字段语义对齐旧引擎：Characters=玩家角色输出（按伤害降序）、TotalDamageTaken=敌方对我方伤害、
        /// Skills=按角色+技能展开（详情页按 CharId 过滤）。
        /// </summary>
        private void OnDpsUpdated(SilverDpsSnapshot s)
        {
            try
            {
                var dto = BuildSummaryDto(s);
                BattleSummaryReceived?.Invoke(dto);

                var now = DateTimeOffset.UtcNow;
                if (now - _lastStatLog < TimeSpan.FromSeconds(1)) return;
                _lastStatLog = now;

                var parts = s.Players.Select(p => $"{p.CharacterId} {p.Name}={p.Damage:N0}({p.Hits}击)");
                _log.LogTrace($"[DPS-SILVER 统计] 段={s.SegmentCount} 时长={s.DurationSeconds:F1}s " +
                             $"输出={s.TotalPlayerDamage:N0} 承受={s.TotalEnemyDamage:N0} " +
                             $"结束={s.BattleEnded} | {string.Join(" | ", parts)}");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[DPS-SILVER] 摘要推送异常：{ex.Message}");
            }
        }

        private static DpsBattleSummaryDto BuildSummaryDto(SilverDpsSnapshot s)
        {
            double dur = s.DurationSeconds;
            double total = s.TotalPlayerDamage;
            ulong outgoingHits = 0, incomingHits = 0;
            foreach (var p in s.Players) outgoingHits += (ulong)p.Hits;
            foreach (var e in s.Enemies) incomingHits += (ulong)e.Hits;

            var dto = new DpsBattleSummaryDto
            {
                DurationSeconds = dur,
                DpsTimeMode = "encounter",
                TotalDamage = total,
                TotalDps = dur > 0 ? total / dur : 0,
                TotalDamageTaken = s.TotalEnemyDamage,
                TotalHits = outgoingHits,
                Quality = new DpsBattleSummaryDto.QualityInfo
                {
                    Source = "silver-battle-log",
                    PacketCount = (ulong)s.SegmentCount,
                    PacketsWithHits = (ulong)s.SegmentCount,
                    HitCount = outgoingHits + incomingHits,
                    OutgoingHits = outgoingHits,
                    OutgoingDamage = total,
                    IncomingHits = incomingHits,
                    IncomingDamage = s.TotalEnemyDamage,
                },
            };

            foreach (var p in s.Players)
            {
                dto.Characters.Add(new DpsBattleSummaryDto.CharacterInfo
                {
                    CharId = (uint)p.CharacterId,
                    Name = p.Name,
                    Hits = (ulong)p.Hits,
                    Damage = p.Damage,
                    Dps = dur > 0 ? p.Damage / dur : 0,
                    DamageSharePercent = p.Share * 100.0,
                });

                foreach (var sk in p.Skills)
                {
                    dto.Skills.Add(new DpsBattleSummaryDto.SkillInfo
                    {
                        CharId = (uint)p.CharacterId,
                        CharName = p.Name,
                        Name = sk.Name,
                        Category = "",
                        Hits = (ulong)sk.Hits,
                        Damage = sk.Damage,
                        DamageSharePercent = total > 0 ? sk.Damage * 100.0 / total : 0,
                    });
                }
            }
            return dto;
        }

        /// <summary>抓包诊断节拍（每 10 秒一行 TRACE）：区分“抓包没数据 / 没读到密钥 / 还没进战斗（23800 未出现）”。
        /// 2026-12-20 18:05：原来 _reportsSeen&gt;0 就直接 return，收到第一段后若密钥失效解密断流，日志会完全静默
        /// （17:54:49 段=1 之后再无任何待命行，看不出解密帧早已停止增长）。现在无数据叫“待命”、有数据叫“运行”，
        /// 两种状态都持续输出，解密帧改用跨会话累计值，会话重建后计数不会回退。</summary>
        private void TickIdle()
        {
            try
            {
                if (!_captureRunning) return;
                var now = DateTimeOffset.UtcNow;
                if (now - _lastIdleLog < TimeSpan.FromSeconds(10)) return;
                _lastIdleLog = now;

                SilverNetService? net;
                lock (_gate) net = _net;
                if (net == null) return;

                var hub = net.Hub;
                long decrypted = hub.DecryptedFramesTotal;
                Interlocked.Exchange(ref _lastSessionDecrypted, decrypted);
                long reports = Interlocked.Read(ref _reportsSeen);
                // 密钥状态细分：之前只打“未取得”，分不清是没权限、没扫完还是扫了没命中；现在逐一写明原因与耗时
                var ks = net.KeySource;
                string keyState;
                if (hub.CurrentSession != null)
                    keyState = ks.LastState != null ? $"已取得(会话已建@0x{ks.LastState.Address:x})" : "已取得(会话已建)";
                else if (ks.LastState != null) keyState = $"已取得@{ks.LastState.Address:x}(等下一批TCP段建会话)";
                else if (ks.LastAttachError != null) keyState = $"未绑定：{ks.LastAttachError}";
                else if (ks.IsScanning)
                {
                    double sec = ks.ScanStartedAtUtc is { } st ? (DateTimeOffset.UtcNow - st).TotalSeconds : 0;
                    keyState = $"全内存扫描中({sec:F0}s，命中后自动建会话)";
                }
                else if (ks.LastScanDiagnostics != null)
                    keyState = $"扫描完成但未命中({ks.LastScanDiagnostics}，耗时{ks.LastScanElapsedMs / 1000.0:F0}s)";
                else keyState = "未开始(等待TCP段触发扫描)";

                string tag = reports > 0 ? "运行" : "待命";
                long resyncDropped = hub.CurrentSession?.ResyncDroppedBytes ?? 0;
                _log.LogTrace($"[DPS-SILVER {tag}] TCP段={hub.TcpSegmentCount}(游戏流={hub.GameTcpSegmentCount}) " +
                              $"解密帧={decrypted} 业务消息={Interlocked.Read(ref _messagesSeen)} 23800段={reports} resync丢={resyncDropped} " +
                              $"密钥={keyState} cmds=[{DescribeCmds()}]");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[DPS-SILVER] 待命诊断异常：{ex.Message}");
            }
        }

        private void RaiseCoreStateChanged(bool running)
        {
            try { CoreStateChanged?.Invoke(running); }
            catch (Exception ex) { _log.LogDebug($"[DPS-SILVER] 状态事件异常：{ex.Message}"); }
        }

        private void RaiseCaptureStatus(string status, string profile)
        {
            try
            {
                CaptureStatusReceived?.Invoke(new DpsCaptureStatusDto
                {
                    Sequence = (ulong)Interlocked.Read(ref _messagesSeen),
                    OperationId = "silver-v1",
                    Status = status,
                    Profile = profile,
                });
            }
            catch (Exception ex) { _log.LogDebug($"[DPS-SILVER] 状态事件异常：{ex.Message}"); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            try { ShutdownAsync(new CancellationTokenSource(5000).Token).GetAwaiter().GetResult(); }
            catch { }
            _disposed = true;
        }
    }
}