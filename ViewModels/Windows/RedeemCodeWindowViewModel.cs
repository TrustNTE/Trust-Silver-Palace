using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models;
using TrustSP.Services.AutoRedeemCode;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels.Windows
{
    /// <summary>顶部兑换窗口 VM；只组织展示与命令，游戏流程完全委托共享 IRedemptionService。</summary>
    public partial class RedeemCodeWindowViewModel : ObservableObject, IDisposable
    {
        private readonly IClipboardService _clipboard;
        private readonly IRedemptionService _redemption;
        private readonly ILogService _log;
        private readonly IDispatcherService _dispatcher;
        private CancellationTokenSource? _copyCts;
        private CancellationTokenSource? _runCts;
        private bool _manualSubmitting;

        [ObservableProperty] private ObservableCollection<RedeemCodeGroupViewModel> _groups = new();
        [ObservableProperty] private bool _isCnServerSelected = true;
        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private string _runStatus = "选择一组兑奖码，点击「一键兑换」。";

        // 后台自动兑换在跑时不拦截手动按钮（手动最高优先级会立即抢占自动轮）；只有手动自身执行中才禁重复点击
        public bool CanStartRedeem => !_manualSubmitting && !_redemption.IsManualRunning;
        public ObservableCollection<RedeemCodeGroupViewModel> FilteredGroups =>
            new(Groups.Where(group => string.Equals(group.Server, IsCnServerSelected ? "CN" : "Global", StringComparison.OrdinalIgnoreCase)));

        public RedeemCodeWindowViewModel(
            RedeemCodeFeed feed,
            IClipboardService clipboard,
            IRedemptionService redemption,
            ILogService log,
            IDispatcherService dispatcher)
        {
            _clipboard = clipboard;
            _redemption = redemption;
            _log = log;
            _dispatcher = dispatcher;
            Groups = new ObservableCollection<RedeemCodeGroupViewModel>(
                feed.Items.Select(item => new RedeemCodeGroupViewModel(item)));
            IsRunning = redemption.IsRunning;
            _redemption.StateChanged += OnRedemptionStateChanged;
        }

        partial void OnIsCnServerSelectedChanged(bool value) => OnPropertyChanged(nameof(FilteredGroups));

        [RelayCommand]
        private void SelectCnServer() => IsCnServerSelected = true;

        [RelayCommand]
        private void SelectGlobalServer() => IsCnServerSelected = false;

        [RelayCommand]
        private void CopyCodes(RedeemCodeGroupViewModel? group)
        {
            if (group == null || group.Codes.Count == 0) return;
            try
            {
                _clipboard.SetText(string.Join("\n", group.Codes));
                group.IsCopying = true;
                group.IsCopied = true;
                _copyCts?.Cancel();
                _copyCts = new CancellationTokenSource();
                var token = _copyCts.Token;
                Task.Delay(2000, token).ContinueWith(_ => _dispatcher.BeginInvoke(() =>
                {
                    group.IsCopied = false;
                    group.IsCopying = false;
                }), TaskScheduler.Default);
            }
            catch (Exception ex) { _log.LogWarning($"[自动兑换码] 复制失败：{ex.Message}"); }
        }

        [RelayCommand]
        private async Task AutoRedeemGroupAsync(RedeemCodeGroupViewModel? group)
        {
            if (group == null || !CanStartRedeem) return;
            _runCts?.Dispose();
            _runCts = new CancellationTokenSource();
            _manualSubmitting = true;
            OnPropertyChanged(nameof(CanStartRedeem));
            RunStatus = $"正在兑换：{group.Title}（手动优先执行）";
            try
            {
                var result = await _redemption.RunAsync(group.Codes, autoStartEngine: true,
                    token: _runCts.Token, mode: RedemptionRunMode.Manual);
                RunStatus = result.Aborted
                    ? "本轮未执行完成；请检查截图引擎是否已启动，或稍后重试。"
                    : result.Success + result.Invalid + result.Duplicate + result.NotEligible == 0 && result.Skipped > 0
                        ? $"已领取全部兑奖码：当前角色已处理过的 {result.Skipped} 个码本次跳过，未重复输入。"
                        : $"兑换完毕：成功 {result.Success}，无效 {result.Invalid}，重复 {result.Duplicate}，无资格 {result.NotEligible}，失败 {result.Failed}"
                          + (result.Skipped > 0 ? $"，跳过已处理 {result.Skipped}。" : "。");
            }
            finally
            {
                _manualSubmitting = false;
                OnPropertyChanged(nameof(CanStartRedeem));
            }
        }

        private void OnRedemptionStateChanged(object? sender, EventArgs e)
        {
            _dispatcher.BeginInvoke(() =>
            {
                IsRunning = _redemption.IsRunning;
                OnPropertyChanged(nameof(CanStartRedeem));
                if (IsRunning && !string.IsNullOrEmpty(_redemption.CurrentCode))
                    RunStatus = $"正在输入：{_redemption.CurrentCode}";
            });
        }

        public void Dispose()
        {
            _redemption.StateChanged -= OnRedemptionStateChanged;
            _copyCts?.Cancel();
            _copyCts?.Dispose();
            _runCts?.Dispose();
        }
    }
}
