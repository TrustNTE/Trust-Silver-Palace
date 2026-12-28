using System;
using System.Collections.Generic;
using System.Linq;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    /// <summary>
    /// 整局状态服务：保存真实持有的知情者（含槽位与版本词条）、购买流水（第几次购买、火漆牌）、
    /// 实际牌型等级与当前主牌型。出牌策略读取这里的主牌型与完整 Buff，不依赖过期的固定模型。
    /// </summary>
    public sealed class ScarletRunStateService
    {
        private readonly List<ScarletInformantSnapshot> _ownedBuffs = new();
        private readonly List<ScarletPurchaseRecord> _purchases = new();
        private readonly Dictionary<HandType, int> _handLevels = ScarletGameState.CreateDefaultHandLevels();
        private int _runPurchaseCount;
        private int _shopPurchaseCount;
        private HandType? _focusHandType;

        public IReadOnlyList<ScarletInformantSnapshot> OwnedBuffs => _ownedBuffs;
        public IReadOnlyList<ScarletPurchaseRecord> Purchases => _purchases;
        public IReadOnlyDictionary<HandType, int> HandLevels => _handLevels;
        public int RunPurchaseCount => _runPurchaseCount;
        public int ShopPurchaseCount => _shopPurchaseCount;
        public HandType? FocusHandType => _focusHandType;

        public void ResetRun()
        {
            _ownedBuffs.Clear();
            _purchases.Clear();
            foreach (var key in _handLevels.Keys.ToList()) _handLevels[key] = 1;
            _runPurchaseCount = 0;
            _shopPurchaseCount = 0;
            _focusHandType = null;
        }

        public void BeginShopVisit() => _shopPurchaseCount = 0;

        public void ObserveUi(GameUiState ui, ScarletGambitConfig config)
        {
            if (ui.InformantSnapshots != null)
            {
                _ownedBuffs.Clear();
                _ownedBuffs.AddRange(ui.InformantSnapshots.OrderBy(s => s.SlotIndex));
            }
            if (ui.HandLevels != null)
            {
                foreach (var kv in ui.HandLevels)
                    if (kv.Value > 0) _handLevels[kv.Key] = kv.Value;
            }
            RecomputeFocus(config);
        }

        public void SetHandLevels(IReadOnlyDictionary<HandType, int> levels, ScarletGambitConfig config)
        {
            foreach (var kv in levels)
                if (kv.Value > 0) _handLevels[kv.Key] = kv.Value;
            RecomputeFocus(config);
        }

        public void RecordPurchase(ScarletBuffEntry? buff, string fallbackName, int price, int? roundNumber,
            ScarletGambitConfig config, HandType? upgradedType = null)
        {
            _runPurchaseCount++;
            _shopPurchaseCount++;
            bool isRedSeal = buff?.Category == ScarletBuffCategory.Tarot
                             || (buff?.CategoryName.Contains("火漆", StringComparison.Ordinal) ?? false)
                             || (buff?.Name.Contains("火漆", StringComparison.Ordinal) ?? false);
            _purchases.Add(new ScarletPurchaseRecord
            {
                RunPurchaseIndex = _runPurchaseCount,
                ShopPurchaseIndex = _shopPurchaseCount,
                RoundNumber = roundNumber,
                Name = buff?.Name ?? fallbackName,
                CategoryName = buff?.CategoryName ?? "未知",
                BuffId = buff?.Id ?? 0,
                Price = price,
                IsRedSeal = isRedSeal,
                IsPlanet = buff?.Category == ScarletBuffCategory.Planet || upgradedType.HasValue,
                TargetHandTypeName = upgradedType.HasValue ? ScarletCardText.GetHandTypeName(upgradedType.Value) : string.Empty,
            });
            RecomputeFocus(config);
        }

        public void RecomputeFocus(ScarletGambitConfig config)
        {
            // 只在本玩法实际存在的 9 种牌型里选主牌型，其他枚举项不会出现在牌型表里。
            var gameHandTypes = new[]
            {
                HandType.StraightFlush, HandType.FourOfAKind, HandType.FullHouse, HandType.Flush,
                HandType.Straight, HandType.ThreeOfAKind, HandType.TwoPair, HandType.Pair, HandType.HighCard,
            };
            // 基础值按实际计分强度排序：同花 50×6 是开局最稳的主力，其次顺子/三条，两对只适合过渡。
            var baseWeight = new Dictionary<HandType, double>
            {
                [HandType.Flush] = 2.0, [HandType.Straight] = 1.6, [HandType.ThreeOfAKind] = 1.4,
                [HandType.Pair] = 1.0, [HandType.TwoPair] = 0.8, [HandType.FullHouse] = 0.5,
                [HandType.FourOfAKind] = 0.3, [HandType.StraightFlush] = 0.2, [HandType.HighCard] = 0,
            };
            var weights = new Dictionary<HandType, double>();
            foreach (HandType type in gameHandTypes)
            {
                int lv = _handLevels.TryGetValue(type, out int v) && v > 0 ? v : 1;
                weights[type] = (lv - 1) * 2.0 + baseWeight[type];
            }

            foreach (var buff in _ownedBuffs)
            {
                var row = config.JokerRows.FirstOrDefault(r => r.Id == buff.BuffId);
                HandType? target = row != null ? GetTargetHandType(row) : null;
                if (target.HasValue && weights.ContainsKey(target.Value)) weights[target.Value] += 3.0;
            }

            _focusHandType = weights.OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key == HandType.HighCard ? 1 : 0)
                .ThenBy(kv => kv.Key)
                .Select(kv => (HandType?)kv.Key)
                .FirstOrDefault();
        }

        private static HandType? GetTargetHandType(ScarletJokerConfigRow row)
        {
            switch (row.Type)
            {
                case 5: case 10: return HandType.Pair;
                case 6: case 11: return HandType.ThreeOfAKind;
                case 7: case 12: return HandType.TwoPair;
                case 8: case 13: return HandType.Straight;
                case 9: case 14: return HandType.Flush;
                case 19:
                case 30:
                    if (row.Params.Count > 0)
                    {
                        int ht = (int)row.Params[0];
                        if (Enum.IsDefined(typeof(HandType), ht)) return (HandType)ht;
                    }
                    return null;
                default:
                    return null;
            }
        }

        public string Describe()
        {
            string buffs = _ownedBuffs.Count == 0
                ? "无"
                : string.Join(" | ", _ownedBuffs.Select(b =>
                    $"槽{b.SlotIndex + 1}:{b.Name}" +
                    (string.IsNullOrEmpty(b.AffixText) ? string.Empty : $"({b.AffixText})")));
            string focus = _focusHandType.HasValue
                ? ScarletCardText.GetHandTypeName(_focusHandType.Value)
                : "未定";
            string purchases = _purchases.Count == 0
                ? "暂无"
                : string.Join("，", _purchases.Select(p =>
                    $"#{p.RunPurchaseIndex}{(p.IsRedSeal ? "火漆:" + p.Name : p.Name)}{(p.Price > 0 ? "/" + p.Price + "金" : string.Empty)}"));
            return $"主牌型={focus} Buff=[{buffs}] 购买({_runPurchaseCount}次)=[{purchases}]";
        }
    }
}