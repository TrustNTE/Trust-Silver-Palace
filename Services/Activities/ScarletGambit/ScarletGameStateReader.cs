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
    public sealed class ScarletGameStateOptions
    {
        /// <summary>当前关卡号；未配置时填 0，目标分完全以界面 OCR 为准。</summary>
        public int FixedFieldId { get; set; }

        /// <summary>当前回合号；未配置时填 0，同一局内不会因回合号变化重置账本。</summary>
        public int FixedRoundIndex { get; set; }

        /// <summary>出牌按钮模板最低分；低于该值视为当前不可出牌（动画/结算/商店界面）。</summary>
        public double MinPlayButtonScore { get; set; } = 0.50;

        /// <summary>是否识别左侧知情者槽位并注入求值账本。</summary>
        public bool RecognizeInformants { get; set; } = true;
    }

    /// <summary>
    /// 实机 HUD 状态读取器：
    /// - OCR 目标分/当前分/出牌次数/弃牌次数（PP-OCRv5 单行裁剪）；
    /// - 用 btu_PlayCard 模板判断当前是否可出牌；
    /// - 识别左侧知情者图标并映射到配置行，供策略按真实小丑计分。
    /// 任一关键字段 OCR 失败时返回低置信度，RoundCoordinator 会重试而不是盲出牌。
    /// </summary>
    public sealed class ScarletGameStateReader : IGameStateReader
    {
        private readonly IScarletScreenGateway _screen;
        private readonly IScarletOcrReader _ocr;
        private readonly ScarletGambitTemplateBank _bank;
        private readonly IScarletConfigRepository _configRepo;
        private readonly ScarletInformantRecognizer? _informants;
        private readonly ScarletGameStateOptions _options;

        public ScarletGameStateReader(
            IScarletScreenGateway screen,
            IScarletOcrReader ocr,
            ScarletGambitTemplateBank bank,
            IScarletConfigRepository configRepo,
            ScarletInformantRecognizer? informants = null,
            ScarletGameStateOptions? options = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _configRepo = configRepo ?? throw new ArgumentNullException(nameof(configRepo));
            _informants = informants;
            _options = options ?? new ScarletGameStateOptions();
        }

        public async Task<GameUiState> ReadAsync(CancellationToken ct)
        {
            using Mat? frame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
            if (frame == null || frame.Empty())
            {
                return new GameUiState
                {
                    StateConfidence = 0,
                    TargetScoreConfidence = 0,
                    TotalScoreConfidence = 0,
                    HandsRemainingConfidence = 0,
                    RawText = "截图失败",
                };
            }

            var targetOcr = await ReadRoiAsync(frame, ScarletGambitLayout.TargetScoreRoi, ct).ConfigureAwait(false);
            var totalOcr = await ReadRoiAsync(frame, ScarletGambitLayout.TotalScoreRoi, ct).ConfigureAwait(false);
            var handsOcr = await ReadRoiAsync(frame, ScarletGambitLayout.HandsRemainingRoi, ct).ConfigureAwait(false);
            var discardsOcr = await ReadRoiAsync(frame, ScarletGambitLayout.DiscardsRemainingRoi, ct).ConfigureAwait(false);

            int? target = ParseFirstInteger(targetOcr);
            int? total = ParseFirstInteger(totalOcr);
            int? hands = ParseFirstInteger(handsOcr);
            int? discards = ParseFirstInteger(discardsOcr);

            double targetConf = target.HasValue && !targetOcr.IsEmpty ? targetOcr.Confidence : 0;
            double totalConf = total.HasValue && !totalOcr.IsEmpty ? totalOcr.Confidence : 0;
            double handsConf = hands.HasValue && !handsOcr.IsEmpty ? handsOcr.Confidence : 0;

            // 未选牌时“出牌”按钮是暗色，只有选中手牌后才变成 btu_PlayCard 的米白色；
            // 因此牌桌/可操作锚点优先用始终可见的“弃牌”按钮，避免正常等待选牌时误判不可出牌。
            double discardAnchorScore = _bank.MatchInRoi(frame, ScarletGambitLayout.ButtonDiscardCard,
                ScarletGambitLayout.DiscardButtonRoi, out _);
            double playAnchorScore = _bank.MatchInRoi(frame, ScarletGambitLayout.ButtonPlayCard,
                ScarletGambitLayout.PlayButtonRoi, out _);
            double tableAnchorScore = Math.Max(discardAnchorScore, playAnchorScore);
            bool hasTableAnchor = tableAnchorScore >= _options.MinPlayButtonScore;

            bool roundWon = target.HasValue && total.HasValue && target.Value > 0 && total.Value >= target.Value;
            bool isPlayable = hasTableAnchor && hands.HasValue && hands.Value > 0 && !roundWon;

            var jokers = new List<ScarletJoker>();
            var jokerNames = new List<string>();
            if (_options.RecognizeInformants && _informants != null)
            {
                var recognized = _informants.Recognize(frame);
                foreach (var info in recognized)
                {
                    if (info.Entry == null) continue;
                    var config = _configRepo.Current;
                    var row = config.JokerRows.FirstOrDefault(r => r.Id == info.Entry.Id)
                              ?? config.FindJokerRow(null, info.Entry.Type);
                    if (row == null || !ScarletJoker.IsImplementedType(row.Type))
                    {
                        jokerNames.Add($"{info.Name}(未实现Type={info.Entry.Type})");
                        continue;
                    }

                    try
                    {
                        jokers.Add(ScarletJoker.Create(row, config));
                        jokerNames.Add($"{info.Name}(内点{info.Inliers})");
                    }
                    catch (Exception)
                    {
                        jokerNames.Add($"{info.Name}(映射失败)");
                    }
                }
            }

            double stateConf = targetConf > 0 && totalConf > 0 && handsConf > 0
                ? Math.Min(targetConf, Math.Min(totalConf, handsConf))
                : 0;

            string raw = $"目标={targetOcr.Text}({targetConf:0.00}) 当前={totalOcr.Text}({totalConf:0.00}) " +
                         $"出牌={handsOcr.Text}({handsConf:0.00}) 弃牌={discardsOcr.Text} " +
                         $"按钮={tableAnchorScore:0.00} 知情者=[{string.Join(",", jokerNames)}]";

            return new GameUiState
            {
                FieldId = _options.FixedFieldId,
                RoundIndex = _options.FixedRoundIndex,
                TargetScore = target ?? 0,
                TotalScore = total ?? 0,
                HandsRemaining = hands ?? 0,
                DiscardsRemaining = discards ?? 0,
                IsPlayable = isPlayable,
                IsRoundWon = roundWon,
                IsRunEnded = false,
                StateConfidence = stateConf,
                TargetScoreConfidence = targetConf,
                TotalScoreConfidence = totalConf,
                HandsRemainingConfidence = handsConf,
                RawText = raw,
                Jokers = jokers,
            };
        }

        private async Task<ScarletOcrResult> ReadRoiAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            return await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
        }

        private static int? ParseFirstInteger(ScarletOcrResult ocr)
        {
            if (ocr.IsEmpty) return null;
            Match m = Regex.Match(ocr.Text, @"\d+");
            return m.Success && int.TryParse(m.Value, out int n) ? n : null;
        }
    }
}