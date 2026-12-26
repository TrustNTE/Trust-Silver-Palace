using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TrustSP.Update
{
    public partial class UpdateWindow : Window
    {
        private bool _isUpdating;

        public UpdateWindow()
        {
            InitializeComponent();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isUpdating)
            {
                e.Cancel = true;
                Program.CancelUpdate();
                UpdateStatus("正在取消更新，请稍候...", isError: true);
                return;
            }
            base.OnClosing(e);
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try { DragMove(); } catch { }
        }

        private void CloseBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_isUpdating)
            {
                Program.CancelUpdate();
                UpdateStatus("正在取消更新，请稍候...", isError: true);
                return;
            }
            System.Windows.Application.Current.Shutdown();
        }

        private void ActionBtn_Click(object sender, RoutedEventArgs e)
        {
            string text = ActionBtn.Content?.ToString() ?? "";

            if (text == "关 闭")
            {
                System.Windows.Application.Current.Shutdown();
                return;
            }

            if (text == "启 动")
            {
                LaunchMainApp();
                return;
            }

            BeginUpdate();
        }

        private void RetryBtn_Click(object sender, RoutedEventArgs e) => BeginUpdate();

        public async void BeginUpdate()
        {
            if (_isUpdating) return;

            _isUpdating = true;
            ActionBtn.IsEnabled = false;
            ActionBtn.Visibility = Visibility.Collapsed;
            RetryBtn.Visibility = Visibility.Collapsed;
            SourcePanel.Visibility = Visibility.Collapsed;
            DownloadProgress.Visibility = Visibility.Visible;

            // 离开 UI 线程：下载/校验/解压/替换的异步续体不再抢占界面。
            bool success = await Task.Run(() => Program.StartUpdateAsync(this));

            _isUpdating = false;
            if (!success)
            {
                DownloadProgress.Visibility = Visibility.Collapsed;
                ActionBtn.Content = "启 动";
                ActionBtn.Visibility = Visibility.Visible;
                ActionBtn.IsEnabled = true;
                RetryBtn.Visibility = Visibility.Visible;
                RetryBtn.IsEnabled = true;
            }
        }

        /// <summary>初始化失败、清单非法、等待主程序超时等场景：只留关闭按钮。</summary>
        public void SetCloseOnly()
        {
            _isUpdating = false;
            ActionBtn.Content = "关 闭";
            ActionBtn.Visibility = Visibility.Visible;
            ActionBtn.IsEnabled = true;
            RetryBtn.Visibility = Visibility.Collapsed;
            SourcePanel.Visibility = Visibility.Collapsed;
            DownloadProgress.Visibility = Visibility.Collapsed;
            CloseBtn.Visibility = Visibility.Visible;
        }

        public void InitSources(string? ghUrl, string? txUrl, Action<string> onSourceChanged)
        {
            if (!string.IsNullOrWhiteSpace(txUrl))
            {
                SourcePanel.Visibility = Visibility.Visible;
                if (!string.IsNullOrWhiteSpace(ghUrl))
                {
                    RbGithub.Checked += (s, e) => onSourceChanged(ghUrl);
                }
                else
                {
                    RbGithub.IsEnabled = false;
                    RbTencent.IsChecked = true;
                    onSourceChanged(txUrl);
                }
                RbTencent.Checked += (s, e) => onSourceChanged(txUrl);
            }
        }

        public void UpdateStatus(string message, bool isError = false)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    StatusText.Visibility = Visibility.Visible;
                    StatusText.Text = message;
                    StatusText.Foreground = isError
                        ? new SolidColorBrush(Color.FromRgb(255, 82, 82))
                        : Brushes.White;
                });
            }
            catch { }
        }

        public void UpdateProgress(double value)
        {
            try { Dispatcher.Invoke(() => DownloadProgress.Value = value); } catch { }
        }

        /// <summary>完成态：由 Program.cs 在替换成功后调用。</summary>
        public void ShowDoneState(bool updated, string? version = null)
        {
            // 更新流程跑在后台线程（Task.Run），直接改控件会抛“调用线程无法访问此对象”，
            // 之前这个异常被 StartUpdateAsync 的 catch 吞掉后误报成“更新失败”，所以这里统一切回 UI 线程再改控件
            void Apply()
            {
                _isUpdating = false;
                CloseBtn.Visibility = Visibility.Collapsed;
                StatusText.Visibility = Visibility.Collapsed;
                SourcePanel.Visibility = Visibility.Collapsed;
                DownloadProgress.Visibility = Visibility.Collapsed;
                ActionBtn.Visibility = Visibility.Collapsed;
                RetryBtn.Visibility = Visibility.Collapsed;

                DonePanel.Visibility = Visibility.Visible;
                DoneVersionText.Text = updated
                    ? (string.IsNullOrEmpty(version) ? "您已更新完毕，当前已是最新版本" : $"已更新到 v{version}，当前已是最新版本")
                    : "您已安装最新版本，无需更新";
            }

            try
            {
                if (Dispatcher.CheckAccess()) Apply();
                else Dispatcher.Invoke(Apply);
            }
            catch { }
        }

        private void BtnLaunch_Click(object sender, RoutedEventArgs e) => LaunchMainApp();

        private void BtnExit_Click(object sender, RoutedEventArgs e)
            => System.Windows.Application.Current.Shutdown();

        private void LaunchMainApp()
        {
            try
            {
                var mainExe = Path.Combine(AppContext.BaseDirectory, "TrustSP.exe");
                if (!File.Exists(mainExe))
                {
                    MessageBox.Show(this, "未找到 TrustSP.exe，请到安装目录手动启动。", "TrustSP",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                Process.Start(new ProcessStartInfo(mainExe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = AppContext.BaseDirectory
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"启动主程序失败：{ex.Message}", "TrustSP",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // OnExplicitShutdown：Close() 只会留一个占着互斥锁的僵尸进程。
            System.Windows.Application.Current.Shutdown();
        }
    }
}
