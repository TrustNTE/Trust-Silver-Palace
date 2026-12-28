using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    /// <summary>
    /// 桌边服务升级决策：当刷到优先级更高的知情者但槽位/金币不够时，出售手里评分更低的弱知情者；
    /// 火漆槽位满且刷到可买的进攻型道具时，出售摧毁/溢流等无收益印章腾位。
    /// 每次出售都重新读取界面，出售失败（宿命不可卖）不会重复点击同一格。
    /// </summary>
    public sealed class ScarletTableSideOptimizer
    {
        private readonly IScarletScreenGateway _screen;
        private readonly IScarletOcrReader _ocr;
        private readonly ScarletInformantRecognizer _informants;
        private readonly ScarletTableSideService _tableSide;
        private readonly IScarletTableSideContextReader _contextReader;
        private readonly TableSideServiceOptions _options;

        public ScarletTableSideOptimizer(
            IScarletScreenGateway screen,
            IScarletOcrReader ocr,
            ScarletInformantRecognizer informants,
            ScarletTableSideService tableSide,
            IScarletTableSideContextReader contextReader)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
            _informants = informants ?? throw new ArgumentNullException(nameof(informants));
            _tableSide = tableSide ?? throw new ArgumentNullException(nameof(tableSide));
            _contextReader = contextReader ?? throw new ArgumentNullException(nameof(contextReader));
            _options = tableSide.Options;
        }

        public async Task OptimizeAsync(Mat frame, TableSidePurchaseContext context,
            IReadOnlyList<TableSideOffer> offers, Action<string, string>? log, CancellationToken ct = default)
        {
            if (frame == null || frame.Empty() || context == null || offers == null) return;
            if (_options.MaxReplacementsPerVisit <= 0) return;
            if (!context.Funds.HasValue || !context.FreeInformantSlots.HasValue) return;

            int round = context.RoundNumber ?? 0;
            bool earlyOrUnknown = round <= 0 || round <= _options.EarlyRoundCutoff;
            int reserve = earlyOrUnknown ? _options.EarlyReserveGold : _options.LateReserveGold;

            var strongIncoming = offers
                .Where(o => !o.IsEmptySlot && o.Buff != null && o.Buff.Category == ScarletBuffCategory.Joker
                            && _tableSide.GetJokerPriorityIndex(o.Buff.Name, earlyOrUnknown) >= 0)
                .Select(o => new
                {
                    Offer = o,
                    Value = _tableSide.EvaluateJokerValue(o.Buff, earlyOrUnknown),
                    Priority = _tableSide.GetJokerPriorityIndex(o.Buff!.Name, earlyOrUnknown),
                })
                .OrderBy(x => x.Priority)
                .ThenBy(x => x.Offer.Index)
                .ToList();

            int replacements = 0;
            var failedKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var incoming in strongIncoming)
            {
                if (replacements >= _options.MaxReplacementsPerVisit) break;
                if (!context.FreeInformantSlots.HasValue || !context.Funds.HasValue) break;

                bool needSlot = context.FreeInformantSlots.Value <= 0;
                bool needFunds = context.Funds.Value < incoming.Offer.EffectivePrice + reserve;
                if (!needSlot && !needFunds) continue;
                // 只有高价值目标才值得卖牌凑金币；普通目标仅在腾槽位时替换。
                if (!needSlot && incoming.Value < 110) continue;

                bool sold = await TrySellWeakInformantAsync(context, incoming.Value, needFunds,
                    earlyOrUnknown, failedKeys, log, ct).ConfigureAwait(false);
                if (!sold) break;
                replacements++;
            }

            await TryFreeSealSlotAsync(context, offers, reserve, log, ct).ConfigureAwait(false);
        }

        private async Task<bool> TrySellWeakInformantAsync(TableSidePurchaseContext context, int incomingValue,
            bool needFunds, bool earlyOrUnknown, HashSet<string> failedKeys, Action<string, string>? log, CancellationToken ct)
        {
            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty() || !_tableSide.IsShopOpen(frame, out _))
                return false;

            var owned = _informants.Recognize(frame)
                .Where(x => x.Entry != null)
                .Select(x => new
                {
                    Info = x,
                    Value = _tableSide.EvaluateJokerValue(x.Entry, earlyOrUnknown),
                    Name = x.Name,
                })
                .Where(x => x.Value < incomingValue)
                .OrderBy(x => x.Value)
                .ThenByDescending(x => x.Info.Entry?.Sell ?? 0)
                .ToList();

            foreach (var candidate in owned)
            {
                string key = $"{candidate.Name}#{candidate.Info.SlotIndex}";
                if (!failedKeys.Add(key)) continue;

                int slot = candidate.Info.SlotIndex;
                if (slot < 0 || slot >= ScarletGambitLayout.InformantSlotRois.Length) continue;
                ScarletRoi slotRoi = ScarletGambitLayout.InformantSlotRois[slot];
                int iconX = slotRoi.CenterX;
                int iconY = slotRoi.CenterY;
                int sellX = ScarletGambitLayout.InformantSellButtonX;
                int sellY = slotRoi.Y1 + ScarletGambitLayout.InformantSellButtonYOffset;

                Log(log, "INFO", $"发现更强知情者（评分 {incomingValue}），尝试出售弱知情者 {candidate.Name}（评分 {candidate.Value}，槽位 {slot + 1}）");
                await _screen.ClickLogicalAsync(iconX, iconY, ct).ConfigureAwait(false);
                await Task.Delay(450, ct).ConfigureAwait(false);
                await _screen.ClickLogicalAsync(sellX, sellY, ct).ConfigureAwait(false);
                await Task.Delay(650, ct).ConfigureAwait(false);

                using Mat? after = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (after == null || after.Empty()) return false;
                var refreshed = await _contextReader.ReadAsync(after, ct).ConfigureAwait(false);
                if (refreshed.FreeInformantSlots.HasValue && context.FreeInformantSlots.HasValue
                    && refreshed.FreeInformantSlots.Value > context.FreeInformantSlots.Value)
                {
                    context.FreeInformantSlots = refreshed.FreeInformantSlots;
                    context.Funds = refreshed.Funds ?? context.Funds;
                    Log(log, "INFO",
                        $"已出售 {candidate.Name}，金币={context.Funds:0}，知情者空位={context.FreeInformantSlots}");
                    return true;
                }

                // 可能是宿命牌不可卖，或按钮位置/点击未生效：关闭面板并标记该槽位，避免重复尝试。
                Log(log, "WARN", $"{candidate.Name} 未被出售（可能为宿命不可卖或点击未生效），跳过该槽位");
                await _screen.ClickLogicalAsync(ScarletGambitLayout.InformantBlankCloseX,
                    ScarletGambitLayout.InformantBlankCloseY, ct).ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            return false;
        }

        private async Task TryFreeSealSlotAsync(TableSidePurchaseContext context,
            IReadOnlyList<TableSideOffer> offers, int reserve, Action<string, string>? log, CancellationToken ct)
        {
            if (!context.FreeSealSlots.HasValue || context.FreeSealSlots.Value > 0) return;
            if (!context.Funds.HasValue) return;

            bool hasGoodTarot = offers.Any(o => !o.IsEmptySlot
                && _tableSide.IsPriorityTarot(o.Buff,
                    (context.RoundNumber ?? 0) <= 0 || (context.RoundNumber ?? 0) <= _options.EarlyRoundCutoff));
            if (!hasGoodTarot) return;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!context.FreeSealSlots.HasValue || context.FreeSealSlots.Value > 0) break;
                using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (frame == null || frame.Empty() || !_tableSide.IsShopOpen(frame, out _)) break;

                int iconX = attempt == 0
                    ? ScarletGambitLayout.SealIconTwoLeftX
                    : ScarletGambitLayout.SealIconOneX;
                int iconY = ScarletGambitLayout.SealIconTwoLeftY;
                await _screen.ClickLogicalAsync(iconX, iconY, ct).ConfigureAwait(false);
                await Task.Delay(450, ct).ConfigureAwait(false);

                using Mat? panelFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (panelFrame == null || panelFrame.Empty()) break;
                string desc = await ReadRoiTextAsync(panelFrame, ScarletGambitLayout.SealPanelDescRoi, ct)
                    .ConfigureAwait(false);
                string name = await ReadRoiTextAsync(panelFrame, ScarletGambitLayout.SealPanelNameRoi, ct)
                    .ConfigureAwait(false);
                bool badSeal = IsBadSealText(name, desc);
                if (!badSeal)
                {
                    await _screen.ClickLogicalAsync(ScarletGambitLayout.InformantBlankCloseX,
                        ScarletGambitLayout.InformantBlankCloseY, ct).ConfigureAwait(false);
                    await Task.Delay(300, ct).ConfigureAwait(false);
                    break;
                }

                Log(log, "INFO", $"火漆槽位已满且刷到可用道具，出售低效印章（“{name}” / “{desc}”）");
                await _screen.ClickLogicalAsync(ScarletGambitLayout.SealSellButtonX,
                    ScarletGambitLayout.SealSellButtonY, ct).ConfigureAwait(false);
                await Task.Delay(650, ct).ConfigureAwait(false);

                using Mat? after = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (after == null || after.Empty()) break;
                var refreshed = await _contextReader.ReadAsync(after, ct).ConfigureAwait(false);
                if (refreshed.FreeSealSlots.HasValue && refreshed.FreeSealSlots.Value > context.FreeSealSlots.Value)
                {
                    context.FreeSealSlots = refreshed.FreeSealSlots;
                    context.Funds = refreshed.Funds ?? context.Funds;
                    Log(log, "INFO", $"已出售低效火漆，火漆空位={context.FreeSealSlots}，金币={context.Funds:0}");
                }
                else
                {
                    Log(log, "WARN", "火漆出售未生效，停止继续尝试");
                    break;
                }
            }
        }

        private static bool IsBadSealText(string name, string desc)
        {
            string all = (name ?? string.Empty) + " " + (desc ?? string.Empty);
            // 花色转换还能配合“使用火漆”凑同族收尾，只在真正无收益的摧毁/溢流上腾槽位。
            return all.Contains("摧毁", StringComparison.Ordinal)
                   || all.Contains("秘密线索数量加倍", StringComparison.Ordinal)
                   || all.Contains("衰变", StringComparison.Ordinal)
                   || all.Contains("溢流", StringComparison.Ordinal);
        }

        private async Task<string> ReadRoiTextAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            var result = await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false);
            return (result?.Text ?? string.Empty).Trim();
        }

        private static void Log(Action<string, string>? log, string level, string message)
            => log?.Invoke(level, message);
    }
}