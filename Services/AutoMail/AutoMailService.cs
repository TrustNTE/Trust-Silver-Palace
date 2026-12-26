using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers;
using TrustSP.Helpers.Imaging;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;
using TrustSP.Services.MainUi;

namespace TrustSP.Services.AutoMail
{
    /// <summary>
    /// 自动领取邮件（事件触发）：由抓包链路解出的邮件状态（<see cref="SilverMailTracker"/>）驱动，
    /// 只有 20601/20605 表明存在「有附件、未领取、未过期」的邮件时才进入流程：
    /// 确认主界面 → 按 ESC 打开菜单 → 点击邮箱 → 邮件面板状态机处理「已获得 / 继续」「全部领取」→
    /// 出现「已领取」后确认「返回主页」→ 回到主界面。
    /// 程序启动或没有可领邮件时只保持待命，不再按固定定时器空按 ESC 打开菜单。
    ///
    /// 资源：Assets\Auto\AutoMail\*.bmp（ROI 为 1080P 逻辑坐标，每张模板独立文件）。
    /// 帧来源：AutomationService.GetLatestFrame()（主循环已归一化为 1920x1080，ROI 可直接使用）。
    /// 点击/按键：统一走 IInputRouter，跟随启动页选择的键鼠驱动；取帧与操作前统一过 GameForegroundGate。
    /// 日志：INFO = 点击邮箱 / 点击全部领取 / 点击继续 / 没有邮件可以领了准备返回主页 / 返回主页；
    ///      DEBUG = 等待邮件信号、每张模板「找到了（分数）中心」或「没有找到（最高 分数）」，由 ProbeLogThrottle 限流防刷屏。
    /// </summary>
    public sealed class AutoMailService : IDisposable
    {
        /// <summary>模板匹配阈值（与 AutoStory / 图集模板服务同一基准）。</summary>
        public const double MatchThreshold = 0.8;

        // ── 轮询与节奏 ──
        private const int IdlePollMs = 1_000;            // 等待引擎/邮件状态更新的检查间隔（无信号时纯内存判断，不按键）
        private const int FailureBackoffMs = 60_000;     // 进入流程后中途失败 / 超时的退避，避免反复抢鼠标
        private const int DeferredDelayMs = 3_000;       // 未拿到空闲许可或被高优先级抢占时的重试间隔：不算流程失败，不退避 60 秒
        private const int LeaseSettleDelayMs = 400;      // 拿到菜单许可后先静默半拍再按 ESC，等在途剧情点击落地
        private const int DeferLogMinIntervalMs = 15_000;// 让路 DEBUG 日志限流，避免非空闲期间每 3 秒刷日志
        private const int EscOpenDelayMs = 900;          // 按 ESC 后等菜单展开
        private const int StepDelayMs = 800;             // 每次点击后等界面响应 / 过渡
        private const int StepPollMs = 350;              // 步骤内等模板出现的轮询间隔
        private const int StepPollAttempts = 5;          // 步骤内最多等几次（约 1.75 秒）
        private const int PanelLoopMax = 16;             // 邮件面板状态机最多跑几拍
        private const int PanelLoopDelayMs = 600;        // 面板状态机空拍等待
        private const int PanelReclickDelayMs = 1800;    // 同一按钮未消失时的再次点击间隔（防界面卡住狂点）

        // ── DEBUG 逐模板日志限流 ──
        private const int FoundLogMinIntervalMs = 2000;
        private const int MissLogMinIntervalMs = 8000;

        // 邮件巡查的返回主界面策略：最多 2 步（邮件面板返回主页 → ESC 菜单/主界面收尾），
        // 不点退出战斗类模板（避免替玩家退本），不触发重启游戏，失败只写 DEBUG 不刷 ERROR
        private static readonly MainUiEnsureOptions MainUiOptions = new()
        {
            MaxReturnSteps = 2,
            IncludeBattleExit = false,
            AllowRestartOnFailure = false,
            QuietFailure = true,
        };

        private sealed record MailTemplate(string Name, string FileName, Rect Roi)
        {
            /// <summary>模板灰度图；文件缺失或读取失败时为 null（跳过匹配）。</summary>
            public Mat? Template { get; set; }
        }

        private readonly record struct ProbeResult(bool Matched, double Score, int CenterX, int CenterY);

        // 模板与 ROI（1080P 逻辑坐标）：名称与文件名主干保持一致，DEBUG 日志与 ROI.txt 一一对应
        private readonly MailTemplate _mailA = new("btu_Mail", "btu_Mail.bmp", new Rect(1382, 287, 75, 67));
        private readonly MailTemplate _mailB = new("btu_Mail_Two", "btu_Mail_Two.bmp", new Rect(1382, 287, 75, 67));
        private readonly MailTemplate _allClaim = new("btu_AllClaim", "btu_AllClaim.bmp", new Rect(307, 956, 134, 57));
        private readonly MailTemplate _alreadyObtained = new("Btu_AlreadyObtained", "Btu_AlreadyObtained.bmp", new Rect(895, 200, 130, 68));
        private readonly MailTemplate _alreadyClaimed = new("btu_AlreadyClaimed", "btu_AlreadyClaimed.bmp", new Rect(307, 956, 134, 57));
        private readonly MailTemplate _homePage = new("btu_HomePage", "btu_HomePage.bmp", new Rect(1739, 27, 61, 62));
        private readonly MailTemplate[] _all;

        private readonly AutomationService _automation;
        private readonly IInputRouter _router;
        private readonly ILogService _log;
        private readonly GameForegroundGate _gate;
        private readonly IMainUiService _mainUi;
        private readonly SilverMailTracker _mailTracker;
        private readonly IGameTaskArbiter _arbiter;
        private readonly ProbeLogThrottle _probeLog = new();
        private long _lastDeferLogMs;

        // 已处理过的邮件状态版本：一轮完整跑完后记下开始时的版本，
        // 这样即使 20605 没被捕获到、抓包状态仍显示可领，也不会反复 ESC 进邮箱；
        // 新邮件到来会带来新版本，下一轮自动继续处理。
        private long _handledMailVersion = -1;

        private readonly object _lifeLock = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;
        // 当前这一轮的取消源：它与监听令牌 _cts 联动，同时会被 AbortCurrentRound（引擎停止清场钩子）单独取消。
        // 这样引擎停掉时只掐断正在执行的一轮，监听循环本身保留，引擎重新启动后能自动恢复巡查。
        private CancellationTokenSource? _roundCts;

        public bool IsRunning => _cts is { IsCancellationRequested: false };

        public AutoMailService(AutomationService automation, IInputRouter router, ILogService log,
            GameForegroundGate gate, IMainUiService mainUi, SilverMailTracker mailTracker, IGameTaskArbiter arbiter)
        {
            _automation = automation;
            _router = router;
            _log = log;
            _gate = gate;
            _mainUi = mainUi;
            _mailTracker = mailTracker;
            _arbiter = arbiter;
            _all = new[] { _mailA, _mailB, _allClaim, _alreadyObtained, _alreadyClaimed, _homePage };
            LoadTemplates();
        }

        private void LoadTemplates()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Auto", "AutoMail");
            int ok = 0;
            foreach (var t in _all)
            {
                string path = Path.Combine(dir, t.FileName);
                if (!File.Exists(path))
                {
                    _log.LogError($"[自动领取邮件] 模板文件不存在：{path}");
                    continue;
                }

                var mat = Cv2.ImRead(path, ImreadModes.Grayscale);
                if (mat.Empty())
                {
                    mat.Dispose();
                    _log.LogError($"[自动领取邮件] 模板读取失败：{path}");
                    continue;
                }

                t.Template = mat;
                ok++;
            }
            _log.LogInfo($"[自动领取邮件] 模板加载完成：{ok}/{_all.Length}");
        }

        /// <summary>开启自动领取邮件监听（幂等）。只有抓包同步到可领邮件后才会真正进入邮箱流程。</summary>
        public void Start()
        {
            lock (_lifeLock)
            {
                if (_cts is { IsCancellationRequested: false }) return;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _loopTask = Task.Run(() => LoopAsync(token));
            }
            _log.LogInfo(_automation.IsEngineRunning
                ? "[自动领取邮件] 已开启（由抓包邮件状态触发）"
                : "[自动领取邮件] 已开启（启动截图引擎并收到可领邮件后生效）");
        }

        /// <summary>关闭自动领取邮件监听（幂等）。</summary>
        public void Stop()
        {
            bool wasRunning;
            lock (_lifeLock)
            {
                wasRunning = _cts != null;
                if (_cts != null)
                {
                    try { _cts.Cancel(); } catch { }
                    _cts.Dispose();
                    _cts = null;
                    _loopTask = null;
                }
            }
            if (wasRunning) _log.LogInfo("[自动领取邮件] 已关闭");
        }

        /// <summary>
        /// 立即中止当前正在执行的这一轮，由截图引擎的停止清场钩子调用。
        /// 为什么需要单独开一个轮次令牌：原来只在 LoopAsync 每轮开头检查 IsEngineRunning，
        /// 一轮里有多段等待（ESC 菜单展开、界面轮询、邮件面板状态机，最长可持续十几秒），
        /// 引擎停掉后这一轮仍会继续按 ESC、点邮箱、点领取，直到本轮自然结束才会发现引擎停了。
        /// 现在取消 _roundCts 后：所有 Task.Delay / 前台闸门 / 主界面返回立即抛出 OperationCanceledException，
        /// 每个输入动作发出前还会再查一次 IsEngineRunning，保证引擎一停就不再有任何按键或点击发出。
        /// 只取消当前轮、不关闭监听：引擎重新启动后自动恢复定时巡查。
        /// </summary>
        public void AbortCurrentRound()
        {
            CancellationTokenSource? round;
            lock (_lifeLock)
            {
                round = _roundCts;
            }
            if (round == null) return;

            try { round.Cancel(); } catch { }
            _log.LogInfo("[自动领取邮件] 截图引擎已停止，当前一轮执行已立即中止");
        }

        private async Task LoopAsync(CancellationToken token)
        {
            bool waitEngineLogged = false;
            bool waitMailLogged = false;
            while (!token.IsCancellationRequested)
            {
                int delayMs = IdlePollMs;
                CancellationTokenSource? roundCts = null;
                try
                {
                    if (!_automation.IsEngineRunning || _automation.CurrentHwnd == IntPtr.Zero)
                    {
                        waitMailLogged = false;
                        if (!waitEngineLogged)
                        {
                            _log.LogDebug("[自动领取邮件] 等待截图引擎启动…");
                            waitEngineLogged = true;
                        }
                        delayMs = IdlePollMs;
                    }
                    else
                    {
                        waitEngineLogged = false;
                        // 先看抓包邮件状态：没同步到列表或没有可领邮件时只等待，不按 ESC、不点邮箱。
                        long mailVersion = _mailTracker.Version;
                        bool hasClaimable = _mailTracker.HasClaimableMail;
                        if (!hasClaimable || mailVersion == _handledMailVersion)
                        {
                            if (!waitMailLogged)
                            {
                                _log.LogDebug(_mailTracker.HasSnapshot
                                    ? "[自动领取邮件] 当前没有可领取邮件，等待下一次邮件状态更新…"
                                    : "[自动领取邮件] 等待抓包同步邮件列表…");
                                waitMailLogged = true;
                            }
                            delayMs = IdlePollMs;
                        }
                        else
                        {
                            waitMailLogged = false;
                            // 邮箱只在主界面空闲时执行，且优先级低于自动兑换码：拿不到许可只推迟，不消费邮件版本、不退避 60 秒
                            IGameMenuLease? lease = _arbiter.TryAcquireMenuLease(GameMenuOwner.Mail);
                            if (lease == null)
                            {
                                long nowMs = Environment.TickCount64;
                                if (nowMs - _lastDeferLogMs >= DeferLogMinIntervalMs)
                                {
                                    _lastDeferLogMs = nowMs;
                                    _log.LogDebug("[自动领取邮件] 当前非空闲或需让路高优先级任务（手动一键兑换 / 自动兑换码），保留邮件待领状态稍后重试");
                                }
                                delayMs = DeferredDelayMs;
                            }
                            else
                            {
                                using (lease)
                                {
                                    // 每一轮用独立令牌：监听令牌（关闭开关/退出）与菜单许可令牌（手动抢占/剧情打断）共同控制本轮生死
                                    roundCts = CancellationTokenSource.CreateLinkedTokenSource(token, lease.Token);
                                    lock (_lifeLock) { _roundCts = roundCts; }
                                    // 检查引擎状态与登记轮次令牌之间引擎可能刚好停掉，
                                    // 此时 AbortCurrentRound 看不到 _roundCts，所以登记后必须再补查一次
                                    if (token.IsCancellationRequested || !_automation.IsEngineRunning)
                                    {
                                        roundCts.Cancel();
                                        delayMs = IdlePollMs;
                                    }
                                    else
                                    {
                                        try
                                        {
                                            // 许可已生效，剧情与战斗已让路；先静默半拍再按 ESC，避开在途剧情点击
                                            await Task.Delay(LeaseSettleDelayMs, roundCts.Token);
                                            bool completed = await RunRoundAsync(roundCts.Token);
                                            if (completed)
                                            {
                                                // 只消费本轮开始时的版本：期间若来了新邮件，抓包状态会给出新版本，下一轮继续处理；
                                                // 若 20605 没被捕获、旧版本仍显示可领，则因版本已消费不会反复 ESC 进邮箱。
                                                _handledMailVersion = mailVersion;
                                                delayMs = IdlePollMs;
                                            }
                                            else
                                            {
                                                delayMs = FailureBackoffMs;
                                            }
                                        }
                                        catch (OperationCanceledException)
                                        {
                                            // 监听令牌取消交给外层退出循环；仅许可令牌取消说明被手动兑换或剧情抢占：立即停手，绝不补按 ESC 自救
                                            if (token.IsCancellationRequested) throw;
                                            _log.LogInfo("[自动领取邮件] 本轮被更高优先级任务或剧情画面中断，已停手让出画面，邮件留待下次空闲再领");
                                            delayMs = DeferredDelayMs;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // 监听令牌取消 = 用户关闭自动领取邮件或程序退出 → 退出循环；
                    // 仅轮次令牌取消（引擎停止）→ 回到等待态，等引擎重启后继续等待邮件信号
                    if (token.IsCancellationRequested) break;
                    delayMs = IdlePollMs;
                }
                catch (Exception ex)
                {
                    _log.LogError($"[自动领取邮件] 循环异常：{ex.Message}");
                    delayMs = FailureBackoffMs;
                }
                finally
                {
                    if (roundCts != null)
                    {
                        lock (_lifeLock)
                        {
                            if (ReferenceEquals(_roundCts, roundCts)) _roundCts = null;
                        }
                        roundCts.Dispose();
                    }
                }

                try { await Task.Delay(delayMs, token); }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>
        /// 每个等待点与输入动作前的统一入口：轮次被取消或引擎已停止时立刻抛 OperationCanceledException。
        /// 光靠取消 Task.Delay 还不够——等待结束到真正调用路由发键/点击之间仍有极短窗口，
        /// 在发动作前再查一次 IsEngineRunning，确保引擎停掉后连最后一下也不会发出去。
        /// </summary>
        private void EnsureEngineRunning(CancellationToken token)
        {
            if (token.IsCancellationRequested || !_automation.IsEngineRunning)
                throw new OperationCanceledException(token);
        }

        /// <summary>一整轮（仅在抓包识别到可领邮件时调用）：确认主界面 → ESC 开菜单 → 点邮箱 → 邮件面板状态机。</summary>
        private async Task<bool> RunRoundAsync(CancellationToken token)
        {
            // 抓包邮件状态可能在调度到本轮之间被 20605/新的 20601 更新，进门再确认一次，避免白按 ESC。
            if (!_mailTracker.HasClaimableMail)
            {
                _log.LogDebug("[自动领取邮件] 邮件状态已变化，本轮取消");
                return true;
            }

            // ① 优先判断主界面：已在主界面由封装输出 INFO「已在主界面」；不在则按返回模板逐级退回
            var ensure = await _mainUi.EnsureMainUiAsync(token, MainUiOptions);
            if (!ensure.Success)
            {
                _log.LogDebug("[自动领取邮件] 当前不在主界面，本轮跳过");
                return false;
            }
            EnsureEngineRunning(token);

            // ② 按 ESC 打开主菜单
            await PressEscAsync("打开 ESC 菜单", token);
            await Task.Delay(EscOpenDelayMs, token);
            EnsureEngineRunning(token);

            // ③ ESC 菜单里找邮箱按钮：btu_Mail / btu_Mail_Two 任一命中即可
            if (!await WaitAndClickAsync(token, "点击邮箱", _mailA, _mailB))
            {
                _log.LogDebug("[自动领取邮件] 没有找到邮箱按钮，关闭菜单后本轮结束");
                await PressEscAsync("关闭 ESC 菜单", token);
                await Task.Delay(StepDelayMs, token);
                return false;
            }
            await Task.Delay(StepDelayMs, token);

            // ④ 直接进入邮件面板状态机：已获得/继续 → 全部领取 → 已领取 + 返回主页
            // 不再等相机图标出现：相机模板容易匹配失败把已打开的邮件界面误判成“没打开”，
            // 面板按钮本身就能说明界面状态，没打开时状态机会在超时后安全返回。
            return await ClaimLoopAsync(token);
        }

        /// <summary>轮询最多 StepPollAttempts 次，命中任一模板即点击其中心；成功点击返回 true。</summary>
        private async Task<bool> WaitAndClickAsync(CancellationToken token, string infoText, params MailTemplate[] templates)
        {
            _probeLog.Reset();
            for (int attempt = 0; attempt < StepPollAttempts; attempt++)
            {
                EnsureEngineRunning(token);
                await _gate.WaitAsync(token);
                using var frame = _automation.GetLatestFrame();
                if (frame != null && !frame.Empty())
                {
                    MailTemplate? hitTpl = null;
                    ProbeResult hit = default;
                    foreach (var t in templates)
                    {
                        var p = Probe(frame, t);
                        LogProbe(t, p);
                        if (hitTpl == null && p.Matched)
                        {
                            hitTpl = t;
                            hit = p;
                        }
                    }

                    if (hitTpl != null)
                    {
                        if (await ClickProbeAsync(hitTpl, hit, infoText, token)) return true;
                        await Task.Delay(150, token);
                        continue;
                    }
                }

                await Task.Delay(StepPollMs, token);
            }
            return false;
        }

        /// <summary>邮件面板状态机：返回 true = 已点击「返回主页」（并已确认主界面）。</summary>
        private async Task<bool> ClaimLoopAsync(CancellationToken token)
        {
            _probeLog.Reset();
            string? lastClickName = null;
            DateTime lastClickUtc = DateTime.MinValue;

            // 同一个按钮 1.8 秒内只点一次：界面卡住/背包满失败时不会连续狂点
            async Task<bool> ClickOnceAsync(MailTemplate tpl, ProbeResult hit, string infoText)
            {
                DateTime now = DateTime.UtcNow;
                if (lastClickName == tpl.Name && (now - lastClickUtc).TotalMilliseconds < PanelReclickDelayMs)
                    return false;

                bool ok = await ClickProbeAsync(tpl, hit, infoText, token);
                if (ok)
                {
                    lastClickName = tpl.Name;
                    lastClickUtc = DateTime.UtcNow;
                }
                return ok;
            }

            for (int i = 0; i < PanelLoopMax; i++)
            {
                EnsureEngineRunning(token);
                await _gate.WaitAsync(token);

                using var frame = _automation.GetLatestFrame();
                if (frame == null || frame.Empty())
                {
                    await Task.Delay(PanelLoopDelayMs, token);
                    continue;
                }

                var obtained = Probe(frame, _alreadyObtained);
                var allClaim = Probe(frame, _allClaim);
                var claimed = Probe(frame, _alreadyClaimed);
                LogProbe(_alreadyObtained, obtained);
                LogProbe(_allClaim, allClaim);
                LogProbe(_alreadyClaimed, claimed);

                // 1) 「已获得」弹窗优先：不点掉它，后面的按钮都点不到
                if (obtained.Matched)
                {
                    await ClickOnceAsync(_alreadyObtained, obtained, "点击继续");
                    await Task.Delay(StepDelayMs, token);
                    continue;
                }

                // 2) 「全部领取」与「已领取」是同一个 ROI 的两种按钮状态；两个都过阈值时取分数高的那个
                bool useAllClaim = allClaim.Matched && (!claimed.Matched || allClaim.Score >= claimed.Score);
                bool useClaimed = claimed.Matched && !useAllClaim;

                if (useAllClaim)
                {
                    await ClickOnceAsync(_allClaim, allClaim, "点击全部领取");
                    await Task.Delay(StepDelayMs, token);
                    continue;
                }

                if (useClaimed)
                {
                    // 3) 已领取出现后再判断「返回主页」按钮
                    var home = Probe(frame, _homePage);
                    LogProbe(_homePage, home);
                    if (home.Matched)
                    {
                        _log.LogInfo("[自动领取邮件] 没有邮件可以领了准备返回主页");
                        if (await ClickOnceAsync(_homePage, home, "返回主页"))
                        {
                            await Task.Delay(StepDelayMs, token);
                            // 返回主页后确认主界面；若停在 ESC 菜单等中间界面，继续用返回模板退回
                            await _mainUi.EnsureMainUiAsync(token, MainUiOptions);
                            return true;
                        }
                    }
                }

                await Task.Delay(PanelLoopDelayMs, token);
            }

            _log.LogWarning("[自动领取邮件] 邮件面板流程超时，未进入「已领取」状态，本轮结束");
            return false;
        }

        private async Task PressEscAsync(string infoText, CancellationToken token)
        {
            await _gate.WaitAsync(token);
            EnsureEngineRunning(token);
            IntPtr hwnd = _automation.CurrentHwnd;
            if (hwnd == IntPtr.Zero) return;
            _router.KeyPress(hwnd, KeyCode.Esc);
            _log.LogInfo($"[自动领取邮件] {infoText} {_router.KeyTag(KeyCode.Esc)}");
        }

        /// <summary>点击命中模板中心并输出 INFO 动作日志；返回 false 表示被安全守卫放弃（未真正点下）。</summary>
        private async Task<bool> ClickProbeAsync(MailTemplate tpl, ProbeResult hit, string infoText, CancellationToken token)
        {
            await _gate.WaitAsync(token);
            EnsureEngineRunning(token);
            IntPtr hwnd = _automation.CurrentHwnd;
            if (hwnd == IntPtr.Zero) return false;

            bool ok = _router.TryClickLogical(hwnd, hit.CenterX, hit.CenterY, out int px, out int py,
                isLeft: true, allowWhenUserBusy: true);
            if (!ok)
            {
                _log.LogDebug($"[自动领取邮件] {tpl.Name} 点击被安全守卫放弃，下一拍重试");
                return false;
            }

            _log.LogInfo($"[自动领取邮件] {infoText} {_router.ClickTag(px, py)}");
            return true;
        }

        private void LogProbe(MailTemplate tpl, ProbeResult p)
        {
            int minIntervalMs = p.Matched ? FoundLogMinIntervalMs : MissLogMinIntervalMs;
            if (!_probeLog.ShouldLog(tpl.Name, p.Matched, minIntervalMs)) return;

            _log.LogDebug(p.Matched
                ? $"[自动领取邮件] {tpl.Name} 找到了（{p.Score:F2}）中心 ({p.CenterX},{p.CenterY})"
                : $"[自动领取邮件] {tpl.Name} 没有找到（最高 {FormatScore(p.Score)}）");
        }

        private static string FormatScore(double score) => score < 0 ? "—" : score.ToString("F2");

        /// <summary>在模板 ROI 内做灰度归一化相关匹配；命中返回模板中心（1080P 逻辑坐标）。</summary>
        private static ProbeResult Probe(Mat frame, MailTemplate tpl)
        {
            if (tpl.Template is not { } template) return new ProbeResult(false, -1, 0, 0);

            Rect actual = tpl.Roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
            if (actual.Width < template.Width || actual.Height < template.Height)
                return new ProbeResult(false, -1, 0, 0);

            using var roiMat = new Mat(frame, actual);
            using var grayRoi = new Mat();
            if (roiMat.Channels() > 1) Cv2.CvtColor(roiMat, grayRoi, ColorConversionCodes.BGR2GRAY);
            else roiMat.CopyTo(grayRoi);

            using var result = new Mat();
            Cv2.MatchTemplate(grayRoi, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out Point maxLoc);
            if (maxVal < MatchThreshold) return new ProbeResult(false, maxVal, 0, 0);

            int cx = actual.X + maxLoc.X + template.Width / 2;
            int cy = actual.Y + maxLoc.Y + template.Height / 2;
            return new ProbeResult(true, maxVal, cx, cy);
        }

        public void Dispose()
        {
            Stop();
            foreach (var t in _all)
            {
                t.Template?.Dispose();
                t.Template = null;
            }
        }
    }
}