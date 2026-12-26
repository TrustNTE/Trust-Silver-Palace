using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.MainUi
{
    /// <summary>
    /// 主界面模板识别器（Assets\Auto\MainUi，每张模板一个独立文件，非图集）：
    /// · 主界面证明模板：Enter_Image / Tab_Image / H_Image / Uid_Image / Alt_Image / J_Image，任意命中 ≥2 个 = 主界面；
    /// · 返回/关闭类动作模板按笔记优先级排列：Home_btu 优先于 X_btu，Esc_btu 优先于 X_btu；
    ///   带 _btu 的模板点击图片中心，Esc_Image 按 ESC 键。
    /// 只做识别、不做任何输入；对外统一走 <see cref="IMainUiService"/> / <see cref="MainUiService"/>。
    /// </summary>
    public sealed class MainUiDetector : IDisposable
    {
        /// <summary>模板匹配阈值（与 AutoStory / 图集模板服务同一基准）。</summary>
        public const double MatchThreshold = 0.8;

        /// <summary>证明在主界面需要命中的锚点模板数量（笔记.txt：任意找到 2 个模板证明在主页）。</summary>
        public const int RequiredAnchorHits = 2;

        private sealed record AnchorDef(string Name, string FileName, Rect Roi)
        {
            public Mat? Template { get; set; }
        }

        // 1080P 逻辑坐标 (x, y, 宽, 高)，来自 Assets\Auto\MainUi\笔记.txt（x1,y1,x2,y2 换算为 Rect）
        private static readonly (string Name, string FileName, Rect Roi)[] AnchorDefs =
        {
            ("Enter_Image", "Enter_Image.bmp", new Rect(92, 1005, 78, 52)),
            ("Tab_Image",   "Tab_Image.bmp",   new Rect(1815, 1015, 66, 41)),
            ("H_Image",     "H_Image.bmp",     new Rect(259, 18, 61, 69)),
            ("Uid_Image",   "Uid_Image.bmp",   new Rect(34, 1035, 53, 41)),
            ("Alt_Image",   "Alt_Image.bmp",   new Rect(1804, 88, 72, 37)),
            ("J_Image",     "J_Image.bmp",     new Rect(74, 175, 38, 43)),
        };

        // 返回主界面动作模板：数组顺序 = 执行优先级。
        // 笔记.txt 的优先规则：Home_btu 与 X_btu 同时存在时优先 Home_btu；Esc_btu 与 X_btu 同时存在时优先 Esc_btu。
        // 退出战斗类（ExitBattle / ConfirmExitBattle / Yes_btu）放最后并单独标 Category：
        // 后台巡查类调用可传 IncludeBattleExit=false，避免替玩家退出副本。
        private static readonly MainUiActionTemplate[] ActionDefs =
        {
            new("AlreadyObtained_btu",  "AlreadyObtained_btu.bmp",  new Rect(901,   215, 117, 49), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "点击继续"),
            new("Home_btu",             "Home_btu.bmp",             new Rect(1740,   29,  68, 60), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "点击返回主页面"),
            new("Esc_btu",              "Esc_btu.bmp",              new Rect(1686, 1009,  67, 46), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "按Esc关闭页面"),
            new("ClickBlank_btu",       "ClickBlank_btu.bmp",       new Rect(862,   971, 111, 52), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "点击返回"),
            new("X_btu@1818,24",        "X_btu.bmp",                new Rect(1818,   24,  59, 72), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "点击关闭页面"),
            new("X_btu@1415,256",       "X_btu.bmp",                new Rect(1415,  256,  64, 68), MainUiActionKind.ClickCenter, MainUiActionCategory.Return,     "点击关闭页面"),
            new("Esc_Image",            "Esc_Image.bmp",            new Rect(41,     74,  59, 37), MainUiActionKind.PressEsc,    MainUiActionCategory.Return,     "按Esc退出页面"),
            new("ConfirmExitBattle_btu","ConfirmExitBattle_btu.png",new Rect(1082,  623,  98, 35), MainUiActionKind.ClickCenter, MainUiActionCategory.BattleExit, "点击确认退出战斗"),
            new("Yes_btu",              "Yes_btu.png",              new Rect(1101,  618,  74, 43), MainUiActionKind.ClickCenter, MainUiActionCategory.BattleExit, "点击确定"),
            new("ExitBattle_btu",       "ExitBattle_btu.bmp",       new Rect(140,   958, 102, 52), MainUiActionKind.ClickCenter, MainUiActionCategory.BattleExit, "点击退出战斗"),
        };

        private readonly ILogService _log;
        private readonly List<AnchorDef> _anchors = new();
        private readonly List<(MainUiActionTemplate Def, Mat? Template)> _actions = new();

        public int AnchorCount => _anchors.Count;
        public int ActionCount => _actions.Count;

        public MainUiDetector(ILogService log)
        {
            _log = log;
            LoadTemplates();
        }

        private void LoadTemplates()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Auto", "MainUi");
            var cache = new Dictionary<string, Mat?>(StringComparer.OrdinalIgnoreCase);

            // X_btu.bmp 在两个 ROI 复用同一张模板，按文件名缓存避免重复读盘与重复释放
            Mat? Load(string fileName)
            {
                if (cache.TryGetValue(fileName, out var cached)) return cached;

                string path = Path.Combine(dir, fileName);
                Mat? mat = null;
                if (!File.Exists(path))
                {
                    _log.LogError($"[主界面] 模板文件不存在：{path}");
                }
                else
                {
                    var read = Cv2.ImRead(path, ImreadModes.Grayscale);
                    if (read.Empty())
                    {
                        read.Dispose();
                        _log.LogError($"[主界面] 模板读取失败：{path}");
                    }
                    else
                    {
                        mat = read;
                    }
                }
                cache[fileName] = mat;
                return mat;
            }

            int okAnchors = 0;
            foreach (var d in AnchorDefs)
            {
                var def = new AnchorDef(d.Name, d.FileName, d.Roi) { Template = Load(d.FileName) };
                if (def.Template != null) okAnchors++;
                _anchors.Add(def);
            }

            int okActions = 0;
            foreach (var def in ActionDefs)
            {
                var tpl = Load(def.FileName);
                if (tpl != null) okActions++;
                _actions.Add((def, tpl));
            }

            _log.LogInfo($"[主界面] 模板加载完成：证明模板 {okAnchors}/{AnchorDefs.Length}，动作模板 {okActions}/{ActionDefs.Length}");
        }

        /// <summary>一帧全量探测：6 个主界面证明模板 + 10 个返回/关闭动作模板（X_btu 两个 ROI 各算一项）。</summary>
        public MainUiSnapshot Scan(Mat frame)
        {
            var anchors = new List<UiTemplateProbe>(_anchors.Count);
            foreach (var a in _anchors)
                anchors.Add(Probe(frame, a.Name, a.Roi, a.Template));

            var actions = new List<MainUiActionProbe>(_actions.Count);
            foreach (var (def, template) in _actions)
            {
                var probe = Probe(frame, def.Name, def.Roi, template);
                actions.Add(new MainUiActionProbe(def, probe.Matched, probe.Score, probe.CenterX, probe.CenterY));
            }

            return new MainUiSnapshot
            {
                Anchors = anchors,
                Actions = actions,
            };
        }

        private static UiTemplateProbe Probe(Mat frame, string name, Rect roi, Mat? template)
        {
            if (template == null) return new UiTemplateProbe(name, false, -1, 0, 0);

            Rect actual = roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
            if (actual.Width < template.Width || actual.Height < template.Height)
                return new UiTemplateProbe(name, false, -1, 0, 0);

            using var roiMat = new Mat(frame, actual);
            using var grayRoi = new Mat();
            if (roiMat.Channels() > 1) Cv2.CvtColor(roiMat, grayRoi, ColorConversionCodes.BGR2GRAY);
            else roiMat.CopyTo(grayRoi);

            using var result = new Mat();
            Cv2.MatchTemplate(grayRoi, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out Point maxLoc);
            if (maxVal < MatchThreshold)
                return new UiTemplateProbe(name, false, maxVal, 0, 0);

            int cx = actual.X + maxLoc.X + template.Width / 2;
            int cy = actual.Y + maxLoc.Y + template.Height / 2;
            return new UiTemplateProbe(name, true, maxVal, cx, cy);
        }

        public void Dispose()
        {
            // X_btu.bmp 同一个 Mat 被两个动作引用，用 HashSet 保证只释放一次
            var disposed = new HashSet<Mat>();
            foreach (var a in _anchors)
                if (a.Template != null && disposed.Add(a.Template)) a.Template.Dispose();
            foreach (var (_, tpl) in _actions)
                if (tpl != null && disposed.Add(tpl)) tpl.Dispose();

            _anchors.Clear();
            _actions.Clear();
        }
    }
}