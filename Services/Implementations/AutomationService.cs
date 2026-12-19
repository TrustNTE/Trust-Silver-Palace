using TrustSP.Models;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using TrustSP.Helpers;
using TrustSP.Services.Interfaces;
using TrustSP.Views.Windows;
using TrustSP.Services.Implementations;

namespace TrustSP.Services
{
    public partial class AutomationService : IAutomationContext
    {
        private readonly IGameService _gameService;
        private readonly LauncherService _launcherService;
        private readonly IConfigService _configService;
        private readonly ILogService _logService;
        private readonly IInputService _inputService;
        private readonly INteInteractionService _nteInteractionService;
        private readonly IInputRouter _router;
        private readonly ICoordinateMapper _coordMapper;
        private readonly NteRenderContextManager _nteRenderCtx;
        private readonly GameSupervisorService _supervisor;

        private readonly SemaphoreSlim _workflowLock = new(1, 1);
        private CancellationTokenSource? _cts;
        private CancellationTokenSource? _dispatchCts;
        private Task? _workflowTask;

        private readonly CancellationTokenSource _idleGuardCts = new();

        private volatile bool _captureEverStarted;
        private int _idleGuardStarted;
        private string? _lastLoggedClickMode;

        private DateTime _lastStaleWarnTime = DateTime.MinValue;
        private DateTime _engineStartUtc = DateTime.MinValue;
        private long _frameCount;
        private DateTime _lastHeartbeatUtc = DateTime.MinValue;
        private long _heartbeatBaseFrames;
        private long _heartbeatBaseCaptured;          // 心跳区间起始时的无人机抓帧数
        private long _heartbeatMaxFrameAgeMs;         // 心跳区间内取帧时画面的最大年龄

        private volatile bool _everBoundGame;
        private DateTime _lastUserEngineActionUtc = DateTime.MinValue;

        public event Action<string>? OnLogReceived;
        public event Action<bool>? OnRunningStateChanged;
        /// <summary>预览帧推送。参数：位图 + 该帧的截图时刻（Environment.TickCount64 毫秒），订阅方显示后调 ReportPreviewShown 回报以统计延迟。</summary>
        public event Action<BitmapSource, long>? OnFrameCaptured;
        public event Action? OnWindowBound;

        public IntPtr CurrentHwnd { get; private set; } = IntPtr.Zero;
        public bool IsPreviewWindowOpen { get; set; } = false;

        /// <summary>运行中切换截图引擎（设置页下拉框热切换入口）：立即生效，无需重启截图引擎。</summary>
        public void UpdateCaptureMode(string? rawMode) => _gameService.UpdateCaptureMode(rawMode);

        /// <summary>运行中修改「启动时窗口模式」开关或分辨率：立即缩放 / 还原游戏窗口，无需重启截图引擎。</summary>
        public void UpdateWindowMode() => _gameService.UpdateWindowMode();

        /// <summary>应用自定义窗口大小：即使截图引擎未运行，也会直接查找游戏窗口并调整。</summary>
        public bool ApplyCustomWindowSize(int width, int height) => _gameService.ApplyCustomWindowSize(width, height);

        // ===== 预览延迟统计：「截图时刻 → 预览窗口显示时刻」，心跳日志输出平均/最大值 =====
        private long _previewLatencySumMs;
        private long _previewLatencyMaxMs;
        private long _previewShownCount;

        /// <summary>预览窗口在 UI 线程显示出一帧后回报（shotAtMs = 该帧截图时刻，TickCount64 毫秒）。</summary>
        public void ReportPreviewShown(long shotAtMs)
        {
            if (shotAtMs <= 0) return;
            long latency = Environment.TickCount64 - shotAtMs;
            if (latency < 0) return;
            Interlocked.Add(ref _previewLatencySumMs, latency);
            Interlocked.Increment(ref _previewShownCount);
            long cur = Interlocked.Read(ref _previewLatencyMaxMs);
            while (latency > cur)
            {
                long seen = Interlocked.CompareExchange(ref _previewLatencyMaxMs, latency, cur);
                if (seen == cur) break;
                cur = seen;
            }
        }

        /// <summary>取走自上次调用以来的预览延迟统计文本并清零；区间内预览没有显示过任何帧时返回 null。</summary>
        public string? DrainPreviewLatencyText()
        {
            long n = Interlocked.Exchange(ref _previewShownCount, 0);
            if (n == 0) return null;
            long sum = Interlocked.Exchange(ref _previewLatencySumMs, 0);
            long max = Interlocked.Exchange(ref _previewLatencyMaxMs, 0);
            return $"预览延迟 平均 {sum / Math.Max(1, n)} ms / 最大 {max} ms";
        }

        public GameSupervisorService Supervisor => _supervisor;
        /// <summary>
        /// 引擎停止时统一清场钩子（由 App 启动时装配）：取消/终止所有正在执行的自动化任务
        /// （任务模块、自动副本、宏回放、录制、调度器、JS 脚本、咖啡工坊、捕鱼、一键兑换）。
        /// 由 AutomationService 统一触发，避免各任务只依赖自己的取消令牌而引擎停止后仍在操作。
        /// </summary>
        public Action? StopDependentJobs { get; set; }
        public NteGameStateTemplateService GameStateTemplates => _gameStateTemplates;
        public bool IsEngineRunning => _cts is { IsCancellationRequested: false };
        public bool IsEngineBusy => _workflowLock.CurrentCount == 0;

        private readonly NteGameStateTemplateService _gameStateTemplates;
        private Mat? _latestFrame;
        private readonly object _frameLock = new();

        private int _lastTrackedW, _lastTrackedH;
        private double _lastTrackedDpi = 1.0;
        private DateTime _lastResizeLogAt = DateTime.MinValue;
        private int _isBizRunning = 0;
        private int _isUiRunning = 0;
        // UI 预览推送限流时间戳(Environment.TickCount,仅引擎主循环线程读写)。
        // 引擎帧率(TriggerInterval 最小 10ms=100fps)远超预览显示需要，全量推送会造成
        // 每帧 8MB 托管数组(MatToBitmapSource)的 LOH 分配风暴 → GC 频繁暂停 → 整窗 UI 冻结。
        private int _lastUiPushTick = -100000;
        private readonly NteWordFTemplateService _wordFTemplates;
        private readonly IOcrService _ocrService;

        public AutomationService(
            IGameService gameService, LauncherService launcherService, IConfigService configService,
            ILogService logService, IInputService inputService, INteInteractionService nteInteractionService,
            IInputRouter router, ICoordinateMapper coordMapper,
            NteRenderContextManager nteRenderCtx, GameSupervisorService supervisor, NteGameStateTemplateService gameStateTemplates,
            IOcrService ocrService)
        {
            _gameService = gameService;
            _launcherService = launcherService;
            _configService = configService;
            _logService = logService;
            _inputService = inputService;
            _nteInteractionService = nteInteractionService;
            _router = router;
            _coordMapper = coordMapper;
            _nteRenderCtx = nteRenderCtx;
            _supervisor = supervisor;
            _gameStateTemplates = gameStateTemplates;
            _ocrService = ocrService;
            _wordFTemplates = new NteWordFTemplateService(logService);

            _logService.OnLogReceived += (msg) => OnLogReceived?.Invoke(msg);

            _supervisor.ShouldAbortRestart = () =>
                IsEngineRunning
                || _workflowLock.CurrentCount == 0
                || (DateTime.UtcNow - _lastUserEngineActionUtc).TotalSeconds < 30;
        }

        private void LogClickModeIfChanged(string? mode)
        {
            if (string.IsNullOrWhiteSpace(mode) || mode == _lastLoggedClickMode) return;
            _lastLoggedClickMode = mode;
            _logService.LogInfo($"[输入] 已启用【{mode}】");
        }
        public (int Px, int Py) MapLogical(int lx, int ly) => _coordMapper.LogicalToClient(CurrentHwnd, lx, ly);

        public void ClickLogical(IntPtr hwnd, int lx, int ly, bool isLeft = true)
        {
            var (px, py) = _coordMapper.LogicalToClient(hwnd, lx, ly);
            _nteInteractionService.NteClick(hwnd, px, py, isLeft);
        }

        /// <summary>
        /// 取引擎主循环最近发布的一帧（1080P 标准帧的独立副本，调用方负责 Dispose）。
        /// 主循环每轮主动截图后立刻发布，所以这张图的年龄 ≈ 它被发布到现在的间隔（最多一个主循环节拍 + 业务自身耗时）。
        /// 业务轮询时用它即可；需要"此刻必定是新截图"的场景（如工具抓图）走 IGameService.CaptureFrame()。
        /// </summary>
        public Mat? GetLatestFrame() { lock (_frameLock) return _latestFrame?.Clone(); }

        public bool TryGetClientRegion(out int x, out int y, out int w, out int h, out double dpiScale)
        {
            x = y = w = h = 0; dpiScale = 1.0;
            if (CurrentHwnd == IntPtr.Zero) return false;
            if (!Win32Input.GetClientRect(CurrentHwnd, out var rc)) return false;
            var pt = new Win32Input.POINT { X = 0, Y = 0 };
            if (!Win32Input.ClientToScreen(CurrentHwnd, ref pt)) return false;
            x = pt.X; y = pt.Y; w = rc.Right - rc.Left; h = rc.Bottom - rc.Top;
            dpiScale = Win32Input.GetDpiForWindow(CurrentHwnd) / 96.0;
            return w > 0 && h > 0;
        }
    }
}
