using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.AutoRedeemCode
{
    /// <summary>一张图集中模板在指定 ROI 内的最佳匹配结果。</summary>
    public sealed record RedemptionTemplateMatch(
        string Name,
        double Score,
        int CenterX,
        int CenterY,
        bool IsMatch);

    /// <summary>
    /// Assets\Auto\AutoRedemptionCode 图集的唯一访问入口。
    /// 灰度模板只加载一次；匹配仅在传入 ROI 内进行，中心坐标返回 1080P 逻辑像素。
    /// </summary>
    public sealed class RedemptionTemplateService
    {
        private const string ResourceDirectory = @"Assets\Auto\AutoRedemptionCode";
        private static readonly string[] TemplateNames =
        {
            "btu_Settings_1.bmp", "btu_Settings.bmp",
            "btu_SettingsAccount1.png", "btu_SettingsAccount2.png", "btu_SettingsAccount3.png",
            "btu_Goto.png", "Image_RedeemCode.png", "btu_EnterRedeemCode.png",
            "btu_Confirm.png", "btu_Confirm_Yes.png", "Image_RedeemSuccess.png",
            "Image_Invalid.png", "Image_DuplicateRedemption.png", "Image_NotEligible.png", "btu_Cancel.png"
        };

        private readonly ILogService _log;
        private readonly Dictionary<string, Mat> _templates = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _loadLock = new();
        private bool _loaded;

        public RedemptionTemplateService(ILogService log)
        {
            _log = log;
        }

        public void EnsureLoaded()
        {
            if (_loaded) return;
            lock (_loadLock)
            {
                if (_loaded) return;
                foreach (string name in TemplateNames)
                {
                    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ResourceDirectory, name);
                    if (!File.Exists(path))
                    {
                        _log.LogError($"[自动兑换码] 模板缺失：{name}");
                        continue;
                    }

                    using Mat source = Cv2.ImRead(path, ImreadModes.Color);
                    if (source.Empty())
                    {
                        _log.LogError($"[自动兑换码] 模板无法读取：{name}");
                        continue;
                    }
                    Mat gray = new();
                    Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
                    _templates[name] = gray;
                }
                _loaded = true;
                _log.LogDebug($"[自动兑换码] 图集加载完成 {_templates.Count}/{TemplateNames.Length}");
            }
        }

        public RedemptionTemplateMatch FindBest(Mat frame, Rect roi, double threshold, params string[] names)
        {
            EnsureLoaded();
            RedemptionTemplateMatch best = new(names.FirstOrDefault() ?? string.Empty, 0, 0, 0, false);
            foreach (string name in names)
            {
                if (!_templates.TryGetValue(name, out Mat? template)) continue;
                var match = MatchOne(frame, template, name, roi, threshold);
                if (match.Score > best.Score) best = match;
            }
            return best;
        }

        private static RedemptionTemplateMatch MatchOne(Mat frame, Mat template, string name, Rect roi, double threshold)
        {
            Rect safe = roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
            if (safe.Width <= template.Width || safe.Height <= template.Height)
                return new RedemptionTemplateMatch(name, 0, 0, 0, false);

            using Mat sourceGray = new();
            if (frame.Channels() == 1) frame.CopyTo(sourceGray);
            else Cv2.CvtColor(frame, sourceGray, ColorConversionCodes.BGR2GRAY);
            using Mat sourceRoi = new(sourceGray, safe);
            using Mat result = new();
            Cv2.MatchTemplate(sourceRoi, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double maxValue, out _, out Point maxLocation);

            int centerX = safe.X + maxLocation.X + template.Width / 2;
            int centerY = safe.Y + maxLocation.Y + template.Height / 2;
            return new RedemptionTemplateMatch(name, maxValue, centerX, centerY, maxValue >= threshold);
        }
    }
}
