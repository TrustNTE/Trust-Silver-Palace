using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using TrustSP.Helpers.Presentation;
using TrustSP.ViewModels.Windows;
using TrustSP.Views.Controls.ChildSession;
using Wpf.Ui.Controls;

namespace TrustSP.Views.Windows
{
    public partial class ChildSessionWindow : FluentWindow
    {
        private const double AspectRatio = 16d / 9d;

        private readonly ChildSessionWindowViewModel _viewModel;
        private readonly ChildSessionWindowPlacementController _placementController;
        private readonly ChildSessionAspectRatioController _aspectRatioController;
        private readonly ChildSessionTitleBarController _titleBarController;
        private bool _closeRequestInProgress;

        internal RdpActiveXHost RdpHost { get; } = new();

        internal bool AllowClose { get; set; }

        public ChildSessionWindow(ChildSessionWindowViewModel viewModel)
        {
            DataContext = _viewModel = viewModel;
            InitializeComponent();
            RdpFormsHost.Child = RdpHost;

            _placementController = new ChildSessionWindowPlacementController(
                this,
                RdpFormsHost,
                AspectRatio,
                () => _viewModel.IsSmallWindowMode,
                () => _viewModel.WindowResizeTargetWidth,
                () => _viewModel.NormalWindowPosition,
                () => _viewModel.SmallWindowPosition,
                position => _viewModel.NormalWindowPosition = position,
                position => _viewModel.SmallWindowPosition = position);
            _aspectRatioController = new ChildSessionAspectRatioController(
                this,
                RdpFormsHost,
                () => _viewModel.KeepAspectRatio,
                AspectRatio);
            _titleBarController = new ChildSessionTitleBarController(
                this,
                WindowTitleBar,
                TitleBarHeader,
                TitleBarButtonPanel,
                (SwitchWindowButton, 3),
                (HideButton, 2),
                (StartButton, 1));

            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ChildSessionWindowViewModel.SmallWindowResizeRequest))
            {
                _placementController.ResizeWindow();
            }
        }

        private void TitleBarHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            e.Handled = true;
            DragMove();
        }

        private void OpenDoc_Click(object sender, RoutedEventArgs e)
        {
            DocViewerWindow.ShowDoc("TrustSP 桌面分身", "child-session.md");
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (AllowClose || Dispatcher.HasShutdownStarted)
            {
                base.OnClosing(e);
                return;
            }

            // 关窗默认只隐藏：桌面分身会话和其中运行的程序需要保留，
            // 只有用户明确确认关闭并注销时才断开 RDP 并注销子会话。
            e.Cancel = true;
            base.OnClosing(e);

            if (_closeRequestInProgress)
            {
                return;
            }

            if (!_viewModel.HasChildSession)
            {
                Hide();
                return;
            }

            _closeRequestInProgress = true;
            _ = ConfirmCloseAndLogoffAsync();
        }

        private async Task ConfirmCloseAndLogoffAsync()
        {
            try
            {
                var confirmed = await UiMessageBox.ConfirmAsync(
                    "关闭 TrustSP 桌面分身",
                    "关闭会断开 RDP 并注销桌面分身，其中所有正在运行的软件都会被关闭，未保存的数据会丢失。是否继续？",
                    "关闭并注销",
                    "取消");
                if (!confirmed)
                {
                    return;
                }

                await _viewModel.LogoffAndHideAsync();
            }
            finally
            {
                _closeRequestInProgress = false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            RdpFormsHost.Child = null;
            RdpHost.Dispose();
            base.OnClosed(e);
        }
    }
}