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

        /// <summary>“点击继续”结算按钮模板最低分；命中后不再读取已隐藏的顶部 HUD。</summary>
        public double ContinueScreenThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;

        /// <summary>是否识别左侧知情者槽位并注入求值账本。</summary>
        public bool RecognizeInformants { get; set; } = true;

        /// <summary>每回合开始时打开牌型面板 OCR 实际等级，关闭后继续出牌。</summary>
        public bool ReadHandLevels { get; set; } = true;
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
        private string _scanCacheKey = string.Empty;
        private IReadOnlyDictionary<int, ScarletInformantSnapshot>? _panelSnapshotCache;
        private IReadOnlyDictionary<HandType, int>? _rulesLevelsCache;
        private string _rulesDiagnostics = string.Empty;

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

            // 结算界面会隐藏顶部目标分/累计分/出牌次数；先认“点击空白处继续”锚点，
            // 避免把过场画面里的旧 HUD 读数误当成出牌后的新状态。
            double continueScore = _bank.MatchInRoi(frame, ScarletGambitLayout.ButtonContinue,
                ScarletGambitLayout.ContinueButtonRoi, out _);
            if (continueScore >= _options.ContinueScreenThreshold)
            {
                var titleOcr = await ReadRoiAsync(frame, ScarletGambitLayout.ResultTitleRoi, ct).ConfigureAwait(false);
                string title = titleOcr.Text ?? string.Empty;
                bool won = title.Contains("成功") || title.Contains("胜利") || title.Contains("获胜") || title.Contains("通过");
                bool lost = title.Contains("失败") || title.Contains("落败") || title.Contains("未过线");
                return new GameUiState
                {
                    FieldId = _options.FixedFieldId,
                    RoundIndex = _options.FixedRoundIndex,
                    IsPlayable = false,
                    IsSettlementScreen = true,
                    IsRoundWon = won,
                    IsRunEnded = lost,
                    StateConfidence = 1.0,
                    TargetScoreConfidence = 1.0,
                    TotalScoreConfidence = 1.0,
                    HandsRemainingConfidence = 1.0,
                    RawText = $"[结算画面] 继续按钮={continueScore:0.00} 标题=“{title}”",
                };
            }

            // 失败结算没有 Victory 版式的 btu_Continue，标题固定在上方正中的“竞秘失败”；
            // 提前识别为结算画面，避免出牌后空等 25 秒再报置信度不足。
            var failTitleOcr = await ReadRoiAsync(frame, ScarletGambitLayout.FailureTitleRoi, ct).ConfigureAwait(false);
            string failTitle = failTitleOcr.Text ?? string.Empty;
            if (failTitle.Contains("失败") && failTitleOcr.Confidence >= 0.25)
            {
                return new GameUiState
                {
                    FieldId = _options.FixedFieldId,
                    RoundIndex = _options.FixedRoundIndex,
                    IsPlayable = false,
                    IsSettlementScreen = true,
                    IsRoundWon = false,
                    IsRunEnded = true,
                    StateConfidence = 1.0,
                    TargetScoreConfidence = 1.0,
                    TotalScoreConfidence = 1.0,
                    HandsRemainingConfidence = 1.0,
                    RawText = $"[失败结算] 标题=“{failTitle}”",
                };
            }

            var targetOcr = await ReadRoiAsync(frame, ScarletGambitLayout.TargetScoreRoi, ct).ConfigureAwait(false);
            var totalOcr = await ReadRoiAsync(frame, ScarletGambitLayout.TotalScoreRoi, ct).ConfigureAwait(false);
            var handsOcr = await ReadRoiAsync(frame, ScarletGambitLayout.HandsRemainingRoi, ct).ConfigureAwait(false);
            var discardsOcr = await ReadRoiAsync(frame, ScarletGambitLayout.DiscardsRemainingRoi, ct).ConfigureAwait(false);
            var roundOcr = await ReadRoiAsync(frame, ScarletGambitLayout.RoundTextRoi, ct).ConfigureAwait(false);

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

            // 同一回合只做一次重交互扫描（点知情者面板/打开牌型表），避免每次出牌都点开面板拖慢决策。
            string roundKey = $"{roundOcr.Text}|{target}";
            if (isPlayable && !string.Equals(_scanCacheKey, roundKey, StringComparison.Ordinal))
            {
                _panelSnapshotCache = await ScanInformantPanelsAsync(frame, ct).ConfigureAwait(false);
                _rulesLevelsCache = _options.ReadHandLevels
                    ? await ReadRulesLevelsAsync(ct).ConfigureAwait(false)
                    : null;
                _scanCacheKey = roundKey;
            }

            var recognized = new List<ScarletRecognizedInformant>();
            var snapshots = new List<ScarletInformantSnapshot>();
            var fallbackDiagnostics = new List<string>();
            if (_options.RecognizeInformants && _informants != null)
            {
                recognized.AddRange(_informants.Recognize(frame));
                var panelBySlot = _panelSnapshotCache;

                if (panelBySlot != null)
                {
                    foreach (var kv in panelBySlot)
                    {
                        int slot = kv.Key;
                        var snap = kv.Value;
                        var existing = recognized.FirstOrDefault(r => r.SlotIndex == slot);
                        if (existing != null)
                        {
                            if (!string.IsNullOrEmpty(snap.Name))
                            {
                                existing = new ScarletRecognizedInformant
                                {
                                    SlotIndex = slot,
                                    IconName = snap.Name,
                                    Name = snap.Name,
                                    Entry = _informants.MatchByTitle(snap.Name),
                                    Inliers = existing.Inliers,
                                };
                                recognized.RemoveAll(r => r.SlotIndex == slot);
                                recognized.Add(existing);
                            }
                        }
                        else if (!string.IsNullOrEmpty(snap.Name))
                        {
                            recognized.Add(new ScarletRecognizedInformant
                            {
                                SlotIndex = slot,
                                IconName = snap.Name,
                                Name = snap.Name,
                                Entry = _informants.MatchByTitle(snap.Name),
                                Inliers = -1,
                            });
                        }
                        snapshots.Add(snap);
                    }
                }

                // 面板 OCR 未补齐全部槽位时，再用图标识别结果兜底并补点未识别槽位。
                int occupied = await ReadInformantOccupiedCountAsync(frame, ct).ConfigureAwait(false);
                if (occupied > recognized.Count)
                {
                    var knownSlots = new HashSet<int>(recognized.Select(r => r.SlotIndex));
                    for (int slot = 0; slot < ScarletGambitLayout.InformantSlotRois.Length && recognized.Count < occupied; slot++)
                    {
                        if (knownSlots.Contains(slot)) continue;
                        var slotRoi = ScarletGambitLayout.InformantSlotRois[slot];
                        var (title, snap) = await ReadInformantPanelSlotAsync(slot, slotRoi, ct).ConfigureAwait(false);
                        fallbackDiagnostics.Add($"{slot}:{title}");
                        var entry = _informants.MatchByTitle(title);
                        if (entry != null)
                        {
                            recognized.Add(new ScarletRecognizedInformant
                            {
                                SlotIndex = slot,
                                IconName = entry.Icon ?? string.Empty,
                                Name = entry.Name,
                                Entry = entry,
                                Inliers = -1,
                            });
                            snapshots.RemoveAll(s => s.SlotIndex == slot);
                            if (snap != null) snapshots.Add(snap);
                        }
                    }
                }
            }

            var jokers = new List<ScarletJoker>();
            var jokerNames = new List<string>();
            var finalSnapshots = new List<ScarletInformantSnapshot>();
            foreach (var info in recognized.OrderBy(r => r.SlotIndex))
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

                var snap = snapshots.FirstOrDefault(s => s.SlotIndex == info.SlotIndex);
                var edition = snap?.Edition ?? JokerEdition.Normal;
                bool eternal = snap?.IsEternal ?? false;
                string affix = snap?.AffixText ?? string.Empty;
                try
                {
                    jokers.Add(ScarletJoker.Create(row, config, edition, eternal));
                    string mark = !string.IsNullOrEmpty(affix)
                        ? affix
                        : edition != JokerEdition.Normal ? edition.ToString() : string.Empty;
                    jokerNames.Add($"{info.Name}{(string.IsNullOrEmpty(mark) ? string.Empty : "[" + mark + "]")}(内点{info.Inliers})");
                    finalSnapshots.Add(new ScarletInformantSnapshot
                    {
                        SlotIndex = info.SlotIndex,
                        Name = info.Name,
                        BuffId = info.Entry.Id,
                        JokerType = info.Entry.Type,
                        CategoryName = info.Entry.CategoryName,
                        Edition = edition,
                        IsEternal = eternal,
                        AffixText = affix,
                    });
                }
                catch (Exception)
                {
                    jokerNames.Add($"{info.Name}(映射失败)");
                }
            }

            double stateConf = targetConf > 0 && totalConf > 0 && handsConf > 0
                ? Math.Min(targetConf, Math.Min(totalConf, handsConf))
                : 0;

            string fallbackRaw = fallbackDiagnostics.Count > 0
                ? $" 补识=[{string.Join(",", fallbackDiagnostics)}]"
                : string.Empty;
            string rulesRaw = _rulesLevelsCache != null && _rulesLevelsCache.Count > 0
                ? " 等级=[" + string.Join(",", _rulesLevelsCache.Where(kv => kv.Value > 1)
                    .Select(kv => $"{ScarletCardText.GetHandTypeName(kv.Key)}Lv{kv.Value}")) + "]"
                : string.Empty;
            if (!string.IsNullOrEmpty(_rulesDiagnostics)) rulesRaw += $" 等级诊断=[{_rulesDiagnostics}]";
            string raw = $"目标={targetOcr.Text}({targetConf:0.00}) 当前={totalOcr.Text}({totalConf:0.00}) " +
                         $"出牌={handsOcr.Text}({handsConf:0.00}) 弃牌={discardsOcr.Text} 回合={roundOcr.Text} " +
                         $"按钮={tableAnchorScore:0.00} 知情者=[{string.Join(",", jokerNames)}]{fallbackRaw}{rulesRaw}";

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
                InformantNames = finalSnapshots.Select(s => s.Name).ToList(),
                InformantSnapshots = finalSnapshots,
                HandLevels = _rulesLevelsCache,
            };
        }

        private async Task<IReadOnlyDictionary<int, ScarletInformantSnapshot>> ScanInformantPanelsAsync(
            Mat frame, CancellationToken ct)
        {
            var result = new Dictionary<int, ScarletInformantSnapshot>();
            int occupied = await ReadInformantOccupiedCountAsync(frame, ct).ConfigureAwait(false);
            if (occupied <= 0) occupied = ScarletGambitLayout.InformantSlotRois.Length;
            int limit = Math.Min(occupied, ScarletGambitLayout.InformantSlotRois.Length);
            for (int slot = 0; slot < limit; slot++)
            {
                var (title, snap) = await ReadInformantPanelSlotAsync(slot,
                    ScarletGambitLayout.InformantSlotRois[slot], ct).ConfigureAwait(false);
                if (snap != null) result[slot] = snap;
                else if (!string.IsNullOrWhiteSpace(title))
                    result[slot] = new ScarletInformantSnapshot { SlotIndex = slot, Name = title };
            }
            return result;
        }

        private async Task<(string Title, ScarletInformantSnapshot? Snapshot)> ReadInformantPanelSlotAsync(
            int slot, ScarletRoi slotRoi, CancellationToken ct)
        {
            await _screen.ClickLogicalAsync(slotRoi.CenterX, slotRoi.CenterY, ct).ConfigureAwait(false);
            string title = string.Empty;
            string tooltip = string.Empty;
            try
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    await Task.Delay(attempt == 0 ? 750 : 350, ct).ConfigureAwait(false);
                    using Mat? panel = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                    if (panel == null || panel.Empty()) continue;
                    var titleRoi = new ScarletRoi(470, slotRoi.Y1 + 53, 660, slotRoi.Y1 + 84);
                    var titleOcr = await ReadRoiAsync(panel, titleRoi, ct).ConfigureAwait(false);
                    title = titleOcr.Text ?? string.Empty;
                    if (_informants?.MatchByTitle(title) != null) break;
                }
                using Mat? tipFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (tipFrame != null && !tipFrame.Empty())
                {
                    var tipRoi = new ScarletRoi(400, slotRoi.Y1 + 30, 720,
                        Math.Min(770, slotRoi.Y1 + 300));
                    var tipOcr = await ReadRoiAsync(tipFrame, tipRoi, ct).ConfigureAwait(false);
                    tooltip = tipOcr.Text ?? string.Empty;
                }
            }
            finally
            {
                await _screen.ClickLogicalAsync(ScarletGambitLayout.InformantBlankCloseX,
                    ScarletGambitLayout.InformantBlankCloseY, ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }

            var entry = _informants?.MatchByTitle(title);
            if (entry == null && !string.IsNullOrWhiteSpace(tooltip))
            {
                string firstLine = tooltip.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault() ?? tooltip;
                entry = _informants?.MatchByTitle(firstLine);
            }
            var edition = ScarletInformantPanelParser.ParseEdition(tooltip, out bool eternal, out string affix);
            if (entry == null) return (title, null);
            return (title, new ScarletInformantSnapshot
            {
                SlotIndex = slot,
                Name = entry.Name,
                BuffId = entry.Id,
                JokerType = entry.Type,
                CategoryName = entry.CategoryName,
                Edition = edition,
                IsEternal = eternal,
                AffixText = affix,
            });
        }

        private async Task<IReadOnlyDictionary<HandType, int>?> ReadRulesLevelsAsync(CancellationToken ct)
        {
            var types = new[]
            {
                HandType.StraightFlush, HandType.FourOfAKind, HandType.FullHouse, HandType.Flush,
                HandType.Straight, HandType.ThreeOfAKind, HandType.TwoPair, HandType.Pair, HandType.HighCard,
            };
            int[] ys = { 355, 408, 462, 515, 568, 621, 674, 727, 780 };
            var levels = new Dictionary<HandType, int>();
            var diag = new List<string>();
            _rulesDiagnostics = string.Empty;
            try
            {
                await _screen.ClickLogicalAsync(144, 57, ct).ConfigureAwait(false);
                await Task.Delay(600, ct).ConfigureAwait(false);
                using Mat? panel = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (panel == null || panel.Empty()) return null;
                for (int i = 0; i < types.Length; i++)
                {
                    string handName = ScarletCardText.GetHandTypeName(types[i]);
                    var handConfig = _configRepo.Current.GetHandConfig(types[i]);
                    int? lv = null;
                    string source = string.Empty;

                    // 牌型面板的红框可信度/蓝框传闻随等级按固定增量上涨，大号数字 OCR 比斜放的小等级图标稳定得多。
                    var multRoi = new ScarletRoi(976, ys[i] - 22, 1120, ys[i] + 21);
                    var multOcr = await ReadRoiAsync(panel, multRoi, ct, scale: 1.6, grayscale: true)
                        .ConfigureAwait(false);
                    int? mult = ParseFirstIntegerAny(multOcr.Text);
                    int? lvMult = InferLevelFromDisplayed(mult, handConfig?.Rate, handConfig?.GrowthRate);

                    var chipsRoi = new ScarletRoi(790, ys[i] - 22, 958, ys[i] + 21);
                    var chipsOcr = await ReadRoiAsync(panel, chipsRoi, ct, scale: 1.6, grayscale: true)
                        .ConfigureAwait(false);
                    int? chips = ParseFirstIntegerAny(chipsOcr.Text);
                    int? lvChips = InferLevelFromDisplayed(chips, handConfig?.Score, handConfig?.GrowthScore);
                    if (lvChips.HasValue)
                    {
                        // 传闻/倍率任一处误读会算出偏大的假等级（如 3 读成 13），两列都成立时取较小值交叉校验。
                        lv = lvMult.HasValue ? Math.Min(lvMult.Value, lvChips.Value) : lvChips.Value;
                        source = lv == lvChips ? $"传闻{chips}" : $"倍率{mult}/传闻{chips}";
                    }
                    else if (lvMult.HasValue && lvMult.Value <= 1)
                    {
                        // 只有单列读数且为 1 级（初始等级）可直接接受。
                        lv = lvMult.Value;
                        source = $"倍率{mult}";
                    }
                    // 单列推出 >1 级不接受：数字前多识别一位（3→13）就能伪造出高等级。
                    // 图标与整行 OCR 也会把斜放的等级卡或旁边的数字看成 4/6，宁可不填按 1 级算，也不推广假等级。
                    string rawUsed = multOcr.Text ?? string.Empty;

                    if (lv.HasValue)
                    {
                        levels[types[i]] = lv.Value;
                        diag.Add($"{handName}={lv.Value}({source})");
                    }
                    else
                    {
                        diag.Add($"{handName}=?({Truncate(rawUsed, 18)})");
                    }
                }
            }
            finally
            {
                await _screen.ClickLogicalAsync(958, 970, ct).ConfigureAwait(false);
                await Task.Delay(350, ct).ConfigureAwait(false);
            }
            _rulesDiagnostics = string.Join(",", diag);
            return levels.Count >= 7 ? levels : null;
        }

        private static int? ParseFirstIntegerAny(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            Match m = Regex.Match(text, @"\d+");
            return m.Success && int.TryParse(m.Value, out int n) ? n : null;
        }

        private static int? InferLevelFromDisplayed(int? value, double? baseValue, double? growth)
        {
            if (!value.HasValue || !baseValue.HasValue || !growth.HasValue || growth.Value <= 1e-9) return null;
            double steps = (value.Value - baseValue.Value) / growth.Value;
            double rounded = Math.Round(steps);
            if (rounded < 0 || rounded > 30 || Math.Abs(steps - rounded) > 0.08) return null;
            return (int)rounded + 1;
        }

        private static int? ParseFirstSmallInteger(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            foreach (Match m in Regex.Matches(text, @"\d{1,2}"))
            {
                if (int.TryParse(m.Value, out int n) && n >= 1 && n <= 20) return n;
            }
            return null;
        }

        private static int? ParseLevelBeforeHandName(string? text, string handName)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string clean = Regex.Replace(text, @"\s+", " ").Trim();
            int idx = clean.IndexOf(handName, StringComparison.Ordinal);
            if (idx >= 0)
            {
                // 只认牌型名前面的数字，后面的 100/80/60 等是基础传闻，不能当等级。
                var prefix = clean.Substring(0, idx);
                return ParseFirstSmallInteger(prefix);
            }

            // 牌型名没认出来时只接受行首单个数字；否则会把后面的倍率 10/8/6 误当等级。
            Match head = Regex.Match(clean, @"^[^\d]{0,3}(\d)(?!\d)");
            return head.Success && int.TryParse(head.Groups[1].Value, out int lv) && lv >= 1 && lv <= 9
                ? lv
                : null;
        }

        private static string Truncate(string text, int max)
        {
            string clean = Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
            return clean.Length <= max ? clean : clean.Substring(0, max);
        }

        private async Task<ScarletOcrResult> ReadRoiAsync(Mat frame, ScarletRoi roi, CancellationToken ct,
            double scale = 1.0, bool grayscale = false, bool binarize = false)
        {
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            if (scale != 1.0 || grayscale || binarize)
            {
                using var processed = new Mat();
                if (grayscale || binarize)
                {
                    using var gray = new Mat();
                    Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
                    if (binarize)
                        Cv2.Threshold(gray, processed, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
                    else
                        gray.CopyTo(processed);
                }
                else
                    crop.CopyTo(processed);
                if (scale != 1.0)
                {
                    using var scaled = new Mat();
                    Cv2.Resize(processed, scaled, new OpenCvSharp.Size(0, 0), scale, scale, InterpolationFlags.Cubic);
                    return await _ocr.RecognizeAsync(scaled, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
                }
                return await _ocr.RecognizeAsync(processed, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
            }
            return await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
        }

        private async Task<int> ReadInformantOccupiedCountAsync(Mat frame, CancellationToken ct)
        {
            var ocr = await ReadRoiAsync(frame, ScarletGambitLayout.InformantTitleRoi, ct).ConfigureAwait(false);
            string text = ocr.Text ?? string.Empty;
            Match m = Regex.Match(text, @"(\d+)\s*/\s*(\d+)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int used)) return used;
            // 斜杠常被吞成“知情者25”，末尾两位即已用/总数。
            Match digits = Regex.Match(text, @"(\d)\s*(\d)\s*$");
            if (digits.Success && int.TryParse(digits.Groups[1].Value, out int fallback)) return fallback;
            return -1;
        }

        private static int? ParseFirstInteger(ScarletOcrResult ocr)
        {
            if (ocr.IsEmpty) return null;
            Match m = Regex.Match(ocr.Text, @"\d+");
            return m.Success && int.TryParse(m.Value, out int n) ? n : null;
        }
    }
}