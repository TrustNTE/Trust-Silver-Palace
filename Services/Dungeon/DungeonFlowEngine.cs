using OpenCvSharp;
using System;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Helpers;
using TrustSP.Models.Dungeon;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;
using TrustSP.Services.MainUi;

namespace TrustSP.Services.Dungeon
{
    /// <summary>
    /// 副本进本共用引擎（数据驱动）。所有副本 Flow 只负责给出 <see cref="DungeonRoute"/>，
    /// 逐步识别 / 点击 / 校验 / 滚动 / 传送全部在这里统一执行。
    /// <para>
    /// 输入跟随引擎：点击与按键一律走 <see cref="IInputRouter"/>（CurrentDrive，
    /// 即界面选的物理/通用/后台点击），不自作主张写死物理。
    /// <para>
    /// ★ 列表滑动是例外，固定走物理鼠标，与界面选的物理/通用/后台无关：
    /// 游戏列表控件只认真实鼠标消息，通用(UE 注入)/后台(窗口消息)都驱动不了滑动，
    /// 实测切到这两种引擎时点击正常、唯独滑动失效。故滚轮 <see cref="Win32Input.MouseWheel"/>
    /// 与拖拽 <see cref="Win32Input.MouseDrag"/> 一律用 SendInput 真鼠标事件。
    /// 物理鼠标要求游戏窗口在前台，前台闸门在非物理驱动下不拦，因此滑动前额外
    /// 主动把游戏窗口切回前台（<see cref="EnsureForegroundForPhysicalScroll"/>）。
    /// </para>
    /// </para>
    /// </summary>
    public sealed class DungeonFlowEngine
    {
        private const int VkF1 = 0x70;
        private const int PollMs = 150;
        private const int StepTimeoutMs = 15000;
        private const int AfterF1DelayMs = 1200;
        private const int AfterClickMs = 700;
        private const double Threshold = 0.82;

        // 段级重放（这里只留 1 次回退：失败一轮再归一重放一轮）
        private const int MaxReplayAttempts = 2;

        // 段入口校验：按完 F1 后最多等 4×400ms 确认探索指南出现
        private const int GuideAnchorTries = 4;
        private const int GuideAnchorDelayMs = 400;

        // 滚动参数：贵腐巢母所在列表吃滚轮
        private const int ScrollDelta = -360;      // 单次滚动量（负值=向下）
        private const int ScrollIntervalMs = 900;  // 相邻两次滚动间隔

        // 拖拽参数：异象追猎的海囚/囿巢鸟/斑蝶所在列表不吃滚轮，只能按住左键往上拖
        private const int DragDy = -240;           // 单次拖拽垂直位移（负=往上拖，把下方项拖进视野）
        private const int DragSteps = 10;          // 分几步拖，越像真人越容易被列表识别为拖拽
        private const int DragStepDelayMs = 25;    // 每步间隔
        private const int DragIntervalMs = 700;    // 相邻两次拖拽间隔
        private const int DragJumpGuardPx = 120;   // 拖拽中光标相邻两步突跳超过此值 = 玩家甩鼠标，作废本次
        private const int MaxDragAborts = 3;       // 连续作废上限，超过则本步放弃（交上层重放），避免玩家一直占用时死循环

        // 光标偏离列表锚点超过此距离（物理像素）即判定"鼠标被玩家抢走"。
        // 系统抖动远小于该值，玩家手动抓取通常是几百上千像素的位移。
        private const int MouseGrabTolerancePx = 40;

        private readonly AutomationService _automation;
        private readonly IInputRouter _router;
        private readonly ILogService _log;
        private readonly NteAutoDungeonTemplateService _templates;
        private readonly IMainUiService _mainUi;
        private readonly IConfigService _config;
        private readonly GameForegroundGate _gate;

        public DungeonFlowEngine(
            AutomationService automation,
            IInputRouter router,
            ILogService log,
            NteAutoDungeonTemplateService templates,
            IMainUiService mainUi,
            IConfigService config,
            GameForegroundGate gate)
        {
            _automation = automation;
            _router = router;
            _log = log;
            _templates = templates;
            _mainUi = mainUi;
            _config = config;
            _gate = gate;
        }

        public async Task<bool> RunAsync(DungeonRoute route, CancellationToken token)
        {
            var hwnd = _automation.CurrentHwnd;
            if (hwnd == IntPtr.Zero)
            {
                _log.LogError($"[{route.Tag}] 无法启动：请先开启截图器（启动页）");
                return false;
            }

            string drive = _router.CurrentDrive.ToConfigString();

            // 模板预检：缺任何一张直接报清楚，别让用户干等超时
            foreach (var step in route.Steps)
            {
                if (!_templates.HasTemplate(step.Group))
                {
                    _log.LogError($"[{route.Tag}] 图集缺少模板 {step.Group}（检查 Assets\\Nte_AutoDungeon 的 png/json）");
                    return false;
                }
            }

            for (int attempt = 1; attempt <= MaxReplayAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                // 前台闸门：玩家抢走焦点时原地等，任务不停止、进度不丢
                await _gate.WaitAsync(token);

                // ① 状态归一：只认三个可信落点（主界面 / 探索指南已开 / 已在副本内），其余一律先自救
                var anchor = ResolveAnchor(route);
                _log.LogDebug($"[{route.Tag}] 第 {attempt}/{MaxReplayAttempts} 轮 · 落点={anchor}");

                if (anchor == DungeonAnchor.InDomain)
                {
                    // 已在副本内就不再走"回主界面"流程，否则 ESC 只会打开秘境菜单
                    _log.LogInfo($"[{route.Tag}] 已在副本内（剩余敌人可见），无需进本，直接结束。");
                    return true;
                }

                if (anchor == DungeonAnchor.Unknown)
                {
                    _log.LogDebug($"[{route.Tag}] 落点未知，先返回主界面");
                    var ensure = await _mainUi.EnsureMainUiAsync(token);
                    _log.LogDebug($"[{route.Tag}] 返回主界面结果={ensure.Outcome}（{ensure.Trail}）");
                    if (!ensure.Success)
                    {
                        _log.LogWarning($"[{route.Tag}] 未能回到主界面（{ensure.Outcome}），本次进本放弃。");
                        return false;
                    }
                    anchor = ResolveAnchor(route);
                }

                // ② 到达段入口：主界面按 F1；指南已开绝不能重按（F1 是开关，再按会关掉）
                if (anchor == DungeonAnchor.MainUi)
                {
                    _log.LogInfo($"[{route.Tag}][{drive}] 按 F1 打开探索指南");
                    _router.KeyPress(hwnd, VkF1);
                    await Task.Delay(AfterF1DelayMs, token);
                }
                else if (anchor == DungeonAnchor.GuideOpen)
                {
                    _log.LogInfo($"[{route.Tag}][{drive}] 探索指南已打开，跳过 F1，直接重放步骤");
                }

                // 段入口校验：确认不了就不打步骤，免得在错误界面上乱点
                if (!await WaitForGuideAsync(route, token))
                {
                    _log.LogWarning($"[{route.Tag}] 未确认探索指南，第 {attempt}/{MaxReplayAttempts} 轮不执行步骤，准备下一轮");
                    continue;
                }

                // ③ 段内重放：步骤都幂等（Verify 只记日志，列表/前往/传送重复点无副作用），一律从第 0 步走
                if (await ReplayStepsAsync(route, hwnd, drive, token))
                {
                    _log.LogInfo($"[{route.Tag}][{drive}] ✅ 已完成进本流程：{route.Name}");
                    return true;
                }

                _log.LogWarning($"[{route.Tag}] 第 {attempt}/{MaxReplayAttempts} 轮重放未完成，准备下一轮");
            }

            _log.LogError($"[{route.Tag}] 连续 {MaxReplayAttempts} 轮未能进本，放弃。");
            return false;
        }

        /// <summary>
        /// 段内重放：从第 0 步走到最后一步。返回 false 表示某步超时，由外层决定重放还是放弃。
        /// 不做步骤级续跑——状态在游戏里，内存里的步骤号一重启就失配。
        /// </summary>
        private async Task<bool> ReplayStepsAsync(DungeonRoute route, IntPtr hwnd, string drive, CancellationToken token)
        {
            foreach (var step in route.Steps)
            {
                var probe = await WaitForTemplateAsync(step, hwnd, drive, token);
                if (probe == null || !probe.Matched)
                {
                    // 超时汇总：把最后看到的最佳分数带出来，并做一次全屏扫描定位真实位置
                    string diag = probe == null
                        ? "无画面帧（截图器未出帧？）"
                        : $"ROI 内最佳分={probe.Score:F3}/阈值{probe.Threshold:F2} 位置({probe.BestLoc.X},{probe.BestLoc.Y})";
                    _log.LogWarning($"[{route.Tag}][{drive}] 步骤「{step.LogText}」等待 {StepTimeoutMs / 1000}s 未识别到 {step.Group}，已中止｜{diag}");
                    ScanWholeScreenForDiagnosis(step, drive);
                    return false;
                }
                var hit = probe.Hit;

                var hitRect = hit.Value;
                switch (step.Action)
                {
                    case StepAction.Verify:
                        // 认证页 / 探索指南：只证明"找到了 XX 页面"，不点击，避免乱点或走丢
                        _log.LogInfo($"[{route.Tag}][{drive}] 找到了 {step.LogText} [定位({hitRect.X},{hitRect.Y})]");
                        break;

                    case StepAction.Teleport:
                    case StepAction.Click:
                    default:
                        // 发送前再一次过闸门：确保按键/点击落在游戏窗口上，而不是玩家正在用的程序
                        await _gate.WaitAsync(token);
                        var (cx, cy) = ClickCenter(hitRect);
                        var (px, py) = _router.ClickLogical(hwnd, cx, cy);
                        string act = step.Action == StepAction.Teleport ? "传送" : "点击";
                        _log.LogInfo($"[{route.Tag}][{drive}] {step.LogText} [{act} · 逻辑({cx},{cy})→客户区({px},{py})]");
                        await Task.Delay(AfterClickMs, token);
                        break;
                }
            }

            return true;
        }

        /// <summary>
        /// 落点探测：主界面 / 已在副本内 / 探索指南已开 / 未知。
        /// 顺序有讲究：副本内必须先于"未知"，否则 Unknown 兜底会按 ESC 把玩家退出副本。
        /// </summary>
        private DungeonAnchor ResolveAnchor(DungeonRoute route)
        {
            using var frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty())
            {
                _log.LogDebug($"[{route.Tag}] 落点探测：无画面帧");
                return DungeonAnchor.Unknown;
            }

            var snap = _mainUi.Scan(frame);
            if (snap.IsMainUi) return DungeonAnchor.MainUi;

            // 剩余敌人是副本 HUD，命中即认为已进本（模板若不在自动副本图集里则自动跳过该判据）
            const string enemyGroup = "Nte_RemainingEnemyCount";
            var enemyRoi = new Rect(71, 255, 153, 78);
            if (_templates.HasTemplate(enemyGroup) &&
                _templates.MatchAny(frame, enemyRoi, enemyGroup, Threshold) != null)
                return DungeonAnchor.InDomain;

            var guide = DungeonSteps.ExplorationGuide;
            if (_templates.HasTemplate(guide.Group) &&
                _templates.MatchAny(frame, guide.Roi, guide.Group, Threshold) != null)
                return DungeonAnchor.GuideOpen;

            _log.LogDebug($"[{route.Tag}] 落点探测：主界面证明模板 {snap.AnchorHitCount}/{snap.Anchors.Count}（{snap.HitAnchorText}），无匹配落点");
            return DungeonAnchor.Unknown;
        }

        /// <summary>段入口校验：轮询确认探索指南在画面上（F1 动画/加载有延迟）。</summary>
        private async Task<bool> WaitForGuideAsync(DungeonRoute route, CancellationToken token,
            int tries = GuideAnchorTries, int delayMs = GuideAnchorDelayMs)
        {
            for (int i = 0; i < tries; i++)
            {
                if (ResolveAnchor(route) == DungeonAnchor.GuideOpen) return true;
                await Task.Delay(delayMs, token);
            }
            return false;
        }

        /// <summary>落点：只认几个可信界面，其余都是 Unknown。</summary>
        private enum DungeonAnchor { Unknown, MainUi, GuideOpen, InDomain }

        /// <summary>
        /// 等待模板命中；需要滚动的步骤会在等待期间周期性向下滚动列表。
        /// 每帧结果写入 DEBUG 通道（需开开发者模式），超时由调用方做全屏诊断。
        /// </summary>
        private async Task<MatchProbe?> WaitForTemplateAsync(DungeonStep step, IntPtr hwnd, string drive, CancellationToken token)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(StepTimeoutMs);
            var nextScrollAt = DateTime.UtcNow.AddMilliseconds(600); // 先给一帧时间匹配当前画面
            var nextProbeLogAt = DateTime.MinValue;   // DEBUG 日志节流：每 600ms 一条，避免刷屏
            int scrollCount = 0;                       // 本步骤已触发的滚动次数（DEBUG 用）
            bool cursorPrepared = false;              // 光标是否已移到列表区（只在首次滚动前做一次）
            Win32Input.POINT scrollAnchor = default;  // 列表锚点（屏幕坐标）：用来判断鼠标是否被玩家抢走
            bool grabActive = false;                  // 当前是否处于"玩家占用鼠标"事件内（同一次占用只提示一条日志）
            int dragAborts = 0;                       // 连续作废次数：拖拽中途玩家抢鼠标，本次不算、重来
            MatchProbe last = new(null, -9, default, 0, Threshold);

            while (DateTime.UtcNow < deadline)
            {
                token.ThrowIfCancellationRequested();

                // 前台闸门：失焦时原地等待，等待时长不计入步骤超时（否则玩家看两眼回来就超时了）
                if (!_gate.IsForeground)
                {
                    var pausedAt = DateTime.UtcNow;
                    await _gate.WaitAsync(token);
                    deadline = deadline.Add(DateTime.UtcNow - pausedAt);
                }

                using (var frame = _automation.GetLatestFrame())
                {
                    if (frame != null && !frame.Empty())
                    {
                        var probe = _templates.MatchWithScore(frame, step.Roi, step.Group, Threshold);
                        last = probe;
                        if (probe.Matched) return probe;

                        // 找图过程全部输出到 DEBUG：步骤/模板/ROI/最佳分/位置/阈值
                        // 开发者模式开才会显示（日志窗口右上角虫子图标）
                        if (DateTime.UtcNow >= nextProbeLogAt)
                        {
                            _log.LogDebug($"[{step.LogText}] 找图 {step.Group} ROI({step.Roi.X},{step.Roi.Y},{step.Roi.Width},{step.Roi.Height}) " +
                                          $"最佳分={probe.Score:F3}/阈值{Threshold:F2} @({probe.BestLoc.X},{probe.BestLoc.Y}) 模板×{probe.TemplatesCompared} 未命中");
                            nextProbeLogAt = DateTime.UtcNow.AddMilliseconds(600);
                        }
                    }
                }

                // 列表下方目标：周期滚动/拖拽，边滚边匹配
                if (step.Scroll != ScrollDirection.None && DateTime.UtcNow >= nextScrollAt)
                {
                    bool isDrag = step.Scroll == ScrollDirection.DragDown;   // 拖拽列表（不吃滚轮的列表）

                    // ★ 滑动固定物理鼠标：先把游戏窗口切到前台（通用/后台驱动下闸门不保证前台），
                    // 否则真鼠标事件会打到前台的其它窗口，滑动无效。
                    EnsureForegroundForPhysicalScroll(hwnd, drive, step.LogText);

                    // 首次滚动前把物理光标移到列表区，否则 SendInput 滚轮作用于光标所在的其它窗口（如 WorkBuddy）
                    if (!cursorPrepared)
                    {
                        scrollAnchor = PrepareCursorForScroll(hwnd, step, drive);
                        cursorPrepared = true;
                    }

                    // ★ 鼠标被玩家抢走的让位处理：
                    // 光标若偏离列表锚点，说明玩家手动接管了鼠标（在玩别的/看别的窗口）。
                    // 此时不注入任何输入、也不强行把光标抢回来（会跟玩家打架），
                    // 而是静默等待配置秒数；到时再把光标移回锚点继续滚动。
                    Win32Input.GetCursorPos(out var curNow);
                    int dx = curNow.X - scrollAnchor.X;
                    int dy = curNow.Y - scrollAnchor.Y;
                    if (dx * dx + dy * dy > MouseGrabTolerancePx * MouseGrabTolerancePx)
                    {
                        int waitSec = (int)Math.Round(_config.Load().Dungeon.MouseGrabWaitSeconds);
                        if (!grabActive)
                        {
                            _log.LogInfo($"[{step.LogText}][鼠标让位] 检测到玩家接管鼠标：" +
                                         $"当前({curNow.X},{curNow.Y}) 偏离列表锚点({scrollAnchor.X},{scrollAnchor.Y}) " +
                                         $"({Math.Sqrt(dx * dx + dy * dy):F0}px)，静默等待 {waitSec}s 后继续（期间不注入任何输入）");
                            grabActive = true;
                        }

                        // 静默等待：不是死等 N 秒，而是"等玩家停手"——光标连续 800ms 不动就立刻接手；
                        // 玩家一直在动就一直让，最长到配置秒数（token 可取消，用户点停止立即退出）。
                        if (waitSec > 0)
                            await WaitPlayerIdleAsync(waitSec, step.LogText, token);

                        // 等满（或配置为 0）后把光标移回列表锚点，继续滚动。
                        // 玩家若在这期间自己把光标放回列表附近，SetCursorPos 落到同一处，无副作用。
                        Win32Input.SetCursorPos(scrollAnchor.X, scrollAnchor.Y);
                        grabActive = false;
                        _log.LogInfo($"[{step.LogText}][鼠标让位] 等待 {waitSec}s 结束，光标已移回列表锚点，继续滚动");

                        nextScrollAt = DateTime.UtcNow;   // 让位结束后立刻滚动一次，不浪费一个 ScrollInterval
                    }
                    else if (grabActive)
                    {
                        // 光标已回到锚点、没有触发让位：说明玩家已归还鼠标，清除占用标记
                        grabActive = false;
                    }

                    // 滚动全过程写入 DEBUG：光标位置 / 滚动量 / 滚动前最佳分
                    // 开发者模式开才显示（日志窗口右上角虫子图标）
                    Win32Input.GetCursorPos(out var curBefore);
                    string how = isDrag ? $"拖拽 dy={DragDy}×{DragSteps}步" : $"滚轮 delta={ScrollDelta}";
                    _log.LogDebug($"[{step.LogText}] 触发向下{(isDrag ? "拖拽" : "滚动")} #{++scrollCount}: {how} " +
                                  $"光标屏幕({curBefore.X},{curBefore.Y}) 操作前最佳分={last.Score:F3}@{last.BestLoc.X},{last.BestLoc.Y}");

                    if (isDrag)
                    {
                        // ★ 带守卫拖拽：每步检查窗口前台 + 光标突跳。
                        // 玩家在拖拽途中抢走鼠标 → 本次作废（守卫已松开左键），不算一次有效滚动。
                        bool dragOk = Win32Input.MouseDragGuarded(
                            DragDy, hwnd, DragJumpGuardPx, out var abortReason, DragSteps, DragStepDelayMs);

                        if (!dragOk)
                        {
                            dragAborts++;
                            // 光标被玩家带走了，先归位到锚点（不注入点击，只移光标）
                            Win32Input.SetCursorPos(scrollAnchor.X, scrollAnchor.Y);

                            if (dragAborts >= MaxDragAborts)
                            {
                                // 玩家持续占用：别死循环，本步放弃、交给上层重放策略
                                _log.LogWarning($"[{step.LogText}][鼠标让位] 拖拽连续 {dragAborts} 次被玩家打断（本次：{abortReason}），" +
                                                $"本步放弃，交上层重放");
                                return last;
                            }

                            int waitSec = (int)Math.Round(_config.Load().Dungeon.MouseGrabWaitSeconds);
                            _log.LogInfo($"[{step.LogText}][鼠标让位] 拖拽中途玩家接管鼠标（{abortReason}），" +
                                         $"本次作废，静默等待 {waitSec}s 后重新拖动（{dragAborts}/{MaxDragAborts}）");
                            grabActive = false;

                            // 静默等待玩家松手：光标静止 800ms 就接手，不再死等满 N 秒
                            var waitStart = DateTime.UtcNow;
                            if (waitSec > 0)
                                await WaitPlayerIdleAsync(waitSec, step.LogText, token);
                            deadline = deadline.Add(DateTime.UtcNow - waitStart);

                            // 等待期间玩家可能切走/再回来，重新确保前台 + 光标归位，然后立刻重拖
                            EnsureForegroundForPhysicalScroll(hwnd, drive, step.LogText);
                            Win32Input.SetCursorPos(scrollAnchor.X, scrollAnchor.Y);
                            nextScrollAt = DateTime.UtcNow;   // 立即重试，不等 DragIntervalMs
                            continue;                         // 本轮作废，不推进 scrollCount / 时间戳
                        }

                        // 拖拽完整完成：清零连续作废计数，把光标放回锚点让下一轮位移判断准确
                        dragAborts = 0;
                        Win32Input.SetCursorPos(scrollAnchor.X, scrollAnchor.Y);
                    }
                    else
                    {
                        Win32Input.MouseWheel(ScrollDelta);
                    }
                    nextScrollAt = DateTime.UtcNow.AddMilliseconds(isDrag ? DragIntervalMs : ScrollIntervalMs);

                    // 操作后再读一次光标位置，确认 SendInput 是否被系统接受/是否被其它窗口吞掉
                    Win32Input.GetCursorPos(out var curAfter);
                    _log.LogDebug($"[{step.LogText}] {(isDrag ? "拖拽" : "滚动")} #{scrollCount} 已发出 光标({curAfter.X},{curAfter.Y})");
                }

                await Task.Delay(PollMs, token);
            }
            return last;
        }

        /// <summary>
        /// ★ 列表滑动固定走物理鼠标（滚轮/拖拽都是 SendInput 真鼠标事件），
        /// 而物理鼠标只作用于前台窗口。前台闸门 <see cref="GameForegroundGate"/> 只在
        /// "物理点击"驱动下要求前台；若界面选的是通用/后台，闸门放行，此时游戏一旦失焦，
        /// 滑动就会打到前台的其它窗口（症状：点击正常、唯独滑动无效，分数纹丝不动）。
        /// 因此每次滑动前主动把游戏窗口切回前台（已在前台则零副作用），
        /// 复用 GameSupervisorService.ForcePhysicalClick 已验证的 Alt+SetForegroundWindow+FakeForeground 套路。
        /// </summary>
        private void EnsureForegroundForPhysicalScroll(IntPtr hwnd, string drive, string stepLog)
        {
            if (hwnd == IntPtr.Zero) return;
            if (NativeMethods.GetForegroundWindow() == hwnd) return;   // 已在前台：不动、不刷日志

            NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
            Win32Input.KeyDown(KeyCode.Alt);
            NativeMethods.SetForegroundWindow(hwnd);
            Win32Input.KeyUp(KeyCode.Alt);
            Win32Input.FakeForeground(hwnd);
            Thread.Sleep(120);

            bool nowFront = NativeMethods.GetForegroundWindow() == hwnd;
            _log.LogDebug($"[{stepLog}][{drive}][物理滑动] 游戏失焦，已尝试切回前台 " +
                          $"hwnd=0x{hwnd.ToInt64():X} 结果={(nowFront ? "成功" : "仍失败")}");
        }

        /// <summary>
        /// 让位等待：等"玩家停手"而不是死等固定秒数。
        /// [为什么] 玩家抢走鼠标后，3s 定长等待两头不讨好——玩家 1s 就松手，白等 2s；
        ///         玩家还在用，3s 一到就强行把光标拉回锚点继续拖，等于跟他抢鼠标。
        /// [判据] 200ms 轮询光标：连续 800ms 位置不变 = 玩家停手，立刻接手；一直在动就继续让，最长 maxSec 秒。
        /// [不阻塞] 全程 await；token 取消即时退出。
        /// </summary>
        /// <returns>true=玩家已停手（可接手）；false=等满上限（按原逻辑强行接手）。</returns>
        private async Task<bool> WaitPlayerIdleAsync(int maxSec, string tag, CancellationToken token)
        {
            if (maxSec <= 0) return true;

            const int pollMs = 200;
            const long idleMs = 800;

            long start = Environment.TickCount64;
            long limit = (long)maxSec * 1000;
            long nextLog = 5000;

            Win32Input.GetCursorPos(out var last);
            long stillSince = start;

            while (Environment.TickCount64 - start < limit)
            {
                await Task.Delay(pollMs, token);

                Win32Input.GetCursorPos(out var now);
                if (now.X != last.X || now.Y != last.Y)
                {
                    last = now;
                    stillSince = Environment.TickCount64;
                }
                else if (Environment.TickCount64 - stillSince >= idleMs)
                {
                    _log.LogDebug($"[{tag}][鼠标让位] 玩家已停手 {idleMs}ms，提前接手（未等满 {maxSec}s）");
                    return true;
                }

                long elapsed = Environment.TickCount64 - start;
                if (elapsed >= nextLog)
                {
                    nextLog += 5000;
                    _log.LogDebug($"[{tag}][鼠标让位] 玩家仍在使用鼠标，继续静默让位（{elapsed / 1000}s / 上限 {maxSec}s）");
                }
            }

            return false;
        }

        /// <summary>
        /// 滚动目标步骤开始前把物理光标移到列表 ROI 的屏幕中心。
        /// 滚轮 SendInput 作用于光标所在窗口；通用点击走 UE 注入不移动物理光标，
        /// 光标若停在 WorkBuddy/其它窗口，滚轮就滚不到游戏列表（症状：分数十几秒纹丝不动）。
        /// </summary>
        private Win32Input.POINT PrepareCursorForScroll(IntPtr hwnd, DungeonStep step, string drive)
        {
            var cx = step.Roi.X + step.Roi.Width / 2;
            var cy = step.Roi.Y + step.Roi.Height / 2;
            var pt = new Win32Input.POINT { X = cx, Y = cy };
            Win32Input.ClientToScreen(hwnd, ref pt);

            Win32Input.GetCursorPos(out var before);
            Win32Input.SetCursorPos(pt.X, pt.Y);
            Win32Input.GetCursorPos(out var after);

            _log.LogDebug($"[{step.LogText}][{drive}] 准备滚动：列表ROI中心 逻辑({cx},{cy})→屏幕({pt.X},{pt.Y}) " +
                          $"光标({before.X},{before.Y})→({after.X},{after.Y}) hwnd=0x{hwnd.ToInt64():X}");
            return pt;   // 返回屏幕锚点，供后续判断鼠标是否被抢走
        }

        /// <summary>
        /// 步骤超时后全屏扫描一次：若目标在 ROI 外出现，直接告诉用户真实坐标和分数，
        /// 一眼区分「ROI 填错」还是「阈值太高/模板不对」。结果走 INFO，无需开发者模式。
        /// </summary>
        private void ScanWholeScreenForDiagnosis(DungeonStep step, string drive)
        {
            try
            {
                using var frame = _automation.GetLatestFrame();
                if (frame == null || frame.Empty())
                {
                    _log.LogInfo($"[{step.LogText}] 全屏诊断：抓不到画面帧，无法扫描");
                    return;
                }
                var probe = _templates.MatchWithScore(frame, new Rect(0, 0, frame.Width, frame.Height), step.Group, Threshold);
                if (probe.Matched)
                {
                    _log.LogInfo($"[{step.LogText}] 全屏诊断：目标在 ROI 外命中 @({probe.BestLoc.X},{probe.BestLoc.Y}) 分={probe.Score:F3} → 该步 ROI 坐标需修正");
                }
                else if (probe.Score < 0)
                {
                    _log.LogInfo($"[{step.LogText}] 全屏诊断：模板 {step.Group} 无法比较（缺失或尺寸异常），检查图集");
                }
                else
                {
                    _log.LogInfo($"[{step.LogText}] 全屏诊断：全屏最高仅 {probe.Score:F3}/阈值{Threshold:F2} @({probe.BestLoc.X},{probe.BestLoc.Y}) → 阈值偏高或模板与当前画面不符");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[{step.LogText}] 全屏诊断异常：{ex.Message}");
            }
        }

        /// <summary>命中模板的矩形中心（1080P 逻辑坐标），供点击注入使用。</summary>
        public static (int X, int Y) ClickCenter(Rect hit)
            => (hit.X + hit.Width / 2, hit.Y + hit.Height / 2);
    }
}
