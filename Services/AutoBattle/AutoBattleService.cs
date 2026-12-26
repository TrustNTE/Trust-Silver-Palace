using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers;
using TrustSP.Models.AutoBattle;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;
using TrustSP.Services.MainUi;

namespace TrustSP.Services.AutoBattle
{
    /// <summary>
    /// 自动战斗（实时触发）状态机，一键战斗模式移植 ok-sp_ref 的自动战斗逻辑：
    /// · 待机：实时匹配进入战斗信号（Image_DungeonEnemy / Image_DungeonEnemy_TWO 同 ROI 34,248,38×44，Text_DungeonEnemy 72,260,98×30）；
    /// · 战斗中：中键锁定一次（屏幕中心）→ 长按左键普攻 → 化解提示（Image_Resolve / btu_Resolve，ROI 941,681,42×47）按鼠标右键、
    ///   btu_Shift「Shift」（ROI 922,679,84×47）按 Shift；
    ///   同一提示只按一次，消失超过 0.30s 后重现才重按（AutoBattlePromptGate）；
    /// · 脱战：以主界面为准（IMainUiService.IsMainUi）→ 松开左键回到待机；
    /// · 排轴战斗模式（AutoBattleMode.Rotation）后续开发，当前不执行任何操作。
    /// 技能、大招、处决、切人交给游戏内「简化模式」的自动辅助（本服务不按 E/Q/数字技能键）。
    /// 帧来源：AutomationService.GetLatestFrame()（1080P 标准帧，ROI 直接用逻辑坐标）。
    /// 日志：INFO = 进战 / 锁定 / 长按 / 按键 / 脱战；DEBUG = 逐模板「找到了 / 没有找到」+ 匹配分数（ProbeLogThrottle 限流）。
    /// </summary>
    public sealed class AutoBattleService : IDisposable
    {
        /// <summary>轮询间隔：截图引擎默认 20Hz，50ms 一拍保证 0 / Shift 提示的响应速度。</summary>
        private const int PollIntervalMs = 50;
        private const int WaitEngineMs = 300;
        private const int LoopErrorBackoffMs = 500;

        /// <summary>中键锁定后到按下左键的间隔（ok-sp_ref 为 45ms）。</summary>
        private const int LockToAttackGapMs = 60;

        /// <summary>进战后的主界面宽限：避免进战瞬间主界面锚点还没消失就误判脱战。</summary>
        private const int BattleEnterGraceMs = 800;

        /// <summary>战斗中检查主界面的节流间隔：IsMainUi 每次扫 16 张模板，20Hz 每帧都扫太浪费。</summary>
        private const int MainUiCheckIntervalMs = 200;

        /// <summary>脱战后短暂屏蔽进战信号：避免脱战瞬间残留的敌人图标把状态反复拉回战斗。</summary>
        private const int ReentryCooldownMs = 1500;

        /// <summary>「暂无最新画面」DEBUG 限流间隔。</summary>
        private const int NoFrameLogMinIntervalMs = 10000;

        private enum BattleState { Idle, InBattle }

        private readonly AutomationService _automation;
        private readonly ILogService _log;
        private readonly GameForegroundGate _gate;
        private readonly IMainUiService _mainUi;
        private readonly IConfigService _config;
        private readonly IGameTaskArbiter _arbiter;
        private readonly AutoBattleVision _vision;
        private readonly AutoBattleCombatInput _input;
        private readonly AutoBattlePromptGate _promptGate = new();

        private readonly object _lifeLock = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        private volatile BattleState _state = BattleState.Idle;
        private long _battleEnteredAtMs;
        private long _lastMainUiCheckMs;
        private long _entryBlockedUntilMs;
        private long _lastNoFrameLogMs;
        private bool _rotationLogged;

        public bool IsRunning => _cts is { IsCancellationRequested: false };

        public AutoBattleService(AutomationService automation, IInputRouter router, ILogService log,
            GameForegroundGate gate, IMainUiService mainUi, IConfigService config, IGameTaskArbiter arbiter)
        {
            _automation = automation;
            _log = log;
            _gate = gate;
            _mainUi = mainUi;
            _config = config;
            _arbiter = arbiter;
            _vision = new AutoBattleVision(log);
            _input = new AutoBattleCombatInput(router, log);
        }

        /// <summary>开启自动战斗监听（幂等）。截图引擎未启动时会在后台等待，引擎一起来就生效。</summary>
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
                ? "[自动战斗] 已开启"
                : "[自动战斗] 已开启（启动截图引擎后生效）");
        }

        /// <summary>关闭自动战斗监听（幂等），并立刻松开长按的左键。</summary>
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
            ResetBattle("自动战斗已关闭");
            if (wasRunning) _log.LogInfo("[自动战斗] 已关闭");
        }

        /// <summary>
        /// 截图引擎停止清场钩子（App.StopDependentJobs 调用）：立刻松开长按左键并回到待机。
        /// 只回待机、不关闭监听：引擎重启后下一帧重新识别进战信号。
        /// </summary>
        public void AbortBattle() => ResetBattle("截图引擎已停止");

        private void ResetBattle(string reason)
        {
            _input.EndAttack(reason);
            _state = BattleState.Idle;
            _arbiter.ReportBattleState(false);
            _promptGate.Reset();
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
                            _log.LogDebug("[自动战斗] 等待截图引擎启动…");
                            waitLogged = true;
                        }
                        ResetBattle("引擎未运行");
                        delayMs = WaitEngineMs;
                    }
                    else
                    {
                        waitLogged = false;

                        if (_config.Load().AutoBattleMode != AutoBattleMode.OneKey)
                        {
                            if (!_rotationLogged)
                            {
                                _log.LogInfo("[自动战斗] 排轴战斗模式后续开发中，当前不执行任何操作");
                                _rotationLogged = true;
                            }
                            ResetBattle("排轴战斗未开放");
                            delayMs = LoopErrorBackoffMs;
                        }
                        else
                        {
                            _rotationLogged = false;
                            delayMs = await StepAsync(token);
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _log.LogError($"[自动战斗] 循环异常：{ex.Message}");
                    ResetBattle("循环异常");
                    delayMs = LoopErrorBackoffMs;
                }

                try { await Task.Delay(delayMs, token); }
                catch (OperationCanceledException) { break; }
            }

            // 监听退出兜底：松开长按（Stop() 已同步释放过一次，幂等）
            _input.EndAttack("自动战斗已停止");
            _state = BattleState.Idle;
            _promptGate.Reset();
        }

        /// <summary>一拍：取帧 → 待机 / 战斗分支。返回下一拍延时（ms）。</summary>
        private async Task<int> StepAsync(CancellationToken token)
        {
            // 手动一键兑换（最高优先）或后台邮箱/自动兑换码持有菜单许可时，战斗暂停发键鼠并松开长按左键，防止打断菜单流程
            if (!_arbiter.CanBattleAct)
            {
                if (_state == BattleState.InBattle || _input.IsAttackHeld)
                {
                    _log.LogInfo("[自动战斗] 高优先级任务占用画面，松开左键并让出战斗输入");
                    ResetBattle("高优先级任务接管画面");
                }
                return PollIntervalMs;
            }

            IntPtr hwnd = _automation.CurrentHwnd;

            // 物理点击驱动依赖真实前台：失焦时先松开长按，再由前台闸门原地等回前台（不重置战斗状态）
            if (_gate.RequiresForeground && !_gate.IsForeground)
            {
                _input.EndAttack("游戏不在前台，暂停");
                await _gate.WaitAsync(token);
                return 0;
            }

            using var frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty())
            {
                LogNoFrameLimited();
                return WaitEngineMs;
            }

            long nowMs = Environment.TickCount64;

            if (_state == BattleState.Idle)
            {
                if (_input.IsAttackHeld) _input.EndAttack("回到待机");
                if (nowMs < _entryBlockedUntilMs) return PollIntervalMs;

                if (!_vision.TryProbeEntry(frame, out var entry)) return PollIntervalMs;

                if (!_arbiter.CanBattleAct) return PollIntervalMs;

                _log.LogInfo($"[自动战斗] 识别到进入战斗信号 {entry.Name}（{entry.Score:F2}）→ 一键战斗开始");
                _state = BattleState.InBattle;
                _arbiter.ReportBattleState(true);
                _battleEnteredAtMs = nowMs;
                _lastMainUiCheckMs = 0;
                _promptGate.Reset();

                _input.LockTarget(hwnd);
                await Task.Delay(LockToAttackGapMs, token);
                if (token.IsCancellationRequested || !_automation.IsEngineRunning || _state != BattleState.InBattle)
                    return WaitEngineMs;

                IntPtr attackHwnd = _automation.CurrentHwnd;
                _input.BeginAttack(attackHwnd != IntPtr.Zero ? attackHwnd : hwnd);
                return PollIntervalMs;
            }

            // ── 战斗中：脱战判定以主界面为准（进场留宽限 + 200ms 节流） ──
            if (nowMs - _battleEnteredAtMs >= BattleEnterGraceMs &&
                nowMs - _lastMainUiCheckMs >= MainUiCheckIntervalMs)
            {
                _lastMainUiCheckMs = nowMs;
                if (_mainUi.IsMainUi(frame))
                {
                    _log.LogInfo("[自动战斗] 识别到主界面 → 战斗结束，松开左键回到待机");
                    ResetBattle("脱离战斗");
                    _entryBlockedUntilMs = nowMs + ReentryCooldownMs;
                    return PollIntervalMs;
                }
            }

            // 化解提示（Image_Resolve / btu_Resolve）：同一提示只按一次右键；被安全守卫放弃则撤销触发标记，下一拍重试
            var resolve = _vision.ProbeResolve(frame);
            if (_promptGate.ShouldFire(AutoBattleVision.ResolvePromptKey, resolve.Matched, nowMs))
            {
                if (!_input.PressRightClick(hwnd, resolve.Name))
                    _promptGate.Rearm(AutoBattleVision.ResolvePromptKey);
            }

            var shift = _vision.ProbeShift(frame);
            if (_promptGate.ShouldFire(AutoBattleVision.ShiftPromptKey, shift.Matched, nowMs))
                _input.PressPromptKey(hwnd, KeyCode.Shift, "btu_Shift「Shift」");

            // 长按兜底：失焦暂停恢复等情况下若已松开，重新按住
            if (!_input.IsAttackHeld) _input.BeginAttack(hwnd);

            return PollIntervalMs;
        }

        private void LogNoFrameLimited()
        {
            long now = Environment.TickCount64;
            if (now - _lastNoFrameLogMs < NoFrameLogMinIntervalMs) return;
            _lastNoFrameLogMs = now;
            _log.LogDebug("[自动战斗] 暂无最新画面，没有找到");
        }

        public void Dispose()
        {
            Stop();
            _vision.Dispose();
        }
    }
}