using System;
using System.IO;
using OpenCvSharp;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>
    /// 1920×1080 逻辑坐标 ROI（左上包含、右下不包含）。
    /// 截图帧可能是其它分辨率时，由 <see cref="ToRect(Size)"/> 统一换算到实际帧尺寸。
    /// </summary>
    public readonly record struct ScarletRoi(int X1, int Y1, int X2, int Y2)
    {
        public int Width => Math.Max(0, X2 - X1);
        public int Height => Math.Max(0, Y2 - Y1);
        public int CenterX => (X1 + X2) / 2;
        public int CenterY => (Y1 + Y2) / 2;

        public Rect ToRect(OpenCvSharp.Size frameSize, int referenceWidth, int referenceHeight)
        {
            double sx = frameSize.Width / (double)referenceWidth;
            double sy = frameSize.Height / (double)referenceHeight;

            int x = (int)Math.Round(X1 * sx);
            int y = (int)Math.Round(Y1 * sy);
            int w = (int)Math.Round(Width * sx);
            int h = (int)Math.Round(Height * sy);

            x = Math.Clamp(x, 0, Math.Max(0, frameSize.Width - 1));
            y = Math.Clamp(y, 0, Math.Max(0, frameSize.Height - 1));
            w = Math.Clamp(w, 1, Math.Max(1, frameSize.Width - x));
            h = Math.Clamp(h, 1, Math.Max(1, frameSize.Height - y));
            return new Rect(x, y, w, h);
        }
    }

    /// <summary>
    /// 红藤秘弈实机 1920×1080 布局常量：模板目录、各按钮/牌区/桌边服务 ROI 与匹配阈值。
    /// 所有坐标来自实机标定；如需适配其它分辨率只改这里或调用 <see cref="ScarletRoi.ToRect(Size,int,int)"/> 换算。
    /// </summary>
    public static class ScarletGambitLayout
    {
        public const int ReferenceWidth = 1920;
        public const int ReferenceHeight = 1080;

        public const string TemplateRelativeDirectory = "Assets/ScarletGambit/ScarletGambit";
        public const string BuffCatalogFileName = "TableSideServiceBuffs.json";
        public const string BuffCatalogRelativePath = "Assets/ScarletGambit/Config/" + BuffCatalogFileName;

        public const string AtlasJsonFileName = "ScarletGambit.json";
        public const string AtlasPngFileName = "ScarletGambit.png";

        public const string ButtonContinue = "btu_Continue";
        public const string ButtonPlayCard = "btu_PlayCard";
        public const string ButtonDiscardCard = "btu_DiscardCard";
        public const string ButtonPurchase = "btu_Purchase";
        public const string ButtonNextRound = "btu_NextRound";
        public const string ButtonChange = "btu_Change";
        public const string TemplateTableSideService = "TableSideServic";

        /// <summary>模板匹配基础阈值；单牌识别阈值可在 ScarletHandRecognitionOptions 里单独调整。</summary>
        public const double DefaultTemplateThreshold = 0.72;
        public const double PurchaseButtonVerifyThreshold = 0.68;

        // ── 回合结束“点击继续” ──────────────────────────────────────────────
        public static readonly ScarletRoi ContinueButtonRoi = new(867, 937, 975, 990);

        // ── HUD 文本 ─────────────────────────────────────────────────────────
        /// <summary>当前金币数字 ROI（只框数字，含左侧卡牌图标会把 OCR 带偏成“自o”）。</summary>
        public static readonly ScarletRoi CurrencyRoi = new(382, 44, 430, 92);
        public static readonly ScarletRoi TargetScoreRoi = new(1752, 146, 1898, 166);
        public static readonly ScarletRoi TotalScoreRoi = new(1499, 140, 1682, 169);
        public static readonly ScarletRoi HandsRemainingRoi = new(1163, 659, 1289, 720);
        public static readonly ScarletRoi DiscardsRemainingRoi = new(622, 666, 779, 718);
        /// <summary>右下角牌堆剩余/总数（如 43/52），仅作调试信息，不参与出牌次数。</summary>
        public static readonly ScarletRoi DeckRemainingRoi = new(1559, 1007, 1650, 1032);
        public static readonly ScarletRoi InformantTitleRoi = new(250, 127, 420, 157);
        public static readonly ScarletRoi SealTitleRoi = new(1536, 323, 1686, 365);

        // ── 知情者/火漆印章图标槽位 ───────────────────────────────────────────
        public static readonly ScarletRoi[] InformantSlotRois =
        {
            new(283, 159, 396, 219),
            new(281, 223, 395, 276),
            new(285, 294, 394, 342),
            new(282, 355, 395, 403),
            new(285, 416, 399, 471),
        };

        /// <summary>火漆印章 2/2 时的两枚印章 ROI（从左到右）。</summary>
        public static readonly ScarletRoi[] SealSlotRoisTwo =
        {
            new(1537, 212, 1604, 324),
            new(1609, 209, 1681, 320),
        };

        /// <summary>火漆印章 1/2 时的单枚印章 ROI（居中）。</summary>
        public static readonly ScarletRoi SealSlotRoiOne = new(1575, 213, 1648, 324);

        // ── 出牌/弃牌/刷新/下一回合按钮 ──────────────────────────────────────
        public static readonly ScarletRoi PlayButtonRoi = new(1183, 670, 1247, 708);
        public static readonly ScarletRoi DiscardButtonRoi = new(645, 667, 707, 716);
        /// <summary>左下“更换”按钮：刷新桌边服务 Buff，需策略允许后才点击。</summary>
        public static readonly ScarletRoi ChangeButtonRoi = new(722, 954, 770, 983);
        /// <summary>桌边服务“下一回合”按钮。</summary>
        public static readonly ScarletRoi NextRoundButtonRoi = new(1143, 940, 1261, 993);

        // ── 桌边服务 ─────────────────────────────────────────────────────────
        /// <summary>先在此 ROI 里匹配 TableSideServic 模板，命中才做 OCR，避免牌桌/其它界面误触发。</summary>
        public static readonly ScarletRoi TableSideServiceDetectRoi = new(426, 209, 557, 286);

        /// <summary>4 张桌边服务商品名称 OCR 区域（按左上、右上、左下、右下顺序）。</summary>
        public static readonly ScarletRoi[] TableSideOfferOcrRois =
        {
            new(589, 285, 787, 325),
            new(1132, 283, 1337, 328),
            new(593, 505, 794, 547),
            new(1135, 508, 1343, 546),
        };

        /// <summary>第 4 张名称主区域识别不到文字时的窄区域兜底（“溢流”等大字）。</summary>
        public static readonly ScarletRoi TableSideOffer4FallbackOcrRoi = new(1143, 514, 1198, 546);

        /// <summary>
        /// 4 张桌边服务购买按钮区域。第 1 张原标定遗漏，按 2×2 对称布局（同第 3 张 X、同第 2 张 Y）
        /// 并用实机截图 btu_Purchase 模板匹配验证得到 (850,454)-(923,503)，如实机变化请优先改这里。
        /// </summary>
        public static readonly ScarletRoi[] TableSidePurchaseRois =
        {
            new(850, 454, 923, 503),
            new(1390, 454, 1471, 503),
            new(850, 670, 923, 724),
            new(1378, 667, 1473, 718),
        };

        // ── 手牌 8 槽位：点数/花色 ROI（标准起手数） ─────────────────────────
        public static readonly ScarletRoi[] HandPointRois =
        {
            new(525, 801, 569, 856),
            new(638, 802, 676, 852),
            new(747, 805, 793, 851),
            new(856, 806, 913, 852),
            new(968, 809, 1004, 846),
            new(1081, 809, 1118, 855),
            new(1189, 805, 1232, 851),
            new(1303, 804, 1339, 847),
        };

        public static readonly ScarletRoi[] HandSuitRois =
        {
            new(535, 847, 633, 944),
            new(643, 849, 741, 942),
            new(747, 850, 860, 944),
            new(867, 853, 957, 942),
            new(973, 849, 1075, 932),
            new(1082, 845, 1191, 934),
            new(1197, 841, 1294, 938),
            new(1306, 842, 1406, 940),
        };

        // ── 手牌 9 槽位（拿到“特权/守财奴”等 +手牌上限后卡位会收窄）──────────
        public static readonly ScarletRoi[] HandPointRois9 =
        {
            new(525, 800, 574, 856),
            new(622, 800, 671, 856),
            new(720, 800, 769, 856),
            new(817, 800, 866, 856),
            new(916, 800, 965, 856),
            new(1015, 800, 1064, 856),
            new(1113, 800, 1162, 856),
            new(1211, 800, 1260, 856),
            new(1309, 800, 1358, 856),
        };

        public static readonly ScarletRoi[] HandSuitRois9 =
        {
            new(534, 843, 619, 950),
            new(631, 843, 716, 950),
            new(729, 843, 814, 950),
            new(826, 843, 911, 950),
            new(925, 843, 1010, 950),
            new(1024, 843, 1109, 950),
            new(1122, 843, 1207, 950),
            new(1220, 843, 1305, 950),
            new(1318, 843, 1403, 950),
        };

        // ── 出牌区 8 槽位：点数/花色 ROI ─────────────────────────────────────
        public static readonly ScarletRoi[] PlayedPointRois =
        {
            new(514, 742, 566, 794),
            new(625, 732, 671, 795),
            new(741, 741, 793, 788),
            new(850, 742, 903, 796),
            new(957, 735, 1000, 783),
            new(1073, 739, 1113, 788),
            new(1178, 735, 1226, 788),
            new(1292, 741, 1337, 791),
        };

        public static readonly ScarletRoi[] PlayedSuitRois =
        {
            new(526, 787, 640, 890),
            new(636, 788, 740, 891),
            new(743, 790, 855, 894),
            new(853, 797, 971, 904),
            new(959, 780, 1076, 888),
            new(1078, 789, 1189, 876),
            new(1182, 785, 1297, 891),
            new(1291, 773, 1418, 897),
        };

        public const int HandSlotCount = 8;
        /// <summary>官方基础 8 + 特权 1 + 守财奴 2 + Argos 角色效果 2 的硬上限。</summary>
        public const int MaxHandSlotCount = 13;
        public const int PlayedSlotCount = 8;

        /// <summary>
        /// 按实际手牌张数返回点数/花色 ROI 组：8、9 用实机标定值；
        /// 10~13 没有实机截图，按首尾卡中心线性插值并收窄宽度，避免相邻牌串位。
        /// </summary>
        public static (ScarletRoi[] Points, ScarletRoi[] Suits) GetHandSlotRois(int cardCount)
        {
            if (cardCount <= HandSlotCount) return (HandPointRois, HandSuitRois);
            if (cardCount == 9) return (HandPointRois9, HandSuitRois9);

            int count = Math.Clamp(cardCount, 10, MaxHandSlotCount);
            double step = (1334.0 - 549.0) / (count - 1);
            int pointWidth = Math.Max(38, Math.Min(49, (int)Math.Floor(step * 0.72)));
            int suitWidth = Math.Max(46, Math.Min(85, (int)Math.Floor(step - 14)));

            var points = new ScarletRoi[count];
            var suits = new ScarletRoi[count];
            for (int i = 0; i < count; i++)
            {
                double cx = 549.0 + step * i;
                int px1 = (int)Math.Round(cx - pointWidth / 2.0);
                int sx1 = (int)Math.Round(cx - suitWidth / 2.0);
                points[i] = new ScarletRoi(px1, 800, px1 + pointWidth, 856);
                suits[i] = new ScarletRoi(sx1, 843, sx1 + suitWidth, 950);
            }
            return (points, suits);
        }

        public static string DefaultTemplateDirectory
        {
            get
            {
                string baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", "ScarletGambit");
                if (Directory.Exists(baseDir)) return baseDir;

                string cwdDir = Path.Combine(Environment.CurrentDirectory, "Assets", "ScarletGambit", "ScarletGambit");
                if (Directory.Exists(cwdDir)) return cwdDir;

                return baseDir;
            }
        }

        public static string DefaultBuffCatalogPath
        {
            get
            {
                string baseDir = Path.Combine(AppContext.BaseDirectory, "Assets", "ScarletGambit", "Config", BuffCatalogFileName);
                if (File.Exists(baseDir)) return baseDir;

                string cwdDir = Path.Combine(Environment.CurrentDirectory, "Assets", "ScarletGambit", "Config", BuffCatalogFileName);
                if (File.Exists(cwdDir)) return cwdDir;

                return baseDir;
            }
        }
    }
}