using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using Size = OpenCvSharp.Size; // 避免与 System.Drawing.Size 二义

namespace TrustSP.Helpers.MiniMap
{
    /// <summary>
    /// 小地图箭头朝向匹配器（纯算法、无业务依赖）。
    /// 原理：白银之城解包资产 Assets\SilverMaps\img_map_arrow.png → alpha 裁掉透明留白得到有效字形 →
    /// 等比缩放到配置尺寸（字形长边）→ 居中放到对角线画布旋转 → 再按 alpha 裁掉旋转后的空白边 →
    /// 带遮罩 TM_SQDIFF 匹配。
    /// 匹配得分归一化：conf = 1 - sqdiff / (遮罩像素数 × 3 × 255²)，取值 [0,1]。
    /// 角度约定：0°=小地图正上，顺时针为正。本类只输出"模板顺时针旋转角"，
    /// 资产基准偏移与阈值校验由调用方（服务层）完成。
    /// 线程说明：内部加锁，可被实时循环与按钮并发调用。
    /// </summary>
    public sealed class ArrowHeadingMatcher : IDisposable
    {
        private const string AssetRelativePath = "Assets\\SilverMaps\\img_map_arrow.png";
        private const byte AlphaContentThreshold = 64;
        private readonly object _lock = new();
        private readonly Dictionary<int, RotatedTemplate> _cache = new();
        private Mat? _baseColor;     // BGR，已裁掉透明留白，字形居中于对角线画布
        private Mat? _baseMask;      // 8U，与 _baseColor 同尺寸
        private int _templateSizePx; // 当前缓存对应的配置尺寸，变化时整体重建

        private sealed class RotatedTemplate
        {
            public Mat Color = null!; // 已裁到有效字形外接框
            public Mat Mask = null!;
            public int MaskPixels;
        }

        /// <summary>原始匹配结果（未含资产基准偏移，未做阈值/中心校验）。</summary>
        public readonly record struct RawMatch(int RotationDeg, double Confidence, Point ArrowCenter, Rect ArrowBounds);

        private bool EnsureBase(int templateSizePx)
        {
            if (_baseColor != null && _templateSizePx == templateSizePx) return true;

            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, AssetRelativePath);
            if (!File.Exists(path)) return false;
            using var raw = Cv2.ImRead(path, ImreadModes.Unchanged);
            if (raw.Empty()) return false;

            // 拆颜色与遮罩：优先 alpha 通道；无 alpha 时用非黑像素兜底
            Mat color;
            Mat mask;
            if (raw.Channels() == 4)
            {
                color = new Mat();
                Cv2.CvtColor(raw, color, ColorConversionCodes.BGRA2BGR);
                var ch = Cv2.Split(raw);
                try { mask = ch[3].Clone(); }
                finally { foreach (var m in ch) m.Dispose(); }
            }
            else
            {
                color = new Mat();
                if (raw.Channels() == 1) Cv2.CvtColor(raw, color, ColorConversionCodes.GRAY2BGR);
                else color = raw.Clone();
                mask = new Mat();
                Cv2.CvtColor(color, mask, ColorConversionCodes.BGR2GRAY);
                Cv2.Threshold(mask, mask, 10, 255, ThresholdTypes.Binary);
            }

            try
            {
                // 资产四周有大片透明留白（128×128 里有效字形只有 58×78）：
                // 不裁掉留白直接按 32px 缩放，字形只剩约 20px，实机 40px 的箭头对不上，
                // 角度置信度几乎拉不开。这里先按有效 alpha 裁到字形外接框再缩放。
                using (var binary = new Mat())
                {
                    Cv2.Threshold(mask, binary, AlphaContentThreshold, 255, ThresholdTypes.Binary);
                    using var nz = new Mat();
                    Cv2.FindNonZero(binary, nz);
                    if (nz.Empty()) return false;
                    var content = Cv2.BoundingRect(nz);
                    using var croppedColor = new Mat(color, content);
                    using var croppedMask = new Mat(mask, content);
                    color.Dispose();
                    mask.Dispose();
                    color = croppedColor.Clone();
                    mask = croppedMask.Clone();
                }

                // 等比缩放到配置尺寸（有效字形长边对齐）
                var scale = (double)templateSizePx / Math.Max(1, Math.Max(color.Width, color.Height));
                var tw = Math.Max(1, (int)Math.Round(color.Width * scale));
                var th = Math.Max(1, (int)Math.Round(color.Height * scale));
                using var rColor = color.Resize(new Size(tw, th), 0, 0, InterpolationFlags.Area);
                using var rMask = mask.Resize(new Size(tw, th), 0, 0, InterpolationFlags.Area);
                Cv2.Threshold(rMask, rMask, AlphaContentThreshold, 255, ThresholdTypes.Binary);

                // 居中放到对角线画布：任意角度旋转都不裁角，且箭头中心恒为画布中心
                var canvas = Math.Max((int)Math.Ceiling(Math.Sqrt((double)tw * tw + th * th)), Math.Max(tw, th));
                var newColor = new Mat(canvas, canvas, MatType.CV_8UC3, Scalar.All(0));
                var newMask = new Mat(canvas, canvas, MatType.CV_8UC1, Scalar.All(0));
                var roi = new Rect((canvas - tw) / 2, (canvas - th) / 2, tw, th);
                using (var cRoi = new Mat(newColor, roi)) rColor.CopyTo(cRoi);
                using (var mRoi = new Mat(newMask, roi)) rMask.CopyTo(mRoi);

                // 替换缓存（旧模板全部释放）
                lock (_lock)
                {
                    foreach (var t in _cache.Values) { t.Color.Dispose(); t.Mask.Dispose(); }
                    _cache.Clear();
                    _baseColor?.Dispose();
                    _baseMask?.Dispose();
                    _baseColor = newColor;
                    _baseMask = newMask;
                    _templateSizePx = templateSizePx;
                }
            }
            finally
            {
                color.Dispose();
                mask.Dispose();
            }
            return true;
        }

        private RotatedTemplate GetOrCreate(int deg)
        {
            deg = ((deg % 360) + 360) % 360;
            lock (_lock)
            {
                if (_cache.TryGetValue(deg, out var cached)) return cached;
                // OpenCV 正角为逆时针（屏幕方向），顺时针旋转 deg° 需取 -deg
                var canvasSize = _baseColor!.Width;
                var center = new Point2f(canvasSize / 2f, canvasSize / 2f);
                using var m = Cv2.GetRotationMatrix2D(center, -deg, 1.0);
                var size = new Size(canvasSize, canvasSize);
                var color = new Mat();
                Cv2.WarpAffine(_baseColor, color, m, size, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
                var mask = new Mat();
                Cv2.WarpAffine(_baseMask!, mask, m, size, InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
                Cv2.Threshold(mask, mask, AlphaContentThreshold, 255, ThresholdTypes.Binary);

                // 按 alpha 裁到旋转后的字形外接框：去掉透明边，模板尺寸才是真实字形大小，
                // 外接框中心也正好是箭头中心（中心校验不再被画布留白带偏）。
                var maskPixels = Cv2.CountNonZero(mask);
                if (maskPixels > 0)
                {
                    using var nz = new Mat();
                    Cv2.FindNonZero(mask, nz);
                    var bounds = Cv2.BoundingRect(nz);
                    using var croppedColor = new Mat(color, bounds);
                    using var croppedMask = new Mat(mask, bounds);
                    var trimmedColor = croppedColor.Clone();
                    var trimmedMask = croppedMask.Clone();
                    color.Dispose();
                    mask.Dispose();
                    color = trimmedColor;
                    mask = trimmedMask;
                }
                var t = new RotatedTemplate { Color = color, Mask = mask, MaskPixels = maskPixels };
                _cache[deg] = t;
                return t;
            }
        }

        /// <summary>
        /// 对小地图箭头 ROI 裁剪图做旋转模板匹配。
        /// 返回 null 表示失败，failReason 给出原因（资产缺失 / 图小于模板 / 全角度无有效模板）。
        /// </summary>
        public RawMatch? Match(Mat minimap, int coarseStepDeg, int fineStepDeg, int templateSizePx, out string? failReason)
        {
            failReason = null;
            if (!EnsureBase(Math.Max(8, templateSizePx)))
            {
                failReason = $"箭头资产缺失或无法解码: {AssetRelativePath}";
                return null;
            }
            using var img = NormalizeToBgr(minimap);
            if (img.Width < 8 || img.Height < 8)
            {
                failReason = $"箭头 ROI 尺寸({img.Width}x{img.Height})过小";
                return null;
            }

            var bestDeg = -1;
            var bestConf = double.MinValue;
            var bestLoc = new Point();
            // 粗匹配：0~360 按 coarseStepDeg 扫一圈
            foreach (var deg in Angles(0, 360 - Math.Max(1, coarseStepDeg), Math.Max(1, coarseStepDeg)))
            {
                if (!TryMatchOne(img, GetOrCreate(deg), out var conf, out var loc)) continue;
                if (conf > bestConf) { bestConf = conf; bestDeg = deg; bestLoc = loc; }
            }
            if (bestDeg < 0)
            {
                failReason = $"没有可放入箭头 ROI({img.Width}x{img.Height}) 的旋转模板（ArrowTemplateSizePx={templateSizePx} 过大）";
                return null;
            }
            // 细匹配：最优角 ±粗步长 内按 fineStepDeg 精化
            foreach (var deg in Angles(bestDeg - Math.Max(1, coarseStepDeg), bestDeg + Math.Max(1, coarseStepDeg), Math.Max(1, fineStepDeg)))
            {
                if (!TryMatchOne(img, GetOrCreate(deg), out var conf, out var loc)) continue;
                if (conf > bestConf) { bestConf = conf; bestDeg = deg; bestLoc = loc; }
            }

            var bt = GetOrCreate(bestDeg);
            var arrowCenter = new Point(bestLoc.X + bt.Color.Width / 2, bestLoc.Y + bt.Color.Height / 2);
            var bounds = new Rect(bestLoc.X, bestLoc.Y, bt.Color.Width, bt.Color.Height);
            return new RawMatch(bestDeg, bestConf, arrowCenter, bounds);
        }

        private static bool TryMatchOne(Mat img, RotatedTemplate t, out double conf, out Point loc)
        {
            conf = 0;
            loc = default;
            if (t.MaskPixels <= 0 || t.Color.Width > img.Width || t.Color.Height > img.Height) return false;
            using var result = new Mat();
            // 带遮罩模板匹配：本版本重载顺序为 (image, templ, result, method, mask)
            Cv2.MatchTemplate(img, t.Color, result, TemplateMatchModes.SqDiff, t.Mask);
            Cv2.MinMaxLoc(result, out var minVal, out _, out var minLoc, out _);
            var denom = Math.Max(1, t.MaskPixels) * 3.0 * 255 * 255;
            conf = 1.0 - Math.Clamp(minVal / denom, 0.0, 1.0);
            loc = minLoc;
            return true;
        }

        private static Mat NormalizeToBgr(Mat src)
        {
            if (src.Channels() == 3) return src.Clone();
            var dst = new Mat();
            if (src.Channels() == 4) Cv2.CvtColor(src, dst, ColorConversionCodes.BGRA2BGR);
            else Cv2.CvtColor(src, dst, ColorConversionCodes.GRAY2BGR);
            return dst;
        }

        private static IEnumerable<int> Angles(int from, int to, int step)
        {
            for (var a = from; a <= to; a += step) yield return a;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                foreach (var t in _cache.Values) { t.Color.Dispose(); t.Mask.Dispose(); }
                _cache.Clear();
                _baseColor?.Dispose();
                _baseMask?.Dispose();
                _baseColor = null;
                _baseMask = null;
            }
        }
    }
}