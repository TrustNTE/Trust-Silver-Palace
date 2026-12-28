namespace TrustSP.Models.ScarletGambit
{
    /// <summary>
    /// 策略唯一对外入口。外部（RoundCoordinator）只调用 Decide，不接触候选枚举器、计分器与选择规则。
    /// 输入为不可变 PlayDecisionContext，输出为 PlayDecision（只含 CardId，不含屏幕坐标）。
    /// </summary>
    public sealed class PlayStrategyFacade
    {
        private readonly ScarletScoreCalculator _calculator;
        private readonly PlayCandidateGenerator _generator;
        private readonly ScarletStrategyOptions _options;

        public PlayStrategyFacade(ScarletScoreCalculator calculator, ScarletStrategyOptions? options = null)
        {
            _calculator = calculator ?? throw new ArgumentNullException(nameof(calculator));
            _options = options ?? new ScarletStrategyOptions();
            _generator = new PlayCandidateGenerator(_calculator);
        }

        public ScarletStrategyOptions Options => _options;

        public PlayDecision Decide(PlayDecisionContext ctx)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (ctx.State.HandCards.Count == 0)
                throw new InvalidOperationException("手牌为空，无法生成候选组合。");

            // 1) 候选枚举 + 完整识别/计分（Worst/Expected/Best 三口径）
            var candidates = _generator.Generate(ctx, _options);
            if (candidates.Count == 0)
                throw new InvalidOperationException("当前手牌没有合法的出牌候选。");

            // 2) 策略排序与选择
            var ranking = PlayPolicy.Rank(candidates, ctx);
            var chosen = ranking.Ordered[0];

            // 3) 目标可达性
            var evaluation = TargetEvaluator.Evaluate(ctx, candidates);

            // 4) 理由
            string reason = BuildReason(ranking, chosen, ctx, evaluation);

            // 5) 追踪记录
            var trace = DecisionTracer.Build(ctx, candidates, ranking.Ordered, chosen, reason, _options.TopCandidateCount);

            return new PlayDecision
            {
                SelectedCardIds = chosen.CardIds,
                HandType = chosen.HandType,
                ExpectedScore = chosen.ExpectedScore,
                MinScore = chosen.MinScore,
                MaxScore = chosen.MaxScore,
                GuaranteedClear = chosen.GuaranteedClear,
                PossibleClear = ctx.TotalScore + chosen.MaxScore >= ctx.TargetScore,
                ReachesTarget = ctx.TotalScore + chosen.ExpectedScore >= ctx.TargetScore,
                NeedAfterPlay = Math.Max(0, ctx.TargetScore - (ctx.TotalScore + chosen.ExpectedScore)),
                ClearProbability = chosen.ClearProbability,
                Reason = reason,
                StateVersion = ctx.StateVersion,
                Reachability = evaluation.Status,
                NeedBeforePlay = ctx.Need,
                HandsRemaining = ctx.HandsRemaining,
                MaxScoreThisHand = evaluation.MaxScoreThisHand,
                HasRandomness = chosen.HasRandomness,
                Ranking = ranking.Ordered.Take(_options.TopCandidateCount).ToList(),
                ScoreDetail = chosen.RepresentativeResult,
                Trace = trace,
            };
        }

        private static string BuildReason(PolicyRanking ranking, PlayCandidate chosen,
            PlayDecisionContext ctx, TargetEvaluation evaluation)
        {
            string handText = ScarletCardText.GetHandTypeName(chosen.HandType);
            var sb = new System.Text.StringBuilder();
            if (ctx.FocusHandType.HasValue)
            {
                sb.Append($"本局主牌型：{ScarletCardText.GetHandTypeName(ctx.FocusHandType.Value)}；");
                if (chosen.HandType != ctx.FocusHandType.Value)
                    sb.Append($"本手未用主牌型（当前最高分是 {handText}）；");
            }
            sb.Append(ranking.BranchReason).Append("。");
            switch (ranking.Branch)
            {
                case PlayPolicyBranch.GuaranteedClear:
                    sb.Append($"选择 {handText} 期望 {chosen.ExpectedScore:0.##}（保底 {chosen.MinScore:0.##}），可确定过线，过线后尚需 "
                              + $"{Math.Max(0, ctx.Need - chosen.MinScore):0.##}。");
                    break;
                case PlayPolicyBranch.PossibleClear:
                    sb.Append($"选择 {handText} 过线概率 {chosen.ClearProbability:P0}、期望 {chosen.ExpectedScore:0.##}"
                              + $"（范围 {chosen.MinScore:0.##}~{chosen.MaxScore:0.##}），出线后尚需 {chosen.NeedAfterPlay:0.##}。");
                    break;
                default:
                    sb.Append($"选择 {handText} 期望 {chosen.ExpectedScore:0.##}（保底 {chosen.MinScore:0.##}），"
                              + $"打完后缺口 {evaluation.GapAfterBestPlay:0.##}。");
                    break;
            }
            sb.Append($" 可达性：{ScarletCardText.GetReachabilityText(evaluation.Status)}");
            if (chosen.Growth.HasGrowth)
                sb.Append($"；成长：{chosen.Growth.Describe()}");
            return sb.ToString();
        }
    }
}