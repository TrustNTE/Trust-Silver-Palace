using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Helpers;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;
using TrustSP.Services.MainUi;

namespace TrustSP.Services.AutoRedeemCode
{
    /// <summary>
    /// 兑奖码状态机：主界面 → ESC → 设置 → 账户 → 前往 → 输入 → 结果。
    /// 成功点确认退出，无效/重复点取消退出；任一锚点超时先回主界面，再完整重试当前码。
    /// </summary>
    public sealed class RedemptionService : IRedemptionService
    {
        private const string Settings1 = "btu_Settings_1.bmp";
        private const string Settings2 = "btu_Settings.bmp";
        private static readonly string[] Accounts = { "btu_SettingsAccount1.png", "btu_SettingsAccount2.png", "btu_SettingsAccount3.png" };
        private const string GoTo = "btu_Goto.png";
        private const string Page = "Image_RedeemCode.png";
        private const string EnterCode = "btu_EnterRedeemCode.png";
        private const string Confirm = "btu_Confirm.png";
        private const string ConfirmYes = "btu_Confirm_Yes.png";
        private const string Success = "Image_RedeemSuccess.png";
        private const string Invalid = "Image_Invalid.png";
        private const string Duplicate = "Image_DuplicateRedemption.png";
        private const string NotEligible = "Image_NotEligible.png";
        private const string Cancel = "btu_Cancel.png";

        private readonly AutomationService _automation;
        private readonly IInputRouter _router;
        private readonly GameForegroundGate _gate;
        private readonly IMainUiService _mainUi;
        private readonly IConfigService _configService;
        private readonly RedemptionTemplateService _templates;
        private readonly IGameUidService _uidService;
        private readonly ILogService _log;
        private readonly IGameTaskArbiter _arbiter;
        private readonly SemaphoreSlim _runLock = new(1, 1);
        private CancellationTokenSource? _runCts;
        private volatile bool _stopRequested;
        private volatile bool _isManualRunning;

        // 自动兑换仅空闲执行，且被抢占/剧情打断时绝不退本、绝不重启游戏、不刷失败 WARN；手动模式保持原有完整 EnsureMainUi 行为
        private const int LeaseSettleDelayMs = 400;
        private static readonly MainUiEnsureOptions SafeAutoMainUiOptions = new()
        {
            MaxReturnSteps = 3,
            IncludeBattleExit = false,
            AllowRestartOnFailure = false,
            QuietFailure = true,
        };

        public event EventHandler? StateChanged;
        public bool IsRunning { get; private set; }
        public bool IsManualRunning => _isManualRunning;
        public string CurrentCode { get; private set; } = string.Empty;

        public RedemptionService(
            AutomationService automation,
            IInputRouter router,
            GameForegroundGate gate,
            IMainUiService mainUi,
            IConfigService configService,
            RedemptionTemplateService templates,
            IGameUidService uidService,
            ILogService log,
            IGameTaskArbiter arbiter)
        {
            _automation = automation;
            _router = router;
            _gate = gate;
            _mainUi = mainUi;
            _configService = configService;
            _templates = templates;
            _uidService = uidService;
            _log = log;
            _arbiter = arbiter;
        }

        public async Task<RedemptionRunResult> RunAsync(
            IReadOnlyList<string> codes,
            bool autoStartEngine = false,
            IProgress<string>? progress = null,
            CancellationToken token = default,
            RedemptionRunMode mode = RedemptionRunMode.Manual,
            string? autoTriggerReason = null)
        {
            // 优先级：手动一键兑换 > 自动兑换码 > 自动领取邮箱。
            // 外层只管互斥锁与控制权许可，锁内清理放在 finally 保证任何异常/取消都不会泄漏 _runLock。
            IDisposable? manualScope = null;
            IGameMenuLease? menuLease = null;
            bool lockTaken = false;
            try
            {
                if (mode == RedemptionRunMode.Manual)
                {
                    // 手动最高优先级：立即接管画面并取消后台菜单许可（邮箱/自动兑换收到取消立即停手），再有界等待其退出释放锁
                    manualScope = _arbiter.BeginManualOverride("顶部一键兑换");
                    if (!await _runLock.WaitAsync(TimeSpan.FromSeconds(8), token))
                    {
                        _log.LogWarning("[自动兑换码] 手动一键兑换等待上一轮任务退出超时，本次未执行。");
                        return new RedemptionRunResult { Aborted = true };
                    }
                    lockTaken = true;
                }
                else
                {
                    // 后台自动兑换：手动执行中或锁被占用时立即推迟（不抢占、不打“已有任务运行中” INFO 刷屏）
                    if (_arbiter.IsManualOverrideActive)
                        return new RedemptionRunResult { Aborted = true, Deferred = true };

                    if (!await _runLock.WaitAsync(0, token))
                        return new RedemptionRunResult { Aborted = true, Deferred = true };
                    lockTaken = true;

                    // 自动兑换必须持有主界面空闲许可才能开始
                    menuLease = _arbiter.TryAcquireMenuLease(GameMenuOwner.AutoRedeem);
                    if (menuLease == null)
                        return new RedemptionRunResult { Aborted = true, Deferred = true };
                }

                return await RunCoreAsync(codes, autoStartEngine, progress, token, mode, menuLease, autoTriggerReason);
            }
            catch (OperationCanceledException)
            {
                return new RedemptionRunResult { Aborted = true };
            }
            finally
            {
                // 顺序：先归还菜单许可，再释放互斥锁，最后解除手动独占（下一路接手时状态完全一致）
                menuLease?.Dispose();
                if (lockTaken) _runLock.Release();
                manualScope?.Dispose();
            }
        }

        private async Task<RedemptionRunResult> RunCoreAsync(
            IReadOnlyList<string> codes,
            bool autoStartEngine,
            IProgress<string>? progress,
            CancellationToken token,
            RedemptionRunMode mode,
            IGameMenuLease? menuLease,
            string? autoTriggerReason)
        {
            var result = new RedemptionRunResult();
            var runCts = menuLease != null
                ? CancellationTokenSource.CreateLinkedTokenSource(token, menuLease.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(token);
            _runCts = runCts;
            var ct = runCts.Token;
            _isManualRunning = mode == RedemptionRunMode.Manual;
            IsRunning = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            bool completedNormally = false;

            try
            {
                var cfg = _configService.Load().AutoRedeem;
                _templates.EnsureLoaded();
                Regex codeRegex = new(cfg.CodeRegex, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                string[] validCodes = codes.Select(code => code.Trim())
                    .Where(code => code.Length > 0 && codeRegex.IsMatch(code))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                result.Total = validCodes.Length;
                if (validCodes.Length == 0)
                {
                    result.Completed = true;
                    completedNormally = true;
                    Report(progress, "[自动兑换码] 没有可兑换的有效兑奖码。");
                    return result;
                }

                if (!await EnsureEngineAsync(autoStartEngine, ct))
                {
                    result.Aborted = true;
                    result.Deferred = mode == RedemptionRunMode.AutoTrigger;
                    Report(progress, "[自动兑换码] 截图引擎未运行，等待启动引擎后再兑换。");
                    return result;
                }

                // 角色 UID（OCR，只接受纯阿拉伯数字）：按 UID 跳过处理过的兑奖码、记录领取进度。
                string? uid = await TryResolveUidAsync(ct);
                if (uid != null)
                {
                    _configService.Update(config =>
                    {
                        if (!string.Equals(config.LastRedeemUid, uid, StringComparison.Ordinal))
                            config.LastRedeemUid = uid;
                    });
                    var record = _configService.Load().RedeemAccounts.GetOrCreate(uid);
                    string[] already = validCodes.Where(record.HasHandled).ToArray();
                    if (already.Length > 0)
                    {
                        validCodes = validCodes.Where(code => !record.HasHandled(code)).ToArray();
                        result.Skipped = already.Length;
                        result.Total = validCodes.Length;
                        _log.LogInfo($"[自动兑换码] 角色 UID {uid} 已处理过 {already.Length} 个兑奖码，本次跳过：{string.Join("、", already)}");
                    }
                    if (validCodes.Length == 0)
                    {
                        MarkUidAllClaimed(uid);
                        result.Completed = true;
                        completedNormally = true;
                        Report(progress, $"[自动兑换码] 角色 UID {uid} 已领取全部兑奖码，无需重复输入。");
                        return result;
                    }
                }

                // 真正确定要输入兑奖码了才打触发 INFO 与静默等待（推迟期间不刷屏；邮箱持许可时已让路无此等待之外的冲突）
                if (mode == RedemptionRunMode.AutoTrigger)
                {
                    if (!string.IsNullOrWhiteSpace(autoTriggerReason))
                        _log.LogInfo($"[实时触发][自动兑换码] 触发自动兑换：{autoTriggerReason}。");
                    await Task.Delay(LeaseSettleDelayMs, ct);
                }

                Report(progress, $"[自动兑换码] 本轮共 {validCodes.Length} 个兑奖码。");
                bool needsFullNavigation = true;
                for (int index = 0; index < validCodes.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    string code = validCodes[index];
                    CurrentCode = code;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    CodeOutcome outcome = CodeOutcome.Failed;

                    for (int attempt = 1; attempt <= Math.Max(1, cfg.MaxCodeAttempts); attempt++)
                    {
                        try
                        {
                            outcome = await RedeemOneAsync(code, needsFullNavigation, cfg, ct, mode);
                            break;
                        }
                        catch (RedemptionFlowException ex)
                        {
                            _log.LogWarning($"[自动兑换码] {code} 流程中断：{ex.Message}；返回主界面自救（{attempt}/{cfg.MaxCodeAttempts}）。");
                            if (!await ReturnToMainForRescueAsync(ct, mode))
                            {
                                outcome = CodeOutcome.Failed;
                                break;
                            }
                            needsFullNavigation = true;
                        }
                    }

                    switch (outcome)
                    {
                        case CodeOutcome.Success:
                            result.Success++;
                            needsFullNavigation = false;
                            break;
                        case CodeOutcome.Invalid:
                            result.Invalid++;
                            needsFullNavigation = false;
                            break;
                        case CodeOutcome.Duplicate:
                            result.Duplicate++;
                            needsFullNavigation = false;
                            break;
                        case CodeOutcome.NotEligible:
                            // 无资格：与无效/重复同一档（不算成功、记已处理、点取消后下一个）
                            result.NotEligible++;
                            needsFullNavigation = false;
                            break;
                        default:
                            result.Failed++;
                            result.FailedCodes.Add(code);
                            _log.LogError($"[自动兑换码] {code} 自救重试后仍未完成，本轮停止，保留为新码等待下次重试。");
                            return result;
                    }

                    // 每个码一出结果（成功/无效/重复）就立刻落盘：后面即使被停止/取消，下次也不再重复输入它。
                    // 成功（已点掉“兑换成功”提示的「确认」）额外记进 SuccessCodes，config.json 里能直接看到某码已兑换。
                    if (uid != null) RecordHandledCode(uid, code, outcome == CodeOutcome.Success);
                }

                result.Completed = true;
                completedNormally = true;
                if (uid != null) MarkUidAllClaimed(uid);
                Report(progress, $"[自动兑换码] 兑换完毕：成功 {result.Success}，无效 {result.Invalid}，重复 {result.Duplicate}，无资格 {result.NotEligible}，失败 {result.Failed}。");
                return result;
            }
            catch (OperationCanceledException)
            {
                result.Aborted = true;
                // 许可令牌被取消说明是被手动一键兑换或剧情画面抢占：不算失败，保持剩余未处理码下次空闲优先补兑
                if (mode == RedemptionRunMode.AutoTrigger && menuLease?.Token.IsCancellationRequested == true && !token.IsCancellationRequested)
                {
                    result.Deferred = true;
                    _log.LogInfo("[自动兑换码] 本轮被更高优先级任务或剧情画面中断，已停手交还画面，剩余未处理码稍后补兑。");
                }
                else
                {
                    _log.LogInfo("[自动兑换码] 本轮已停止。");
                }
                return result;
            }
            catch (Exception ex)
            {
                result.Aborted = true;
                _log.LogError($"[自动兑换码] 执行异常：{ex.Message}");
                return result;
            }
            finally
            {
                try
                {
                    // 仅正常完成才收尾回主界面；被抢占/取消时绝不补按 ESC（避免在剧情里乱按 ESC 或触发退本）
                    if (completedNormally && !_stopRequested && _automation.IsEngineRunning && _automation.CurrentHwnd != IntPtr.Zero)
                    {
                        Report(progress, "[自动兑换码] 返回主界面……");
                        var returned = await EnsureMainUiForModeAsync(
                            mode == RedemptionRunMode.AutoTrigger ? ct : CancellationToken.None, mode);
                        _log.LogInfo(returned.Success ? "[自动兑换码] 已返回主界面。" : "[自动兑换码] 返回主界面未确认成功。");
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _log.LogWarning($"[自动兑换码] 收尾返回主界面异常：{ex.Message}");
                }
                finally
                {
                    CurrentCode = string.Empty;
                    IsRunning = false;
                    _isManualRunning = false;
                    runCts.Dispose();
                    if (ReferenceEquals(_runCts, runCts)) _runCts = null;
                    _stopRequested = false;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public void AbortCurrentRun()
        {
            _stopRequested = true;
            try { _runCts?.Cancel(); } catch { }
        }

        /// <summary>OCR 读当前角色 UID（只接受纯阿拉伯数字）：最多重试约 3 秒，读不到返回 null（此时不读写领取记录）。</summary>
        private async Task<string?> TryResolveUidAsync(CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000)
            {
                ct.ThrowIfCancellationRequested();
                string? uid = _uidService.TryReadCurrentUid();
                if (!string.IsNullOrEmpty(uid))
                {
                    _log.LogInfo($"[自动兑换码] 当前角色 UID：{uid}");
                    return uid;
                }
                await Task.Delay(250, ct);
            }
            _log.LogWarning("[自动兑换码] 未能识别到角色 UID（只接受纯数字），本次不读写领取记录。");
            return null;
        }

        /// <summary>记录某个兑奖码已处理过（成功/无效/重复都算），清掉“已领取”标记；成功兑换的码额外记进 SuccessCodes。</summary>
        private void RecordHandledCode(string uid, string code, bool success = false)
        {
            try
            {
                _configService.Update(config =>
                {
                    var record = config.RedeemAccounts.GetOrCreate(uid);
                    if (!record.HasHandled(code)) record.HandledCodes.Add(code);
                    if (success && !record.SuccessCodes.Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
                        record.SuccessCodes.Add(code);
                    record.AllClaimed = false;
                    record.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                });
                if (success)
                    _log.LogInfo($"[自动兑换码] 已记录兑奖码 {code} 兑换成功（UID {uid}），已写入 config.json。");
                else
                    _log.LogDebug($"[自动兑换码] 已记录 UID {uid} 处理过的兑奖码：{code}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[自动兑换码] 记录兑奖码进度失败：{ex.Message}");
            }
        }

        /// <summary>整轮码都处理完：把这个 UID 标记为“已领取全部兑奖码”。</summary>
        private void MarkUidAllClaimed(string uid)
        {
            try
            {
                _configService.Update(config =>
                {
                    var record = config.RedeemAccounts.GetOrCreate(uid);
                    record.AllClaimed = true;
                    record.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                });
                _log.LogInfo($"[自动兑换码] 角色 UID {uid} 已领取全部兑奖码，已记录领取状态。");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[自动兑换码] 记录角色领取状态失败：{ex.Message}");
            }
        }

        private async Task<bool> EnsureEngineAsync(bool autoStartEngine, CancellationToken ct)
        {
            if (_automation.IsEngineRunning && _automation.CurrentHwnd != IntPtr.Zero) return true;
            if (!autoStartEngine) return false;

            _log.LogInfo("[自动兑换码] 正在启动截图引擎。");
            _automation.Start();
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 12000)
            {
                if (_automation.IsEngineRunning && _automation.CurrentHwnd != IntPtr.Zero) return true;
                await Task.Delay(200, ct);
            }
            return false;
        }

        /// <summary>
        /// 清空输入框残留（对齐 TrustNTE 的 ClearInputAsync）：每击 Backspace 按住 30ms + 间隔 25ms，
        /// 慢速退格让游戏逐帧消化，避免消息堆积导致紧接着注入的首字符被残余退格吃掉。
        /// </summary>
        private async Task ClearInputAsync(IntPtr hwnd, CancellationToken ct)
        {
            const int strokes = 24;   // 覆盖常见兑换码长度上限；空框下多余按击无副作用
            for (int i = 0; i < strokes; i++)
            {
                ct.ThrowIfCancellationRequested();
                _router.KeyPress(hwnd, KeyCode.Backspace, 30);
                await Task.Delay(25, ct);
            }
            await Task.Delay(150, ct);   // 让最后一次退格在游戏里生效后再注入
        }

        private async Task<CodeOutcome> RedeemOneAsync(string code, bool fromMain, Models.TaskConfigs.AutoRedeemConfig cfg, CancellationToken ct, RedemptionRunMode mode)
        {
            await EnterRedeemPageAsync(fromMain, cfg, ct, mode);
            IntPtr hwnd = _automation.CurrentHwnd;

            await WaitAndClickAsync(ParseRoi(cfg.RoiEnterCode), cfg.NavTimeoutMs, "点击请输入兑奖码", ct, cfg, EnterCode);
            await Task.Delay(250, ct);

            // 输入三步对齐 TrustNTE：点输入框聚焦 → 慢速 Backspace 清残留 → WM_CHAR 逐字符直注。
            // 原来 32 连发 Backspace（hold 8ms、无间隔）会把消息队列打满，游戏还没消化完就开始注入，
            // 前面的字符被残余 Backspace 吃掉（实测 SP777→P777、SP1214→1214）。
            await _gate.WaitAsync(ct);
            await ClearInputAsync(hwnd, ct);
            await _router.InjectTextAsync(hwnd, code, cfg.TextInjectDelayMs, ct);
            _log.LogInfo($"[自动兑换码] 已输入兑奖码：{code}");
            await Task.Delay(cfg.PasteDelayMs, ct);

            await WaitAndClickAsync(ParseRoi(cfg.RoiConfirm), cfg.NavTimeoutMs, "点击确认", ct, cfg, Confirm, ConfirmYes);
            CodeOutcome outcome = await WaitForOutcomeAsync(cfg, ct);
            _log.LogInfo(outcome switch
            {
                CodeOutcome.Success => $"[自动兑换码] 兑换成功：{code}",
                CodeOutcome.Invalid => $"[自动兑换码] 兑换码无效：{code}",
                CodeOutcome.Duplicate => $"[自动兑换码] 兑换码重复兑换：{code}",
                CodeOutcome.NotEligible => $"[自动兑换码] 兑换码无资格（暂不可兑换）：{code}",
                _ => $"[自动兑换码] 未识别到兑换结果：{code}"
            });

            if (outcome == CodeOutcome.Success)
            {
                await Task.Delay(800, ct);
                // “兑换成功”提示弹窗的「确认」在屏幕中间，用独立 ROI（RoiSuccessConfirm），不再复用输入弹窗的 RoiConfirm
                await WaitAndClickAsync(ParseRoi(cfg.RoiSuccessConfirm), cfg.NavTimeoutMs, "确认并退出此次兑换", ct, cfg, ConfirmYes);
            }
            else
            {
                await WaitAndClickAsync(ParseRoi(cfg.RoiCancel), cfg.NavTimeoutMs, "点击取消", ct, cfg, Cancel);
            }
            await Task.Delay(cfg.AfterClickDelayMs, ct);
            return outcome;
        }

        private async Task EnterRedeemPageAsync(bool fromMain, Models.TaskConfigs.AutoRedeemConfig cfg, CancellationToken ct, RedemptionRunMode mode)
        {
            if (fromMain)
            {
                var main = await EnsureMainUiForModeAsync(ct, mode);
                if (!main.Success) throw new RedemptionFlowException("无法回到主界面");

                IntPtr hwnd = _automation.CurrentHwnd;
                await _gate.WaitAsync(ct);
                _router.KeyPress(hwnd, KeyCode.Esc);
                await Task.Delay(cfg.EscDelayMs, ct);
                await WaitAndClickAsync(ParseRoi(cfg.RoiSettings), cfg.NavTimeoutMs, "点击设置", ct, cfg, Settings1, Settings2);
                await Task.Delay(cfg.AfterClickDelayMs, ct);
                await WaitAndClickAsync(ParseRoi(cfg.RoiAccount), cfg.NavTimeoutMs, "点击账户", ct, cfg, Accounts);
                await Task.Delay(cfg.AfterClickDelayMs, ct);
            }

            // 上一次成功/取消后通常仍在账户页；若已经留在兑奖码页则直接开始输入。
            // 这一步只是静默预判，不再打印“Image_RedeemCode 没找到”，避免日志看起来像跳过“前往”。
            if (await WaitForPageAsync(cfg, ct, 500, logMiss: false)) return;

            // 账户页 →「前往」→ 兑奖码页面；等不到「前往」时重点一次「账户」页签再等（账户页没切过去 / 加载慢两种情况都覆盖）。
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) await ReclickAccountTabAsync(cfg, ct);

                var goTo = await WaitForMatchAsync(ParseRoi(cfg.RoiGoTo), cfg.GoToTimeoutMs, null, ct, cfg,
                    new[] { GoTo }, logMiss: true, logProgress: true);
                if (goTo == null)
                {
                    SaveFailFrame("goto");
                    LogFullFrameBest(cfg, GoTo);
                    continue;
                }

                LogMatch(goTo, cfg);
                _log.LogInfo("[自动兑换码] 点击前往。");
                await _gate.WaitAsync(ct);
                _router.Click(_automation.CurrentHwnd, goTo.CenterX, goTo.CenterY);
                if (await WaitForPageAsync(cfg, ct, cfg.NavTimeoutMs, logMiss: true)) return;
            }
            throw new RedemptionFlowException("点击前往后仍未识别到兑奖码输入页面");
        }

        /// <summary>等不到「前往」时，重新点一次「账户」页签（页签没切过去或点击被吞的自救）。</summary>
        private async Task ReclickAccountTabAsync(Models.TaskConfigs.AutoRedeemConfig cfg, CancellationToken ct)
        {
            var account = await WaitForMatchAsync(ParseRoi(cfg.RoiAccount), 2000, null, ct, cfg,
                Accounts, logMiss: false, logProgress: false);
            if (account == null)
            {
                _log.LogWarning("[自动兑换码] 等待前往超时，画面上也找不到账户页签，无法重点账户。");
                return;
            }
            LogMatch(account, cfg);
            _log.LogInfo("[自动兑换码] 等待前往超时，重新点击账户页签。");
            await _gate.WaitAsync(ct);
            _router.Click(_automation.CurrentHwnd, account.CenterX, account.CenterY);
            await Task.Delay(cfg.AfterClickDelayMs, ct);
        }

        private async Task<bool> WaitForPageAsync(Models.TaskConfigs.AutoRedeemConfig cfg, CancellationToken ct, int timeoutMs, bool logMiss)
        {
            var match = await WaitForMatchAsync(ParseRoi(cfg.RoiRedeemPage), timeoutMs, null, ct, cfg,
                new[] { Page }, logMiss, logProgress: false);
            if (match == null) return false;
            _log.LogInfo("[自动兑换码] 当前处于兑奖码输入页面。");
            return true;
        }

        private async Task<CodeOutcome> WaitForOutcomeAsync(Models.TaskConfigs.AutoRedeemConfig cfg, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < cfg.OutcomeTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                using Mat? frame = _automation.GetLatestFrame();
                if (frame != null && !frame.Empty())
                {
                    var success = _templates.FindBest(frame, ParseRoi(cfg.RoiSuccess), cfg.MatchThreshold, Success);
                    var invalid = _templates.FindBest(frame, ParseRoi(cfg.RoiInvalid), cfg.MatchThreshold, Invalid);
                    var duplicate = _templates.FindBest(frame, ParseRoi(cfg.RoiDuplicate), cfg.MatchThreshold, Duplicate);
                    var notEligible = _templates.FindBest(frame, ParseRoi(cfg.RoiNotEligible), cfg.MatchThreshold, NotEligible);
                    if (success.IsMatch) { LogMatch(success, cfg); return CodeOutcome.Success; }
                    if (invalid.IsMatch) { LogMatch(invalid, cfg); return CodeOutcome.Invalid; }
                    if (duplicate.IsMatch) { LogMatch(duplicate, cfg); return CodeOutcome.Duplicate; }
                    // 无资格（暂不可兑换，请确认兑换资格）：与无效/重复同档
                    if (notEligible.IsMatch) { LogMatch(notEligible, cfg); return CodeOutcome.NotEligible; }
                }
                // 点确认后立刻开始判定：150ms 一轮（提示 toast 只停留几秒，判得越快越不容易漏）
                await Task.Delay(150, ct);
            }
            throw new RedemptionFlowException("确认后未识别到成功、无效、重复或资格不足提示");
        }

        private async Task<RedemptionTemplateMatch> WaitAndClickAsync(
            Rect roi, int timeoutMs, string actionText, CancellationToken ct,
            Models.TaskConfigs.AutoRedeemConfig cfg, params string[] names)
        {
            // 用 TryClickLogical 拿到“是否真的发出”：点击被安全守卫拦下（如光标暂时没落到位、用户正在动鼠标）时
            // 不算这一步失败，短暂停顿后在原超时预算内重新匹配再点；
            // 不再像原来那样当成已点后干等满 8 秒抛“点击账户失败”去走自救重走全流程。
            const int clickRetryDelayMs = 150;
            var sw = Stopwatch.StartNew();
            while (true)
            {
                int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) throw new RedemptionFlowException($"{actionText}失败");

                var match = await WaitForMatchAsync(roi, remaining, null, ct, cfg, names)
                    ?? throw new RedemptionFlowException($"{actionText}失败");

                await _gate.WaitAsync(ct);
                IntPtr hwnd = _automation.CurrentHwnd;
                if (_router.TryClickLogical(hwnd, match.CenterX, match.CenterY, out _, out _))
                {
                    _log.LogInfo($"[自动兑换码] {actionText}。");
                    return match;
                }

                if (cfg.EnableDebugLog)
                    _log.LogDebug($"[自动兑换码] {actionText} 的点击未发出（安全守卫或驱动拦截），{clickRetryDelayMs}ms 后在超时预算内重试。");
                await Task.Delay(clickRetryDelayMs, ct);
            }
        }

        private async Task<RedemptionTemplateMatch?> WaitForMatchAsync(
            Rect roi, int timeoutMs, string? actionText, CancellationToken ct,
            Models.TaskConfigs.AutoRedeemConfig cfg, string[] names, bool logMiss = true, bool logProgress = false)
        {
            var sw = Stopwatch.StartNew();
            long lastProgressMs = 0;
            double bestScore = 0;
            string bestName = names.FirstOrDefault() ?? string.Empty;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                using Mat? frame = _automation.GetLatestFrame();
                if (frame != null && !frame.Empty())
                {
                    var best = _templates.FindBest(frame, roi, cfg.MatchThreshold, names);
                    if (best.Score > bestScore) { bestScore = best.Score; bestName = best.Name; }
                    if (best.IsMatch)
                    {
                        LogMatch(best, cfg);
                        if (actionText != null) _log.LogInfo($"[自动兑换码] {actionText}。");
                        return best;
                    }
                    // 长等待期间每 3 秒报一次当前最高信任度，避免日志看起来像卡死（只在需要诊断的等待里开启）。
                    if (logProgress && cfg.EnableDebugLog && sw.ElapsedMilliseconds - lastProgressMs >= 3000)
                    {
                        lastProgressMs = sw.ElapsedMilliseconds;
                        _log.LogDebug($"[自动兑换码] 等待 {string.Join(" / ", names)} 中… 当前最高信任度 {bestScore:F3}");
                    }
                }
                await Task.Delay(250, ct);
            }
            if (logMiss && cfg.EnableDebugLog)
                _log.LogDebug($"[自动兑换码] {string.Join(" / ", names)} 还是没有找到，最高信任度 {bestScore:F3}（最后：{bestName}）。");
            return null;
        }

        /// <summary>页面识别失败时保存当前帧到 Logs，便于对照 ROI/模板。</summary>
        private void SaveFailFrame(string tag)
        {
            try
            {
                using Mat? frame = _automation.GetLatestFrame();
                if (frame == null || frame.Empty()) return;
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, $"redeem_{tag}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                if (Cv2.ImWrite(path, frame))
                    _log.LogWarning($"[自动兑换码] 已保存失败现场截图：{path}");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[自动兑换码] 保存失败现场截图异常：{ex.Message}");
            }
        }

        /// <summary>ROI 内没找到时全屏再找一遍，日志给出真实位置，便于修正 ROI。</summary>
        private void LogFullFrameBest(Models.TaskConfigs.AutoRedeemConfig cfg, string name)
        {
            using Mat? frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty()) return;
            var best = _templates.FindBest(frame, new Rect(0, 0, frame.Width, frame.Height), 0, name);
            if (cfg.EnableDebugLog)
                _log.LogDebug($"[自动兑换码] 全屏查找 {name} 最高信任度 {best.Score:F3}，位置 ({best.CenterX},{best.CenterY})。");
        }

        private void LogMatch(RedemptionTemplateMatch match, Models.TaskConfigs.AutoRedeemConfig cfg)
        {
            if (cfg.EnableDebugLog && match.IsMatch)
                _log.LogDebug($"[自动兑换码] 找到了 {match.Name}，信任度 {match.Score:F3}，中心 ({match.CenterX},{match.CenterY})。");
        }

        private async Task<bool> ReturnToMainForRescueAsync(CancellationToken ct, RedemptionRunMode mode)
        {
            var main = await EnsureMainUiForModeAsync(ct, mode);
            // 自动模式自救失败多为剧情打断或战斗，不打 INFO 强调“重开当前码”（取消令牌随后会中止循环）
            if (main.Success || mode == RedemptionRunMode.Manual)
            {
                _log.LogInfo(main.Success
                    ? "[自动兑换码] 自救成功，已返回主界面，重新开始当前兑奖码。"
                    : "[自动兑换码] 自救失败，未能确认主界面。");
            }
            else if (!ct.IsCancellationRequested)
            {
                _log.LogDebug("[自动兑换码] 自动流程本轮未能回到主界面，结束当前轮等待下次空闲重试。");
            }
            return main.Success;
        }

        /// <summary>按运行模式选择 EnsureMainUi 参数：手动用默认完整自救；自动强制不退本、不重启游戏、不刷失败 WARN。</summary>
        private Task<MainUiEnsureResult> EnsureMainUiForModeAsync(CancellationToken ct, RedemptionRunMode mode)
            => mode == RedemptionRunMode.AutoTrigger
                ? _mainUi.EnsureMainUiAsync(ct, SafeAutoMainUiOptions)
                : _mainUi.EnsureMainUiAsync(ct);

        private void Report(IProgress<string>? progress, string message)
        {
            _log.LogInfo(message);
            progress?.Report(message);
        }

        private static Rect ParseRoi(string value)
        {
            int[] parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(int.Parse).ToArray();
            if (parts.Length != 4 || parts[2] <= parts[0] || parts[3] <= parts[1])
                throw new RedemptionFlowException($"ROI 配置无效：{value}");
            return new Rect(parts[0], parts[1], parts[2] - parts[0], parts[3] - parts[1]);
        }

        private enum CodeOutcome { Success, Invalid, Duplicate, NotEligible, Failed }

        private sealed class RedemptionFlowException : Exception
        {
            public RedemptionFlowException(string message) : base(message) { }
        }
    }
}
