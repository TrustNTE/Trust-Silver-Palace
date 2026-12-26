using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.AutoRedeemCode
{
    /// <summary>
    /// 实时触发轮询器。只负责发现“新兑奖码 / 切换账号”并调用共享 IRedemptionService；
    /// 不持有游戏输入、不实现第二套兑换流程。
    /// 触发判断在开始之前完成：仅在主界面空闲（非战斗、非剧情、无手动一键兑换执行）时才 OCR 读角色 UID（只认纯数字）→
    /// 这个 UID 还有没处理过的码才触发；有 pending 码时向仲裁器登记优先级，高于自动领取邮箱。
    /// </summary>
    public sealed class AutoRedeemTriggerService : IDisposable
    {
        private static readonly TimeSpan NormalInterval = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PendingRetryInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PriorityRetryInterval = TimeSpan.FromSeconds(3);
        private readonly IRedeemCodeService _feedService;
        private readonly IRedemptionService _redemption;
        private readonly IGameTaskArbiter _arbiter;
        private readonly AutomationService _automation;
        private readonly IConfigService _config;
        private readonly IGameUidService _uidService;
        private string _announcedVersion = string.Empty;
        private readonly ILogService _log;
        private readonly object _sync = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public event EventHandler? StatusChanged;
        public string StatusText { get; private set; } = "已关闭";
        public bool IsRunning { get; private set; }

        public AutoRedeemTriggerService(
            IRedeemCodeService feedService,
            IRedemptionService redemption,
            AutomationService automation,
            IConfigService config,
            IGameUidService uidService,
            ILogService log,
            IGameTaskArbiter arbiter)
        {
            _feedService = feedService;
            _redemption = redemption;
            _arbiter = arbiter;
            _automation = automation;
            _config = config;
            _uidService = uidService;
            _log = log;
        }

        public void Start()
        {
            lock (_sync)
            {
                if (IsRunning) return;
                _cts = new CancellationTokenSource();
                IsRunning = true;
                SetStatus("待命：每 5 分钟检查新兑奖码");
                _loopTask = Task.Run(() => LoopAsync(_cts.Token));
            }
        }

        public void Stop()
        {
            CancellationTokenSource? cts;
            lock (_sync)
            {
                if (!IsRunning) return;
                IsRunning = false;
                cts = _cts;
                _cts = null;
                _loopTask = null;
            }
            try { cts?.Cancel(); } catch { }
            cts?.Dispose();
            SetStatus("已关闭");
        }

        private async Task LoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan delay = NormalInterval;
                try
                {
                    var feed = await _feedService.GetLatestFeedAsync(token);
                    var codes = feed?.GetDistinctCodes();
                    if (feed == null || codes is not { Count: > 0 })
                    {
                        if (!token.IsCancellationRequested)
                        {
                            delay = PendingRetryInterval;
                            SetStatus("暂未获取到兑奖码，10 秒后重试");
                        }
                    }
                    else
                    {
                        bool feedChanged = !string.Equals(_config.Load().RedeemCodeVersion, feed.ContentVersion, StringComparison.Ordinal);
                        if (feedChanged && !string.Equals(_announcedVersion, feed.ContentVersion, StringComparison.Ordinal))
                        {
                            _announcedVersion = feed.ContentVersion;
                            _log.LogInfo($"[实时触发][自动兑换码] 发现新兑奖码（{codes.Count} 个）。");
                        }

                        if (!_automation.IsEngineRunning || _automation.CurrentHwnd == IntPtr.Zero)
                        {
                            delay = PendingRetryInterval;
                            SetStatus($"发现 {codes.Count} 个兑奖码，等待启动截图引擎");
                        }
                        else if (_arbiter.IsManualOverrideActive)
                        {
                            // 顶部一键兑换最高优先级：手动执行期间自动轮待命，不读 UID、不抢任务
                            delay = PendingRetryInterval;
                            SetStatus("顶部一键兑换执行中，自动兑换待命");
                        }
                        else if (!_arbiter.IsIdleForBackgroundMenu(out string idleReason))
                        {
                            // 门禁前移到 OCR 读 UID 之前：战斗/剧情/非主界面不读左下角数字，避免误识别 UID 误写切换账号并触发退本
                            delay = PendingRetryInterval;
                            SetStatus($"当前非空闲（{idleReason}），等主界面空闲后再检查兑奖码");
                        }
                        else
                        {
                            // 开始前判断：主界面空闲时读当前角色 UID（OCR 只认纯数字）→ 该 UID 还没处理过的码才兑换
                            string? uid = _uidService.TryReadCurrentUid();
                            if (string.IsNullOrEmpty(uid))
                            {
                                delay = PendingRetryInterval;
                                SetStatus("未识别到角色 UID（只认纯数字），10 秒后重试");
                            }
                            else
                            {
                                var config = _config.Load();
                                string lastUid = config.LastRedeemUid ?? string.Empty;
                                var record = config.RedeemAccounts.GetOrCreate(uid);
                                List<string> pending = codes.Where(code => !record.HasHandled(code)).ToList();
                                bool switchedUid = !string.IsNullOrEmpty(lastUid) && !string.Equals(lastUid, uid, StringComparison.Ordinal);

                                // 换号（UID 变化）触发
                                if (!string.Equals(lastUid, uid, StringComparison.Ordinal))
                                {
                                    _log.LogInfo(string.IsNullOrEmpty(lastUid)
                                        ? $"[实时触发][自动兑换码] 当前角色 UID：{uid}。"
                                        : $"[实时触发][自动兑换码] 检测到切换账号：{lastUid} → {uid}。");
                                    _config.Update(c => c.LastRedeemUid = uid);
                                }

                                if (pending.Count == 0)
                                {
                                    // 无待兑码：解除对自动邮箱的优先级压制，邮箱可在空闲时正常领取
                                    _arbiter.ClearAutoRedeemPending();
                                    if (!record.AllClaimed) MarkAllClaimed(uid);
                                    if (feedChanged) _config.Update(c => c.RedeemCodeVersion = feed.ContentVersion);
                                    SetStatus($"待命：角色 {uid} 已领取全部兑奖码（{codes.Count} 个）");
                                    _log.LogDebug($"[实时触发][自动兑换码] 角色 {uid} 无未兑换的码（已处理 {record.HandledCodes.Count}/{codes.Count}）。");
                                }
                                else
                                {
                                    string reason = switchedUid
                                        ? $"切换账号（{lastUid} → {uid}）"
                                        : record.HandledCodes.Count == 0
                                            ? $"角色 {uid} 首次兑换"
                                            : feedChanged
                                                ? $"发现新兑奖码（共 {codes.Count} 个，角色 {uid} 待兑换 {pending.Count} 个）"
                                                : $"角色 {uid} 还有 {pending.Count} 个未领取的兑奖码";

                                    // 有未兑码时优先压制邮箱抢空闲窗口；触发 INFO 由 RunAsync 在真正进入执行后输出，避免推迟期间刷屏
                                    _arbiter.NotifyAutoRedeemPending();
                                    SetStatus($"角色 {uid} 有 {pending.Count} 个未兑换兑奖码，等待空闲窗口优先执行");
                                    var result = await _redemption.RunAsync(codes, autoStartEngine: false,
                                        token: token, mode: RedemptionRunMode.AutoTrigger, autoTriggerReason: reason);
                                    if (result.Completed)
                                    {
                                        _arbiter.ClearAutoRedeemPending();
                                        _config.Update(c => c.RedeemCodeVersion = feed.ContentVersion);
                                        SetStatus($"本轮完成：成功 {result.Success}，无效 {result.Invalid}，重复 {result.Duplicate}，无资格 {result.NotEligible}，跳过 {result.Skipped}");
                                        _log.LogInfo("[实时触发][自动兑换码] 本轮全部完成，已记录兑奖码内容版本与角色领取记录。");
                                    }
                                    else if (result.Deferred)
                                    {
                                        // 仅被互斥/非空闲/高优先级推迟：3 秒后优先重试申请（下轮顶部仍先过空闲门禁），不视为流程失败
                                        SetStatus($"角色 {uid} 有 {pending.Count} 个未兑换兑奖码，等待空闲窗口优先执行");
                                        delay = PriorityRetryInterval;
                                    }
                                    else
                                    {
                                        delay = PendingRetryInterval;
                                        SetStatus("本轮未完成，10 秒后重试（不重复启动手动任务）");
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    delay = PendingRetryInterval;
                    _log.LogDebug($"[实时触发][自动兑换码] 本轮检查失败：{ex.Message}");
                    SetStatus("检查失败，10 秒后重试");
                }

                try { await Task.Delay(delay, token); }
                catch (OperationCanceledException) { break; }
            }
        }

        private void MarkAllClaimed(string uid)
        {
            _config.Update(config =>
            {
                var record = config.RedeemAccounts.GetOrCreate(uid);
                record.AllClaimed = true;
                record.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            });
        }

        private void SetStatus(string text)
        {
            StatusText = text;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose() => Stop();
    }
}
