using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;
using TrustSP.Helpers.Imaging;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.AutoBattle
{
    /// <summary>
    /// 自动战斗识别层：加载 Assets\Auto\AutoBattle 下的模板并做 ROI 内灰度归一化相关匹配。
    /// 模板与 ROI 来自实时标注（均为 1080P 逻辑坐标）：
    /// · 进入战斗信号：Image_DungeonEnemy / Image_DungeonEnemy_TWO（同 ROI 34,248,38×44）、Text_DungeonEnemy（72,260,98×30）；
    /// · 战斗中提示：化解提示（ROI 941,681,42×47）Image_Resolve 或 btu_Resolve 任一命中 → 按鼠标右键；
    ///               btu_Shift「Shift」（ROI 922,679,84×47）→ 按 Shift。
    /// 日志：逐模板「找到了（分数）中心」/「没有找到（最高 分数）」走 DEBUG，由 ProbeLogThrottle 限流防刷屏。
    /// </summary>
    public sealed class AutoBattleVision : IDisposable
    {
        /// <summary>模板匹配阈值（与 AutoStory / AutoMail / 主界面同一基准）。</summary>
        public const double MatchThreshold = 0.8;

        /// <summary>提示去重闸门里「化解」提示的固定 key：Image_Resolve / btu_Resolve 两张模板共用一个 key，切换模板不会重复按键。</summary>
        public const string ResolvePromptKey = "Resolve";

        /// <summary>提示去重闸门里「Shift 闪避」提示的固定 key。</summary>
        public const string ShiftPromptKey = "btu_Shift";

        private const int FoundLogMinIntervalMs = 2000;
        private const int MissLogMinIntervalMs = 8000;

        private readonly ILogService _log;
        private readonly ProbeLogThrottle _probeLog = new();

        // 进入战斗信号：两张敌人图标共用 ROI 34,248,38×44，文字提示单独 ROI 72,260,98×30；任一命中即算进入战斗
        private readonly AutoBattleTarget[] _entryTargets =
        {
            new("Image_DungeonEnemy", "Image_DungeonEnemy.bmp", new Rect(34, 248, 38, 44)),
            new("Image_DungeonEnemy_TWO", "Image_DungeonEnemy_TWO.bmp", new Rect(34, 248, 38, 44)),
            new("Text_DungeonEnemy", "Text_DungeonEnemy.bmp", new Rect(72, 260, 98, 30)),
        };

        // 战斗中才识别的按键提示：化解提示同 ROI 941,681,42×47 两张模板（图标 / 按键帽），任一命中 → 按鼠标右键
        private readonly AutoBattleTarget[] _resolvePrompts =
        {
            new("Image_Resolve", "Image_Resolve.bmp", new Rect(941, 681, 42, 47)),
            new("btu_Resolve", "btu_Resolve.bmp", new Rect(941, 681, 42, 47)),
        };

        // btu_Shift「Shift」提示
        private readonly AutoBattleTarget _shiftPrompt = new("btu_Shift", "btu_Shift.bmp", new Rect(922, 679, 84, 47));

        public AutoBattleVision(ILogService log)
        {
            _log = log;
            LoadTemplates();
        }

        private IEnumerable<AutoBattleTarget> AllTargets()
        {
            foreach (var t in _entryTargets) yield return t;
            foreach (var t in _resolvePrompts) yield return t;
            yield return _shiftPrompt;
        }

        private void LoadTemplates()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Auto", "AutoBattle");
            int ok = 0;
            int total = 0;
            foreach (var t in AllTargets())
            {
                total++;
                string path = Path.Combine(dir, t.FileName);
                if (!File.Exists(path))
                {
                    _log.LogError($"[自动战斗] 模板文件不存在：{path}");
                    continue;
                }

                var mat = Cv2.ImRead(path, ImreadModes.Grayscale);
                if (mat.Empty())
                {
                    mat.Dispose();
                    _log.LogError($"[自动战斗] 模板读取失败：{path}");
                    continue;
                }

                t.Template = mat;
                ok++;
            }
            _log.LogInfo($"[自动战斗] 模板加载完成：{ok}/{total}");
        }

        /// <summary>进战信号探测：三张模板（各自 ROI）任一命中即返回 true，hit 为命中的那张。</summary>
        public bool TryProbeEntry(Mat frame, out AutoBattleProbe hit)
        {
            hit = default;
            foreach (var t in _entryTargets)
            {
                var p = ProbeWithLog(frame, t);
                if (!p.Matched) continue;
                hit = p;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 战斗中探测「化解」提示：Image_Resolve 与 btu_Resolve 任一命中即算命中，返回命中的那张；
        /// 两张都没命中时返回分数较高的一张（Matched=false）。
        /// </summary>
        public AutoBattleProbe ProbeResolve(Mat frame)
        {
            AutoBattleProbe best = default;
            foreach (var t in _resolvePrompts)
            {
                var p = ProbeWithLog(frame, t);
                if (p.Matched) return p;
                if (best.Name == null || p.Score > best.Score) best = p;
            }
            return best;
        }

        /// <summary>战斗中探测 btu_Shift「Shift」提示（未命中时 Matched=false）。</summary>
        public AutoBattleProbe ProbeShift(Mat frame) => ProbeWithLog(frame, _shiftPrompt);

        private AutoBattleProbe ProbeWithLog(Mat frame, AutoBattleTarget target)
        {
            var probe = Probe(frame, target);
            int minIntervalMs = probe.Matched ? FoundLogMinIntervalMs : MissLogMinIntervalMs;
            if (_probeLog.ShouldLog(target.Name, probe.Matched, minIntervalMs))
            {
                _log.LogDebug(probe.Matched
                    ? $"[自动战斗] {target.Name} 找到了（{probe.Score:F2}）中心 ({probe.CenterX},{probe.CenterY})"
                    : $"[自动战斗] {target.Name} 没有找到（最高 {FormatScore(probe.Score)}）");
            }
            return probe;
        }

        private static string FormatScore(double score) => score < 0 ? "—" : score.ToString("F2");

        /// <summary>在模板 ROI 内做灰度归一化相关匹配；命中返回模板中心（1080P 逻辑坐标）。</summary>
        private static AutoBattleProbe Probe(Mat frame, AutoBattleTarget target)
        {
            if (target.Template is not { } template)
                return new AutoBattleProbe(target.Name, false, -1, 0, 0);

            Rect actual = target.Roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
            if (actual.Width < template.Width || actual.Height < template.Height)
                return new AutoBattleProbe(target.Name, false, -1, 0, 0);

            using var roiMat = new Mat(frame, actual);
            using var grayRoi = new Mat();
            if (roiMat.Channels() > 1) Cv2.CvtColor(roiMat, grayRoi, ColorConversionCodes.BGR2GRAY);
            else roiMat.CopyTo(grayRoi);

            using var result = new Mat();
            Cv2.MatchTemplate(grayRoi, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out Point maxLoc);
            if (maxVal < MatchThreshold)
                return new AutoBattleProbe(target.Name, false, maxVal, 0, 0);

            int cx = actual.X + maxLoc.X + template.Width / 2;
            int cy = actual.Y + maxLoc.Y + template.Height / 2;
            return new AutoBattleProbe(target.Name, true, maxVal, cx, cy);
        }

        public void Dispose()
        {
            foreach (var t in AllTargets())
            {
                t.Template?.Dispose();
                t.Template = null;
            }
        }
    }
}