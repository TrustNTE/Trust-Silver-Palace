using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers;
using TrustSP.Models;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.MainUi
{
    /// <summary>
    /// 主界面判断 + 返回主界面的唯一封装入口（实现 <see cref="IMainUiService"/>，DI 单例）。
    /// 模板：Assets\Auto\MainUi（每张模板一个独立文件），ROI 与规则来自同目录 笔记.txt：
    /// · 主界面证明：6 个 _Image 模板任意命中 ≥2 个 = 主界面；
    /// · 返回动作：带 _btu 的模板点击图片中心，Esc_Image 按 ESC 键；
    ///   Home_btu 优先于 X_btu，Esc_btu 优先于 X_btu；
    /// · 全部 10 个动作模板（含退出战斗类）都参与探测，调用方可用 IncludeBattleExit 屏蔽退出战斗类。
    /// 日志：INFO =「已在主界面」/ 返回动作；DEBUG = 逐模板「找到了 / 没有找到（最高分）」。
    /// </summary>
    public sealed class MainUiService : IMainUiService
    {
        private const int StepWaitMs = 700;          // 每次返回动作后等界面过渡
        private const int FrameWaitMs = 150;         // 等截图引擎出帧的轮询间隔
        private const int FrameWaitAttempts = 8;     // 最多等 8 次（约 1.2 秒）
        private const int ClickBlockedRetryMs = 150; // 点击被安全守卫放弃后的重试间隔

        private readonly MainUiDetector _detector;
        private readonly AutomationService _automation;
        private readonly IInputRouter _router;
        private readonly GameForegroundGate _gate;
        private readonly IConfigService _config;
        private readonly GameSupervisorService _supervisor;
        private readonly ILogService _log;

        public MainUiService(
            MainUiDetector detector,
            AutomationService automation,
            IInputRouter router,
            GameForegroundGate gate,
            IConfigService config,
            GameSupervisorService supervisor,
            ILogService log)
        {
            _detector = detector;
            _automation = automation;
            _router = router;
            _gate = gate;
            _config = config;
            _supervisor = supervisor;
            _log = log;
        }

        public bool IsMainUi(Mat frame) => _detector.Scan(frame).IsMainUi;

        public MainUiSnapshot Scan(Mat frame) => _detector.Scan(frame);

        public async Task<MainUiEnsureResult> EnsureMainUiAsync(CancellationToken token = default, MainUiEnsureOptions? options = null)
        {
            var opt = options ?? MainUiEnsureOptions.Default;
            var trail = new List<string>();
            MainUiSnapshot? last = null;

            for (int scan = 0; scan <= opt.MaxReturnSteps; scan++)
            {
                token.ThrowIfCancellationRequested();
                await _gate.WaitAsync(token);

                using var frame = await WaitFrameAsync(token);
                if (frame == null)
                {
                    _log.LogDebug("[主界面] 暂无可用画面，没有找到主界面模板");
                    await Task.Delay(StepWaitMs, token);
                    continue;
                }

                var snap = _detector.Scan(frame);
                last = snap;

                if (snap.IsMainUi)
                {
                    string hits = $"{snap.AnchorHitCount}/{snap.Anchors.Count}（{snap.HitAnchorText}）";
                    _log.LogInfo(scan == 0
                        ? $"[主界面] 已在主界面 证明模板 {hits}"
                        : $"[主界面] 已回到主界面 证明模板 {hits}（共 {scan} 次返回操作）");
                    return new MainUiEnsureResult(
                        scan == 0 ? MainUiEnsureOutcome.AlreadyMainUi : MainUiEnsureOutcome.Returned,
                        scan,
                        string.Join(" | ", trail));
                }

                // 不在主界面：逐模板列出「找到了 / 没有找到」——证明模板 + 返回动作模板
                LogProbes(snap, opt.IncludeBattleExit);

                var action = snap.FindFirstAction(opt.IncludeBattleExit);
                if (action == null)
                {
                    _log.LogDebug(opt.IncludeBattleExit
                        ? "[主界面] 没有任何返回主界面模板命中，无法继续返回"
                        : "[主界面] 没有任何可用的返回主界面模板命中（已屏蔽退出战斗类模板）");
                    break;
                }

                IntPtr hwnd = _automation.CurrentHwnd;
                if (hwnd == IntPtr.Zero) break;

                if (action.Template.Kind == MainUiActionKind.PressEsc)
                {
                    _router.KeyPress(hwnd, KeyCode.Esc);
                    _log.LogInfo($"[主界面] {action.Template.LogText} {_router.KeyTag(KeyCode.Esc)}");
                    trail.Add($"#{scan + 1} {action.Template.LogText}（按 ESC）");
                }
                else
                {
                    bool ok = _router.TryClickLogical(hwnd, action.CenterX, action.CenterY,
                        out int px, out int py, isLeft: true, allowWhenUserBusy: true);
                    if (!ok)
                    {
                        _log.LogDebug($"[主界面] {action.Template.Name} 点击被安全守卫放弃，稍后重试");
                        await Task.Delay(ClickBlockedRetryMs, token);
                        continue;
                    }

                    _log.LogInfo($"[主界面] {action.Template.LogText} {_router.ClickTag(px, py)}");
                    trail.Add($"#{scan + 1} {action.Template.Name} → 点击({px},{py})");
                }

                await Task.Delay(StepWaitMs, token);
            }

            // ===== 失败：讲清过程，再按设置决定是否重启游戏（与设置页「任务自救失败时重启游戏」一致） =====
            string detail = trail.Count == 0 ? "（没有执行任何返回操作）" : string.Join(" | ", trail);
            string lastInfo = last == null
                ? "无画面"
                : $"主界面证明模板 {last.AnchorHitCount}/{last.Anchors.Count}（{last.HitAnchorText}）";

            var cfg = _config.Load();
            if (opt.AllowRestartOnFailure && cfg.TaskSelfRescueRestartGame)
            {
                _log.LogWarning($"[主界面] {opt.MaxReturnSteps} 次尝试内未能回到主界面（最后画面：{lastInfo}），已开启「任务自救失败时重启游戏」，准备重启。");
                _log.LogInfo($"[主界面] 重启原因·过程：{detail}");
                StartRestart(cfg, detail);
                return new MainUiEnsureResult(MainUiEnsureOutcome.Restarting, trail.Count, detail);
            }

            if (opt.QuietFailure)
            {
                _log.LogDebug($"[主界面] 未能回到主界面（最后画面：{lastInfo}）· 过程：{detail}");
            }
            else
            {
                _log.LogError($"[主界面] 未能回到主界面（{opt.MaxReturnSteps} 次尝试，最后画面：{lastInfo}）。过程：{detail}");
            }

            return new MainUiEnsureResult(MainUiEnsureOutcome.Failed, trail.Count, detail);
        }

        private void LogProbes(MainUiSnapshot snap, bool includeBattleExit)
        {
            foreach (var p in snap.Anchors)
            {
                _log.LogDebug(p.Matched
                    ? $"[主界面][证明] {p.Name} 找到了（{p.Score:F2}）中心 ({p.CenterX},{p.CenterY})"
                    : $"[主界面][证明] {p.Name} 没有找到（最高 {FormatScore(p.Score)}）");
            }

            foreach (var p in snap.Actions)
            {
                if (!includeBattleExit && p.Template.Category == MainUiActionCategory.BattleExit) continue;
                _log.LogDebug(p.Matched
                    ? $"[主界面][返回] {p.Template.Name} 找到了（{p.Score:F2}）中心 ({p.CenterX},{p.CenterY})"
                    : $"[主界面][返回] {p.Template.Name} 没有找到（最高 {FormatScore(p.Score)}）");
            }
        }

        private static string FormatScore(double score) => score < 0 ? "—" : score.ToString("F2");

        private async Task<Mat?> WaitFrameAsync(CancellationToken token)
        {
            for (int i = 0; i < FrameWaitAttempts; i++)
            {
                token.ThrowIfCancellationRequested();
                var frame = _automation.GetLatestFrame();
                if (frame != null && !frame.Empty()) return frame;

                frame?.Dispose();
                await Task.Delay(FrameWaitMs, token);
            }
            return null;
        }

        /// <summary>
        /// 按设置重启游戏：必须分离到独立任务，RestartAfterCrashAsync 会停掉所有任务，
        /// 若同步 await，其内部 Delay 会随调用方 token 一起被取消（沿用旧自救实现的处理方式）。
        /// </summary>
        private void StartRestart(AppConfig cfg, string detail)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    string procName = Path.GetFileNameWithoutExtension(GameConstants.GameExe);
                    var proc = Process.GetProcessesByName(procName).FirstOrDefault();
                    if (proc != null)
                    {
                        _log.LogWarning($"[主界面] 结束游戏进程 {proc.ProcessName} (PID {proc.Id})，原因：返回主界面失败（{detail}）");
                        proc.Kill(entireProcessTree: true);
                        try { await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                        catch { /* 超时/已退出都继续走重启 */ }
                    }
                    else
                    {
                        _log.LogWarning($"[主界面] 未找到 {procName} 进程，直接走启动流程。");
                    }

                    await Task.Delay(1500);
                    _log.LogInfo("[主界面] 交给监管器重启…");
                    await _supervisor.RestartAfterCrashAsync(cfg, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _log.LogError($"[主界面] 重启游戏失败：{ex.Message}");
                }
            });
        }
    }
}