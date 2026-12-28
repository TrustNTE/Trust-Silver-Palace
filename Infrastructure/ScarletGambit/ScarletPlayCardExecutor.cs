using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace TrustSP.Infrastructure.ScarletGambit
{
    public sealed class ScarletPlayExecutorOptions
    {
        /// <summary>点击前重新识别手牌要求的最低置信度。</summary>
        public double MinCardConfidence { get; set; } = 0.60;

        /// <summary>逐张选牌点击间隔（毫秒）。</summary>
        public int ClickIntervalMs { get; set; } = 90;

        /// <summary>出牌按钮模板匹配阈值。</summary>
        public double PlayButtonThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;

        /// <summary>选牌后等待出牌按钮点亮的最长重试次数；只选 1 张牌时按钮动画会晚于点击完成。</summary>
        public int PlayButtonWaitAttempts { get; set; } = 15;

        /// <summary>出牌按钮点亮重试间隔（毫秒）。</summary>
        public int PlayButtonWaitIntervalMs { get; set; } = 80;
    }

    /// <summary>
    /// 实机出牌执行器：把策略返回的 CardId 映射为最新一次手牌识别的位置，
    /// 逐张点击选牌，再在出牌 ROI 内匹配 btu_PlayCard 并点击确认。
    /// 任何一步不确定都不盲点；按钮找不到时把已选牌逐张点回取消，返回未执行交给协调器重新识别。
    /// </summary>
    public sealed class ScarletPlayCardExecutor : IPlayCardExecutor, IScarletDiscardExecutor
    {
        private readonly IScarletScreenGateway _screen;
        private readonly ScarletHandCardRecognizer _recognizer;
        private readonly ScarletGambitTemplateBank _bank;
        private readonly ScarletPlayExecutorOptions _options;

        public ScarletPlayCardExecutor(
            IScarletScreenGateway screen,
            ScarletHandCardRecognizer recognizer,
            ScarletGambitTemplateBank bank,
            ScarletPlayExecutorOptions? options = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _recognizer = recognizer ?? throw new ArgumentNullException(nameof(recognizer));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _options = options ?? new ScarletPlayExecutorOptions();
        }

        public Task<ScarletPlayExecutionResult> PlayCardsAsync(IReadOnlyList<string> cardIds, CancellationToken ct)
            => SelectAndActAsync(cardIds, ScarletGambitLayout.ButtonPlayCard, ScarletGambitLayout.PlayButtonRoi,
                "出牌", ct);

        public Task<ScarletPlayExecutionResult> DiscardCardsAsync(IReadOnlyList<string> cardIds, CancellationToken ct)
            => SelectAndActAsync(cardIds, ScarletGambitLayout.ButtonDiscardCard, ScarletGambitLayout.DiscardButtonRoi,
                "弃牌", ct);

        private async Task<ScarletPlayExecutionResult> SelectAndActAsync(IReadOnlyList<string> cardIds,
            string buttonTemplate, ScarletRoi buttonRoi, string actionName, CancellationToken ct)
        {
            if (cardIds == null || cardIds.Count == 0)
                return Failed($"策略未选择任何{actionName}牌");

            if (cardIds.Distinct(StringComparer.Ordinal).Count() != cardIds.Count)
                return Failed("策略返回了重复 CardId");

            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty())
                return Failed("执行前截图失败");

            var snapshot = _recognizer.RecognizeHand(frame);
            if (snapshot.HandConfidence < _options.MinCardConfidence)
                return Failed($"执行前手牌置信度不足（{snapshot.HandConfidence:P0}），不点击");

            var targets = new List<RecognizedHandCard>();
            foreach (string id in cardIds)
            {
                var card = snapshot.FindCard(id);
                if (card == null)
                    return Failed($"最新手牌中找不到 {id}，放弃旧决策");

                if (card.Confidence < _options.MinCardConfidence)
                    return Failed($"{id} 置信度不足（{card.Confidence:P0}）");

                targets.Add(card);
            }

            var clickedCards = new List<string>();
            var clickedPositions = new List<ScarletPoint>();

            foreach (var card in targets)
            {
                ct.ThrowIfCancellationRequested();
                bool ok = await _screen.ClickLogicalAsync((int)Math.Round(card.CenterX),
                    (int)Math.Round(card.CenterY), ct).ConfigureAwait(false);
                if (!ok)
                {
                    await DeselectAsync(clickedCards, targets, ct).ConfigureAwait(false);
                    return Failed($"点击手牌 {card.CardId} 被安全守卫放弃");
                }

                clickedCards.Add(card.CardId);
                clickedPositions.Add(new ScarletPoint(card.CenterX, card.CenterY));
                if (_options.ClickIntervalMs > 0)
                    await Task.Delay(_options.ClickIntervalMs, ct).ConfigureAwait(false);
            }

            // 选牌后轮询出牌按钮：单张牌点击完成后按钮点亮有短暂延迟，不能在第一次截图就判失败并取消选牌。
            ScarletPoint playPoint = default;
            double score = 0;
            bool found = false;
            int attempts = Math.Max(1, _options.PlayButtonWaitAttempts);
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using Mat? afterSelect = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (afterSelect == null || afterSelect.Empty())
                {
                    if (attempt < attempts)
                    {
                        await Task.Delay(Math.Max(1, _options.PlayButtonWaitIntervalMs), ct).ConfigureAwait(false);
                        continue;
                    }
                    await DeselectAsync(clickedCards, targets, ct).ConfigureAwait(false);
                    return Failed("选牌后截图失败，已取消选牌");
                }

                if (_bank.TryMatch(afterSelect, buttonTemplate,
                        buttonRoi, _options.PlayButtonThreshold, out playPoint, out score))
                {
                    found = true;
                    break;
                }

                if (attempt < attempts)
                    await Task.Delay(Math.Max(1, _options.PlayButtonWaitIntervalMs), ct).ConfigureAwait(false);
            }

            if (!found)
            {
                await DeselectAsync(clickedCards, targets, ct).ConfigureAwait(false);
                return Failed($"未找到{actionName}按钮（最高分 {score:0.00}），已取消选牌");
            }

            bool actionClicked = await _screen.ClickLogicalAsync((int)Math.Round(playPoint.X),
                (int)Math.Round(playPoint.Y), ct).ConfigureAwait(false);
            if (!actionClicked)
                return Failed($"{actionName}按钮点击被安全守卫放弃");

            return new ScarletPlayExecutionResult
            {
                Executed = true,
                ClickedCardIds = clickedCards,
                ClickedPositions = clickedPositions,
            };
        }

        private async Task DeselectAsync(IReadOnlyList<string> clickedIds,
            IReadOnlyList<RecognizedHandCard> targets, CancellationToken ct)
        {
            if (clickedIds.Count == 0) return;
            foreach (string id in clickedIds.Reverse())
            {
                if (ct.IsCancellationRequested) return;
                var card = targets.FirstOrDefault(c => string.Equals(c.CardId, id, StringComparison.Ordinal));
                if (card == null) continue;
                try
                {
                    await _screen.ClickLogicalAsync((int)Math.Round(card.CenterX),
                        (int)Math.Round(card.CenterY), CancellationToken.None).ConfigureAwait(false);
                    if (_options.ClickIntervalMs > 0)
                        await Task.Delay(_options.ClickIntervalMs, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 取消选牌是尽力而为；失败交给 RoundCoordinator 重新识别手牌状态。
                }
            }
        }

        private static ScarletPlayExecutionResult Failed(string error) => new()
        {
            Executed = false,
            ErrorMessage = error,
        };
    }
}