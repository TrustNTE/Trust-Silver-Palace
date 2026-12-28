using System;
using CommunityToolkit.Mvvm.ComponentModel;
using TrustSP.Models.ScarletGambit;
using TrustSP.Services.Activities.ScarletGambit;

namespace TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit
{
    /// <summary>
    /// 回合快照展示 VM：只做界面展示字段映射，不包含任何计分/策略规则。
    /// </summary>
    public partial class RoundViewModel : ObservableObject
    {
        [ObservableProperty] private int _fieldId;
        [ObservableProperty] private int _roundIndex;
        [ObservableProperty] private double _targetScore;
        [ObservableProperty] private double _totalScore;
        [ObservableProperty] private double _needScore;
        [ObservableProperty] private int _handsRemaining;
        [ObservableProperty] private int _discardsRemaining;
        [ObservableProperty] private int _effectiveHandLimit;
        [ObservableProperty] private bool _roundWon;
        [ObservableProperty] private bool _roundEnded;
        [ObservableProperty] private string _handText = "—";
        [ObservableProperty] private string _reachabilityText = "—";
        [ObservableProperty] private string _lastDecisionSummary = "尚无决策";

        public string RoundText => FieldId <= 0 ? "未开始" : $"关卡 {FieldId} · 第 {RoundIndex} 回合";
        public string ScoreText => $"{TotalScore:0.##} / {TargetScore:0.##}";
        public string NeedText => $"{NeedScore:0.##}";
        public string HandsText => $"{HandsRemaining}";
        public string DiscardsText => $"{DiscardsRemaining}";
        public string LimitText => $"手牌上限 {EffectiveHandLimit} · 弃牌 {DiscardsRemaining}";
        public double ProgressPercent => TargetScore > 0 ? Math.Clamp(TotalScore / TargetScore * 100.0, 0, 100) : 0;

        public void Apply(ScarletRoundSnapshot s)
        {
            FieldId = s.FieldId;
            RoundIndex = s.RoundIndex;
            TargetScore = s.TargetScore;
            TotalScore = s.TotalScore;
            NeedScore = s.NeedScore;
            HandsRemaining = s.HandsRemaining;
            DiscardsRemaining = s.DiscardsRemaining;
            EffectiveHandLimit = s.EffectiveHandLimit;
            RoundWon = s.RoundWon;
            RoundEnded = s.RoundEnded;
            HandText = string.IsNullOrEmpty(s.HandText) ? "—" : s.HandText;
            ReachabilityText = string.IsNullOrEmpty(s.ReachabilityText) ? "—" : s.ReachabilityText;
            LastDecisionSummary = string.IsNullOrEmpty(s.LastDecisionSummary) ? "尚无决策" : s.LastDecisionSummary;

            OnPropertyChanged(nameof(RoundText));
            OnPropertyChanged(nameof(ScoreText));
            OnPropertyChanged(nameof(NeedText));
            OnPropertyChanged(nameof(HandsText));
            OnPropertyChanged(nameof(DiscardsText));
            OnPropertyChanged(nameof(LimitText));
            OnPropertyChanged(nameof(ProgressPercent));
        }
    }
}