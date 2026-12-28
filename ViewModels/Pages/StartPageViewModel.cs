using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using TrustSP.Helpers;
using TrustSP.Models;
using TrustSP.Services;
using TrustSP.Services.ChildSession;
using TrustSP.Services.Game;
using TrustSP.Services.Implementations;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels.Pages
{
    public partial class StartPageViewModel : ObservableObject, ILogCollectionProvider, IDisposable
    {
        // 所有 partial 文件共享的依赖项
        private readonly AutomationService _automationService;
        private readonly IConfigService _configService;
        private readonly ILogService _logService;
        private readonly IInputService _inputService;
        private readonly INteInteractionService _nteInteractionService;
        private readonly IDialogService _dialogService;
        private readonly IWindowService _windowService;
        private readonly IDispatcherService _dispatcherService;
        private readonly IFileDialogService _fileDialogService;
        private readonly IClipboardService _clipboardService;

        private readonly IShellService _shellService;
        // 白银版抓包统一走 IDpsCoreService（DpsSilverEngine / SilverNetService）：
        // 定位地图、DPS 统计、抽卡分析共用同一条 Npcap 会话，不再各开各的抓包。
        private readonly IDpsCoreService _dpsCore;
        private readonly ChildSessionService _childSessionService;

        private AppConfig _config;
        private bool _isInitializing = true;

        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private string _startButtonText = TranslationService.Instance["启动"];
        [ObservableProperty] private string _statusText = TranslationService.Instance["准备就绪，点击启动即可"];
        [ObservableProperty] private bool _startGameTogether = true;
        [ObservableProperty] private bool _autoUpdateGame = true;
        [ObservableProperty] private bool _autoEnterGame = true;
        [ObservableProperty] private bool _isBackgroundMode = false;
        [ObservableProperty] private string _gamePath = string.Empty;
        [ObservableProperty] private string _triggerInterval = "50";

        // ==========================================
        // 启动方式（游戏守护配置）
        // Launcher = 启动器启动（默认，原有流程）；Direct = 免启动器直启
        // ==========================================
        [ObservableProperty] private string _launchMode = GameConstants.LaunchModeLauncher;
        // 直启用的游戏本体手动兜底路径：仅自动推导失败时才需要填，留空始终走自动推导
        [ObservableProperty] private string _directGameExePath = string.Empty;
        // 直接模式下路径框下方展示的推导结果（成功=绿色路径，失败=黄色提示 + 选择按钮）
        [ObservableProperty] private string _directShippingExePreview = string.Empty;

        public bool IsDirectLaunchMode => string.Equals(LaunchMode, GameConstants.LaunchModeDirect, StringComparison.OrdinalIgnoreCase);
        // 各行的显隐：两条并排属性，XAML 直接绑定 Visibility，省去多层转换器
        public Visibility LauncherOptionsVisibility => IsDirectLaunchMode ? Visibility.Collapsed : Visibility.Visible;
        public Visibility DirectOptionsVisibility => IsDirectLaunchMode ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DirectShippingFoundVisibility => IsDirectLaunchMode && _directShippingFound ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DirectShippingMissingVisibility => IsDirectLaunchMode && !_directShippingFound ? Visibility.Visible : Visibility.Collapsed;
        private bool _directShippingFound;
        private string? _lastDirectShippingLog;   // 同一推导结果只记一次日志，避免输入路径时刷屏

        // 定时刷日志的 Timer
        private readonly System.Threading.Timer _logFlushTimer;

        public StartPageViewModel(
            AutomationService automationService,
            IConfigService configService,
            ILogService logService,
            IInputService inputService,
            LocalApiService localApiService,
            IDialogService dialogService,
            IWindowService windowService,
            IDispatcherService dispatcherService,
            IFileDialogService fileDialogService,
            INteInteractionService nteInteractionService,
            IClipboardService clipboardService,
        IShellService shellService,
        IDpsCoreService dpsCore,
        HotkeyCoordinatorService hotkeyCoordinator,
        ChildSessionService childSessionService)
        {
            _hotkeyCoordinator = hotkeyCoordinator;
            _childSessionService = childSessionService;
            _automationService = automationService;
            _configService = configService;
            _logService = logService;
            _inputService = inputService;
            _dialogService = dialogService;
            _windowService = windowService;
            _dispatcherService = dispatcherService;
            _fileDialogService = fileDialogService;
            _nteInteractionService = nteInteractionService;
            _clipboardService = clipboardService;
            _shellService = shellService;
            _dpsCore = dpsCore;

            _localApiService = localApiService;

            _automationService.OnLogReceived += AppendLog;
            _automationService.OnRunningStateChanged += UpdateRunningState;
            _automationService.OnFrameCaptured += UpdateScreenSource;
            _automationService.OnWindowBound += HandleWindowBound;

            _config = _configService.Load();
            _config.PropertyChanged += OnConfigPropertyChanged;

            GamePath = _config.GamePath;
            TriggerInterval = _config.TriggerInterval;
            StartGameTogether = _config.StartGameTogether;
            AutoUpdateGame = _config.AutoUpdateGame;
            AutoEnterGame = _config.AutoEnterGame;
            // 旧配置没有这两个字段，反序列化后分别是默认值 Launcher / 空串 → 老用户行为不变
            LaunchMode = _config.LaunchMode == GameConstants.LaunchModeDirect
                ? GameConstants.LaunchModeDirect : GameConstants.LaunchModeLauncher;
            DirectGameExePath = _config.DirectGameExePath ?? string.Empty;
            IsBackgroundMode = _config.IsBackgroundMode;
            MaskOpacity = _config.MaskOpacity;
            MaskTextOpacity = _config.MaskTextOpacity;
            MaskLogInfo = _config.MaskLogInfo;
            MaskLogWarn = _config.MaskLogWarn;
            MaskLogError = _config.MaskLogError;
            MaskLogDebug = _config.MaskLogDebug;
            MaskLogTrace = _config.MaskLogTrace;
            MaskLogCapture = _config.MaskLogCapture;
            HotkeyHintMaskIndex = _config.HotkeyHintMaskEnabled ? 0 : 1;
            HotkeyHintRowCount = Views.Windows.HotkeyHintWindow.ClampRows(_config.HotkeyHintRowCount);
            HotkeyHintScrollSpeed = Views.Windows.HotkeyHintWindow.ClampSpeed(_config.HotkeyHintScrollSpeed);

            // 配置值与控件默认值相同时不会触发 Changed 回调，必须主动同步一次；
            // 否则遮罩的允许级别集合会保持 null，回退为默认的“全部”并漏出 TRACE。
            ApplyMaskLogLevels();

            // 恢复日志开关状态
            IsLogEnabled = _config.IsLogEnabled;

            if (string.IsNullOrWhiteSpace(_config.MouseDriveType) || Array.IndexOf(MouseDriveTypes, _config.MouseDriveType) < 0)
            {
                MouseDriveType = "物理点击";
                _config.MouseDriveType = "物理点击";
                SaveCurrentConfig();
            }
            else
            {
                MouseDriveType = _config.MouseDriveType;
            }

            if (string.IsNullOrWhiteSpace(GamePath))
            {
                var path = RegistryHelper.FindLauncherPath();
                if (!string.IsNullOrWhiteSpace(path))
                {
                    GamePath = path;
                    _config.GamePath = path; // 同步 config 对象
                    _logService.Log($"已自动从注册表获取启动器路径: {path}");
                    SaveCurrentConfig();     // 显式保存一次，防止被防抖锁拦截丢失
                }
            }

            _logService.Log("TrustSP 核心初始化完成。");

            InitializeCarousel();
            InitializeFpsTimer();
            InitializeApi();
            // 调用截图引擎的初始化
            InitializeCapture();
            InitializeHotkeyHint();
            // 启动后台定时器，每 200 毫秒强制检查并刷新一次日志
            _logFlushTimer = new System.Threading.Timer(_ => FlushLogs(), null, 200, 200);
            // 初始化完毕，关掉防抖锁
            _isInitializing = false;
            RefreshDirectShippingExePreview();

        }

        private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            // 统一异步派发，消除"UI 阻塞等退出时回调死锁"整类隐患
            _dispatcherService.BeginInvoke(() =>
            {
                if (GamePath != _config.GamePath) GamePath = _config.GamePath;
            });
        }

        private readonly List<string> _pendingLogs = new();
        private readonly object _pendingLock = new();

        private void AppendLog(string message)
        {
            // 只管接收，立刻返回。不占用后台线程时间，也不会卡队列
            lock (_pendingLock) _pendingLogs.Add(message);
        }

        // 由定时器驱动，主动去拉取积压的日志并推送到 UI
        private void FlushLogs()
        {
            string[] batch;
            lock (_pendingLock)
            {
                if (_pendingLogs.Count == 0) return;
                batch = _pendingLogs.ToArray();
                _pendingLogs.Clear();
            }

            _dispatcherService.BeginInvoke(() =>
            {
                foreach (var line in batch)
                {
                    Logs.Add(line);
                    if (Logs.Count > 200) Logs.RemoveAt(0);
                    _windowService.SendLogToWindows(line);
                }
            });
        }

        private void UpdateRunningState(bool isRunning)
        {
            // [改·退出生死线] Invoke → BeginInvoke：
            // 程序退出时 UI 线程阻塞在 autoService.WaitForExit() 上，
            // 引擎 finally 会触发本回调；若是同步 Invoke，回调在 UI 队列里
            // 等 UI 空闲、UI 在等 WaitForExit —— 互相等，白卡到 3 秒超时。
            // BeginInvoke 排队即返回，不阻塞引擎收尾线程。
            _dispatcherService.BeginInvoke(() =>
            {
                IsRunning = isRunning;
                StartButtonText = isRunning ? TranslationService.Instance["停止"] : TranslationService.Instance["启动"];
                StatusText = isRunning ? TranslationService.Instance["自动化运行中..."] : TranslationService.Instance["已停止"];
                OnPropertyChanged(nameof(PreviewPlaceholderVisibility));
                if (isRunning)
                    TryStartCaptureWithEngine();   // 引擎启动：开关=启用则确保抓包已开（幂等）
                else
                    StopCaptureWithEngine();       // 引擎停止：自动关闭 Npcap 抓包，不保留后台抓包会话
            });

            if (!isRunning)
            {
                // 停止时强制把队列里最后残留的日志全部推送到 UI
                _dispatcherService.BeginInvoke(() =>
                {
                    lock (_pendingLock)
                    {
                        if (_pendingLogs.Count > 0)
                        {
                            foreach (var line in _pendingLogs)
                            {
                                Logs.Add(line);
                                if (Logs.Count > 200) Logs.RemoveAt(0);
                                _windowService.SendLogToWindows(line);
                            }
                            _pendingLogs.Clear();
                        }
                    }
                });

                // BeginInvoke：CloseAllWindows 也在退出路径上，同样不能同步等 UI
                _dispatcherService.BeginInvoke(() =>
                {
                    ScreenSource = null;
                    _frameCount = 0;
                    FpsText = "0 FPS";
                    CloseAllWindows();
                });
            }
        }

        private void HandleWindowBound()
        {
            // BeginInvoke：与全局统一异步派发
            _dispatcherService.BeginInvoke(() =>
            {
                if (IsRunning && !_isMaskShowing)
                {
                    ToggleMask();
                }
            });
        }

        private void SaveCurrentConfig()
        {
            var config = _configService.Load();
            config.GamePath = this.GamePath;
            config.TriggerInterval = this.TriggerInterval;
            config.StartGameTogether = this.StartGameTogether;
            config.AutoUpdateGame = this.AutoUpdateGame;
            config.AutoEnterGame = this.AutoEnterGame;
            config.LaunchMode = this.LaunchMode;
            config.DirectGameExePath = this.DirectGameExePath ?? string.Empty;
            config.IsBackgroundMode = this.IsBackgroundMode;
            config.MaskOpacity = this.MaskOpacity;
            config.MaskTextOpacity = this.MaskTextOpacity;
            config.MaskLogInfo = this.MaskLogInfo;
            config.MaskLogWarn = this.MaskLogWarn;
            config.MaskLogError = this.MaskLogError;
            config.MaskLogDebug = this.MaskLogDebug;
            config.MaskLogTrace = this.MaskLogTrace;
            config.MaskLogCapture = this.MaskLogCapture;
            config.HotkeyHintMaskEnabled = this.HotkeyHintMaskIndex == 0;
            config.HotkeyHintRowCount = Views.Windows.HotkeyHintWindow.ClampRows(this.HotkeyHintRowCount);
            config.HotkeyHintScrollSpeed = Views.Windows.HotkeyHintWindow.ClampSpeed(this.HotkeyHintScrollSpeed);
            config.EnableLocalApi = this.IsApiEnabled;
            config.MouseDriveType = this.MouseDriveType;
            config.CaptureMode = this.SelectedCaptureMode;
                        // 把日志开关保存到配置文件
            config.IsLogEnabled = this.IsLogEnabled;
            config.StartCaptureWithEngine = SelectedCaptureWithEngine == "启用";
            config.PipEnabled = IsPipEnabled;
            config.PipPosition = SelectedPipPositionIndex;
            config.WindowModeOnStart = IsWindowModeEnabled;
            config.WindowResolution = SelectedWindowResolution;
            config.RestoreWindowOnStop = _config.RestoreWindowOnStop;
            _configService.Save(config);
        }

        // if (!_isInitializing) 守卫
        partial void OnGamePathChanged(string value)
        {
            if (!_isInitializing) SaveCurrentConfig();
            RefreshDirectShippingExePreview();
        }
        partial void OnTriggerIntervalChanged(string value) { if (!_isInitializing) SaveCurrentConfig(); }
        partial void OnAutoUpdateGameChanged(bool value)
        {
            if (!_isInitializing)
            {
                SaveCurrentConfig();
                _logService.Log($"[设置] 自动更新游戏：{(value ? "开启" : "关闭")}");
            }
        }
        partial void OnAutoEnterGameChanged(bool value)
        {
            if (!_isInitializing)
            {
                SaveCurrentConfig();
                _logService.Log($"[设置] 自动进入游戏：{(value ? "开启" : "关闭")}");
            }
        }
        partial void OnStartGameTogetherChanged(bool value)
        {
            if (!_isInitializing)
            {
                SaveCurrentConfig();
                _logService.Log($"[设置] 同时启动白银之城启动器：{(value ? "开启" : "关闭")}");
            }
        }
        partial void OnLaunchModeChanged(string value)
        {
            if (!_isInitializing)
            {
                SaveCurrentConfig();
                _logService.Log($"[设置] 启动方式：{(IsDirectLaunchMode ? "免启动器直启" : "启动器启动")}");
            }
            OnPropertyChanged(nameof(IsDirectLaunchMode));
            OnPropertyChanged(nameof(LauncherOptionsVisibility));
            OnPropertyChanged(nameof(DirectOptionsVisibility));
            RefreshDirectShippingExePreview();
        }
        partial void OnDirectGameExePathChanged(string value)
        {
            if (!_isInitializing) SaveCurrentConfig();
            RefreshDirectShippingExePreview();
        }

        /// <summary>
        /// 刷新直启模式下的本体推导结果（只更新显隐状态并写日志，不在界面展示路径/原因）：
        /// 启动器路径无效时与启动流程一致，先回退注册表探测，保证推导结果与真正直启用的是同一条路径。
        /// </summary>
        private void RefreshDirectShippingExePreview()
        {
            if (!IsDirectLaunchMode)
            {
                _directShippingFound = false;
                _lastDirectShippingLog = null;
                OnPropertyChanged(nameof(DirectShippingFoundVisibility));
                OnPropertyChanged(nameof(DirectShippingMissingVisibility));
                return;
            }

            string? launcherPath = GamePath;
            if (string.IsNullOrWhiteSpace(launcherPath) || !System.IO.File.Exists(launcherPath))
                launcherPath = RegistryHelper.FindLauncherPath();

            _directShippingFound = DirectLaunchService.TryResolveShippingExe(launcherPath, DirectGameExePath, out string exe, out string why);
            DirectShippingExePreview = _directShippingFound
                ? $"→ 推导出的游戏本体：{exe}"
                : $"未找到游戏本体：{why}，请点右侧手动选择 {GameConstants.GameExe}";

            string logMsg = _directShippingFound
                ? $"[直启] 已推导出游戏本体：{exe}"
                : $"[直启] 未找到游戏本体：{why}（可点「选择本体」手动指定 {GameConstants.GameExe}）";
            if (!string.Equals(logMsg, _lastDirectShippingLog, StringComparison.Ordinal))
            {
                _lastDirectShippingLog = logMsg;
                _logService.Log(logMsg);
            }
            OnPropertyChanged(nameof(DirectShippingFoundVisibility));
            OnPropertyChanged(nameof(DirectShippingMissingVisibility));
        }
        partial void OnIsBackgroundModeChanged(bool value) { if (!_isInitializing) SaveCurrentConfig(); }
        partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(PreviewPlaceholderVisibility));

        public void Dispose()
        {
            _automationService.OnLogReceived -= AppendLog;
            _automationService.OnRunningStateChanged -= UpdateRunningState;
            _automationService.OnFrameCaptured -= UpdateScreenSource;
            _automationService.OnWindowBound -= HandleWindowBound;
            _config.PropertyChanged -= OnConfigPropertyChanged;

            // 销毁定时器
            _logFlushTimer?.Dispose();

            DisposeCapture();
            DisposeHotkeyHint();
            DisposeCarousel();
        }
    }
}