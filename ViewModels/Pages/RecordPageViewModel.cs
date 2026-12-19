using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using TrustSP.Models;
using TrustSP.Models.Macro;
using TrustSP.Services;
using TrustSP.Services.Implementations;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Macro;
using TrustSP.Views.Windows;
using TrustSP.ViewModels.Windows;
using TrustSP.Helpers;
using TrustSP.Helpers.Presentation;

namespace TrustSP.ViewModels.Pages
{
    /// <summary>宏列表行（只读展示，无需通知）。</summary>
    public sealed class MacroFileRow
    {
        public string FileName { get; }
        public string DisplayName { get; }
        public string ModifiedText { get; }
        public string SizeText { get; }
        public string StepsText { get; }

        /// <summary>类型标签：宏 / 定位 / 合并。</summary>
        public string TypeLabel { get; }
        /// <summary>定位轨迹点数（无轨迹为 0）。</summary>
        public int PositionSampleCount { get; }
        /// <summary>是否含定位轨迹（CSV 导出按钮启用条件）。</summary>
        public bool HasPositionData => PositionSampleCount > 0;
        /// <summary>纯定位文件不可回放（Q18）。</summary>
        public bool CanPlay { get; }
        /// <summary>回放按钮禁用原因（ToolTip）。</summary>
        public string PlayDisabledReason => CanPlay ? "回放" : "该文件不含键鼠事件，无法回放";

        public MacroFileRow(string fileName, string modifiedText, string sizeText, string stepsText,
            string typeLabel, int positionSampleCount, bool canPlay)
        {
            FileName = fileName;
            DisplayName = Path.GetFileNameWithoutExtension(fileName);
            ModifiedText = modifiedText;
            SizeText = sizeText;
            StepsText = stepsText;
            TypeLabel = typeLabel;
            PositionSampleCount = positionSampleCount;
            CanPlay = canPlay;
        }
    }

    public partial class RecordPageViewModel : ObservableObject, IDisposable, TaskRuntimeRegistry.ITaskRuntime
    {
        private readonly AutomationService _automationService;
        private readonly IDialogService _dialogService;
        private readonly IFileDialogService _fileDialogService;
        private readonly IWindowService _windowService;
        private readonly IShellService _shellService;
        private readonly MacroPlayer _macroPlayer;
        private readonly ILogService _log;
        private readonly TaskLaneCoordinator _laneCoordinator;
        private readonly IPositionService? _positionService;
        private readonly IHeadingService? _headingService;             // 小地图朝向源：录制即自动开启（实时显示+轨迹记录），收摊按 wasRunning 护栏只关自己开的
        private readonly HotkeyCoordinatorService? _hotkeyCoordinator;   // 无接口：DI 注册的就是具体类（App.xaml.cs Singleton）
        private readonly StartPageViewModel _startPageVm;                // 定位录制时单向同步启动页「同时启用抓包工具」下拉框（两个 VM 均 Singleton）
        private readonly IGameService _gameService;                      // 录制场景判断：取帧
        private readonly NteRenderContextManager _renderContextManager;  // 录制场景判断：帧归一化到 1080P
        private readonly NteMacroTemplateService _macroTemplateService;  // 录制场景判断：图集模板匹配
        private readonly IConfigService _configService;
        private readonly AppConfig _config;
        private readonly DispatcherTimer _timer;

        private IMacroSession? _currentSession;
        private PositionTrackRecorder? _trackRecorder;   // 录制模式：定位轨迹录制器（与 MacroSession 独立）
        private bool _headingWasRunning;                 // 朝向服务在录制前是否已在跑（收摊护栏：只关自己开的，不误停地图页/预览的会话）
        private readonly DispatcherTimer _headingUiTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };  // 录制中朝向实时显示轮询（DispatcherTimer = UI 线程）
        private Task? _playTask;

        public string TaskName => "键鼠宏回放";

        private static readonly JsonSerializerOptions MacroJsonOpts = new()
        {
            Converters = { new JsonStringEnumConverter() }
        };

        private static string MacroDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "Macros");

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanEditMode))]
        private bool _isRecording;

        /// <summary>录制中设置区只读：模式/合并勾选在录制中锁定，防止切换导致保存按新模式落盘、已录轨迹丢失。</summary>
        public bool CanEditMode => !IsRecording;

        [ObservableProperty]
        private bool _isPlaying;

        [ObservableProperty]
        private string _statusText = "准备就绪";

        [ObservableProperty]
        private string _recordTime = "00:00:00";

        //   新增：保存命名 + 自动保存 + 宏列表
        [ObservableProperty]
        private string _macroName = string.Empty;

        [ObservableProperty]
        private bool _autoSaveOnStop = true; // 默认勾选：停止录制即自动保存

        [ObservableProperty]
        private bool _positionGateEnabled = true;        // 默认勾选（UI 侧默认，代码侧 MacroInfo 默认仍为 Off 保护旧宏）

        [ObservableProperty]
        private bool _positionGateAvailable;             // 抓包运行中才可勾选

        [ObservableProperty]
        private string _positionGateRadiusText = "300";  // 字符串绑定，保存时解析，非法回退 300

        public string PositionGateHint
            => "未开启抓包，本次录制不含坐标（回放时不做位置校验）";

        // ---------- 录制模式（Q1/Q3/Q16） ----------
        /// <summary>录制模式下拉框选项。</summary>
        public string[] RecordModeOptions { get; } = { "录制宏", "录制定位", "录制宏+定位" };

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsMergeVisible))]
        private string _selectedRecordMode = "录制宏";   // 构造函数里从 _config.RecordMode 还原

        [ObservableProperty]
        private bool _isMergePositionChecked;   // Q16：不持久化，切模式即重置

        // 本次录制的模式快照：开始时锁定，停止/保存一律读它；_config.RecordMode 只决定「下一次」录制。
        // 防止录制中若下拉框被切（或热键/代码改了配置），保存按新模式落盘导致轨迹静默丢失。
        private RecordMode _activeRecordMode = RecordMode.MacroOnly;

        [ObservableProperty]
        private string _positionPointsText = string.Empty;

        /// <summary>录制中的实时小地图朝向显示（250ms 轮询 Latest；陈旧/未开启有独立文案）。</summary>
        [ObservableProperty]
        private string _headingLiveText = string.Empty;

        /// <summary>合并勾选框仅在"录制宏+定位"模式可见。</summary>
        public bool IsMergeVisible => SelectedRecordMode == "录制宏+定位";

        partial void OnSelectedRecordModeChanged(string value)
        {
            var mode = value switch
            {
                "录制定位" => RecordMode.PositionOnly,
                "录制宏+定位" => RecordMode.MacroPosition,
                _ => RecordMode.MacroOnly
            };
            _configService.Update(c => { c.RecordMode = mode; });   // Q3 持久化；Update 内部自动落盘
            IsMergePositionChecked = false;                    // Q16：切回该模式即重置
            EnsureCaptureSettingEnabled(mode);                 // 含定位模式 → 单向同步启动页抓包开关为「启用」
        }

        /// <summary>
        /// 定位录制需要抓包：切到含定位模式、或直接点开始时，把启动页「同时启用抓包工具」单向翻成「启用」。
        /// 只翻启用、永不自动翻回禁用（想关随时手动关）。设 VM 属性而非配置 bool——下拉框绑的是 VM 属性，
        /// 其 OnSelectedCaptureWithEngineChanged 会落盘 + 通知 UI。ConfigService.Update 会 Load 新对象，
        /// 故不读 _config，直接收本次锁定的 mode 参数。
        /// </summary>
        private void EnsureCaptureSettingEnabled(RecordMode mode)
        {
            if (mode == RecordMode.MacroOnly) return;
            if (_startPageVm.SelectedCaptureWithEngine == "启用") return;
            _startPageVm.SelectedCaptureWithEngine = "启用";
            _log.LogInfo("[录制] 定位录制需要抓包，已将启动页「同时启用抓包工具」切换为启用");
        }

        public ObservableCollection<MacroFileRow> MacroFiles { get; } = new();

        public RecordPageViewModel(
            AutomationService automationService,
            IDialogService dialogService,
            IFileDialogService fileDialogService,
            IWindowService windowService,
            IShellService shellService,
            MacroPlayer macroPlayer,
            ILogService log,
            TaskLaneCoordinator laneCoordinator,
            IConfigService configService,
            StartPageViewModel startPageVm,
            IGameService gameService,
            NteRenderContextManager renderContextManager,
            NteMacroTemplateService macroTemplateService,
            IPositionService? positionService = null,
            HotkeyCoordinatorService? hotkeyCoordinator = null,
            IHeadingService? headingService = null)
        {
            _startPageVm = startPageVm;
            _gameService = gameService;
            _renderContextManager = renderContextManager;
            _macroTemplateService = macroTemplateService;
            _automationService = automationService;
            _dialogService = dialogService;
            _fileDialogService = fileDialogService;
            _windowService = windowService;
            _shellService = shellService;
            _macroPlayer = macroPlayer;
            _log = log;
            _laneCoordinator = laneCoordinator;
            _configService = configService;
            _config = configService.Load();
            _positionService = positionService;
            _hotkeyCoordinator = hotkeyCoordinator;
            _headingService = headingService;
            _positionGateAvailable = positionService is { IsRunning: true };
            // 截图引擎停止 → 录制立即结束（否则录制会话/定时器/抓包租约还会残留）
            _automationService.OnRunningStateChanged += OnEngineRunningChanged;

            // 录制模式还原（Q3：持久化用户上次选择）
            _selectedRecordMode = _config.RecordMode switch
            {
                RecordMode.PositionOnly => "录制定位",
                RecordMode.MacroPosition => "录制宏+定位",
                _ => "录制宏"
            };

            _headingUiTimer.Tick += OnHeadingUiTick;   // 录制中朝向实时显示：轮询 Latest（不订阅后台线程事件）

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _timer.Tick += (s, e) =>
            {
                if (IsRecording && _currentSession != null)
                {
                    var ts = TimeSpan.FromMilliseconds(_currentSession.CurrentDuration);
                    RecordTime = ts.ToString(@"hh\:mm\:ss");
                    var pts = _trackRecorder?.Count ?? 0;
                    PositionPointsText = pts > 0 ? $"定位点: {pts}" : string.Empty;
                    StatusText = $"正在录制... (事件数: {_currentSession.EventCount})";
                }
                else if (IsPlaying)
                {
                    StatusText = "正在回放...";
                }
            };

            RefreshMacros();
        }

        [RelayCommand]
        private void OpenDirectory()
        {
            Directory.CreateDirectory(MacroDir);
            _shellService.OpenFolder(MacroDir);
        }

        /// <summary>打开宏录制使用指南（Assets\Docs）。</summary>
        [RelayCommand]
        private void OpenDoc()
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Docs", "RecordUsageGuide.md");
            var md = File.Exists(path) ? File.ReadAllText(path) : "# 文档缺失\r\n" + path;
            _windowService.ShowDocViewer("宏录制使用指南", md);
        }

        [RelayCommand]
        private async Task ToggleRecordAsync()
        {
            if (!IsRecording)
            {
                // 引擎守卫：未就绪时弹 StartErrorWindow 引导（与调度器/回放一致）
                if (!EngineGuard.EnsureReady()) return;

                // 引擎在跑但窗口未绑定（罕见兜底）
                if (_automationService.CurrentHwnd == IntPtr.Zero)
                {
                    await _dialogService.ShowInfoAsync("无法录制", "请先前往【启动】页面绑定游戏窗口！");
                    return;
                }

                // 录制前清场（防止调度器/任务模块的注入输入被全局钩子录进宏）
                try
                {
                    await _laneCoordinator.PreemptForUserTaskAsync();
                    _log.LogInfo("[录制页] 录制前清场完成");
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"[录制页] 录制前清场失败（忽略继续）: {ex.Message}");
                }

                // 录制模式编排（Q6/Q17/Q25）：含定位的模式先做 Npcap 预检 + 开抓包 + 建轨迹录制器。
                // 引擎守卫（EngineGuard）在上面无条件执行，所有模式都过闸门。
                var mode = _activeRecordMode = _config.RecordMode;   // 锁定本次录制模式快照
                var needPosition = mode != RecordMode.MacroOnly;
                if (needPosition)
                {
                    // 直接点开始（未在下拉框切过、或从配置还原的定位模式）也单向同步抓包开关
                    EnsureCaptureSettingEnabled(mode);
                    if (_positionService is null || !NpcapDetector.IsInstalled())
                    {
                        _log.LogWarning("[录制] 无法开始：未检测到 Npcap");
                        await _dialogService.ShowNetworkSettingsAsync();
                        return;   // 硬阻塞：弹窗后中止本次录制
                    }
                    _positionService.Acquire("Recorder");   // Q25：租约 +1（幂等；已有会话时只计数，不打断）
                    _trackRecorder = new PositionTrackRecorder(_positionService, _headingService);
                }

                // 小地图朝向：录制即自动启用（含纯宏模式），供录制页实时显示 + 定位轨迹记录。
                // 朝向服务是 DI 单例、无租约——记下录制前状态，收摊只关自己开的（地图页/预览可能共用）。
                _headingWasRunning = _headingService?.IsRunning == true;
                if (!_headingWasRunning) _headingService?.Start();
                _headingUiTimer.Start();

                PositionGateAvailable = _positionService is { IsRunning: true };
                // 每次开始录制时现查当前绑定——用户可能刚在设置页改过键，VM 是 Singleton，不能缓存
                var suppressed = _hotkeyCoordinator?.GetBoundKeyCodes("RecordStart", "RecordStop");
                _currentSession = new MacroSession(_automationService.CurrentHwnd, needPosition ? _positionService : null, suppressed,
                    _gameService, _renderContextManager, _macroTemplateService);
                IsRecording = true;
                _timer.Start();
            }
            else
            {
                var session = _currentSession;
                var recMode = _activeRecordMode;
                // 坑2：纯宏按「有键鼠事件」判定，其余模式恒保存（纯定位 events 为空正常）
                var hasData = recMode == RecordMode.MacroOnly
                    ? session is { EventCount: > 0 }
                    : session != null;
                if (AutoSaveOnStop && hasData)
                {
                    //   自动保存：不弹窗直接落盘，成功后内部释放并清空会话
                    IsRecording = false;
                    _timer.Stop();
                    StopHeadingUi();
                    StatusText = "正在自动保存…";
                    // 先 Snapshot 取副本（防丢轨迹）；Dispose 与租约释放都放 finally，保存抛异常也不漏
                    var track = _trackRecorder?.Snapshot() ?? new List<PositionTrackPoint>();
                    try
                    {
                        await SaveSessionAsync(session!, track, silent: true);
                    }
                    finally
                    {
                        _trackRecorder?.Dispose();
                        _trackRecorder = null;
                        _positionService?.Release("Recorder");
                        // 朝向服务收摊护栏（自动保存路径不走 StopRecording，需在此同步释放）
                        if (!_headingWasRunning) _headingService?.Stop();
                    }
                }
                else
                {
                    if (AutoSaveOnStop && !hasData)
                        _log.LogWarning("[录制页] 自动保存跳过：本次未录到任何事件");
                    StopRecording();
                    StatusText = "录制已停止，请点击保存";
                }
            }
        }

        /// <summary>录制中朝向实时显示：250ms 轮询 Latest。新鲜度门 2s 沿用地图追踪页先例；陈旧/未开启给独立文案。</summary>
        private void OnHeadingUiTick(object? sender, EventArgs e)
        {
            var latest = _headingService?.Latest;
            if (latest is null)
            {
                HeadingLiveText = _headingService is { IsRunning: true } ? "小地图朝向识别中…" : "小地图朝向未开启";
                return;
            }
            var ageSec = (DateTime.Now - latest.Timestamp).TotalSeconds;
            HeadingLiveText = ageSec <= 2.0
                ? $"小地图朝向 {latest.HeadingDegrees:F1}°｜置信度 {latest.Confidence:F2}"
                : $"小地图朝向 {latest.HeadingDegrees:F1}°（{ageSec:F0}s 未更新）";
        }

        /// <summary>收摊：停朝向显示轮询并清空文案（所有停止路径共用）。</summary>
        private void StopHeadingUi()
        {
            _headingUiTimer.Stop();
            HeadingLiveText = string.Empty;
        }

        private void StopRecording()
        {
            IsRecording = false;
            _timer.Stop();
            StopHeadingUi();
            _currentSession?.Dispose();
            // 定位轨迹录制器：退订 PositionChanged，保存前快照仍可读（Snapshot 返回副本）
            _trackRecorder?.Dispose();
            // 释放录制组抓包租约（纯宏模式未 Acquire，Release 幂等 no-op）
            _positionService?.Release("Recorder");
            // 朝向服务收摊护栏：只在录制前它没在跑时才关（录制时是我们开的）；录制前已在跑则留给原属方
            if (!_headingWasRunning) _headingService?.Stop();
        }

        [RelayCommand]
        private async Task SaveRecordAsync()
        {
            // 取数顺序（防丢轨迹）：Snapshot → Dispose → 置 null → 再保存
            var track = _trackRecorder?.Snapshot() ?? new List<PositionTrackPoint>();
            if (IsRecording) StopRecording();
            _trackRecorder?.Dispose();
            _trackRecorder = null;

            var session = _currentSession;
            var recMode = _activeRecordMode;
            // 坑2：纯宏维持「有事件才存」，其余模式恒保存（纯定位事件为空是正常的）
            var hasData = recMode == RecordMode.MacroOnly
                ? session is { EventCount: > 0 }
                : session != null;
            if (session == null || !hasData)
            {
                await _dialogService.ShowInfoAsync("提示", "没有录制的数据。");
                return;
            }

            await SaveSessionAsync(session, track);
        }

        /// <summary>保存会话为宏文件。名称框有值→用它（重名自动 -2、-3 递增）；留空→默认名 Nte_年月日_时分秒。按录制模式分：纯宏 v1 / 合并 v2 / 双路 v2 / 纯定位 v2（小时切分）。</summary>
        private async Task SaveSessionAsync(IMacroSession session, List<PositionTrackPoint> track, bool silent = false)
        {
            if (!_automationService.TryGetClientRegion(out var gx, out var gy, out var gw, out var gh, out var dpi))
            {
                StatusText = "保存失败：请先绑定游戏窗口";
                await _dialogService.ShowInfoAsync("无法保存", "请先绑定游戏窗口");
                return;
            }

            var info = new MacroInfo { X = gx, Y = gy, Width = gw, Height = gh, RecordDpi = dpi };
            var mergedMacro = session.GetMergedMacro(info);   // 内部 CleanupTail：清尾部热键 KeyDown / 补合成释放

            // 回放位置门控：勾了但没坐标 → 强制 Off + WARN；v1 只出 StartOnly，Continuous 留 JSON 手改
            var hasPosition = mergedMacro.MacroEvents?.Any(e => e?.Position != null) == true;
            var radius = double.TryParse(PositionGateRadiusText, out var r) && r > 0 ? r : 300;
            var gateMode = PositionGateEnabled && hasPosition ? PositionGateMode.StartOnly : PositionGateMode.Off;
            if (PositionGateEnabled && !hasPosition)
                _log.LogWarning("[录制] 已勾选「回放前校验位置」，但本次录制未抓到任何坐标，已按关闭保存");
            info.PositionGate = gateMode;
            info.PositionGateRadiusCm = radius;
            info.PositionGateCheckEvery = 20;

            // 命名：输入了就用输入（自动编号）；留空用默认名。不再弹对话框。
            var baseName = string.IsNullOrWhiteSpace(MacroName)
                ? $"Nte_{DateTime.Now:yyyyMMdd_HHmmss}"
                : SanitizeFileName(MacroName.Trim());

            Directory.CreateDirectory(MacroDir);
            var macroPath = UniqueMacroPath(baseName);
            var stem = Path.GetFileNameWithoutExtension(macroPath);
            var recMode = _activeRecordMode;   // 本次录制锁定的快照，不受录制中改动配置影响

            var jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            };

            // ── 纯宏：现状格式（SchemaVersion 1，PositionTrack 保持空列表） ──
            if (recMode == RecordMode.MacroOnly)
            {
                info.RecordMode = RecordMode.MacroOnly;
                if (!await WriteOneAsync(macroPath, mergedMacro, jsonOptions)) return;
                await FinishSaveAsync(Path.GetFileName(macroPath), silent);
                return;
            }

            // ── 合并勾选：单文件写全量轨迹（SchemaVersion 2） ──
            if (recMode == RecordMode.MacroPosition && IsMergePositionChecked)
            {
                info.RecordMode = RecordMode.MacroPosition;
                info.PositionSampleCount = track.Count;
                var merged = new MacroFile
                {
                    SchemaVersion = 2,
                    Info = info,
                    MacroEvents = mergedMacro.MacroEvents ?? new(),
                    PositionTrack = track
                };
                if (!await WriteOneAsync(macroPath, merged, jsonOptions)) return;
                await FinishSaveAsync(Path.GetFileName(macroPath), silent);
                return;
            }

            // ── 合并不勾选（Q14/Q15）：双路保存，各自尝试、不回滚 ──
            if (recMode == RecordMode.MacroPosition)
            {
                var macroFile = new MacroFile
                {
                    SchemaVersion = 2,
                    Info = BuildInfo(RecordMode.MacroPosition, track.Count, info),
                    MacroEvents = mergedMacro.MacroEvents ?? new(),
                    PositionTrack = new()
                };
                var posPath = Path.Combine(MacroDir, stem + ".定位.json");
                var posFile = new MacroFile
                {
                    SchemaVersion = 2,
                    Info = BuildInfo(RecordMode.PositionOnly, track.Count, info),
                    MacroEvents = new(),
                    PositionTrack = track
                };
                Exception? err = null;
                var done = "";
                try
                {
                    await WriteOneCoreAsync(macroPath, macroFile, jsonOptions);
                    done += $"宏已保存: {Path.GetFileName(macroPath)}";
                }
                catch (Exception ex)
                {
                    err = ex;
                    _log.LogWarning($"[录制] 宏保存失败: {ex.Message}");
                }
                try
                {
                    await WriteOneCoreAsync(posPath, posFile, jsonOptions);
                    done += (done.Length > 0 ? " / " : "") + $"定位已保存: {Path.GetFileName(posPath)}";
                }
                catch (Exception ex)
                {
                    err ??= ex;
                    _log.LogWarning($"[录制] 定位保存失败: {ex.Message}");
                }
                // Q15：两路结果都留痕；两路都成功 → INFO（锁定规则），任一路失败 → WARN
                if (err is null)
                    _log.LogInfo($"[录制] {done}");
                else
                    _log.LogWarning($"[录制] {done}");
                if (err is not null)
                {
                    StatusText = "保存失败";
                    await _dialogService.ShowInfoAsync("保存失败", $"保存未全部完成（{done}）\n{err.Message}");
                    return;
                }
                await FinishSaveAsync(done, silent);
                return;
            }

            // ── 纯定位（Q8/Q21）：按录制相对时间小时切分，仅此模式切 ──
            const int HourMs = 3_600_000;
            var parts = Math.Max(1, track.Count == 0 ? 1 : track[^1].TimeMs / HourMs + 1);
            var saved = new List<string>();
            try
            {
                for (var k = 0; k < parts; k++)
                {
                    var seg = track.Where(p => p.TimeMs / HourMs == k).ToList();
                    var name = parts == 1 ? stem + ".定位.json" : $"{stem}.定位_part{k + 1}.json";
                    var path = Path.Combine(MacroDir, name);
                    var mf = new MacroFile
                    {
                        SchemaVersion = 2,
                        Info = BuildInfo(RecordMode.PositionOnly, seg.Count, info),
                        MacroEvents = new(),
                        PositionTrack = seg
                    };
                    await WriteOneCoreAsync(path, mf, jsonOptions);
                    saved.Add(name);
                }
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 定位保存失败: {ex.Message}");
                StatusText = "保存失败";
                await _dialogService.ShowInfoAsync("保存失败", ex.Message);
                return;
            }
            await FinishSaveAsync(string.Join(" / ", saved), silent);
        }

        /// <summary>写单个宏文件；失败抛给调用方（双路聚合 / 小时切分各自 catch）。</summary>
        private static async Task WriteOneCoreAsync(string path, MacroFile mf, JsonSerializerOptions opts)
        {
            using var fs = File.Create(path);
            await JsonSerializer.SerializeAsync(fs, mf, opts);
        }

        /// <summary>单路写入的友好包装：失败打 ERROR + 弹窗，返回 false 让调用方提前返回。</summary>
        private async Task<bool> WriteOneAsync(string path, MacroFile mf, JsonSerializerOptions opts)
        {
            try
            {
                await WriteOneCoreAsync(path, mf, opts);
                return true;
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 保存失败: {ex.Message}");
                StatusText = "保存失败";
                await _dialogService.ShowInfoAsync("保存失败", ex.Message);
                return false;
            }
        }

        /// <summary>从会话 Info 复制公共字段 + 按模式/点数构造落盘 Info（双文件两路 RecordMode 不同）。</summary>
        private static MacroInfo BuildInfo(RecordMode mode, int sampleCount, MacroInfo src) => new()
        {
            X = src.X, Y = src.Y, Width = src.Width, Height = src.Height, RecordDpi = src.RecordDpi,
            PositionGate = src.PositionGate,
            PositionGateRadiusCm = src.PositionGateRadiusCm,
            PositionGateCheckEvery = src.PositionGateCheckEvery,
            RecordMode = mode,
            PositionSampleCount = sampleCount
        };

        /// <summary>保存成功收尾：状态栏 + 可选弹窗 + 释放会话 + 刷新列表。</summary>
        private async Task FinishSaveAsync(string label, bool silent)
        {
            StatusText = $"已保存: {label}";
            if (!silent) await _dialogService.ShowInfoAsync("成功", "宏已保存！");
            _currentSession?.Dispose();
            _currentSession = null;
            RefreshMacros();   // 连续保存自动 -2、-3 递增：列表立即刷新
        }

        /// <summary>宏名自动编号：尾部 -数字 先剥掉，再找第一个空位（血条 → 血条-2 → 血条-3…）。</summary>
        private string UniqueMacroPath(string rawName)
        {
            var baseName = System.Text.RegularExpressions.Regex.Replace(rawName, @"-\d+$", "");
            if (string.IsNullOrEmpty(baseName)) baseName = "未命名宏";
            var p = Path.Combine(MacroDir, baseName + ".json");
            for (var n = 2; File.Exists(p); n++)
                p = Path.Combine(MacroDir, $"{baseName}-{n}.json");
            return p;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        // ---------- 宏列表 ----------

        /// <summary>扫描宏目录生成列表（按修改时间倒序；解析失败的标「损坏」）。</summary>
        [RelayCommand]
        private void RefreshMacros()
        {
            MacroFiles.Clear();
            Directory.CreateDirectory(MacroDir);
            foreach (var f in Directory.GetFiles(MacroDir, "*.json").OrderByDescending(File.GetLastWriteTime))
            {
                var fi = new FileInfo(f);
                var meta = ReadMacroMeta(f);
                MacroFiles.Add(new MacroFileRow(
                    fi.Name,
                    fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                    fi.Length < 1024 ? $"{fi.Length} B" : $"{fi.Length / 1024.0:F1} KB",
                    meta.Steps < 0 ? "损坏" : $"{meta.Steps} 步",
                    meta.TypeLabel, meta.PositionSampleCount, meta.CanPlay));
            }
        }

        /// <summary>读宏文件的展示元信息：步数 / 类型 / 定位点数 / 是否可回放。</summary>
        private static (int Steps, string TypeLabel, int PositionSampleCount, bool CanPlay) ReadMacroMeta(string path)
        {
            try
            {
                var mf = JsonSerializer.Deserialize<MacroFile>(File.ReadAllText(path), MacroJsonOpts);
                if (mf is null) return (-1, "-", 0, false);
                var steps = mf.MacroEvents.Count;
                var pts = mf.PositionTrack?.Count ?? 0;
                // 坑1：纯定位文件事件数为 0，此时按定位点数判定"非空"，不标损坏
                if (steps == 0 && pts == 0) return (-1, "-", 0, false);
                var mode = mf.Info?.RecordMode ?? RecordMode.MacroOnly;
                // 坑3 精确版：MacroPosition 且轨迹空 = 双文件的「宏半边」，按「宏」展示
                var (type, canPlay) = mode switch
                {
                    RecordMode.PositionOnly => ("定位", false),
                    RecordMode.MacroPosition => (pts > 0 ? "合并" : "宏", true),
                    _ => ("宏", true)
                };
                // 旧宏（无 RecordMode 字段）但有 PositionTrack：按合并展示
                if (mode == RecordMode.MacroOnly && pts > 0) (type, canPlay) = ("合并", true);
                return (steps, type, pts, canPlay);
            }
            catch { return (-1, "-", 0, false); } // 解析失败按损坏显示，不让单个坏文件炸整个列表
        }

        [RelayCommand]
        private async Task ReplayMacroAsync(MacroFileRow? row)
        {
            if (row == null) return;
            // 双击行与 ▶ 按钮共用本命令：纯定位文件无键鼠事件，直接友好提示，别走到 PlayFromFileAsync 抛「宏文件没有事件」
            if (!row.CanPlay) { await _dialogService.ShowInfoAsync("提示", row.PlayDisabledReason); return; }
            if (IsPlaying) { await _dialogService.ShowInfoAsync("提示", "正在回放中，请先停止。"); return; }
            if (!EngineGuard.EnsureReady()) return;
            await PlayFromFileAsync(Path.Combine(MacroDir, row.FileName));
        }

        /// <summary>用系统默认编辑器打开宏 JSON（可视化编辑器为后续功能）。</summary>
        [RelayCommand]
        private void EditMacro(MacroFileRow? row)
        {
            if (row == null) return;
            var path = Path.Combine(MacroDir, row.FileName);
            if (!File.Exists(path)) { RefreshMacros(); return; }
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 打开宏文件失败: {ex.Message}");
            }
        }

        [RelayCommand]
        private void RenameMacro(MacroFileRow? row)
        {
            if (row == null || IsPlaying) return;
            var oldPath = Path.Combine(MacroDir, row.FileName);
            if (!File.Exists(oldPath)) { RefreshMacros(); return; }

            var newName = RenameDialog.Show("重命名宏", row.DisplayName);
            if (string.IsNullOrWhiteSpace(newName)) return;
            newName = SanitizeFileName(newName.Trim());

            var newPath = Path.Combine(MacroDir, newName + ".json");
            if (string.Equals(newPath, oldPath, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(newPath))
            {
                _log.LogWarning($"[录制页] 重命名失败：「{newName}」已存在");
                return;
            }
            try
            {
                File.Move(oldPath, newPath);
                _log.LogInfo($"[录制页] 已重命名: {row.FileName} → {newName}.json");
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 重命名失败: {ex.Message}");
            }
            RefreshMacros();
        }

        [RelayCommand]
        private async Task DeleteMacroAsync(MacroFileRow? row)
        {
            if (row == null || IsPlaying) return;
            var path = Path.Combine(MacroDir, row.FileName);

            if (!await UiMessageBox.ConfirmAsync("删除宏",
                    $"确定删除宏「{row.DisplayName}」吗？此操作不可恢复。"))
                return;

            try
            {
                File.Delete(path);
                _log.LogInfo($"[录制页] 已删除宏: {row.FileName}");
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 删除失败: {ex.Message}");
            }
            RefreshMacros();
        }

        /// <summary>导出定位轨迹 CSV（Q19）：列 = 录制时间ms, 抓包时间, X, Y, Z, Px, Py, Area。</summary>
        [RelayCommand]
        private async Task ExportPositionCsvAsync(MacroFileRow? row)
        {
            if (row == null || !row.HasPositionData) return;
            var src = Path.Combine(MacroDir, row.FileName);
            if (!File.Exists(src)) { RefreshMacros(); return; }

            MacroFile mf;
            try
            {
                mf = JsonSerializer.Deserialize<MacroFile>(File.ReadAllText(src), MacroJsonOpts) ?? new MacroFile();
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 读取定位轨迹失败: {ex.Message}");
                return;
            }
            if (mf.PositionTrack == null || mf.PositionTrack.Count == 0) return;

            var target = _fileDialogService.PickSaveFile("CSV 文件 (*.csv)|*.csv",
                Path.GetFileNameWithoutExtension(row.FileName) + "_定位.csv", MacroDir);
            if (target == null) return;

            try
            {
                using var sw = new StreamWriter(target, false, System.Text.Encoding.UTF8);
                // 末三列为朝向诊断三件套（v2+，可空）：朝向角、朝向样本年龄ms、置信度。旧文件无此字段→空字符串。
                sw.WriteLine("录制时间ms,抓包时间,X,Y,Z,Px,Py,Area,朝向角,朝向年龄ms,置信度");
                foreach (var p in mf.PositionTrack)
                {
                    var s = p.Position;
                    var area = (s.AreaName ?? string.Empty).Replace(",", " ").Replace("\r", " ").Replace("\n", " ");
                    var deg = p.HeadingDeg.HasValue ? p.HeadingDeg.Value.ToString("F1") : string.Empty;
                    var age = p.HeadingAgeMs?.ToString() ?? string.Empty;
                    var conf = p.HeadingConf.HasValue ? p.HeadingConf.Value.ToString("F2") : string.Empty;
                    sw.WriteLine($"{p.TimeMs},{s.Timestamp:yyyy-MM-dd HH:mm:ss.fff},{s.X:F2},{s.Y:F2},{s.Z:F2},{s.MapPx:F2},{s.MapPy:F2},{area},{deg},{age},{conf}");
                }
                _log.LogInfo($"[录制页] 已导出定位轨迹 CSV: {target}（{mf.PositionTrack.Count} 点）");
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 导出 CSV 失败: {ex.Message}");
                await _dialogService.ShowInfoAsync("导出失败", ex.Message);
            }
        }

        /// <summary>导入：把别处的宏复制进 MacroDir（与调度器「选择宏文件」同模式）。</summary>
        [RelayCommand]
        private void ImportMacro()
        {
            var path = _fileDialogService.PickOpenFile("宏文件 (*.json)|*.json", MacroDir);
            if (path == null) return;
            Directory.CreateDirectory(MacroDir);
            var fileName = Path.GetFileName(path);
            var target = Path.Combine(MacroDir, fileName);
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Copy(path, target, overwrite: true); }
                catch (Exception ex)
                {
                    _log.LogError($"[录制页] 导入失败: {ex.Message}");
                    return;
                }
            }
            _log.LogInfo($"[录制页] 已导入宏: {fileName}");
            RefreshMacros();
        }

        // ---------- 回放 ----------

        /// <summary>选择宏文件回放；再次点击停止并释放所有按键。</summary>
        [RelayCommand]
        private async Task TogglePlayAsync()
        {
            if (IsPlaying)
            {
                _macroPlayer.Stop();
                StatusText = "回放已停止";
                return;
            }

            if (IsRecording)
            {
                await _dialogService.ShowInfoAsync("提示", "请先停止录制再回放宏。");
                return;
            }

            if (!EngineGuard.EnsureReady()) return;

            var path = _fileDialogService.PickOpenFile("宏文件 (*.json)|*.json", MacroDir);
            if (path == null) return;

            await PlayFromFileAsync(path);
        }

        /// <summary>加载并回放指定宏文件（按钮选文件与列表回放共用一条路径）。</summary>
        private async Task PlayFromFileAsync(string path)
        {
            if (IsRecording)
            {
                await _dialogService.ShowInfoAsync("提示", "请先停止录制再回放宏。");
                return;
            }

            MacroFile macro;
            try
            {
                macro = JsonSerializer.Deserialize<MacroFile>(await File.ReadAllTextAsync(path), MacroJsonOpts)
                        ?? throw new InvalidOperationException("宏文件内容为空");
                if (macro.MacroEvents.Count == 0) throw new InvalidOperationException("宏文件没有事件");
                if (macro.Info.Width <= 0 || macro.Info.Height <= 0) throw new InvalidOperationException("宏文件缺少画面尺寸信息");
            }
            catch (Exception ex)
            {
                _log.LogError($"[录制页] 读取宏失败: {ex.Message}");
                await _dialogService.ShowInfoAsync("无法回放", $"读取宏文件失败：{ex.Message}");
                return;
            }

            var hwnd = _automationService.CurrentHwnd;
            if (hwnd == IntPtr.Zero || !_automationService.TryGetClientRegion(out _, out _, out var w, out var h, out _))
            {
                await _dialogService.ShowInfoAsync("无法回放", "请先绑定游戏窗口并开启截图引擎。");
                return;
            }

            try
            {
                await _laneCoordinator.PreemptForUserTaskAsync();
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[录制页] 启动前清场失败（忽略继续）: {ex.Message}");
            }

            _playTask = _macroPlayer.PlayAsync(macro, hwnd, w, h);
            IsPlaying = true;
            _timer.Start();
            StatusText = "正在回放...";

            TaskRuntimeRegistry.Register(this);
            try
            {
                await _playTask;
                StatusText = "回放完成";
            }
            catch (OperationCanceledException)
            {
                StatusText = "回放已停止";
            }
            catch (Exception ex)
            {
                StatusText = "回放失败";
                _log.LogError($"[录制页] 回放失败: {ex.Message}");
                await _dialogService.ShowInfoAsync("回放失败", ex.Message);
            }
            finally
            {
                TaskRuntimeRegistry.Unregister(this);
                _playTask = null;
                IsPlaying = false;
                _timer.Stop();
            }
        }

        /// <summary>供任务车道在启动其它任务时停止回放。</summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            _macroPlayer.Stop();
            var task = _playTask;
            if (task != null)
                try { await task.WaitAsync(timeout); } catch { /* 等待超时不影响停止结果 */ }
        }

        /// <summary>宏回放需要用户选择文件，不参与守护恢复。</summary>
        public bool TryStart() => false;

        public void Dispose()
        {
            _automationService.OnRunningStateChanged -= OnEngineRunningChanged;
            _timer.Stop();
            if (IsPlaying) _macroPlayer.Stop();
            StopRecording();
        }

        /// <summary>引擎状态变化（可能来自引擎收尾线程）：引擎停止时自动结束录制。</summary>
        private void OnEngineRunningChanged(bool isRunning)
        {
            if (isRunning || !IsRecording) return;
            _log.LogInfo("[录制页] 截图引擎已停止 → 自动结束录制");
            var app = System.Windows.Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
                app.Dispatcher.BeginInvoke(new Action(AbortRecordingOnEngineStop));
            else
                AbortRecordingOnEngineStop();
        }

        private void AbortRecordingOnEngineStop()
        {
            if (!IsRecording) return;
            StopRecording();
            StatusText = "截图引擎已停止，录制已结束";
        }
    }
}