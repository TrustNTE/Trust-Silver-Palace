using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TrustSP.Models.ScarletGambit;
using Xunit;

namespace TrustSP.Tests
{
    public sealed class ScarletEditionScoreTests
    {
        private static ScarletGambitConfig LoadConfig()
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", "Config");
            if (!Directory.Exists(dir))
                dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Assets", "ScarletGambit", "Config"));
            return ScarletGambitConfigLoader.LoadFromDirectory(dir);
        }

        private static ScarletJoker Make(ScarletGambitConfig config, int id, JokerEdition edition = JokerEdition.Normal)
        {
            var row = config.JokerRows.First(r => r.Id == id);
            return ScarletJoker.Create(row, config, edition);
        }

        [Fact]
        public void FiveInformants_WithEditionAffixes_MatchesObservedPairAndHighCardScores()
        {
            var config = LoadConfig();
            var calc = new ScarletScoreCalculator(config);
            var jokers = new List<ScarletJoker>
            {
                Make(config, 24),                              // 节俭：剩余3次弃牌 +75传闻
                Make(config, 72, JokerEdition.Holographic),   // 储君之冠：裸牌+3/+2，词条“狡猾”+10可信度
                Make(config, 9, JokerEdition.Foil),           // 同乐之冠：词条“恐惧”+50传闻
                Make(config, 64),                              // 弃子之冠
                Make(config, 26, JokerEdition.Foil),          // 奇数至上：词条“恐惧”+50传闻
            };

            var hand = new List<ScarletCard>
            {
                new() { Id = "K", Suit = CardSuit.Diamonds, Number = 13 },
                new() { Id = "Q1", Suit = CardSuit.Spades, Number = 12 },
                new() { Id = "Q2", Suit = CardSuit.Hearts, Number = 12 },
                new() { Id = "J", Suit = CardSuit.Clubs, Number = 11 },
                new() { Id = "9", Suit = CardSuit.Diamonds, Number = 9 },
                new() { Id = "6", Suit = CardSuit.Hearts, Number = 6 },
                new() { Id = "4", Suit = CardSuit.Clubs, Number = 4 },
                new() { Id = "3", Suit = CardSuit.Diamonds, Number = 3 },
            };
            var state = new ScarletGameState
            {
                DiscardsRemaining = 3,
                HandCards = hand.Select(c => c.Clone()).ToList(),
                Jokers = jokers.Select(j => j.Clone()).ToList(),
            };
            state.HandLevels[HandType.Pair] = 2;
            var pairResult = calc.Calculate(state, state.HandCards.Where(c => c.Number == 12).ToList(), ScarletRandomMode.WorstCase);
            Assert.Equal(4428, pairResult.FinalScore);

            var highState = new ScarletGameState
            {
                DiscardsRemaining = 3,
                HandCards = hand.Where(c => c.Id != "Q2").Select(c => c.Clone()).ToList(),
                Jokers = jokers.Select(j => j.Clone()).ToList(),
            };
            highState.HandCards.Add(new ScarletCard { Id = "2", Suit = CardSuit.Hearts, Number = 2 });
            highState.HandLevels[HandType.HighCard] = 2;
            var highResult = calc.Calculate(highState, highState.HandCards.Where(c => c.Number == 2).ToList(), ScarletRandomMode.WorstCase);
            Assert.Equal(3000, highResult.FinalScore);
        }

        [Fact]
        public void PanelParser_MapsEditionAffixWords()
        {
            Assert.Equal(JokerEdition.Foil, ScarletInformantPanelParser.ParseEdition("恐惧：传闻+50", out _, out _));
            Assert.Equal(JokerEdition.Holographic, ScarletInformantPanelParser.ParseEdition("狡黠：可信度+10", out _, out _));
            Assert.Equal(JokerEdition.Polychrome, ScarletInformantPanelParser.ParseEdition("愉悦：可信度x1.5", out _, out _));
            Assert.Equal(JokerEdition.Negative, ScarletInformantPanelParser.ParseEdition("狂热：知情者上限+1", out _, out _));
            Assert.Equal(JokerEdition.Normal, ScarletInformantPanelParser.ParseEdition("宿命：无法卖出或摧毁", out bool eternal, out _));
            Assert.True(eternal);
        }
    }
}