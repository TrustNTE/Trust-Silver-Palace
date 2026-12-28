using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    /// <summary>一次牌桌火漆处理的结果。</summary>
    public sealed class ScarletSealStepResult
    {
        /// <summary>火漆计数/面板是否可读。false 时调用方直接跳过火漆去正常出牌，不能卡住整个回合。</summary>
        public bool Ready { get; init; }
        /// <summary>是否实际使用了火漆或出售了无收益火漆。</summary>
        public bool Changed { get; init; }
        /// <summary>是否按“这一手能直接收尾”的方案使用了火漆，Plan 中带需要写回账本的卡牌变化。</summary>
        public bool AppliedForFinish { get; init; }
        public ScarletSealPlan? Plan { get; init; }
        public int? RemainingSeals { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// 牌桌阶段的火漆印章自动处理：
    /// 只在火漆能让当前这一手直接达到目标分时使用，并选好对应的目标牌；
    /// 用了还差分的印章一律保留。溢流/衰变直接出售腾出槽位。
    /// 火漆计数读不到或面板 OCR 失败时只返回 Ready=false，调用方必须继续正常出牌，不能阻塞。
    /// </summary>
    public sealed class ScarletSealAutomationService
    {
        private readonly IScarletScreenGateway _screen;
        private readonly IScarletOcrReader _ocr;

        public ScarletSealAutomationService(
            IScarletScreenGateway screen,
            IScarletOcrReader ocr)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        }

        public async Task<ScarletSealStepResult> TryUseForFinishAsync(
            PlayDecisionContext ctx,
            HandRecognitionSnapshot snapshot,
            PlayDecision decision,
            CancellationToken ct,
            Action<string, string>? log = null)
        {
            if (ctx == null) throw new ArgumentNullException(nameof(ctx));
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (decision == null) throw new ArgumentNullException(nameof(decision));

            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty())
                return new ScarletSealStepResult { Ready = false, Message = "牌桌截图失败，跳过火漆" };

            var sealRead = await ReadSealUsedCountAsync(frame, ct).ConfigureAwait(false);
            int? count = sealRead.Count;
            if (!count.HasValue)
                return new ScarletSealStepResult { Ready = false, Message = $"牌桌火漆计数暂不可读（OCR “{sealRead.Raw}”），先正常出牌" };
            if (count.Value <= 0)
                return new ScarletSealStepResult { Ready = true, RemainingSeals = 0, Message = "当前没有火漆" };

            int beforeCount = count.Value;
            int iconX = beforeCount >= 2 ? ScarletGambitLayout.SealIconTwoLeftX : ScarletGambitLayout.SealIconOneX;
            int iconY = beforeCount >= 2 ? ScarletGambitLayout.SealIconTwoLeftY : ScarletGambitLayout.SealIconOneY;
            await _screen.ClickLogicalAsync(iconX, iconY, ct).ConfigureAwait(false);
            await Task.Delay(450, ct).ConfigureAwait(false);

            using Mat? panelFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (panelFrame == null || panelFrame.Empty())
            {
                await ClosePanelAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult { Ready = false, Message = "火漆面板截图失败，跳过火漆" };
            }

            string name = await ReadRoiTextAsync(panelFrame, ScarletGambitLayout.SealPanelNameRoi, ct).ConfigureAwait(false);
            string desc = await ReadRoiTextAsync(panelFrame, ScarletGambitLayout.SealPanelDescRoi, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(desc))
            {
                await ClosePanelAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult { Ready = false, Message = "火漆面板文字暂不可读，先正常出牌" };
            }

            Log(log, "INFO", $"火漆印章：{name} / {desc}");
            ScarletSealKind kind = ScarletSealPlanner.ResolveKind(name, desc);

            if (kind == ScarletSealKind.Disposable)
            {
                Log(log, "INFO", $"火漆印章“{name}”是无即时收益的摧毁/溢流型，出售腾位");
                bool sold = await TrySellSealAsync(beforeCount, ct).ConfigureAwait(false);
                if (!sold)
                {
                    await ClosePanelAsync(ct).ConfigureAwait(false);
                    return new ScarletSealStepResult { Ready = false, Message = "火漆出售未生效，跳过火漆" };
                }
                int? afterSell = await ReadSealCountAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult
                {
                    Ready = true,
                    Changed = true,
                    RemainingSeals = afterSell,
                    Message = $"已出售无收益火漆“{name}”",
                };
            }

            if (kind is ScarletSealKind.Unknown or ScarletSealKind.Unsupported)
            {
                Log(log, "INFO", $"火漆印章“{name}”无法精确评估收尾收益，保留不使用");
                await ClosePanelAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult
                {
                    Ready = true,
                    RemainingSeals = beforeCount,
                    Message = $"火漆“{name}”不参与自动使用",
                };
            }

            var plan = ScarletSealPlanner.Plan(ctx, decision, name, desc, new ScarletScoreCalculator(ctx.Config));
            if (!plan.ShouldUse)
            {
                Log(log, "INFO", $"火漆印章“{name}”暂不使用：{plan.Reason}");
                await ClosePanelAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult
                {
                    Ready = true,
                    RemainingSeals = beforeCount,
                    Message = plan.Reason,
                };
            }

            var targets = new List<RecognizedHandCard>();
            foreach (var change in plan.Changes)
            {
                var card = snapshot.FindCard(change.CardId);
                if (card == null || card.CenterX <= 0 || card.CenterY <= 0)
                {
                    Log(log, "WARN", $"火漆“{name}”的目标牌 {change.CardId} 不在最新手牌快照中，取消本次使用");
                    await ClosePanelAsync(ct).ConfigureAwait(false);
                    return new ScarletSealStepResult { Ready = false, Message = "火漆目标牌定位失败" };
                }
                targets.Add(card);
            }

            Log(log, "INFO", $"火漆“{name}”可用于收尾：{plan.Reason}；目标 [{string.Join(" ", targets.Select(TargetName))}]");
            await _screen.ClickLogicalAsync(ScarletGambitLayout.SealUseButtonX,
                ScarletGambitLayout.SealUseButtonY, ct).ConfigureAwait(false);
            await Task.Delay(650, ct).ConfigureAwait(false);

            foreach (var card in targets)
            {
                await _screen.ClickLogicalAsync((int)Math.Round(card.CenterX),
                    (int)Math.Round(card.CenterY), ct).ConfigureAwait(false);
                await Task.Delay(220, ct).ConfigureAwait(false);
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
            await _screen.ClickLogicalAsync(ScarletGambitLayout.SealTargetConfirmX,
                ScarletGambitLayout.SealTargetConfirmY, ct).ConfigureAwait(false);
            await Task.Delay(900, ct).ConfigureAwait(false);

            using Mat? after = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            var afterRead = after == null || after.Empty()
                ? (Count: (int?)null, Raw: string.Empty)
                : await ReadSealUsedCountAsync(after, ct).ConfigureAwait(false);
            int? afterCount = afterRead.Count;
            if (afterCount.HasValue && afterCount.Value >= beforeCount)
            {
                Log(log, "WARN", $"火漆“{name}”使用后计数未减少（{beforeCount}→{afterCount.Value}），不按使用成功处理");
                await ClosePanelAsync(ct).ConfigureAwait(false);
                return new ScarletSealStepResult { Ready = false, Message = "火漆使用未生效" };
            }

            Log(log, "INFO",
                $"已使用火漆“{name}”于 [{string.Join(" ", targets.Select(TargetName))}]，预计本手 {plan.PredictedScore:0.##} 分收尾，剩余 {afterCount?.ToString() ?? "?"} 枚");
            return new ScarletSealStepResult
            {
                Ready = true,
                Changed = true,
                AppliedForFinish = true,
                Plan = plan,
                RemainingSeals = afterCount,
                Message = plan.Reason,
            };
        }

        private static string TargetName(RecognizedHandCard card)
            => $"{card.ToCard().GetFullName()}({card.CardId})";

        private async Task<bool> TrySellSealAsync(int beforeCount, CancellationToken ct)
        {
            await _screen.ClickLogicalAsync(ScarletGambitLayout.SealSellButtonX,
                ScarletGambitLayout.SealSellButtonY, ct).ConfigureAwait(false);
            await Task.Delay(650, ct).ConfigureAwait(false);
            using Mat? after = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (after == null || after.Empty()) return false;
            var afterRead = await ReadSealUsedCountAsync(after, ct).ConfigureAwait(false);
            int? afterCount = afterRead.Count;
            return afterCount.HasValue && afterCount.Value < beforeCount;
        }

        private async Task<int?> ReadSealCountAsync(CancellationToken ct)
        {
            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty()) return null;
            return (await ReadSealUsedCountAsync(frame, ct).ConfigureAwait(false)).Count;
        }

        private async Task<(int? Count, string Raw)> ReadSealUsedCountAsync(Mat frame, CancellationToken ct)
        {
            string text = await ReadRoiTextAsync(frame, ScarletGambitLayout.TableSealTitleRoi, ct).ConfigureAwait(false);
            int? parsed = ParseSealCount(text);
            if (parsed.HasValue) return (parsed, text);

            // 兼容桌边服务布局下的旧 ROI，只做兜底；读不到就返回 null，由调用方跳过火漆。
            string fallback = await ReadRoiTextAsync(frame, ScarletGambitLayout.SealTitleRoi, ct).ConfigureAwait(false);
            return (ParseSealCount(fallback), string.IsNullOrEmpty(fallback) ? text : $"{text}|{fallback}");
        }

        private async Task ClosePanelAsync(CancellationToken ct)
        {
            await _screen.ClickLogicalAsync(ScarletGambitLayout.InformantBlankCloseX,
                ScarletGambitLayout.InformantBlankCloseY, ct).ConfigureAwait(false);
            await Task.Delay(280, ct).ConfigureAwait(false);
        }

        private static int? ParseSealCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            Match m = Regex.Match(text, @"(\d)\s*/\s*(\d)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int used)) return used;
            Match digits = Regex.Match(text, @"(\d)(\d)\s*$");
            if (digits.Success && int.TryParse(digits.Groups[1].Value, out int fallback)) return fallback;
            return null;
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