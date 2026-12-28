using System;
using System.Collections.Generic;
using System.Linq;

namespace TrustSP.Models.ScarletGambit
{
    /// <summary>当前牌桌火漆印章对应的效果分类。</summary>
    public enum ScarletSealKind
    {
        Unknown,
        Empower,
        Upgrade,
        Gift,
        Stealth,
        Transmute,
        Chaos,
        Fear,
        Cunning,
        ConvertSpades,
        ConvertHearts,
        ConvertClubs,
        ConvertDiamonds,
        Disposable,
        Unsupported,
    }

    /// <summary>使用火漆时对一张手牌施加的临时变化。</summary>
    public sealed class ScarletSealCardChange
    {
        public string CardId { get; init; } = string.Empty;
        public PokerBuffType? BuffType { get; init; }
        public CardSuit? Suit { get; init; }
    }

    /// <summary>“这一手使用火漆能否直接收尾”的结论。</summary>
    public sealed class ScarletSealPlan
    {
        public bool ShouldUse { get; init; }
        public ScarletSealKind Kind { get; init; }
        public string SealName { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
        public IReadOnlyList<ScarletSealCardChange> Changes { get; init; } = Array.Empty<ScarletSealCardChange>();
        public double PredictedScore { get; init; }
        public HandType HandType { get; init; }
    }

    /// <summary>
    /// 火漆使用评估：只对能把当前回合“这一手直接打到目标分”的印章给出使用方案；
    /// 用了还差分的印章一律保留，避免把火漆浪费在高点数牌上。
    /// </summary>
    public static class ScarletSealPlanner
    {
        private static readonly string[] SealNameKeywords =
        {
            "赋权", "升格", "献礼", "熄迹", "炼金", "嬗变", "威慑", "矫饰",
            "趋光", "生息", "振翅", "结晶", "溢流", "衰变", "取悦", "裂变", "机遇", "枷锁",
        };

        public static ScarletSealKind ResolveKind(string? name, string? desc)
        {
            string n = (name ?? string.Empty).Trim();
            string d = desc ?? string.Empty;
            if (n.Length > 0)
            {
                foreach (string keyword in SealNameKeywords)
                {
                    if (string.Equals(n, keyword, StringComparison.Ordinal)) break;
                    if (keyword.StartsWith(n, StringComparison.Ordinal))
                        n = keyword;
                }
            }

            if (n.Contains("赋权", StringComparison.Ordinal) || d.Contains("重啸", StringComparison.Ordinal)) return ScarletSealKind.Empower;
            if (n.Contains("升格", StringComparison.Ordinal) || d.Contains("劫夺", StringComparison.Ordinal)) return ScarletSealKind.Upgrade;
            if (n.Contains("献礼", StringComparison.Ordinal) || d.Contains("献身", StringComparison.Ordinal)) return ScarletSealKind.Gift;
            if (n.Contains("熄迹", StringComparison.Ordinal) || d.Contains("蛰伏", StringComparison.Ordinal)) return ScarletSealKind.Stealth;
            if (n.Contains("炼金", StringComparison.Ordinal) || d.Contains("形变", StringComparison.Ordinal)) return ScarletSealKind.Transmute;
            if (n.Contains("嬗变", StringComparison.Ordinal) || d.Contains("混沌", StringComparison.Ordinal)) return ScarletSealKind.Chaos;
            if (n.Contains("威慑", StringComparison.Ordinal) || d.Contains("恐惧", StringComparison.Ordinal)) return ScarletSealKind.Fear;
            if (n.Contains("矫饰", StringComparison.Ordinal) || d.Contains("狡猾", StringComparison.Ordinal)) return ScarletSealKind.Cunning;

            if (n.Contains("趋光", StringComparison.Ordinal) || d.Contains("月牙", StringComparison.Ordinal)) return ScarletSealKind.ConvertSpades;
            if (n.Contains("生息", StringComparison.Ordinal) || d.Contains("蔷薇", StringComparison.Ordinal)) return ScarletSealKind.ConvertHearts;
            if (n.Contains("振翅", StringComparison.Ordinal) || d.Contains("羽毛", StringComparison.Ordinal)) return ScarletSealKind.ConvertClubs;
            if (n.Contains("结晶", StringComparison.Ordinal) || d.Contains("雪花", StringComparison.Ordinal)) return ScarletSealKind.ConvertDiamonds;

            if (n.Contains("溢流", StringComparison.Ordinal) || d.Contains("秘密线索数量加倍", StringComparison.Ordinal)
                || n.Contains("衰变", StringComparison.Ordinal) || d.Contains("摧毁", StringComparison.Ordinal))
                return ScarletSealKind.Disposable;

            if (n.Contains("取悦", StringComparison.Ordinal) || d.Contains("愉悦", StringComparison.Ordinal)
                || n.Contains("裂变", StringComparison.Ordinal) || d.Contains("复制", StringComparison.Ordinal)
                || n.Contains("机遇", StringComparison.Ordinal) || d.Contains("契机", StringComparison.Ordinal)
                || n.Contains("枷锁", StringComparison.Ordinal) || d.Contains("挟持", StringComparison.Ordinal))
                return ScarletSealKind.Unsupported;

            return ScarletSealKind.Unknown;
        }

        public static ScarletSealPlan Plan(PlayDecisionContext ctx, PlayDecision decision,
            string? name, string? desc, ScarletScoreCalculator calculator)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (decision == null) throw new ArgumentNullException(nameof(decision));
            if (calculator == null) throw new ArgumentNullException(nameof(calculator));

            ScarletSealKind kind = ResolveKind(name, desc);
            string sealName = string.IsNullOrWhiteSpace(name) ? kind.ToString() : name!;

            if (kind is ScarletSealKind.Unknown or ScarletSealKind.Disposable)
                return NoUse(kind, sealName, "该火漆不参与收尾评估");
            if (kind == ScarletSealKind.Unsupported)
                return NoUse(kind, sealName, "该火漆效果随机或非即时型，无法保证这一手收尾，保留");
            if (decision.ReachesTarget && decision.ExpectedScore >= ctx.Need - 1e-6)
                return NoUse(kind, sealName, "当前牌型已可收尾，保留火漆");

            var candidates = BuildCandidates(ctx, decision);
            PlanCandidate? best = null;
            foreach (var candidate in candidates)
            {
                var cards = ResolveCards(ctx, candidate.CardIds);
                if (cards.Count != candidate.CardIds.Count) continue;
                if (candidate.BaselineScore >= ctx.Need - 1e-6) continue;

                foreach (var trial in BuildTrials(ctx, candidate, cards, kind))
                {
                    var sim = ctx.SimulateState();
                    foreach (var change in trial.Changes)
                    {
                        var card = sim.HandCards.FirstOrDefault(c => string.Equals(c.Id, change.CardId, StringComparison.Ordinal));
                        if (card == null) continue;
                        if (change.BuffType.HasValue) card.BuffType = change.BuffType.Value;
                        if (change.Suit.HasValue) card.Suit = change.Suit.Value;
                    }

                    var playCards = new List<ScarletCard>();
                    bool allFound = true;
                    foreach (string id in trial.CardIds)
                    {
                        var card = sim.HandCards.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.Ordinal));
                        if (card == null) { allFound = false; break; }
                        playCards.Add(card);
                    }
                    if (!allFound || playCards.Count == 0) continue;

                    ScoreResult result;
                    try
                    {
                        result = calculator.Calculate(sim, playCards, ScarletRandomMode.Expected);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!result.Valid) continue;
                    if (result.FinalScore < ctx.Need - 1e-6) continue;
                    if (result.FinalScore <= candidate.BaselineScore + 1e-6) continue;
                    if (best != null && result.FinalScore <= best.PredictedScore + 1e-6) continue;

                    best = new PlanCandidate
                    {
                        HandType = result.HandType,
                        PredictedScore = result.FinalScore,
                        Changes = trial.Changes,
                        Reason = $"使用后本手预计 {result.FinalScore:0.##} ≥ 目标所需 {ctx.Need:0.##}",
                    };
                }
            }

            if (best == null)
                return NoUse(kind, sealName, $"没有能让这一手直接达到 {ctx.Need:0.##} 分的方案，保留火漆");

            return new ScarletSealPlan
            {
                ShouldUse = true,
                Kind = kind,
                SealName = sealName,
                Reason = best.Reason,
                Changes = best.Changes,
                PredictedScore = best.PredictedScore,
                HandType = best.HandType,
            };
        }

        private static ScarletSealPlan NoUse(ScarletSealKind kind, string sealName, string reason)
            => new()
            {
                ShouldUse = false,
                Kind = kind,
                SealName = sealName,
                Reason = reason,
            };

        private static List<PlanCandidate> BuildCandidates(PlayDecisionContext ctx, PlayDecision decision)
        {
            var list = new List<PlanCandidate>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void Add(IReadOnlyList<string> ids, double baseline)
            {
                if (ids == null || ids.Count == 0) return;
                string key = string.Join(",", ids);
                if (!seen.Add(key)) return;
                list.Add(new PlanCandidate
                {
                    CardIds = ids.ToList(),
                    BaselineScore = baseline,
                });
            }

            foreach (var candidate in decision.Ranking ?? Array.Empty<PlayCandidate>())
                Add(candidate.CardIds, candidate.ExpectedScore);
            Add(decision.SelectedCardIds, decision.ExpectedScore);
            return list.Take(8).ToList();
        }

        private static List<ScarletCard> ResolveCards(PlayDecisionContext ctx, IReadOnlyList<string> ids)
        {
            var cards = new List<ScarletCard>();
            foreach (string id in ids)
            {
                var card = ctx.FindCard(id);
                if (card == null) return new List<ScarletCard>();
                cards.Add(card);
            }
            return cards;
        }

        private static IEnumerable<Trial> BuildTrials(PlayDecisionContext ctx, PlanCandidate candidate,
            List<ScarletCard> cards, ScarletSealKind kind)
        {
            switch (kind)
            {
                case ScarletSealKind.Empower:
                    return TwoTargetTrials(candidate, cards, PokerBuffType.MultCard);
                case ScarletSealKind.Upgrade:
                    return TwoTargetTrials(candidate, cards, PokerBuffType.BonusCard);
                case ScarletSealKind.Gift:
                    return OneTargetTrials(candidate, cards, PokerBuffType.GlassCard);
                case ScarletSealKind.Transmute:
                    return OneTargetTrials(candidate, cards, PokerBuffType.WildCard);
                case ScarletSealKind.Chaos:
                    return OneTargetTrials(candidate, cards, PokerBuffType.StoneCard);
                case ScarletSealKind.Fear:
                    // 游戏内恐惧为 +50 chips；这里用 BonusCard 的 +30 做保守估算，够收尾再用。
                    return OneTargetTrials(candidate, cards, PokerBuffType.BonusCard);
                case ScarletSealKind.Cunning:
                    // 游戏内狡猾为 +10 mult；这里用 MultCard 的 +4 做保守估算，够收尾再用。
                    return OneTargetTrials(candidate, cards, PokerBuffType.MultCard);
                case ScarletSealKind.Stealth:
                    return HeldCardTrials(ctx, candidate);
                case ScarletSealKind.ConvertSpades:
                    return ConvertTrials(candidate, cards, CardSuit.Spades);
                case ScarletSealKind.ConvertHearts:
                    return ConvertTrials(candidate, cards, CardSuit.Hearts);
                case ScarletSealKind.ConvertClubs:
                    return ConvertTrials(candidate, cards, CardSuit.Clubs);
                case ScarletSealKind.ConvertDiamonds:
                    return ConvertTrials(candidate, cards, CardSuit.Diamonds);
                default:
                    return Enumerable.Empty<Trial>();
            }
        }

        private static IEnumerable<Trial> TwoTargetTrials(PlanCandidate candidate, List<ScarletCard> cards,
            PokerBuffType buffType)
        {
            if (cards.Count < 2) yield break;
            var eligible = Enumerable.Range(0, cards.Count)
                .Where(i => !cards[i].BuffType.HasValue)
                .ToList();
            if (eligible.Count < 2) yield break;

            for (int a = 0; a < eligible.Count; a++)
            {
                for (int b = a + 1; b < eligible.Count; b++)
                {
                    var i = eligible[a];
                    var j = eligible[b];
                    yield return new Trial
                    {
                        CardIds = candidate.CardIds,
                        Changes = new[]
                        {
                            new ScarletSealCardChange { CardId = cards[i].Id, BuffType = buffType },
                            new ScarletSealCardChange { CardId = cards[j].Id, BuffType = buffType },
                        },
                    };
                }
            }
        }

        private static IEnumerable<Trial> OneTargetTrials(PlanCandidate candidate, List<ScarletCard> cards,
            PokerBuffType buffType)
        {
            foreach (var card in cards)
            {
                if (card.BuffType.HasValue) continue;
                yield return new Trial
                {
                    CardIds = candidate.CardIds,
                    Changes = new[]
                    {
                        new ScarletSealCardChange { CardId = card.Id, BuffType = buffType },
                    },
                };
            }
        }

        private static IEnumerable<Trial> HeldCardTrials(PlayDecisionContext ctx, PlanCandidate candidate)
        {
            var played = new HashSet<string>(candidate.CardIds, StringComparer.Ordinal);
            foreach (var card in ctx.Hand)
            {
                if (played.Contains(card.Id) || card.BuffType.HasValue) continue;
                yield return new Trial
                {
                    CardIds = candidate.CardIds,
                    Changes = new[]
                    {
                        new ScarletSealCardChange { CardId = card.Id, BuffType = PokerBuffType.SteelCard },
                    },
                };
            }
        }

        private static IEnumerable<Trial> ConvertTrials(PlanCandidate candidate, List<ScarletCard> cards,
            CardSuit targetSuit)
        {
            var convertible = Enumerable.Range(0, cards.Count)
                .Where(i => cards[i].Suit != targetSuit && cards[i].BuffType != PokerBuffType.WildCard)
                .ToList();
            if (convertible.Count == 0) yield break;

            int maxTargets = Math.Min(3, convertible.Count);
            for (int size = 1; size <= maxTargets; size++)
            {
                foreach (var combo in Combinations(convertible, size))
                {
                    yield return new Trial
                    {
                        CardIds = candidate.CardIds,
                        Changes = combo.Select(i => new ScarletSealCardChange
                        {
                            CardId = cards[i].Id,
                            Suit = targetSuit,
                        }).ToArray(),
                    };
                }
            }
        }

        private static IEnumerable<List<int>> Combinations(List<int> source, int size)
        {
            var buffer = new int[size];
            return Recursive(0, 0);

            IEnumerable<List<int>> Recursive(int start, int depth)
            {
                if (depth == size)
                {
                    yield return buffer.ToList();
                    yield break;
                }
                for (int i = start; i <= source.Count - (size - depth); i++)
                {
                    buffer[depth] = source[i];
                    foreach (var next in Recursive(i + 1, depth + 1))
                        yield return next;
                }
            }
        }

        private sealed class PlanCandidate
        {
            public IReadOnlyList<string> CardIds { get; init; } = Array.Empty<string>();
            public double BaselineScore { get; init; }
            public HandType HandType { get; set; }
            public double PredictedScore { get; set; }
            public IReadOnlyList<ScarletSealCardChange> Changes { get; set; } = Array.Empty<ScarletSealCardChange>();
            public string Reason { get; set; } = string.Empty;
        }

        private sealed class Trial
        {
            public IReadOnlyList<string> CardIds { get; init; } = Array.Empty<string>();
            public IReadOnlyList<ScarletSealCardChange> Changes { get; init; } = Array.Empty<ScarletSealCardChange>();
        }
    }
}