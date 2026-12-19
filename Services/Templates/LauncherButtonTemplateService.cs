using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using TrustSP.Helpers;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services
{
    /// <summary>
    /// 白银之城 UI 模板（Assets\Launcher）。
    /// 一个 png/bmp = 一张模板，文件名（去扩展名）即键名：
    ///   update_btn   = 自动更新（启动器按钮显示“更新游戏”）
    ///   start_btn    = 进入游戏（启动器按钮显示“开始游戏”）
    ///   CLICKTOSTART = 游戏窗口里的 “CLICK TO START” 提示（1920x1080 坐标）
    /// 启动器两个按钮共用同一个搜索 ROI，见 <see cref="DefaultRoi"/>。
    /// 注意：本服务不做归一化，调用方需自行按帧宽缩放 ROI 后传入。
    /// </summary>
    public sealed class LauncherButtonTemplateService : IDisposable
    {
        public const double MatchThreshold = 0.8;

        /// <summary>启动器底部主按钮的默认搜索区域（1280x720 客户区坐标），两个状态共用。</summary>
        public static readonly Rect DefaultRoi = new(1081, 568, 113, 44);

        public const string UpdateKey = "update_btn";
        public const string StartKey = "start_btn";

        /// <summary>游戏窗口（UE5）里的 "CLICK TO START" 提示，模板名即文件名。</summary>
        public const string ClickToStartKey = "CLICKTOSTART";

        /// <summary>游戏窗口按 1920x1080 设计，调用方按实际客户区宽度缩放。</summary>
        public const float GameDesignWidth = 1920f;

        /// <summary>"CLICK TO START" 的搜索区域（1920x1080 客户区坐标，734,726 起，449x59）。</summary>
        public static readonly Rect ClickToStartRoi = new(734, 726, 449, 59);

        /// <summary>首屏标题 Logo（Siver_Palace.bmp），出现即说明游戏进到标题界面。</summary>
        public const string SplashKey = "Siver_Palace";

        /// <summary>「正在加载编译器」提示文字（CompilerLoading.bmp）：出现时先等它消失，再做瞬时置顶抓帧。</summary>
        public const string CompilerLoadingKey = "CompilerLoading";

        /// <summary>Logo 的搜索区域（1920x1080 客户区坐标，730,418 起，452x156）。</summary>
        public static readonly Rect SplashRoi = new(730, 418, 452, 156);

        /// <summary>「更新已完成，请重新启动游戏」弹窗里的确认按钮。</summary>
        public const string ConfirmKey = "Confirm_btn";

        /// <summary>确认按钮的搜索区域（1920x1080 客户区坐标，929,683 起，76x55）。</summary>
        public static readonly Rect ConfirmRoi = new(929, 683, 76, 55);
        /// <summary>游戏内 UID 标识（Uid.bmp）：识别到说明已经进入游戏。</summary>
        public const string UidBadgeKey = "Uid";

        /// <summary>Uid.bmp 的搜索区域（1920x1080 客户区坐标，28,1036 起，66x40）。</summary>
        public static readonly Rect UidBadgeRoi = new(28, 1036, 66, 40);

        /// <summary>游戏内左上角主界面按钮（H_btu.bmp）：识别到也说明已经进入游戏。</summary>
        public const string HomeBtnKey = "H_btu";

        /// <summary>H_btu.bmp 的搜索区域（1920x1080 客户区坐标，253,13 起，61x76）。</summary>
        public static readonly Rect HomeBtnRoi = new(253, 13, 61, 76);
        private readonly Dictionary<string, Mat> _templates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ILogService _log;

        public LauncherButtonTemplateService(ILogService log)
        {
            _log = log;
            Load();
        }

        public bool Has(string key) => _templates.ContainsKey(key);

        public int Count => _templates.Count;

        /// <summary>
        /// 在 roi 内匹配指定模板，命中返回全帧绝对矩形（尺寸为模板尺寸），未命中返回 null。
        /// </summary>
        public Rect? Match(Mat fullFrame, Rect roi, string key, double threshold = MatchThreshold)
        {
            if (fullFrame == null || fullFrame.Empty()) return null;
            if (!_templates.TryGetValue(key, out var template) || template.Empty()) return null;

            // 统一走项目封装的 OpenCV 找图（ImageMatcher：灰度 + CCoeffNormed + 取最高分）
            return ImageMatcher.Match(fullFrame, template, roi, 1.0, threshold, out var rect) ? rect : null;
        }

        /// <summary>
        /// 全帧缩略匹配，不依赖 ROI：整帧缩到 targetWidth 宽再找，命中后按比例换算回原帧坐标。
        /// 适合位置不确定或多分辨率下的提示文字（如 CLICK TO START）。
        /// score 返回最高分，便于日志调参。
        /// </summary>
        public Rect? MatchWholeFrameScaled(Mat fullFrame, string key, double designWidth, double threshold, out double score, int targetWidth = 640)
        {
            score = -1;
            if (fullFrame == null || fullFrame.Empty()) return null;
            if (!_templates.TryGetValue(key, out var template) || template.Empty()) return null;

            double sr = Math.Min(1.0, targetWidth / (double)fullFrame.Width);
            if (sr <= 0) return null;

            int sw = Math.Max(1, (int)Math.Round(fullFrame.Width * sr));
            int sh = Math.Max(1, (int)Math.Round(fullFrame.Height * sr));

            // 模板是"设计分辨率"下的尺寸：先按当前帧宽度换算，再跟着缩略
            double tplScale = (fullFrame.Width / designWidth) * sr;
            int tw = (int)Math.Round(template.Width * tplScale);
            int th = (int)Math.Round(template.Height * tplScale);
            if (tw < 8 || th < 3 || tw >= sw || th >= sh) return null;

            Mat? graySrc = null;
            try
            {
                Mat src = fullFrame;
                if (fullFrame.Channels() > 1)
                {
                    graySrc = new Mat();
                    Cv2.CvtColor(fullFrame, graySrc, ColorConversionCodes.BGR2GRAY);
                    src = graySrc;
                }

                using var small = new Mat();
                Cv2.Resize(src, small, new OpenCvSharp.Size(sw, sh), 0, 0, InterpolationFlags.Area);
                using var tplSmall = new Mat();
                Cv2.Resize(template, tplSmall, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
                using var result = new Mat();
                Cv2.MatchTemplate(small, tplSmall, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out Point maxLoc);
                score = maxVal;
                if (maxVal < threshold) return null;

                return new Rect(
                    (int)Math.Round(maxLoc.X / sr),
                    (int)Math.Round(maxLoc.Y / sr),
                    (int)Math.Round(tw / sr),
                    (int)Math.Round(th / sr));
            }
            catch
            {
                return null;
            }
            finally
            {
                graySrc?.Dispose();
            }
        }

        /// <summary>诊断用：匹配但不判定阈值，返回最高分（无模板返回 -1）。</summary>
        public double Score(Mat fullFrame, Rect roi, string key)
        {
            if (fullFrame == null || fullFrame.Empty()) return -1;
            if (!_templates.TryGetValue(key, out var template) || template.Empty()) return -1;

            Rect actual = roi.Intersect(new Rect(0, 0, fullFrame.Width, fullFrame.Height));
            if (actual.Width <= 0 || actual.Height <= 0) return -2;
            if (template.Width > actual.Width || template.Height > actual.Height) return -3;

            using var roiMat = new Mat(fullFrame, actual);
            Mat search = roiMat;
            Mat? gray = null;
            try
            {
                if (roiMat.Channels() > 1)
                {
                    gray = new Mat();
                    Cv2.CvtColor(roiMat, gray, ColorConversionCodes.BGR2GRAY);
                    search = gray;
                }
                using var result = new Mat();
                Cv2.MatchTemplate(search, template, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out _);
                return maxVal;
            }
            finally
            {
                gray?.Dispose();
            }
        }

        private void Load()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Launcher");
            if (!Directory.Exists(dir))
            {
                _log.LogError($"[启动器模板] 找不到模板目录: {dir}");
                return;
            }

            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var files = Directory.GetFiles(dir, "*.png")
                .Concat(Directory.GetFiles(dir, "*.bmp"))
                .Where(f => !Path.GetFileName(f).StartsWith("_"))   // 下划线开头视为临时文件，不加载
                .OrderBy(f => f, StringComparer.Ordinal);
            foreach (var file in files)
            {
                string key = Path.GetFileNameWithoutExtension(file);
                var mat = Cv2.ImRead(file, ImreadModes.Grayscale);
                if (mat.Empty())
                {
                    mat.Dispose();
                    _log.LogWarning($"[启动器模板] 读取失败: {Path.GetFileName(file)}");
                    continue;
                }
                if (_templates.ContainsKey(key)) _templates[key].Dispose();
                _templates[key] = mat;
                hashes[key] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            }

            _log.LogInfo($"[启动器模板] 加载完成：{_templates.Count} 张 → " +
                         string.Join("、", _templates.Select(kv => $"{kv.Key}({kv.Value.Width}x{kv.Value.Height})")));

            if (!_templates.ContainsKey(UpdateKey))
                _log.LogWarning($"[启动器模板] 缺少 {UpdateKey}.png，启动器将无法自动点击更新。");
            if (!_templates.ContainsKey(StartKey))
                _log.LogWarning($"[启动器模板] 缺少 {StartKey}.png，启动器将无法自动点击开始游戏。");
            if (!_templates.ContainsKey(ConfirmKey))
                _log.LogWarning($"[启动器模板] 缺少 {ConfirmKey}.png，更新完成确认框将无法自动点击。");
            if (!_templates.ContainsKey(ClickToStartKey))
                _log.LogWarning($"[启动器模板] 缺少 {ClickToStartKey}.bmp，游戏 CLICK TO START 无法自动点击。");

            // 占位图自检：两张图完全相同时无法区分"更新/开始"两态，只能按"更新优先"处理。
            if (hashes.TryGetValue(UpdateKey, out var hu) && hashes.TryGetValue(StartKey, out var hs) && hu == hs)
                _log.LogWarning($"[启动器模板] {UpdateKey}.png 与 {StartKey}.png 内容完全相同（占位图），" +
                                "当前无法区分更新/开始两态，将按“更新优先”处理；换成各自的真实截图后自动生效。");
        }

        public void Dispose()
        {
            foreach (var m in _templates.Values) m.Dispose();
            _templates.Clear();
        }
    }
}