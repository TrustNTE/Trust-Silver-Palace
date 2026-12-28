using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TrustSP.Models.ChildSession;
using DrawingRectangle = System.Drawing.Rectangle;
using FormsScreen = System.Windows.Forms.Screen;

namespace TrustSP.Views.Controls.ChildSession
{
    /// <summary>
    /// 桌面分身窗口尺寸与位置管理：普通窗口与小窗模式各自记住位置，
    /// 切换尺寸时按 16:9 计算，并把坐标修正到当前显示器工作区内，
    /// 防止换显示器或分辨率变化后窗口落在屏幕外。
    /// </summary>
    internal sealed class ChildSessionWindowPlacementController
    {
        private const int MinimumVisibleWidth = 120;
        private const int MinimumVisibleTitleBarHeight = 32;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpNoOwnerZOrder = 0x0020;

        private readonly Window _window;
        private readonly FrameworkElement _contentElement;
        private readonly double _aspectRatio;
        private readonly Func<bool> _isSmallWindowMode;
        private readonly Func<double> _targetWidth;
        private readonly Func<WindowPositionConfig?> _getNormalPosition;
        private readonly Func<WindowPositionConfig?> _getSmallPosition;
        private readonly Action<WindowPositionConfig> _setNormalPosition;
        private readonly Action<WindowPositionConfig> _setSmallPosition;
        private readonly DispatcherTimer _savePositionTimer;

        private bool _activeSmallWindowMode;
        private bool _isApplyingPlacement;
        private bool _attached;

        internal ChildSessionWindowPlacementController(
            Window window,
            FrameworkElement contentElement,
            double aspectRatio,
            Func<bool> isSmallWindowMode,
            Func<double> targetWidth,
            Func<WindowPositionConfig?> getNormalPosition,
            Func<WindowPositionConfig?> getSmallPosition,
            Action<WindowPositionConfig> setNormalPosition,
            Action<WindowPositionConfig> setSmallPosition)
        {
            _window = window;
            _contentElement = contentElement;
            _aspectRatio = aspectRatio;
            _isSmallWindowMode = isSmallWindowMode;
            _targetWidth = targetWidth;
            _getNormalPosition = getNormalPosition;
            _getSmallPosition = getSmallPosition;
            _setNormalPosition = setNormalPosition;
            _setSmallPosition = setSmallPosition;

            // 拖动时 LocationChanged 触发非常密集，延迟 300ms 合并写盘，避免配置序列化拖慢拖动。
            _savePositionTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _savePositionTimer.Tick += OnSavePositionTimerTick;

            _window.Loaded += OnWindowLoaded;
            _window.LocationChanged += OnWindowLocationChanged;
            _window.IsVisibleChanged += OnWindowIsVisibleChanged;
            _window.Closing += OnWindowClosing;
        }

        internal void ResizeWindow()
        {
            AttachWindow();
            if (!_attached)
            {
                return;
            }

            if (_window.WindowState != WindowState.Normal)
            {
                _window.WindowState = WindowState.Normal;
            }

            _savePositionTimer.Stop();
            SaveWindowPosition(_activeSmallWindowMode);
            _activeSmallWindowMode = _isSmallWindowMode();
            _isApplyingPlacement = true;

            _ = _window.Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(ResizeWindowCore));
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            AttachWindow();
        }

        private void AttachWindow()
        {
            if (_attached)
            {
                return;
            }

            _attached = true;
            _activeSmallWindowMode = _isSmallWindowMode();
            RestoreWindowPosition(_activeSmallWindowMode);
        }

        private void ResizeWindowCore()
        {
            var targetWidth = _targetWidth();
            if (double.IsFinite(targetWidth)
                && targetWidth > 0
                && double.IsFinite(_aspectRatio)
                && _aspectRatio > 0
                && _contentElement.ActualWidth > 0
                && _contentElement.ActualHeight > 0)
            {
                var nonContentWidth = Math.Max(0, _window.ActualWidth - _contentElement.ActualWidth);
                var nonContentHeight = Math.Max(0, _window.ActualHeight - _contentElement.ActualHeight);
                var targetWindowWidth = Math.Max(_window.MinWidth, targetWidth);
                if (double.IsFinite(_window.MaxWidth))
                {
                    targetWindowWidth = Math.Min(targetWindowWidth, _window.MaxWidth);
                }

                var targetContentWidth = Math.Max(1, targetWindowWidth - nonContentWidth);
                var targetWindowHeight = Math.Max(
                    _window.MinHeight,
                    targetContentWidth / _aspectRatio + nonContentHeight);
                if (double.IsFinite(_window.MaxHeight))
                {
                    targetWindowHeight = Math.Min(targetWindowHeight, _window.MaxHeight);
                }

                _window.Width = targetWindowWidth;
                _window.Height = targetWindowHeight;
            }

            _ = _window.Dispatcher.BeginInvoke(
                DispatcherPriority.Render,
                new Action(CompleteResize));
        }

        private void CompleteResize()
        {
            try
            {
                _window.UpdateLayout();
                RestoreWindowPosition(_activeSmallWindowMode);
            }
            finally
            {
                _isApplyingPlacement = false;
            }
        }

        private void OnWindowLocationChanged(object? sender, EventArgs e)
        {
            if (_isApplyingPlacement || _window.WindowState != WindowState.Normal)
            {
                return;
            }

            _savePositionTimer.Stop();
            _savePositionTimer.Start();
        }

        private void OnWindowIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is false)
            {
                SaveActiveWindowPosition();
            }
        }

        private void OnWindowClosing(object? sender, CancelEventArgs e)
        {
            SaveActiveWindowPosition();
        }

        private void OnSavePositionTimerTick(object? sender, EventArgs e)
        {
            _savePositionTimer.Stop();
            SaveActiveWindowPosition();
        }

        private void SaveActiveWindowPosition()
        {
            _savePositionTimer.Stop();
            SaveWindowPosition(_activeSmallWindowMode);
        }

        private void SaveWindowPosition(bool isSmallWindowMode)
        {
            if (_isApplyingPlacement
                || !_attached
                || _window.WindowState != WindowState.Normal
                || !TryGetWindowBounds(out var bounds))
            {
                return;
            }

            UpdateStoredPosition(isSmallWindowMode, bounds.Left, bounds.Top);
        }

        private void RestoreWindowPosition(bool isSmallWindowMode)
        {
            if (!_attached || !TryGetWindowBounds(out var windowBounds))
            {
                return;
            }

            var storedPosition = isSmallWindowMode ? _getSmallPosition() : _getNormalPosition();
            var desiredLeft = storedPosition?.Left ?? windowBounds.Left;
            var desiredTop = storedPosition?.Top ?? windowBounds.Top;
            var correctedPosition = EnsureVisiblePosition(
                desiredLeft,
                desiredTop,
                windowBounds.Width,
                windowBounds.Height);

            var handle = new WindowInteropHelper(_window).Handle;
            if (handle != 0
                && (windowBounds.Left != correctedPosition.Left || windowBounds.Top != correctedPosition.Top))
            {
                SetWindowPos(
                    handle,
                    IntPtr.Zero,
                    correctedPosition.Left,
                    correctedPosition.Top,
                    0,
                    0,
                    SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder);
            }

            if (storedPosition is not null)
            {
                UpdateStoredPosition(isSmallWindowMode, correctedPosition.Left, correctedPosition.Top);
            }
        }

        private bool TryGetWindowBounds(out DrawingRectangle bounds)
        {
            bounds = DrawingRectangle.Empty;
            var handle = new WindowInteropHelper(_window).Handle;
            if (handle == 0 || !GetWindowRect(handle, out var rect))
            {
                return false;
            }

            bounds = DrawingRectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return bounds.Width > 0 && bounds.Height > 0;
        }

        private void UpdateStoredPosition(bool isSmallWindowMode, int left, int top)
        {
            var currentPosition = isSmallWindowMode ? _getSmallPosition() : _getNormalPosition();
            if (currentPosition?.Left == left && currentPosition.Top == top)
            {
                return;
            }

            var newPosition = new WindowPositionConfig(left, top);
            if (isSmallWindowMode)
            {
                _setSmallPosition(newPosition);
            }
            else
            {
                _setNormalPosition(newPosition);
            }
        }

        private static WindowPositionConfig EnsureVisiblePosition(int left, int top, int width, int height)
        {
            var screens = FormsScreen.AllScreens;
            if (screens.Length == 0)
            {
                return new WindowPositionConfig(left, top);
            }

            var visibleTitleBarWidth = Math.Min(width, MinimumVisibleWidth);
            var visibleTitleBarHeight = Math.Min(height, MinimumVisibleTitleBarHeight);
            var titleBarBounds = new DrawingRectangle(left, top, width, visibleTitleBarHeight);
            if (screens.Any(screen =>
                    DrawingRectangle.Intersect(titleBarBounds, screen.WorkingArea) is var intersection
                    && intersection.Width >= visibleTitleBarWidth
                    && intersection.Height >= visibleTitleBarHeight))
            {
                return new WindowPositionConfig(left, top);
            }

            var targetWorkArea = screens
                .Select(screen => screen.WorkingArea)
                .OrderBy(workArea => DistanceSquaredToRectangle(left, top, workArea))
                .First();
            var correctedLeft = width <= targetWorkArea.Width
                ? Math.Clamp(left, targetWorkArea.Left, targetWorkArea.Right - width)
                : targetWorkArea.Left;
            var correctedTop = height <= targetWorkArea.Height
                ? Math.Clamp(top, targetWorkArea.Top, targetWorkArea.Bottom - height)
                : targetWorkArea.Top;
            return new WindowPositionConfig(correctedLeft, correctedTop);
        }

        private static double DistanceSquaredToRectangle(int x, int y, DrawingRectangle rectangle)
        {
            var deltaX = x < rectangle.Left
                ? (double)rectangle.Left - x
                : x > rectangle.Right
                    ? (double)x - rectangle.Right
                    : 0;
            var deltaY = y < rectangle.Top
                ? (double)rectangle.Top - y
                : y > rectangle.Bottom
                    ? (double)y - rectangle.Bottom
                    : 0;

            return deltaX * deltaX + deltaY * deltaY;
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

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr window,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);
    }
}