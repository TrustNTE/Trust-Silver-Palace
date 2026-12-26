using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Infrastructure.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    public enum ScarletBuffCategory
    {
        Unknown = 0,
        Joker = 1,
        Tarot = 2,
        Planet = 3,
        PokerBuff = 4,
    }

    /// <summary>桌边服务可购买条目（由 桌边服务_全部Buff.json 加载的中文映射）。</summary>
    public sealed class ScarletBuffEntry
    {
        public ScarletBuffCategory Category { get; init; }
        public string CategoryName { get; init; } = string.Empty;
        public int Id { get; init; }
        public int Type { get; init; }
        public string TypeName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Desc { get; init; } = string.Empty;
        public string Quality { get; init; } = string.Empty;
        public int Buy { get; init; }
        public int Sell { get; init; }
        /// <summary>小丑牌按版本（普通/闪箔/全息/多彩/负片）的售价数组；塔罗/行星为空时用 Buy。</summary>
        public IReadOnlyList<int> BuyAll { get; init; } = Array.Empty<int>();
        public IReadOnlyList<string> Params { get; init; } = Array.Empty<string>();
        public string Icon { get; init; } = string.Empty;
    }

    /// <summary>
    /// OCR 文本 → 桌边服务 Buff 条目的映射表。
    /// 原始映射文件在 E:\TrustSP\jiebao\export\桌边服务_全部Buff图鉴\桌边服务_全部Buff.json，
    /// 项目内拷贝在 Assets\ScarletGambit\Config\TableSideServiceBuffs.json。
    /// </summary>
    public sealed class ScarletBuffCatalog
    {
        private static readonly Dictionary<string, string> OcrAliases = new(StringComparer.Ordinal)
        {
            // 实机 OCR 把“辐射”识别成“镭射”，先建已知别名，后续可继续补充。
            ["镭射"] = "辐射",
        };

        private readonly List<ScarletBuffEntry> _entries;
        private readonly Dictionary<string, ScarletBuffEntry> _byNormalizedExact;

        private ScarletBuffCatalog(List<ScarletBuffEntry> entries)
        {
            _entries = entries;
            _byNormalizedExact = new Dictionary<string, ScarletBuffEntry>(StringComparer.Ordinal);
            foreach (var e in entries)
            {
                string key = Normalize(e.Name);
                if (!string.IsNullOrEmpty(key) && !_byNormalizedExact.ContainsKey(key))
                    _byNormalizedExact[key] = e;
            }
        }

        public IReadOnlyList<ScarletBuffEntry> Entries => _entries;

        public static ScarletBuffCatalog LoadDefault() => LoadFromFile(ScarletGambitLayout.DefaultBuffCatalogPath);

        public static ScarletBuffCatalog LoadFromFile(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"桌边服务 Buff 映射文件不存在：{path}");

            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var entries = new List<ScarletBuffEntry>();
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                ReadCategory(doc.RootElement, "jokers", ScarletBuffCategory.Joker, "小丑牌", entries);
                ReadCategory(doc.RootElement, "tarots", ScarletBuffCategory.Tarot, "塔罗牌", entries);
                ReadCategory(doc.RootElement, "planets", ScarletBuffCategory.Planet, "行星牌", entries);
                ReadCategory(doc.RootElement, "poker_buffs", ScarletBuffCategory.PokerBuff, "牌面强化", entries);
            }

            return new ScarletBuffCatalog(entries);
        }

        public bool TryMatch(string? ocrText, out ScarletBuffEntry? entry, out double score)
        {
            entry = null;
            score = 0;
            string normalized = Normalize(ocrText);
            if (normalized.Length == 0) return false;

            if (OcrAliases.TryGetValue(normalized, out string? canonical))
                normalized = Normalize(canonical);

            if (_byNormalizedExact.TryGetValue(normalized, out entry))
            {
                score = 1.0;
                return true;
            }

            ScarletBuffEntry? best = null;
            double bestScore = 0;
            foreach (var candidate in _entries)
            {
                string name = Normalize(candidate.Name);
                if (name.Length == 0) continue;

                double s = Similarity(normalized, name);
                if (s > bestScore)
                {
                    bestScore = s;
                    best = candidate;
                }
            }

            // 2 字名称只接受精确/别名命中，避免把任意两字 OCR 噪声误映射到道具。
            int len = Math.Min(normalized.Length, 2);
            double threshold = normalized.Length >= 3 ? 0.60 : 1.0;
            if (best != null && bestScore >= threshold && len > 0)
            {
                entry = best;
                score = bestScore;
                return true;
            }

            return false;
        }

        private static double Similarity(string a, string b)
        {
            if (a == b) return 1.0;
            if (a.Length >= 2 && b.Contains(a)) return 0.92;
            if (b.Length >= 2 && a.Contains(b)) return 0.92;

            int maxLen = Math.Max(a.Length, b.Length);
            if (maxLen == 0) return 1.0;
            int dist = Levenshtein(a, b);
            return 1.0 - dist / (double)maxLen;
        }

        private static int Levenshtein(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        private static string Normalize(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            var sb = new StringBuilder(text.Length);
            foreach (char ch in text)
            {
                if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        private static void ReadCategory(JsonElement root, string property, ScarletBuffCategory category,
            string fallbackCategoryName, List<ScarletBuffEntry> output)
        {
            if (!root.TryGetProperty(property, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
                return;

            foreach (JsonElement el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string name = GetString(el, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;

                output.Add(new ScarletBuffEntry
                {
                    Category = category,
                    CategoryName = GetString(el, "category", fallbackCategoryName),
                    Id = GetInt(el, "id"),
                    Type = GetInt(el, "type"),
                    TypeName = GetString(el, "type_name"),
                    Name = name,
                    Desc = GetString(el, "desc"),
                    Quality = GetString(el, "quality"),
                    Buy = GetInt(el, "buy"),
                    Sell = GetInt(el, "sell"),
                    BuyAll = GetIntArray(el, "buy_all"),
                    Params = GetStringArray(el, "params"),
                    Icon = GetString(el, "icon"),
                });
            }
        }

        private static string GetString(JsonElement el, string name, string fallback = "")
            => el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String
                ? p.GetString() ?? fallback
                : fallback;

        private static int GetInt(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out JsonElement p)) return 0;
            if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int n)) return n;
            if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString(), out int s)) return s;
            return 0;
        }

        private static IReadOnlyList<string> GetStringArray(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out JsonElement p) || p.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();
            var list = new List<string>();
            foreach (JsonElement item in p.EnumerateArray())
                list.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString());
            return list;
        }

        private static IReadOnlyList<int> GetIntArray(JsonElement el, string name)
        {
            if (!el.TryGetProperty(name, out JsonElement p) || p.ValueKind != JsonValueKind.Array)
                return Array.Empty<int>();
            var list = new List<int>();
            foreach (JsonElement item in p.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int n)) list.Add(n);
            }
            return list;
        }
    }

    public sealed class TableSideServiceOptions
    {
        public double DetectThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;
        public double PurchaseButtonThreshold { get; set; } = ScarletGambitLayout.DefaultTemplateThreshold;
        public double PurchaseVerifyThreshold { get; set; } = ScarletGambitLayout.PurchaseButtonVerifyThreshold;
        public int ClickIntervalMs { get; set; } = 120;
        public int AfterBuyVerifyDelayMs { get; set; } = 500;
        public int MaxPurchasesPerVisit { get; set; } = 4;

        /// <summary>默认关闭自动购买；主流程拿到可靠的余额/槽位上下文后再打开。</summary>
        public bool AutoPurchase { get; set; }

        /// <summary>没有余额信息时是否禁止购买，默认禁止（避免未知余额下误点）。</summary>
        public bool RequireKnownFunds { get; set; } = true;

        /// <summary>
        /// 是否对购买按钮 ROI 再做一次 OCR 读取当前实际售价（按钮文本形如“7 购买”）。
        /// 小丑牌售价随版本（普通/闪箔/全息/多彩/负片）变化，建议保持开启；读取失败时回退到 Buff.Buy。
        /// </summary>
        public bool ReadPriceFromPurchaseButton { get; set; } = true;

        /// <summary>
        /// 购买优先级（参考 ok-sp_ref 的同色/综合思路整理，名称与映射文件一致）。
        /// 未列入的道具按“小丑牌 → 行星牌 → 塔罗牌 → 牌面强化”的类别顺序兜底。
        /// </summary>
        public List<string> PriorityNames { get; set; } = new()
        {
            "同盟", "同乐之冠", "血亲之冠", "同心拉格",
            "挑剔", "完美拉格",
            "公信之冠", "同谋", "节俭", "穷途之冠", "储君之冠",
            "金月之冠", "长风之冠", "霜雪之冠", "血蔷之冠",
            "生息", "趋光",
        };
    }

    public sealed class TableSideOffer
    {
        public int Index { get; init; }
        public string OcrText { get; init; } = string.Empty;
        public double OcrConfidence { get; init; }
        public ScarletRoi OcrRoiUsed { get; init; }
        public ScarletRoi PurchaseRoi { get; init; }
        public ScarletBuffEntry? Buff { get; init; }
        public double MatchScore { get; init; }
        public bool IsEmptySlot { get; init; }

        /// <summary>购买按钮上 OCR 读到的当前实际售价（含版本溢价）；未读到为 null。</summary>
        public int? Price { get; init; }
        public string PriceOcrText { get; init; } = string.Empty;

        /// <summary>最终用于余额判断的价格：优先购买按钮 OCR 实际价，读不到再回退到映射表普通价。</summary>
        public int EffectivePrice => Price ?? Buff?.Buy ?? 0;
        public bool Matched => Buff != null;
    }

    public sealed class TableSideRecognitionResult
    {
        public double DetectScore { get; init; }
        public bool IsOpen { get; init; }
        public IReadOnlyList<TableSideOffer> Offers { get; init; } = Array.Empty<TableSideOffer>();
        public string RawSummary => string.Join(" | ", Offers.Select(o =>
            $"#{o.Index + 1} {(o.IsEmptySlot ? "空" : o.OcrText)} -> {(o.Buff != null ? o.Buff.Name : "未匹配")}"));
    }

    /// <summary>购买前从界面读取的上下文：余额与剩余槽位；未知字段用 null。</summary>
    public sealed class TableSidePurchaseContext
    {
        public double? Funds { get; set; }
        public int? FreeInformantSlots { get; set; }
        public int? FreeSealSlots { get; set; }
    }

    public sealed class TableSidePurchaseAttempt
    {
        public int Index { get; init; }
        public string Name { get; init; } = string.Empty;
        public bool Purchased { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public sealed class TableSidePurchaseResult
    {
        public IReadOnlyList<TableSidePurchaseAttempt> Attempts { get; init; } = Array.Empty<TableSidePurchaseAttempt>();
        public bool StoppedOnUncertainty { get; init; }
    }

    /// <summary>
    /// 桌边服务（单独文件）：
    /// 1) 先在 426,209,557,286 匹配 TableSideServic，命中才允许 OCR；
    /// 2) 按 4 张商品名称 ROI OCR（第 4 张主区域无文字时切窄区域 1143,514,1198,546）；
    /// 3) OCR 文本经 ScarletBuffCatalog 模糊映射到 Buff 条目；
    /// 4) 按优先级和余额/槽位上下文生成购买计划，点击前后用 btu_Purchase 模板核验，失败/不确定不补点。
    /// </summary>
    public sealed class ScarletTableSideService
    {
        private readonly IScarletScreenGateway _screen;
        private readonly IScarletOcrReader _ocr;
        private readonly ScarletGambitTemplateBank _bank;
        private readonly ScarletBuffCatalog _catalog;
        private readonly TableSideServiceOptions _options;

        public ScarletTableSideService(
            IScarletScreenGateway screen,
            IScarletOcrReader ocr,
            ScarletGambitTemplateBank bank,
            ScarletBuffCatalog? catalog = null,
            TableSideServiceOptions? options = null)
        {
            _screen = screen ?? throw new ArgumentNullException(nameof(screen));
            _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
            _bank = bank ?? throw new ArgumentNullException(nameof(bank));
            _catalog = catalog ?? ScarletBuffCatalog.LoadDefault();
            _options = options ?? new TableSideServiceOptions();
        }

        public TableSideServiceOptions Options => _options;
        public ScarletBuffCatalog Catalog => _catalog;

        public bool IsShopOpen(Mat frame, out double score)
        {
            return _bank.TryMatch(frame, ScarletGambitLayout.TemplateTableSideService,
                ScarletGambitLayout.TableSideServiceDetectRoi, _options.DetectThreshold, out _, out score);
        }

        /// <summary>仅当检测到桌边服务时才执行 OCR 与映射；未打开返回 IsOpen=false 的空结果。</summary>
        public async Task<TableSideRecognitionResult> TryRecognizeAsync(Mat frame, CancellationToken ct = default)
        {
            bool open = IsShopOpen(frame, out double detectScore);
            if (!open)
                return new TableSideRecognitionResult { IsOpen = false, DetectScore = detectScore };

            var result = await ReadOffersAsync(frame, ct).ConfigureAwait(false);
            return new TableSideRecognitionResult
            {
                IsOpen = true,
                DetectScore = detectScore,
                Offers = result.Offers,
            };
        }

        /// <summary>读取 4 张商品名称并映射；调用方通常先确认 IsShopOpen，但本方法也可独立用于测试/调试。</summary>
        public async Task<TableSideRecognitionResult> ReadOffersAsync(Mat frame, CancellationToken ct = default)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            IsShopOpen(frame, out double detectScore);

            var offers = new List<TableSideOffer>(4);
            for (int i = 0; i < ScarletGambitLayout.TableSideOfferOcrRois.Length; i++)
            {
                ScarletRoi roi = ScarletGambitLayout.TableSideOfferOcrRois[i];
                ScarletOcrResult ocr = await ReadRoiOcrAsync(frame, roi, ct).ConfigureAwait(false);

                // 第 4 张文字较大（如“溢流”），主区域识别不到文字时换窄区域再识别一次。
                if (i == 3 && ocr.IsEmpty)
                {
                    ScarletRoi fallback = ScarletGambitLayout.TableSideOffer4FallbackOcrRoi;
                    ScarletOcrResult retry = await ReadRoiOcrAsync(frame, fallback, ct).ConfigureAwait(false);
                    if (!retry.IsEmpty)
                    {
                        ocr = retry;
                        roi = fallback;
                    }
                }

                string text = (ocr.Text ?? string.Empty).Trim();
                bool isEmptySlot = text.Length == 0
                                   || text.Contains("暂无", StringComparison.Ordinal)
                                   || text.Contains("无道具", StringComparison.Ordinal);

                ScarletBuffEntry? buff = null;
                double matchScore = 0;
                if (!isEmptySlot)
                    _catalog.TryMatch(text, out buff, out matchScore);

                ScarletRoi purchaseRoi = i < ScarletGambitLayout.TableSidePurchaseRois.Length
                    ? ScarletGambitLayout.TableSidePurchaseRois[i]
                    : new ScarletRoi(0, 0, 0, 0);

                int? price = null;
                string priceText = string.Empty;
                if (_options.ReadPriceFromPurchaseButton && !isEmptySlot && purchaseRoi.Width > 0)
                {
                    // 购买按钮 ROI 自身包含“价格数字 + 购买”，直接复用它读实际价格，无需额外价格 ROI。
                    ScarletOcrResult priceOcr = await ReadRoiOcrAsync(frame, purchaseRoi, ct).ConfigureAwait(false);
                    priceText = (priceOcr.Text ?? string.Empty).Trim();
                    price = ParsePrice(priceText);
                }

                offers.Add(new TableSideOffer
                {
                    Index = i,
                    OcrText = text,
                    OcrConfidence = ocr.Confidence,
                    OcrRoiUsed = roi,
                    PurchaseRoi = purchaseRoi,
                    Buff = buff,
                    MatchScore = matchScore,
                    IsEmptySlot = isEmptySlot,
                    Price = price,
                    PriceOcrText = priceText,
                });
            }

            return new TableSideRecognitionResult
            {
                IsOpen = true,
                DetectScore = detectScore,
                Offers = offers,
            };
        }

        /// <summary>
        /// 生成购买顺序：先过滤空位/未匹配/余额不足/槽位已满，再按优先级表、类别、价格排序。
        /// 纯函数，不点击；主流程或调试界面可直接展示这份计划。
        /// </summary>
        public List<TableSideOffer> BuildPurchasePlan(TableSideRecognitionResult recognition,
            TableSidePurchaseContext? context)
        {
            if (recognition == null) throw new ArgumentNullException(nameof(recognition));
            if (!recognition.IsOpen) return new List<TableSideOffer>();

            var priority = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < _options.PriorityNames.Count; i++)
                priority[_options.PriorityNames[i]] = i;

            double? funds = context?.Funds;
            int? freeJoker = context?.FreeInformantSlots;
            int? freeSeal = context?.FreeSealSlots;

            var candidates = new List<TableSideOffer>();
            foreach (var offer in recognition.Offers)
            {
                if (offer.IsEmptySlot || offer.Buff == null) continue;

                var buff = offer.Buff;
                if (funds.HasValue && offer.EffectivePrice > funds.Value) continue;
                if (buff.Category == ScarletBuffCategory.Joker && freeJoker.HasValue && freeJoker.Value <= 0) continue;
                if (buff.Category == ScarletBuffCategory.Tarot && freeSeal.HasValue && freeSeal.Value <= 0) continue;

                candidates.Add(offer);
            }

            return candidates
                .OrderBy(o => priority.TryGetValue(o.Buff!.Name, out int p) ? p : int.MaxValue)
                .ThenBy(o => CategoryWeight(o.Buff!.Category))
                .ThenByDescending(o => o.EffectivePrice)
                .ThenBy(o => o.Index)
                .ToList();
        }

        /// <summary>
        /// 按购买计划逐张点击 btu_Purchase 购买按钮，并在点击后重新截图核验按钮是否消失。
        /// 任何一步不确定（按钮没找到/仍存在/截图失败）立即停止后续购买，不连续盲点。
        /// </summary>
        public async Task<TableSidePurchaseResult> PurchaseAsync(TableSideRecognitionResult recognition,
            TableSidePurchaseContext context, CancellationToken ct = default)
        {
            if (recognition == null) throw new ArgumentNullException(nameof(recognition));
            if (context == null) throw new ArgumentNullException(nameof(context));

            var attempts = new List<TableSidePurchaseAttempt>();
            if (_options.RequireKnownFunds && !context.Funds.HasValue)
                return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };

            var plan = BuildPurchasePlan(recognition, context);
            int purchasedCount = 0;

            foreach (var offer in plan)
            {
                if (purchasedCount >= _options.MaxPurchasesPerVisit) break;
                ct.ThrowIfCancellationRequested();
                ScarletBuffEntry buff = offer.Buff!;

                using Mat? preFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (preFrame == null || preFrame.Empty() || !IsShopOpen(preFrame, out _))
                {
                    attempts.Add(new TableSidePurchaseAttempt
                    {
                        Index = offer.Index,
                        Name = offer.Buff!.Name,
                        Purchased = false,
                        Message = "购买前界面已离开桌边服务，停止",
                    });
                    return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };
                }

                if (!_bank.TryMatch(preFrame, ScarletGambitLayout.ButtonPurchase, offer.PurchaseRoi,
                        _options.PurchaseButtonThreshold, out var buttonPoint, out double preScore))
                {
                    attempts.Add(new TableSidePurchaseAttempt
                    {
                        Index = offer.Index,
                        Name = offer.Buff!.Name,
                        Purchased = false,
                        Message = $"购买按钮未识别到（分数 {preScore:0.00}），停止",
                    });
                    return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };
                }

                bool clicked = await _screen.ClickLogicalAsync((int)Math.Round(buttonPoint.X),
                    (int)Math.Round(buttonPoint.Y), ct).ConfigureAwait(false);
                if (!clicked)
                {
                    attempts.Add(new TableSidePurchaseAttempt
                    {
                        Index = offer.Index,
                        Name = offer.Buff!.Name,
                        Purchased = false,
                        Message = "购买点击被安全守卫放弃",
                    });
                    return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };
                }

                if (_options.AfterBuyVerifyDelayMs > 0)
                    await Task.Delay(_options.AfterBuyVerifyDelayMs, ct).ConfigureAwait(false);

                using Mat? postFrame = await _screen.CaptureAsync(ct).ConfigureAwait(false);
                if (postFrame == null || postFrame.Empty())
                {
                    attempts.Add(new TableSidePurchaseAttempt
                    {
                        Index = offer.Index,
                        Name = offer.Buff!.Name,
                        Purchased = false,
                        Message = "购买后截图失败，停止后续购买",
                    });
                    return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };
                }

                double postScore = _bank.MatchInRoi(postFrame, ScarletGambitLayout.ButtonPurchase,
                    offer.PurchaseRoi, out _);
                if (postScore >= _options.PurchaseVerifyThreshold)
                {
                    // 按钮仍在：可能余额不足/槽位满/点击未生效；不重复点击，直接停止。
                    attempts.Add(new TableSidePurchaseAttempt
                    {
                        Index = offer.Index,
                        Name = offer.Buff!.Name,
                        Purchased = false,
                        Message = $"点击后购买按钮仍存在（分数 {postScore:0.00}），停止且不补点",
                    });
                    return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = true };
                }

                purchasedCount++;
                int paidPrice = offer.EffectivePrice;
                if (context.Funds.HasValue) context.Funds -= paidPrice;
                if (buff.Category == ScarletBuffCategory.Joker && context.FreeInformantSlots.HasValue)
                    context.FreeInformantSlots--;
                if (buff.Category == ScarletBuffCategory.Tarot && context.FreeSealSlots.HasValue)
                    context.FreeSealSlots--;

                attempts.Add(new TableSidePurchaseAttempt
                {
                    Index = offer.Index,
                    Name = buff.Name,
                    Purchased = true,
                    Message = $"购买成功：{buff.Name}（-{paidPrice}）",
                });

                if (_options.ClickIntervalMs > 0)
                    await Task.Delay(_options.ClickIntervalMs, ct).ConfigureAwait(false);
            }

            return new TableSidePurchaseResult { Attempts = attempts, StoppedOnUncertainty = false };
        }

        /// <summary>从购买按钮 OCR 文本中解析价格数字（如“7 购买”“| 3 | 购买”）；无数字返回 null。</summary>
        public static int? ParsePrice(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            // 按钮文本里若混入多个数字，取最大/唯一数字（价格一般 1~3 位）。
            var matches = Regex.Matches(text, @"\d+");
            if (matches.Count == 0) return null;
            int best = -1;
            foreach (Match m in matches)
            {
                if (int.TryParse(m.Value, out int n) && n > best) best = n;
            }
            return best >= 0 ? best : null;
        }

        private async Task<ScarletOcrResult> ReadRoiOcrAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            return await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
        }

        private static int CategoryWeight(ScarletBuffCategory category) => category switch
        {
            ScarletBuffCategory.Joker => 0,
            ScarletBuffCategory.Planet => 1,
            ScarletBuffCategory.Tarot => 2,
            ScarletBuffCategory.PokerBuff => 3,
            _ => 9,
        };
    }

    public sealed class ScarletTableSideContextOptions
    {
        /// <summary>左上角当前金币数字 ROI（只框纯数字区域；含左侧卡牌图标会被 OCR 读成“自o”）。</summary>
        public ScarletRoi CurrencyRoi { get; set; } = ScarletGambitLayout.CurrencyRoi;

        /// <summary>知情者槽位计数文字 ROI（如“知情者5/5”），用于购买前过滤满槽。</summary>
        public ScarletRoi? InformantSlotsRoi { get; set; } = ScarletGambitLayout.InformantTitleRoi;

        /// <summary>火漆印章槽位计数文字 ROI（如“火漆印章2/2”），用于购买前过滤满槽。</summary>
        public ScarletRoi? SealSlotsRoi { get; set; } = ScarletGambitLayout.SealTitleRoi;
    }

    /// <summary>
    /// 桌边服务购买上下文读取器：OCR 金币 ROI 得到当前拥有金币；可选 OCR 槽位计数得到剩余槽位。
    /// 任一字段读不到就留 null，购买计划会按未知字段做保守过滤（不会瞎扣款）。
    /// </summary>
    public sealed class ScarletTableSideContextReader : IScarletTableSideContextReader
    {
        private readonly IScarletOcrReader _ocr;
        private readonly ScarletTableSideContextOptions _options;

        public ScarletTableSideContextReader(IScarletOcrReader ocr, ScarletTableSideContextOptions? options = null)
        {
            _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
            _options = options ?? new ScarletTableSideContextOptions();
        }

        public async Task<TableSidePurchaseContext> ReadAsync(Mat frame, CancellationToken ct = default)
        {
            var context = new TableSidePurchaseContext();

            var fundsOcr = await ReadRoiAsync(frame, _options.CurrencyRoi, ct).ConfigureAwait(false);
            context.Funds = ParseFirstInteger(fundsOcr.Text);

            if (_options.InformantSlotsRoi.HasValue)
                context.FreeInformantSlots = await ReadFreeSlotsAsync(frame, _options.InformantSlotsRoi.Value, ct)
                    .ConfigureAwait(false);

            if (_options.SealSlotsRoi.HasValue)
                context.FreeSealSlots = await ReadFreeSlotsAsync(frame, _options.SealSlotsRoi.Value, ct)
                    .ConfigureAwait(false);

            return context;
        }

        private async Task<ScarletOcrResult> ReadRoiAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            Rect rect = roi.ToRect(frame.Size(),
                ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
            using var crop = new Mat(frame, rect).Clone();
            return await _ocr.RecognizeAsync(crop, ct).ConfigureAwait(false) ?? new ScarletOcrResult();
        }

        private async Task<int?> ReadFreeSlotsAsync(Mat frame, ScarletRoi roi, CancellationToken ct)
        {
            var ocr = await ReadRoiAsync(frame, roi, ct).ConfigureAwait(false);
            string text = ocr.Text ?? string.Empty;
            Match m = Regex.Match(text, @"(\d+)\s*/\s*(\d+)");
            int used;
            int total;
            if (m.Success)
            {
                if (!int.TryParse(m.Groups[1].Value, out used) || !int.TryParse(m.Groups[2].Value, out total))
                    return null;
            }
            else
            {
                // PP-OCR 对“知情者5/5”“火漆印章1/2”经常把斜杠吞掉，输出“知情者55”“火漆印章12”；
                // 计数都是 0~9 单数字，取末尾两位兜底解析。
                Match digits = Regex.Match(text, @"(\d)(\d)\s*$");
                if (!digits.Success
                    || !int.TryParse(digits.Groups[1].Value, out used)
                    || !int.TryParse(digits.Groups[2].Value, out total))
                    return null;
            }
            if (used < 0 || total < 0 || used > total) return null;
            return Math.Max(0, total - used);
        }

        private static int? ParseFirstInteger(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            Match m = Regex.Match(text, @"\d+");
            return m.Success && int.TryParse(m.Value, out int n) ? n : null;
        }
    }
}