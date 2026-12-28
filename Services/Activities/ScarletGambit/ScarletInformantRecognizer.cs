using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using OpenCvSharp;
using OpenCvSharp.Features2D;
using TrustSP.Infrastructure.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    public sealed class ScarletInformantRecognitionOptions
    {
        /// <summary>官方知情者图标目录（默认 Assets\ScarletGambit\ScarletGambit\JokerCards）。</summary>
        public string? TemplateDirectory { get; set; }

        /// <summary>Lowe ratio test 阈值，越小越严格。</summary>
        public double RatioTest { get; set; } = 0.75;

        /// <summary>通过 ratio test 的最少好匹配数。</summary>
        public int MinGoodMatches { get; set; } = 6;

        /// <summary>RANSAC 单应矩阵最少内点数。</summary>
        public int MinInliers { get; set; } = 5;

        /// <summary>第一名相对第二名的最小内点倍数，避免两个相似图标难分时误判。</summary>
        public double MinMarginRatio { get; set; } = 1.15;

        /// <summary>第一名至少比第二名多出的内点数。</summary>
        public int MinMarginCount { get; set; } = 2;

        /// <summary>同一槽位图像内容不变时复用上次 SIFT 结果，避免每次读状态都重算 72 张模板。</summary>
        public bool EnableCache { get; set; } = true;
    }

    public sealed class ScarletRecognizedInformant
    {
        public int SlotIndex { get; init; }
        public string IconName { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public ScarletBuffEntry? Entry { get; init; }
        public int GoodMatches { get; init; }
        public int Inliers { get; init; }
        public int SecondInliers { get; init; }
        public double Score { get; init; }
    }

    /// <summary>
    /// 知情者（小丑牌）槽位识别：把实机槽位截图与官方解包 JokerCards 图标做 SIFT 匹配。
    /// 只负责“这格是哪个官方图标”，不参与计分；映射到配置行后由 ScarletGameStateReader 组装 ScarletJoker。
    /// </summary>
    public sealed class ScarletInformantRecognizer : IDisposable
    {
        private sealed class IconTemplate
        {
            public string IconName = string.Empty;
            public KeyPoint[] Keypoints = Array.Empty<KeyPoint>();
            public Mat? Descriptors;
            public Mat? Gray;
            public Mat? Color;
            public Mat? Alpha;
        }

        private sealed class SlotCandidate
        {
            public IconTemplate Template = null!;
            public int Good;
            public int Inliers;
            public double ShapeNcc;
            public double ColorHueDiff = 90;
            public int ColorPixels;
        }

        private sealed class SlotMatch
        {
            public string IconName = string.Empty;
            public int Good;
            public int Inliers;
            public int SecondInliers;
        }

        private readonly ScarletInformantRecognitionOptions _options;
        private readonly ScarletBuffCatalog _catalog;
        private readonly Dictionary<string, ScarletBuffEntry> _entriesByIcon =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ulong, SlotMatch?> _slotCache = new();
        private readonly object _initLock = new();

        private SIFT? _sift;
        private BFMatcher? _matcher;
        private List<IconTemplate>? _templates;
        private bool _disposed;

        public ScarletInformantRecognizer(
            ScarletBuffCatalog? catalog = null,
            ScarletInformantRecognitionOptions? options = null)
        {
            _catalog = catalog ?? ScarletBuffCatalog.LoadDefault();
            _options = options ?? new ScarletInformantRecognitionOptions();

            foreach (var entry in _catalog.Entries)
            {
                if (entry.Category != ScarletBuffCategory.Joker || string.IsNullOrWhiteSpace(entry.Icon))
                    continue;
                string icon = Path.GetFileNameWithoutExtension(entry.Icon);
                if (!string.IsNullOrEmpty(icon))
                    _entriesByIcon[icon] = entry;
            }
        }

        public ScarletBuffEntry? MatchByTitle(string? ocrText)
        {
            if (string.IsNullOrWhiteSpace(ocrText)) return null;
            string compact = new string(ocrText.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            return _catalog.TryMatch(compact, out var entry, out _)
                   && entry != null && entry.Category == ScarletBuffCategory.Joker
                   && compact.Contains(entry.Name, StringComparison.Ordinal)
                ? entry
                : null;
        }

        public IReadOnlyList<ScarletRecognizedInformant> Recognize(Mat frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (_disposed) throw new ObjectDisposedException(nameof(ScarletInformantRecognizer));

            EnsureInitialized();
            if (_templates == null || _templates.Count == 0) return Array.Empty<ScarletRecognizedInformant>();

            Mat gray = ScarletGambitTemplateBank.EnsureGray(frame, out bool converted);
            Mat? colorBgr = null;
            bool colorConverted = false;
            if (frame.Channels() == 3)
            {
                colorBgr = frame;
            }
            else if (frame.Channels() == 4)
            {
                colorBgr = new Mat();
                Cv2.CvtColor(frame, colorBgr, ColorConversionCodes.BGRA2BGR);
                colorConverted = true;
            }
            try
            {
                var result = new List<ScarletRecognizedInformant>();
                for (int i = 0; i < ScarletGambitLayout.InformantSlotRois.Length; i++)
                {
                    var roi = ScarletGambitLayout.InformantSlotRois[i];
                    Rect rect = roi.ToRect(gray.Size(),
                        ScarletGambitLayout.ReferenceWidth, ScarletGambitLayout.ReferenceHeight);
                    using var crop = new Mat(gray, rect).Clone();
                    SlotMatch? match = MatchSlotWithCache(crop, colorBgr, rect);
                    if (match == null) continue; // 单格特征不足时继续扫后续槽位，不把空槽当终点

                    string iconName = match.IconName;
                    if (!_entriesByIcon.TryGetValue(iconName, out var entry))
                        continue;

                    result.Add(new ScarletRecognizedInformant
                    {
                        SlotIndex = i,
                        IconName = iconName,
                        Name = entry.Name,
                        Entry = entry,
                        GoodMatches = match.Good,
                        Inliers = match.Inliers,
                        SecondInliers = match.SecondInliers,
                        Score = match.Inliers / (double)Math.Max(1, match.SecondInliers + match.Inliers),
                    });
                }
                return result;
            }
            finally
            {
                if (converted) gray.Dispose();
                if (colorConverted) colorBgr?.Dispose();
            }
        }

        private SlotMatch? MatchSlotWithCache(Mat slotGray, Mat? colorFrame, Rect rect)
        {
            ulong hash = ComputeHash(slotGray);
            if (_options.EnableCache && _slotCache.TryGetValue(hash, out var cached))
                return cached;

            using var cropColor = colorFrame != null
                ? new Mat(colorFrame, rect).Clone()
                : null;
            SlotMatch? match = MatchSlot(slotGray, cropColor);
            if (_options.EnableCache) _slotCache[hash] = match;
            return match;
        }

        private SlotMatch? MatchSlot(Mat slotGray, Mat? slotColor)
        {
            if (_sift == null || _matcher == null || _templates == null) return null;

            using var slotDesc = new Mat();
            _sift.DetectAndCompute(slotGray, null, out KeyPoint[] slotKp, slotDesc);
            if (slotDesc.Empty() || slotKp.Length == 0)
                return null;

            using var slotHsv = new Mat();
            if (slotColor != null)
                Cv2.CvtColor(slotColor, slotHsv, ColorConversionCodes.BGR2HSV);

            var ranked = new List<SlotCandidate>();
            foreach (var tpl in _templates)
            {
                if (tpl.Descriptors == null || tpl.Descriptors.Empty()) continue;
                SlotCandidate? candidate = EvaluateCandidate(slotGray, slotHsv, slotKp, slotDesc, tpl);
                if (candidate != null) ranked.Add(candidate);
            }

            if (ranked.Count == 0) return null;
            ranked.Sort((a, b) =>
            {
                int c = b.Inliers.CompareTo(a.Inliers);
                return c != 0 ? c : b.Good.CompareTo(a.Good);
            });

            SlotCandidate best = ranked[0];
            int secondInliers = ranked.Count > 1 ? ranked[1].Inliers : 0;
            if (best.Inliers < _options.MinInliers) return null;

            // 同一套皇冠底图的变体（Clever/Insidious/Treacherous）灰度 SIFT 内点几乎打平，
            // 这时用单应矩阵把官方模板反投影到槽位，按 alpha 区域与实机灰度做 NCC 区分图标外观。
            bool ambiguous = ranked.Count > 1
                && best.Inliers < secondInliers * _options.MinMarginRatio
                && best.Inliers - secondInliers < _options.MinMarginCount;
            if (ambiguous)
            {
                double floor = Math.Max(_options.MinInliers, best.Inliers * 0.85);
                var close = ranked.Where(c => c.Inliers >= floor)
                    .OrderBy(c => c.ColorPixels >= 20 ? c.ColorHueDiff : 180)
                    .ThenByDescending(c => c.ShapeNcc)
                    .ToList();
                if (close.Count < 2) return null;
                SlotCandidate top = close[0];
                SlotCandidate next = close[1];
                bool hueDecisive = top.ColorPixels >= 20 && next.ColorPixels >= 20
                    && next.ColorHueDiff - top.ColorHueDiff >= 12;
                bool shapeDecisive = top.ShapeNcc >= next.ShapeNcc + 0.05;
                if (!hueDecisive && !shapeDecisive) return null;
                best = top;
            }

            return new SlotMatch
            {
                IconName = best.Template.IconName,
                Good = best.Good,
                Inliers = best.Inliers,
                SecondInliers = secondInliers,
            };
        }

        private SlotCandidate? EvaluateCandidate(
            Mat slotGray, Mat slotHsv, KeyPoint[] slotKp, Mat slotDesc, IconTemplate tpl)
        {
            if (_matcher == null || tpl.Descriptors == null || tpl.Descriptors.Empty())
                return null;

            DMatch[][] matches = _matcher.KnnMatch(slotDesc, tpl.Descriptors, 2);
            var src = new List<Point2f>();
            var dst = new List<Point2f>();
            int good = 0;
            foreach (var pair in matches)
            {
                if (pair.Length < 2) continue;
                if (pair[0].Distance > _options.RatioTest * pair[1].Distance) continue;
                good++;
                int ti = pair[0].TrainIdx;
                int qi = pair[0].QueryIdx;
                if (ti < 0 || ti >= tpl.Keypoints.Length || qi < 0 || qi >= slotKp.Length) continue;
                src.Add(tpl.Keypoints[ti].Pt);
                dst.Add(slotKp[qi].Pt);
            }

            if (good < _options.MinGoodMatches) return null;

            int inliers = Math.Min(good, 4);
            double ncc = 0;
            double hueDiff = 90;
            int colorPixels = 0;
            if (src.Count >= 4)
            {
                try
                {
                    using var srcMat = Mat.FromArray(src.ToArray());
                    using var dstMat = Mat.FromArray(dst.ToArray());
                    using var inlierMask = new Mat();
                    using Mat? homography = Cv2.FindHomography(
                        srcMat, dstMat, HomographyMethods.Ransac, 5.0, inlierMask);
                    if (homography != null && !homography.Empty() && !inlierMask.Empty())
                    {
                        inliers = Cv2.CountNonZero(inlierMask);
                        ComputeWarpedAppearance(slotGray, slotHsv, tpl, homography,
                            out ncc, out hueDiff, out colorPixels);
                    }
                }
                catch
                {
                    // 极端噪声导致退化时不阻断识别，保留最小内点估计。
                }
            }

            if (inliers < _options.MinInliers) return null;
            return new SlotCandidate
            {
                Template = tpl,
                Good = good,
                Inliers = inliers,
                ShapeNcc = ncc,
                ColorHueDiff = hueDiff,
                ColorPixels = colorPixels,
            };
        }

        private static void ComputeWarpedAppearance(
            Mat slotGray, Mat slotHsv, IconTemplate tpl, Mat homography,
            out double ncc, out double hueDiff, out int colorPixels)
        {
            ncc = 0;
            hueDiff = 90;
            colorPixels = 0;
            if (tpl.Gray == null || tpl.Alpha == null) return;
            var size = new OpenCvSharp.Size(slotGray.Cols, slotGray.Rows);
            using var warpedGray = new Mat();
            using var warpedAlpha = new Mat();
            Cv2.WarpPerspective(tpl.Gray, warpedGray, homography, size);
            Cv2.WarpPerspective(tpl.Alpha, warpedAlpha, homography, size);

            int rows = slotGray.Rows;
            int cols = slotGray.Cols;
            double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
            int count = 0;
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    if (warpedAlpha.At<byte>(y, x) <= 128) continue;
                    double a = slotGray.At<byte>(y, x);
                    double b = warpedGray.At<byte>(y, x);
                    sumA += a; sumB += b;
                    sumAA += a * a; sumBB += b * b;
                    sumAB += a * b;
                    count++;
                }
            }
            if (count >= 30)
            {
                double cov = sumAB - sumA * sumB / count;
                double varA = sumAA - sumA * sumA / count;
                double varB = sumBB - sumB * sumB / count;
                if (varA > 1e-6 && varB > 1e-6)
                    ncc = cov / Math.Sqrt(varA * varB);
            }

            if (tpl.Color == null || slotHsv.Empty()) return;
            using var warpedColor = new Mat();
            Cv2.WarpPerspective(tpl.Color, warpedColor, homography, size);
            using var warpedHsv = new Mat();
            Cv2.CvtColor(warpedColor, warpedHsv, ColorConversionCodes.BGR2HSV);
            double hueSum = 0;
            int colored = 0;
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < cols; x++)
                {
                    if (warpedAlpha.At<byte>(y, x) <= 128) continue;
                    Vec3b th = warpedHsv.At<Vec3b>(y, x);
                    if (th.Item1 > 70 && th.Item2 > 60)
                    {
                        Vec3b sh = slotHsv.At<Vec3b>(y, x);
                        if (sh.Item2 <= 40) continue;
                        double d = Math.Abs(th.Item0 - sh.Item0);
                        d = Math.Min(d, 180 - d);
                        hueSum += d;
                        colored++;
                    }
                }
            }
            colorPixels = colored;
            if (colored >= 20) hueDiff = hueSum / colored;
        }

        private void EnsureInitialized()
        {
            if (_templates != null) return;
            lock (_initLock)
            {
                if (_templates != null) return;

                string root = string.IsNullOrWhiteSpace(_options.TemplateDirectory)
                    ? Path.Combine(ScarletGambitLayout.DefaultTemplateDirectory, "JokerCards")
                    : _options.TemplateDirectory!;
                var templates = new List<IconTemplate>();
                if (Directory.Exists(root))
                {
                    _sift = SIFT.Create(0, 3, 0.04, 10, 1.6);
                    _matcher = new BFMatcher(NormTypes.L2);
                    foreach (string path in Directory.EnumerateFiles(root, "*.png").OrderBy(p => p, StringComparer.Ordinal))
                    {
                        string iconName = Path.GetFileNameWithoutExtension(path);
                        if (!_entriesByIcon.ContainsKey(iconName)) continue;

                        using var img = Cv2.ImRead(path, ImreadModes.Unchanged);
                        if (img.Empty()) continue;

                        using var gray = new Mat();
                        if (img.Channels() == 4)
                            Cv2.CvtColor(img, gray, ColorConversionCodes.BGRA2GRAY);
                        else if (img.Channels() == 3)
                            Cv2.CvtColor(img, gray, ColorConversionCodes.BGR2GRAY);
                        else
                            img.CopyTo(gray);

                        // 与离线 SIFT 验证保持一致：按灰度图全图提特征，不按 alpha 抠图。
                        // 实机槽位图标很小，抠图会过滤掉部分边缘特征导致好匹配数掉到阈值以下。
                        var desc = new Mat();
                        _sift.DetectAndCompute(gray, null, out KeyPoint[] kp, desc);
                        if (kp.Length > 0 && !desc.Empty())
                        {
                            Mat? alpha = null;
                            Mat? color = null;
                            if (img.Channels() == 4)
                            {
                                alpha = new Mat();
                                Cv2.ExtractChannel(img, alpha, 3);
                                color = new Mat();
                                Cv2.CvtColor(img, color, ColorConversionCodes.BGRA2BGR);
                            }
                            else if (img.Channels() == 3)
                            {
                                color = img.Clone();
                            }
                            templates.Add(new IconTemplate
                            {
                                IconName = iconName,
                                Keypoints = kp,
                                Descriptors = desc,
                                Gray = gray.Clone(),
                                Color = color,
                                Alpha = alpha,
                            });
                        }
                        else
                        {
                            desc.Dispose();
                        }
                    }
                }

                _templates = templates;
            }
        }

        private static ulong ComputeHash(Mat gray)
        {
            using var small = new Mat();
            Cv2.Resize(gray, small, new OpenCvSharp.Size(32, 16), 0, 0, InterpolationFlags.Area);
            int total = (int)small.Total();
            byte[] buffer = new byte[total];
            if (small.IsContinuous())
                Marshal.Copy(small.Data, buffer, 0, total);
            else
                return (ulong)DateTime.UtcNow.Ticks;

            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < buffer.Length; i++)
            {
                hash ^= buffer[i];
                hash *= 1099511628211UL;
            }
            return hash;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_templates != null)
            {
                foreach (var tpl in _templates)
                {
                    tpl.Descriptors?.Dispose();
                    tpl.Gray?.Dispose();
                    tpl.Color?.Dispose();
                    tpl.Alpha?.Dispose();
                }
            }
            _sift?.Dispose();
            _matcher?.Dispose();
            _templates = null;
            _sift = null;
            _matcher = null;
            _slotCache.Clear();
        }
    }
}