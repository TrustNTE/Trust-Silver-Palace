using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrustSP.Models.Heading;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Position.Silver;

namespace TrustSP.ViewModels.Windows
{
    /// <summary>楼层下拉选项（多层室内手动切层用）。</summary>
    public sealed class SilverFloorChoice
    {
        public SilverIndoorFloor Floor { get; }
        public string Label { get; }

        public SilverFloorChoice(SilverIndoorFloor floor)
        {
            Floor = floor;
            Label = floor.FullLabel;
        }

        public override string ToString() => Label;
    }

    /// <summary>
    /// 白银之城定位地图窗口 VM（MVVM：View 只负责滚动跟随/瓦片视口，本类不持有任何控件引用）。
    ///
    /// 数据链路：
    ///   SilverLocationTracker（DI 单例，抓包线程逐帧 Updated）
    ///   → ApplyLocation：按 map_id + 世界 XY 判定地表主城 / 下水道楼层
    ///   → 对应地图的 WorldToPixel → 界面线程：坐标 + 瓦片 + 标记朝向
    ///
    /// 两档显示（参考 TrustNTE MapMatchDebugWindow）：
    ///   1:1 原生瓦片：TileMapCanvas 只加载视口内 1024² 瓦片（默认开启，跟随红点滚动）
    ///   缩略图：整图异步解码（约 6MB），整图自适应窗口
    /// 切换地图（地表 ↔ 下水道、楼层切换）时同步换瓦片目录/网格/画布尺寸/缩略图。
    /// 朝向优先取 IHeadingService（小地图箭头旋转匹配）；未收到朝向时退回相邻坐标差分。
    /// </summary>
    public partial class SilverMapWindowViewModel : ObservableObject
    {
        private const int PreviewDecodeWidth = 1536;
        private const double MoveThresholdPx = 5; // 原图 px，约 1.95m；过滤静止量化抖动

        private readonly SilverLocationTracker _tracker;
        private readonly IDpsCoreService _core;
        private readonly IHeadingService _headingService;
        private readonly IDispatcherService _dispatcher;
        private readonly ILogService _log;
        private readonly SilverMapMeta? _meta;
        private readonly SilverIndoorMeta? _indoorMeta;
        private readonly string _metaError = "";

        // 当前命中的室内/下水道楼层；null = 地表主城（地图主城 meta）。
        private volatile SilverIndoorFloor? _activeFloor;
        private SilverIndoorFloor? _uiFloor;
        // 用户手动切的楼层（仅在同一室内且坐标仍在矩形内时生效，离开室内自动清空）。
        private SilverIndoorFloor? _manualFloor;
        private SilverLocationSync? _lastLocation;
        private int _previewVersion;
        private bool _syncingFloorChoice;
        private bool _headingStartedByMe;
        private bool _isWindowActive;
        private bool _hasHeading; // 收到过小地图朝向：此后不再用位移差分覆盖（与 TrustNTE MapMatchDebug 一致）

        [ObservableProperty] private BitmapImage? _mapImage;
        [ObservableProperty] private double _markerX;
        [ObservableProperty] private double _markerY;
        [ObservableProperty] private bool _isMarkerVisible;
        [ObservableProperty] private bool _isFallbackMarkerVisible;

        /// <summary>标记运动角（度）：屏幕坐标系 Y 向下、顺时针为正。有朝向结果时 = HeadingDegrees - 90；否则由相邻两帧原图坐标差分 atan2(dY,dX) 得到。</summary>
        [ObservableProperty] private double _markerAngle;

        /// <summary>原版玩家箭头贴图（朝上），旋转角 = MarkerAngle + 90°；朝向模式下即 HeadingDegrees。</summary>
        public BitmapImage? MarkerArrowImage { get; }
        public double MarkerHeadingAngle => MarkerAngle + 90.0;

        partial void OnMarkerAngleChanged(double value) => OnPropertyChanged(nameof(MarkerHeadingAngle));

        [ObservableProperty] private string _statusText = "正在加载地图…";
        /// <summary>当前定位标题：地面 · 布客区 / 地下 · 教堂南区下水道 · 地下一层。</summary>
        [ObservableProperty] private string _locationTitle = "等待定位…";
        /// <summary>最近一帧详细坐标信息（世界/像素/瓦片/子区域/move_type）。</summary>
        [ObservableProperty] private string _coordText = "";
        /// <summary>小地图箭头识别出的角色真实朝向（0°=上，顺时针）。</summary>
        [ObservableProperty] private string _headingText = "朝向：未识别";

        /// <summary>true = 1:1 原生瓦片显示（6144×4096，虚拟加载）；false = 缩略图整图自适应。</summary>
        [ObservableProperty] private bool _isOneToOne = true;
        [ObservableProperty] private Stretch _mapStretch = Stretch.None;
        [ObservableProperty] private string _resolutionLabel = "切换到缩略图";

        /// <summary>当前地图画布的显示尺寸（1:1 = 原图尺寸，缩略图 = 解码后尺寸），绑定到 Grid.Width/Height。</summary>
        [ObservableProperty] private double _mapCanvasWidth = 6144;
        [ObservableProperty] private double _mapCanvasHeight = 4096;

        /// <summary>跟随模式：红点保持在视口中央，地图随坐标自动滚动（仅 1:1 模式生效）。</summary>
        [ObservableProperty] private bool _isFollowMode = true;
        [ObservableProperty] private string _followLabel = "跟随：开";

        // 抓包会话统一归 IDpsCoreService：启动页开关与打开定位地图自动启动共用同一会话，本窗口不自带独立启停按钮。
        // ── 下水道多层手动切层（仅在当前室内有 2 层以上时显示） ──
        [ObservableProperty] private IReadOnlyList<SilverFloorChoice> _floorChoices = Array.Empty<SilverFloorChoice>();
        [ObservableProperty] private SilverFloorChoice? _selectedFloorChoice;
        [ObservableProperty] private bool _hasFloorSelector;

        // ── 绑定给 TileMapCanvas 的地图元数据（跟随当前地图：地表主城 / 下水道楼层） ──
        public string TileDirectory => _activeFloor?.TileDirectory ?? _meta?.TileDirectory ?? "";
        public int TileSize => _activeFloor?.TileSize ?? _meta?.TileSize ?? 1024;
        public int GridCols => _activeFloor?.GridCols ?? _meta?.Grid.Cols ?? 6;
        public int GridRows => _activeFloor?.GridRows ?? _meta?.Grid.Rows ?? 4;
        public bool IsPreviewVisible => !IsOneToOne;

        private double ActiveCanvasWidth => _activeFloor?.CanvasWidth ?? _meta?.Canvas.Width ?? 6144;
        private double ActiveCanvasHeight => _activeFloor?.CanvasHeight ?? _meta?.Canvas.Height ?? 4096;
        private string CurrentMapLabel => _activeFloor?.FullLabel ?? LocationTitle;

        /// <summary>红点位置已更新（当前显示坐标系），视图据此滚动 ScrollViewer（仅 1:1 + 跟随开后生效）。</summary>
        public event Action<double, double>? MarkerMoved;

        /// <summary>手动“回到定位点”请求：即使跟随关闭也强制把视口滚到红点中央。</summary>
        public event Action? RecenterRequested;

        // 标记始终保存原图坐标（6144×4096 坐标系）。
        private double _fullMarkerX = -1;
        private double _fullMarkerY = -1;

        public SilverMapWindowViewModel(
            SilverLocationTracker tracker,
            IDpsCoreService core,
            IHeadingService headingService,
            IDispatcherService dispatcher,
            ILogService log)
        {
            _tracker = tracker;
            _core = core;
            _headingService = headingService;
            _dispatcher = dispatcher;
            _log = log;
            MarkerArrowImage = LoadMarkerArrow();

            try
            {
                _meta = SilverMapMeta.LoadDefault();
            }
            catch (Exception ex)
            {
                _meta = null;
                _metaError = ex.Message;
                _log.LogWarning($"[定位地图] 地图元数据加载失败：{ex.Message}");
            }

            try
            {
                _indoorMeta = SilverIndoorMeta.TryLoadDefault();
            }
            catch (Exception ex)
            {
                _indoorMeta = null;
                _log.LogWarning($"[定位地图] 室内楼层元数据加载失败：{ex.Message}");
            }

            if (_meta == null)
                StatusText = $"地图配置加载失败：{_metaError}";
            UpdateCanvasSize();
            _ = LoadPreviewAsync();
            SyncCaptureState();
        }

        // ───────────────────────── 窗口生命周期（由 SilverMapWindowService 调用） ─────────────────────────

        public void OnWindowShown()
        {
            _isWindowActive = true;
            _tracker.Updated -= OnLocation;
            _tracker.Updated += OnLocation;
            _core.CoreStateChanged -= OnCoreStateChanged;
            _core.CoreStateChanged += OnCoreStateChanged;
            _headingService.HeadingChanged -= OnHeadingChanged;
            _headingService.HeadingChanged += OnHeadingChanged;

            // 打开定位地图即自动开启小地图朝向识别；若检测服务已由其他模块启动，关闭窗口时不再越权停止。
            if (!_headingService.IsRunning)
            {
                _headingService.Start();
                _headingStartedByMe = true;
            }

            _hasHeading = false; // 本次打开先等新朝向；最新结果仍新鲜时下面会立即恢复朝向锁定
            var latestHeading = _headingService.Latest;
            if (latestHeading != null && DateTime.Now - latestHeading.Timestamp <= TimeSpan.FromSeconds(2))
                _dispatcher.BeginInvoke(() => ApplyHeadingOnUi(latestHeading.HeadingDegrees));

            _dispatcher.BeginInvoke(() =>
            {
                SyncCaptureState();
                var last = _tracker.Last;
                if (last != null) ApplyLocation(last);
            });

            // 打开定位地图同时自动确保白银抓包定位在跑；关闭窗口不主动停抓包，避免影响 DPS/启动页共用会话。
            _ = EnsureCaptureStartedAsync();
        }

        public void OnWindowClosed()
        {
            _isWindowActive = false;
            _tracker.Updated -= OnLocation;
            _core.CoreStateChanged -= OnCoreStateChanged;
            _headingService.HeadingChanged -= OnHeadingChanged;
            if (_headingStartedByMe && _headingService.IsRunning)
                _headingService.Stop();
            _headingStartedByMe = false;
        }

        /// <summary>抓包未运行时自动用推荐网卡开启白银抓包会话（地图定位数据源，失败只提示不抛异常）。</summary>
        private async Task EnsureCaptureStartedAsync()
        {
            if (_core.IsCaptureRunning) return;
            try
            {
                _dispatcher.BeginInvoke(() => StatusText = "正在自动开启白银抓包定位…");
                var detect = await _core.DetectAsync(CancellationToken.None);
                var device = detect.RecommendedDevice ?? detect.Devices.FirstOrDefault()?.Name;
                if (string.IsNullOrWhiteSpace(device))
                {
                    _log.LogWarning("[定位地图] 自动开启抓包失败：未找到可用网卡");
                    _dispatcher.BeginInvoke(() => StatusText = "自动开启抓包失败：未找到可用网卡（请到启动页网卡设置选择）");
                    return;
                }

                await _core.StartCaptureAsync(device, CancellationToken.None);
                _log.LogInfo($"[定位地图] 已自动开启白银抓包定位 | 网卡={device}");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[定位地图] 自动开启抓包失败：{ex.Message}");
                _dispatcher.BeginInvoke(() => StatusText = $"自动开启抓包失败：{ex.Message}");
            }
        }

        /// <summary>小地图朝向回调（后台线程）→ UI 线程旋转地图标记。</summary>
        private void OnHeadingChanged(HeadingResult r)
        {
            _dispatcher.BeginInvoke(() => ApplyHeadingOnUi(r.HeadingDegrees));
        }

        /// <summary>
        /// 应用小地图朝向：img_map_arrow.png 原始朝上，MarkerAngle 约定为 0°=右，因此写 heading - 90，
        /// 使 MarkerHeadingAngle = MarkerAngle + 90 = heading，箭头与游戏小地图同向。
        /// </summary>
        private void ApplyHeadingOnUi(double headingDegrees)
        {
            if (!_isWindowActive) return;
            _hasHeading = true;
            MarkerAngle = headingDegrees - 90.0;
            HeadingText = $"角色朝向 {headingDegrees:F0}°（0°=上，顺时针）";
        }

        // ───────────────────────── 标记贴图与缩略图加载 ─────────────────────────

        /// <summary>加载 Assets\SilverMaps\img_map_arrow.png；OnLoad 解码后释放文件句柄，缺失时回退红点。</summary>
        private BitmapImage? LoadMarkerArrow()
        {
            string path = Path.Combine(SilverMapMeta.ResolveDefaultDirectory(), "img_map_arrow.png");
            if (!File.Exists(path))
            {
                _log.LogDebug($"[定位地图] 未找到玩家箭头贴图，回退红点：{path}");
                return null;
            }
            try
            {
                var img = new BitmapImage();
                img.BeginInit();
                img.UriSource = new Uri(path, UriKind.Absolute);
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"[定位地图] 玩家箭头贴图加载失败，回退红点：{ex.Message}");
                return null;
            }
        }

        private async Task LoadPreviewAsync()
        {
            int version = ++_previewVersion;
            string? mapPath = _activeFloor?.ThumbnailPath ?? _meta?.ThumbnailPath;
            if (string.IsNullOrEmpty(mapPath) || !File.Exists(mapPath))
            {
                _log.LogWarning($"[定位地图] 找不到整图缩略图：{mapPath}");
                return;
            }

            try
            {
                int decodeWidth = (int)Math.Min(PreviewDecodeWidth, Math.Max(1, ActiveCanvasWidth));
                var img = await Task.Run(() =>
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.UriSource = new Uri(mapPath, UriKind.Absolute);
                    b.CacheOption = BitmapCacheOption.OnLoad;
                    b.DecodePixelWidth = decodeWidth;
                    b.EndInit();
                    b.Freeze();
                    return b;
                });
                _dispatcher.BeginInvoke(() =>
                {
                    if (version != _previewVersion) return; // 已切到别的图层，丢弃旧缩略图
                    MapImage = img;
                    UpdateCanvasSize();
                    RecalcMarker();
                });
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[定位地图] 缩略图加载失败：{ex.Message}");
            }
        }

        partial void OnIsOneToOneChanged(bool value)
        {
            OnPropertyChanged(nameof(IsPreviewVisible));
            UpdateCanvasSize();
        }

        partial void OnMapImageChanged(BitmapImage? value) => UpdateCanvasSize();

        private void UpdateCanvasSize()
        {
            if (IsOneToOne || MapImage == null || MapImage.PixelWidth <= 0)
            {
                MapCanvasWidth = ActiveCanvasWidth;
                MapCanvasHeight = ActiveCanvasHeight;
            }
            else
            {
                MapCanvasWidth = MapImage.PixelWidth;
                MapCanvasHeight = MapImage.PixelHeight;
            }
        }

        /// <summary>原图坐标 → 当前显示坐标的缩放系数：1:1 = 1；缩略图 = 原图宽 / 缩略图宽。</summary>
        private double FullToCurrent
        {
            get
            {
                if (IsOneToOne || MapImage == null || MapImage.PixelWidth <= 0) return 1.0;
                return ActiveCanvasWidth / MapImage.PixelWidth;
            }
        }

        // ───────────────────────── 地图切换（地表 ↔ 下水道楼层） ─────────────────────────

        /// <summary>UI 线程：把界面上的瓦片目录/网格/画布/缩略图切到当前 _activeFloor（null=地表）。</summary>
        private void SyncUiMapOnUi()
        {
            var floor = _activeFloor;
            if (ReferenceEquals(floor, _uiFloor)) return;
            _uiFloor = floor;

            OnPropertyChanged(nameof(TileDirectory));
            OnPropertyChanged(nameof(TileSize));
            OnPropertyChanged(nameof(GridCols));
            OnPropertyChanged(nameof(GridRows));

            MapImage = null; // 触发旧缩略图失效，重新按新图加载
            UpdateCanvasSize();
            UpdateFloorChoicesOnUi(floor);
            _ = LoadPreviewAsync();

            _log.LogDebug($"[定位地图] 切换地图：{(floor != null ? floor.FullLabel : "地面地图")} " +
                          $"画布 {ActiveCanvasWidth:F0}×{ActiveCanvasHeight:F0} 网格 {GridCols}×{GridRows}");
        }

        private void UpdateFloorChoicesOnUi(SilverIndoorFloor? floor)
        {
            _syncingFloorChoice = true;
            try
            {
                if (floor == null || _indoorMeta == null)
                {
                    FloorChoices = Array.Empty<SilverFloorChoice>();
                    SelectedFloorChoice = null;
                    HasFloorSelector = false;
                    return;
                }

                var floors = _indoorMeta.FloorsOfIndoor(floor.IndoorId);
                var choices = new List<SilverFloorChoice>(floors.Count);
                SilverFloorChoice? selected = null;
                foreach (var f in floors)
                {
                    var c = new SilverFloorChoice(f);
                    choices.Add(c);
                    if (f.FloorId == floor.FloorId) selected = c;
                }
                FloorChoices = choices;
                SelectedFloorChoice = selected;
                HasFloorSelector = choices.Count > 1;
            }
            finally
            {
                _syncingFloorChoice = false;
            }
        }

        partial void OnSelectedFloorChoiceChanged(SilverFloorChoice? value)
        {
            if (_syncingFloorChoice || value == null) return;
            var current = _activeFloor;
            if (current != null && value.Floor.FloorId == current.FloorId) return;

            _manualFloor = value.Floor;
            var last = _lastLocation;
            if (last != null) ApplyLocation(last);
        }

        // ───────────────────────── 定位更新 ─────────────────────────

        /// <summary>抓包线程回调：只在后台做纯计算，界面属性统一投递到 UI 线程。</summary>
        private void OnLocation(SilverLocationSync loc)
        {
            if (_meta == null) return;
            try
            {
                ApplyLocation(loc);
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[定位地图] 定位处理异常：{ex.Message}");
            }
        }

        private void ApplyLocation(SilverLocationSync loc)
        {
            var meta = _meta;
            if (meta == null) return;
            _lastLocation = loc;

            // 1) 判定当前地图：
            //    ① UDP MapId 属于下水道世界（103~106）且在楼层矩形内 → 直达；
            //    ② MapId 仍是地表子区域（100xxx）→ 官方 AreaChecker 粗包围盒 (X,Y,Z) 命中；
            //       地面室内（数探事务所）另需楼层图非透明图面命中，防止街道误判。
            //    游戏内真实楼层靠场景 AreaControl.InstanceID 判定，UDP 20002 不带 FloorID，
            //    因此同矩形多层（环塔 4 层）只能选默认层，由界面下拉手动切层。
            var autoFloor = _indoorMeta?.FindFloor(loc.MapId, loc.X, loc.Y, loc.Z);
            if (autoFloor == null)
            {
                _manualFloor = null;
            }
            SilverIndoorFloor? targetFloor = autoFloor;
            if (autoFloor != null && _manualFloor != null
                && _manualFloor.IndoorId == autoFloor.IndoorId)
            {
                targetFloor = _manualFloor;
            }

            bool mapChanged = !ReferenceEquals(_activeFloor, targetFloor);
            _activeFloor = targetFloor;
            if (mapChanged)
            {
                _fullMarkerX = -1; // 换图后坐标系不同，丢弃上一张图的差分基线
                _fullMarkerY = -1;
            }

            // 2) 用目标地图自己的中心/比例换算像素（地表：主城 39.0625cm/px；下水道：20cm/px）。
            double px, py, canvasW, canvasH;
            if (targetFloor != null)
            {
                (px, py) = targetFloor.WorldToPixel(loc.X, loc.Y);
                canvasW = targetFloor.CanvasWidth;
                canvasH = targetFloor.CanvasHeight;
            }
            else
            {
                (px, py) = meta.WorldToPixel(loc.X, loc.Y);
                canvasW = meta.Canvas.Width;
                canvasH = meta.Canvas.Height;
            }

            bool outside = !(px >= 0 && px <= canvasW && py >= 0 && py <= canvasH);
            double cx = Math.Clamp(px, 0, canvasW);
            double cy = Math.Clamp(py, 0, canvasH);

            double? angle = null;
            if (_fullMarkerX >= 0)
            {
                double dx = cx - _fullMarkerX;
                double dy = cy - _fullMarkerY;
                if (Math.Sqrt(dx * dx + dy * dy) >= MoveThresholdPx)
                    angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
            }
            _fullMarkerX = cx;
            _fullMarkerY = cy;

            var tile = targetFloor != null ? targetFloor.PixelToTile(cx, cy) : meta.PixelToTile(cx, cy);
            int tileId = targetFloor != null ? targetFloor.TileIdAt(tile.Col, tile.Row) : meta.TileIdAt(tile.Col, tile.Row);
            string tileIdText = tileId >= 0 ? tileId.ToString() : "空";
            var surfaceRegion = meta.FindSubregion(loc.MapId);
            string surfaceName = surfaceRegion != null && !string.IsNullOrEmpty(surfaceRegion.Name)
                ? surfaceRegion.Name
                : $"子区域 {loc.MapId}";
            string udpMapText = surfaceRegion != null && !string.IsNullOrEmpty(surfaceRegion.Name)
                ? $"{loc.MapId}（地面 {surfaceRegion.Name}）"
                : loc.MapId.ToString();
            string locationTitle = targetFloor != null ? targetFloor.FullLabel : $"地面 · {surfaceName}";
            string coord;
            string status;
            if (targetFloor != null)
            {
                coord = $"{targetFloor.FullLabel}  ·  世界 ({loc.X}, {loc.Y}, {loc.Z})  ·  像素 ({px:F1}, {py:F1})  ·  " +
                        $"瓦片 r{tile.Row} c{tile.Col} (TileID {tileIdText})  ·  UDP map={udpMapText}  ·  " +
                        $"move={loc.MoveType} veh={loc.MoveVehicleType} slot={loc.UsingMemberSlot}";
                status = $"{targetFloor.FullLabel} · " + (outside ? "超出楼层图范围（已贴边显示） · " : "") +
                         $"定位中 · 已收 {_tracker.Count} 帧";
            }
            else
            {
                coord = $"{locationTitle}  ·  世界 ({loc.X}, {loc.Y}, {loc.Z})  ·  像素 ({px:F1}, {py:F1})  ·  " +
                        $"瓦片 r{tile.Row} c{tile.Col} (TileID {tileIdText})  ·  子区域 {loc.MapId}  ·  " +
                        $"move={loc.MoveType} veh={loc.MoveVehicleType} slot={loc.UsingMemberSlot}";
                status = $"{locationTitle} · " + (outside ? "超出地图范围（已贴边显示） · " : "") + $"定位中 · 已收 {_tracker.Count} 帧";
            }

            _dispatcher.BeginInvoke(() =>
            {
                SyncUiMapOnUi();
                // 收到小地图朝向后始终以它为准，位移差分只作为朝向识别未就绪时的兜底。
                if (!_hasHeading && angle.HasValue) MarkerAngle = angle.Value;
                RecalcMarker();
                LocationTitle = locationTitle;
                CoordText = coord;
                if (_core.IsCaptureRunning) StatusText = status;
            });
        }

        private void RecalcMarker()
        {
            if (_fullMarkerX < 0) return;
            double k = FullToCurrent;
            MarkerX = _fullMarkerX / k;
            MarkerY = _fullMarkerY / k;
            IsMarkerVisible = true;
            IsFallbackMarkerVisible = MarkerArrowImage == null;
            // 通知视图：跟随模式下把视口滚到红点中央（加载/切分辨率/坐标更新都走这里）
            MarkerMoved?.Invoke(MarkerX, MarkerY);
        }

        // ───────────────────────── 命令 ─────────────────────────

        /// <summary>切换 1:1 原生瓦片 / 缩略图；两种模式都保留原图坐标的红点，只换显示方式。</summary>
        [RelayCommand]
        private void ToggleResolution()
        {
            IsOneToOne = !IsOneToOne;
            MapStretch = IsOneToOne ? Stretch.None : Stretch.Uniform;
            ResolutionLabel = IsOneToOne ? "切换到缩略图" : "切换到 1:1 瓦片";
            RecalcMarker();

            if (IsOneToOne)
                StatusText = _meta != null
                    ? $"{CurrentMapLabel} · 1:1 原生瓦片（{ActiveCanvasWidth:F0}×{ActiveCanvasHeight:F0} · {GridCols}×{GridRows} 张 {TileSize}²）"
                    : "地图配置未加载";
            else
                StatusText = MapImage != null
                    ? $"{CurrentMapLabel} · 缩略图模式（{MapImage.PixelWidth}×{MapImage.PixelHeight}）"
                    : "缩略图加载中…";
        }

        /// <summary>切换跟随模式；重新开启时立即把红点滚回中央。</summary>
        [RelayCommand]
        private void ToggleFollow()
        {
            IsFollowMode = !IsFollowMode;
            FollowLabel = IsFollowMode ? "跟随：开" : "跟随：关";
            if (IsFollowMode && IsMarkerVisible)
                MarkerMoved?.Invoke(MarkerX, MarkerY);
        }

        /// <summary>手动回到定位点（跟随关闭时也能用）。</summary>
        [RelayCommand]
        private void Recenter()
        {
            if (IsMarkerVisible) RecenterRequested?.Invoke();
        }

        private void OnCoreStateChanged(bool running)
        {
            _dispatcher.BeginInvoke(SyncCaptureState);
        }

        /// <summary>
        /// 抓包状态镜像：真相源是 IDpsCoreService 共享抓包会话（启动页开关或打开定位地图自动开启）。
        /// 地图窗口不提供独立启停按钮，避免出现两套 Npcap 会话/按钮状态与开关不一致。
        /// </summary>
        private void SyncCaptureState()
        {
            bool run = _core.IsCaptureRunning;
            if (!run)
            {
                StatusText = IsMarkerVisible
                    ? $"{CurrentMapLabel} · 抓包未启用（显示最后已知位置） · 请在启动页开启「同时启用抓包工具」"
                    : "抓包未启用：请在启动页开启「同时启用抓包工具」";
                return;
            }
            if (_tracker.Count == 0)
                StatusText = "抓包运行中，等待定位帧…（UDP 定位通道 / cmd 20002）";
            else if (IsMarkerVisible)
                StatusText = $"{LocationTitle} · 定位中 · 已收 {_tracker.Count} 帧";
        }
    }
}