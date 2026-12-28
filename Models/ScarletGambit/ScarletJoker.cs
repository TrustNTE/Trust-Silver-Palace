using System.Collections.Generic;
using System.Linq;
namespace TrustSP.Models.ScarletGambit
{
    /// <summary>
    /// 知情者（小丑牌）运行时实例：配置参数 + 可成长状态 + 计分钩子。
    /// 钩子逐项复刻 04_Lua_知情者_小丑牌 中的对应类（以 p_balatrojokerstable.Type 分派），
    /// 数值全部取自配置 Params，不硬编码表内数值（仅保留 Lua 中的 or 默认值）。
    ///
    /// 关于随机效果的口径：钩子里只实现确定性部分；Lucky/Glass 的随机在 ScarletCard 里按
    /// ScarletRandomMode 折算，Space/Magic 的分支在 ScarletScoreCalculator 外层展开。
    /// </summary>
    public sealed class ScarletJoker
    {
        public int JokerId { get; init; }
        /// <summary>枚举 Type，对应 Lua 的 EBalatroJokerType 数值。</summary>
        public int JokerType { get; init; }
        public int Quality { get; init; }
        public JokerEdition Edition { get; set; } = JokerEdition.Normal;
        public bool IsEternal { get; set; }
        public IReadOnlyList<double> Params { get; init; } = Array.Empty<double>();
        public string ConfigTypeName { get; init; } = string.Empty;

        // ── 通用可成长属性（GetTrackedScoringAttributes 用到的字段）──
        public double Chips { get; set; }
        public double Mult { get; set; }
        public double MultMultiplier { get; set; } = 1.0;
        public double Money { get; set; }

        // ── 配置派生参数（InitializeByType 写入；在 Clone 时随 MemberwiseClone 复制）──
        public int TargetHandType { get; private set; }
        public int[] TargetHandTypes { get; private set; } = Array.Empty<int>();
        public int[] TriggerNumbers { get; private set; } = Array.Empty<int>();
        public int[] BuffTypes { get; private set; } = Array.Empty<int>();
        public CardSuit TargetSuit { get; private set; }
        public double MultBonus { get; private set; }
        public double ChipsBonus { get; private set; }
        public double AddChip { get; private set; }
        public double AddMult { get; private set; }
        public double MultValue { get; private set; }
        public double MultPerJoker { get; private set; }
        public double InitMult { get; private set; }
        public double GrowthMult { get; private set; }
        public double GrowthChip { get; private set; }
        public double BaseChip { get; private set; }
        public double BaseMult { get; private set; } = 1.0;
        public double TriggerCount { get; private set; } = 1;
        public double RecoverCount { get; private set; }
        public double MoneyValue { get; private set; }
        public double Coefficient { get; private set; }
        public double ChipsPerLevel { get; private set; }
        public int ScoreCount { get; private set; }
        public int UnScoreCount { get; private set; }
        public int ItemTypeId { get; private set; }
        public int RefreshInterval { get; private set; } = 1;
        public double ChipsGrowth { get; private set; }
        public double ChipsPerCard { get; private set; }
        public double MultGrowthMul { get; private set; }
        public double MultPerCard { get; private set; }
        public int MinDiscards { get; private set; }
        public double BuffTypeIdForCount { get; private set; }

        // ── 成长/跨手状态 ──
        public int UseCount { get; set; }
        public int EnhancedCardCount { get; set; }
        public double DestructCount { get; set; }
        public int TotalPlayCount { get; set; }
        public double LuckyTriggerCount { get; set; }
        public int PendingNonScoring { get; set; }
        public int PendingFaceCards { get; set; }
        public double PendingRecover { get; set; }
        public int RoundBuff { get; set; }
        public int HandsPlayed { get; set; }
        public bool Triggered { get; set; }
        public bool AddMoneyOnSettle { get; set; }
        public int LastHandType { get; set; }
        public int TotalDiscarded { get; set; }
        public int SavedRefreshCount { get; set; }
        public int RefreshCountAfterBuy { get; set; }
        public bool AlreadyAddedToHand { get; set; }
        public double ChipsValue { get; set; }

        // 单次计分内的临时标记（每次计分前重置）
        public bool AccumulatedFlag { get; set; }
        public bool TriggeredThisScore { get; set; }
        public int TriggeredCardIndex { get; set; }

        /// <summary>深拷贝：数组字段不可变，其余均为值类型，MemberwiseClone 足够。</summary>
        public ScarletJoker Clone() => (ScarletJoker)MemberwiseClone();

        /// <summary>1 基参数读取，越界返回 fallback（对应 Lua 的 self.Params[i] or fallback）。</summary>
        public double P(int index1Based, double fallback)
        {
            int i = index1Based - 1;
            return i >= 0 && i < Params.Count ? Params[i] : fallback;
        }

        /// <summary>该 Type 是否已被本实现覆盖（配置表新增未知 Type 时测试会报出来）。</summary>
        public static bool IsImplementedType(int type) => type switch
        {
            >= 1 and <= 15 => true,   // Suit / HandMult / HandChip / Splash
            17 => true,               // Golden
            18 => true,               // FourFinger
            19 => true,               // Tribe
            20 => true,               // Blurred
            21 => true,               // HappyAndy
            24 => true,               // TheBanner
            27 => true,               // FailedStandUp
            28 => true,               // TheRunner
            29 => true,               // Shortcut
            30 => true,               // Order
            31 => true,               // Vision
            32 => true,               // HorrorFace
            34 => true,               // ComedyAndTragedy
            35 => true,               // Triboulet
            37 => true,               // Stone
            38 => true,               // Hologram
            39 => true,               // Marble
            40 => true,               // Abstract
            41 => true,               // Space
            42 => true,               // Acrobat
            43 => true,               // Satellite
            44 => true,               // Steel
            45 => true,               // EvenSteven
            46 => true,               // OddTodd
            47 => true,               // Vampire
            48 => true,               // Juggler
            49 => true,               // Drunkard
            50 => true,               // UseItem
            51 => true,               // King
            52 => true,               // DiscordGrow
            53 => true,               // DiscordMoney
            54 => true,               // JQKMult
            55 => true,               // DiscordMult
            56 => true,               // Doctor1
            61 => true,               // HandAllLevelMult
            62 => true,               // HandLevelUp
            63 => true,               // SameHand
            65 => true,               // HandGrow
            66 => true,               // OneTurnKill
            68 => true,               // Poor2
            69 => true,               // Magic
            71 => true,               // RefreshStronger2
            72 => true,               // HandLevelChips
            73 => true,               // UniqueRanks
            74 => true,               // SuitStraight
            75 => true,               // FullHand
            76 => true,               // TwoCrads
            77 => true,               // SpareCards
            78 => true,               // CardDestruction
            79 => true,               // FaceDestruction
            80 => true,               // ThinDeck
            81 => true,               // LuckyTrigger
            82 => true,               // MarkVariety
            83 => true,               // LagreHand
            84 => true,               // SparePair
            85 => true,               // PlainCards
            _ => false,
        };

        public static string GetClassName(int type) => type switch
        {
            1 => "GreedJoker", 2 => "LustJoker", 3 => "WrathJoker", 4 => "GluttonyJoker",
            >= 5 and <= 9 => "HandMultJoker", >= 10 and <= 14 => "HandChipJoker",
            15 => "Splash", 17 => "GoldenJoker", 18 => "FourFinger", 19 => "Tribe", 20 => "BlurredJoker",
            21 => "HappyAndy", 24 => "TheBanner", 27 => "FailedStandUp", 28 => "TheRunner",
            29 => "Shortcut", 30 => "Order", 31 => "Vision", 32 => "HorrorFace", 34 => "ComedyAndTragedy",
            35 => "Triboulet", 37 => "StoneJoker", 38 => "Hologram", 39 => "Marble", 40 => "AbstractJoker",
            41 => "SpaceJoker", 42 => "Acrobat", 43 => "Satellite", 44 => "SteelJoker", 45 => "EvenSteven",
            46 => "OddTodd", 47 => "Vampire", 48 => "Juggler", 49 => "Drunkard", 50 => "UseItem",
            51 => "KingJoker", 52 => "DiscordGrow", 53 => "DiscordMoney", 54 => "JQKMult",
            55 => "DiscordMult", 56 => "Doctor1", 61 => "HandAllLevelMult", 62 => "HandLevelUp",
            63 => "SameHand", 65 => "HandGrow", 66 => "OneTurnKill", 68 => "Poor2", 69 => "Magic",
            71 => "RefreshStronger2", 72 => "HandLevelChips", 73 => "UniqueRanks", 74 => "SuitStraight",
            75 => "FullHand", 76 => "TwoCrads", 77 => "SpareCards", 78 => "CardDestruction",
            79 => "FaceDestruction", 80 => "ThinDeck", 81 => "LuckyTrigger", 82 => "MarkVariety",
            83 => "LagreHand", 84 => "SparePair", 85 => "PlainCards",
            _ => $"Type{type}",
        };

        /// <summary>按配置行构造知情者实例并完成 InitializeByType（对应 JokerBase:OnConstruct）。</summary>
        public static ScarletJoker Create(ScarletJokerConfigRow row, ScarletGambitConfig? config = null, JokerEdition edition = JokerEdition.Normal, bool isEternal = false)
        {
            if (!IsImplementedType(row.Type))
                throw new NotSupportedException($"未实现的知情者 Type={row.Type}（ID={row.Id}）");

            var j = new ScarletJoker
            {
                JokerId = row.Id,
                JokerType = row.Type,
                Quality = row.Quality,
                Params = row.Params,
                Edition = edition,
                IsEternal = isEternal,
                ConfigTypeName = GetClassName(row.Type),
            };
            j.InitializeByType();
            if (config != null) j.BindConfig(config);
            return j;
        }

        private void InitializeByType()
        {
            switch (JokerType)
            {
                case 1: TargetSuit = CardSuit.Diamonds; MultBonus = P(1, 3); break;
                case 2: TargetSuit = CardSuit.Hearts; MultBonus = P(1, 3); break;
                case 3: TargetSuit = CardSuit.Spades; MultBonus = P(1, 3); break;
                case 4: TargetSuit = CardSuit.Clubs; MultBonus = P(1, 3); break;

                case 5: TargetHandType = (int)HandType.Pair; MultBonus = P(1, 0); break;
                case 6: TargetHandType = (int)HandType.ThreeOfAKind; MultBonus = P(1, 0); break;
                case 7: TargetHandType = (int)HandType.TwoPair; MultBonus = P(1, 0); break;
                case 8: TargetHandType = (int)HandType.Straight; MultBonus = P(1, 0); break;
                case 9: TargetHandType = (int)HandType.Flush; MultBonus = P(1, 0); break;

                case 10: TargetHandType = (int)HandType.Pair; ChipsBonus = P(1, 0); break;
                case 11: TargetHandType = (int)HandType.ThreeOfAKind; ChipsBonus = P(1, 0); break;
                case 12: TargetHandType = (int)HandType.TwoPair; ChipsBonus = P(1, 0); break;
                case 13: TargetHandType = (int)HandType.Straight; ChipsBonus = P(1, 0); break;
                case 14: TargetHandType = (int)HandType.Flush; ChipsBonus = P(1, 0); break;

                case 19: // Tribe
                case 30: // Order
                    TargetHandType = (int)P(1, 0);
                    MultValue = P(2, JokerType == 19 ? 2.0 : 3.0);
                    break;

                case 27: // FailedStandUp：奇数至上与偶数至上共用 Type，按配置行 Id 区分触发点数
                    // Param 列是触发点数列表，Param1 列（合并后最后一个参数）才是额外触发次数；
                    // 误把首个点数当次数会让 10 点牌重触发 10 次，预测分数被放大数倍。
                    TriggerCount = Math.Max(1, Params.Count >= 2 ? P(Params.Count, 1) : P(1, 1));
                    TriggerNumbers = JokerId switch
                    {
                        26 => new[] { 1, 3, 5, 7, 9 },   // 奇数至上：A、9、7、5、3
                        27 => new[] { 2, 4, 6, 8, 10 },  // 偶数至上：10、8、6、4、2
                        _ => new[] { 2, 3, 4, 5 },
                    };
                    break;

                case 28: // TheRunner
                    TargetHandType = (int)P(1, 0); // 配置为 8(Straight)
                    GrowthChip = P(2, 15);
                    Chips = 0;
                    break;

                case 32: ChipsBonus = P(1, 30); break;                       // HorrorFace
                case 54: MultValue = P(1, 0); break;                         // JQKMult
                case 34: TriggerCount = P(1, 1); break;                      // ComedyAndTragedy
                case 35:                                                     // Triboulet
                    MultValue = P(Params.Count, 2.0);
                    TriggerNumbers = ParseTriggerNumbers(1, new[] { 12, 13 });
                    break;

                case 37: BuffTypeIdForCount = P(1, 8); ChipsPerCard = P(2, 25); break; // StoneJoker
                case 38:                                                     // Hologram
                    TriggerCount = P(1, 1); GrowthMult = P(2, 0.25); MultMultiplier = P(3, 1.0);
                    break;
                case 40: MultPerJoker = P(1, 3); InitMult = P(2, 0); break;  // Abstract
                case 41: break;                                              // Space（概率在钩子里读 P(1,2500)）
                case 42: break;                                              // Acrobat（乘数 P(1,3) 运行时读）
                case 44:                                                     // SteelJoker：Param=触发数/每卡乘数，Param1=强化类型集合
                    TriggerCount = P(1, 1);
                    MultPerCard = P(2, 0);
                    BuffTypes = Params.Skip(2).Select(v => (int)v).Where(v => v > 0).ToArray();
                    break;
                case 46:                                                     // OddTodd
                    ChipsValue = P(Params.Count, 31);
                    TriggerNumbers = ParseTriggerNumbers(1, new[] { 1, 3, 5, 7, 9 });
                    break;
                case 47:                                                     // Vampire
                    TriggerCount = P(1, 1); GrowthMult = P(2, 0.1); MultMultiplier = P(3, 1.0);
                    break;
                case 50:                                                     // UseItem
                    ItemTypeId = (int)P(1, 0); TriggerCount = Math.Max(1, P(2, 1));
                    GrowthMult = P(3, 0); MultMultiplier = P(4, 1.0);
                    break;
                case 51:                                                     // King
                    TriggerCount = Math.Max(1, P(1, 1)); GrowthChip = P(2, 0); Chips = P(3, 0);
                    break;
                case 52:                                                     // DiscordGrow
                    MinDiscards = (int)P(1, 0); GrowthMult = P(2, 0); MultMultiplier = P(3, 1.0);
                    break;
                case 55:                                                     // DiscordMult
                    MinDiscards = (int)P(1, 0); MultValue = P(2, 0);
                    break;
                case 56:                                                     // Doctor1
                    TriggerCount = P(1, 0); RecoverCount = P(2, 0);
                    break;
                case 61: Coefficient = P(1, 0); break;                       // HandAllLevelMult
                case 62:                                                     // HandLevelUp
                    TriggerCount = P(1, 0); TargetHandType = (int)P(2, 0); TargetHandTypes = new[] { (int)P(3, 0) };
                    break;
                case 63:                                                     // SameHand
                    MoneyValue = P(Params.Count, 0);
                    TargetHandTypes = Params.Take(Params.Count - 1).Select(v => (int)v).ToArray();
                    TargetHandType = TargetHandTypes.Length == 1 ? TargetHandTypes[0] : 0;
                    break;
                case 65:                                                     // HandGrow
                    TargetHandType = (int)P(1, 0); GrowthMult = P(2, 0); Mult = P(3, 0);
                    break;
                case 66:                                                     // OneTurnKill
                    TriggerCount = P(1, 0); GrowthMult = P(2, 0); MultMultiplier = P(3, 1.0); MoneyValue = P(4, 0);
                    break;
                case 68:                                                     // Poor2
                    TriggerCount = P(1, 0) <= 0 ? 1 : P(1, 0); GrowthMult = P(2, 0); Mult = P(3, 0);
                    break;
                case 69:                                                     // Magic
                    TargetHandType = (int)P(1, 0);
                    BuffTypes = Params.Skip(1).Select(v => (int)v).Where(v => v != 0).ToArray();
                    break;
                case 71:                                                     // RefreshStronger2
                    RefreshInterval = Math.Max(1, (int)P(1, 1)); ChipsGrowth = P(2, 0); Chips = P(3, 0);
                    MultGrowthMul = P(4, 0); MultMultiplier = P(5, 1.0);
                    break;
                case 72:                                                     // HandLevelChips
                    Coefficient = P(1, 1); ChipsPerLevel = P(2, 0);
                    break;
                case 73: AddChip = P(1, 0); break;                          // UniqueRanks
                case 74:                                                     // SuitStraight：目标固定顺子(8)，bSameSuitMin 在 Lua 中未赋值
                    TargetHandType = (int)HandType.Straight;
                    TriggerCount = P(1, 3); GrowthChip = P(2, 0); Chips = P(3, 0);
                    break;
                case 75:                                                     // FullHand
                    ScoreCount = (int)P(1, 5); GrowthMult = P(2, 0); Mult = P(3, 0);
                    break;
                case 76:                                                     // TwoCrads
                    ScoreCount = (int)P(1, 2); Mult = P(2, 0);
                    break;
                case 77: AddChip = P(1, 0); break;                          // SpareCards
                case 78:                                                     // CardDestruction
                    GrowthChip = P(1, 0); BaseChip = P(2, 0);
                    break;
                case 79:                                                     // FaceDestruction
                    GrowthMult = P(1, 0.25); BaseMult = P(2, 1); MultMultiplier = 1.0;
                    break;
                case 80: GrowthMult = P(1, 0); Mult = 0; break;             // ThinDeck
                case 81:                                                     // LuckyTrigger
                    GrowthMult = P(1, 0.25); BaseMult = P(2, 1); MultMultiplier = 1.0;
                    break;
                case 82: GrowthMult = P(1, 0); MultMultiplier = 0; break;   // MarkVariety
                case 83:                                                     // LagreHand
                    TriggerCount = P(1, 2); RecoverCount = P(2, 1);
                    break;
                case 84:                                                     // SparePair
                    UnScoreCount = (int)P(1, 2); GrowthMult = P(2, 0); Mult = P(3, 0);
                    break;
                case 85:                                                     // PlainCards
                    AddChip = P(1, 0); AddMult = P(2, 0);
                    break;
            }

            if (TriggerCount <= 0 && NeedsPositiveTrigger(JokerType)) TriggerCount = 1;
        }



        private static bool NeedsPositiveTrigger(int type) => type is 56 or 62 or 66 or 68 or 71 or 72 or 74 or 84;

        private int[] ParseTriggerNumbers(int startIndex1Based, int[] fallback)
        {
            var list = new List<int>();
            for (int i = startIndex1Based; i <= Params.Count - 1; i++)
                list.Add((int)Params[i - 1]);
            return list.Count > 0 ? list.ToArray() : fallback;
        }

        // ───────────────────────── 回合级钩子（由 Ledger/RoundCoordinator 调用）─────────────────────────

        /// <summary>使用消耗品时通知（UseItem 火漆收藏家等）。</summary>
        public void OnItemUsed(int itemType, ScarletGameState state)
        {
            if (JokerType == 50)
            {
                if (ItemTypeId != 0 && itemType != ItemTypeId) return;
                UseCount++;
                int times = (int)Math.Floor(UseCount / TriggerCount);
                MultMultiplier = P(4, 1.0) + times * GrowthMult;
            }
            else if (JokerType == 78 && itemType == 3)
            {
                // TheDestruct 塔罗：由调用方传入被破坏张数（通过参数 itemType 无法区分，保留占位）
            }
        }

        /// <summary>解析/回合开始时调用（如 Marble 加石块牌由牌组同步负责，这里只做计数重置）。</summary>
        public void OnRoundStart()
        {
            switch (JokerType)
            {
                case 66: HandsPlayed = 0; Triggered = false; AddMoneyOnSettle = false; break;
                case 80: Mult = 0; break;
            }
        }

        /// <summary>弃牌时调用（King 等）。</summary>
        public void OnDiscard(IReadOnlyList<ScarletCard> discardedCards, ScarletGameState state)
        {
            switch (JokerType)
            {
                case 51:
                    foreach (var card in discardedCards)
                        if (ScarletHandRecognizer.IsCardConsideredFace(card, state.Jokers))
                            PendingFaceCards++;
                    int times = (int)Math.Floor(PendingFaceCards / Math.Max(1, TriggerCount));
                    if (times > 0)
                    {
                        Chips += times * GrowthChip;
                        PendingFaceCards %= (int)Math.Max(1, TriggerCount);
                    }
                    break;
            }
        }

        /// <summary>回合结束（结算后）通知，用于跨回合成长小丑。</summary>
        public void OnRoundEnd(ScarletGameState state, bool won)
        {
            switch (JokerType)
            {
                case 52: // DiscordGrow
                    if (state.DiscardsRemaining >= MinDiscards) MultMultiplier += GrowthMult;
                    break;
                case 56: // Doctor1
                    RoundBuff = 0; PendingRecover = 0;
                    break;
                case 63: // SameHand
                    LastHandType = 0;
                    break;
                case 66: // OneTurnKill
                    if (Triggered) break;
                    Triggered = true;
                    if (!won || !(HandsPlayed <= TriggerCount)) AddMoneyOnSettle = true;
                    else MultMultiplier += GrowthMult;
                    break;
                case 71: // RefreshStronger2
                    SavedRefreshCount += state.ShopRefreshCount;
                    RefreshCountAfterBuy = 0;
                    break;
            }
        }

        /// <summary>回合开始时按 joker 配置刷新动态手牌上限/出牌次数/弃牌次数（供 Ledger 使用）。</summary>
        public int GetHandLimitModifier() => JokerType switch
        {
            21 => -(int)P(1, 1),
            48 => (int)P(1, 1),
            83 => (int)P(1, 2),
            _ => 0,
        };

        public int GetDiscardsPerRoundModifier() => JokerType switch
        {
            21 => (int)P(2, 3),
            49 => (int)P(1, 1),
            _ => 0,
        };

        public int GetHandsPerRoundModifier() => JokerType switch
        {
            83 => -(int)P(2, 1),
            _ => 0,
        };

        // ───────────────────────── Setup 钩子 ─────────────────────────

        public bool HasSetupHook => JokerType is 41 or 62 or 63;

        /// <summary>
        /// Setup 阶段（BaseScore 之前）。forcedSpaceUpgrade：SpaceJoker 的随机判定结果由外层分支枚举传入，
        /// null 表示按 mode 决定（Worst=false / Best=true）。
        /// </summary>
        public void RunSetup(ScoringContext ctx, bool? forcedSpaceUpgrade)
        {
            var state = ctx.State;
            switch (JokerType)
            {
                case 41: // SpaceJoker：25% 概率升级当前牌型，升级发生在 BaseScore 之前，直接影响本手基础分
                {
                    bool upgrade = forcedSpaceUpgrade ?? (ctx.RandomMode == ScarletRandomMode.BestCase);
                    if (upgrade)
                    {
                        state.UpgradeHand(ctx.HandType);
                    }
                    break;
                }
                case 62: // HandLevelUp：主牌型等于 PlayHandType 时累计出牌，每 TriggerCount 次升级 UpgradeHandType
                {
                    if (TargetHandTypes.Length == 0) break;
                    int upgradeHand = TargetHandTypes[0];
                    if (upgradeHand <= 0 || TriggerCount <= 0) break;
                    int main = ctx.AllHandTypes.Count > 0 ? (int)ctx.AllHandTypes[0] : 0;
                    if (main != TargetHandType) break;
                    TotalPlayCount++;
                    int prevTimes = (int)Math.Floor((TotalPlayCount - 1) / TriggerCount);
                    int newTimes = (int)Math.Floor(TotalPlayCount / TriggerCount);
                    if (prevTimes < newTimes)
                        state.UpgradeHand((HandType)upgradeHand);
                    break;
                }
                case 63: // SameHand：连续两次打出相同目标牌型则加金币（不影响得分）
                {
                    int main = ctx.AllHandTypes.Count > 0 ? (int)ctx.AllHandTypes[0] : 0;
                    bool inTarget = TargetHandTypes.Length > 0
                        ? TargetHandTypes.Contains(main)
                        : main == TargetHandType;
                    if (!inTarget || main == 0 || main != LastHandType)
                    {
                        LastHandType = main;
                        break;
                    }
                    state.CurrentMoney += MoneyValue;
                    LastHandType = main;
                    break;
                }
            }
        }

        // ───────────────────────── CardModify 钩子（OnBeforeScore）─────────────────────────

        public void RunBeforeScore(ScoringContext ctx, IReadOnlyList<ScarletCard> playCards)
        {
            switch (JokerType)
            {
                case 47: // Vampire：吞掉本次打出的所有强化牌（含不参与计分的牌），按累计数量成长倍率
                {
                    for (int i = 0; i < playCards.Count; i++)
                    {
                        var card = playCards[i];
                        if (card.BuffType.HasValue && (int)card.BuffType.Value > 0)
                        {
                            card.RemoveBuff();
                            EnhancedCardCount++;
                        }
                    }
                    int times = (int)Math.Floor(EnhancedCardCount / Math.Max(1, TriggerCount));
                    MultMultiplier = P(3, 1.0) + times * GrowthMult;
                    break;
                }
                case 56: // Doctor1：统计打出牌中的强化牌，按阈值攒"恢复弃牌次数"，在 OnJokerChips 生效
                {
                    if (TriggerCount <= 0) break;
                    foreach (var card in playCards)
                        if (card.BuffType.HasValue && (int)card.BuffType.Value > 0) RoundBuff++;
                    int times = (int)Math.Floor(RoundBuff / TriggerCount);
                    if (times > 0)
                    {
                        PendingRecover += times * RecoverCount;
                        RoundBuff %= (int)TriggerCount;
                    }
                    break;
                }
                case 65: AccumulatedFlag = false; break;   // HandGrow
                case 74: AccumulatedFlag = false; break;   // SuitStraight
                case 66: HandsPlayed++; break;             // OneTurnKill
                case 69: // Magic：主牌型命中目标时给未强化的计分牌附加随机强化（在逐张计分前生效）
                {
                    int main = ctx.AllHandTypes.Count > 0 ? (int)ctx.AllHandTypes[0] : 0;
                    if (main != TargetHandType) break;
                    int eligibleIndex = 0;
                    foreach (var card in ctx.Cards)
                    {
                        if (card.BuffType.HasValue && (int)card.BuffType.Value > 0) continue;
                        PokerBuffType? buff = ResolveMagicBuff(ctx, eligibleIndex);
                        eligibleIndex++;
                        if (buff.HasValue) card.ApplyBuff(buff.Value);
                    }
                    break;
                }
            }
        }

        private PokerBuffType? ResolveMagicBuff(ScoringContext ctx, int eligibleIndex)
        {
            if (BuffTypes.Length == 0) return null;
            // 分支枚举由计算器注入（Expected 按期望枚举 / Best 取上限），未注入时按口径取保守值
            if (ctx.ForcedMagicBuffs != null && ctx.ForcedMagicBuffs.Count > 0)
                return ctx.ForcedMagicBuffs[eligibleIndex % ctx.ForcedMagicBuffs.Count];
            return ctx.RandomMode == ScarletRandomMode.BestCase ? PokerBuffType.GlassCard : PokerBuffType.GoldCard;
        }
        // ───────────────────────── 重触发钩子 ─────────────────────────

        public int GetCardRetriggerCount(ScarletCard card, IReadOnlyList<ScarletJoker> jokers)
        {
            switch (JokerType)
            {
                case 34: // ComedyAndTragedy：视为 J/Q/K 的牌重触发 RetriggerCount 次
                    return ScarletHandRecognizer.IsCardConsideredFace(card, jokers) ? (int)TriggerCount : 0;
                case 27: // FailedStandUp：指定点数重触发
                    for (int i = 0; i < TriggerNumbers.Length; i++)
                        if (card.Number == TriggerNumbers[i]) return (int)TriggerCount;
                    return 0;
                default:
                    return 0;
            }
        }

        // ───────────────────────── PerCard 钩子 ─────────────────────────

        /// <summary>OnCardChips：返回更新后的单张牌筹码（默认原值）。</summary>
        public double OnCardChips(ScoringContext ctx)
        {
            var card = ctx.Card!;
            switch (JokerType)
            {
                case 32: // HorrorFace
                    return ScarletHandRecognizer.IsCardConsideredFace(card, ctx.State.Jokers)
                        ? ctx.CurrentChips + ChipsBonus
                        : ctx.CurrentChips;
                case 46: // OddTodd
                    return TriggerNumbers.Contains(card.Number) ? ctx.CurrentChips + ChipsValue : ctx.CurrentChips;
                default:
                    return ctx.CurrentChips;
            }
        }

        /// <summary>OnCardMult：返回附加倍率（加到总倍率上）。</summary>
        public double OnCardMult(ScoringContext ctx)
        {
            var card = ctx.Card!;
            switch (JokerType)
            {
                case 1:
                case 2:
                case 3:
                case 4: // SuitJoker（含万能牌 / 同盟花色合并）
                    if (card.SuitDismissed()) return MultBonus;
                    if (card.Suit == TargetSuit) return MultBonus;
                    foreach (var joker in ctx.State.Jokers)
                    {
                        if (joker.JokerType != 20) continue; // BlurredJoker
                        bool cardIsRed = card.Suit == CardSuit.Hearts || card.Suit == CardSuit.Spades;
                        bool targetIsRed = TargetSuit == CardSuit.Hearts || TargetSuit == CardSuit.Spades;
                        if (cardIsRed == targetIsRed) return MultBonus;
                        break;
                    }
                    return 0;

                case 54: // JQKMult
                    return ScarletHandRecognizer.IsCardConsideredFace(card, ctx.State.Jokers) ? MultValue : 0;

                case 45: // EvenSteven：2~10 的偶数点数 +Mult
                    return (card.Number >= 2 && card.Number <= 10 && card.Number % 2 == 0) ? P(1, 4) : 0;

                default:
                    return 0;
            }
        }

        /// <summary>OnCardMultMul：返回乘到总倍率上的系数。</summary>
        public double OnCardMultMul(ScoringContext ctx)
        {
            var card = ctx.Card!;
            switch (JokerType)
            {
                case 35: // Triboulet：指定点数（J/Q/K）×MultValue
                    return TriggerNumbers.Contains(card.Number) ? MultValue : 1.0;
                default:
                    return 1.0;
            }
        }

        // ───────────────────────── PerJoker 钩子 ─────────────────────────

        public double OnJokerChips(ScoringContext ctx)
        {
            var state = ctx.State;
            switch (JokerType)
            {
                case 10:
                case 11:
                case 12:
                case 13:
                case 14: // HandChipJoker
                    return ctx.ContainsHandType((HandType)TargetHandType) ? ChipsBonus : 0;

                case 24: // TheBanner：每剩余一次弃牌 +ChipsPerDiscard
                    return state.DiscardsRemaining * P(1, 30);

                case 28: // TheRunner：包含目标牌型（顺子）时永久 +GrowthChips 并计入本手
                    if (!ctx.ContainsHandType((HandType)TargetHandType)) return Chips;
                    Chips += GrowthChip;
                    return Chips;

                case 37: // StoneJoker：统计全牌组（牌堆+手牌+弃牌+已打出）中指定强化的张数
                {
                    int count = 0;
                    int buffId = (int)BuffTypeIdForCount;
                    CountBuff(state.DeckCards, buffId, ref count);
                    CountBuff(state.HandCards, buffId, ref count);
                    CountBuff(state.DiscardPile, buffId, ref count);
                    CountBuff(state.PlayedCards, buffId, ref count);
                    return count * ChipsPerCard;
                }

                case 44: break; // SteelJoker 无筹码
                case 51: return Chips; // KingJoker

                case 56: // Doctor1：把攒够的恢复次数在此兑现为弃牌次数
                    if (PendingRecover > 0)
                    {
                        state.DiscardsRemaining += (int)PendingRecover;
                        PendingRecover = 0;
                    }
                    return 0;

                case 71: // RefreshStronger2
                {
                    double times = RefreshTimes(state);
                    return Chips + times * ChipsGrowth;
                }

                case 72: // HandLevelChips：主牌型等级按系数折算筹码
                {
                    if (ctx.AllHandTypes.Count == 0) return 0;
                    int level = state.GetHandLevel(ctx.AllHandTypes[0]);
                    double coeff = Coefficient > 0 ? Coefficient : 1;
                    ChipsValue = Math.Floor(level / coeff) * ChipsPerLevel;
                    return ChipsValue;
                }

                case 73: // UniqueRanks：计分牌 >=2 且点数全部不同
                    return CalcUniqueRanks(ctx) ? AddChip : 0;

                case 74: // SuitStraight：Lua 中 bSameSuitMin 未赋值 → 永远不成长，仅返回已有 Chips
                    if (AccumulatedFlag) return Chips;
                    AccumulatedFlag = true;
                    return Chips;

                case 77: // SpareCards：未参与计分的打出牌每张 +Addchip
                {
                    int nonScoring = Math.Max(0, ctx.PlayCards.Count - ctx.Cards.Count);
                    return nonScoring > 0 ? nonScoring * AddChip : 0;
                }

                case 78: // CardDestruction：本次打出牌里破碎牌数量累加到 DestructCount
                {
                    double brokenCount = CountBroken(ctx);
                    if (brokenCount > 0) DestructCount += brokenCount;
                    Chips = BaseChip + GrowthChip * DestructCount;
                    return Chips;
                }

                case 85: // PlainCards：计分牌中无强化牌每张 +AddChips
                {
                    int count = 0;
                    foreach (var card in ctx.Cards)
                        if (!card.BuffType.HasValue || (int)card.BuffType.Value <= 0) count++;
                    Chips = count * AddChip;
                    return Chips;
                }

                case 80: // ThinDeck：缺牌数 × GrowthMult（标准 52 张）
                    Mult = CalcThinDeckMult(state);
                    return 0;
            }
            return 0;
        }

        public double OnJokerMult(ScoringContext ctx)
        {
            var state = ctx.State;
            switch (JokerType)
            {
                case 5:
                case 6:
                case 7:
                case 8:
                case 9: // HandMultJoker
                    return ctx.ContainsHandType((HandType)TargetHandType) ? MultBonus : 0;

                case 40: // AbstractJoker：每个知情者槽位 +MultPerJoker
                    return InitMult + state.Jokers.Count * MultPerJoker;

                case 55: // DiscordMult：剩余弃牌 >= MinDiscards 时 +MultValue
                    return state.DiscardsRemaining >= MinDiscards ? MultValue : 0;

                case 61: // HandAllLevelMult：所有牌型等级之和 × Coefficient
                {
                    // 公信之冠只统计牌型面板上的 9 种基础牌型，不能把未展示的稀有牌型按 1 级也计入。
                    int total = 0;
                    HandType[] panelHands =
                    {
                        HandType.StraightFlush, HandType.FourOfAKind, HandType.FullHouse, HandType.Flush,
                        HandType.Straight, HandType.ThreeOfAKind, HandType.TwoPair, HandType.Pair, HandType.HighCard,
                    };
                    foreach (var handType in panelHands) total += state.GetHandLevel(handType);
                    return total * Coefficient;
                }

                case 65: // HandGrow：每次计分只判定一次，包含目标牌型则永久 +GrowthMult
                    if (AccumulatedFlag) return Mult;
                    AccumulatedFlag = true;
                    if (ctx.ContainsHandType((HandType)TargetHandType)) Mult += GrowthMult;
                    return Mult;

                case 68: // Poor2：未计分牌按 TriggerCount 攒次数成长
                {
                    int nonScoring = Math.Max(0, ctx.PlayCards.Count - ctx.Cards.Count);
                    if (nonScoring <= 0) return Mult;
                    PendingNonScoring += nonScoring;
                    int times = (int)Math.Floor(PendingNonScoring / TriggerCount);
                    if (times > 0)
                    {
                        Mult += times * GrowthMult;
                        PendingNonScoring %= (int)TriggerCount;
                    }
                    return Mult;
                }

                case 75: // FullHand：计分牌张数恰好 5 时永久 +GrowthMult
                    if (ctx.Cards.Count == ScoreCount) Mult += GrowthMult;
                    return Mult;

                case 76: // TwoCrads：计分牌张数恰好 2 时 +Mult
                    return ctx.Cards.Count == ScoreCount ? Mult : 0;

                case 80: return Mult; // ThinDeck 已在 OnJokerChips 计算 Mult

                case 84: // SparePair：未计分牌恰为 2 张时永久 +GrowthMult
                {
                    int nonScoring = Math.Max(0, ctx.PlayCards.Count - ctx.Cards.Count);
                    if (nonScoring == UnScoreCount) Mult += GrowthMult;
                    return Mult;
                }

                case 85: // PlainCards：计分牌中无强化牌每张 +AddMult
                {
                    int count = 0;
                    foreach (var card in ctx.Cards)
                        if (!card.BuffType.HasValue || (int)card.BuffType.Value <= 0) count++;
                    Mult = count * AddMult;
                    return Mult;
                }
            }
            return 0;
        }

        public double OnJokerMultMul(ScoringContext ctx)
        {
            var state = ctx.State;
            switch (JokerType)
            {
                case 19: // Tribe
                case 30: // Order
                    return ctx.ContainsHandType((HandType)TargetHandType) ? MultValue : 1.0;

                case 38: return MultMultiplier; // Hologram
                case 42: return state.HandsRemaining == 1 ? P(1, 3) : 1.0; // Acrobat
                case 44: // SteelJoker：全牌组中带指定强化的牌数按 TriggerCount 折倍率
                {
                    if (TriggerCount <= 0) return 1.0;
                    int count = 0;
                    CountBuffInSet(state.DeckCards, ref count);
                    CountBuffInSet(state.HandCards, ref count);
                    CountBuffInSet(state.PlayedCards, ref count);
                    CountBuffInSet(state.DiscardPile, ref count);
                    int times = (int)Math.Floor(count / TriggerCount);
                    return times <= 0 ? 1.0 : 1 + times * MultPerCard;
                }
                case 47: return MultMultiplier; // Vampire
                case 50: return MultMultiplier; // UseItem
                case 52: return MultMultiplier; // DiscordGrow
                case 66: return MultMultiplier; // OneTurnKill
                case 71: // RefreshStronger2
                    return MultMultiplier + RefreshTimes(state) * MultGrowthMul;

                case 79: // FaceDestruction：本次打出牌里的破碎牌累计 DestructCount
                {
                    double brokenCount = CountBroken(ctx);
                    if (brokenCount > 0) DestructCount += brokenCount;
                    if (DestructCount > 0)
                    {
                        MultMultiplier = BaseMult + GrowthMult * DestructCount;
                        return MultMultiplier;
                    }
                    return BaseMult;
                }

                case 81: // LuckyTrigger：幸运牌触发次数累计，按次成长倍率
                {
                    if (ctx.LuckyTriggerCount > 0) LuckyTriggerCount += ctx.LuckyTriggerCount;
                    MultMultiplier = BaseMult + GrowthMult * LuckyTriggerCount;
                    return MultMultiplier;
                }

                case 82: // MarkVariety
                {
                    // 忠实复刻反编译 Lua：内部局部变量 value 未赋值，导致 each buffed card 都计数（非去重）
                    int count = 0;
                    CountBuffed(state.DeckCards, ref count);
                    CountBuffed(state.HandCards, ref count);
                    CountBuffed(state.DiscardPile, ref count);
                    CountBuffed(state.PlayedCards, ref count);
                    if (count > 0)
                    {
                        MultMultiplier = 1 + count * GrowthMult;
                        return MultMultiplier;
                    }
                    return 1.0;
                }
            }
            return 1.0;
        }

        // ───────────────────────── 辅助 ─────────────────────────

        private double RefreshTimes(ScarletGameState state)
        {
            int interval = RefreshInterval <= 0 ? 1 : RefreshInterval;
            int effective = SavedRefreshCount + state.ShopRefreshCount - RefreshCountAfterBuy;
            return Math.Floor(effective / (double)interval);
        }

        private bool CalcUniqueRanks(ScoringContext ctx)
        {
            if (ctx.Cards.Count < 2) return false;
            var seen = new HashSet<int>();
            foreach (var card in ctx.Cards)
                if (!seen.Add(card.Number)) return false;
            return true;
        }

        private double CalcThinDeckMult(ScarletGameState state)
        {
            int deckCount = state.GetAllDeckCardsCount();
            if (deckCount <= 0) return 0;
            var constants = _configConstants ?? new ScarletGameConstants();
            double standard = constants.PokerSuitCount * constants.PokerNumberCount;
            return Math.Max(standard - deckCount, 0) * GrowthMult;
        }

        // ThinDeck 需要配置常量；在 Create 时由调用方绑定，避免每个钩子传 config。
        private ScarletGameConstants? _configConstants;
        public void BindConfig(ScarletGambitConfig config) => _configConstants = config.GameConstants;

        private static void CountBuff(IReadOnlyList<ScarletCard> cards, int buffId, ref int count)
        {
            foreach (var c in cards)
                if (c.BuffType.HasValue && (int)c.BuffType.Value == buffId) count++;
        }

        private void CountBuffInSet(IReadOnlyList<ScarletCard> cards, ref int count)
        {
            foreach (var c in cards)
                if (c.BuffType.HasValue && BuffTypes.Contains((int)c.BuffType.Value)) count++;
        }

        private static void CountBuffed(IReadOnlyList<ScarletCard> cards, ref int count)
        {
            foreach (var c in cards)
                if (c.BuffType.HasValue && (int)c.BuffType.Value > 0) count++;
        }

        /// <summary>
        /// 本次打出牌中破碎牌数量：Worst/Best 按 IsBroken 计数；
        /// Expected 口径把玻璃牌的期望击碎权重累加（不置 IsBroken，避免影响重触发）。
        /// </summary>
        private static double CountBroken(ScoringContext ctx)
        {
            double count = 0;
            foreach (var card in ctx.PlayCards)
            {
                if (card.IsBroken) count += 1;
                else if (ctx.RandomMode == ScarletRandomMode.Expected) count += card.GlassBreakExpectedWeight;
            }
            return count;
        }
    }
}