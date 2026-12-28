using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TrustSP.Helpers;

namespace TrustSP.ViewModels.Pages
{
    public partial class StartPageViewModel
    {
        [ObservableProperty] private string _fpsText = "0 FPS";
        private int _frameCount = 0;
        private DispatcherTimer? _fpsTimer;

        public System.Collections.ObjectModel.ObservableCollection<string> CaptureModes { get; } =
            new(Services.Game.ScreenCapturer.EngineDisplayNames);

        [ObservableProperty] private string _selectedCaptureMode = Services.Game.ScreenCapturer.EngineDisplayNames[0];

        [ObservableProperty] private bool _showPreviewWindow;
        [ObservableProperty] private BitmapSource? _screenSource;
        [ObservableProperty] private string _previewButtonText = TranslationService.Instance["打开预览"];

        public Visibility PreviewPlaceholderVisibility => (!IsRunning || ScreenSource == null) ? Visibility.Visible : Visibility.Collapsed;

        private bool _isMaskShowing = false;
        private DispatcherTimer? _maskTimer;
        [ObservableProperty] private string _maskBtnText = TranslationService.Instance["打开日志遮罩"];

        private bool _isLogWindowOpen = false;

        // 预览只显示最新一帧（不排队、不积压）：UI 线程忙时，等待上屏的帧会被更新的帧直接覆盖
        private int _isRendering = 0;
        private BitmapSource? _pendingPreviewFrame;
        private long _pendingPreviewShotAtMs;

        // ================= 画中画窗口 =================
        // 截图引擎运行中、游戏切到后台时，在桌面置顶显示游戏画面；回到游戏自动隐藏。
        [ObservableProperty] private bool _isPipEnabled;
        [ObservableProperty] private int _selectedPipPositionIndex = 1;   // 0=左下 1=右下 2=左上 3=右上

        /// <summary>画中画当前是否显示在桌面上（后台线程的预览帧入口会读，需 volatile）。</summary>
        private volatile bool _pipVisible = false;
        private DateTime? _pipBackgroundSince;          // 游戏离开前台的起始时刻（用于延迟显示，避免快速切换时闪烁）
        private bool _pipEngineNotified;                // 本次引擎运行是否已打印过提示
        private DispatcherTimer? _pipTimer;
        private const int PipShowDelayMs = 500;

        // ================= 启动时窗口模式 =================
        // 启动截图引擎时把游戏切换为窗口模式并缩放到所选分辨率；停止引擎/退出软件时还原原始窗口。
        public static readonly string[] WindowResolutionPresets = { "1280×720", "1600×900", "1920×1080", "2560×1440", "3840×2160" };
        public ObservableCollection<string> WindowResolutionOptions { get; } = new(WindowResolutionPresets);
        private bool _suppressWindowResolutionApply;
        public const string DefaultWindowResolution = "1920×1080";

        [ObservableProperty] private bool _isWindowModeEnabled = true;
        [ObservableProperty] private string _selectedWindowResolution = DefaultWindowResolution;

        /// <summary>预览帧是否有人看：预览窗口或画中画任一在显示时，引擎才需要生成预览帧。</summary>
        private bool PreviewDemand => ShowPreviewWindow || _pipVisible;

        public Visibility PipPlaceholderVisibility => ScreenSource == null ? Visibility.Visible : Visibility.Collapsed;
        public string PipTitleText => TranslationService.Instance["游戏画面（后台画中画）"];

        private void InitializeCapture()
        {
            // 从配置中恢复上次选择的截图引擎。
            // 按引擎名换成当前编号的显示名：旧配置里的旧编号（如 "① PrintWindow"）会显示成现在的 "② PrintWindow"，
            // 引擎本身不变；下面的 Changed 回调会把新写法存回配置。
            if (!string.IsNullOrWhiteSpace(_config.CaptureMode))
            {
                SelectedCaptureMode = Services.Game.ScreenCapturer.ModeDisplayName(_config.CaptureMode);
            }
            SelectedCaptureWithEngine = _config.StartCaptureWithEngine ? "启用" : "禁用";   // 新增：恢复「同时启用抓包工具」下拉框
            // 画中画：恢复开关与显示位置
            IsPipEnabled = _config.PipEnabled;
            SelectedPipPositionIndex = Math.Clamp(_config.PipPosition, 0, 3);

            // 启动时窗口模式：恢复开关与分辨率（非法/旧配置回退默认 1920×1080）
            IsWindowModeEnabled = _config.WindowModeOnStart;
            SelectedWindowResolution = NormalizeWindowResolution(_config.WindowResolution);
            _config.WindowResolution = SelectedWindowResolution;
            _pipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _pipTimer.Tick += (_, _) => UpdatePipVisibility();
            _pipTimer.Start();

            // 旧配置名兼容迁移（极其重要，防止老用户配置静默变空）
            if (_config.MouseDriveType == "通用点击")
                _config.MouseDriveType = "通用点击";
        }
        // ================= 同时启用抓包工具 =================

        public string[] CaptureWithEngineOptions { get; } = { "启用", "禁用" };

        [ObservableProperty]
        private string _selectedCaptureWithEngine = "启用";

        partial void OnSelectedCaptureWithEngineChanged(string value)
        {
            if (_isInitializing) return;
            SaveCurrentConfig();
            _logService.Log($"[设置] 同时启用抓包工具：{value}（实时生效，无需重启截图引擎）");
            ApplyCaptureWithEngineSwitch(value == "启用", "开关切为" + value);
        }

        partial void OnSelectedCaptureModeChanged(string value)
        {
            _config.CaptureMode = value;
            SaveCurrentConfig();
            if (_isInitializing) return;

            // 引擎运行中：热切换截图通道，下一帧立即按新模式抓取（无需重启截图引擎）
            if (IsRunning)
            {
                _automationService.UpdateCaptureMode(value);
            }

            string engine = Services.Game.ScreenCapturer.DescribeEngine(value);
            _logService.Log(IsRunning
                ? $"[设置] {engine}截图引擎已生效"
                : $"[设置] {engine}截图引擎已切换（下次启动引擎时生效）");

            // BitBlt/DWM 读的是 GDI 重定向表面；Win11「窗口游戏优化」会把游戏升级为
            // 翻转模型呈现，这两档就只截到第一帧 —— 选中时确保兼容项已写入。
            var normalized = Services.Game.ScreenCapturer.NormalizeMode(value);
            if (normalized is "BitBlt" or "DWM")
            {
                bool ok = Services.Game.Capture.BitBltRegistryHelper.TrySetDirectXUserGlobalSettings();
                _logService.LogCapture(ok
                    ? "[截图引擎] BitBlt/DWM 读取的是窗口重定向表面：已写入 Win11 窗口优化兼容项（SwapEffectUpgradeEnable=0），★必须重启游戏后才会持续出帧；重启游戏后仍只有一帧，说明该游戏为原生翻转呈现，请改用 ① WGC"
                    : "[截图引擎] Win11 窗口优化兼容项写入失败（权限/注册表异常），BitBlt/DWM 可能只截到第一帧，请改用 ① WGC");
            }
        }

        private void InitializeFpsTimer()
        {
            _fpsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _fpsTimer.Tick += (s, e) =>
            {
                if (IsRunning) { FpsText = $"{_frameCount} FPS"; _frameCount = 0; }
                else { FpsText = "0 FPS"; }
            };
            _fpsTimer.Start();
        }

        private void DisposeCapture()
        {
            _fpsTimer?.Stop();
            _maskTimer?.Stop();
            _pipTimer?.Stop();
            _pipTimer = null;
            SetPipVisible(false);
            _windowService.CloseLogWindow();
            _windowService.ClosePreviewWindow();
            _windowService.HideOverlayWindow();
        }

        // ================= 画中画：显示 / 隐藏 =================

        /// <summary>前台检查（UI 线程，每 100ms）：游戏不在前台且持续一小段时间 → 显示画中画；回到游戏 → 立即隐藏。</summary>
        private void UpdatePipVisibility()
        {
            bool shouldShow = false;
            if (IsRunning && IsPipEnabled)
            {
                IntPtr hwnd = _automationService.CurrentHwnd;
                if (hwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() != hwnd)
                {
                    _pipBackgroundSince ??= DateTime.UtcNow;
                    shouldShow = (DateTime.UtcNow - _pipBackgroundSince.Value).TotalMilliseconds >= PipShowDelayMs;
                }
                else
                {
                    _pipBackgroundSince = null;
                }
            }
            else
            {
                _pipBackgroundSince = null;
                _pipEngineNotified = false;   // 每次引擎运行各提示一次
            }
            SetPipVisible(shouldShow);
        }

        private void SetPipVisible(bool visible)
        {
            if (visible == _pipVisible) return;
            _pipVisible = visible;
            if (visible)
            {
                _windowService.ShowPipWindow(this, SelectedPipPositionIndex, _automationService.CurrentHwnd);
                if (!_pipEngineNotified)
                {
                    _pipEngineNotified = true;
                    if (SelectedCaptureMode.Contains("③", StringComparison.Ordinal))
                    {
                        _logService.LogWarning("[画中画] 当前截图引擎为 ③ DXGI（屏幕直读）：它截到的是屏幕上实际显示的内容，游戏被其他窗口挡住时，画中画里看到的是挡住游戏的窗口。需要在后台看游戏画面，请改用 ① WGC 或 ② PrintWindow。");
                    }
                }
            }
            else
            {
                _windowService.HidePipWindow();
            }
            UpdatePreviewDemand();
            OnPropertyChanged(nameof(PipPlaceholderVisibility));
        }

        /// <summary>把「是否需要预览帧」同步给引擎：预览窗口、画中画任一在显示才生成预览帧，都不看时省掉这部分开销。</summary>
        private void UpdatePreviewDemand() => _automationService.IsPreviewWindowOpen = PreviewDemand;

        partial void OnIsPipEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _logService.Log(value
                ? $"[设置] 画中画窗口已开启：截图引擎运行中、游戏切到后台时，在桌面{PipCornerName(SelectedPipPositionIndex)}置顶显示游戏画面"
                : "[设置] 画中画窗口已关闭");
            if (!value) SetPipVisible(false);
            SaveCurrentConfig();
        }

        partial void OnIsWindowModeEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _logService.Log(value
                ? $"[设置] 游戏窗口分辨率：已开启（{SelectedWindowResolution}）"
                : "[设置] 游戏窗口分辨率：已关闭");
            SaveCurrentConfig();
            // 引擎运行中：立即生效（开启 → 立即缩放；关闭 → 立即还原游戏窗口）
            if (IsRunning && _automationService.CurrentHwnd != IntPtr.Zero) _automationService.UpdateWindowMode();
        }

        partial void OnSelectedWindowResolutionChanged(string value)
        {
            if (_isInitializing) return;
            if (!WindowResolutionOptions.Contains(value)) WindowResolutionOptions.Add(value);
            if (_suppressWindowResolutionApply) return;
            if (IsRunning && IsWindowModeEnabled && _automationService.CurrentHwnd != IntPtr.Zero)
                _logService.Log($"[设置] 窗口模式分辨率：{value}（已立即生效）");
            else
                _logService.Log($"[设置] 窗口模式分辨率：{value}（下次启动截图引擎时生效）");
            SaveCurrentConfig();
            if (IsRunning && _automationService.CurrentHwnd != IntPtr.Zero) _automationService.UpdateWindowMode();
        }

        /// <summary>把配置中的分辨率归一化：预设/旧自定义直接沿用；已移除的 8K 档回退默认。</summary>
        private string NormalizeWindowResolution(string? saved)
        {
            if (Array.IndexOf(WindowResolutionPresets, saved) >= 0) return saved!;
            if (Services.Game.WindowMode.WindowModeManager.TryParseResolution(saved, out int w, out int h)
                && !(w == 7680 && h == 4320))
            {
                string custom = $"{w}×{h}";
                if (!WindowResolutionOptions.Contains(custom)) WindowResolutionOptions.Add(custom);
                return custom;
            }
            return DefaultWindowResolution;
        }

        /// <summary>自定义窗口大小：打开 XAML 弹窗，点击应用后立即调整当前游戏窗口（不依赖截图引擎）。</summary>
        [RelayCommand]
        private void ShowCustomWindowSize()
        {
            Views.Windows.CustomWindowSizeWindow.ShowInstance(SelectedWindowResolution, (w, h) =>
            {
                string resolution = $"{w}×{h}";
                if (!WindowResolutionOptions.Contains(resolution)) WindowResolutionOptions.Add(resolution);
                _suppressWindowResolutionApply = true;
                try { SelectedWindowResolution = resolution; }
                finally { _suppressWindowResolutionApply = false; }
                _config.WindowResolution = resolution;
                SaveCurrentConfig();
                bool ok = _automationService.ApplyCustomWindowSize(w, h);
                if (ok) _logService.Log($"[设置] 自定义窗口大小：{resolution}（已立即生效）");
                return ok;
            });
        }

        /// <summary>「游戏窗口分辨率」行的设置（螺丝）按钮：选择停止截图引擎时是否还原游戏窗口。</summary>
        [RelayCommand]
        private void ShowWindowModeSettings()
        {
            Views.Windows.WindowModeSettingsWindow.ShowInstance(_config.RestoreWindowOnStop, restore =>
            {
                _config.RestoreWindowOnStop = restore;
                SaveCurrentConfig();
                _logService.Log(restore
                    ? "[设置] 游戏窗口分辨率设置：停止截图引擎或退出软件时恢复窗口大小"
                    : "[设置] 游戏窗口分辨率设置：停止截图引擎或退出软件时保持窗口大小（不还原）");
            });
        }

        partial void OnSelectedPipPositionIndexChanged(int value)
        {
            if (_isInitializing) return;
            SaveCurrentConfig();
            _pipBackgroundSince = null;   // 不立即弹出，重新走延迟
            if (_pipVisible) _windowService.ShowPipWindow(this, value, _automationService.CurrentHwnd);
        }

        private static string PipCornerName(int index) => index switch
        {
            0 => "左下角",
            2 => "左上角",
            3 => "右上角",
            _ => "右下角"
        };

        /// <summary>
        /// 预览帧入口（后台线程调用）。只显示最新一帧：新帧直接覆盖等待中的旧帧，UI 线程同一时刻最多排队一次上屏，不积压。
        /// shotAtMs = 该帧截图时刻（TickCount64 毫秒），显示后回报给引擎统计「截图 → 显示」延迟。
        /// </summary>
        private void UpdateScreenSource(BitmapSource bmp, long shotAtMs)
        {
            if (!PreviewDemand) return;

            _pendingPreviewShotAtMs = shotAtMs;
            Volatile.Write(ref _pendingPreviewFrame, bmp);
            // 已有上屏任务在排队：它执行时会取走这里最新的帧，本次不再重复排队
            if (Interlocked.Exchange(ref _isRendering, 1) == 1) return;
            PostPendingPreview();
        }

        private void PostPendingPreview()
        {
            // 应用正在关闭时 DispatcherService 会直接放弃投递，所以不再需要在这里判断关闭状态
            _dispatcherService.BeginInvoke(ShowPendingPreview, DispatcherPriority.Render);
        }

        /// <summary>UI 线程：把等待中的最新一帧上屏（等待期间来的新帧会覆盖旧帧，只显示最后一张）。</summary>
        private void ShowPendingPreview()
        {
            try
            {
                var latest = Volatile.Read(ref _pendingPreviewFrame);
                long shotAtMs = _pendingPreviewShotAtMs;
                Volatile.Write(ref _pendingPreviewFrame, null);
                if (latest != null && IsRunning && PreviewDemand)
                {
                    ScreenSource = latest;
                    StatusText = $"抓图中: {latest.PixelWidth}x{latest.PixelHeight}";
                    OnPropertyChanged(nameof(PreviewPlaceholderVisibility));
                    OnPropertyChanged(nameof(PipPlaceholderVisibility));
                    _frameCount++; // 预览右下角 FPS = 实际上屏帧率
                    _automationService.ReportPreviewShown(shotAtMs);
                }
            }
            catch (TaskCanceledException) { }
            catch (Exception) { }
            finally
            {
                // 上屏期间又到了新帧：保持占用并重新排队，保证最新一帧不丢
                if (Volatile.Read(ref _pendingPreviewFrame) != null) PostPendingPreview();
                else Interlocked.Exchange(ref _isRendering, 0);
            }
        }

        [RelayCommand]
        private void ToggleCapture()
        {
            if (IsRunning)
            {
                _automationService.Stop();   // 停抓包由 UpdateRunningState(false) 统一处理
            }
            else
            {
                SaveCurrentConfig();
                _automationService.Start();
            }
        }

        [RelayCommand]
        private void OpenLogWindow()
        {
            if (!_isLogWindowOpen)
            {
                _windowService.ShowLogWindow(Logs, () =>
                {
                    _isLogWindowOpen = false;
                    LogWindowBtnText = TranslationService.Instance["打开日志"];
                });
                _isLogWindowOpen = true;
                LogWindowBtnText = TranslationService.Instance["关闭日志"];
            }
            else
            {
                _windowService.CloseLogWindow();
                _isLogWindowOpen = false;
                LogWindowBtnText = TranslationService.Instance["打开日志"];
            }
        }

        partial void OnShowPreviewWindowChanged(bool value)
        {
            if (value)
            {
                PreviewButtonText = TranslationService.Instance["关闭预览"];
                _windowService.ShowPreviewWindow(this, () => ShowPreviewWindow = false);
            }
            else
            {
                PreviewButtonText = TranslationService.Instance["打开预览"];
                _windowService.ClosePreviewWindow();
                // 画中画还在显示时保留最后一帧给它用，否则清空
                if (!_pipVisible) ScreenSource = null;
                OnPropertyChanged(nameof(PreviewPlaceholderVisibility));
            }
            UpdatePreviewDemand();
        }

        [RelayCommand] private void TogglePreviewWindow() => ShowPreviewWindow = !ShowPreviewWindow;

        private void CloseAllWindows()
        {
            if (_isMaskShowing) ToggleMask();
            if (ShowPreviewWindow) ShowPreviewWindow = false;
            SetPipVisible(false);
        }

        [RelayCommand]
        private void ToggleMask()
        {
            if (!_isMaskShowing)
            {
                if (_automationService.CurrentHwnd == IntPtr.Zero) { _logService.LogWarning("游戏窗口还未绑定，请稍后手动打开遮罩。"); return; }
                _isMaskShowing = true;
                MaskBtnText = TranslationService.Instance["关闭日志遮罩"];
                RefreshHotkeyHintEntries();
                _windowService.SetHotkeyHintStyle(MaskOpacity, MaskTextOpacity);
                _windowService.ShowOverlayWindow(this);
                _windowService.SetOverlayBackgroundOpacity(MaskOpacity);
                _windowService.SetOverlayTextOpacity(MaskTextOpacity);
                StartMaskTimer();
                _logService.Log("已开启游戏内日志遮罩");
            }
            else
            {
                _isMaskShowing = false;
                MaskBtnText = TranslationService.Instance["打开日志遮罩"];
                _maskTimer?.Stop();
                _maskTimer = null;
                _windowService.HideOverlayWindow();
                _logService.Log("已关闭游戏内日志遮罩。");
            }
        }

        private void StartMaskTimer()
        {
            _maskTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _maskTimer.Tick += (s, e) =>
            {
                if (!_isMaskShowing) return;
                IntPtr hwnd = _automationService.CurrentHwnd;
                if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out NativeMethods.Rect rect))
                {
                    const double maskWidth = 450; const double maskHeight = 200; const double margin = 10;
                    const double edgeOffset = 30; const double hintGap = 8;
                    // 位置：0=左下 1=右下 2=左上 3=右上
                    bool atLeft = _config.MaskPosition is 0 or 2;
                    bool atTop = _config.MaskPosition is 2 or 3;
                    bool inForeground = NativeMethods.GetForegroundWindow() == hwnd;

                    double x = atLeft ? rect.Left + margin : rect.Right - maskWidth - margin;
                    double maskX = x;
                    double maskY;

                    if (atTop)
                    {
                        // 上方角落：提示遮罩贴着窗口上沿，日志遮罩排在它下面
                        double hintTop = rect.Top + edgeOffset;
                        double hintHeight = PlaceHotkeyHint(x, hintTop, false, inForeground);
                        maskY = hintTop + hintHeight + (hintHeight > 0 ? hintGap : 0);
                    }
                    else
                    {
                        // 下方遮罩统一放到角色背景正中：右下会盖住手牌/火漆，左下会盖住金币与知情者。
                        maskX = rect.Left + ((rect.Right - rect.Left) - maskWidth) / 2;
                        maskY = rect.Top + (rect.Bottom - rect.Top) * 0.42;
                        PlaceHotkeyHint(maskX, maskY - hintGap, true, inForeground);
                    }

                    _windowService.UpdateOverlayPosition((int)maskX, (int)maskY, (int)maskWidth, (int)maskHeight);
                    _windowService.SetOverlayOpacity(inForeground ? 1 : 0);
                }
                else { _windowService.HideOverlayWindow(); }
            };
            _maskTimer.Start();
        }

        /// <summary>
        /// 摆放快捷键提示遮罩：紧跟日志遮罩的横向位置，宽度相同；游戏不在前台时整体透明。
        /// anchorY 是提示遮罩靠近日志遮罩的那条边：anchorIsBottom=true 时是它的底边（日志在下方），
        /// 否则是它的顶边（日志在上方）。返回其高度（未启用 / 没有已配置的快捷键时返回 0 且不显示）。
        /// </summary>
        private double PlaceHotkeyHint(double x, double anchorY, bool anchorIsBottom, bool inForeground)
        {
            if (!_config.HotkeyHintMaskEnabled)
            {
                _windowService.SetHotkeyHintOpacity(0);
                return 0;
            }
            double height = _windowService.GetHotkeyHintHeight();
            if (height <= 0)
            {
                _windowService.SetHotkeyHintOpacity(0);
                return 0;
            }
            double top = anchorIsBottom ? anchorY - height : anchorY;
            height = _windowService.UpdateHotkeyHintPosition((int)x, (int)top, 450);
            _windowService.SetHotkeyHintOpacity(inForeground ? 1 : 0);
            return height;
        }

        // ================= 文档帮助 =================

        [RelayCommand]
        private async Task ShowCaptureHelpAsync()
        {
            await ShowDocAsync("各截图引擎的“差异对比”", "capture-engine.md",
                "【① WGC（默认）】...");
        }

        [RelayCommand]
        private async Task ShowTriggerIntervalHelpAsync()
        {
            await ShowDocAsync("抓帧间隔说明", "capture-interval.md",
                "【关于引擎刷新间隔】...");
        }

        [RelayCommand]
        private async Task ShowMouseDriveHelpAsync()
        {
            await ShowDocAsync("键鼠驱动方式说明", "mouse-drive.md",
                "文档：不同点击方式的区别...");
        }

        //        核心修改点：调用高颜值阅读器窗口
        private async Task ShowDocAsync(string title, string fileName, string fallbackText)
        {
            try
            {
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Docs", fileName);
                string content = fallbackText;

                if (System.IO.File.Exists(path))
                {
                    content = await System.IO.File.ReadAllTextAsync(path);
                }

                // 文档窗口的创建、归属主窗口与弹出都在窗口服务里完成
                _dispatcherService.Invoke(() => _windowService.ShowDocViewerDialog(title, content));
            }
            catch (Exception ex)
            {
                await _dialogService.ShowInfoAsync("加载失败", $"文档加载失败：{ex.Message}\n请确认 Assets\\Docs\\{fileName} 存在。");
            }
        }

        // ================= 网卡设置弹窗 =================
        [RelayCommand]
        private void ShowNetworkSettings() => OpenNetworkSettings();

        // ================= 抓包实时开关 =================
        // 白银版唯一真相源：启用 → 启动 DpsSilverEngine（SilverNetService，TCP 战斗日志 + UDP 定位）；
        // 禁用 → 停止同一条白银抓包会话。地图窗口不再单独持有抓包按钮，只订阅 CoreStateChanged 显示状态。
        // 其它 NTE 遗留模块若仍需要旧 PositionService，会按自己的租约自行 Acquire/Release。
        private int _captureSwitchVersion;

        private void ApplyCaptureWithEngineSwitch(bool enable, string reason)
            => _ = ApplyCaptureWithEngineSwitchAsync(enable, reason);

        private async Task ApplyCaptureWithEngineSwitchAsync(bool enable, string reason)
        {
            int version = Interlocked.Increment(ref _captureSwitchVersion);

            if (enable)
            {
                // Npcap 预检：把「没下载/没安装」和「装了但驱动加载失败」区分开
                if (!NpcapDetector.IsInstalled())
                {
                    _logService.Log("[抓包定位] 开启失败：未检测到 Npcap（抓包驱动未下载或未安装）→ 已打开「网卡设置」引导安装");
                    OpenNetworkSettings();
                    return;
                }
                try
                {
                    string? device = null;
                    if (!_dpsCore.IsCaptureRunning)
                    {
                        var detect = await _dpsCore.DetectAsync(CancellationToken.None);
                        if (version != Volatile.Read(ref _captureSwitchVersion)) return;

                        device = detect.RecommendedDevice ?? detect.Devices.FirstOrDefault()?.Name;
                        if (string.IsNullOrWhiteSpace(device))
                        {
                            _logService.Log("[抓包定位] 开启失败：未找到可用网卡 → 已打开「网卡设置」引导安装");
                            OpenNetworkSettings();
                            return;
                        }

                        await _dpsCore.StartCaptureAsync(device, CancellationToken.None);
                        if (version != Volatile.Read(ref _captureSwitchVersion))
                        {
                            // 异步启动期间开关已被切回禁用：回滚刚启动的会话，避免状态与开关不一致
                            await _dpsCore.StopCaptureAsync(CancellationToken.None);
                            return;
                        }
                    }
                    _logService.Log($"[抓包定位] {reason}：已实时开启抓包（白银） | 网卡={device ?? "沿用当前会话"}");
                }
                catch (DllNotFoundException ex)          // 已安装但 wpcap.dll 加载失败
                {
                    _logService.Log($"[抓包定位] 开启失败：Npcap 驱动加载失败（{ex.Message}）→ 已打开「网卡设置」");
                    OpenNetworkSettings();
                }
                catch (InvalidOperationException ex)     // 无可用网卡 / 配置的网卡已不存在
                {
                    _logService.Log($"[抓包定位] 开启失败：{ex.Message} → 已打开「网卡设置」重新选择网卡");
                    OpenNetworkSettings();
                }
                catch (Exception ex)
                {
                    _logService.Log($"[抓包定位] 开启失败：{ex.Message}");
                }
                return;
            }

            try
            {
                bool wasRunning = _dpsCore.IsCaptureRunning;
                if (wasRunning)
                    await _dpsCore.StopCaptureAsync(CancellationToken.None);
                _logService.Log(wasRunning
                    ? $"[抓包定位] {reason}：已实时停止抓包（白银）"
                    : $"[抓包定位] {reason}：抓包未运行，无需停止");
            }
            catch (Exception ex)
            {
                _logService.Log($"[抓包定位] 停止失败：{ex.Message}");
            }
        }

        /// <summary>引擎启动时：仅在开关为「启用」时确保抓包已开（幂等）。</summary>
        private void TryStartCaptureWithEngine()
        {
            if (SelectedCaptureWithEngine != "启用")
            {
                _logService.Log("[抓包定位] 截图引擎已启动，但抓包开关为「禁用」→ 未开启（可随时在截图器卡片实时启用）");
                return;
            }
            ApplyCaptureWithEngineSwitch(true, "引擎启动联动");
        }

        /// <summary>
        /// 引擎停止联动：无论「同时启用抓包工具」开关是什么值，都关闭 Npcap 抓包会话。
        /// 开关值仍保留为下一次引擎启动的配置依据（启用 = 启动引擎时自动恢复抓包）。
        /// </summary>
        private void StopCaptureWithEngine() => ApplyCaptureWithEngineSwitch(false, "截图引擎停止联动");
        /// <summary>「网卡设置」弹窗唯一入口：齿轮按钮与失败引导共用。</summary>
        private void OpenNetworkSettings()
        {
            var vm = new ViewModels.Windows.NetworkSettingsViewModel(_configService, _logService);
            Views.Windows.NetworkSettingsWindow.ShowInstance(vm);
        }
    }
}