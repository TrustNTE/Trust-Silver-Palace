using CommunityToolkit.Mvvm.ComponentModel;
using TrustSP.Models;
using TrustSP.Models.AutoBattle;
using TrustSP.Services.AutoBattle;
using TrustSP.Services.AutoMail;
using TrustSP.Services.AutoStory;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels.Pages
{
    /// <summary>
    /// 实时触发页 ViewModel（自动剧情 / 自动领取邮件 / 自动战斗）。
    /// 各开关持久化到 AppConfig 对应字段，切换时同步启停对应服务；
    /// 自动战斗模式（一键战斗 / 排轴战斗）持久化到 AppConfig.AutoBattleMode。
    /// </summary>
    public partial class RealTimePageViewModel : ObservableObject
    {
        private readonly AutoStoryService _autoStory;
        private readonly AutoMailService _autoMail;
        private readonly AutoBattleService _autoBattle;
        private readonly TrustSP.Services.AutoRedeemCode.AutoRedeemTriggerService _autoRedeem;
        private readonly IDispatcherService _dispatcher;
        private readonly AppConfig _config;
        private bool _isInitializing;

        [ObservableProperty] private bool _autoStoryEnabled;
        [ObservableProperty] private bool _autoClaimMailEnabled;
        [ObservableProperty] private bool _autoBattleEnabled;
        [ObservableProperty] private bool _autoRedeemEnabled;
        [ObservableProperty] private string _autoRedeemStatusText = "待命";
        [ObservableProperty] private AutoBattleMode _autoBattleMode = AutoBattleMode.OneKey;

        /// <summary>一键战斗（默认模式）。RadioButton 双向绑定用；排轴战斗开发前它是唯一可选项。</summary>
        public bool IsOneKeyMode
        {
            get => AutoBattleMode == AutoBattleMode.OneKey;
            set
            {
                if (value && AutoBattleMode != AutoBattleMode.OneKey)
                    AutoBattleMode = AutoBattleMode.OneKey;
            }
        }

        /// <summary>排轴战斗（后续开发，界面暂不可选；保留绑定与配置读写，后续放开即可）。</summary>
        public bool IsRotationMode
        {
            get => AutoBattleMode == AutoBattleMode.Rotation;
            set
            {
                if (value && AutoBattleMode != AutoBattleMode.Rotation)
                    AutoBattleMode = AutoBattleMode.Rotation;
            }
        }

        public RealTimePageViewModel(IConfigService configService, AutoStoryService autoStory, AutoMailService autoMail,
            AutoBattleService autoBattle, TrustSP.Services.AutoRedeemCode.AutoRedeemTriggerService autoRedeem,
            IDispatcherService dispatcher)
        {
            _autoStory = autoStory;
            _autoMail = autoMail;
            _autoBattle = autoBattle;
            _autoRedeem = autoRedeem;
            _dispatcher = dispatcher;
            _config = configService.Load();
            _autoRedeem.StatusChanged += OnAutoRedeemStatusChanged;

            _isInitializing = true;
            AutoStoryEnabled = _config.AutoStoryEnabled;
            AutoClaimMailEnabled = _config.AutoClaimMailEnabled;
            AutoBattleEnabled = _config.AutoBattleEnabled;
            AutoRedeemEnabled = _config.AutoRedeemEnabled;
            AutoRedeemStatusText = _autoRedeem.StatusText;
            AutoBattleMode = _config.AutoBattleMode;
            _isInitializing = false;
        }

        partial void OnAutoStoryEnabledChanged(bool value)
        {
            if (_isInitializing) return;

            _config.AutoStoryEnabled = value;   // ConfigService 监听 AppConfig 变化，自动防抖落盘
            if (value) _autoStory.Start();
            else _autoStory.Stop();
        }

        partial void OnAutoClaimMailEnabledChanged(bool value)
        {
            if (_isInitializing) return;

            _config.AutoClaimMailEnabled = value;   // ConfigService 监听 AppConfig 变化，自动防抖落盘
            if (value) _autoMail.Start();
            else _autoMail.Stop();
        }

        partial void OnAutoBattleEnabledChanged(bool value)
        {
            if (_isInitializing) return;

            _config.AutoBattleEnabled = value;   // ConfigService 监听 AppConfig 变化，自动防抖落盘
            if (value) _autoBattle.Start();
            else _autoBattle.Stop();
        }

        partial void OnAutoRedeemEnabledChanged(bool value)
        {
            if (_isInitializing) return;
            _config.AutoRedeemEnabled = value;
            if (value) _autoRedeem.Start();
            else _autoRedeem.Stop();
            AutoRedeemStatusText = _autoRedeem.StatusText;
        }

        private void OnAutoRedeemStatusChanged(object? sender, System.EventArgs e)
            => _dispatcher.BeginInvoke(() => AutoRedeemStatusText = _autoRedeem.StatusText);

        partial void OnAutoBattleModeChanged(AutoBattleMode value)
        {
            OnPropertyChanged(nameof(IsOneKeyMode));
            OnPropertyChanged(nameof(IsRotationMode));
            if (_isInitializing) return;

            _config.AutoBattleMode = value;   // ConfigService 监听 AppConfig 变化，自动防抖落盘
        }
    }
}