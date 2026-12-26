using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TrustSP.Views.Controls
{
    /// <summary>
    /// 虚拟瓦片地图画布：按 ScrollViewer 视口只加载可见的瓦片，滚出视口即卸载。
    /// 瓦片命名 tile_row_col.png（row/col 从 0 起算），与地图原图像素严格 1:1 对应
    /// （x = col × TileSize, y = row × TileSize）。
    ///
    /// 默认值保持旧 NTE 主城行为：TileSize=512、GridCols=GridRows=51（26112²）。
    /// 白银之城 M 键 2D 大世界：TileSize=1024、GridCols=6、GridRows=4（6144×4096）。
    /// </summary>
    public sealed class TileMapCanvas : Canvas
    {
        public const int DefaultGridCount = 51; // 主城 51×51=26112；4N/银行由窗口 VM 切图时设 GridCount
        public const int DefaultTileSize = 512;

        private readonly Dictionary<(int col, int row), System.Windows.Controls.Image> _loaded = new();
        private readonly HashSet<(int col, int row)> _pending = new();
        private readonly HashSet<(int col, int row)> _failed = new();
        private readonly SemaphoreSlim _throttle = new(4);
        private int _generation;
        private (int c0, int c1, int r0, int r1) _range;

        /// <summary>切瓦片目录时清空已加载瓦片，避免残留上一张图的瓦片。</summary>
        public static readonly DependencyProperty TileDirectoryProperty = DependencyProperty.Register(
            nameof(TileDirectory), typeof(string), typeof(TileMapCanvas),
            new PropertyMetadata(null, OnTileDirectoryChanged));
        public string TileDirectory
        {
            get => (string)GetValue(TileDirectoryProperty);
            set => SetValue(TileDirectoryProperty, value);
        }

        private static void OnTileDirectoryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is string) ((TileMapCanvas)d).ClearAll();
        }

        /// <summary>单张瓦片边长（像素）。旧 NTE 主城 512，白银之城主城 1024。</summary>
        public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(
            nameof(TileSize), typeof(int), typeof(TileMapCanvas),
            new PropertyMetadata(DefaultTileSize, OnLayoutChanged));
        public int TileSize
        {
            get => (int)GetValue(TileSizeProperty);
            set => SetValue(TileSizeProperty, value);
        }

        /// <summary>横向瓦片列数。旧 NTE 主城 51，白银之城主城 6。</summary>
        public static readonly DependencyProperty GridColsProperty = DependencyProperty.Register(
            nameof(GridCols), typeof(int), typeof(TileMapCanvas),
            new PropertyMetadata(DefaultGridCount, OnLayoutChanged));
        public int GridCols
        {
            get => (int)GetValue(GridColsProperty);
            set => SetValue(GridColsProperty, value);
        }

        /// <summary>纵向瓦片行数。旧 NTE 主城 51，白银之城主城 4。</summary>
        public static readonly DependencyProperty GridRowsProperty = DependencyProperty.Register(
            nameof(GridRows), typeof(int), typeof(TileMapCanvas),
            new PropertyMetadata(DefaultGridCount, OnLayoutChanged));
        public int GridRows
        {
            get => (int)GetValue(GridRowsProperty);
            set => SetValue(GridRowsProperty, value);
        }

        /// <summary>兼容旧调用：同时设置 GridCols / GridRows（方形网格）。</summary>
        public int GridCount
        {
            get => GridCols;
            set { GridCols = value; GridRows = value; }
        }

        /// <summary>画布宽度 = GridCols × TileSize。</summary>
        public double MapWidth => GridCols * TileSize;

        /// <summary>兼容旧调用：方形网格边长。</summary>
        public double MapSize => MapWidth;

        private static void OnLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((TileMapCanvas)d).ClearAll();
        }

        public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
            nameof(IsActive), typeof(bool), typeof(TileMapCanvas),
            new PropertyMetadata(false, OnIsActiveChanged));
        public bool IsActive
        {
            get => (bool)GetValue(IsActiveProperty);
            set => SetValue(IsActiveProperty, value);
        }

        private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var c = (TileMapCanvas)d;
            if (!(bool)e.NewValue) c.ClearAll();
        }

        /// <summary>
        /// 由 ScrollViewer 的滚动/尺寸变化驱动，只保留视口内（含 1 圈缓冲）的瓦片。
        /// </summary>
        public void UpdateViewport(double offsetX, double offsetY, double viewportW, double viewportH)
        {
            if (!IsActive || string.IsNullOrEmpty(TileDirectory)) return;
            if (viewportW <= 0 || viewportH <= 0) return;

            int cols = Math.Max(1, GridCols);
            int rows = Math.Max(1, GridRows);
            int tile = Math.Max(1, TileSize);

            int c0 = Math.Max(0, (int)Math.Floor(offsetX / tile) - 1);
            int c1 = Math.Min(cols - 1, (int)Math.Floor((offsetX + viewportW) / tile) + 1);
            int r0 = Math.Max(0, (int)Math.Floor(offsetY / tile) - 1);
            int r1 = Math.Min(rows - 1, (int)Math.Floor((offsetY + viewportH) / tile) + 1);
            if (c0 > c1 || r0 > r1) return;

            // 只有 ClearAll/切图才递增代际；视口范围变化仅卸载离开视口的瓦片。
            // 范围不变也继续补调度缺失瓦片，避免在途加载被丢弃后黑块常驻。
            bool rangeChanged = c0 != _range.c0 || c1 != _range.c1 || r0 != _range.r0 || r1 != _range.r1;
            _range = (c0, c1, r0, r1);

            if (rangeChanged)
            {
                var toRemove = new List<(int col, int row)>();
                foreach (var key in _loaded.Keys)
                    if (key.col < c0 || key.col > c1 || key.row < r0 || key.row > r1)
                        toRemove.Add(key);
                foreach (var key in toRemove)
                {
                    var img = _loaded[key];
                    _loaded.Remove(key);
                    Children.Remove(img);
                }
            }

            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                    ScheduleTile((c, r), tile);
        }

        private void ScheduleTile((int col, int row) key, int tileSize)
        {
            if (_loaded.ContainsKey(key) || _pending.Contains(key) || _failed.Contains(key)) return;
            _pending.Add(key);
            _ = LoadTileAsync(key, _generation, tileSize);
        }

        private bool IsInRange((int col, int row) key)
            => key.col >= _range.c0 && key.col <= _range.c1
               && key.row >= _range.r0 && key.row <= _range.r1;

        private async Task LoadTileAsync((int col, int row) key, int gen, int tileSize)
        {
            await _throttle.WaitAsync();
            try
            {
                if (gen != _generation) return;
                string dir = TileDirectory;
                if (string.IsNullOrEmpty(dir)) return;
                string path = Path.Combine(dir, $"tile_{key.row}_{key.col}.png");
                if (!File.Exists(path))
                {
                    if (gen == _generation) _failed.Add(key);
                    return;
                }

                BitmapImage bmp = await Task.Run(() =>
                {
                    var b = new BitmapImage();
                    b.BeginInit();
                    b.UriSource = new Uri(path, UriKind.Absolute);
                    b.CacheOption = BitmapCacheOption.OnLoad;
                    b.EndInit();
                    b.Freeze();
                    return b;
                });

                if (gen != _generation) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    // 只按“代际未清空 + 当前仍在视口内”丢弃；范围滑动本身不再作废在途瓦片。
                    if (gen != _generation || !IsInRange(key) || _loaded.ContainsKey(key)) return;
                    if (!string.Equals(dir, TileDirectory, StringComparison.Ordinal)) return;

                    var img = new System.Windows.Controls.Image
                    {
                        Source = bmp,
                        Width = tileSize,
                        Height = tileSize,
                        Stretch = Stretch.None,
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(img, key.col * tileSize);
                    Canvas.SetTop(img, key.row * tileSize);
                    Children.Add(img);
                    _loaded[key] = img;
                });
            }
            catch
            {
                if (gen == _generation) _failed.Add(key);
            }
            finally
            {
                // 清空后旧任务不能误删新代际同 key 的 pending 标记。
                if (gen == _generation) _pending.Remove(key);
                _throttle.Release();
            }
        }

        public void ClearAll()
        {
            _generation++;
            Children.Clear();
            _loaded.Clear();
            _pending.Clear();
            _failed.Clear();
            _range = (-1, -1, -1, -1);
        }
    }
}