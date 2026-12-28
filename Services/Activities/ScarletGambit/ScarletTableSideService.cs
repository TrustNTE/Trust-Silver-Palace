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
using TrustSP.Models.ScarletGambit;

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
        /// <summary>单次桌边服务最多购买件数；中后期也只买优先级最高的三件，避免顺手把弱 Buff 全扫走。</summary>
        public int MaxPurchasesPerVisit { get; set; } = 3;

        /// <summary>默认关闭自动购买；主流程拿到可靠的余额/槽位上下文后再打开。</summary>
        public bool AutoPurchase { get; set; }

        /// <summary>没有余额信息时是否禁止购买，默认禁止（避免未知余额下误点）。</summary>
        public bool RequireKnownFunds { get; set; } = true;

        /// <summary>
        /// 是否对购买按钮 ROI 再做一次 OCR 读取当前实际售价（按钮文本形如“7 购买”）。
        /// 小丑牌售价随版本（普通/闪箔/全息/多彩/负片）变化，建议保持开启；读取失败时回退到 Buff.Buy。
        /// </summary>
        public bool ReadPriceFromPurchaseButton { get; set; } = true;

        /// <summary>前 N 回合进入攒钱阶段：不买普通 Buff、行星牌，只买很好的 Buff/道具。</summary>
        public int EarlyRoundCutoff { get; set; } = 8;

        /// <summary>攒钱阶段购买后至少保留的金币，避免前期把金币花空。</summary>
        public int EarlyReserveGold { get; set; } = 6;

        /// <summary>攒钱阶段买到最核心 Buff 时最多压到的金币下限，仍留少量底钱。</summary>
        public int EarlyExcellentKeepGold { get; set; } = 2;

        /// <summary>攒钱阶段优先级前 N 名的核心 Buff 才允许把金币压到 EarlyExcellentKeepGold。</summary>
        public int EarlyCoreKeepGoldCount { get; set; } = 8;

        /// <summary>攒钱阶段买行星牌后至少保留的金币，避免把金币花散。</summary>
        public int EarlyPlanetReserveGold { get; set; } = 8;

        /// <summary>中后期默认保留金币；最后一回合不再保留。</summary>
        public int LateReserveGold { get; set; } = 2;

        /// <summary>购买行星牌前至少保留的金币，避免买低级升级把钱花光。</summary>
        public int PlanetReserveGold { get; set; } = 2;

        /// <summary>攒钱阶段单次最多买三件：优先名单内知情者最多两张，加主牌型升级/火漆，底钱仍保留。</summary>
        public int EarlyMaxPurchasesPerVisit { get; set; } = 3;

        /// <summary>单次桌边服务最多出售几张弱知情者为新 Buff 腾位。</summary>
        public int MaxReplacementsPerVisit { get; set; } = 2;

        /// <summary>
        /// 攒钱阶段只买这些能直接提高得分或倍率的知情者，顺序即优先级：
        /// 购买优先级：顺与从 > 亲与爱 > 加冕 > 同谋 > 公信之冠 > 镜中之冠 > 同乐之冠 > 穷途之冠
        /// > 安可 > 全成就者 > 偶数至上 > 奇数至上 > 节俭 > 血亲之冠 > 双射之冠 > 储君之冠
        /// > 同盟 > 孪生之冠 > 弃子之冠 > 血蔷之冠 > 承继之冠 > 节律之冠 > 最后一战 > 首秀 > 挑剔。
        /// </summary>
        public List<string> EarlyExcellentJokerNames { get; set; } = new()
        {
            "顺与从", "亲与爱", "加冕", "同谋", "公信之冠", "镜中之冠", "同乐之冠", "穷途之冠",
            "安可", "全成就者", "偶数至上", "奇数至上", "节俭", "血亲之冠", "双射之冠", "储君之冠",
            "同盟", "孪生之冠", "弃子之冠", "血蔷之冠", "承继之冠", "节律之冠", "最后一战", "首秀", "挑剔",
        };

        /// <summary>
        /// 知情者购买优先级（只从这份名单里买，名单外再便宜也不买）：
        /// 购买优先级：顺与从 > 亲与爱 > 加冕 > 同谋 > 公信之冠 > 镜中之冠 > 同乐之冠 > 穷途之冠
        /// > 安可 > 全成就者 > 偶数至上 > 奇数至上 > 节俭 > 血亲之冠 > 双射之冠 > 储君之冠
        /// > 同盟 > 孪生之冠 > 弃子之冠 > 血蔷之冠 > 承继之冠 > 节律之冠 > 最后一战 > 首秀 > 挑剔
        /// > 众者之冠 > 流淌之冠 > 三位之冠 > 默契之冠 > 饱和集 > 偶合之冠 > 金月之冠
        /// > 长风之冠 > 霜雪之冠 > 特权 > 交易 > 高等教育 > 吞噬之冠 > 职业酒客 > 偏爱之冠
        /// > 初衷之冠 > 独角之冠 > 好事之徒 > 奸细 > 刺客 > 强盗 > 投机者 > 混沌之冠 > 博爱
        /// > 混沌召唤 > 幸运之冠 > 稳定结构。
        /// </summary>
        public List<string> PriorityNames { get; set; } = new()
        {
            "顺与从", "亲与爱", "加冕", "同谋", "公信之冠", "镜中之冠", "同乐之冠", "穷途之冠",
            "安可", "全成就者", "偶数至上", "奇数至上", "节俭", "血亲之冠", "双射之冠", "储君之冠",
            "同盟", "孪生之冠", "弃子之冠", "血蔷之冠", "承继之冠", "节律之冠", "最后一战", "首秀", "挑剔",
            "众者之冠", "流淌之冠", "三位之冠", "默契之冠", "饱和集", "偶合之冠", "金月之冠",
            "长风之冠", "霜雪之冠", "特权", "交易", "高等教育", "吞噬之冠", "职业酒客", "偏爱之冠",
            "初衷之冠", "独角之冠", "好事之徒", "奸细", "刺客", "强盗", "投机者", "混沌之冠", "博爱",
            "混沌召唤", "幸运之冠", "稳定结构",
        };

        /// <summary>
        /// 攒钱阶段允许买的进攻型道具：
        /// 购买优先级：赋权 > 升格 > 献礼 > 生息 > 趋光。
        /// </summary>
        public List<string> EarlyExcellentTarotNames { get; set; } = new()
        {
            "赋权", "升格", "献礼", "生息", "趋光",
        };

        /// <summary>
        /// 道具优先级：
        /// 购买优先级：赋权 > 升格 > 献礼 > 生息 > 趋光 > 矫饰 > 威慑 > 熄迹
        /// > 炼金 > 嬗变 > 裂变 > 机遇 > 枷锁 > 取悦。
        /// </summary>
        public List<string> TarotPriorityNames { get; set; } = new()
        {
            "赋权", "升格", "献礼", "生息", "趋光", "矫饰", "威慑", "熄迹",
            "炼金", "嬗变", "裂变", "机遇", "枷锁", "取悦",
        };

        /// <summary>
        /// 行星牌优先级（只升级与当前知情者阵容协同的牌型，集中堆高一个牌型）：
        /// 购买优先级：五月拉格 > 同心拉格 > 双料拉格 > 琥珀拉格 > 三花拉格
        /// > 烟熏拉格 > 完美拉格 > 四彩拉格 > 孤独拉格。
        /// </summary>
        public List<string> PlanetPriorityNames { get; set; } = new()
        {
            "五月拉格", "同心拉格", "双料拉格", "琥珀拉格", "三花拉格",
            "烟熏拉格", "完美拉格", "四彩拉格", "孤独拉格",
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
        /// <summary>右上角 HUD 读到的当前回合号（红藤尽头为 15~24）；未知为 null。</summary>
        public int? RoundNumber { get; set; }
        public int? RoundTotal { get; set; }
        public string RoundOcrText { get; set; } = string.Empty;
        /// <summary>上一回合牌桌识别到的知情者名称，用于只买与阵容协同的行星牌。</summary>
        public IReadOnlyList<string> OwnedJokerNames { get; set; } = Array.Empty<string>();
        /// <summary>整局状态算出的主牌型，用于让行星升级和知情者购买围绕同一个方向。</summary>
        public HandType? FocusHandType { get; set; }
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
        /// 生成购买顺序：按固定优先级名单排序（名单外不买），再按余额、保留金和槽位贪心分配。
        /// 纯函数，不点击；主流程或调试界面可直接展示这份计划。
        /// </summary>
        public List<TableSideOffer> BuildPurchasePlan(TableSideRecognitionResult recognition,
            TableSidePurchaseContext? context)
        {
            if (recognition == null) throw new ArgumentNullException(nameof(recognition));
            if (!recognition.IsOpen) return new List<TableSideOffer>();

            double? funds = context?.Funds;
            int? freeJoker = context?.FreeInformantSlots;
            int? freeSeal = context?.FreeSealSlots;
            int round = context?.RoundNumber ?? 0;
            int totalRounds = context?.RoundTotal ?? 24;
            bool earlyOrUnknown = round <= 0 || round <= _options.EarlyRoundCutoff;
            bool finalRound = round >= totalRounds;
            int reserve = finalRound
                ? 0
                : earlyOrUnknown ? _options.EarlyReserveGold : _options.LateReserveGold;
            var preferredPlanets = GetPreferredPlanetNames(context?.OwnedJokerNames, context?.FocusHandType);
            HandType? focus = context?.FocusHandType;

            var candidates = new List<(TableSideOffer Offer, int Tier, int Order, int KeepGold)>();
            foreach (var offer in recognition.Offers)
            {
                if (offer.IsEmptySlot || offer.Buff == null) continue;
                if (offer.Buff.Category == ScarletBuffCategory.Joker)
                {
                    // 攒钱阶段只买能立刻抬高得分上限的核心 Buff，或与当前主牌型直接配套的专属 Buff。
                    if (earlyOrUnknown)
                    {
                        bool strongCore = IsEarlyStrongCoreJoker(offer.Buff.Name);
                        bool onFocus = focus.HasValue && GetJokerTargetHandType(offer.Buff.Name) == focus.Value;
                        if (!strongCore && !onFocus) continue;
                    }
                    // 已有主牌型后不再买指向其他牌型的 Buff，避免像同花阵容里买连环成长牌那样互相废掉。
                    if (focus.HasValue)
                    {
                        HandType? jokerTarget = GetJokerTargetHandType(offer.Buff.Name);
                        if (jokerTarget.HasValue && jokerTarget.Value != focus.Value) continue;
                    }
                }
                if (offer.Buff.Category == ScarletBuffCategory.Planet)
                {
                    // 前 8 回合还没建立牌型方向时不撒钱买行星；有方向后只升级主力牌型，避免等级分散。
                    if (preferredPlanets.Count == 0)
                    {
                        if (earlyOrUnknown) continue;
                    }
                    else if (!preferredPlanets.Contains(offer.Buff.Name))
                    {
                        continue;
                    }
                }
                if (!TryResolvePurchasePriority(offer.Buff, earlyOrUnknown, reserve, finalRound, focus,
                        out int tier, out int order, out int keepGold))
                    continue;
                candidates.Add((offer, tier, order, keepGold));
            }

            var ordered = candidates
                .OrderBy(x => x.Tier)
                .ThenBy(x => x.Order)
                .ThenBy(x => x.Offer.Index)
                .ToList();

            int maxPurchases = earlyOrUnknown
                ? Math.Min(_options.MaxPurchasesPerVisit, _options.EarlyMaxPurchasesPerVisit)
                : _options.MaxPurchasesPerVisit;
            var plan = new List<TableSideOffer>();
            var plannedNames = new HashSet<string>(StringComparer.Ordinal);
            double budget = funds ?? 0;
            int jokerSlots = freeJoker ?? 5;
            int sealSlots = freeSeal ?? 2;
            int planetsPlanned = 0;
            int earlyJokersPlanned = 0;
            foreach (var (offer, _, _, keepGold) in ordered)
            {
                if (plan.Count >= maxPurchases) break;
                var buff = offer.Buff!;
                int price = offer.EffectivePrice;

                // 攒钱阶段一次最多添两张优先级名单内的知情者，其余名额留给主牌型升级或火漆，避免同店连买 Buff 把钱花空。
                if (earlyOrUnknown && buff.Category == ScarletBuffCategory.Joker && earlyJokersPlanned >= 2)
                    continue;

                // 每次商店最多买 1 张行星牌（最后一回合最多 2 张），集中把一个牌型堆高。
                if (buff.Category == ScarletBuffCategory.Planet
                    && planetsPlanned >= (finalRound ? 2 : 1))
                    continue;

                // 同名只买一件，避免把普通叠加位浪费在重复商品上。
                if (!plannedNames.Add(buff.Name)) continue;
                if (funds.HasValue && budget - price < keepGold) { plannedNames.Remove(buff.Name); continue; }
                if (buff.Category == ScarletBuffCategory.Joker)
                {
                    if (freeJoker.HasValue && jokerSlots <= 0) { plannedNames.Remove(buff.Name); continue; }
                    jokerSlots--;
                    if (earlyOrUnknown) earlyJokersPlanned++;
                }
                else if (buff.Category == ScarletBuffCategory.Tarot)
                {
                    if (freeSeal.HasValue && sealSlots <= 0) { plannedNames.Remove(buff.Name); continue; }
                    sealSlots--;
                }
                else if (buff.Category == ScarletBuffCategory.Planet)
                {
                    planetsPlanned++;
                }

                plan.Add(offer);
                if (funds.HasValue) budget -= price;
            }

            return plan;
        }

        /// <summary>知情者强度越强分数越高，用于腾槽位时比较替换收益；不再把所有早期核心都评为同级。</summary>
        public int EvaluateJokerValue(ScarletBuffEntry? entry, bool earlyOrUnknown = false)
        {
            if (entry == null || entry.Category != ScarletBuffCategory.Joker) return 0;
            int idx = GetJokerPriorityIndex(entry.Name, earlyOrUnknown);
            if (idx >= 0) return Math.Max(20, 120 - idx);
            int lateIdx = _options.PriorityNames.IndexOf(entry.Name);
            if (lateIdx >= 0) return Math.Max(10, 80 - lateIdx);

            if (entry.Quality.Contains("至高", StringComparison.Ordinal)) return 60;
            if (entry.Quality.Contains("稀有", StringComparison.Ordinal)) return 45;
            if (entry.Quality.Contains("罕见", StringComparison.Ordinal)) return 30;
            return 15;
        }

        private static HashSet<string> GetPreferredPlanetNames(IReadOnlyList<string>? ownedJokerNames,
            HandType? focusHandType)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            string? focusPlanet = focusHandType.HasValue ? GetPlanetNameForHand(focusHandType.Value) : null;
            if (focusPlanet != null) result.Add(focusPlanet);

            if (ownedJokerNames == null || ownedJokerNames.Count == 0) return result;

            bool straight = false, flush = false, twoPair = false, pair = false, three = false;
            foreach (string name in ownedJokerNames)
            {
                HandType? target = GetJokerTargetHandType(name);
                switch (target)
                {
                    case HandType.Straight: straight = true; break;
                    case HandType.Flush: flush = true; break;
                    case HandType.TwoPair: twoPair = true; break;
                    case HandType.Pair: pair = true; break;
                    case HandType.ThreeOfAKind: three = true; break;
                }
            }

            if (straight) result.Add("五月拉格");
            if (flush) result.Add("同心拉格");
            if (twoPair) result.Add("双料拉格");
            if (pair) result.Add("琥珀拉格");
            if (three) result.Add("三花拉格");
            if (result.Count == 0 && !focusHandType.HasValue) result.Add("五月拉格");
            return result;
        }

        /// <summary>前 8 回合允许购买的高收益知情者；慢成长或固定小加成不进入攒钱阶段名单。</summary>
        public static bool IsEarlyStrongCoreJoker(string? name)
        {
            return name is "顺与从" or "亲与爱" or "加冕" or "同谋" or "公信之冠" or "镜中之冠"
                or "安可" or "全成就者" or "奇数至上" or "偶数至上" or "节俭" or "储君之冠"
                or "双射之冠" or "承继之冠" or "血亲之冠" or "流淌之冠";
        }

        private static string? GetPlanetNameForHand(HandType hand)
        {
            return hand switch
            {
                HandType.Pair => "琥珀拉格",
                HandType.ThreeOfAKind => "三花拉格",
                HandType.FullHouse => "烟熏拉格",
                HandType.FourOfAKind => "四彩拉格",
                HandType.Flush => "同心拉格",
                HandType.Straight => "五月拉格",
                HandType.TwoPair => "双料拉格",
                HandType.StraightFlush => "完美拉格",
                HandType.HighCard => "孤独拉格",
                _ => null,
            };
        }

        private static HandType? GetJokerTargetHandType(string? name)
        {
            return name switch
            {
                "顺与从" or "流淌之冠" or "承继之冠" or "节律之冠" or "跳跃" => HandType.Straight,
                "亲与爱" or "同乐之冠" or "血亲之冠" or "宽容" or "血蔷之冠" or "金月之冠"
                    or "霜雪之冠" or "长风之冠" or "同盟" => HandType.Flush,
                "镜中之冠" or "默契之冠" or "偏爱之冠" => HandType.TwoPair,
                "双射之冠" or "孪生之冠" or "双子之冠" or "稳定结构" or "弃子之冠" => HandType.Pair,
                "众者之冠" or "三位之冠" => HandType.ThreeOfAKind,
                _ => null,
            };
        }

        /// <summary>返回知情者在当前阶段的购买优先级下标；-1 表示不在购买名单内。</summary>
        public int GetJokerPriorityIndex(string? name, bool earlyOrUnknown)
        {
            if (string.IsNullOrWhiteSpace(name)) return -1;
            return earlyOrUnknown
                ? _options.EarlyExcellentJokerNames.IndexOf(name)
                : _options.PriorityNames.IndexOf(name);
        }

        public bool IsGoodTarot(ScarletBuffEntry? entry)
            => entry != null && entry.Category == ScarletBuffCategory.Tarot
               && _options.TarotPriorityNames.Contains(entry.Name);

        public bool IsPriorityTarot(ScarletBuffEntry? entry, bool earlyOrUnknown)
        {
            if (entry == null || entry.Category != ScarletBuffCategory.Tarot) return false;
            var names = earlyOrUnknown ? _options.EarlyExcellentTarotNames : _options.TarotPriorityNames;
            return names.Contains(entry.Name);
        }

        private bool TryResolvePurchasePriority(ScarletBuffEntry buff, bool earlyOrUnknown, int reserve,
            bool finalRound, HandType? focus, out int tier, out int order, out int keepGold)
        {
            tier = int.MaxValue;
            order = int.MaxValue;
            keepGold = reserve;

            if (buff.Category == ScarletBuffCategory.Joker)
            {
                int idx = GetJokerPriorityIndex(buff.Name, earlyOrUnknown);
                if (idx < 0)
                {
                    // 不在通用名单、但正好服务当前主牌型的专题知情者也允许购买；偏离主牌型的仍拒绝。
                    HandType? target = GetJokerTargetHandType(buff.Name);
                    if (!focus.HasValue || target != focus.Value) return false;
                    idx = 40;
                }
                tier = 0;
                order = idx;
                // 攒钱阶段只有最前面的核心知情者允许把金币花到少量底钱，其余保留 EarlyReserveGold。
                if (earlyOrUnknown && !finalRound && idx >= _options.EarlyCoreKeepGoldCount)
                    keepGold = reserve;
                else if (earlyOrUnknown && !finalRound)
                    keepGold = Math.Min(reserve, _options.EarlyExcellentKeepGold);
                return true;
            }

            if (buff.Category == ScarletBuffCategory.Tarot)
            {
                var names = earlyOrUnknown ? _options.EarlyExcellentTarotNames : _options.TarotPriorityNames;
                int idx = names.IndexOf(buff.Name);
                if (idx < 0) return false;
                tier = 2;
                order = idx;
                return true;
            }

            if (buff.Category == ScarletBuffCategory.Planet)
            {
                int idx = _options.PlanetPriorityNames.IndexOf(buff.Name);
                if (idx < 0) return false;
                tier = 1;
                order = idx;
                keepGold = earlyOrUnknown && !finalRound
                    ? Math.Max(reserve, _options.EarlyPlanetReserveGold)
                    : Math.Max(reserve, _options.PlanetReserveGold);
                return true;
            }

            return false;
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

        /// <summary>右上角“回合15/24”文本 ROI，用于区分前期攒钱与后期冲刺阶段。</summary>
        public ScarletRoi? RoundTextRoi { get; set; } = ScarletGambitLayout.RoundTextRoi;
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

            if (_options.RoundTextRoi.HasValue)
            {
                var roundOcr = await ReadRoiAsync(frame, _options.RoundTextRoi.Value, ct).ConfigureAwait(false);
                context.RoundOcrText = (roundOcr.Text ?? string.Empty).Trim();
                ParseRound(context.RoundOcrText, out int? round, out int? total);
                context.RoundNumber = round;
                context.RoundTotal = total;
            }

            return context;
        }

        private static void ParseRound(string? text, out int? round, out int? total)
        {
            round = null;
            total = null;
            if (string.IsNullOrWhiteSpace(text)) return;
            Match m = Regex.Match(text, @"(\d{1,2})\s*/\s*(\d{1,2})");
            if (m.Success)
            {
                if (int.TryParse(m.Groups[1].Value, out int r)) round = r;
                if (int.TryParse(m.Groups[2].Value, out int t)) total = t;
                return;
            }
            // OCR 偶尔吞掉斜杠，输出“回合1524”，末尾两位为回合总数、前两位为当前回合。
            Match digits = Regex.Match(text, @"(\d{1,2})(\d{2})\s*$");
            if (digits.Success)
            {
                if (int.TryParse(digits.Groups[1].Value, out int r)) round = r;
                if (int.TryParse(digits.Groups[2].Value, out int t)) total = t;
            }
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