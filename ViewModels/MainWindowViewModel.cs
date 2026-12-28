using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models.Update;
using TrustSP.Services;
using TrustSP.Services.ChildSession;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels
{
    /// <summary>
    /// 主窗口的 ViewModel。
    /// </summary>
    public partial class MainWindowViewModel : ObservableObject, IDisposable
    {
        private readonly IConfigService _configService;
        private readonly IDialogService _dialogService;
        private readonly UpdateService _updateService;
        private readonly IWindowService _windowService;
        private readonly IRedeemCodeService _redeemCodeService;
        private readonly IRedeemWindowService _redeemWindowService;
        private readonly ChildSessionService _childSessionService;
        private Models.RedeemCodeFeed? _latestRedeemFeed;

        [ObservableProperty] private bool _isRedeemInfoBarOpen;

        private readonly CancellationTokenSource _cts = new();

        /// <summary>
        /// 全局取消令牌，供启动任务和运行期异步操作使用。
        /// </summary>
        public CancellationToken Token => _cts.Token;

        private bool _isDisposed = false;
        private bool _isTrayUpdateChecking;

        public MainWindowViewModel(
            IConfigService configService,
            IDialogService dialogService,
            UpdateService updateService,
            IWindowService windowService,
            IRedeemCodeService redeemCodeService,
            IRedeemWindowService redeemWindowService,
            ChildSessionService childSessionService)
        {
            _configService = configService;
            _dialogService = dialogService;
            _updateService = updateService;
            _windowService = windowService;
            _redeemCodeService = redeemCodeService;
            _redeemWindowService = redeemWindowService;
            _childSessionService = childSessionService;
        }

        [RelayCommand]
        private async Task OpenChildSessionAsync()
        {
            if (App.IsChildSessionInstance)
            {
                await Helpers.Presentation.UiMessageBox.InfoAsync(
                    "TrustSP 桌面分身",
                    "当前 TrustSP 已经运行在桌面分身中，不能再嵌套打开桌面分身。");
                return;
            }

            _childSessionService.ShowWindow();
        }

        /// <summary>
        /// 启动后延迟执行初始化任务。包含版本更新检查。
        /// </summary>
        public async Task RunStartupTasksAsync()
        {
            if (_isDisposed) return;

            try
            {
                await Task.Delay(3000, _cts.Token);
                await InitializeRedeemAsync();
                await CheckUpdateOnStartupAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"启动任务异常: {ex.Message}");
            }
        }

        private async Task InitializeRedeemAsync()
        {
            if (_isDisposed) return;
            try
            {
                var feed = await _redeemCodeService.GetLatestFeedAsync(_cts.Token);
                if (feed == null || _isDisposed) return;
                _latestRedeemFeed = feed;
                var config = _configService.Load();
                IsRedeemInfoBarOpen = !string.Equals(config.RedeemCodeVersion, feed.ContentVersion, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine($"初始化兑换码失败: {ex.Message}");
            }
        }

        [RelayCommand]
        private void CloseRedeemToast() => IsRedeemInfoBarOpen = false;

        [RelayCommand]
        private async Task ManualOpenRedeemWindowAsync()
        {
            if (_isDisposed) return;
            IsRedeemInfoBarOpen = false;
            var feed = await _redeemCodeService.GetLatestFeedAsync(_cts.Token) ?? _latestRedeemFeed;
            if (feed == null || feed.Items.Count == 0)
            {
                await _dialogService.ShowInfoAsync("兑换码", "无法获取兑换码信息，请稍后重试。");
                return;
            }
            _latestRedeemFeed = feed;
            _redeemWindowService.ShowRedeemWindow(feed);
        }

        private async Task CheckUpdateOnStartupAsync()
        {
            if (_isDisposed) return;

            try
            {
                var result = await _updateService.CheckUpdateAsync(
                    new UpdateOption { Trigger = UpdateTrigger.Auto, Channel = UpdateChannel.Stable });
                if (result == null || !result.NeedPrompt) return;

                var vm = new CheckUpdateWindowViewModel(result, _updateService, _configService, _dialogService, _windowService);
                _windowService.ShowUpdateWindow(vm);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"启动检查更新异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 从系统托盘手动检查更新，无需显示主界面。
        /// </summary>
        public async Task CheckUpdateFromTrayAsync()
        {
            if (_isDisposed || _isTrayUpdateChecking) return;

            _isTrayUpdateChecking = true;
            try
            {
                var result = await _updateService.CheckUpdateAsync(
                    new UpdateOption
                    {
                        Trigger = UpdateTrigger.Manual,
                        Channel = UpdateChannel.Stable
                    });

                if (result.NeedPrompt)
                {
                    var vm = new CheckUpdateWindowViewModel(
                        result,
                        _updateService,
                        _configService,
                        _dialogService,
                        _windowService);

                    _windowService.ShowUpdateWindow(vm);
                }
                else if (result.ShowUpToDateMessage)
                {
                    await _dialogService.ShowInfoAsync(
                        "检查更新",
                        $"当前已是最新版本！({result.CurrentVersion})");
                }
            }
            catch (Exception ex)
            {
                await _dialogService.ShowInfoAsync(
                    "检查更新失败",
                    ex.Message);
            }
            finally
            {
                _isTrayUpdateChecking = false;
            }
        }

        /// <summary>
        /// 释放资源并取消未完成的异步任务。
        /// </summary>
        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
            }
            catch (ObjectDisposedException) { }
        }
    }
}