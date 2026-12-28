using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using WpfPoint = System.Windows.Point;
using Size = System.Windows.Size;

namespace TrustSP.Views.Controls.ChildSession
{
    /// <summary>
    /// 保持 16:9 宽高的窗口尺寸钩子。
    /// 直接在 WM_SIZING 阶段约束外框尺寸，用户拖动窗口边缘时不会先出现一帧变形再跳回，
    /// 同时把最小尺寸与标题栏边框计入计算，避免缩到比内容区还小时比例失真。
    /// </summary>
    internal sealed class ChildSessionAspectRatioController
    {
        private const int WmSizing = 0x0214;
        private const int WmszLeft = 1;
        private const int WmszRight = 2;
        private const int WmszTop = 3;
        private const int WmszTopLeft = 4;
        private const int WmszTopRight = 5;
        private const int WmszBottom = 6;
        private const int WmszBottomLeft = 7;
        private const int WmszBottomRight = 8;

        private readonly Window _window;
        private readonly FrameworkElement _contentElement;
        private readonly Func<bool> _isEnabled;
        private readonly double _aspectRatio;
        private HwndSource? _source;

        internal ChildSessionAspectRatioController(
            Window window,
            FrameworkElement contentElement,
            Func<bool> isEnabled,
            double aspectRatio)
        {
            _window = window;
            _contentElement = contentElement;
            _isEnabled = isEnabled;
            _aspectRatio = aspectRatio;
            _window.SourceInitialized += OnSourceInitialized;
            _window.Closed += OnWindowClosed;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            AttachHook();
        }

        private void AttachHook()
        {
            if (_source is not null)
            {
                return;
            }

            _source = PresentationSource.FromVisual(_window) as HwndSource;
            _source?.AddHook(WindowProc);
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _source?.RemoveHook(WindowProc);
            _source = null;
            _window.SourceInitialized -= OnSourceInitialized;
            _window.Closed -= OnWindowClosed;
        }

        private IntPtr WindowProc(
            IntPtr hWnd,
            int message,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (message != WmSizing
                || !_isEnabled()
                || _window.WindowState != WindowState.Normal
                || lParam == IntPtr.Zero
                || !double.IsFinite(_aspectRatio)
                || _aspectRatio <= 0
                || !TryGetSizingMetrics(hWnd, out var metrics))
            {
                return IntPtr.Zero;
            }

            var sizingEdge = unchecked((int)wParam.ToInt64());
            var rect = Marshal.PtrToStructure<NativeRect>(lParam);
            if (!ConstrainRect(ref rect, sizingEdge, metrics))
            {
                return IntPtr.Zero;
            }

            Marshal.StructureToPtr(rect, lParam, false);
            handled = true;
            return new IntPtr(1);
        }

        private bool TryGetSizingMetrics(IntPtr hWnd, out SizingMetrics metrics)
        {
            metrics = default;
            if (_source?.CompositionTarget is null
                || _contentElement.ActualWidth <= 0
                || _contentElement.ActualHeight <= 0
                || !GetWindowRect(hWnd, out var windowRect))
            {
                return false;
            }

            var contentTopLeft = _contentElement.PointToScreen(new WpfPoint(0, 0));
            var contentBottomRight = _contentElement.PointToScreen(
                new WpfPoint(_contentElement.ActualWidth, _contentElement.ActualHeight));
            var contentWidth = Math.Abs(contentBottomRight.X - contentTopLeft.X);
            var contentHeight = Math.Abs(contentBottomRight.Y - contentTopLeft.Y);
            if (contentWidth <= 0 || contentHeight <= 0)
            {
                return false;
            }

            var frameWidth = Math.Max(0, windowRect.Right - windowRect.Left - contentWidth);
            var frameHeight = Math.Max(0, windowRect.Bottom - windowRect.Top - contentHeight);
            var transformToDevice = _source.CompositionTarget.TransformToDevice;
            var minimumOuterWidth = _window.MinWidth * transformToDevice.M11;
            var minimumOuterHeight = _window.MinHeight * transformToDevice.M22;
            var minimumContentWidth = Math.Max(
                1,
                Math.Max(
                    minimumOuterWidth - frameWidth,
                    (minimumOuterHeight - frameHeight) * _aspectRatio));

            metrics = new SizingMetrics(
                frameWidth,
                frameHeight,
                minimumContentWidth,
                minimumContentWidth / _aspectRatio);
            return true;
        }

        private bool ConstrainRect(ref NativeRect rect, int sizingEdge, SizingMetrics metrics)
        {
            if (sizingEdge is < WmszLeft or > WmszBottomRight)
            {
                return false;
            }

            var requestedWidth = Math.Max(1, rect.Right - rect.Left);
            var requestedHeight = Math.Max(1, rect.Bottom - rect.Top);
            var widthDrivenSize = CalculateWidthDrivenSize(requestedWidth, metrics);
            var heightDrivenSize = CalculateHeightDrivenSize(requestedHeight, metrics);
            var useWidthAsDriver = sizingEdge is WmszLeft or WmszRight
                                   || sizingEdge is WmszTopLeft or WmszTopRight or WmszBottomLeft or WmszBottomRight
                                   && Math.Abs(widthDrivenSize.Height - requestedHeight)
                                   <= Math.Abs(heightDrivenSize.Width - requestedWidth) / _aspectRatio;
            var targetSize = useWidthAsDriver ? widthDrivenSize : heightDrivenSize;
            var targetWidth = Math.Max(1, (int)Math.Round(targetSize.Width));
            var targetHeight = Math.Max(1, (int)Math.Round(targetSize.Height));

            if (sizingEdge is WmszLeft or WmszTopLeft or WmszBottomLeft)
            {
                rect.Left = rect.Right - targetWidth;
            }
            else
            {
                rect.Right = rect.Left + targetWidth;
            }

            if (sizingEdge is WmszTop or WmszTopLeft or WmszTopRight)
            {
                rect.Top = rect.Bottom - targetHeight;
            }
            else
            {
                rect.Bottom = rect.Top + targetHeight;
            }

            return true;
        }

        private Size CalculateWidthDrivenSize(double requestedWidth, SizingMetrics metrics)
        {
            var contentWidth = Math.Max(
                metrics.MinimumContentWidth,
                requestedWidth - metrics.FrameWidth);
            return new Size(
                contentWidth + metrics.FrameWidth,
                contentWidth / _aspectRatio + metrics.FrameHeight);
        }

        private Size CalculateHeightDrivenSize(double requestedHeight, SizingMetrics metrics)
        {
            var contentHeight = Math.Max(
                metrics.MinimumContentHeight,
                requestedHeight - metrics.FrameHeight);
            return new Size(
                contentHeight * _aspectRatio + metrics.FrameWidth,
                contentHeight + metrics.FrameHeight);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

        private readonly record struct SizingMetrics(
            double FrameWidth,
            double FrameHeight,
            double MinimumContentWidth,
            double MinimumContentHeight);
    }
}