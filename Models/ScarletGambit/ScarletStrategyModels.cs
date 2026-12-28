using System.Globalization;
using System.Text;

namespace TrustSP.Models.ScarletGambit
{
    /// <summary>策略层配置项（不写死 UI 选牌上限）。</summary>
    public sealed class ScarletStrategyOptions
    {
        /// <summary>UI 单次选牌上限。当前以常见 5 张为准，可随实机确认调整；超过手牌数时自动取手牌数。</summary>
        public int MaxCardsPerPlay { get; set; } = 5;

        /// <summary>决策追踪中保留的候选数量（方案要求至少前十）。</summary>
        public int TopCandidateCount { get; set; } = 10;

        /// <summary>是否对每个候选都计算 Expected/Best 口径（关闭时只用 Worst，主要给低配/调试用）。</summary>
        public bool EvaluateAllRandomModes { get; set; } = true;
    }

    /// <summary>
    /// 策略唯一输入：某一时刻的不可变快照。构造时深拷贝底层状态，
    /// 之后外部修改手牌/知情者不会影响正在进行的决策。
    /// </summary>
    public sealed class PlayDecisionContext
    {
        public int FieldId { get; init; }
        public int RoundIndex { get; init; }
        /// <summary>状态版本号：每次重新识别手牌/刷新状态递增，执行前用于校验决策是否过期。</summary>
        public long StateVersion { get; init; }
        public double TargetScore { get; init; }
        public double TotalScore { get; init; }
        public int HandsRemaining { get; init; }
        public int DiscardsRemaining { get; init; }
        public int EffectiveHandLimit { get; init; }
        public int UiSelectionLimit { get; init; }
        public string RuleVersion { get; init; } = ScarletGambitConfig.RuleVersion;
        public string ConfigFingerprint { get; init; } = string.Empty;
        /// <summary>本局围绕的主牌型（由已持有 Buff、牌型等级与购买记录综合决定）。</summary>
        public HandType? FocusHandType { get; init; }
        public ScarletGambitConfig Config { get; init; } = null!;

        /// <summary>状态快照（构造后视为只读；需要模拟时调用 SimulateState 取克隆）。</summary>
        public ScarletGameState State { get; private init; } = null!;

        public IReadOnlyList<ScarletCard> Hand => State.HandCards;
        public IReadOnlyList<ScarletJoker> Jokers => State.Jokers;

        /// <summary>尚需分数：max(0, TargetScore - TotalScore)。</summary>
        public double Need => Math.Max(0, TargetScore - TotalScore);

        public static PlayDecisionContext Create(
            ScarletGambitConfig config,
            ScarletGameState state,
            ScarletStrategyOptions options,
            int fieldId,
            int roundIndex,
            long stateVersion,
            int effectiveHandLimit,
            HandType? focusHandType = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (state == null) throw new ArgumentNullException(nameof(state));

            // 深拷贝隔离：调用方之后对原 state 的任何修改都不影响快照
            var snapshot = state.Clone();
            return new PlayDecisionContext
            {
                Config = config,
                State = snapshot,
                FieldId = fieldId,
                RoundIndex = roundIndex,
                StateVersion = stateVersion,
                TargetScore = snapshot.TargetScore,
                TotalScore = snapshot.TotalScore,
                HandsRemaining = snapshot.HandsRemaining,
                DiscardsRemaining = snapshot.DiscardsRemaining,
                EffectiveHandLimit = effectiveHandLimit,
                UiSelectionLimit = options.MaxCardsPerPlay,
                ConfigFingerprint = config.ConfigFingerprint,
                FocusHandType = focusHandType,
            };
        }

        /// <summary>取一份可自由修改的模拟状态副本（手牌/知情者/牌堆均为深拷贝）。</summary>
        public ScarletGameState SimulateState() => State.Clone();

        /// <summary>按 CardId 找手牌，找不到返回 null。</summary>
        public ScarletCard? FindCard(string cardId)
        {
            foreach (var card in State.HandCards)
                if (string.Equals(card.Id, cardId, StringComparison.Ordinal)) return card;
            return null;
        }
    }

    /// <summary>单条成长变化（计分前后对比模拟状态得到）。</summary>
    public sealed class ScarletGrowthChange
    {
        public string Scope { get; init; } = string.Empty;   // Joker / HandLevel / Deck
        public int? JokerIndex { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Field { get; init; } = string.Empty;
        public double OldValue { get; init; }
        public double NewValue { get; init; }
        public double Delta => NewValue - OldValue;

        public override string ToString()
            => $"{Name}.{Field}: {OldValue:0.###}→{NewValue:0.###}";
    }

    /// <summary>本手带来的成长变化汇总；GrowthValue 只用于同分候选的并列裁决。</summary>
    public sealed class ScarletGrowthSummary
    {
        public IReadOnlyList<ScarletGrowthChange> Changes { get; init; } = Array.Empty<ScarletGrowthChange>();
        public double GrowthValue { get; init; }
        public bool HasGrowth => Changes.Count > 0;

        public string Describe()
        {
            if (Changes.Count == 0) return "无成长";
            return string.Join("；", Changes.Select(c => c.ToString()));
        }

        /// <summary>
        /// 对比计分前的基线状态与计分后的模拟状态。
        /// GrowthValue 权重：牌型等级 +1 记 50；倍率乘数增量 ×10；其余增量按绝对值累加。
        /// 仅用于策略同分时的偏好排序，不代表任何官方数值。
        /// </summary>
        public static ScarletGrowthSummary Diff(ScarletGameState before, ScarletGameState after)
        {
            var changes = new List<ScarletGrowthChange>();
            double value = 0;

            int jokerCount = Math.Min(before.Jokers.Count, after.Jokers.Count);
            for (int i = 0; i < jokerCount; i++)
            {
                var b = before.Jokers[i];
                var a = after.Jokers[i];
                string name = $"[{i}]{b.ConfigTypeName}";

                void Add(string field, double oldV, double newV, double weight = 1)
                {
                    if (Math.Abs(newV - oldV) < 1e-9) return;
                    changes.Add(new ScarletGrowthChange
                    {
                        Scope = "Joker", JokerIndex = i, Name = name, Field = field,
                        OldValue = oldV, NewValue = newV,
                    });
                    value += Math.Abs(newV - oldV) * weight;
                }

                Add("Chips", b.Chips, a.Chips);
                Add("Mult", b.Mult, a.Mult);
                Add("MultMultiplier", b.MultMultiplier, a.MultMultiplier, 10);
                Add("DestructCount", b.DestructCount, a.DestructCount);
                Add("EnhancedCardCount", b.EnhancedCardCount, a.EnhancedCardCount);
                Add("TotalPlayCount", b.TotalPlayCount, a.TotalPlayCount);
                Add("LuckyTriggerCount", b.LuckyTriggerCount, a.LuckyTriggerCount);
                Add("PendingNonScoring", b.PendingNonScoring, a.PendingNonScoring);
                Add("PendingFaceCards", b.PendingFaceCards, a.PendingFaceCards);
                Add("PendingRecover", b.PendingRecover, a.PendingRecover);
                Add("RoundBuff", b.RoundBuff, a.RoundBuff);
                Add("HandsPlayed", b.HandsPlayed, a.HandsPlayed);
                Add("LastHandType", b.LastHandType, a.LastHandType);
                Add("ChipsValue", b.ChipsValue, a.ChipsValue);
            }

            foreach (var kv in after.HandLevels)
            {
                int oldLv = before.HandLevels.TryGetValue(kv.Key, out int lv) ? lv : 1;
                if (kv.Value != oldLv)
                {
                    changes.Add(new ScarletGrowthChange
                    {
                        Scope = "HandLevel",
                        Name = ScarletCardText.GetHandTypeName(kv.Key),
                        Field = "Level",
                        OldValue = oldLv,
                        NewValue = kv.Value,
                    });
                    value += Math.Abs(kv.Value - oldLv) * 50;
                }
            }

            // 强化变化（Vampire 吞强化 / Magic 加 Buff）
            var beforeBuffs = before.HandCards.ToDictionary(c => c.Id, c => c.BuffType);
            foreach (var card in after.HandCards)
            {
                if (!beforeBuffs.TryGetValue(card.Id, out var oldBuff)) continue;
                if (oldBuff != card.BuffType)
                {
                    changes.Add(new ScarletGrowthChange
                    {
                        Scope = "Deck",
                        Name = card.Id,
                        Field = "BuffType",
                        OldValue = oldBuff.HasValue ? (int)oldBuff.Value : 0,
                        NewValue = card.BuffType.HasValue ? (int)card.BuffType.Value : 0,
                    });
                }
            }

            return new ScarletGrowthSummary { Changes = changes, GrowthValue = value };
        }
    }

    /// <summary>一个候选出牌组合的完整评估结果。</summary>
    public sealed class PlayCandidate
    {
        public IReadOnlyList<string> CardIds { get; init; } = Array.Empty<string>();
        public HandType HandType { get; init; }

        /// <summary>期望得分（随机效果按概率折算）。</summary>
        public double ExpectedScore { get; init; }
        /// <summary>保守得分：随机效果全部取最不利结果时的下限。</summary>
        public double MinScore { get; init; }
        /// <summary>理论上限：随机效果全部取最有利结果。</summary>
        public double MaxScore { get; init; }

        /// <summary>本手过线概率估计（0~1）。确定性候选为 0 或 1。</summary>
        public double ClearProbability { get; init; }

        public bool GuaranteedClear { get; init; }
        public bool PossibleClear { get; init; }
        public bool HasRandomness { get; init; }
        public bool Deterministic => !HasRandomness;

        /// <summary>出牌后的尚需分数（按期望得分估算）。</summary>
        public double NeedAfterPlay { get; init; }

        public ScarletGrowthSummary Growth { get; init; } = new();

        /// <summary>期望口径的代表计分明细，用于追踪回放。</summary>
        public ScoreResult? RepresentativeResult { get; init; }

        public int CardCount => CardIds.Count;

        public override string ToString()
            => $"{ScarletCardText.GetHandTypeName(HandType)} [{string.Join(",", CardIds)}] exp={ExpectedScore:0.##} min={MinScore:0.##} max={MaxScore:0.##} p={ClearProbability:0.##}";
    }

    /// <summary>策略唯一输出：只返回 CardId，不返回屏幕坐标。</summary>
    public sealed class PlayDecision
    {
        public IReadOnlyList<string> SelectedCardIds { get; init; } = Array.Empty<string>();
        public HandType HandType { get; init; }
        public double ExpectedScore { get; init; }
        public double MinScore { get; init; }
        public double MaxScore { get; init; }
        public bool GuaranteedClear { get; init; }
        public bool PossibleClear { get; init; }
        /// <summary>按期望得分计，本手打完后能否达到目标分。</summary>
        public bool ReachesTarget { get; init; }
        public double NeedAfterPlay { get; init; }
        public double ClearProbability { get; init; }
        public string Reason { get; init; } = string.Empty;
        public long StateVersion { get; init; }
        public ReachabilityStatus Reachability { get; init; }
        public double NeedBeforePlay { get; init; }
        public int HandsRemaining { get; init; }
        public double MaxScoreThisHand { get; init; }
        public bool HasRandomness { get; init; }
        public IReadOnlyList<PlayCandidate> Ranking { get; init; } = Array.Empty<PlayCandidate>();
        public ScoreResult? ScoreDetail { get; init; }
        public DecisionTraceRecord? Trace { get; init; }
    }

    /// <summary>一次决策的可回放记录（对应方案第六章"每次决策保留一条可回放记录"）。</summary>
    public sealed class DecisionTraceRecord
    {
        public string RuleVersion { get; init; } = string.Empty;
        public string ConfigFingerprint { get; init; } = string.Empty;
        public long StateVersion { get; init; }
        public int FieldId { get; init; }
        public int RoundIndex { get; init; }
        public double TargetScore { get; init; }
        public double TotalScore { get; init; }
        public double Need { get; init; }
        public int HandsRemaining { get; init; }
        public string HandText { get; init; } = string.Empty;
        public string JokerText { get; init; } = string.Empty;
        public string HandLevelText { get; init; } = string.Empty;
        public int TotalCandidateCount { get; init; }
        /// <summary>原始手牌识别置信度与原文（由 RoundCoordinator 补填）。</summary>
        public double RecognitionConfidence { get; set; }
        public string RecognitionRawText { get; set; } = string.Empty;
        public IReadOnlyList<PlayCandidate> TopCandidates { get; init; } = Array.Empty<PlayCandidate>();
        public IReadOnlyList<string> SelectedCardIds { get; init; } = Array.Empty<string>();
        public string Reason { get; init; } = string.Empty;

        // 以下字段由 RoundCoordinator 在对账后补填
        public string? ActualPlayedCardIds { get; set; }
        public double? PredictedScore { get; set; }
        public double? ActualScore { get; set; }
        public double? ReconciledTotalScore { get; set; }
        public int? ReconciledHandsRemaining { get; set; }
        public bool? ReconciledMatched { get; set; }

        public string ToSummaryText()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[决策] v{StateVersion} Field={FieldId} Round={RoundIndex} 规则={RuleVersion}/{ConfigFingerprint}");
            sb.AppendLine($"  状态: 累计={TotalScore:0.##} 目标={TargetScore:0.##} 尚需={Need:0.##} 剩余出牌={HandsRemaining}");
            sb.AppendLine($"  手牌: {HandText}");
            if (!string.IsNullOrEmpty(JokerText)) sb.AppendLine($"  知情者: {JokerText}");
            sb.AppendLine($"  候选总数: {TotalCandidateCount}");
            for (int i = 0; i < TopCandidates.Count; i++)
            {
                var c = TopCandidates[i];
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  #{i + 1} {c} 概率={c.ClearProbability:0.###} 成长={c.Growth.GrowthValue:0.##}"));
            }
            sb.AppendLine($"  选择: [{string.Join(",", SelectedCardIds)}] {Reason}");
            if (PredictedScore.HasValue)
                sb.AppendLine($"  预测得分={PredictedScore:0.##} 实际得分={(ActualScore.HasValue ? ActualScore.Value.ToString("0.##") : "?")} 对账={ReconciledMatched}");
            return sb.ToString();
        }
    }
}