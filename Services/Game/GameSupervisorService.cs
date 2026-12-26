using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Helpers;
using TrustSP.Models;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services
{
    public enum SupervisorState { Idle, Launching, Updating, Running, Reconnecting, Restarting, Failed }

    public class GameSupervisorService
    {
        private const float LauncherDesignWidth = 1280f;
        // 启动器底部主按钮（更新/开始）两个状态共用同一个搜索区域：1280x720 客户区坐标。
        // 来源：Assets\Launcher 目录说明「1081,568,1194,612，宽高 113x44」。
        private static readonly Rect LauncherBtnRoi = LauncherButtonTemplateService.DefaultRoi;
        // 容错用：整条底栏右侧。标定区没命中时退到这里找，防止坐标漂移直接失效。
        private static readonly Rect LauncherWideRoi = new(940, 520, 356, 216);
        private const int MaxRestartAttempts = 3;
        private const int RestartDelaySec = 15;
        private const int RestartWaitSeconds = 30;   // 点完「重新启动游戏」确认后，等游戏自动重启的最长时间，超时就重新唤醒启动器

        private static readonly Rect RetryRoi = new(920, 686, 81, 45);
        private static readonly Rect EnterGameRoi = new(898, 912, 124, 41);
        private static readonly Rect UidRoi = new(1, 1060, 34, 20);

        private const string LauncherClass = GameConstants.LauncherWindowClass;
        private const string LauncherTitle = GameConstants.LauncherWindowTitle;

        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd); // 句柄有效性检查

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        private readonly ILogService _log;
        private readonly IInputRouter _router;
        private readonly IGameService _gameService;
        private readonly LauncherButtonTemplateService _btnTpl;   // Assets\Launcher：update_btn / start_btn
        private readonly NteGameStateTemplateService _tpl;
        private readonly ScreenCapturer _screen = new();
        private readonly NteRenderContextManager _renderCtx;
        private readonly DirectLaunchService _directLaunch = new();   // 免启动器直启：复现启动器握手直接拉游戏本体

        public SupervisorState State { get; private set; } = SupervisorState.Idle;
        public event Action<SupervisorState>? OnStateChanged;

        private bool _inGameConfirmed;
        private int _restartCount;
        private DateTime _lastRetryClick = DateTime.MinValue;
        private DateTime _lastEnterClick = DateTime.MinValue;
        private DateTime _lastIdleLog = DateTime.MinValue;
        private int _inspecting;

        private int _firstScreenFlowCount;   // 正在运行的首屏监听数（含确认框等待重启期间）

        // 首屏监听单飞控制：自动重启的「直启流程」和引擎启动流程可能先后拿到同一个游戏窗口，
        // 各自调用 ClickToStartIfPresentAsync 会导致两套首屏循环并发跑——互相抢置顶、抢光标，
        // 日志成对重复、同一按钮点两遍。新流程启动时取消旧流程，保证同一时刻只有一个首屏监听。
        private readonly object _firstScreenLock = new();
        private CancellationTokenSource? _firstScreenCts;
        /// <summary>首屏流程是否正在接管（主循环据此避让，不当成崩溃去走 15 秒重启）。</summary>
        public bool IsFirstScreenFlowActive => Volatile.Read(ref _firstScreenFlowCount) > 0;

        /// <summary>启动首屏监听（单飞）：取消上一个未结束的首屏流程，再以 linked token 启动新的。</summary>
        private void StartFirstScreenFlow(IntPtr hwnd, AppConfig config, CancellationToken token)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (_firstScreenLock)
            {
                _firstScreenCts?.Cancel();
                _firstScreenCts?.Dispose();
                _firstScreenCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _ = ClickToStartIfPresentAsync(hwnd, config, _firstScreenCts.Token);
            }
        }

        // 监管器记住的最新游戏句柄。崩溃重启后调用方手里的句柄是旧的，
        // 巡检时用它保鲜，防止 ClientToScreen 对死句柄静默失败导致乱点（点击落在显示器坐标）。
        private volatile IntPtr _latestGameHwnd;

        private TaskRuntimeRegistry.ITaskRuntime[]? _pendingResume;

        public Action? OnLanesStop { get; set; }

        //守护重启避让检查（由 AutomationService 装配注入）
        public Func<bool>? ShouldAbortRestart { get; set; }

        public GameSupervisorService(ILogService log, IInputRouter router, IGameService gameService,
            NteGameStateTemplateService tpl, LauncherButtonTemplateService btnTpl, NteRenderContextManager renderCtx)
        {
            _renderCtx = renderCtx;
            _log = log; _router = router; _gameService = gameService; _tpl = tpl; _btnTpl = btnTpl;
        }

        private void SetState(SupervisorState s) { if (State != s) { State = s; OnStateChanged?.Invoke(s); } }

        private static bool GameRunning() =>
            Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameConstants.GameExe)).Any();

        // ================================================================
        //      句柄保鲜：巡检入口统一走这里
        //      优先用监管器记录的最新句柄（重启后它才是新的）；
        //      记录的失效则退回传入值，两者都失效返回 Zero（调用方放弃本次巡检）。
        // ================================================================
        private IntPtr ResolveLiveHwnd(IntPtr incoming)
        {
            var known = _latestGameHwnd;
            if (known != IntPtr.Zero && IsWindow(known)) return known;

            if (incoming != IntPtr.Zero && IsWindow(incoming))
            {
                _latestGameHwnd = incoming; // 记录的死了，传入的活着 → 采纳并更新
                return incoming;
            }
            return IntPtr.Zero; // 都死了：等 RestartAfterCrashAsync 流程处理
        }

        // ================================================================
        //                 启动全流程   
        // ================================================================
        public async Task<IntPtr> RunStartupFlowAsync(AppConfig config, CancellationToken token)
        {
            SetState(SupervisorState.Launching);
            _inGameConfirmed = false;

            // 免启动器直启模式下，进入首屏和回退启动器都按“自动进入”处理：
            // 界面里直启模式已隐藏「自动进入游戏」开关，直启本身的目的就是一口气进到首屏。
            bool directMode = string.Equals(config.LaunchMode, GameConstants.LaunchModeDirect, StringComparison.OrdinalIgnoreCase);
            bool autoEnterGame = directMode || config.AutoEnterGame;

            if (GameRunning())
            {
                _log.Log("游戏已在运行，跳过启动器流程。");
                var hwnd0 = await _gameService.WaitForGameWindowAsync(token);
                if (hwnd0 != IntPtr.Zero)
                {
                    // 拿到窗口立刻记账，后续巡检全部以它为准
                    _latestGameHwnd = hwnd0; SetState(SupervisorState.Running);
                    // 玩家可能是自己点的“进入游戏”：同样要接上首屏监听
                    // （确认框 / 标题 Logo / CLICK TO START / 已在游戏内，全靠它按当前画面判断）
                    if (autoEnterGame)
                        StartFirstScreenFlow(hwnd0, config, token);
                    return hwnd0;
                }
                _log.LogWarning("检测到游戏进程但一直没等到游戏窗口，转去唤醒启动器…");
            }

            // ---------- 免启动器直启 ----------
            // 成功：直接拿到游戏窗口，接首屏监听返回，完全不经过启动器。
            // 失败（路径推导不出 / 进程提前退出 / 30 秒无窗口）：记日志后继续往下走原有启动器流程，
            // 由启动器负责基础包大版本更新和进入游戏。
            if (directMode)
            {
                string? directLauncherPath = config.GamePath;
                if (string.IsNullOrWhiteSpace(directLauncherPath) || !File.Exists(directLauncherPath))
                    directLauncherPath = RegistryHelper.FindLauncherPath();

                _log.Log("[直启] 启动方式=免启动器直启，尝试直接启动游戏本体…");
                var direct = await _directLaunch.LaunchAsync(directLauncherPath, config.DirectGameExePath, _log, token);
                if (token.IsCancellationRequested) return IntPtr.Zero;

                if (direct.Success && direct.Hwnd != IntPtr.Zero)
                {
                    _latestGameHwnd = direct.Hwnd;
                    SetState(SupervisorState.Running);
                    _log.Log("[直启] 游戏窗口已就绪，接首屏流程（标题 Logo → CLICK TO START）");
                    StartFirstScreenFlow(direct.Hwnd, config, token);
                    return direct.Hwnd;
                }

                _log.LogWarning($"[直启] 失败（{direct.Reason}），回退到启动器流程（含基础包更新）…");
            }

            if (_btnTpl.Count == 0)
            {
                _log.LogError("启动器模板缺失（Assets\\Launcher 下没有可用 png），无法自动更新/进入游戏。");
                SetState(SupervisorState.Failed);
                return IntPtr.Zero;
            }

            // 优先使用 MainWindowHandle，防止类名改变导致找不到窗口
            var launcherProc = Process.GetProcessesByName(GameConstants.LauncherProcess).FirstOrDefault();
            IntPtr lh = launcherProc != null ? launcherProc.MainWindowHandle : IntPtr.Zero;

            if (lh == IntPtr.Zero && launcherProc != null)
            {
                lh = NativeMethods.FindWindow(LauncherClass, LauncherTitle);
            }

            if (launcherProc != null && lh != IntPtr.Zero)
            {
                _log.Log("检测到启动器在后台运行，唤醒…");
                NativeMethods.ShowWindow(lh, NativeMethods.SwRestore);
                NativeMethods.SetForegroundWindow(lh);
                await Task.Delay(500, token);
            }
            else
            {
                string? path = config.GamePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    path = RegistryHelper.FindLauncherPath();
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    _log.LogError("❌ 未找到有效启动器路径（请到启动页设置）。");
                    SetState(SupervisorState.Failed);
                    return IntPtr.Zero;
                }
                _log.Log($"正在启动启动器: {path}");
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }

            if (lh == IntPtr.Zero)
            {
                for (int i = 0; i < 120; i++)
                {
                    if (token.IsCancellationRequested) return IntPtr.Zero;
                    await Task.Delay(500, token);

                    launcherProc = Process.GetProcessesByName(GameConstants.LauncherProcess).FirstOrDefault();
                    if (launcherProc != null && launcherProc.MainWindowHandle != IntPtr.Zero)
                    {
                        lh = launcherProc.MainWindowHandle;
                        break;
                    }
                    lh = NativeMethods.FindWindow(LauncherClass, LauncherTitle);
                    if (lh != IntPtr.Zero) break;
                }
            }

            if (lh == IntPtr.Zero)
            {
                _log.LogError("未能找到启动器窗口！");
                SetState(SupervisorState.Failed);
                return IntPtr.Zero;
            }

            _log.Log($"成功绑定启动器窗口: 0x{lh.ToInt64():X}");

            long startTs = DateTimeOffset.Now.ToUnixTimeSeconds();
            int cooldown = 0;
            bool sizeLogged = false;

            while (!token.IsCancellationRequested)
            {
                if (DateTimeOffset.Now.ToUnixTimeSeconds() - startTs > 600)
                {
                    _log.LogError("启动器流程超时（10 分钟）。");
                    SetState(SupervisorState.Failed);
                    return IntPtr.Zero;
                }

                if (GameRunning())
                {
                    _log.Log("检测到游戏客户端已启动，等待游戏窗口…");
                    var gh = await _gameService.WaitForGameWindowAsync(token);
                    //拿到新窗口立刻记账——重启场景的关键：新句柄从此处进入监管器
                    if (gh != IntPtr.Zero) { _latestGameHwnd = gh; SetState(SupervisorState.Running); _log.LogInfo("[监管器] 游戏窗口已就绪"); }

                    // UE5 首屏是 “CLICK TO START” 提示，不点它就一直停在标题花屏界面
                    if (gh != IntPtr.Zero && autoEnterGame)
                        StartFirstScreenFlow(gh, config, token);   // 单飞：取消旧的首屏监听，避免双循环抢置顶/光标

                    return gh;
                }

                if (NativeMethods.IsIconic(lh) || !NativeMethods.IsWindowVisible(lh))
                {
                    NativeMethods.ShowWindow(lh, NativeMethods.SwRestore);
                    NativeMethods.SetForegroundWindow(lh);
                    await Task.Delay(500, token);
                }

                using Mat? frame = _screen.Capture(lh, "PrintWindow");
                if (frame == null || frame.Empty() || frame.Width < 800) { await Task.Delay(500, token); continue; }

                // 每 5 秒保存一次截图，debug排查时启用即可
                //if (DateTime.Now.Second % 5 == 0)
                //{
                //  Cv2.ImWrite("debug_launcher.png", frame);
                // }

                // 启动器客户区实测 1296x736，与设计宽 1280 只差 1.25%；而标定坐标就是在当前窗口上量的，
                // 这点差值若真去缩放，ROI 会整体偏移十几像素反而更糟，所以 ±3% 内按 1:1 处理。
                double s = frame.Width / LauncherDesignWidth;
                if (Math.Abs(s - 1.0) < 0.03) s = 1.0;
                if (!sizeLogged)
                {
                    sizeLogged = true;
                    _log.LogInfo($"[监管器] 启动器客户区 {frame.Width}x{frame.Height}，缩放系数 {s:F2}");
                }

                // 按钮 ROI：更新/开始两个状态共用同一块区域
                var btnRoi = new Rect((int)(LauncherBtnRoi.X * s), (int)(LauncherBtnRoi.Y * s),
                                      (int)(LauncherBtnRoi.Width * s), (int)(LauncherBtnRoi.Height * s));
                var wideRoi = new Rect((int)(LauncherWideRoi.X * s), (int)(LauncherWideRoi.Y * s),
                                       (int)(LauncherWideRoi.Width * s), (int)(LauncherWideRoi.Height * s));

                if (wideRoi.Right > frame.Width || wideRoi.Bottom > frame.Height)
                {
                    await Task.Delay(500, token);
                    continue;
                }

                if (cooldown <= 0 && _btnTpl.Count > 0)
                {
                    // 更新优先：只要还看得到“更新游戏”就先点掉它，更新完按钮才会变成“开始游戏”
                    var updateHit = _btnTpl.Match(frame, btnRoi, LauncherButtonTemplateService.UpdateKey)
                                    ?? _btnTpl.Match(frame, wideRoi, LauncherButtonTemplateService.UpdateKey);
                    var startHit = _btnTpl.Match(frame, btnRoi, LauncherButtonTemplateService.StartKey)
                                   ?? _btnTpl.Match(frame, wideRoi, LauncherButtonTemplateService.StartKey);

                    if (updateHit is Rect up)
                    {
                        if (!config.AutoUpdateGame)
                        {
                            SetState(SupervisorState.Updating);
                            if ((DateTime.Now - _lastIdleLog).TotalSeconds > 10)
                            {
                                _lastIdleLog = DateTime.Now;
                                _log.LogWarning("[白银之城启动器] 检测到更新，自动更新未开启（去设置里打开「自动更新游戏」）");
                            }
                        }
                        else
                        {
                            ClickLauncher(lh, up);
                            _log.Log($"[白银之城启动器][{_router.CurrentDrive.ToConfigString()}]识别到「更新游戏」→ 点击更新（{up.Width}x{up.Height} @{up.X + up.Width / 2},{up.Y + up.Height / 2}）");
                            SetState(SupervisorState.Updating);
                            cooldown = 6;   // 6 拍 x 500ms = 3s，等按钮响应，避免连点
                        }
                    }
                    else if (startHit is Rect st)
                    {
                        if (!autoEnterGame)
                        {
                            if ((DateTime.Now - _lastIdleLog).TotalSeconds > 10)
                            {
                                _lastIdleLog = DateTime.Now;
                                _log.LogInfo("[白银之城启动器] 已就绪，但「自动进入游戏」未开启（设置里打开后会自动进）");
                            }
                        }
                        else
                        {
                            ClickLauncher(lh, st);
                            _log.Log($"[白银之城启动器][{_router.CurrentDrive.ToConfigString()}]识别到「进入游戏」→ 点击进入游戏（{st.Width}x{st.Height} @{st.X + st.Width / 2},{st.Y + st.Height / 2}）");
                            cooldown = 6;
                        }
                    }
                    else if ((DateTime.Now - _lastIdleLog).TotalSeconds > 10)
                    {
                        _lastIdleLog = DateTime.Now;
                        double us = _btnTpl.Score(frame, wideRoi, LauncherButtonTemplateService.UpdateKey);
                        double ss = _btnTpl.Score(frame, wideRoi, LauncherButtonTemplateService.StartKey);
                        _log.LogInfo($"[白银之城启动器] 未识别到按钮（宽区域内更新分 {us:F2} / 开始分 {ss:F2}），等待更新或加载…");
                    }
                }
                if (cooldown > 0) cooldown--;
                await Task.Delay(500, token);
            }
            return IntPtr.Zero;
        }

        private void ClickLauncher(IntPtr lh, Rect matchRect)
        {
            int x = matchRect.X + matchRect.Width / 2;
            int y = matchRect.Y + matchRect.Height / 2;
            NativeMethods.SetForegroundWindow(lh);
            // 启动器窗口不是 1080P 基准，matchRect 已是它的真实坐标，必须用不换算的入口
            _router.ClickClient(lh, x, y, true);
        }

        // ================================================================
        //                 游戏首屏 “CLICK TO START”
        // ================================================================

        /// <summary>
        /// 首屏流程（状态驱动，不假设玩家一定按固定顺序走）：
        ///   每一轮都从当前画面判断现在停在哪一步，任意环节都可能已经由玩家自己点过：
        ///     · 已经在游戏里（识别到 UID）→ 直接结束；
        ///     · 弹出「更新已完成，请重新启动游戏」确认框（Confirm_btn.png）→ 瞬时置顶点击确认 → 等游戏自动重启
        ///       （30 秒内没起来就重新唤醒启动器把全流程再走一遍）；
        ///     · 标题界面（Siver_Palace.bmp）→ 进标题模式；
        ///       · 若出现 CompilerLoading.bmp（正在加载编译器）→ 等它消失后再瞬时置顶抓帧找 CLICK TO START；
        ///       · 若 CompilerLoading.bmp 一直没出现、Siver_Palace.bmp 直接出现 → 点击 Logo 中心一次；
        ///     · 标题模式下【低频退避】瞬时置顶抓帧找 CLICK TO START（2s→4s→8s 封顶，每次约 120ms 立刻释放）；
        ///     · 找到 CLICK TO START → 置顶 + 物理点击 → 结束。
        ///   平时绝不碰窗口层级；只有命中 Logo / 命中 CLICK TO START / 关闭确认框时才瞬时置顶并立刻释放。
        /// 不设超时；已在游戏内或游戏窗口关闭即结束。
        /// </summary>
        private async Task ClickToStartIfPresentAsync(IntPtr gh, AppConfig config, CancellationToken token)
        {
            if (gh == IntPtr.Zero) return;
            if (!_btnTpl.Has(LauncherButtonTemplateService.ClickToStartKey))
            {
                _log.LogWarning($"[游戏首屏] 缺少 {LauncherButtonTemplateService.ClickToStartKey}.bmp，跳过 CLICK TO START");
                return;
            }
            if (!_btnTpl.Has(LauncherButtonTemplateService.ConfirmKey))
                _log.LogWarning($"[游戏首屏] 缺少 {LauncherButtonTemplateService.ConfirmKey}.png，更新完成确认框将无法自动点击");

            Interlocked.Increment(ref _firstScreenFlowCount);
            string mode = ScreenCapturer.NormalizeMode(config.CaptureMode);
            var curGh = gh;
            var sw = Stopwatch.StartNew();
            var lastLog = TimeSpan.FromSeconds(-10);
            bool titleMode = false;
            bool compilerLoadingVisible = false;   // 当前画面是否显示「正在加载编译器」
            bool sawCompilerLoading = false;       // 本轮首屏流程是否见过加载提示（区分"直接出 Logo"）
            bool logoDirectClicked = false;        // 未加载直接出 Logo 时只点一下
            int clickToStartAttempts = 0;          // CLICK TO START 已发出的物理点击次数（用于日志与确认重试）
            var lastForcedPeek = DateTime.MinValue;
            var nextPeekAt = DateTime.MinValue;   // 标题模式下一次「瞬时置顶抓帧」的时刻（退避 2s→4s→8s 封顶）
            int peekGapSec = 0;
            var lastConfirmClick = DateTime.MinValue;
            bool frameDumped = false;
            var lastRestoreWarn = DateTime.MinValue;
            bool waitingRestart = false;
            var restartWaitStart = DateTime.MinValue;
            IntPtr restartOldHwnd = IntPtr.Zero;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (_inGameConfirmed) { _log.LogInfo("[游戏首屏] 已确认进入游戏，停止等待"); return; }

                    // ---------- A) 点完确认后：等游戏自动重启（最多 30 秒，没起来就重新唤醒启动器走全流程） ----------
                    if (waitingRestart)
                    {
                        var live = FindGameWindowHandle();
                        bool restarted = live != IntPtr.Zero && (live != restartOldHwnd || !IsWindow(restartOldHwnd));
                        if (restarted)
                        {
                            waitingRestart = false;
                            curGh = live;
                            _latestGameHwnd = live;
                            titleMode = false;
                            compilerLoadingVisible = false;
                            sawCompilerLoading = false;
                            logoDirectClicked = false;
                            lastForcedPeek = DateTime.MinValue;
                            nextPeekAt = DateTime.MinValue;
                            peekGapSec = 0;
                            lastLog = TimeSpan.FromSeconds(-10);
                            frameDumped = false;
                            sw.Restart();
                            _log.Log($"[游戏首屏] 游戏已自动重启（新窗口 0x{live.ToInt64():X}），重新等待标题界面…");
                            try
                            {
                                // 截图引擎也跟着切到新窗口，后面主循环/巡检继续可用
                                int iv = int.TryParse(config.TriggerInterval, out int ms) ? Math.Clamp(ms, 10, 2000) : 50;
                                _gameService.StartCapture(live, config.CaptureMode, iv);
                            }
                            catch (Exception ex) { _log.LogWarning($"[游戏首屏] 重启后切换截图引擎失败：{ex.Message}"); }
                            continue;
                        }

                        if ((DateTime.Now - restartWaitStart).TotalSeconds >= RestartWaitSeconds)
                        {
                            _log.LogWarning($"[游戏首屏] 确认后 {RestartWaitSeconds} 秒内游戏没有启动，重新唤醒启动器走一遍流程…");
                            waitingRestart = false;
                            await RunStartupFlowAsync(config, token);   // 唤醒启动器 → 更新 → 进入游戏（会新开一轮首屏监听）
                            return;
                        }

                        await Task.Delay(500, token);
                        continue;
                    }

                    if (!IsWindow(curGh))
                    {
                        var live = FindGameWindowHandle();
                        if (live == IntPtr.Zero) { _log.LogInfo("[游戏首屏] 游戏窗口已关闭，停止等待"); return; }
                        curGh = live; _latestGameHwnd = live;
                    }

                    // 首屏流程运行期间同样不允许游戏窗口被最小化/隐藏
                    if (GameWindowVisibilityGuard.EnsureRestored(curGh)
                        && (DateTime.Now - lastRestoreWarn).TotalSeconds >= 3)
                    {
                        lastRestoreWarn = DateTime.Now;
                        _log.LogWarning("[游戏首屏] 运行期间游戏窗口被最小化/隐藏 → 已强制恢复显示");
                    }

                    // ---------- 常规抓帧：完全不动窗口层级 ----------
                    using var frame = _screen.Capture(curGh, mode);
                    if (frame == null || frame.Empty()) { await Task.Delay(400, token); continue; }

                    double s = frame.Width / LauncherButtonTemplateService.GameDesignWidth;
                    if (Math.Abs(s - 1.0) < 0.02) s = 1.0;
                    Rect Scaled(Rect r) => new((int)(r.X * s), (int)(r.Y * s), (int)(r.Width * s), (int)(r.Height * s));

                    // 首帧落盘一张，用来核对"抓进来的画面到底含不含标题栏/黑边"，排查坐标问题最直接
                    if (!frameDumped)
                    {
                        frameDumped = true;
                        try
                        {
                            var dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                            Directory.CreateDirectory(dir);
                            string fp = Path.Combine(dir, "first_frame.png");
                            Cv2.ImWrite(fp, frame);
                            _log.LogInfo($"[游戏首屏] 首帧已存 {fp}（{frame.Width}x{frame.Height}），可用来核对 ROI 是否对齐");
                        }
                        catch { }
                    }

                    // ---------- 0) 游戏界面认证：已经在游戏里（Uid.bmp / H_btu.bmp / 旧 uid 任一命中）→ 立刻结束，不再临时置顶 ----------
                    string? inGameBy = DetectInGame(frame);
                    if (inGameBy != null)
                    {
                        _inGameConfirmed = true;
                        _restartCount = 0;
                        SetState(SupervisorState.Running);
                        _log.Log($"[游戏首屏] 识别到玩家UID（{inGameBy}），游戏本体已启动，跳转实时触发");
                        await ResumePendingTasksAsync(config);
                        return;
                    }

                    // ---------- 1) 「更新已完成，请重新启动游戏」确认框（Confirm_btn）→ 点确认 ----------
                    Rect? confirm = null;
                    if (_btnTpl.Has(LauncherButtonTemplateService.ConfirmKey))
                    {
                        confirm = _btnTpl.Match(frame, Scaled(LauncherButtonTemplateService.ConfirmRoi),
                                                LauncherButtonTemplateService.ConfirmKey, 0.75);
                        if (confirm == null)
                            confirm = _btnTpl.MatchWholeFrameScaled(frame, LauncherButtonTemplateService.ConfirmKey,
                                        LauncherButtonTemplateService.GameDesignWidth, 0.72, out _);
                    }
                    if (confirm is Rect cf && (DateTime.Now - lastConfirmClick).TotalSeconds >= 3)
                    {
                        lastConfirmClick = DateTime.Now;
                        int cx = cf.X + cf.Width / 2, cy = cf.Y + cf.Height / 2;
                        _log.Log($"[游戏首屏] 识别到 {LauncherButtonTemplateService.ConfirmKey}（更新完成确认框，位置 {cf.X},{cf.Y} {cf.Width}x{cf.Height}）→ 置顶并点击确认 ({cx},{cy})");
                        if (ForceTopMostClick(curGh, cx, cy))
                        {
                            _log.Log($"[游戏首屏] 已点击确认，等待游戏自动重启（最多 {RestartWaitSeconds}s）…");
                            waitingRestart = true;
                            restartWaitStart = DateTime.Now;
                            restartOldHwnd = curGh;
                            titleMode = false;
                            continue;
                        }
                        _log.LogWarning("[游戏首屏] 确认框点击没落地，稍后重试");
                    }

                    // ---------- 1.5) 「正在加载编译器」（CompilerLoading.bmp）：出现时只等待它消失 ----------
                    // 加载编译器期间不做瞬时置顶抓帧，避免抢占画面或打断加载；消失后再继续后面的置顶抓帧。
                    bool compilerVisible = false;
                    if (_btnTpl.Has(LauncherButtonTemplateService.CompilerLoadingKey))
                    {
                        // 模板只有 57x17，按原分辨率全幅匹配（不做缩略）避免小字被缩没
                        var compilerHit = _btnTpl.MatchWholeFrameScaled(
                            frame, LauncherButtonTemplateService.CompilerLoadingKey,
                            LauncherButtonTemplateService.GameDesignWidth, 0.75, out _,
                            Math.Max(64, frame.Width));
                        compilerVisible = compilerHit != null;
                    }

                    if (compilerVisible)
                    {
                        if (!compilerLoadingVisible)
                        {
                            compilerLoadingVisible = true;
                            sawCompilerLoading = true;
                            lastLog = TimeSpan.FromSeconds(-10);
                            _log.Log($"[游戏首屏] 识别到 {LauncherButtonTemplateService.CompilerLoadingKey}.bmp（正在加载编译器）→ 等它消失后再瞬时置顶");
                        }
                    }
                    else if (compilerLoadingVisible)
                    {
                        compilerLoadingVisible = false;
                        nextPeekAt = DateTime.MinValue;   // 加载刚结束：立即做一次瞬时置顶抓帧
                        peekGapSec = 0;
                        lastLog = TimeSpan.FromSeconds(-10);
                        _log.Log($"[游戏首屏] {LauncherButtonTemplateService.CompilerLoadingKey}.bmp 已消失 → 开始瞬时置顶查找 CLICK TO START");
                    }

                    // ---------- 2) 找标题 Logo：ROI 优先，全画幅兜底 ----------
                    Rect? logo = _btnTpl.Match(frame, Scaled(LauncherButtonTemplateService.SplashRoi),
                                               LauncherButtonTemplateService.SplashKey, 0.75);
                    if (logo == null)
                        logo = _btnTpl.MatchWholeFrameScaled(frame, LauncherButtonTemplateService.SplashKey,
                                   LauncherButtonTemplateService.GameDesignWidth, 0.7, out _);

                    if (logo is Rect && !titleMode)
                    {
                        titleMode = true;
                        if (!compilerLoadingVisible)
                            nextPeekAt = DateTime.MinValue;   // 刚出现 Logo（没在加载编译器）：立刻瞬时置顶抓一帧
                        peekGapSec = 0;
                        lastLog = TimeSpan.FromSeconds(-10);
                        _log.Log($"[游戏首屏] 识别到 {LauncherButtonTemplateService.SplashKey}.bmp（标题 Logo），进入标题界面（已等 {sw.Elapsed.TotalSeconds:F0}s）");
                    }

                    // ---------- 3) 未出现 CompilerLoading、Siver_Palace 直接出现：点击 Logo 中心一次 ----------
                    if (logo is Rect lg && !compilerLoadingVisible && !sawCompilerLoading && !logoDirectClicked)
                    {
                        logoDirectClicked = true;
                        int lx = lg.X + lg.Width / 2, ly = lg.Y + lg.Height / 2;
                        _log.Log($"[游戏首屏] 未出现 {LauncherButtonTemplateService.CompilerLoadingKey}.bmp，{LauncherButtonTemplateService.SplashKey}.bmp 直接出现 → 点击 Logo 中心一次 ({lx},{ly})");
                        ForceTopMostClick(curGh, lx, ly);
                    }

                    // ---------- 4) 只有标题模式且不在加载编译器时才瞬时置顶抓帧（CLICK TO START 不置顶不渲染） ----------
                    //      加载阶段（CompilerLoading.bmp 显示中）不再按 2 秒定时置顶，而是等它消失后再置顶抓帧。
                    Mat? topFrame = null;
                    bool needPeek = !compilerLoadingVisible && (titleMode
                                    ? DateTime.Now >= nextPeekAt
                                    : (sw.Elapsed.TotalSeconds > 60 && (DateTime.Now - lastForcedPeek).TotalSeconds >= 20));
                    if (needPeek)
                    {
                        if (titleMode)
                        {
                            peekGapSec = peekGapSec <= 0 ? 2 : Math.Min(peekGapSec * 2, 8);
                            nextPeekAt = DateTime.Now.AddSeconds(peekGapSec);
                        }
                        else lastForcedPeek = DateTime.Now;
                        RaiseTopMost(curGh);
                        try
                        {
                            await Task.Delay(120, token);
                            topFrame = _screen.Capture(curGh, mode);
                        }
                        finally
                        {
                            LowerTopMost(curGh);      // 抓到就立刻释放，绝不长期置顶
                        }
                    }

                    // ---------- 5) 找 CLICK TO START ----------
                    Mat? probe = (topFrame != null && !topFrame.Empty()) ? topFrame : frame;
                    double sc = -1;
                    Rect? hit = null;
                    var roiCs = Scaled(LauncherButtonTemplateService.ClickToStartRoi);
                    hit = _btnTpl.Match(probe, roiCs, LauncherButtonTemplateService.ClickToStartKey, 0.75);
                    if (hit != null) sc = _btnTpl.Score(probe, roiCs, LauncherButtonTemplateService.ClickToStartKey);
                    else hit = _btnTpl.MatchWholeFrameScaled(probe, LauncherButtonTemplateService.ClickToStartKey,
                                LauncherButtonTemplateService.GameDesignWidth, 0.7, out sc);

                    if (hit is Rect h)
                    {
                        int x = h.X + h.Width / 2, y = h.Y + h.Height / 2;
                        _log.Log($"[游戏首屏] 识别到 CLICK TO START（分数 {sc:F2}，位置 {h.X},{h.Y} {h.Width}x{h.Height}，等了 {sw.Elapsed.TotalSeconds:F0}s）→ 置顶并点击图片中心 ({x},{y})");
                        if (ForceTopMostClick(curGh, x, y))
                        {
                            clickToStartAttempts++;
                            _log.Log($"[游戏首屏] 已发送第 {clickToStartAttempts} 次物理点击 CLICK TO START，等待画面切换…");
                            // 不再点完就退出：旧实现只要抢到前台就返回并结束监听，点击若没被游戏接收就会永远卡在标题界面。
                            // 这里延后一拍回到循环顶部：点成功的话下一轮 DetectInGame 会收尾；没成功就立刻重新置顶抓帧再点。
                            nextPeekAt = DateTime.MinValue;
                            peekGapSec = 0;
                            topFrame?.Dispose();
                            await Task.Delay(900, token);
                            continue;
                        }
                        _log.LogWarning("[游戏首屏] 本次物理点击没落地，稍后重试");
                    }
                    else if (sw.Elapsed - lastLog >= TimeSpan.FromSeconds(10))
                    {
                        lastLog = sw.Elapsed;
                        string stage = compilerLoadingVisible
                            ? $"检测到 {LauncherButtonTemplateService.CompilerLoadingKey}.bmp（正在加载编译器），等它消失"
                            : titleMode ? "已到标题界面，等 CLICK TO START" : "等标题 Logo（Siver_Palace）出现";
                        _log.LogInfo($"[游戏首屏] {stage}… 已等 {sw.Elapsed.TotalSeconds:F0}s，当前最高分 {sc:F2}（客户区 {(frame?.Width ?? 0)}x{(frame?.Height ?? 0)}）");
                        _log.LogInfo($"[游戏首屏] 标题界面瞬时置顶试探间隔 {peekGapSec}s（每次约 120ms，抓完立刻取消置顶）");
                    }

                    topFrame?.Dispose();
                    await Task.Delay(compilerLoadingVisible ? 400 : (titleMode ? 700 : 400), token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogWarning($"[游戏首屏] 等待 CLICK TO START 出错：{ex.Message}");
            }
            finally
            {
                Interlocked.Decrement(ref _firstScreenFlowCount);
            }
        }

        /// <summary>
        /// 游戏界面认证（已在游戏内）：任一命中即说明已经进入游戏，后续不要再强制临时置顶/点首屏。
        ///   · Nte_GameState 图集 uid（旧认证）
        ///   · Assets\Launcher\Uid.bmp   ROI 28,1036,66,40
        ///   · Assets\Launcher\H_btu.bmp ROI 253,13,61,76
        /// </summary>
        private string? DetectInGame(Mat frame)
        {
            if (frame == null || frame.Empty()) return null;
            double s = frame.Width / LauncherButtonTemplateService.GameDesignWidth;
            if (Math.Abs(s - 1.0) < 0.02) s = 1.0;
            Rect Sc(Rect r) => new((int)(r.X * s), (int)(r.Y * s), (int)(r.Width * s), (int)(r.Height * s));

            if (_tpl.MatchAny(frame, Sc(UidRoi), "uid", 0.75) != null) return "uid";

            if (_btnTpl.Has(LauncherButtonTemplateService.UidBadgeKey) &&
                _btnTpl.Match(frame, Sc(LauncherButtonTemplateService.UidBadgeRoi),
                              LauncherButtonTemplateService.UidBadgeKey, 0.75) != null)
                return $"{LauncherButtonTemplateService.UidBadgeKey}.bmp";

            if (_btnTpl.Has(LauncherButtonTemplateService.HomeBtnKey) &&
                _btnTpl.Match(frame, Sc(LauncherButtonTemplateService.HomeBtnRoi),
                              LauncherButtonTemplateService.HomeBtnKey, 0.75) != null)
                return $"{LauncherButtonTemplateService.HomeBtnKey}.bmp";

            return null;
        }
        /// <summary>找当前活着的游戏窗口；没有返回 Zero。</summary>
        private IntPtr FindGameWindowHandle()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameConstants.GameExe)))
                {
                    var h = _gameService.FindWindowForProcess(p.Id, GameConstants.GameWindowClass, GameConstants.GameWindowTitle);
                    if (h != IntPtr.Zero) return h;
                }
            }
            catch { }
            return IntPtr.Zero;
        }
        /// <summary>临时置顶（不激活、不改尺寸）。</summary>
        private static void RaiseTopMost(IntPtr hwnd)
            => NativeMethods.SetWindowPos(hwnd, NativeMethods.HwndTopMost, 0, 0, 0, 0,
                   NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);

        /// <summary>取消置顶。</summary>
        private static void LowerTopMost(IntPtr hwnd)
            => NativeMethods.SetWindowPos(hwnd, NativeMethods.HwndNoTopMost, 0, 0, 0, 0,
                   NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate);
        /// <summary>
        /// 点击链路（UE5 专用）：临时置顶 → 强制抢前台 → 物理点击 → 立刻取消置顶。
        /// 普通 SetForegroundWindow 常被前台锁拦掉（日志里的“置顶失败（前台锁/句柄失效）”），
        /// 所以这里用 ALT 解锁 + AttachThreadInput + BringWindowToTop + SwitchToThisWindow 反复试。
        /// </summary>
        private bool ForceTopMostClick(IntPtr hwnd, int clientX, int clientY)
        {
            RaiseTopMost(hwnd);              // 找到提示后先置顶一次
            try
            {
                if (!TryForceForeground(hwnd, 1500))
                {
                    _log.LogWarning("[游戏首屏] 第一次抢前台失败，再试一轮");
                    Thread.Sleep(250);
                    if (!TryForceForeground(hwnd, 1500))
                    {
                        _log.LogWarning("[游戏首屏] 抢不到前台，UE5 收不到物理点击，本次跳过");
                        return false;
                    }
                }

                // 抢到前台后再置顶一次，然后立刻物理点击（UE5 只认前台 + 真实鼠标，通用点击点不动）
                RaiseTopMost(hwnd);
                _log.Log($"[游戏首屏] 前台已确认，调用物理点击 ({clientX},{clientY})");
                bool clicked = _router.TryClickClient(hwnd, clientX, clientY, isLeft: true, allowWhenUserBusy: true);
                Thread.Sleep(150);
                if (!clicked)
                {
                    _log.LogWarning("[游戏首屏] 物理点击未发出（抢前台/坐标换算失败），本次按失败处理，稍后重试");
                    return false;
                }
                return true;
            }
            finally
            {
                LowerTopMost(hwnd);          // 点完立刻释放置顶
            }
        }

        /// <summary>强制把窗口变成前台：ALT 解锁 + 线程输入队列挂接 + 置顶 + 切换，带重试。</summary>
        private bool TryForceForeground(IntPtr hwnd, int timeoutMs)
        {
            if (hwnd == IntPtr.Zero) return false;
            if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (NativeMethods.GetForegroundWindow() == hwnd) return true;

                // 关键：先按一下 ALT，解除 Windows 的前台锁
                NativeMethods.keybd_event(NativeMethods.VkMenu, 0, 0, UIntPtr.Zero);
                NativeMethods.keybd_event(NativeMethods.VkMenu, 0, NativeMethods.KeyeventfKeyup, UIntPtr.Zero);

                uint fgThread = NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out _);
                uint myThread = NativeMethods.GetCurrentThreadId();
                bool attached = false;
                try
                {
                    if (fgThread != 0 && fgThread != myThread)
                        attached = NativeMethods.AttachThreadInput(myThread, fgThread, true);

                    NativeMethods.BringWindowToTop(hwnd);
                    NativeMethods.SetForegroundWindow(hwnd);
                    NativeMethods.SetActiveWindow(hwnd);
                }
                finally
                {
                    if (attached) NativeMethods.AttachThreadInput(myThread, fgThread, false);
                }

                if (NativeMethods.GetForegroundWindow() != hwnd)
                    NativeMethods.SwitchToThisWindow(hwnd, true);

                if (NativeMethods.GetForegroundWindow() == hwnd) return true;
                Thread.Sleep(90);
            }
            return NativeMethods.GetForegroundWindow() == hwnd;
        }


        // ================================================================
        //                  引擎循环巡检
        // ================================================================
        public async Task InspectGameFrameAsync(Mat frame, IntPtr gameHwnd, AppConfig config, CancellationToken token)
        {
            if (frame.Empty()) return;
            // 调用方可能传的是重启前的死句柄，换成监管器记录的最新活句柄
            gameHwnd = ResolveLiveHwnd(gameHwnd);
            if (gameHwnd == IntPtr.Zero) return;
            if (Interlocked.Exchange(ref _inspecting, 1) != 0) return;
            try
            {
                if (!_inGameConfirmed && DetectInGame(frame) is string inGameBy)
                {
                    _inGameConfirmed = true; _restartCount = 0;
                    SetState(SupervisorState.Running);
                    _log.Log($"[白银之城UE5][{_router.CurrentDrive.ToConfigString()}]识别到 {inGameBy}，成功进入游戏");
                    await ResumePendingTasksAsync(config);
                }

                if (!config.AutoReconnectEnabled) return;

                if ((DateTime.Now - _lastRetryClick).TotalSeconds > 3 &&
                    _tpl.MatchAny(frame, RetryRoi, "Nte_DisconnectReconnect_Retry") is Rect retry)
                {
                    _lastRetryClick = DateTime.Now;
                    _log.Log($"[白银之城UE5][物理点击]掉线点击重试");
                    SetState(SupervisorState.Reconnecting);

                    SetPendingResume();

                    try { OnLanesStop?.Invoke(); } catch { }

                    await TaskRuntimeRegistry.StopAllAsync(TimeSpan.FromSeconds(5));

                    ForcePhysicalClick(gameHwnd, retry.X + retry.Width / 2, retry.Y + retry.Height / 2);
                    _inGameConfirmed = false;
                }

                if (!_inGameConfirmed && (DateTime.Now - _lastEnterClick).TotalSeconds > 3 &&
                    _tpl.MatchAny(frame, EnterGameRoi, "Nte_EnterGame") is Rect enter)
                {
                    _lastEnterClick = DateTime.Now;
                    _log.Log($"[白银之城UE5][物理点击]点击进入游戏");
                    ForcePhysicalClick(gameHwnd, enter.X + enter.Width / 2, enter.Y + enter.Height / 2);
                    await Task.Delay(2500, token);
                }
            }
            finally { Interlocked.Exchange(ref _inspecting, 0); }
        }

        // ================================================================
        //              空闲心跳巡检（引擎停机后接管）
        // ================================================================
        public async Task InspectIdleFrameAsync(Mat frame, IntPtr hwnd, AppConfig config, CancellationToken token)
        {
            if (frame.Empty()) return;
            //传入最新句柄放弃已过时句柄
            hwnd = ResolveLiveHwnd(hwnd);
            if (hwnd == IntPtr.Zero) return;

            if (!_inGameConfirmed && DetectInGame(frame) is string inGameBy)
            {
                _inGameConfirmed = true; _restartCount = 0;
                SetState(SupervisorState.Running);
                _log.Log($"[守护][白银之城UE5][{_router.CurrentDrive.ToConfigString()}]识别到 {inGameBy}，成功进入游戏");
                await ResumePendingTasksAsync(config);
                return;
            }

            if (!config.AutoReconnectEnabled) return;

            if ((DateTime.Now - _lastRetryClick).TotalSeconds > 3 &&
                _tpl.MatchAny(frame, RetryRoi, "Nte_DisconnectReconnect_Retry") is Rect retry)
            {
                _lastRetryClick = DateTime.Now;
                _log.Log($"[守护][白银之城UE5][物理点击]掉线点击重试");
                SetState(SupervisorState.Reconnecting);
                ForcePhysicalClick(hwnd, retry.X + retry.Width / 2, retry.Y + retry.Height / 2);
                _inGameConfirmed = false;
                return;
            }

            if (!_inGameConfirmed && (DateTime.Now - _lastEnterClick).TotalSeconds > 3 &&
                _tpl.MatchAny(frame, EnterGameRoi, "Nte_EnterGame") is Rect enter)
            {
                _lastEnterClick = DateTime.Now;
                _log.Log($"[守护][白银之城UE5][物理点击]点击进入游戏");
                ForcePhysicalClick(hwnd, enter.X + enter.Width / 2, enter.Y + enter.Height / 2);
                await Task.Delay(2500, token);
            }
        }

        private void SetPendingResume()
        {
            var snap = TaskRuntimeRegistry.Snapshot();

            if (snap.Length == 0)
            {
                var kept = Volatile.Read(ref _pendingResume);
                if (kept != null && kept.Length > 0)
                    _log.LogInfo($"[守护] 后续检测无新任务，保留原账本（{kept.Length} 个待恢复）。");
                return;
            }

            var old = Interlocked.Exchange(ref _pendingResume, null)
                      ?? Array.Empty<TaskRuntimeRegistry.ITaskRuntime>();
            var merged = old.Union(snap).ToArray();

            Interlocked.Exchange(ref _pendingResume, merged);
            _log.LogWarning($"[守护] 已记账 {snap.Length} 个中断任务：{string.Join("、", snap.Select(t => t.TaskName))}（账本共 {merged.Length} 个）");
        }

        private TaskRuntimeRegistry.ITaskRuntime[] TakePendingResume() => Interlocked.Exchange(ref _pendingResume, null) ?? Array.Empty<TaskRuntimeRegistry.ITaskRuntime>();

        private async Task ResumePendingTasksAsync(AppConfig config)
        {
            var toResume = TakePendingResume();
            if (toResume.Length == 0) return;
            if (!config.AutoResumeTask)
            {
                _log.LogWarning($"[守护] 已中断 {toResume.Length} 个任务（自动恢复未开启）：{Names(toResume)}");
                return;
            }
            await Task.Delay(5000);
            _log.LogWarning($"[守护] 已回到游戏，自动恢复中断的任务：{Names(toResume)}");
            foreach (var t in toResume)
            {
                try
                {
                    if (t.TryStart()) _log.Log($"[守护] ✅ [{t.TaskName}] 已恢复运行（从任务开头干净重跑）。");
                    else _log.LogInfo($"[守护] [{t.TaskName}] 已在运行或启动失败，跳过。");
                }
                catch (Exception ex) { _log.LogError($"[守护] [{t.TaskName}] 恢复失败: {ex.Message}"); }
            }
        }

        private static string Names(TaskRuntimeRegistry.ITaskRuntime[] ts) => string.Join("、", ts.Select(t => t.TaskName));
        // █████████████████████████████████████████████████████████████████
        // 架构例外：此方法有意绕过 IInputRouter，禁止   _router.ClickWith()。
        // 
        // 原因：UE5/Qt 启动器窗口在更新/开始游戏阶段受前台锁保护，
        //       必须使用 AttachThreadInput + SetForegroundWindow + FakeForeground
        //       + 真实 mouse_event 才能穿透。走 IInputRouter → InputService 的
        //       ForceForeground 路径在实测中无法激活启动器窗口，导致无法进入游戏。
        // 
        // 适用场景：仅用于掉线重试/点击进入游戏这两个启动器交互点。
        // 替代方案：无。IInputRouter 所有驱动（Physical/General/Background）均无法
        //           满足 UE5 启动器前台穿透需求。
        // 
        // 如需修改，请先真机验证启动器点击穿透。反正我win11是没有办法点击穿透 你要修改自行斟酌~
        // █████████████████████████████████████████████████████████████████
        private void ForcePhysicalClick(IntPtr hwnd, int clientX, int clientY)
        {
            if (hwnd == IntPtr.Zero) return;

            // 传入的是 1920×1080 归一化帧上的匹配坐标，先换算成当前客户区物理坐标
            (clientX, clientY) = _renderCtx.TranslateNtePointer(clientX, clientY);

            NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
            Win32Input.KeyDown(KeyCode.Alt);
            NativeMethods.SetForegroundWindow(hwnd);
            Win32Input.KeyUp(KeyCode.Alt);
            Win32Input.FakeForeground(hwnd);
            Thread.Sleep(150);

            var pt = new POINT { X = clientX, Y = clientY };
            //  防盲点保险：坐标换算失败 = 句柄已死。
            // ClientToScreen 失败时 POINT 保持原值，客户端坐标会被当屏幕坐标用 → 乱点。
            // 宁可跳过本次点击（外层有 3s 重试机制会补上），绝不盲打。
            if (!ClientToScreen(hwnd, ref pt))
            {
                _log.LogWarning($"[监管器][物理点击] ClientToScreen 失败（句柄 0x{hwnd.ToInt64():X} 已失效），本次点击跳过");
                return;
            }

            GetCursorPos(out var oldPt);
            try
            {
                SetCursorPos(pt.X, pt.Y);
                Thread.Sleep(50);
                mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(50);
                mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(100);
            }
            finally
            {
                SetCursorPos(oldPt.X, oldPt.Y);
            }
        }

        public async Task<IntPtr?> RestartAfterCrashAsync(AppConfig config, CancellationToken token, bool fromIdleGuard = false)
        {
            if (++_restartCount > MaxRestartAttempts)
            {
                _log.LogError($"[监管器] 连续 {MaxRestartAttempts} 次重启失败，停止自动重启，请人工处理。");
                SetState(SupervisorState.Failed);
                return null;
            }

            SetState(SupervisorState.Restarting);
            _log.LogWarning($"[监管器] 检测到游戏进程退出，{RestartDelaySec}s 后执行第 {_restartCount}/{MaxRestartAttempts} 次自动重启…");

            SetPendingResume();
            try { OnLanesStop?.Invoke(); } catch { }
            await TaskRuntimeRegistry.StopAllAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(RestartDelaySec * 1000, token);

            // 只有"守护线程"触发的重启才需要
            // 工作流内部触发的重启（游戏运行中崩溃）时引擎本来就在跑，
            // 不能被 IsEngineRunning 条件误杀。
            if (fromIdleGuard && ShouldAbortRestart?.Invoke() == true)
            {
                _log.LogInfo("[监管器] 引擎已由用户接管，取消本次自动重启。");
                return null;
            }

            return await RunStartupFlowAsync(config, token);
        }
    }
}