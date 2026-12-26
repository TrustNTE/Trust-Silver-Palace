using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrustSP.Models.Dps;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels.Dps
{
    /// <summary>
    /// DPS 主面板：角色伤害榜（按伤害降序，谁高谁第一）+ 承受总量页签 + 状态栏。
    /// 数据唯一来源：IDpsCoreService.BattleSummaryReceived 每秒推送。
    /// </summary>
    public sealed class DpsDashboardViewModel : ObservableObject, IDisposable
    {
        private readonly IDpsCoreService _core;
        private readonly DpsSettingsViewModel _settings;
        private readonly IDispatcherService _dispatcherService;

        private DpsBattleSummaryDto? _lastSummary;

        private bool _isDpsTab = true;
        private bool _isTakenTab;
        private bool _isRunning;
        private bool _hasData;
        private string _durationText = "00:00";
        private string _totalDamageText = "0";
        private string _statusText = "未启动";
        private string _profileText = string.Empty;
        private string _takenDamageText = "0";
        private double _takenOutRatio;

        public ObservableCollection<DpsCharacterRowVm> Characters { get; } = new();

        /// <summary>点击角色行时通知窗口 VM 打开详情。</summary>
        public event Action<int>? CharacterSelected;

        public bool IsDpsTab
        {
            get => _isDpsTab;
            set
            {
                if (SetProperty(ref _isDpsTab, value) && value) IsTakenTab = false;
            }
        }

        public bool IsTakenTab
        {
            get => _isTakenTab;
            set
            {
                if (SetProperty(ref _isTakenTab, value) && value) IsDpsTab = false;
            }
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set => SetProperty(ref _isRunning, value);
        }

        public bool HasData
        {
            get => _hasData;
            private set => SetProperty(ref _hasData, value);
        }

        public string DurationText
        {
            get => _durationText;
            private set => SetProperty(ref _durationText, value);
        }

        public string TotalDamageText
        {
            get => _totalDamageText;
            private set => SetProperty(ref _totalDamageText, value);
        }

        public string StatusText
        {
            get => _statusText;
            private set => SetProperty(ref _statusText, value);
        }

        public string ProfileText
        {
            get => _profileText;
            private set => SetProperty(ref _profileText, value);
        }

        // 承受页签（引擎只能给总量：SourceId=0 解不出挨打角色）
        public string TakenDamageText
        {
            get => _takenDamageText;
            private set => SetProperty(ref _takenDamageText, value);
        }

        /// <summary>输出占（输出+承受）的比例 0~1。</summary>
        public double TakenOutRatio
        {
            get => _takenOutRatio;
            private set => SetProperty(ref _takenOutRatio, value);
        }

        public IRelayCommand<DpsCharacterRowVm> OpenDetailCommand { get; }


        /// <summary>外部（抓包引擎/主 VM）可订阅：清空时同步清引擎侧的累计值。</summary>
        public event Action? ClearRequested;

        /// <summary>清空当前战斗数据（标题栏 ↻ 按钮）。</summary>
        public void ClearData()
        {
            // 1. 丢弃缓存的上次推送（否则切换显示单位时会按旧数据重绘）
            _lastSummary = null;

            // 2. 清空角色榜单
            Characters.Clear();

            // 3. 归零所有显示状态（都是本类私有 set，类内可直接赋值）
            HasData = false;
            DurationText = "00:00";
            TotalDamageText = "0";
            TakenDamageText = "0";
            TakenOutRatio = 0;

            // 4. 通知引擎侧同步清空累计值（防止下一秒推送把旧数据带回来）
            ClearRequested?.Invoke();
        }


        public DpsDashboardViewModel(IDpsCoreService core, DpsSettingsViewModel settings, IDispatcherService dispatcherService)
        {
            _core = core;
            _settings = settings;
            _dispatcherService = dispatcherService;

            OpenDetailCommand = new RelayCommand<DpsCharacterRowVm>(
                row => { if (row != null) CharacterSelected?.Invoke(row.CharId); });

            _core.BattleSummaryReceived += OnSummaryReceived;
            _core.CaptureStatusReceived += OnCaptureStatusReceived;
            _settings.DisplayChanged += OnDisplayChanged;

            IsRunning = _core.IsCaptureRunning;
            if (IsRunning) StatusText = "抓包运行中";
        }

        private void OnSummaryReceived(DpsBattleSummaryDto dto)
        {
            DpsDispatcher.Run(_dispatcherService, () => Rebuild(dto));
        }

        private void OnCaptureStatusReceived(DpsCaptureStatusDto status)
        {
            DpsDispatcher.Run(_dispatcherService, () => ApplyStatus(status));
        }

        private void OnDisplayChanged()
        {
            // 显示单位切换后按当前单位重排所有数字
            DpsDispatcher.Run(_dispatcherService, () => { if (_lastSummary != null) Rebuild(_lastSummary); });
        }

        private void Rebuild(DpsBattleSummaryDto dto)
        {
            _lastSummary = dto;
            var unit = _settings.Unit;

            DurationText = DpsFormat.Duration(dto.DurationSeconds);
            TotalDamageText = DpsFormat.Damage(dto.TotalDamage, unit);
            HasData = dto.Characters.Count > 0;

            // ===== 排名规则：按总伤害降序，谁伤害高谁排第一（不依赖引擎排序，VM 兜底） =====
            var ordered = dto.Characters.OrderByDescending(c => c.Damage).ToList();
            var total = ordered.Sum(c => (double)c.Damage);
            var max = ordered.Count > 0 ? Math.Max(ordered.Max(c => (double)c.Damage), 1) : 1;

            Characters.Clear();
            for (var i = 0; i < ordered.Count; i++)
            {
                var c = ordered[i];
                // 属性优先取白银解包表 characters.csv 的 元素 列（重力/辐射/燃烧…），再退回旧 NTE 属性表；
                // 旧表对 1001/1501 等白银角色 ID 查不到，会导致“属性”列空白
                var attr = TrustSP.Services.Dps.Silver.SilverNameTable.Default.ElementOf((int)c.CharId)
                           ?? TrustSP.Services.Dps.DpsCharacterTable.GetAttribute(c.CharId)
                           ?? string.Empty;
                Characters.Add(new DpsCharacterRowVm
                {
                    Rank = i + 1,
                    CharId = (int)c.CharId,
                    Name = c.Name,
                    Attribute = attr,
                    AttributeIconPath = TrustSP.Helpers.Utils.DpsAttributeIconCatalog.Resolve(attr),
                    AvatarPath = TrustSP.Helpers.Utils.DpsAvatarCatalog.Resolve(c.CharId),
                    Damage = (long)c.Damage,
                    Hits = (int)c.Hits,
                    DamageText = DpsFormat.Damage(c.Damage, unit),
                    AvgDamageText = c.Hits > 0 ? DpsFormat.Damage((double)c.Damage / c.Hits, unit) : "0",
                    DpsText = DpsFormat.PerSecond(c.Damage, unit),
                    ShareText = total > 0 ? DpsFormat.Percent(c.Damage * 100.0 / total) : "0%",
                    BarRatio = c.Damage / max,
                });
            }

            // 承受页签（只有总量）
            TakenDamageText = DpsFormat.Damage(dto.TotalDamageTaken, unit);
            var sum = (double)dto.TotalDamage + dto.TotalDamageTaken;
            TakenOutRatio = sum > 0 ? dto.TotalDamage / sum : 0;
        }

        private void ApplyStatus(DpsCaptureStatusDto status)
        {
            IsRunning = string.Equals(status.Status, "running", StringComparison.OrdinalIgnoreCase);
            StatusText = status.Status switch
            {
                "running" => "抓包运行中",
                "starting" => "启动中…",
                "stopped" => "已停止",
                _ => status.Status,
            };
            ProfileText = status.Profile ?? string.Empty;
        }

        public void Dispose()
        {
            _core.BattleSummaryReceived -= OnSummaryReceived;
            _core.CaptureStatusReceived -= OnCaptureStatusReceived;
            _settings.DisplayChanged -= OnDisplayChanged;
        }
    }
}