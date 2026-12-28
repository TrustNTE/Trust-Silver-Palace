using System;
using System.ComponentModel;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using TrustSP.Services.Interfaces;
using TrustSP.ViewModels;
using TrustSP.ViewModels.Pages;
using TrustSP.Views.Pages;
using TrustSP.Views.Pages.Components;
using Wpf.Ui;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;
using TrustSP.Helpers.Presentation;
using TrustSP.ViewModels.Toolkit; 



namespace TrustSP.Views
{
    public partial class MainWindow : FluentWindow, INavigationWindow
    {
        private readonly INavigationService _navigationService;
        private bool _isExitRequested = false;

        public MainWindow(INavigationService navigationService, INavigationViewPageProvider pageProvider,
                  MainWindowViewModel viewModel, ToolkitSectionViewModel toolkitViewModel)
        {
            InitializeComponent();
            DataContext = viewModel;

            _navigationService = navigationService;
            RootNavigation.SetPageProviderService(pageProvider);
            _navigationService.SetNavigationControl(RootNavigation);

            ToolkitMenuBinder.Bind(RootNavigation, toolkitViewModel);

            // 全局搜索：把侧栏菜单树登记为搜索来源（侧栏新增页面后自动可搜索）
            if (App.ServiceProvider?.GetService(typeof(ISearchService)) is ISearchService searchService)
                SearchNavigator.RegisterNavigationSource(searchService, RootNavigation);

            this.Loaded += MainWindow_Loaded;
            this.StateChanged += MainWindow_StateChanged;
            this.PreviewKeyDown += MainWindow_PreviewKeyDown;
        }

        /// <summary>主窗口在前台时 Ctrl+K 跳到搜索页并把光标放进搜索框。</summary>
        private async void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.K
                || System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control)
                return;

            e.Handled = true;
            _navigationService.Navigate(typeof(SearchPage));
            var page = await SearchNavigator.WaitForPageAsync(typeof(SearchPage));
            (page as SearchPage)?.FocusSearchBox();
        }



        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            this.Loaded -= MainWindow_Loaded;
            _navigationService.Navigate(typeof(StartPage));

            if (DataContext is MainWindowViewModel vm)
            {
                await vm.RunStartupTasksAsync();
            }
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (WindowState == WindowState.Maximized)
                MaxIcon.Symbol = SymbolRegular.SquareMultiple24;
            else
                MaxIcon.Symbol = SymbolRegular.Square24;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_isExitRequested)
            {
                // 首次收到关闭请求（Alt+F4 / 右上角 X / 任务栏关闭）：
                // 标记为主动退出，并走 Application.Shutdown 的完整清理流程。
                // 不再 e.Cancel = true，也不再 Hide()。
                _isExitRequested = true;
                Application.Current.Shutdown();
            }

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            (DataContext as IDisposable)?.Dispose();
            base.OnClosed(e);
        }

        /// <summary>尚未开放的菜单项：点击后统一提示。</summary>
        private void WipNavItem_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.MessageBox.Show("正在加班制作中", "提示",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }

        private void OpenChildSession_Click(object sender, RoutedEventArgs e)
        {
            // 导航项与托盘菜单都走 ViewModel 命令，避免 View 直接持有子会话窗口服务。
            if (DataContext is MainWindowViewModel viewModel
                && viewModel.OpenChildSessionCommand.CanExecute(null))
            {
                viewModel.OpenChildSessionCommand.Execute(null);
            }
        }

        private void MinimizeToTray_Click(object sender, RoutedEventArgs e) => this.Hide();

        private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => this.WindowState = WindowState.Minimized;

        private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
        {
            if (this.WindowState == WindowState.Maximized)
                this.WindowState = WindowState.Normal;
            else
                this.WindowState = WindowState.Maximized;
        }

        private void CloseWindow_Click(object sender, RoutedEventArgs e)
        {
            _isExitRequested = true;
            Application.Current.Shutdown();
        }

        private void OnNotifyIconLeftDoubleClick(object sender, RoutedEventArgs e) => ShowWindow();

        private void OnShowWindowClick(object sender, RoutedEventArgs e) => ShowWindow();

        private void OnOpenLogClick(object sender, RoutedEventArgs e)
        {
            // 复用启动页的单例命令：与主界面「打开日志」按钮共用同一窗口与开关状态，
            // 避免托盘再开一个独立日志窗口。与热键 OpenLog 走同一入口。
            App.ServiceProvider?.GetService<StartPageViewModel>()?.OpenLogWindowCommand.Execute(null);
        }

        private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                await vm.CheckUpdateFromTrayAsync();
            }
        }

        private void OnExitClick(object sender, RoutedEventArgs e)
        {
            _isExitRequested = true;
            Application.Current.Shutdown();
        }

        public void ShowWindow()
        {
            this.Show();
            this.WindowState = WindowState.Normal;
            this.Activate();
        }

        public INavigationView GetNavigation() => RootNavigation;
        public bool Navigate(Type pageType) => _navigationService.Navigate(pageType);
        public void SetPageService(INavigationViewPageProvider pageProvider) => RootNavigation.SetPageProviderService(pageProvider);
        public void SetServiceProvider(IServiceProvider serviceProvider) { }
        public void CloseWindow() => Close();
    }
}