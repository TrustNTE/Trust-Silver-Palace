using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>手牌/出牌区模板识别阈值配置（按实机截图微调）。</summary>
    public sealed class ScarletHandRecognitionOptions
    {
        /// <summary>点数模板最低匹配分。</summary>
        public double MinRankScore { get; set; } = 0.62;

        /// <summary>花色模板最低匹配分。</summary>
        public double MinSuitScore { get; set; } = 0.60;

        /// <summary>点数与花色都低于该值时视为空槽位（未发满/已打空）。</summary>
        public double EmptySlotScore { get; set; } = 0.30;

        /// <summary>是否允许手牌尾部存在空槽位（手牌数少于 8 张时）。</summary>
        public bool AllowTrailingEmptySlots { get; set; } = true;
    }

    /// <summary>
    /// 实机手牌/出牌区识别器（单独文件）：
    /// - 手牌按 8~13 张动态布局（含特权/守财奴/Argos 加手牌上限）识别；选中抬起的牌在低分槽位向上扩展重试；
    /// - 手牌点数用 two_Small~Ace_Small，花色同时兼容 Small/Small_1/Big/Big_1；
    /// - 出牌区 8 槽位用 two_Big~Ace_Big 点数模板 + 大图花色模板识别，用于出牌后对账；
    /// - 点数/花色全部走模板匹配，不走 OCR；
    /// - 识别不确定时给出低置信度快照，由 RoundCoordinator 重新截图，不把低置信结果交给策略。
    /// CardId 用槽位号 H1~H13 / P1~P8，保证同花色点数的牌也能区分，出牌前再由执行器映射最新坐标。
    /// </summary>
    public sealed class ScarletHandCardRecognizer : IScarletHandCardRecognizer
    {
        private static readonly (string Template, int Number)[] HandPointTemplates =
        {
            ("two_Small", 2), ("three_Small", 3), ("four_Small", 4), ("five_Small", 5),
            ("six_Small", 6), ("seven_Small", 7), ("eight_Small", 8), ("nine_Small", 9),
            ("Ten_Small", 10), ("Jack_Small", 11), ("Queen_Small", 12), ("King_Small", 13),
            ("Ace_Small", 1),
        };

        private static readonly (string Template, int Number)[] PlayedPointTemplates =
        {
            ("two_Big", 2), ("three_Big", 3), ("four_Big", 4), ("five_Big", 5),
            ("six_Big", 6), ("seven_Big", 7), ("eight_Big", 8), ("nine_Big", 9),
            ("Ten_Big", 10), ("Jack_Big", 11), ("Queen_Big", 12), ("King_Big", 13),
            ("Ace_Big", 1),
        };

        // 资源文件花色名与游戏逻辑花色枚举的映射：红桃 Rose / 梅花 Feather / 方块 Snowflake / 黑桃 Moon。
        private static readonly (string Prefix, CardSuit Suit)[] SuitGroups =
        {
            ("Feather", CardSuit.Clubs),
            ("Moon", CardSuit.Spades),
            ("Snowflake", CardSuit.Diamonds),
            ("Rose", CardSuit.Hearts),
        };

        private static readonly string[] HandSuitSuffixes = { "Small", "Small_1", "Big", "Big_1" };
        private static readonly string[] PlayedSuitSuffixes = { "Big", "Big_1" };

        /// <summary>手牌选中/悬停时整张牌会向上抬起约 45~60px，低分槽位向上扩展搜索范围。</summary>
        public int RaisedCardSearchOffset { get; set; } = 64;

        private readonly IScarletScreenGateway _screen;
        private readonly ScarletGambitTemplateBank _bank;
        private readonly ScarletHandRecognitionOptions _options;

        public ScarletHandCardRecognizer(
            IScarletScreenGateway screen,
            ScarletGambitTemplateBank bank,
            ScarletHandRecognitionOptions? options = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _options = options ?? new ScarletHandRecognitionOptions();
        }

        public ScarletHandRecognitionOptions Options => _options;

        public async Task<HandRecognitionSnapshot> RecognizeAsync(CancellationToken ct)
        {
            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty())
            {
                return new HandRecognitionSnapshot
                {
                    HandConfidence = 0,
                    MinCardConfidence = 0,
                    RawText = "截图失败",
                    CapturedAt = DateTime.Now,
                };
            }

            return RecognizeHand(frame);
        }

        /// <summary>
        /// 手牌识别纯函数：先按 8~13 张候选布局做点数预检，选出最吻合的卡位间距，再做完整点数+花色识别。
        /// 拿到“特权/守财奴/Argos”后手牌会从 8 张变 9~13 张，卡位会整体收窄，不能继续套固定 8 槽 ROI。
        /// </summary>
        public HandRecognitionSnapshot RecognizeHand(Mat frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));

            Mat gray = ScarletGambitTemplateBank.EnsureGray(frame, out bool converted);
            try
            {
                int bestCount = ScarletGambitLayout.HandSlotCount;
                double bestScore = -1;
                for (int count = ScarletGambitLayout.HandSlotCount; count <= ScarletGambitLayout.MaxHandSlotCount; count++)
                {
                    var (pointRois, _) = ScarletGambitLayout.GetHandSlotRois(count);
                    double score = EvaluateRankLayout(gray, pointRois, count);
                    if (score > bestScore + 1e-6)
                    {
                        bestScore = score;
                        bestCount = count;
                    }
                }

                // 全部布局点数都不稳定时回退标准 8 槽，由调用方看到低置信快照后重截。
                if (bestScore < _options.MinRankScore)
                    bestCount = ScarletGambitLayout.HandSlotCount;

                var (points, suits) = ScarletGambitLayout.GetHandSlotRois(bestCount);
                return RecognizeSlots(gray, points, suits, HandPointTemplates, HandSuitSuffixes, "H",
                    allowRaisedCard: true);
            }
            finally
            {
                if (converted) gray.Dispose();
            }
        }

        /// <summary>出牌区识别：与手牌相同的 8 槽位结构，模板换为 Big 版本，仅用于出牌结果核对。</summary>
        public HandRecognitionSnapshot RecognizePlayed(Mat frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            return RecognizeSlots(frame, ScarletGambitLayout.PlayedPointRois, ScarletGambitLayout.PlayedSuitRois,
                PlayedPointTemplates, PlayedSuitSuffixes, "P", allowRaisedCard: false);
        }

        /// <summary>把实际打出的牌与策略选择的牌按点数+花色做多重集比对。</summary>
        public static bool VerifyPlayedMatches(IEnumerable<ScarletCard> expected,
            IEnumerable<RecognizedHandCard> actual, out string error)
        {
            error = string.Empty;
            var expectedList = expected.ToList();
            var actualList = actual.ToList();

            if (expectedList.Count == 0)
            {
                if (actualList.Count == 0) return true;
                error = $"预期未出牌，但出牌区识别到 {actualList.Count} 张";
                return false;
            }

            var remaining = actualList.Select(c => (c.Number, c.Suit)).ToList();
            foreach (var card in expectedList)
            {
                int idx = remaining.FindIndex(c => c.Number == card.Number && c.Suit == card.Suit);
                if (idx < 0)
                {
                    error = $"出牌区缺少 {card.GetFullName()}（预期 {expectedList.Count} 张，实际 {actualList.Count} 张）";
                    return false;
                }
                remaining.RemoveAt(idx);
            }

            if (remaining.Count > 0)
            {
                error = $"出牌区多出 {remaining.Count} 张未预期的牌";
                return false;
            }

            return true;
        }

        /// <summary>
        /// 仅用点数模板评估某个张数布局是否吻合：必须恰好识别出 expectedCount 张且每张点数都过阈值，
        /// 否则返回 0，避免把相邻牌的半截数字误当成有效卡位。
        /// </summary>
        private double EvaluateRankLayout(Mat gray, ScarletRoi[] pointRois, int expectedCount)
        {
            double minScore = 1;
            int filled = 0;
            bool seenEmpty = false;
            foreach (var roi in pointRois)
            {
                double best = 0;
                foreach (var (template, _) in HandPointTemplates)
                    best = Math.Max(best, _bank.MatchInRoi(gray, template, roi, out _));

                if (best < _options.EmptySlotScore)
                {
                    seenEmpty = true;
                    continue;
                }
                if (seenEmpty || best < _options.MinRankScore) return 0;

                filled++;
                minScore = Math.Min(minScore, best);
            }
            return filled == expectedCount ? minScore : 0;
        }

        private HandRecognitionSnapshot RecognizeSlots(
            Mat frame,
            ScarletRoi[] pointRois,
            ScarletRoi[] suitRois,
            (string Template, int Number)[] pointTemplates,
            string[] suitSuffixes,
            string idPrefix,
            bool allowRaisedCard = false)
        {
            Mat gray = ScarletGambitTemplateBank.EnsureGray(frame, out bool converted);
            try
            {
                var cards = new List<RecognizedHandCard>();
                bool ambiguous = false;
                bool seenEmpty = false;

                int slots = Math.Min(pointRois.Length, suitRois.Length);
                for (int i = 0; i < slots; i++)
                {
                    double rankScore = 0;
                    string rankName = string.Empty;
                    int number = 0;
                    foreach (var (template, n) in pointTemplates)
                    {
                        double s = _bank.MatchInRoi(gray, template, pointRois[i], out _);
                        if (s > rankScore || string.IsNullOrEmpty(rankName))
                        {
                            rankScore = s;
                            rankName = template;
                            number = n;
                        }
                    }

                    double suitScore = 0;
                    string suitName = string.Empty;
                    CardSuit suit = CardSuit.Spades;
                    foreach (var (prefix, candidateSuit) in SuitGroups)
                    {
                        foreach (string suffix in suitSuffixes)
                        {
                            string template = $"{prefix}_{suffix}";
                            if (!_bank.HasTemplate(template)) continue;
                            double s = _bank.MatchInRoi(gray, template, suitRois[i], out _);
                            if (s > suitScore || string.IsNullOrEmpty(suitName))
                            {
                                suitScore = s;
                                suitName = template;
                                suit = candidateSuit;
                            }
                        }
                    }

                    // 手牌被选中会整张抬起：原 ROI 只截到下半截，向上扩展再匹配一次（真空白槽不触发，避免误检）。
                    bool looksEmptyInitially = rankScore < _options.EmptySlotScore && suitScore < _options.EmptySlotScore;
                    if (allowRaisedCard && !looksEmptyInitially
                        && (rankScore < _options.MinRankScore || suitScore < _options.MinSuitScore))
                    {
                        var raisedPointRoi = new ScarletRoi(
                            pointRois[i].X1, Math.Max(0, pointRois[i].Y1 - RaisedCardSearchOffset),
                            pointRois[i].X2, pointRois[i].Y2);
                        foreach (var (template, n) in pointTemplates)
                        {
                            double s = _bank.MatchInRoi(gray, template, raisedPointRoi, out _);
                            if (s > rankScore)
                            {
                                rankScore = s;
                                rankName = template;
                                number = n;
                            }
                        }

                        var raisedSuitRoi = new ScarletRoi(
                            suitRois[i].X1, Math.Max(0, suitRois[i].Y1 - RaisedCardSearchOffset),
                            suitRois[i].X2, suitRois[i].Y2);
                        foreach (var (prefix, candidateSuit) in SuitGroups)
                        {
                            foreach (string suffix in suitSuffixes)
                            {
                                string template = $"{prefix}_{suffix}";
                                if (!_bank.HasTemplate(template)) continue;
                                double s = _bank.MatchInRoi(gray, template, raisedSuitRoi, out _);
                                if (s > suitScore)
                                {
                                    suitScore = s;
                                    suitName = template;
                                    suit = candidateSuit;
                                }
                            }
                        }
                    }

                    bool rankOk = rankScore >= _options.MinRankScore;
                    bool suitOk = suitScore >= _options.MinSuitScore;
                    bool looksEmpty = rankScore < _options.EmptySlotScore && suitScore < _options.EmptySlotScore;

                    if (looksEmpty && _options.AllowTrailingEmptySlots)
                    {
                        // 首个空槽位之后应全为空；若后面还有牌说明当前槽位是误判/遮挡，按低置信处理。
                        seenEmpty = true;
                        continue;
                    }

                    double confidence = Math.Clamp(Math.Min(rankScore, suitScore), 0, 1);
                    if (!rankOk || !suitOk || seenEmpty)
                    {
                        // 槽位既不像空、又低于阈值：仍输出该槽位（带低置信），交给协调器重截。
                        ambiguous = true;
                    }

                    var pointRoi = pointRois[i];
                    var suitRoi = suitRois[i];
                    int cardLeft = Math.Min(pointRoi.X1, suitRoi.X1);
                    int cardRight = Math.Max(pointRoi.X2, suitRoi.X2);
                    int cardTop = Math.Min(pointRoi.Y1, suitRoi.Y1);
                    int cardBottom = Math.Max(pointRoi.Y2, suitRoi.Y2);

                    cards.Add(new RecognizedHandCard
                    {
                        CardId = $"{idPrefix}{i + 1}",
                        Number = number,
                        Suit = suit,
                        Confidence = confidence,
                        CenterX = (cardLeft + cardRight) / 2.0,
                        CenterY = (cardTop + cardBottom) / 2.0,
                        RawText = $"{rankName}:{rankScore:0.00}/{suitName}:{suitScore:0.00}",
                    });
                }

                double minCardConfidence = cards.Count == 0 ? 0 : cards.Min(c => c.Confidence);
                double handConfidence = ambiguous || cards.Count == 0 ? 0 : minCardConfidence;

                return new HandRecognitionSnapshot
                {
                    Cards = cards,
                    HandConfidence = handConfidence,
                    MinCardConfidence = ambiguous ? 0 : minCardConfidence,
                    RawText = string.Join(" | ", cards.Select(c =>
                        $"{c.CardId}:{ScarletCardText.GetSuitName(c.Suit)}{ScarletCardText.GetNumberName(c.Number)}({c.RawText})")),
                    CapturedAt = DateTime.Now,
                };
            }
            finally
            {
                if (converted) gray.Dispose();
            }
        }
    }
}