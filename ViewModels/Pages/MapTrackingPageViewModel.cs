using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using System;
using TrustSP.Models;
using TrustSP.Models.Heading;
using TrustSP.Models.Position;
using TrustSP.Services;
using TrustSP.Services.Interfaces;
using TrustSP.ViewModels.Windows;

namespace TrustSP.ViewModels.Pages
{
    /// <summary>
    /// 地图追踪页 ViewModel：抓包定位 / 小地图朝向识别 / 小地图取值预览。
    /// 本轮按方案将"小地图匹配大地图"替换为"小地图朝向"（IHeadingService 注入）；
    /// IMapMatchService 保留，仅用于按矩形 ROI 裁剪小地图画面（ExtractRegion）。
    /// </summary>
    public partial class MapTrackingPageViewModel : ObservableObject, IDisposable
    {
        private readonly IConfigService _configService;
        private readonly IWindowService _windowService;
        private readonly AutomationService _automationService;
        private readonly IMapMatchService _mapMatchService;
        private readonly ILogService _logService;
        private readonly IPositionService _positionService;
        private readonly IHeadingService _headingService;
        private readonly IDispatcherService _dispatcherService;
        private MapMatchDebugWindowViewModel? _positionMapVm;
        private MinimapPreviewWindowViewModel? _minimapPreviewVm;

        public AppConfig Config { get; }

        // ========= 抓包定位模块属性（不变） =========
        [ObservableProperty]
        private bool _isPositionCaptureEnabled;

        [ObservableProperty]
        private string _positionStatus = "等待启动";

        [ObservableProperty]
        private string _positionCoordinates = "X: -, Y: -, Z: -";

        // ========= 录制追踪卡片展开状态（路线走位入口）=========
        [ObservableProperty]
        private bool _isPathTrackingExpanded;

        // ========= 小地图朝向模块属性 =========
        [ObservableProperty]
        private bool _isHeadingDetectionEnabled;

        [ObservableProperty]
        private string _headingStatus = "等待启动";

        [ObservableProperty]
        private string _headingDegreesText = "—";

        [ObservableProperty]
        private string _headingConfidenceText = "置信度 -";

        public MapTrackingPageViewModel(
            IConfigService configService,
            IWindowService windowService,
            AutomationService automationService,
            IMapMatchService mapMatchService,
            ILogService logService,
            IPositionService positionService,
            IHeadingService headingService,
            IDispatcherService dispatcherService)
        {
            _configService = configService;
            _windowService = windowService;
            _automationService = automationService;
            _mapMatchService = mapMatchService;
            _logService = logService;
            _positionService = positionService;
            _headingService = headingService;
            _dispatcherService = dispatcherService;
            Config = _configService.Load();
            _automationService.OnRunningStateChanged += OnAutomationRunningStateChanged;
            _positionService.PositionChanged += OnPositionChanged;
            _positionService.StatusChanged += OnPositionStatus;
            _headingService.HeadingChanged += OnHeadingChanged;
            _headingService.StatusChanged += OnHeadingStatus;
        }

        // ========= 抓包定位（不变） =========
        private void OnPositionStatus(string text)
        {
            _dispatcherService.BeginInvoke(() => PositionStatus = text);
        }

        private void OnPositionChanged(PositionSample sample)
        {
            _dispatcherService.BeginInvoke(() =>
            {
                PositionCoordinates = $"X: {sample.X:F0}, Y: {sample.Y:F0}, Z: {sample.Z:F0}";
                PositionStatus = $"已定位 · {sample.AreaName} · w={sample.Width} · 帧 {_positionService.FrameCount}";
                if (_positionMapVm == null)
                {
                    _positionMapVm = new MapMatchDebugWindowViewModel(_dispatcherService);
                    _windowService.ShowMapMatchDebugWindow(_positionMapVm);
                }
                _positionMapVm.UpdateMarker(sample.MapPx, sample.MapPy);
                PushLatestHeadingToMap();
            });
        }

        /// <summary>
        /// 把最近一次小地图朝向推给地图窗口（照 TrustNTE MapTrackingPageViewModel.PushLatestHeading）。
        /// 收到定位帧或刚打开窗口时补推一次，窗口无需等下一拍 HeadingChanged 才摆正箭头。
        /// </summary>
        private void PushLatestHeadingToMap()
        {
            var latest = _headingService.Latest;
            if (latest != null)
                _positionMapVm?.UpdateHeading(latest.HeadingDegrees);
        }

        partial void OnIsPositionCaptureEnabledChanged(bool value)
        {
            if (value)
            {
                try
                {
                    _positionService.Acquire("MapPage");   // 租约 +1（幂等）
                    PositionStatus = "抓包已启动，正在探测 prefix/端口…";
                }
                catch (Exception ex)
                {
                    PositionStatus = $"启动失败: {ex.Message}";
                    IsPositionCaptureEnabled = false;
                    _logService.LogWarning($"[抓包定位] 启动失败: {ex.Message}");
                }
            }
            else
            {
                _positionService.Release("MapPage");
                // 不再越权释放 Engine 租约：抓包开关（启动页「同时启用抓包工具」）是唯一真相源，
                // 若开关仍为「启用」，抓包继续；要停请切开关，避免"开关=启用但实际已停"的状态不一致。
                PositionStatus = _positionService.IsRunning ? "已关闭本页抓包（启动页开关仍启用，抓包继续）" : "已停止";
                _positionMapVm?.ClearMarker();
            }
        }

        [RelayCommand]
        private void OpenPositionMap()
        {
            _positionMapVm ??= new MapMatchDebugWindowViewModel(_dispatcherService);
            _windowService.ShowMapMatchDebugWindow(_positionMapVm);
            var latest = _positionService.Latest;
            if (latest != null)
                _positionMapVm.UpdateMarker(latest.MapPx, latest.MapPy);
            PushLatestHeadingToMap();   // 打开即用最近朝向初始化镜头标记，无需等下一帧
        }

        // ========= 小地图朝向 =========
        private void OnHeadingChanged(HeadingResult r)
        {
            _dispatcherService.BeginInvoke(() =>
            {
                HeadingDegreesText = $"{r.HeadingDegrees:F1}°";
                HeadingConfidenceText = $"置信度 {r.Confidence:F2}";
                HeadingStatus = "实时识别中";

                // 把小地图朝向推给大地图镜头标记（窗口打开时才推，VM 内部自行换算旋转角）。
                _positionMapVm?.UpdateHeading(r.HeadingDegrees);

                // 「查看朝向」实时预览：朝向服务每帧识别成功时，同步取一帧画框推给预览窗口。
                if (_minimapPreviewVm is { IsWindowOpen: true, IsLivePreview: true })
                    PushAnnotatedFrame(r);
            });
        }

        /// <summary>
        /// 实时预览推帧：按当前配置从最新帧裁小地图，用本次识别结果画箭头框+朝向线，推给预览窗口。
        /// 与「查看朝向」单次路径共用同一套标注逻辑；失败只更新状态，不打断预览窗口。
        /// </summary>
        private void PushAnnotatedFrame(HeadingResult r)
        {
            var cfg = Config.MapMatch;
            using var frame = _automationService.GetLatestFrame();
            if (frame == null || frame.Empty()) return;
            using var minimap = _mapMatchService.ExtractRegion(
                frame, cfg.MinimapRoiX, cfg.MinimapRoiY, cfg.MinimapRoiWidth, cfg.MinimapRoiHeight, false);
            if (minimap == null || minimap.Empty()) return;

            using var annotated = minimap.Clone();
            annotated.Rectangle(new Rect(cfg.ArrowRoiX - cfg.MinimapRoiX, cfg.ArrowRoiY - cfg.MinimapRoiY,
                cfg.ArrowRoiWidth, cfg.ArrowRoiHeight), Scalar.Yellow, 1);
            annotated.Rectangle(r.ArrowBounds, Scalar.Red, 2);
            var rad = r.HeadingDegrees * Math.PI / 180.0;
            var len = Math.Max(30, r.ArrowBounds.Width);
            var center = new Point((int)r.ArrowCenter.X, (int)r.ArrowCenter.Y);
            annotated.Line(center,
                new Point((int)(center.X + Math.Sin(rad) * len), (int)(center.Y - Math.Cos(rad) * len)),
                Scalar.Red, 2);
            annotated.Circle(center, 3, Scalar.Red, -1);

            _minimapPreviewVm?.UpdateSample(annotated,
                $"实时 · 朝向 {r.HeadingDegrees:F1}°｜置信度 {r.Confidence:F2}", cfg.PreviewZoom);
        }

        private void OnHeadingStatus(string text)
        {
            _dispatcherService.BeginInvoke(() => HeadingStatus = text);
        }

        partial void OnIsHeadingDetectionEnabledChanged(bool value)
        {
            if (value)
            {
                if (_automationService.CurrentHwnd == IntPtr.Zero)
                {
                    HeadingStatus = "失败: 请先开启截图器";
                    IsHeadingDetectionEnabled = false;
                    return;
                }
                HeadingStatus = "检测中...";
                HeadingDegreesText = "—";
                HeadingConfidenceText = "置信度 -";
                _headingService.Start();
            }
            else
            {
                if (_headingService.IsRunning) _headingService.Stop();
                // 关朝向开关即停实时跟随（窗口保留最后一帧，不强制关闭）
                if (_minimapPreviewVm != null) _minimapPreviewVm.IsLivePreview = false;
                HeadingStatus = "已停止";
            }
        }

        /// <summary>
        /// 「查看朝向」：打开预览窗口窗口并进入实时跟随——自动开启朝向检测（复用服务 100ms 循环），
        /// 每次识别成功即在窗口画箭头框+朝向线刷新。关窗口 / 关朝向开关 / 停截图器即停。
        /// </summary>
        [RelayCommand]
        private void DetectHeadingOnce()
        {
            var cfg = Config.MapMatch;
            if (_automationService.CurrentHwnd == IntPtr.Zero)
            {
                HeadingStatus = "失败: 请先开启截图器";
                _logService.LogWarning("[小地图朝向] 查看朝向失败: 截图器未开启");
                return;
            }

            // 确保朝向检测在跑（实时刷新的帧源）；VM 的开关属性与之一致。
            if (!IsHeadingDetectionEnabled)
            {
                IsHeadingDetectionEnabled = true;   // 触发 OnIsHeadingDetectionEnabledChanged → 服务 Start
            }

            // 打开预览窗口窗口并置实时模式。
            _minimapPreviewVm ??= new MinimapPreviewWindowViewModel(_dispatcherService);
            _minimapPreviewVm.IsLivePreview = true;
            _windowService.ShowMinimapPreviewWindow(_minimapPreviewVm);

            // 立即推一帧：已有识别结果就用它画，没有就先裁原始小地图，避免窗口空等首帧。
            using var firstFrame = _automationService.GetLatestFrame();
            if (firstFrame == null || firstFrame.Empty())
            {
                HeadingStatus = "失败: 未取到游戏画面";
                _logService.LogWarning("[小地图朝向] 查看朝向失败: 统一帧槽无可用帧");
                return;
            }
            using var firstMinimap = _mapMatchService.ExtractRegion(
                firstFrame, cfg.MinimapRoiX, cfg.MinimapRoiY, cfg.MinimapRoiWidth, cfg.MinimapRoiHeight, false);
            if (firstMinimap == null || firstMinimap.Empty())
            {
                HeadingStatus = "失败: 小地图 ROI 参数非法或越界";
                return;
            }
            var latest = _headingService.Latest;
            // 服务是单例、Start 不清 Latest；2 秒外的结果视为上次会话残留，不当首次结果显示。
            if (latest != null && DateTime.Now - latest.Timestamp > TimeSpan.FromSeconds(2)) latest = null;
            if (latest != null)
            {
                PushAnnotatedFrame(latest);
                HeadingStatus = $"识别成功 · 朝向 {latest.HeadingDegrees:F1}°";
                HeadingDegreesText = $"{latest.HeadingDegrees:F1}°";
                HeadingConfidenceText = $"置信度 {latest.Confidence:F2}";
            }
            else
            {
                _minimapPreviewVm.UpdateSample(firstMinimap,
                    $"等待首次识别…｜小地图 ROI ({cfg.MinimapRoiX},{cfg.MinimapRoiY},{cfg.MinimapRoiWidth}×{cfg.MinimapRoiHeight})｜箭头 ROI ({cfg.ArrowRoiX},{cfg.ArrowRoiY},{cfg.ArrowRoiWidth}×{cfg.ArrowRoiHeight})", cfg.PreviewZoom);
                HeadingStatus = "检测中，等待首次识别…";
            }
        }

        private void OnAutomationRunningStateChanged(bool isRunning)
        {
            if (!isRunning && IsHeadingDetectionEnabled)
            {
                _dispatcherService.Invoke(() => { IsHeadingDetectionEnabled = false; });
            }
        }

        // ========= 小地图预览（不变） =========
        /// <summary>
        /// 打开小地图预览：按当前配置的取值圆心/半径从最新帧裁取小地图取值区，
        /// 可选保存采样图，并在预览窗口展示。
        /// </summary>
        [RelayCommand]
        private void OpenMinimapPreview()
        {
            var cfg = Config.MapMatch;
            // 「小地图预览」是静态单图：若实时跟随开着则停掉，避免下一帧把静态图冲掉。
            if (_minimapPreviewVm != null) _minimapPreviewVm.IsLivePreview = false;
            _logService.LogInfo($"[地图追踪] 小地图预览 | 小地图ROI=({cfg.MinimapRoiX},{cfg.MinimapRoiY},{cfg.MinimapRoiWidth}×{cfg.MinimapRoiHeight}) 箭头ROI=({cfg.ArrowRoiX},{cfg.ArrowRoiY},{cfg.ArrowRoiWidth}×{cfg.ArrowRoiHeight}) | 保存采样={cfg.SaveMinimapSamples}");
            if (_automationService.CurrentHwnd == IntPtr.Zero)
            {
                HeadingStatus = "失败: 请先开启截图器";
                _logService.LogWarning("[地图追踪] 小地图预览失败: 截图器未开启");
                return;
            }
            using var frame = _automationService.GetLatestFrame();
            if (frame == null || frame.Empty())
            {
                HeadingStatus = "失败: 未取到游戏画面";
                _logService.LogWarning("[地图追踪] 小地图预览失败: 统一帧槽无可用帧（引擎未就绪或画面为空）");
                return;
            }
            using var sample = _mapMatchService.ExtractRegion(
                frame, cfg.MinimapRoiX, cfg.MinimapRoiY, cfg.MinimapRoiWidth, cfg.MinimapRoiHeight, cfg.SaveMinimapSamples);
            if (sample == null || sample.Empty())
            {
                HeadingStatus = "失败: 小地图 ROI 参数非法或越界";
                return;
            }
            _minimapPreviewVm ??= new MinimapPreviewWindowViewModel(_dispatcherService);
            _minimapPreviewVm.UpdateSample(sample, $"小地图 ROI ({cfg.MinimapRoiX},{cfg.MinimapRoiY},{cfg.MinimapRoiWidth}×{cfg.MinimapRoiHeight})｜尺寸 {sample.Width}x{sample.Height}｜缩放 {cfg.PreviewZoom}x", cfg.PreviewZoom);
            _windowService.ShowMinimapPreviewWindow(_minimapPreviewVm);
            HeadingStatus = "已取值（详见预览窗口）";
        }

        public void Dispose()
        {
            _automationService.OnRunningStateChanged -= OnAutomationRunningStateChanged;
            _positionService.PositionChanged -= OnPositionChanged;
            _positionService.StatusChanged -= OnPositionStatus;
            _headingService.HeadingChanged -= OnHeadingChanged;
            _headingService.StatusChanged -= OnHeadingStatus;
            // 两个服务均为 DI 单例，生命周期归容器；本 VM 只释放自己的租约（Release 幂等）
            _positionService.Release("MapPage");
            if (_headingService.IsRunning) _headingService.Stop();
            _windowService.CloseMapMatchDebugWindow();
            _windowService.CloseMinimapPreviewWindow();
        }
    }
}