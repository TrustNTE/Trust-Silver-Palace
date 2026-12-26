using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.AutoStory
{
    /// <summary>
    /// 自动剧情（实时触发）：持续扫描截图引擎最新帧（1080P 标准帧），
    /// 在各自 ROI 内匹配剧情按钮模板，识别到即点击模板中心。
    ///
    /// 资源：Assets\Auto\AutoStory\*.bmp / *.png（每张模板一个独立文件，非图集）。
    /// 帧来源：AutomationService.GetLatestFrame()（主循环已归一化为 1920x1080，ROI 直接用 1080P 逻辑坐标）。
    /// 点击：统一走 IInputRouter.ClickLogical → 跟随启动页选择的键鼠驱动（通用点击 / 物理点击 / 后台点击），不写死。
    /// 日志：INFO = 点击了什么；DEBUG = 每张模板「找到了 / 没有找到」+ 匹配分数。
    /// </summary>
    public sealed class AutoStoryService : IDisposable
    {
        /// <summary>模板匹配阈值（与图集模板服务同一基准）。</summary>
        public const double MatchThreshold = 0.8;

        /// <summary>轮询间隔：未命中时约 10Hz 检查一次。</summary>
        private const int PollIntervalMs = 100;

        // ── 点击后的静默等待 ──
        // 只做纯粹的延时（与截图/取帧无关）：点下去之后给界面留出反应时间，
        // 避免转场期间按钮还没消失就被下一轮识别再次点中、看起来像连点好几次。
        private const int ClickCooldownMs = 800;

        /// <summary>
        /// 点击被安全守卫放弃后的重试间隔：此时并没有真正点下去，不能套用 500ms 成功冷却，
        /// 否则一次拦截就白等半秒、连续拦截体感延迟到 1~3 秒；隔 150ms 下一拍直接重试，
        /// 既让按钮响应更快，又不会在极短时间内疯狂重试刷日志。
        /// </summary>
        private const int ClickRetryDelayMs = 150;

        /// <summary>
        /// 同一按钮「找到了」DEBUG 日志的最小间隔：命中后每 500ms 就会点一次，逐次打印会刷屏；
        /// 限流后仍能偶尔看到匹配分数，真正的点击结果走 INFO 不受影响。
        /// </summary>
        private const int FoundLogMinIntervalMs = 2000;

        // ── 「没找到」DEBUG 限流 ──
        // 未命中时三个按钮每帧都打「没有找到（分数）」，10Hz×3 会刷出 ~20 行/秒：
        // 分数每帧小幅波动导致连发折叠（只叠完全相同行）失效，日志文件 96% 被 DEBUG 占满，
        // 日志窗口 2000 条显示缓冲也被 DEBUG 挤爆、INFO 被挤出。这里改为每按钮至少隔
        // MissLogMinIntervalMs 才打一条；从 3 秒放宽到 10 秒，避免空闲时仍以 1 行/秒持续刷屏。
        private const int MissLogMinIntervalMs = 10000;
        private readonly object _missLogLock = new();
        private readonly Dictionary<string, DateTime> _missLastLogUtc = new();
        private readonly Dictionary<string, DateTime> _foundLastLogUtc = new();
        private DateTime _noFrameLastLogUtc = DateTime.MinValue;

        private sealed record StoryButton(string Name, string FileName, Rect Roi, string InfoText)
        {
            /// <summary>模板灰度图；文件缺失或读取失败时为 null（跳过匹配）。</summary>
            public Mat? Template { get; set; }
        }

        private readonly AutomationService _automation;
        private readonly IInputRouter _router;
        private readonly ILogService _log;
        private readonly IGameTaskArbiter _arbiter;

        // 八个剧情按钮：ROI 为 1080P 逻辑坐标 (x, y, 宽, 高)，按顺序检查，命中一个即点击并进入冷却。
        private readonly List<StoryButton> _buttons = new()
        {
            new StoryButton("Btu__Skip",            "Btu__Skip.bmp",            new Rect(1800,  38,  70, 75), "点击跳过"),
            new StoryButton("Btu_SkipStory",        "Btu_SkipStory.png",        new Rect(1191, 808, 128, 76), "点击跳过剧情"),
            new StoryButton("Btu_EndObservation",   "Btu_EndObservation.png",   new Rect(1518, 966, 122, 43), "点击结束观察"),
            new StoryButton("Btu_Blank",            "Btu_Blank.bmp",            new Rect( 872, 985, 101, 36), "点击空白处继续"),
            new StoryButton("Btu_AlreadyObtained",  "Btu_AlreadyObtained.bmp",  new Rect( 896, 209, 121, 49), "已获得奖励点击继续"),
            new StoryButton("Image_AlreadyObtained","Image_AlreadyObtained.bmp",new Rect( 915, 404,  89, 52), "已获得特殊奖励"),
            new StoryButton("Image_Blank",          "Image_Blank.bmp",          new Rect( 881, 960,  80, 39), "点击空白继续"),
            new StoryButton("Image_EndObservation", "Image_EndObservation.bmp", new Rect(1675, 971, 109, 39), "结束观察"),
        };

        private readonly object _lifeLock = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public bool IsRunning => _cts is { IsCancellationRequested: false };

        public AutoStoryService(AutomationService automation, IInputRouter router, ILogService log, IGameTaskArbiter arbiter)
        {
            _automation = automation;
            _router = router;
            _log = log;
            _arbiter = arbiter;
            LoadTemplates();
        }

        private void LoadTemplates()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "Auto", "AutoStory");
            int ok = 0;
            foreach (var b in _buttons)
            {
                string path = Path.Combine(dir, b.FileName);
                if (!File.Exists(path))
                {
                    _log.LogError($"[自动剧情] 模板文件不存在：{path}");
                    continue;
                }
                var mat = Cv2.ImRead(path, ImreadModes.Grayscale);
                if (mat.Empty())
                {
                    mat.Dispose();
                    _log.LogError($"[自动剧情] 模板读取失败：{path}");
                    continue;
                }
                b.Template = mat;
                ok++;
            }
            _log.LogInfo($"[自动剧情] 模板加载完成：{ok}/{_buttons.Count}");
        }

        /// <summary>开启自动剧情监听（幂等）。截图引擎未启动时会在后台等待，引擎一起来就生效。</summary>
        public void Start()
        {
            lock (_lifeLock)
            {
                if (_cts is { IsCancellationRequested: false }) return;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _loopTask = Task.Run(() => LoopAsync(token));
            }
            _log.LogInfo(_automation.IsEngineRunning
                ? "[自动剧情] 已开启"
                : "[自动剧情] 已开启（启动截图引擎后生效）");
        }

        /// <summary>关闭自动剧情监听（幂等）。</summary>
        public void Stop()
        {
            bool wasRunning;
            lock (_lifeLock)
            {
                wasRunning = _cts != null;
                if (_cts != null)
                {
                    try { _cts.Cancel(); } catch { }
                    _cts.Dispose();
                    _cts = null;
                    _loopTask = null;
                }
            }
            if (wasRunning) _log.LogInfo("[自动剧情] 已关闭");
        }

        private async Task LoopAsync(CancellationToken token)
        {
            bool waitLogged = false;
            while (!token.IsCancellationRequested)
            {
                int delayMs = PollIntervalMs;
                try
                {
                    if (!_automation.IsEngineRunning || _automation.CurrentHwnd == IntPtr.Zero)
                    {
                        if (!waitLogged)
                        {
                            _log.LogDebug("[自动剧情] 等待截图引擎启动…");
                            waitLogged = true;
                        }
                        delayMs = 300;
                    }
                    else
                    {
                        waitLogged = false;
                        using var frame = _automation.GetLatestFrame();
                        if (frame == null || frame.Empty())
                        {
                            LogNoFrameLimited();
                            delayMs = 300;
                        }
                        else
                        {
                            // CheckAndClick 区分「成功点击」和「命中但被守卫放弃」：
                            // 只有成功才进入 500ms 成功冷却；被拦下说明按钮还在，下一拍立刻重试。
                            bool clicked = CheckAndClick(frame, out bool clickBlocked);
                            if (clicked) delayMs = ClickCooldownMs;
                            else if (clickBlocked) delayMs = ClickRetryDelayMs;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log.LogError($"[自动剧情] 循环异常：{ex.Message}");
                    delayMs = 500;
                }

                try { await Task.Delay(delayMs, token); }
                catch (OperationCanceledException) { break; }
            }
        }

        /// <summary>
        /// 一帧内按顺序检查全部按钮，命中第一个即点击模板中心。
        /// 返回值：true = 真正点下；false = 未命中或被守卫放弃（clickBlocked 区分两者）。
        /// </summary>
        private bool CheckAndClick(Mat frame, out bool clickBlocked)
        {
            clickBlocked = false;
            // 手动一键兑换或后台菜单 Lease 占用期间，剧情不抢点「继续 / 空白 / 已获得」类按钮
            if (!_arbiter.CanStoryClick) return false;

            foreach (var b in _buttons)
            {
                if (b.Template is not { } tpl) continue;

                if (!MatchOne(frame, b.Roi, tpl, out double score, out int cx, out int cy))
                {
                    LogMissLimited(b.Name, score);
                    continue;
                }

                LogFoundLimited(b.Name, score, cx, cy);

                // 截图引擎可能刚在取帧后停掉：发点击前再查一次，避免引擎已停仍补出最后一下点击
                if (!_automation.IsEngineRunning) return false;
                IntPtr hwnd = _automation.CurrentHwnd;
                if (hwnd == IntPtr.Zero) return false;

                // 发点击前再查一次控制权：若刚好被菜单许可抢占，不进成功冷却，150ms 后下一拍快速恢复
                if (!_arbiter.CanStoryClick)
                {
                    clickBlocked = true;
                    return false;
                }

                // 走统一输入路由：键鼠驱动跟随启动页的选择（通用点击 / 物理点击 / 后台点击）。
                // allowWhenUserBusy: true —— 自动剧情开启即表示已接管鼠标，玩家按着鼠标/修饰键时
                // 不再每次白等最多 800ms；只有真正被守卫放弃时 TryClickLogical 才返回 false。
                bool ok = _router.TryClickLogical(hwnd, cx, cy, out int px, out int py,
                    isLeft: true, allowWhenUserBusy: true);
                if (!ok)
                {
                    // 守卫已写过 WARN（已限流），这里不再重复写“点击跳过”，也不进成功冷却
                    clickBlocked = true;
                    return false;
                }

                _arbiter.ReportStoryClicked();
                _log.LogInfo($"[自动剧情] {b.InfoText} {_router.ClickTag(px, py)}");
                return true;
            }
            return false;
        }

        /// <summary>「找到了」DEBUG 限流：同一按钮至少隔 FoundLogMinIntervalMs 才打一条，避免命中连点时 DEBUG 刷屏。</summary>
        private void LogFoundLimited(string name, double score, int cx, int cy)
        {
            DateTime now = DateTime.UtcNow;
            lock (_missLogLock)
            {
                if (_foundLastLogUtc.TryGetValue(name, out var last) &&
                    (now - last).TotalMilliseconds < FoundLogMinIntervalMs)
                    return;
                _foundLastLogUtc[name] = now;
            }
            _log.LogDebug($"[自动剧情] {name} 找到了（{score:F2}）中心 ({cx},{cy})");
        }

        /// <summary>
        /// 记录一次「没找到」，带限流：同一按钮两次记录之间至少隔 MissLogMinIntervalMs。
        /// 分数每帧都在小幅波动，不限流会刷出 ~20 行/秒，把日志窗口缓冲和文件都淹掉；
        /// 限流后仍能看到分数趋势（每按钮每 3 秒一条），命中时的日志不受影响（走独立 INFO/Debug）。
        /// </summary>
        private void LogMissLimited(string name, double score)
        {
            DateTime now = DateTime.UtcNow;
            lock (_missLogLock)
            {
                if (_missLastLogUtc.TryGetValue(name, out var last) &&
                    (now - last).TotalMilliseconds < MissLogMinIntervalMs)
                    return;
                _missLastLogUtc[name] = now;
            }
            _log.LogDebug($"[自动剧情] {name} 没有找到（最高 {score:F2}）");
        }

        /// <summary>「暂无最新画面」同样限流：引擎刚启动、首帧未到时每 300ms 打一次，也会刷屏。</summary>
        private void LogNoFrameLimited()
        {
            DateTime now = DateTime.UtcNow;
            lock (_missLogLock)
            {
                if ((now - _noFrameLastLogUtc).TotalMilliseconds < MissLogMinIntervalMs) return;
                _noFrameLastLogUtc = now;
            }
            _log.LogDebug("[自动剧情] 暂无最新画面，没有找到");
        }

        /// <summary>在 ROI 内匹配单张模板。命中时返回模板中心（1080P 逻辑坐标）。</summary>
        private static bool MatchOne(Mat frame, Rect roi, Mat template, out double score, out int centerX, out int centerY)
        {
            score = -1;
            centerX = 0;
            centerY = 0;

            Rect actual = roi.Intersect(new Rect(0, 0, frame.Width, frame.Height));
            if (actual.Width < template.Width || actual.Height < template.Height) return false;

            using var roiMat = new Mat(frame, actual);
            using var grayRoi = new Mat();
            if (roiMat.Channels() > 1) Cv2.CvtColor(roiMat, grayRoi, ColorConversionCodes.BGR2GRAY);
            else roiMat.CopyTo(grayRoi);

            using var result = new Mat();
            Cv2.MatchTemplate(grayRoi, template, result, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(result, out _, out double maxVal, out _, out Point maxLoc);
            score = maxVal;
            if (maxVal < MatchThreshold) return false;

            centerX = actual.X + maxLoc.X + template.Width / 2;
            centerY = actual.Y + maxLoc.Y + template.Height / 2;
            return true;
        }

        public void Dispose()
        {
            Stop();
            foreach (var b in _buttons)
            {
                b.Template?.Dispose();
                b.Template = null;
            }
        }
    }
}