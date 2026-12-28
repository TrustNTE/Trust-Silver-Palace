using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using WpfPoint = System.Windows.Point;
using WpfPanel = System.Windows.Controls.Panel;

namespace TrustSP.Views.Controls.ChildSession
{
    /// <summary>
    /// 标题栏按钮的自适应收起。
    /// 小窗模式下窗口宽度只有 500，标题栏同时放不下“启动/隐藏/切换窗口/控制中心/静音/置顶”，
    /// 按固定优先级收起次要按钮，把空间留给标题和“控制中心”，收起的命令仍可从更多菜单进入。
    /// </summary>
    internal sealed class ChildSessionTitleBarController
    {
        private readonly Window _window;
        private readonly TitleBar _titleBar;
        private readonly FrameworkElement _header;
        private readonly FrameworkElement _buttonPanel;
        private readonly WpfPanel _buttonPanelHost;
        private readonly List<(FrameworkElement Element, int Order)> _collapsibleElements;
        private readonly Dictionary<FrameworkElement, double> _widthCache = new();
        private bool _updatePending;

        internal ChildSessionTitleBarController(
            Window window,
            TitleBar titleBar,
            FrameworkElement header,
            FrameworkElement buttonPanel,
            params (FrameworkElement Element, int Order)[] collapsibleElements)
        {
            _window = window;
            _titleBar = titleBar;
            _header = header;
            _buttonPanel = buttonPanel;
            _buttonPanelHost = buttonPanel as WpfPanel
                ?? throw new ArgumentException("标题栏按钮容器必须是 Panel。", nameof(buttonPanel));
            _collapsibleElements = new List<(FrameworkElement Element, int Order)>(collapsibleElements);
            _collapsibleElements.Sort((left, right) => left.Order.CompareTo(right.Order));

            _window.SizeChanged += OnWindowSizeChanged;
            _window.Loaded += OnWindowLoaded;
            _window.Closed += OnWindowClosed;
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            CacheWidths();
            ScheduleUpdate();
        }

        private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
        {
            ScheduleUpdate();
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _window.SizeChanged -= OnWindowSizeChanged;
            _window.Loaded -= OnWindowLoaded;
            _window.Closed -= OnWindowClosed;
        }

        private void ScheduleUpdate()
        {
            if (_updatePending)
            {
                return;
            }

            _updatePending = true;
            _ = _buttonPanel.Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() =>
                {
                    _updatePending = false;
                    UpdateVisibility();
                }));
        }

        private void CacheWidths()
        {
            _widthCache.Clear();
            foreach (var (element, _) in _collapsibleElements)
            {
                var width = double.IsNaN(element.Width) ? element.DesiredSize.Width : element.Width;
                _widthCache[element] = Math.Max(0, width + element.Margin.Left + element.Margin.Right);
            }
        }

        private void UpdateVisibility()
        {
            if (!_titleBar.IsVisible || _buttonPanel.ActualWidth <= 0)
            {
                return;
            }

            if (_widthCache.Count == 0)
            {
                CacheWidths();
            }

            var panelRight = _buttonPanel.TranslatePoint(
                new WpfPoint(_buttonPanel.ActualWidth, 0),
                _titleBar).X;
            var rightReservedWidth = Math.Max(0, _titleBar.ActualWidth - panelRight);
            var headerRight = _header.TranslatePoint(
                new WpfPoint(_header.ActualWidth, 0),
                _titleBar).X;
            var availableWidth = Math.Max(
                0,
                _titleBar.ActualWidth - rightReservedWidth - headerRight - 8);

            var requiredWidth = 0d;
            foreach (UIElement child in _buttonPanelHost.Children)
            {
                if (child is not FrameworkElement element)
                {
                    continue;
                }

                if (element.Visibility == Visibility.Collapsed && !IsCollapsible(element))
                {
                    // 非收起按钮此时被隐藏，说明它本来就不占位，不计入所需宽度。
                    continue;
                }

                requiredWidth += GetCachedWidth(element);
            }

            var collapsed = new HashSet<FrameworkElement>();
            foreach (var (element, _) in _collapsibleElements)
            {
                if (requiredWidth <= availableWidth)
                {
                    break;
                }

                collapsed.Add(element);
                requiredWidth -= GetCachedWidth(element);
            }

            foreach (var (element, _) in _collapsibleElements)
            {
                element.SetCurrentValue(
                    UIElement.VisibilityProperty,
                    collapsed.Contains(element) ? Visibility.Collapsed : Visibility.Visible);
            }
        }

        private bool IsCollapsible(FrameworkElement element)
        {
            foreach (var (candidate, _) in _collapsibleElements)
            {
                if (candidate == element)
                {
                    return true;
                }
            }

            return false;
        }

        private double GetCachedWidth(FrameworkElement element)
        {
            if (_widthCache.TryGetValue(element, out var width))
            {
                return width;
            }

            width = double.IsNaN(element.Width) ? element.DesiredSize.Width : element.Width;
            width = Math.Max(0, width + element.Margin.Left + element.Margin.Right);
            _widthCache[element] = width;
            return width;
        }
    }
}