using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Helpers.MiniMap;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Implementations
{
    /// <summary>
    /// 小地图匹配大地图 —— 多尺度模板匹配。
    ///
    /// 核心改进（vs 固定尺度版本）：
    ///   白银之城小地图 220px 对应多少世界范围是未知数，因此：
    ///     1. 在 TemplateSizeCandidates 的多个候选尺寸上分别做一次匹配
    ///     2. 取分数最高者作为结果
    ///     3. 用「最优/次优 分数比」判定可信度（防止平坦区域误判）
    ///
    /// 筛选条件：
    ///     bestScore >= MinConfidence  且  bestScore / secondScore >= MinScoreRatio
    /// </summary>
    public class MapMatchService : IMapMatchService, IDisposable
    {
        private readonly ILogService _logService;

        // ── 大地图 ──
        private Mat? _bigMapGray;          // 原尺寸灰度
        private Mat? _bigMapCoarse;        // 降采样（粗搜索用）
        private int _bigMapWidth;
        private int _bigMapHeight;
        private double _coarseScale;       // 粗图/原图 比例

        private FastSqDiffMatcher? _coarseMatcher;

        // ── 加载状态 ──
        // 大地图 PNG 30MB+，同步解码会卡 UI（DI Singleton 构造即触发）。改后台线程懒加载：
        // 构造只登记任务，匹配入口见 _loaded=false 直接返回 null（调用方本就容忍 null）。
        private int _loadStarted;                 // 0/1，确保只触发一次
        private volatile bool _loaded;            // 后台解码+建匹配器完成（或失败结束）

        // ── 状态 ──
        private Point2f _prevPos = new Point2f(-1, -1);

        private readonly string _debugDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "MapDebug");
        private readonly string _sampleDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "MapDebug", "MinimapSamples");
        private const int MaxSampleFiles = 50;

        private const string BigMapRelativePath = @"Assets\NTEMaps\Word_maps\主城_世界地图_51x51.png";

        public MapMatchService(ILogService logService)
        {
            _logService = logService;
            Directory.CreateDirectory(_debugDir);
            EnsureLoading();   // 后台懒加载：不阻塞构造/启动；「热加载」开关只是提前触发本方法
        }

        /// <summary>触发后台加载（幂等）。热加载开关在启动时调用，让首次地图匹配零等待。</summary>
        public void Warmup() => EnsureLoading();

        private void EnsureLoading()
        {
            if (Interlocked.CompareExchange(ref _loadStarted, 1, 0) != 0) return;
            _logService.LogInfo("[地图匹配] 大地图后台加载已排队");
            Task.Run(() =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.Lowest;   // 慢慢加载，不争 CPU
                InitializeBigMap();
            });
        }

        private void InitializeBigMap()
        {
            string mapPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BigMapRelativePath);
            if (!File.Exists(mapPath))
            {
                _logService.LogWarning($"[地图匹配] 未找到大地图: {mapPath}");
                _loaded = true;   // 结束加载态：后续匹配走 null 检查，不会一直等
                return;
            }

            try
            {
                using var raw = Cv2.ImRead(mapPath, ImreadModes.Grayscale);
                if (raw.Empty()) { _logService.LogWarning("[地图匹配] 大地图解码为空"); return; }

                _bigMapWidth = raw.Width;
                _bigMapHeight = raw.Height;
                _bigMapGray = raw.Clone();

                _coarseScale = MiniMapMatchConfig.CoarseDownsample;
                _bigMapCoarse = new Mat();
                Cv2.Resize(_bigMapGray, _bigMapCoarse,
                           new OpenCvSharp.Size((int)(_bigMapWidth * _coarseScale), (int)(_bigMapHeight * _coarseScale)),
                           0, 0, InterpolationFlags.Area);

                _coarseMatcher = new FastSqDiffMatcher(_bigMapCoarse,
                    new OpenCvSharp.Size(FastSqDiffMatcher.MinTemplateSide, FastSqDiffMatcher.MinTemplateSide));

                _logService.LogInfo($"[地图匹配] 初始化完毕 | 大地图 {_bigMapWidth}×{_bigMapHeight} | " +
                                    $"粗图 {_bigMapCoarse.Width}×{_bigMapCoarse.Height} | " +
                                    $"粗扫 {MiniMapMatchConfig.CoarseSizeCandidates.Length} 档 + " +
                                    $"细扫 {MiniMapMatchConfig.FineSizeFactors.Length} 档");
                _loaded = true;
            }
            catch (Exception ex)
            {
                _logService.LogError($"[地图匹配] 初始化异常: {ex.Message}");
                _loaded = true;   // 失败也结束加载态，避免每次匹配都空等
            }
        }

        // ════════════════════════ 主入口 ════════════════════════

        public Point? MatchMiniMapToBigMap(Mat fullScreenFrame, int centerX, int centerY, int radius)
        {
            var d = MatchDetail(fullScreenFrame, centerX, centerY, radius);
            return d.HasValue ? new Point((int)d.Value.Pos.X, (int)d.Value.Pos.Y) : (Point?)null;
        }

        public MatchOutcome? MatchDetail(Mat fullScreenFrame, int centerX, int centerY, int radius)
        {
            if (!_loaded) return null;   // 大地图后台加载中/失败：本次不匹配，调用方容忍 null
            if (_bigMapGray == null || _bigMapCoarse == null || _coarseMatcher == null) return null;
            if (fullScreenFrame == null || fullScreenFrame.Empty() || radius <= 0) return null;

            try
            {
                int x = centerX - radius;
                int y = centerY - radius;
                int size = radius * 2;
                if (x < 0 || y < 0 || x + size > fullScreenFrame.Width || y + size > fullScreenFrame.Height)
                {
                    _logService.LogDebug($"[地图匹配] 取值区越界");
                    return null;
                }

                using var roi = new Mat(fullScreenFrame, new Rect(x, y, size, size));
                using var roiGray = new Mat();
                Cv2.CvtColor(roi, roiGray, ColorConversionCodes.BGR2GRAY);

                // 预处理：统一到 220×220 + 掩码
                var (mini, mask) = Preprocess(roiGray);
                using (mini)
                using (mask)
                {
                    // 多尺度扫描
                    var (bestSize, bestScore, bestPos) = ScanScales(mini, mask);
                    if (bestSize == 0)
                    {
                        SaveDebug("多尺度扫描无结果", mini, mask, default, 0, 0);
                        return null;
                    }

                    // 精匹配：在最优尺度邻域内细化
                    var exact = RefineExact(mini, mask, bestSize, bestPos);
                    _prevPos = exact.pos;

                    SaveDebug($"size={bestSize} conf={exact.confidence:F3}", mini, mask, exact.pos, bestScore, exact.confidence);

                    _logService.LogInfo($"[地图匹配] ({exact.pos.X:F0},{exact.pos.Y:F0}) | " +
                                        $"尺度={bestSize}px 粗分={bestScore:F3} 精分={exact.confidence:F3}");

                    return new MatchOutcome(exact.pos, exact.confidence, false, bestSize, bestScore);
                }
            }
            catch (Exception ex)
            {
                _logService.LogError($"[地图匹配] 异常: {ex.Message}");
                return null;
            }
        }

        // ════════════════════════ 预处理 ════════════════════════

        private (Mat mini, Mat mask) Preprocess(Mat roiGray)
        {
            int S = MiniMapMatchConfig.OriginalSize;

            var mini = new Mat();
            try
            {
                Cv2.Resize(roiGray, mini, new OpenCvSharp.Size(S, S), 0, 0, InterpolationFlags.Area);
                using var clahe = Cv2.CreateCLAHE(clipLimit: 3.0, tileGridSize: new OpenCvSharp.Size(8, 8));
                clahe.Apply(mini, mini);
            }
            catch { mini.Dispose(); throw; }

            var mask = new Mat(S, S, MatType.CV_8UC1, Scalar.Black);
            int c = S / 2;
            int r = S / 2 - 1;

            Cv2.Circle(mask, new Point(c, c), r, Scalar.White, -1);

            int inset = Math.Max(2, (int)Math.Round(r * MiniMapMatchConfig.EdgeInsetRatio / 100.0));
            Cv2.Circle(mask, new Point(c, c), r - inset, Scalar.Black, inset);

            Cv2.Circle(mask, new Point(c, c),
                       Math.Max(8, MiniMapMatchConfig.ArrowMaskRadiusPx), Scalar.Black, -1);

            Cv2.Ellipse(mask, new Point(c, c), new OpenCvSharp.Size(r, r), 0,
                        -90 - MiniMapMatchConfig.SectorAngleSpan / 2,
                        -90 + MiniMapMatchConfig.SectorAngleSpan / 2,
                        Scalar.Black, -1);

            // 校验：有效像素占比
            double validRatio = (double)Cv2.CountNonZero(mask) / (S * S);
            if (validRatio < 0.25)
            {
                _logService.LogWarning($"[地图匹配] 掩码有效区过小 {validRatio:P0}，检查半径/箭头参数");
            }

            return (mini, mask);
        }

        // ════════════════════════ 多尺度扫描 ════════════════════════

        private (int bestSize, double bestScore, Point2f bestPos) ScanScales(Mat mini, Mat mask)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // ── 第一段：粗扫（少档、粗图）──
            var coarse = new List<(int size, double score, Point loc)>();
            foreach (var tplSize in MiniMapMatchConfig.CoarseSizeCandidates)
            {
                if (sw.ElapsedMilliseconds > MiniMapMatchConfig.MatchTimeoutMs / 2) break;
                var r = MatchAtSize(mini, mask, tplSize, _bigMapCoarse!, _coarseScale);
                if (r.HasValue) coarse.Add((tplSize, r.Value.score, r.Value.loc));
            }

            if (coarse.Count == 0) return (0, 0, default);
            coarse.Sort((a, b) => b.score.CompareTo(a.score));
            var bestCoarse = coarse[0];

            _logService.LogDebug("[地图匹配] 粗扫: " +
                string.Join(" | ", coarse.Take(4).Select(s => $"{s.size}px:{s.score:F3}")));

            // ── 第二段：在最优秀附近加密 ──
            var fine = new List<(int size, double score, Point loc)>();
            foreach (var f in MiniMapMatchConfig.FineSizeFactors)
            {
                if (sw.ElapsedMilliseconds > MiniMapMatchConfig.MatchTimeoutMs) break;
                int s = (int)Math.Round(bestCoarse.size * f);
                if (s < 20 || s == bestCoarse.size) continue;
                var r = MatchAtSize(mini, mask, s, _bigMapCoarse!, _coarseScale);
                if (r.HasValue) fine.Add((s, r.Value.score, r.Value.loc));
            }

            var all = new List<(int size, double score, Point loc)>(coarse);
            all.AddRange(fine);
            all.Sort((a, b) => b.score.CompareTo(a.score));

            var best = all[0];
            double second = all.Count > 1 ? all[1].score : 0;

            _logService.LogDebug("[地图匹配] 最终: " +
                string.Join(" | ", all.Take(4).Select(s => $"{s.size}px:{s.score:F3}")) +
                $"  耗时={sw.ElapsedMilliseconds}ms");

            if (best.score < MiniMapMatchConfig.MinConfidence)
            {
                _logService.LogDebug($"[地图匹配] 最优 {best.score:F3} < 阈值");
                return (0, 0, default);
            }
            if (second > 0 && best.score / Math.Max(second, 1e-6) < MiniMapMatchConfig.MinScoreRatio)
            {
                _logService.LogDebug($"[地图匹配] 分数比 {best.score / Math.Max(second, 1e-6):F2} 不足");
                return (0, 0, default);
            }

            var pos = new Point2f(
                (float)((best.loc.X + best.size * _coarseScale / 2) / _coarseScale),
                (float)((best.loc.Y + best.size * _coarseScale / 2) / _coarseScale));

            return (best.size, best.score, pos);
        }

        /// <summary>
        /// 在指定分辨率图上做一次模板匹配，返回 NCC 相关系数（-1~1，越大越相似）。
        ///
        /// 为什么不用 SqDiff + TemplateMatchNormalizer：
        ///   小地图被掩码挖掉 60% 像素后，SqDiff 的 worst 值被严重压缩，
        ///   导致任意尺度的置信度都接近 0.95（全平无峰值），无法判断真实尺度。
        ///   NCC 是尺度无关的相关系数，不受掩码比例影响。
        /// </summary>
        private (double score, Point loc)? MatchAtSize(Mat mini, Mat mask, int fullMapSize,
                                                       Mat targetMap, double targetScale)
        {
            int cs = (int)Math.Round(fullMapSize * targetScale);
            if (cs < 10 || cs >= targetMap.Width || cs >= targetMap.Height) return null;

            using var tpl = new Mat();
            using var msk = new Mat();
            Cv2.Resize(mini, tpl, new OpenCvSharp.Size(cs, cs), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(mask, msk, new OpenCvSharp.Size(cs, cs), 0, 0, InterpolationFlags.Nearest);

            try
            {
                // 模板去均值（仅在有效区），提升 NCC 稳定性
                using var tplF = new Mat();
                tpl.ConvertTo(tplF, MatType.CV_32F);

                using var result = new Mat();
                Cv2.MatchTemplate(targetMap, tplF, result, TemplateMatchModes.CCorrNormed, msk);

                Cv2.MinMaxLoc(result, out _, out var maxVal, out _, out var maxLoc);
                if (double.IsNaN(maxVal) || double.IsInfinity(maxVal)) return (0, default);

                // CCorrNormed 输出 0~1，直接作为相似度
                return (Math.Clamp(maxVal, 0, 1), maxLoc);
            }
            catch
            {
                return null;
            }
        }

        // ════════════════════════ 精匹配 ════════════════════════

        private (Point2f pos, double confidence) RefineExact(Mat mini, Mat mask, int tplSize, Point2f coarsePos)
        {
            int half = tplSize / 2 + MiniMapMatchConfig.ExactSearchRadius;
            int x0 = Math.Max(0, (int)coarsePos.X - half);
            int y0 = Math.Max(0, (int)coarsePos.Y - half);
            int x1 = Math.Min(_bigMapWidth, (int)coarsePos.X + half);
            int y1 = Math.Min(_bigMapHeight, (int)coarsePos.Y + half);

            if (x1 - x0 < tplSize || y1 - y0 < tplSize)
                return (coarsePos, 0.5);

            using var roi = new Mat(_bigMapGray!, new Rect(x0, y0, x1 - x0, y1 - y0));
            using var tpl = new Mat();
            using var msk = new Mat();
            Cv2.Resize(mini, tpl, new OpenCvSharp.Size(tplSize, tplSize), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(mask, msk, new OpenCvSharp.Size(tplSize, tplSize), 0, 0, InterpolationFlags.Nearest);

            // 同样改用 NCC：CCorrNormed 输出 0~1，越大越相似
            using var tplF = new Mat();
            tpl.ConvertTo(tplF, MatType.CV_32F);
            using var result = new Mat();
            Cv2.MatchTemplate(roi, tplF, result, TemplateMatchModes.CCorrNormed, msk);

            Cv2.MinMaxLoc(result, out _, out var maxVal, out _, out var maxLoc);
            double c = (double.IsNaN(maxVal) || double.IsInfinity(maxVal)) ? 0 : Math.Clamp(maxVal, 0, 1);

            return (new Point2f(x0 + maxLoc.X + tplSize / 2.0f, y0 + maxLoc.Y + tplSize / 2.0f), c);
        }

        // ════════════════════════ 采样 ════════════════════════

        public Mat? ExtractRegion(Mat fullScreenFrame, int x, int y, int width, int height, bool saveToFile)
        {
            if (fullScreenFrame == null || fullScreenFrame.Empty() || width <= 0 || height <= 0
                || x < 0 || y < 0 || x + width > fullScreenFrame.Width || y + height > fullScreenFrame.Height)
            {
                _logService.LogWarning($"[地图匹配] 小地图 ROI 参数非法或越界: ({x},{y}) {width}×{height}");
                return null;
            }

            try
            {
                using var roi = new Mat(fullScreenFrame, new Rect(x, y, width, height));
                var sample = roi.Clone();
                if (saveToFile) SaveMinimapSample(sample);
                return sample;
            }
            catch (Exception ex)
            {
                _logService.LogError($"[地图匹配] 裁取小地图 ROI 异常: {ex.Message}");
                return null;
            }
        }

        public Mat? ExtractMinimapSample(Mat fullScreenFrame, int centerX, int centerY, int radius, bool saveToFile)
        {
            if (fullScreenFrame == null || fullScreenFrame.Empty() || radius <= 0)
            {
                _logService.LogWarning($"[地图匹配] 取值参数非法");
                return null;
            }

            int x = centerX - radius, y = centerY - radius, size = radius * 2;
            if (x < 0 || y < 0 || x + size > fullScreenFrame.Width || y + size > fullScreenFrame.Height)
            {
                _logService.LogWarning($"[地图匹配] 取值区越界");
                return null;
            }

            return ExtractRegion(fullScreenFrame, x, y, size, size, saveToFile);
        }

        private void SaveMinimapSample(Mat sample)
        {
            try
            {
                Directory.CreateDirectory(_sampleDir);
                string file = Path.Combine(_sampleDir, $"minimap_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
                Cv2.ImWrite(file, sample);

                var files = new DirectoryInfo(_sampleDir).GetFiles("minimap_*.png")
                                                        .OrderBy(f => f.CreationTime).ToArray();
                for (int i = 0; i < files.Length - MaxSampleFiles; i++) files[i].Delete();
            }
            catch { }
        }

        // ════════════════════════ 调试 ════════════════════════

        private void SaveDebug(string tag, Mat mini, Mat mask, Point2f pos, double coarseScore, double exactScore)
        {
            try
            {
                Cv2.ImWrite(Path.Combine(_debugDir, "1_minimap.png"), mini);
                Cv2.ImWrite(Path.Combine(_debugDir, "2_mask.png"), mask);
                using (var masked = new Mat())
                {
                    Cv2.BitwiseAnd(mini, mini, masked, mask);
                    Cv2.ImWrite(Path.Combine(_debugDir, "3_masked.png"), masked);
                }

                if (_bigMapGray != null && pos.X > 0)
                {
                    double s = 900.0 / _bigMapWidth;
                    using var sm = new Mat();
                    Cv2.Resize(_bigMapGray, sm, new OpenCvSharp.Size(900, (int)(_bigMapHeight * s)), 0, 0, InterpolationFlags.Area);
                    using var color = new Mat();
                    Cv2.CvtColor(sm, color, ColorConversionCodes.GRAY2BGR);
                    Cv2.Circle(color, new Point((int)(pos.X * s), (int)(pos.Y * s)), 10, new Scalar(0, 0, 255), 2);
                    Cv2.PutText(color, $"{tag}", new Point(8, 22), HersheyFonts.HersheySimplex, 0.55, new Scalar(0, 255, 0), 1);
                    Cv2.ImWrite(Path.Combine(_debugDir, "4_result.png"), color);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _bigMapGray?.Dispose();
            _bigMapCoarse?.Dispose();
            _coarseMatcher?.Dispose();
        }
    }

    /// <summary>匹配结果。</summary>
    public readonly struct MatchOutcome
    {
        public readonly Point2f Pos;
        public readonly double Confidence;
        public readonly bool IsLocalMatch;
        public readonly int TemplateSize;
        public readonly double CoarseScore;

        public MatchOutcome(Point2f pos, double confidence, bool isLocal)
        {
            Pos = pos;
            Confidence = confidence;
            IsLocalMatch = isLocal;
            TemplateSize = 0;
            CoarseScore = 0;
        }

        public MatchOutcome(Point2f pos, double confidence, bool isLocal, int templateSize, double coarseScore)
        {
            Pos = pos;
            Confidence = confidence;
            IsLocalMatch = isLocal;
            TemplateSize = templateSize;
            CoarseScore = coarseScore;
        }
    }
}
