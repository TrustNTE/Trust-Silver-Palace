using System;

namespace TrustSP.Models.ScarletGambit
{
    /// <summary>知情者槽位快照：名称、版本词条与槽位顺序都要保留，计分时版本会改变筹码/可信度。</summary>
    public sealed class ScarletInformantSnapshot
    {
        public int SlotIndex { get; init; }
        public string Name { get; init; } = string.Empty;
        public int BuffId { get; init; }
        public int JokerType { get; init; }
        public string CategoryName { get; init; } = string.Empty;
        public JokerEdition Edition { get; init; } = JokerEdition.Normal;
        public bool IsEternal { get; init; }
        public string AffixText { get; init; } = string.Empty;
    }

    /// <summary>本局购买流水：按整局序号与本次商店序号记录，火漆牌（塔罗）单独标记。</summary>
    public sealed class ScarletPurchaseRecord
    {
        public int RunPurchaseIndex { get; init; }
        public int ShopPurchaseIndex { get; init; }
        public int? RoundNumber { get; init; }
        public string Name { get; init; } = string.Empty;
        public string CategoryName { get; init; } = string.Empty;
        public int BuffId { get; init; }
        public int Price { get; init; }
        public bool IsRedSeal { get; init; }
        public bool IsPlanet { get; init; }
        public string TargetHandTypeName { get; init; } = string.Empty;
        public string Note { get; init; } = string.Empty;
    }

    /// <summary>火漆附加词条解析：桌面面板底部的“恐惧/狡猾/愉悦/狂热/宿命”会实际参与计分或槽位。</summary>
    public static class ScarletInformantPanelParser
    {
        public static JokerEdition ParseEdition(string? text, out bool isEternal, out string affixText)
        {
            isEternal = false;
            affixText = string.Empty;
            if (string.IsNullOrWhiteSpace(text)) return JokerEdition.Normal;

            string compact = text.Replace(" ", string.Empty).Replace("\n", "|");
            if (compact.Contains("宿命", StringComparison.Ordinal)) isEternal = true;

            var edition = JokerEdition.Normal;
            if (ContainsAny(compact, "恐惧", "恐俱", "惊惧"))
            {
                edition = JokerEdition.Foil;
                affixText = "恐惧";
            }
            else if (ContainsAny(compact, "狡猾", "狡黠", "狡滑"))
            {
                edition = JokerEdition.Holographic;
                affixText = "狡猾";
            }
            else if (ContainsAny(compact, "愉悦", "愉说", "偷悦"))
            {
                edition = JokerEdition.Polychrome;
                affixText = "愉悦";
            }
            else if (ContainsAny(compact, "狂热", "狂执"))
            {
                edition = JokerEdition.Negative;
                affixText = "狂热";
            }
            if (isEternal)
                affixText = string.IsNullOrEmpty(affixText) ? "宿命" : affixText + "+宿命";
            return edition;
        }

        private static bool ContainsAny(string text, params string[] keys)
        {
            foreach (string key in keys)
                if (text.Contains(key, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}