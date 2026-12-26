using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels
{
    public partial class MapMatchDebugWindowViewModel : ObservableObject
    {
        [ObservableProperty] private BitmapImage? _mapImage;
        [ObservableProperty] private double _markerX;
        [ObservableProperty] private double _markerY;
        [ObservableProperty] private bool _isMarkerVisible;

        /// <summary>
        /// 红点运动方向角（度）。屏幕坐标系 Y 向下、顺时针为正，与 WPF RotateTransform.Angle 一致。
        /// 由相邻两帧原图坐标差分 atan2(dY,dX) 得到；等比缩放下两种分辨率模式角度相同。
        /// 静止时服务端不发位置包，UpdateMarker 不被调用，箭头保持最后方向。
        /// </summary>
        [ObservableProperty] private double _markerAngle;

        [ObservableProperty] private string _statusText = "等待匹配...";

        /// <summary>true = 1:1 原生瓦片显示（26112²，虚拟加载）；false = 缩略图（2048² 整图自适应）。</summary>
        [ObservableProperty] private bool _isOneToOne;

        /// <summary>绑定到 Viewbox.Stretch：1:1 用 None（原始像素），缩略图用 Uniform（等比适应）。</summary>
        [ObservableProperty] private Stretch _mapStretch = Stretch.Uniform;

        /// <summary>分辨率切换按钮文本。</summary>
        [ObservableProperty] private string _resolutionLabel = "切换到 1:1";

        /// <summary>跟随模式：红点保持在视口中央，地图随坐标自动滚动（仅 1:1 模式生效）。</summary>
        [ObservableProperty] private bool _isFollowMode = true;

        /// <summary>跟随开关按钮文本。</summary>
        [ObservableProperty] private string _followLabel = "跟随：开";

        /// <summary>1:1 瓦片目录（已按 city LUT 转好颜色，与成品大图像素一致）。</summary>
        public string TileDirectory => Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
            @"Assets\NTEMaps\Word_maps\主城瓦片");

        /// <summary>地图画布尺寸：1:1 = 26112 原图像素；缩略图 = 2048²。绑定到 Grid.Width/Height。</summary>
        public double MapCanvasSize => IsOneToOne ? FullMapSize : (MapImage?.PixelWidth ?? PreviewDecodeWidth);

        /// <summary>缩略图整图是否可见（1:1 模式由瓦片画布接管）。</summary>
        public bool IsPreviewVisible => !IsOneToOne;

        partial void OnIsOneToOneChanged(bool value)
        {
            OnPropertyChanged(nameof(MapCanvasSize));
            OnPropertyChanged(nameof(IsPreviewVisible));
        }

        partial void OnMapImageChanged(BitmapImage? value)
        {
            OnPropertyChanged(nameof(MapCanvasSize));
        }

        /// <summary>
        /// 红点位置已更新（UI 线程）。视图订阅此事件并滚动 ScrollViewer，
        /// VM 不持有任何控件引用，保持 MVVM 解耦。
        /// 参数 = 当前显示坐标系下的 MarkerX / MarkerY。
        /// </summary>
        public event Action<double, double>? MarkerMoved;

        /// <summary>大地图原始尺寸（匹配服务输出的坐标系）。主城 = 26112 × 26112。</summary>
        private const double FullMapSize = 26112;

        /// <summary>缩略图解码宽度（看全图，内存约 16MB）。</summary>
        private const int PreviewDecodeWidth = 2048;

        // 标记始终保存原图坐标，切换分辨率时按比例重算，不丢失定位。
        private double _fullMarkerX = -1;
        private double _fullMarkerY = -1;
        private int _currentDecodeWidth = PreviewDecodeWidth;
        private bool _loading;

        /// <summary>是否已收到小地图朝向：收到后 MarkerAngle 由真实角色朝向驱动，不再被坐标差分覆盖。</summary>
        private bool _hasHeading;

        /// <summary>窗口内方向箭头（XAML Path）默认指向右=90°；角色朝向约定 0°=上，故旋转角 = heading - 90°。</summary>
        private const double MarkerArrowBaseHeadingDeg = 90.0;

        /// <summary>原图坐标 → 当前显示坐标的缩放系数。1:1 瓦片模式 = 1（原生像素），缩略图 = 26112/2048。</summary>
        private double FullToCurrent => IsOneToOne ? 1.0 : FullMapSize / _currentDecodeWidth;

        private readonly IDispatcherService _dispatcher;

        // 调度服务由创建它的页面 VM 传入：本类不经过依赖容器创建，
        // 所以界面线程的入口必须显式给，而不是自己去拿 Application.Current
        public MapMatchDebugWindowViewModel(IDispatcherService dispatcher)
        {
            _dispatcher = dispatcher;
            _ = LoadPreviewAsync();
        }

        /// <summary>缩略图模式加载整图（2048²）。1:1 模式不加载整图，改由瓦片画布按视口加载。</summary>
        private async Task LoadPreviewAsync()
        {
            if (_loading) return;
            _loading = true;

            string mapPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                          @"Assets\NTEMaps\Word_maps\主城_世界地图_51x51.png");
            if (!File.Exists(mapPath))
            {
                StatusText = $"找不到大地图: {mapPath}";
                _loading = false;
                return;
            }

            try
            {
                StatusText = "正在加载缩略图地图 (2048²)...";
                var img = await Task.Run(() =>
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.UriSource = new Uri(mapPath, UriKind.Absolute);
                    b.CacheOption = BitmapCacheOption.OnLoad;
                    b.DecodePixelWidth = PreviewDecodeWidth;
                    b.EndInit();
                    b.Freeze();
                    return b;
                });

                _currentDecodeWidth = PreviewDecodeWidth;
                MapImage = img;
                RecalcMarker();
                if (!IsOneToOne)
                    StatusText = $"缩略图已加载 {img.PixelWidth}×{img.PixelHeight}";
            }
            catch (Exception ex)
            {
                StatusText = $"地图加载失败: {ex.Message}";
            }
            finally
            {
                _loading = false;
            }
        }

        /// <summary>切换 1:1 / 缩略图。两种模式都保留原图坐标的红点，只换显示方式。</summary>
        [RelayCommand]
        private void ToggleResolution()
        {
            IsOneToOne = !IsOneToOne;
            ResolutionLabel = IsOneToOne ? "切换到缩略图" : "切换到 1:1";
            MapStretch = IsOneToOne ? Stretch.None : Stretch.Uniform;

            if (IsOneToOne)
            {
                // 1:1 瓦片模式：不解码整图，直接用原图坐标
                RecalcMarker();
                StatusText = $"1:1 原生瓦片 ({TileMapSize}×{TileMapSize})" +
                             (_fullMarkerX >= 0 ? $" | X={_fullMarkerX:F0}, Y={_fullMarkerY:F0}" : "");
            }
            else
            {
                RecalcMarker();
                StatusText = $"缩略图模式 ({_currentDecodeWidth}²)";
            }
        }

        private const int TileMapSize = 26112;

        /// <summary>切换跟随模式；重新开启时立即把红点滚回中央。</summary>
        [RelayCommand]
        private void ToggleFollow()
        {
            IsFollowMode = !IsFollowMode;
            FollowLabel = IsFollowMode ? "跟随：开" : "跟随：关";
            if (IsFollowMode && IsMarkerVisible)
                MarkerMoved?.Invoke(MarkerX, MarkerY);
        }

        private void RecalcMarker()
        {
            if (_fullMarkerX < 0) return;
            MarkerX = _fullMarkerX / FullToCurrent;
            MarkerY = _fullMarkerY / FullToCurrent;
            IsMarkerVisible = true;
            // 通知视图把视口滚到红点中央（加载/切分辨率/坐标更新都走这里）
            MarkerMoved?.Invoke(MarkerX, MarkerY);
        }

        /// <summary>
        /// 小地图角色朝向已更新（照 TrustNTE MapMatchDebugWindowViewModel.UpdateHeading）：
        /// 收到朝向即锁定 MarkerAngle 为真实朝向，之后 UpdateMarker 不再用相邻坐标差分改写它。
        /// 调用方（MapTrackingPageViewModel）已在 UI 线程回调内调用。
        /// </summary>
        /// <param name="headingDegrees">角色朝向（0°=正上，顺时针）。</param>
        public void UpdateHeading(double headingDegrees)
        {
            _hasHeading = true;
            double angle = headingDegrees - MarkerArrowBaseHeadingDeg;
            _dispatcher.BeginInvoke(() => MarkerAngle = angle);
        }

        /// <summary>在地图上标记匹配位置。</summary>
        /// <param name="x">主城原图坐标 X（0~26112）</param>
        /// <param name="y">主城原图坐标 Y（0~26112）</param>
        public void UpdateMarker(double x, double y)
        {
            // 运动方向：只有还没收到过真实朝向时，才用相邻两帧原图坐标差分兜底。
            // 阈值过滤静止/量化抖动（<5px 不更新朝向）。
            // 注意 x/y 是地图像素(Y 向下)，atan2(dy,dx) 正角=顺时针，恰与 WPF 旋转方向一致。
            if (!_hasHeading && _fullMarkerX >= 0)
            {
                double dx = x - _fullMarkerX;
                double dy = y - _fullMarkerY;
                if (Math.Sqrt(dx * dx + dy * dy) >= 5)
                {
                    double angle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                    _dispatcher.BeginInvoke(() => MarkerAngle = angle);
                }
            }
            _fullMarkerX = x;
            _fullMarkerY = y;
            _dispatcher.BeginInvoke(() =>
            {
                RecalcMarker();
                string mode = IsOneToOne ? "1:1 原生" : $"{_currentDecodeWidth}²";
                StatusText = $"当前坐标: X={x:F0}, Y={y:F0} (原图) / {MarkerX:F0},{MarkerY:F0} ({mode})";
            });
        }

        public void ClearMarker()
        {
            _hasHeading = false;
            _dispatcher.BeginInvoke(() =>
            {
                IsMarkerVisible = false;
                StatusText = "特征不足，匹配失败";
            });
        }
    }
}
