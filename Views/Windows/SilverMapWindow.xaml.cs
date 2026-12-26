using System;
using System.ComponentModel;
using System.Windows;
using Wpf.Ui.Controls;
using TrustSP.ViewModels.Windows;

namespace TrustSP.Views.Windows
{
    /// <summary>
    /// 白银之城定位地图窗口（纯视图职责：跟随滚动、驱动瓦片视口加载；数据/命令全在 SilverMapWindowViewModel）。
    /// 参考 TrustNTE 的 MapMatchDebugWindow 布局与交互。
    /// </summary>
    public partial class SilverMapWindow : FluentWindow
    {
        private SilverMapWindowViewModel? _vm;

        public SilverMapWindow()
        {
            InitializeComponent();

            // DataContext 由 SilverMapWindowService 在构造后注入 → 用 DataContextChanged 订阅
            DataContextChanged += OnDataContextChanged;
            Loaded += (_, _) => { CenterOnMarker(); UpdateTiles(); };
            SizeChanged += (_, _) => { CenterOnMarker(); UpdateTiles(); };
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_vm != null)
            {
                _vm.MarkerMoved -= OnMarkerMoved;
                _vm.RecenterRequested -= OnRecenterRequested;
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }

            _vm = e.NewValue as SilverMapWindowViewModel;

            if (_vm != null)
            {
                _vm.MarkerMoved += OnMarkerMoved;
                _vm.RecenterRequested += OnRecenterRequested;
                _vm.PropertyChanged += OnVmPropertyChanged;
            }
        }

        /// <summary>切换地图/楼层（瓦片目录、网格、画布尺寸变化）后，即使关闭跟随也要立即重新加载当前视口瓦片。</summary>
        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(SilverMapWindowViewModel.TileDirectory)
                or nameof(SilverMapWindowViewModel.TileSize)
                or nameof(SilverMapWindowViewModel.GridCols)
                or nameof(SilverMapWindowViewModel.GridRows)
                or nameof(SilverMapWindowViewModel.IsOneToOne)
                or nameof(SilverMapWindowViewModel.MapCanvasWidth)
                or nameof(SilverMapWindowViewModel.MapCanvasHeight))) return;

            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(UpdateTiles));
        }

        private void OnMarkerMoved(double x, double y) => CenterOnMarker();
        private void OnRecenterRequested() => CenterOnMarker(force: true);

        /// <summary>
        /// 把视口滚到红点中央：红点在地图坐标系里的位置不变，移动的是 ScrollViewer。
        /// 跟随模式仅「1:1 + 跟随开」时生效；手动“回到定位点”传 force=true 忽略跟随开关。
        /// 缩略图模式整图可见，无需滚动。
        /// </summary>
        private void CenterOnMarker(bool force = false)
        {
            if (_vm is not { IsOneToOne: true, IsMarkerVisible: true }) return;
            if (!force && !_vm.IsFollowMode) return;

            // 刚切换图层时 MapCanvasWidth/Height 已变但布局尚未完成：用 Loaded 优先级（低于 Render）等待布局/Extent 更新后再滚动
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (_vm is not { IsOneToOne: true, IsMarkerVisible: true }) return;
                if (!force && !_vm.IsFollowMode) return;

                double viewportW = MapScrollViewer.ViewportWidth;
                double viewportH = MapScrollViewer.ViewportHeight;
                if (viewportW <= 0 || viewportH <= 0) return;

                double maxX = Math.Max(0, MapScrollViewer.ExtentWidth - viewportW);
                double maxY = Math.Max(0, MapScrollViewer.ExtentHeight - viewportH);

                // 1:1 模式 Viewbox.Stretch=None，MarkerX/Y 就是原图像素，直接对应 ScrollViewer 内容坐标
                double targetX = Math.Clamp(_vm.MarkerX - viewportW / 2, 0, maxX);
                double targetY = Math.Clamp(_vm.MarkerY - viewportH / 2, 0, maxY);

                MapScrollViewer.ScrollToHorizontalOffset(targetX);
                MapScrollViewer.ScrollToVerticalOffset(targetY);
                UpdateTiles();
            }));
        }

        private void MapScrollViewer_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e) => UpdateTiles();
        private void MapScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTiles();

        /// <summary>滚动/尺寸变化后，让瓦片画布加载当前视口覆盖的瓦片。</summary>
        private void UpdateTiles()
        {
            if (_vm is not { IsOneToOne: true }) return;
            TileCanvas.UpdateViewport(
                MapScrollViewer.HorizontalOffset,
                MapScrollViewer.VerticalOffset,
                MapScrollViewer.ViewportWidth,
                MapScrollViewer.ViewportHeight);
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_vm != null)
            {
                _vm.MarkerMoved -= OnMarkerMoved;
                _vm.RecenterRequested -= OnRecenterRequested;
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            base.OnClosed(e);
        }
    }
}