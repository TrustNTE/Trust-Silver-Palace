using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenCvSharp;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>
    /// 单个模板：灰度图 + 可选透明通道掩码（图集模板使用 alpha 掩码，按钮 bmp 使用全区域）。
    /// 带掩码的模板在加载时预计算去均值浮点核与掩码能量，用于稳定计算掩码 ZNCC。
    /// </summary>
    public sealed class ScarletTemplate
    {
        public string Name { get; init; } = string.Empty;
        public Mat Gray { get; init; } = new();
        public Mat? Mask { get; init; }
        public Mat? MaskFloat { get; init; }
        public Mat? ZeroMeanFloat { get; init; }
        public double MaskArea { get; init; }
        public double TemplateEnergy { get; init; }
        public int Width => Gray.Width;
        public int Height => Gray.Height;
    }

    /// <summary>
    /// 模板库：读取 Assets\ScarletGambit\ScarletGambit 下的 ScarletGambit.json + ScarletGambit.png 图集，
    /// 以及 btu_Continue / btu_PlayCard / btu_DiscardCard / btu_Purchase 等单张 bmp 模板。
    /// 提供带 ROI 的模板匹配，返回 1920×1080 逻辑坐标供点击接口使用。
    /// </summary>
    public sealed class ScarletGambitTemplateBank
    {
        private readonly Dictionary<string, ScarletTemplate> _templates =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly List<string> _missingButtons = new();

        public ScarletGambitTemplateBank(string? templateDirectory = null)
        {
            TemplateDirectory = string.IsNullOrWhiteSpace(templateDirectory)
                ? ScarletGambitLayout.DefaultTemplateDirectory
                : templateDirectory;

            LoadAtlas(TemplateDirectory);
            LoadButtonTemplates(TemplateDirectory);
        }

        public string TemplateDirectory { get; }
        public IReadOnlyList<string> MissingButtons => _missingButtons;
        public IEnumerable<string> TemplateNames => _templates.Keys;

        public bool HasTemplate(string name) => _templates.ContainsKey(name);

        public bool TryGetTemplate(string name, out ScarletTemplate template)
            => _templates.TryGetValue(name, out template!);

        /// <summary>
        /// 在 frameOrGray 的指定 ROI 内匹配模板，返回匹配得分（0~1）和模板中心对应的 1920×1080 逻辑坐标。
        /// 模板不存在或 ROI 比模板还小时返回 0。
        /// </summary>
        public double MatchInRoi(Mat frameOrGray, string templateName, ScarletRoi roi, out ScarletPoint logicalCenter)
        {
            logicalCenter = new ScarletPoint(roi.CenterX, roi.CenterY);
            if (!_templates.TryGetValue(templateName, out var tpl)) return 0;

            Mat gray = EnsureGray(frameOrGray, out bool converted);
            try
            {
                Rect roiRect = roi.ToRect(gray.Size(),
                    ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
                if (roiRect.Width < tpl.Width || roiRect.Height < tpl.Height) return 0;

                using var search = new Mat(gray, roiRect);
                double score = MatchTemplateBest(search, tpl, out Point bestLoc);

                double sx = gray.Width / (double)ScarletGambitLayout.ReferenceWidth;
                double sy = gray.Height / (double)ScarletGambitLayout.ReferenceHeight;
                if (sx <= 1e-6 || sy <= 1e-6) return score;

                logicalCenter = new ScarletPoint(
                    (roiRect.X + bestLoc.X + tpl.Width / 2.0) / sx,
                    (roiRect.Y + bestLoc.Y + tpl.Height / 2.0) / sy);
                return score;
            }
            finally
            {
                if (converted) gray.Dispose();
            }
        }

        public bool TryMatch(Mat frameOrGray, string templateName, ScarletRoi roi, double threshold,
            out ScarletPoint logicalCenter, out double score)
        {
            score = MatchInRoi(frameOrGray, templateName, roi, out logicalCenter);
            return score >= threshold;
        }

        /// <summary>在给定灰度搜索图上对所有候选模板取最高分，返回最高分及对应模板名。</summary>
        public double FindBestTemplate(Mat grayFrame, IReadOnlyList<string> templateNames,
            ScarletRoi roi, out string bestTemplateName)
        {
            bestTemplateName = string.Empty;
            double best = 0;
            foreach (string name in templateNames)
            {
                double s = MatchInRoi(grayFrame, name, roi, out _);
                if (s > best || string.IsNullOrEmpty(bestTemplateName))
                {
                    best = s;
                    bestTemplateName = name;
                }
            }
            return best;
        }

        /// <summary>将任意通道图转为灰度图；converted=false 表示调用方自己负责释放。</summary>
        public static Mat EnsureGray(Mat frameOrGray, out bool converted)
        {
            if (frameOrGray.Channels() == 1)
            {
                converted = false;
                return frameOrGray;
            }

            var gray = new Mat();
            Cv2.CvtColor(frameOrGray, gray, frameOrGray.Channels() == 4
                ? ColorConversionCodes.BGRA2GRAY
                : ColorConversionCodes.BGR2GRAY);
            converted = true;
            return gray;
        }

        private static double MatchTemplateBest(Mat searchGray, ScarletTemplate tpl, out Point bestLoc)
        {
            bestLoc = new Point(0, 0);
            if (searchGray.Empty() || tpl.Width > searchGray.Width || tpl.Height > searchGray.Height)
                return 0;

            if (tpl.Mask != null && tpl.MaskFloat != null && tpl.ZeroMeanFloat != null && tpl.MaskArea > 1e-6)
                return MatchMaskedZncc(searchGray, tpl, out bestLoc);

            using var result = new Mat();
            bestLoc = new Point(0, 0);
            try
            {
                Cv2.MatchTemplate(searchGray, tpl.Gray, result, TemplateMatchModes.CCoeffNormed);
            }
            catch (OpenCVException)
            {
                return 0;
            }

            if (result.Empty()) return 0;
            result.MinMaxLoc(out _, out double maxVal, out _, out Point maxLoc);
            bestLoc = maxLoc;
            if (double.IsNaN(maxVal) || double.IsInfinity(maxVal)) return 0;
            return Math.Clamp(maxVal, -1.0, 1.0);
        }

        /// <summary>
        /// 带透明掩码的零均值归一化相关（ZNCC）：
        /// 只统计模板不透明像素，对“整块纯色背景”得分约 0，不会像 CCORR_NORMED 那样在空槽位误报高分。
        /// </summary>
        private static double MatchMaskedZncc(Mat searchGray, ScarletTemplate tpl, out Point bestLoc)
        {
            bestLoc = new Point(0, 0);
            using var searchF = new Mat();
            searchGray.ConvertTo(searchF, MatType.CV_32F);

            using var searchSq = new Mat();
            Cv2.Multiply(searchF, searchF, searchSq);

            using var sumI = new Mat();
            using var sumI2 = new Mat();
            Cv2.MatchTemplate(searchF, tpl.MaskFloat!, sumI, TemplateMatchModes.CCorr);
            Cv2.MatchTemplate(searchSq, tpl.MaskFloat!, sumI2, TemplateMatchModes.CCorr);

            using var numerator = new Mat();
            Cv2.MatchTemplate(searchF, tpl.ZeroMeanFloat!, numerator, TemplateMatchModes.CCorr);

            int rows = numerator.Rows;
            int cols = numerator.Cols;
            double n = tpl.MaskArea;
            double denomT = tpl.TemplateEnergy;
            double best = 0;
            Point loc = new(0, 0);

            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    double s1 = sumI.At<float>(y, x);
                    double s2 = sumI2.At<float>(y, x);
                    double denomI = s2 - s1 * s1 / n;
                    if (denomI <= 1e-6 || denomT <= 1e-6) continue;

                    double z = numerator.At<float>(y, x) / Math.Sqrt(denomI * denomT);
                    if (z > best)
                    {
                        best = z;
                        loc = new Point(x, y);
                    }
                }
            }

            bestLoc = loc;
            return Math.Clamp(best, -1.0, 1.0);
        }

        private void LoadAtlas(string dir)
        {
            string jsonPath = Path.Combine(dir, ScarletGambitLayout.AtlasJsonFileName);
            string pngPath = Path.Combine(dir, ScarletGambitLayout.AtlasPngFileName);
            if (!File.Exists(jsonPath))
                throw new FileNotFoundException($"红藤秘弈图集 JSON 不存在：{jsonPath}");
            if (!File.Exists(pngPath))
                throw new FileNotFoundException($"红藤秘弈图集 PNG 不存在：{pngPath}");

            using var atlas = Cv2.ImRead(pngPath, ImreadModes.Unchanged);
            if (atlas.Empty())
                throw new InvalidOperationException($"红藤秘弈图集 PNG 读取失败：{pngPath}");

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException($"红藤秘弈图集 JSON 根节点不是对象：{jsonPath}");

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                int x = GetInt(prop.Value, "x");
                int y = GetInt(prop.Value, "y");
                int w = GetInt(prop.Value, "w");
                int h = GetInt(prop.Value, "h");
                if (w <= 0 || h <= 0) continue;

                var rect = new Rect(x, y, w, h);
                Rect safe = rect.Intersect(new Rect(0, 0, atlas.Width, atlas.Height));
                if (safe.Width <= 0 || safe.Height <= 0) continue;

                using var crop = new Mat(atlas, safe);
                using var gray = new Mat();
                Cv2.CvtColor(crop, gray, crop.Channels() == 4
                    ? ColorConversionCodes.BGRA2GRAY
                    : ColorConversionCodes.BGR2GRAY);

                Mat? mask = null;
                Mat? maskFloat = null;
                Mat? zeroMean = null;
                double maskArea = 0;
                double templateEnergy = 0;

                if (crop.Channels() == 4)
                {
                    using var alpha = new Mat();
                    Cv2.ExtractChannel(crop, alpha, 3);
                    var bin = new Mat();
                    Cv2.Threshold(alpha, bin, 96, 255, ThresholdTypes.Binary);
                    maskArea = Cv2.CountNonZero(bin);
                    if (maskArea > 0)
                    {
                        mask = bin;
                        maskFloat = new Mat();
                        bin.ConvertTo(maskFloat, MatType.CV_32F, 1.0 / 255.0);

                        using var grayF = new Mat();
                        gray.ConvertTo(grayF, MatType.CV_32F);
                        Cv2.MeanStdDev(gray, out Scalar mean, out _, mask);
                        double meanT = mean.Val0;
                        zeroMean = new Mat();
                        Cv2.Subtract(grayF, new Scalar(meanT), zeroMean);
                        Cv2.Multiply(zeroMean, maskFloat, zeroMean);

                        using var sq = new Mat();
                        Cv2.Multiply(zeroMean, zeroMean, sq);
                        templateEnergy = Cv2.Sum(sq).Val0;
                    }
                    else
                    {
                        bin.Dispose();
                    }
                }

                _templates[prop.Name] = new ScarletTemplate
                {
                    Name = prop.Name,
                    Gray = gray.Clone(),
                    Mask = mask,
                    MaskFloat = maskFloat,
                    ZeroMeanFloat = zeroMean,
                    MaskArea = maskArea,
                    TemplateEnergy = templateEnergy,
                };
            }
        }

        private void LoadButtonTemplates(string dir)
        {
            (string key, string file)[] buttons =
            {
                (ScarletGambitLayout.ButtonContinue, "btu_Continue.bmp"),
                (ScarletGambitLayout.ButtonPlayCard, "btu_PlayCard.png"),
                (ScarletGambitLayout.ButtonDiscardCard, "btu_DiscardCard.png"),
                (ScarletGambitLayout.ButtonPurchase, "btu_Purchase.bmp"),
                (ScarletGambitLayout.ButtonNextRound, "btu_NextRound.png"),
                (ScarletGambitLayout.ButtonChange, "btu_Change.png"),
                (ScarletGambitLayout.ButtonRedVineEnd, "btu_RedVineEnd.bmp"),
            };

            foreach (var (key, file) in buttons)
            {
                string path = Path.Combine(dir, file);
                if (!File.Exists(path))
                {
                    _missingButtons.Add(file);
                    continue;
                }

                using var img = Cv2.ImRead(path, ImreadModes.Grayscale);
                if (img.Empty())
                {
                    _missingButtons.Add(file);
                    continue;
                }

                _templates[key] = new ScarletTemplate
                {
                    Name = key,
                    Gray = img.Clone(),
                    Mask = null,
                };
            }
        }

        private static int GetInt(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement el)) return 0;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int n)) return n;
            return 0;
        }
    }
}