using System;
using System.Collections.Generic;
using System.Linq;

namespace TrustSP.Models.ScarletGambit
{
    /// <summary>
    /// 回合账本：只根据"已确认的操作"更新累计分、剩余出牌次数、牌堆与成长状态。
    /// 每次状态变化递增 StateVersion，旧版本决策执行前会被拒绝。
    /// </summary>
    public sealed class ScarletLedger
    {
        public ScarletGameState State { get; private set; } = new();
        public int FieldId { get; private set; }
        public int RoundIndex { get; private set; }
        public long StateVersion { get; private set; }
        public bool RoundEnded { get; private set; }
        public bool RoundWon { get; private set; }

        public event Action? StateChanged;

        public ScarletLedger()
        {
            State = new ScarletGameState();
        }

        /// <summary>清空账本（重新开始自动任务/切换对局时调用）。</summary>
        public void Reset()
        {
            State = new ScarletGameState();
            FieldId = 0;
            RoundIndex = 0;
            StateVersion = 0;
            RoundEnded = false;
            RoundWon = false;
            StateChanged?.Invoke();
        }

        /// <summary>开始/重置一个回合：新回合累计分归零，目标分按 FieldID+RoundIndex 查表或由界面提供。</summary>
        public void InitializeRound(int fieldId, int roundIndex, double targetScore, ScarletGameState initialState)
        {
            State = initialState.Clone();
            State.TargetScore = targetScore;
            State.TotalScore = 0;
            State.LastScoreAchieved = 0;
            FieldId = fieldId;
            RoundIndex = roundIndex;
            RoundEnded = false;
            RoundWon = false;
            StateVersion++;
            StateChanged?.Invoke();
        }

        public void BumpVersion()
        {
            StateVersion++;
            StateChanged?.Invoke();
        }

        /// <summary>结算画面只给出胜负、不给精确分数时，直接锁定回合终态。</summary>
        public void MarkRoundEnded(bool won)
        {
            RoundWon = won;
            RoundEnded = true;
            StateVersion++;
            StateChanged?.Invoke();
        }

        /// <summary>用最新识别结果替换手牌快照（同一回合内重新识别/补牌后调用）。</summary>
        public void ApplyHandSnapshot(IReadOnlyList<ScarletCard> handCards)
        {
            State.HandCards.Clear();
            foreach (var c in handCards)
                State.HandCards.Add(c.Clone());
            StateVersion++;
            StateChanged?.Invoke();
        }

        /// <summary>当前有效手牌上限 = 配置基础值 + 知情者修正（动态计算，不写死）。</summary>
        public int ComputeEffectiveHandLimit(ScarletGambitConfig config)
        {
            int limit = config.GameConstants.HandLimit;
            foreach (var j in State.Jokers)
                limit += j.GetHandLimitModifier();
            return Math.Max(1, limit);
        }

        /// <summary>
        /// 应用一手已确认的出牌结果。
        /// simulatedAfterScoring：出牌计分后模拟得到的状态（携带成长后的知情者、牌型等级、卡牌强化变化）。
        /// actualScore：实机/结果对账得到的本次得分；累计分与次数只按确认值更新。
        /// </summary>
        public void ApplyConfirmedPlay(PlayDecision decision, ScarletGameState simulatedAfterScoring, double actualScore)
        {
            var playedIds = new HashSet<string>(decision.SelectedCardIds, StringComparer.Ordinal);

            // 1) 成长状态：知情者与牌型等级来自计分模拟结果（确定性候选与实际一致）
            State.Jokers.Clear();
            foreach (var j in simulatedAfterScoring.Jokers)
                State.Jokers.Add(j);

            State.HandLevels.Clear();
            foreach (var kv in simulatedAfterScoring.HandLevels)
                State.HandLevels[kv.Key] = kv.Value;

            // 2) 卡牌强化变化（Vampire 吞强化 / Magic 加强化 / 玻璃破碎标记）按 CardId 回写
            var simCards = simulatedAfterScoring.HandCards.ToDictionary(c => c.Id, c => c, StringComparer.Ordinal);
            foreach (var card in State.HandCards)
            {
                if (!simCards.TryGetValue(card.Id, out var updated)) continue;
                card.BuffType = updated.BuffType;
                card.BuffValue = updated.BuffValue;
                card.Edition = updated.Edition;
                card.IsBroken = updated.IsBroken;
                card.ExtraBonus = updated.ExtraBonus;
            }

            // 3) 已打出的牌离开手牌进入已打出牌堆
            var stillInHand = new List<ScarletCard>();
            foreach (var card in State.HandCards)
            {
                if (playedIds.Contains(card.Id))
                    State.PlayedCards.Add(card);
                else
                    stillInHand.Add(card);
            }
            State.HandCards.Clear();
            State.HandCards.AddRange(stillInHand);

            // 4) 分数与次数
            State.TotalScore += actualScore;
            State.LastScoreAchieved = actualScore;
            if (State.HandsRemaining > 0) State.HandsRemaining--;

            if (State.TotalScore >= State.TargetScore - 1e-9)
            {
                RoundWon = true;
                RoundEnded = true;
            }
            else if (State.HandsRemaining <= 0)
            {
                RoundEnded = true;
            }

            StateVersion++;
            StateChanged?.Invoke();
        }

        /// <summary>
        /// 字段级对账：账本值与界面读数冲突时按字段置信度分别处理。
        /// 置信度不足 → 保留账本值；置信度足够且不一致 → 采纳界面值并记录冲突。
        /// 返回最终采用的值，note 为 null 表示无冲突。
        /// </summary>
        public static double ReconcileField(string fieldName, double ledgerValue, double observedValue,
            double confidence, double confidenceThreshold, out string? note)
        {
            note = null;
            const double eps = 1e-6;
            if (Math.Abs(ledgerValue - observedValue) <= eps) return ledgerValue;

            if (confidence < confidenceThreshold)
            {
                note = $"[对账] {fieldName} 界面读数 {observedValue} 与账本 {ledgerValue} 不一致，但置信度 {confidence:P0} 低于阈值，保留账本值";
                return ledgerValue;
            }

            note = $"[对账] {fieldName} 界面读数 {observedValue} 与账本 {ledgerValue} 不一致，置信度 {confidence:P0}，采纳界面值";
            return observedValue;
        }

        /// <summary>把经过字段级对账的界面回合读数写回账本（不改动手牌）。</summary>
        public void ApplyCardModification(string cardId, PokerBuffType? buffType, CardSuit? suit)
        {
            var card = State.HandCards.FirstOrDefault(c => string.Equals(c.Id, cardId, StringComparison.Ordinal));
            if (card == null) return;
            if (buffType.HasValue) card.BuffType = buffType.Value;
            if (suit.HasValue) card.Suit = suit.Value;
            StateVersion++;
            StateChanged?.Invoke();
        }

        public void ApplyUiState(int uiTotalScore, int uiHandsRemaining, double uiTargetScore, bool uiRoundWon)
        {
            if (Math.Abs(State.TotalScore - uiTotalScore) > 1e-6 || State.HandsRemaining != uiHandsRemaining
                || Math.Abs(State.TargetScore - uiTargetScore) > 1e-6)
            {
                State.TotalScore = uiTotalScore;
                State.HandsRemaining = uiHandsRemaining;
                State.TargetScore = uiTargetScore;
                StateVersion++;
                StateChanged?.Invoke();
            }

            if (uiRoundWon && State.TotalScore >= State.TargetScore - 1e-9)
            {
                RoundWon = true;
                RoundEnded = true;
            }
            else if (State.HandsRemaining <= 0)
            {
                RoundEnded = true;
            }
        }
    }
}