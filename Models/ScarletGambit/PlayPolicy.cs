namespace TrustSP.Models.ScarletGambit
{
    public enum PlayPolicyBranch
    {
        GuaranteedClear,
        PossibleClear,
        NoClearThisHand,
    }

    public sealed class PolicyRanking
    {
        public IReadOnlyList<PlayCandidate> Ordered { get; init; } = Array.Empty<PlayCandidate>();
        public PlayPolicyBranch Branch { get; init; }
        public string BranchReason { get; init; } = string.Empty;
    }

    /// <summary>
    /// "目标约束下的最高分策略"：
    /// 1) 存在确定过线（保守下限即可过线）：在这些组合里选期望得分最高，同分比成长收益；
    /// 2) 否则存在可能过线：先比过线概率，再比期望得分，再比成长（最后一手天然优先过线概率）；
    /// 3) 本手无法过线：选期望最高，同分依次比下限更高、随机性更低、成长更高、操作更简单（牌更少）。
    /// 任何情况下都不会为了成长而放弃已能完成的过线。
    /// </summary>
    public static class PlayPolicy
    {
        public static PolicyRanking Rank(IReadOnlyList<PlayCandidate> candidates, PlayDecisionContext ctx)
        {
            if (candidates.Count == 0)
                return new PolicyRanking();

            double bestExpected = candidates.Max(c => c.ExpectedScore);
            bool FocusViable(PlayCandidate c)
                => ctx.FocusHandType.HasValue
                   && c.HandType == ctx.FocusHandType.Value
                   && c.ExpectedScore >= bestExpected * 0.80 - 1e-6;

            var guaranteed = candidates.Where(c => c.GuaranteedClear).ToList();
            if (guaranteed.Count > 0)
            {
                var ordered = guaranteed
                    .OrderByDescending(FocusViable)
                    .ThenByDescending(c => c.ExpectedScore)
                    .ThenByDescending(c => c.Growth.GrowthValue)
                    .ThenByDescending(c => c.MinScore)
                    .ThenBy(c => c.CardCount)
                    .ToList();
                return new PolicyRanking
                {
                    Ordered = ordered,
                    Branch = PlayPolicyBranch.GuaranteedClear,
                    BranchReason = "存在确定过线组合：优先在这些组合中选期望得分最高者，同分比成长收益",
                };
            }

            double need = ctx.Need;
            var possible = candidates.Where(c => ctx.TotalScore + c.MaxScore >= ctx.TargetScore).ToList();
            if (possible.Count > 0)
            {
                var ordered = possible
                    .OrderByDescending(c => c.ClearProbability)
                    .ThenByDescending(FocusViable)
                    .ThenByDescending(c => c.ExpectedScore)
                    .ThenByDescending(c => c.Growth.GrowthValue)
                    .ThenByDescending(c => c.MinScore)
                    .ThenBy(c => c.CardCount)
                    .ToList();
                string lastHandNote = ctx.HandsRemaining <= 1 ? "（最后一手：优先过线概率）" : string.Empty;
                return new PolicyRanking
                {
                    Ordered = ordered,
                    Branch = PlayPolicyBranch.PossibleClear,
                    BranchReason = $"没有确定过线组合，但存在可能过线组合：先比过线概率，再比期望得分{lastHandNote}",
                };
            }

            var noClear = candidates
                .OrderByDescending(FocusViable)
                .ThenByDescending(c => c.ExpectedScore)
                .ThenByDescending(c => c.MinScore)
                .ThenBy(c => c.HasRandomness ? 1 : 0)
                .ThenByDescending(c => c.Growth.GrowthValue)
                .ThenBy(c => c.CardCount)
                .ToList();
            return new PolicyRanking
            {
                Ordered = noClear,
                Branch = PlayPolicyBranch.NoClearThisHand,
                BranchReason = $"本手无法过线（尚需 {need:0.##}）：选期望得分最高，同分依次比下限、随机性、成长收益与操作简单度",
            };
        }
    }
}