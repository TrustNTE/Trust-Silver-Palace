using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Helpers.Activity;
using TrustSP.Models.Activities.CoffeeWorkshop;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Activities.CoffeeWorkshop
{
    /// <summary>
    /// 咖啡工坊主循环——唯一允许写流程的地方。
    ///
    /// 流程（用户指定，线性）：
    ///   [循环外] 开始制作 →
    ///   客户需求 → 对应点击 → 控火 → 打发牛奶 → 下一位客人 ↺
    ///   → 时间结束（结算页出现）→ 结算领奖 → 停止
    ///
    /// 控火/打发都看画面（huohou 锚点）：有判定条就长按空格做，没有就跳过，不靠关卡号预判。
    /// 帧来源：截图引擎最新帧 AutomationService.GetLatestFrame()（不自己截图、不缓存队列）。
    /// 输入只走 WorkshopInputService（统一路由、dry-run 拦截）。
    /// 日志：info=识别到/点击了/阶段流转；debug=模板比对/每帧判定/没识别到。
    /// </summary>
    public class WorkshopAutomationService : IActivityAutomation
    {
        private readonly ILogService _log;
        private readonly AutomationService _automation;
        private readonly OrderRecognitionService _recognition;
        private readonly EntryDetectionService _entry;
        private readonly TemplateLoader _templates;
        private readonly WorkshopInputService _input;
        private readonly PanelVerificationService _verify;
        private readonly HeatControlService _heat;
        private readonly MilkFrothService _froth;

        private CancellationTokenSource? _cts;
        private ActivityStatus _status = ActivityStatus.Idle;
        private WorkshopStage _stage = WorkshopStage.Idle;
        private CoffeeOrderDemand? _currentDemand;
        private int _stableCount;
        private string? _lastSig;
        private int _roundsDone;

        // ── 运行次数 / 结算（自动领奖 / 重新挑战循环）──
        private int _runCount;              // 已完成挑战次数（仅记录统计）
        private int _settlePhase;           // 0=等领取奖励（领奖开） 1=已点领奖等重新挑战(1162..) 2=不领奖等重新挑战(908..)
        private bool _settleCounted;        // 本局是否已计入完成次数（每局只计一次）
        private int _retryHitCount;         // 重新挑战按钮连续命中帧数
        private int _retryNoHitFrames;      // 等待重新挑战的帧数（仅 DEBUG 节流）

        // 入口确认计数
        private int _entryWaitCount;

        // ── 控火/打发 QTE 会话跟踪 ──
        private bool _qteEntered;       // 本段 QTE 是否已 BeginSession（防重复）
        private int _qteWatchMs;        // 本段 QTE 外层兜底计时
        private int _qteProbeFrames;    // 探测态连续未见判定条的帧数
        private int _beanPageRetry;     // 不是豆杯第一页时点重置↺归位的次数（空格单向回不去，只能靠重置）
        private int _verifyFailRounds;  // 连续认账失败轮数（防"重置→再点→再重置"的静默死循环）
        private DateTime _readNotBefore = DateTime.MinValue;    // 读单冷却：重置后先等画面稳定再解析
        private DateTime _lastPressNextUtc = DateTime.MinValue;  // 两次空格的间隔基准
        private const int ResetCooldownMs = 700;    // 重置↺ 后冷却，避开订单栏刷新/滑入过渡帧（实测 300ms 时模板分腰斩到 0.35）
        private const int NextPressMinGapMs = 250;  // 两次"下一步"空格最小间隔（50ms 连按第二次会被动画锁吞掉）
        private const int MaxVerifyFailRounds = 3;  // 连续认账失败上限，超了直接停，不静默空转
        private const int QteProbeFrames = 18;  // 从未做过 QTE：等约 1.4s 没判定条就跳过（原 60 帧 ≈ 4.5s 空等，客人豆杯早出来了）
        private const int QteDoneNoBarFrames = 12; // 已做过 QTE / 跳过控火后：条没出现即结束(~0.9s)
        private const int QteHardMaxMs = 8000;     // 单段 QTE 外层硬上限
        private const int FrothWaitMs = 6000;      // 含雪顶的单等打发条的时间上限(ms)，进段有过场
        // 疑似结束确认窗(ms)：「两色消失/打发页消失」后先等这么久，等完成卡片或下一位客人来认账才判本单结束。
        // 依据：10fps 采样下「换段过渡」也会让色带消失 2~5 帧（实测 0.2~0.5s，日志里 10 次过渡有 5 次已数到 2/3），
        // 以前 3 帧就 FinishRound → 把换段当成本单结束 → 后面读到同一张单 →「不是豆杯页」→ 归位失败 → 停机（2026-12-19 14:25 / 15:03）。
        private const int FrothEndConfirmMs = 900;
        private const int EntryTimeoutMs = 90000;  // 入口等待硬上限(ms)：按钮识别不到/点了不进场都自动报错停止
        private const int SettleTimeoutMs = 90000; // 结算等待硬上限(ms)：弹窗遮挡/模板缺失不无限轮询

        // ── 打发(Step4)会话计数 ──
        private long _frothStageStartTick = Environment.TickCount64; // 进段时刻（单调时钟，不受系统时间调整影响）
        private int _frothStageMs;                  // 进段以来真实毫秒数（每帧从 _frothStageStartTick 算出）
        private int _frothBarFrames;
        private int _frothNoBarFrames;
        private int _frothPressCount;
        private int _nextCustomerHits;
        private int _frothPageGoneHits;
        private bool _frothSeenBar;
        private int _frothGoneFrames;
        private bool _orderNeedsKnown;
        private bool _orderNeedHeat;
        private bool _orderNeedFroth;
        private DateTime _lastFrothPressUtc = DateTime.MinValue;
        private bool _frothEndPending;              // 疑似结束（两色消失/打发页消失/下一位客人命中）→ 进确认窗等认账，不立刻判本单结束
        private long _frothEndPendingTick;          // 进确认窗的时刻（单调时钟）

        // ── 结算检测（节流 + 双确认）──
        private int _settleProbeTick;
        private int _preSettleHit;
        private int _settleTitleCount;
        private bool _finishHoldLogged;
        private int _settleWaitFrames;
        private DateTime _settleStartUtc = DateTime.UtcNow; // 进结算页时刻（硬超时基准）

        // ── 结算页新模板：BusinessCompleted_Image（时间结束后顶部常驻、只识别不操作）/ Click_Image（结算页独占页，可能出现，点图片中心）──
        private int _bizCompletedLastState = -1;   // -1=未知 0=未命中 1=命中（只在状态翻转时打日志）
        private int _clickImageHits;               // Click_Image 连续命中帧数
        private bool _clickImageClicked;           // 本次出现是否已点过（防止常驻页重复点）

        public string ActivityKey => "CoffeeWorkshop";
        public ActivityStatus Status => _status;
        public WorkshopStage Stage => _stage;

        public event Action<ActivityStatus, string>? StatusChanged;

        public bool DryRun
        {
            get => _input.DryRun;
            set => _input.DryRun = value;
        }

        /// <summary>是否自动领取奖励（默认领取）。关=结算页不点 ClaimReward，直接等不领奖位置的重新挑战。</summary>
        public bool AutoClaimReward { get; set; } = true;
        /// <summary>运行次数：最多挑战几次（0=无限循环）。</summary>
        public int RunLimit { get; set; }
        /// <summary>启动自动清空挑战次数。</summary>
        public bool AutoClearStatsOnStart { get; set; }
        /// <summary>已完成挑战次数（统计，仅记录）。</summary>
        public int RunCount => _runCount;
        public event Action<int>? RunCountChanged;

        public void ClearRunStats()
        {
            _runCount = 0;
            RunCountChanged?.Invoke(_runCount);
            Info("[统计] 已清空挑战次数统计 → 0");
        }

        private void SetRunCount(int value)
        {
            _runCount = Math.Max(0, value);
            RunCountChanged?.Invoke(_runCount);
        }

        public WorkshopAutomationService(
            ILogService log,
            AutomationService automation,
            OrderRecognitionService recognition,
            EntryDetectionService entry,
            TemplateLoader templates,
            WorkshopInputService input,
            PanelVerificationService verify,
            HeatControlService heat,
            MilkFrothService froth)
        {
            _log = log;
            _automation = automation;
            _recognition = recognition;
            _entry = entry;
            _templates = templates;
            _input = input;
            _verify = verify;
            _heat = heat;
            _froth = froth;
        }

        private void Info(string m) => _log.LogInfo("[咖啡工坊] " + m);
        private void Debug(string m) => _log.LogDebug("[咖啡工坊] " + m);

        public void TestFrame()
        {
            using var frame = _automation.GetLatestFrame();
            if (frame == null || frame.Empty())
            {
                Debug("[单帧测试] 没识别到画面：截图引擎暂无最新帧");
                Info("[单帧测试] 无可用画面，请确认游戏运行且截图引擎已启动");
                return;
            }
            var e = _entry.Detect(frame);
            bool entered = _entry.IsEntered(frame);
            var r = _recognition.Parse(frame);
            Info($"[单帧测试] 入口={(e.Kind == EntryDetectionService.EntryKind.None ? "没识别到" : e.Kind.ToString())}" +
                 $" 进场={(entered ? "识别到" : "没识别到")}" +
                 $" 订单={(r.IsLegal ? "识别到 " + r.Note : "没识别到有效订单 " + r.Note)}，明细见 debug 日志");
        }

        /// <summary>不抛 TaskCanceledException 的可取消等待：token 取消时直接返回完成，由循环条件收尾。
        /// 用 Task.Delay(token) 自带的一次性注册，取消/到点后自动清理，避免 token.Register 长跑累积。</summary>
        private static async Task DelaySafe(int ms, CancellationToken token)
        {
            if (token.IsCancellationRequested) return;
            try
            {
                await Task.Delay(Math.Max(1, ms), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 取消视为等待立即结束，由主循环检查 token 收尾
            }
        }
        public Task StartAsync(CancellationToken ct)
        {
            Stop();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            return RunAsync(_cts.Token);
        }

        public void Stop()
        {
            // 未在运行时（引擎停止清场可能每次都会调用）只清状态，不产生 EndSession/状态日志噪音
            bool hadSession = _cts != null || _status == ActivityStatus.Running;
            try { _cts?.Cancel(); } catch { }
            _cts = null;
            if (hadSession) _heat.EndSession("用户停止自动化", Info);
            if (_status != ActivityStatus.Idle)
                SetStatus(ActivityStatus.Idle, "已停止");
            _stage = WorkshopStage.Idle;
        }

        /// <summary>
        /// 主循环：入口在循环外只做一次；循环内是客人线性流程；结算后停止。
        /// </summary>
        private async Task RunAsync(CancellationToken token)
        {
            if (AutoClearStatsOnStart) ClearRunStats();
            SetStatus(ActivityStatus.Running, "咖啡工坊启动" + (DryRun ? "（dry-run 空跑）" : "")
                + $"（自动领取奖励={(AutoClaimReward ? "开" : "关")}，运行次数={(RunLimit > 0 ? RunLimit + " 次" : "0=无限循环")}）");
            DateTime lastFrameAt = DateTime.Now;
            try
            {
                while (!token.IsCancellationRequested)
                {
                // ════ 开始制作（初启动 / 点重新挑战后都要重新走一遍入口）════
                PrepareNextChallenge(resetRounds: true);
                Info("[流程] 阶段① 开始制作（识别并点击入口 → 等进场）");
                if (!await RunEntryAsync(token))
                {
                    Info("[流程] 入口未完成（用户停止/截图引擎停）→ 结束");
                    return;
                }

                // ════ 客人循环：客户需求 → 对应点击 → 控火 → 打发牛奶 → 下一位 ════
                _stage = WorkshopStage.ReadingOrder;
                _stableCount = 0; _lastSig = null;
                Info("[流程] 阶段② 客人循环启动：客户需求 → 对应点击 → 控火 → 打发牛奶 → 下一位…");

                while (!token.IsCancellationRequested)
                {
                    if (!_automation.IsEngineRunning)
                    {
                        Info("[咖啡工坊] 截图引擎已停止 → 咖啡活动全部停止");
                        SetStatus(ActivityStatus.Idle, "截图引擎已停止");
                        _stage = WorkshopStage.Idle;
                        break;
                    }

                    using var frame = _automation.GetLatestFrame();
                    if (frame == null || frame.Empty())
                    {
                        Debug("[主循环] 没识别到画面：截图引擎暂无最新帧，等待…");
                        if ((DateTime.Now - lastFrameAt).TotalSeconds > 5)
                        {
                            SetStatus(ActivityStatus.Error, "截图器无画面，退出");
                            break;
                        }
                        await DelaySafe(50, token);
                        continue;
                    }
                    lastFrameAt = DateTime.Now;

                    int delay = Step(frame, token);

                    // 已点重新挑战 → 回到阶段①重新开始运行
                    if (_stage == WorkshopStage.Entry) break;

                    // Done = 次数已到/结算完成，或异常终止（Error）→ 停止
                    if (_stage == WorkshopStage.Done)
                    {
                        Info(_status == ActivityStatus.Error
                            ? "[流程] 异常终止 → 主循环停止"
                            : "[流程] 本次运行结束 → 主循环停止");
                        break;
                    }
                    await DelaySafe(Math.Max(20, delay), token);
                }

                if (_stage == WorkshopStage.Done || _stage == WorkshopStage.Idle || _status == ActivityStatus.Error || !_automation.IsEngineRunning)
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                // 任务被取消（含 TaskCanceledException）：正常收尾并自动把活动停干净
                Stop();
            }
            catch (Exception ex)
            {
                // 把异常原因写全：类型 + 消息 + 堆栈 + 内部异常 + 出错时流程位置，方便直接定位
                _log.LogError($"[咖啡工坊] 主循环异常 → 自动停止活动 | 阶段={_stage} 已完成客人={_roundsDone} 挑战次数={_runCount} | 异常={ex.GetType().FullName}: {ex.Message}");
                if (ex.InnerException != null)
                    _log.LogError($"[咖啡工坊] 内部异常原因: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
                if (!string.IsNullOrEmpty(ex.StackTrace))
                    _log.LogError($"[咖啡工坊] 异常堆栈: {ex.StackTrace.Replace("\r\n", " | ")}");
                SetStatus(ActivityStatus.Error, $"异常: {ex.GetType().Name}: {ex.Message}");
                try { Stop(); } catch { }
            }
            finally
            {
                _heat.EndSession("主循环退出", Info);
                if (_status == ActivityStatus.Running) SetStatus(ActivityStatus.Idle, "循环结束");
            }
        }

        /// <summary>循环外入口：识别并点击开始按钮，等步骤名确认进场。返回 false=未进场就退出（含入口超时）。</summary>
        private async Task<bool> RunEntryAsync(CancellationToken token)
        {
            _stage = WorkshopStage.Entry;
            _entryWaitCount = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!token.IsCancellationRequested)
            {
                if (sw.ElapsedMilliseconds >= EntryTimeoutMs)
                {
                    Info($"[入口] 等待超时（{EntryTimeoutMs / 1000}s 未完成进场）→ 停止，请检查入口按钮/弹窗/画面");
                    SetStatus(ActivityStatus.Error, $"入口等待超时（{EntryTimeoutMs / 1000}s）→ 停止");
                    _stage = WorkshopStage.Done;
                    return false;
                }
                if (!_automation.IsEngineRunning)
                {
                    Info("[入口] 截图引擎已停止 → 入口中止");
                    return false;
                }
                using var frame = _automation.GetLatestFrame();
                if (frame == null || frame.Empty())
                {
                    await DelaySafe(60, token);
                    continue;
                }
                int delay = StepEntry(frame);
                if (_stage != WorkshopStage.Entry)
                    return true;   // StepEntry 已把 stage 切走 = 进场成功
                await DelaySafe(Math.Max(30, delay), token);
            }
            return false;
        }

        /// <summary>单步：客人线性流程 + 结算旁路。返回建议等待毫秒。</summary>
        private int Step(Mat frame, CancellationToken token)
        {
            // Step 入口统一转一次整帧灰度，下面 Parse / 订单图标 / 页面标题 / 控火/打发页探测全部复用，
            // 不再各自把 1920x1080 重复 CvtColor 5~8 遍。
            using var frameGray = new Mat();
            if (frame.Channels() > 1) Cv2.CvtColor(frame, frameGray, ColorConversionCodes.BGR2GRAY);
            else frame.CopyTo(frameGray);

            // 结算页顶部完成标识：只识别并写日志（命中打 INFO、消失打 DEBUG），不做任何点击/按键/流程判定
            ProbeBusinessCompleted(frame);

            // 结算旁路：客人循环任何阶段检测到结算大标题 → 结束客人循环，进结算。
            if (IsInGuestLoop(_stage) && ProbeSettlementTitle(frame))
                return EnterSettling();

            switch (_stage)
            {
                // ===== 客户需求：识别订单栏 → 稳定 3 帧 → 需求向量 =====
                case WorkshopStage.ReadingOrder:
                {
                    // 重置↺/归位后订单栏要刷新滑入，先等画面稳定再解析；冷却期内不进稳定计数。
                    if (DateTime.UtcNow < _readNotBefore)
                    {
                        _stableCount = 0; _lastSig = null;
                        return 60;
                    }
                    // 上一杯刚做完时第一位会变成「完成卡片」（finish_cup_Tea：咖啡杯+This is delicious!），
                    // 这不是客户需求——不读单、不点击，等这张卡片消失（下一位客上移到第一位）再读。
                    if (FinishCupHit(frame))
                    {
                        _stableCount = 0; _lastSig = null;
                        if (!_finishHoldLogged)
                        {
                            _finishHoldLogged = true;
                            Debug("[识别] 看到完成杯标识 finish_cup_Tea（上一杯已交付/动画中）→ 不读单不点击，等下一位移到第一位");
                        }
                        Debug("[流程] 第一位仍是完成卡片 finish_cup_Tea → 继续等");
                        return 120;
                    }
                    if (_finishHoldLogged)
                    {
                        _finishHoldLogged = false;
                        Debug("[流程] 完成卡片已消失（下一杯上移到第一位）→ 重新读单");
                    }
                    var r = _recognition.Parse(frame, frameGray);

                    // 零有效项 = 空栏/滑入过渡帧，不是"客户什么都不要"（游戏里不刷全空订单）。
                    // 旧写法用 SlotIcons[0]/SlotEmpty 判，但拒收时 SlotIcons[0] 也被写成最佳模板名（非空），门永远过不去。
                    bool hasAny = r.Demand != null &&
                                  (r.Demand.BeanId != 0 || r.Demand.CupId != 0 || r.Demand.AddInsIds.Count > 0);
                    if (!hasAny || r.AcceptedSlots == 0)
                    {
                        // 全拒收的"稳定"不算数：稳定地读错比抖动更危险，直接清稳定计数。
                        _stableCount = 0; _lastSig = null;
                        Debug($"[流程] 客户需求：零有效项（接受槽 {r.AcceptedSlots}/4，空栏或滑入中）→ 继续等，不进制作");
                        return 100;
                    }

                    string sig = r.Demand!.ToString();
                    if (sig == _lastSig) _stableCount++;
                    else { _lastSig = sig; _stableCount = 1; Debug($"[识别] 客户需求 → {r.Note}（开始 3 帧稳定确认）"); }
                    if (_stableCount < 3)
                    {
                        Debug($"[流程] 客户需求：订单未稳定 {_stableCount}/3 帧，继续观察");
                        return 60;
                    }
                    if (!r.IsLegal)
                    {
                        SetStatus(ActivityStatus.Error, "订单非法: " + r.Note);
                        // 必须是 Done：内层循环只认 Done/Entry/引擎停，置 Error 会留在 Step 里 500ms 空转、后台停不下来
                        _stage = WorkshopStage.Done;
                        return 300;
                    }
                    _currentDemand = r.Demand;
                    // 订单图标判断：Order_Heat / Order_Froth 出现在订单栏 → 本单需要控火 / 打发牛奶（只是多加一层判断，原探测保底全保留）
                    if (OrderIconsKnown())
                    {
                        _orderNeedsKnown = true;
                        _orderNeedHeat = MatchTplInRect(frame, "Order_Heat", new[] { 307, 919, 411, 1024 }, 0.78, frameGray: frameGray);
                        _orderNeedFroth = MatchTplInRect(frame, "Order_Froth", new[] { 442, 924, 543, 1023 }, 0.78, frameGray: frameGray);
                        Info($"[识别] 订单图标：Order_Heat={_orderNeedHeat} Order_Froth={_orderNeedFroth} → 本单{( _orderNeedHeat ? "需要" : "不需要")}控火、{( _orderNeedFroth ? "需要" : "不需要")}打发牛奶");
                    }
                    else
                    {
                        _orderNeedsKnown = false;
                        Debug("[识别] 订单图标 Order_Heat/Order_Froth 未加载 → 沿用原页面探测判断");
                    }
                    // 注意：_beanPageRetry 不在这里清零——归位失败时正是靠它累计到上限自动停，
                    // 清零点放在「认账成功」和「本单做完」两处。
                    Info($"[流程] 客户需求 → {r.Note} → 进入对应点击");
                    _stage = WorkshopStage.MakeCup;
                    return 60;
                }

                // ===== 对应点击：按需求点豆/杯/配料，认账 + 翻页 =====
                case WorkshopStage.MakeCup:
                {
                    if (_currentDemand == null) { _stage = WorkshopStage.ReadingOrder; return 60; }
                    // 识别驱动：先看画面是不是豆杯第一页。不是（停在配料页/制作页）就用重置↺ 归位，
                    // 绝不能用空格归位——空格是单向「下一步」（豆杯页→配料页→制作页），实测越按越远，永远回不去。
                    bool onBeanCup = IsBeanCupPage(frame, _templates, Debug, frameGray);
                    bool onAddins = false;
                    if (!onBeanCup) onAddins = IsAddinsPage(frame, _templates, Debug, frameGray);
                    Debug($"[流程] 页面判定：豆杯第一页={onBeanCup} 基础配料页={onAddins}（归位重试 {_beanPageRetry}/2）");
                    if (!onBeanCup)
                    {
                        // 豆/杯已经选完、游戏自己翻到配料页时，绝不能重置（重置会把这一单从头再来）。
                        // 先探一下 Step2 的专属图标，命中就承认"已经在配料页"，直接从配料接着做。
                        if (onAddins)
                        {
                            Debug("[流程] 当前已在基础配料页（豆/杯已选完）→ 跳过豆杯，直接点配料");
                            _beanPageRetry = 0;
                            if (!ClickAddinsVerified(_currentDemand)) { HandleAddinsFailure("配料页仍在但配料点不上"); return 300; }
                            _verifyFailRounds = 0;
                            PressNext();   // 第二页配料 → 制作
                            _stage = WorkshopStage.Heat;
                            _qteEntered = false; _qteWatchMs = 0;
                            _qteProbeFrames = 0;
                            return 300;
                        }
                        // QTE 现场自愈：画面还停在控火/打发页（色带、判定条、工序图标任一在）→ 说明这一单其实没做完，
                        // 只是上一段被误判结束。此时绝不能点重置（整单作废），切回对应阶段接着做完即可。
                        string? qteStage = DetectQteStage(frame, frameGray);
                        if (qteStage != null)
                        {
                            _beanPageRetry = 0;
                            if (qteStage == "froth")
                            {
                                Info("[流程] 当前仍在打发牛奶页（识别到打发条/打发页/订单图标 Order_Froth）→ 不重置，切回打发阶段继续");
                                ResetFrothState();
                                _stage = WorkshopStage.Froth;
                            }
                            else
                            {
                                Info("[流程] 当前仍在控火页（识别到判定条/控火页/订单图标 Order_Heat）→ 不重置，切回控火阶段继续");
                                _qteEntered = false; _qteWatchMs = 0; _qteProbeFrames = 0;
                                ResetFrothState();
                                _stage = WorkshopStage.Heat;
                            }
                            return 100;
                        }
                        _beanPageRetry++;
                        if (_beanPageRetry > 2)
                        {
                            SetStatus(ActivityStatus.Error, $"连续 {_beanPageRetry} 次不在豆杯第一页（重置↺ 也归不回去）→ 停止");
                            _stage = WorkshopStage.Done;
                            return 300;
                        }
                        return ReturnToBeanPage($"识别到当前不是豆杯第一页（第 {_beanPageRetry}/2 次）");
                    }
                    if (!ClickBeanCupVerified(_currentDemand))
                    {
                        _verifyFailRounds++;
                        if (_verifyFailRounds >= MaxVerifyFailRounds)
                        {
                            SetStatus(ActivityStatus.Error,
                                $"连续 {_verifyFailRounds} 次点豆/杯认账未过（1yixuanzhong 未命中）→ 停止，请检查画面");
                            _stage = WorkshopStage.Done;
                            return 300;
                        }
                        return ReturnToBeanPage($"点豆/杯认账未过（第 {_verifyFailRounds}/{MaxVerifyFailRounds} 轮）");
                    }
                    // 注意：豆/杯认账成功不清 _verifyFailRounds——否则「点豆成功→翻页→配料失败→重置」
// 会把配料连续失败计数洗成 0，MaxVerifyFailRounds 永远管不到这条循环。
                    // 清零放在配料也点成功后（以及本单真正结束时 FinishRound）。
                    _beanPageRetry = 0;
                    // 只要豆的单（无杯、无配料）：根本不存在"第二页(基础配料选择)"，按空格是直接提交后连按空格推进，
                    // 不能傻等 2.5s 等第二页标题。
                    if (_currentDemand.CupId == 0 && _currentDemand.AddInsIds.Count == 0)
                    {
                        Debug("[流程] 只要豆的单（无杯无配料）→ 没有第二页，选完豆直接连续按空格");
                        PressNext();
                        Thread.Sleep(350);
                        PressNext();
                        Debug("[流程] 对应点击完成 → 进入控火（看画面是否有判定条）");
                        _stage = WorkshopStage.Heat;
                        _qteEntered = false; _qteWatchMs = 0;
                        _qteProbeFrames = 0;
                        return 300;
                    }
                    PressNext();   // 第一页豆杯 → 第二页配料
                    // 按完空格页面切换有动画，必须等第二页标题（BasicIngredientSelection）出现再找配料；
                    // 否则拿到的还是第一页的帧，去找 addins_* 只会得到 0.5x 的假低分 → 误判"没识别到" → 重置。
                    WaitForPage(true);
                    if (!ClickAddinsVerified(_currentDemand)) { HandleAddinsFailure("点豆/杯认账未过后的配料点击失败"); return 300; }
                    _verifyFailRounds = 0;
                    PressNext();   // 第二页配料 → 制作
                    Debug("[流程] 对应点击完成 → 进入控火（看画面是否有判定条）");
                    _stage = WorkshopStage.Heat;
                    _qteEntered = false; _qteWatchMs = 0;
                    _qteProbeFrames = 0;
                    return 300;
                }

                // ===== 控火：看画面有判定条 → 长按空格；无 → 跳过进打发 =====
                case WorkshopStage.Heat:
                    return StepQte(frame, WorkshopStage.Froth, "控火", frameGray);

                // ===== 打发牛奶：本单最后一段，完成后回客户需求接下一位 =====
                case WorkshopStage.Froth:
                    return StepFroth(frame, frameGray);

                // ===== 结算：识别结算页 → 领奖 → Done =====
                case WorkshopStage.Settling:
                    return StepSettling(frame);

                case WorkshopStage.Error:
                    // 防御：Error 不应作为常驻阶段（主循环只认 Done 退出），兜底直接收尾
                    token.ThrowIfCancellationRequested();
                    _stage = WorkshopStage.Done;
                    return 300;

                default:
                    _stage = WorkshopStage.ReadingOrder;
                    return 60;
            }
        }

        /// <summary>
        /// 控火/打发的通用段：看画面 huohou 锚点 → 有条长按空格做一段，做完回本态再看；
        /// 连续无条达到上限 → 切到 next 阶段。doneStage=Froth 时做完一段就先进打发。
        /// </summary>
        private int StepQte(Mat frame, WorkshopStage next, string label, Mat? frameGray = null)
        {
            // 本段进行中：驱动长按空格闭环
            if (_qteEntered)
            {
                int wait = _heat.Apply(frame, Info, Debug);
                _qteWatchMs += Math.Max(wait, 20);
                if (_heat.IsFinished || _qteWatchMs >= QteHardMaxMs)
                {
                    if (!_heat.IsFinished)
                        _heat.EndSession($"{label}外层{QteHardMaxMs}ms兜底", Info);
                    Debug($"[流程] {label}一段完成（用时 {_qteWatchMs}ms）→ 看画面还有没有判定条");
                    _qteEntered = false;
                    _qteWatchMs = 0;
                    _qteProbeFrames = 0;
                    if (next == WorkshopStage.Froth) ResetFrothState();
                    _stage = next;
                    return 250;
                }
                return Math.Max(wait, 20);
            }

            // 先看实时画面：只要控火页/判定条在，就照常控火（订单图标只作"没有时加快跳过"的参考，绝不覆盖实画面）
            bool hasGauge = _heat.HasQteGauge(frame, Debug);
            bool heatPage = hasGauge || HeatPageVisible(frame, frameGray);
            if (hasGauge)
            {
                Info($"[流程] 看画面：识别到精确火候判定条 → 进入{label}闭环（长按空格）");
                _heat.BeginSession(Info);
                _qteEntered = true;
                _qteWatchMs = 0;
                _qteProbeFrames = 0;
                return 60;
            }
            if (!heatPage)
            {
                if (FrothPageVisible(frame, frameGray))
                {
                    Debug("[流程] 看画面：识别到打发页（FrothMilk 模板）→ 本单没有控火，直接进打发");
                    _qteEntered = false; _qteProbeFrames = 0;
                    ResetFrothState();
                    _stage = next;
                    return 150;
                }
                // 订单图标参考（仅在实时画面确认无控火页之后）：等 8 帧(~0.6s，给翻页动画落地)再据此跳过
                if (_qteProbeFrames >= 4 && _orderNeedsKnown && !_orderNeedHeat)
                {
                    if (!_orderNeedFroth)
                    {
                        FinishRound("看画面无控火页 + 订单图标无 Order_Heat/Order_Froth → 本单不需要控火/打发，直接结束回读单");
                        return 200;
                    }
                    Debug("[流程] 实时画面无控火页 + 订单图标无 Order_Heat → 跳过控火，进打发牛奶");
                    _qteEntered = false; _qteProbeFrames = 0;
                    ResetFrothState();
                    _stage = next;
                    return 150;
                }
                if (NewCustomerInOrderBar(frame))
                {
                    FinishRound("看画面：订单栏已换到下一位客人/出现完成卡片 → 本单没有控火，回读单");
                    return 200;
                }
            }

            _qteProbeFrames++;
            if (_qteProbeFrames % 5 == 0)
                Debug($"[流程] {label}探测：连续 {_qteProbeFrames} 帧未见判定条（控火页={heatPage} 打发页={FrothPageVisible(frame, frameGray)}）");
            if (_qteProbeFrames >= QteProbeFrames)
            {
                // 既没控火也没打发页 → 本单就没有 QTE，直接回读单接客，不进打发阶段干等
                if (!FrothPageVisible(frame, frameGray) && NewCustomerInOrderBar(frame))
                {
                    FinishRound("看画面：没有控火也没有打发页 → 本单结束，回读单");
                    return 200;
                }
                Debug($"[流程] 看画面：连续 {_qteProbeFrames} 帧未出现控火判定条 → 跳过{label}，进入下一段");
                _qteEntered = false;
                _qteProbeFrames = 0;
                if (next == WorkshopStage.Froth) ResetFrothState();
                _stage = next;
            }
            return 60;
        }

        /// <summary>
        /// 打发牛奶（本单最后一段）。判据全部来自用户实机标定，不再借用控火的 huohou 判定条：
        ///   1) nextCustomerRect 出现 CoffeeBean（连续 3 帧）= 下一位客人 → 本单结束；
        ///   2) 判断色带(efcf8a)与指针(fff5c4)的 y 区间重合 → 按一次空格（按一下，不是按住）；
        ///   3) 含雪顶的单等条最多 ~6s，其余单 ~1.2s 没条就跳过本段。
        /// 旧版「点牛奶打发钮 + 白圈回执」已删：那个位置是底部步骤条图标，不是按钮，点 3 次也没回执。
        /// </summary>
        private int StepFroth(Mat frame, Mat? frameGray = null)
        {
            var cfg = RoiCatalog.Roi.Froth;
            // 真实时钟（Environment.TickCount64 差值）：原 +=60 是假时钟，实机每帧 100~200ms，门槛会晚触发
            _frothStageMs = (int)Math.Min(int.MaxValue, Environment.TickCount64 - _frothStageStartTick);

            // 0) 先读色带：同一 ROI [1261,285,1292,779] 里 判断RGB efcf8a 与控制RGB fff5c4 上下滑动。
            //    两色消失只是「疑似结束」：换段过渡也会消失 2~5 帧（见 FrothEndConfirmMs 注释），先进确认窗等认账。
            var r = _froth.Read(frame);
            bool anyColor = r.JudgeFound || r.PointerFound;

            // ── 疑似结束确认窗：等「完成卡片 / 下一位客人」认账才算真结束；色带或打发页重现 = 换段，继续打发 ──
            if (_frothEndPending)
            {
                if (FinishCupHit(frame) || NewCustomerInOrderBar(frame) || _froth.NextCustomerVisible(frame))
                {
                    long waited = Environment.TickCount64 - _frothEndPendingTick;
                    FinishRound($"确认结束：完成卡片/下一位客人已出现（疑似结束后 {waited}ms 认账，共按了 {_frothPressCount} 次空格）");
                    return 200;
                }
                if (anyColor || FrothPageVisible(frame, frameGray))
                {
                    Info($"[打发] 确认窗内{(anyColor ? "色带" : "打发页")}重现 → 刚才的消失是换段过渡，不是结束 → 复位计数继续打发");
                    _frothEndPending = false;
                    _frothGoneFrames = 0;
                    _frothPageGoneHits = 0;
                    _nextCustomerHits = 0;
                    // 不 return：本帧落到下面照常处理（两色重合就按空格）
                }
                else if (Environment.TickCount64 - _frothEndPendingTick >= FrothEndConfirmMs)
                {
                    FinishRound($"确认窗 {FrothEndConfirmMs}ms 内既没完成卡片/下一位客人、色带/打发页也没重现 → 打发牛奶结束（刚按了 {_frothPressCount} 次空格）");
                    return 200;
                }
                else
                {
                    return 60;
                }
            }

            if (anyColor)
            {
                _frothSeenBar = true;
                _frothGoneFrames = 0;
                // 条回来了，之前的"结束判据"计数也一并清零：旧代码不清零，计数会攒着，条重现后凑满 3 帧照样误判「打发页模板消失→结束」。
                _frothPageGoneHits = 0;
                _nextCustomerHits = 0;
            }
            else if (_frothSeenBar)
            {
                _frothGoneFrames++;
                Debug($"[打发] 两色都消失：连续 {_frothGoneFrames}/3 帧（曾见条=是）");
                if (_frothGoneFrames >= 3)
                {
                    BeginFrothEndPending($"两色都消失（连续 {_frothGoneFrames} 帧，刚按了 {_frothPressCount} 次空格）");
                    return 60;
                }
            }

            // 额外判据（订单图标）：没看到 Order_Froth 且实时画面也确实没有打发页 → 直接回读单；画面有打发页就照常打发
            if (!_frothSeenBar && !anyColor && _orderNeedsKnown && !_orderNeedFroth && _frothStageMs >= 900 && !FrothPageVisible(frame, frameGray))
            {
                FinishRound("看画面无打发页 + 订单图标没有 Order_Froth → 本单不需要打发牛奶，直接结束回读单");
                return 200;
            }

            // ① 页面存在性 / 下一位客人（见过色带且色带仍在时不做这些判断，只按色带重合按空格）
            if (!(_frothSeenBar && anyColor))
            {
            bool frothKnown = FrothPageKnown();
            bool frothPage = !frothKnown || FrothPageVisible(frame, frameGray);
            if (_frothStageMs >= 900)
            {
                bool nextByOrderBar = NewCustomerInOrderBar(frame);
                bool nextByPage = frothKnown && !frothPage;
                if (nextByOrderBar || nextByPage)
                {
                    _frothPageGoneHits++;
                    Debug($"[打发] 结束判据：订单栏豆={nextByOrderBar} 打发页消失={nextByPage}（连续 {_frothPageGoneHits}/3 帧）");
                    if (_frothPageGoneHits >= 3)
                    {
                        BeginFrothEndPending(nextByOrderBar
                            ? "订单栏豆模板出现（下一位客人已到）"
                            : "打发页模板消失（FrothMilk 不在）");
                        return 60;
                    }
                }
                else _frothPageGoneHits = 0;
            }

            // ①b 下一位客人：CoffeeBean 出现在 nextCustomerRect（3 帧确认，且进段 1.5s 后才认，避开进段过渡帧）
            if (_frothStageMs >= 1500 && _froth.NextCustomerVisible(frame))
            {
                _nextCustomerHits++;
                if (_nextCustomerHits >= 3)
                {
                    BeginFrothEndPending($"识别到下一位客人（CoffeeBean 连续 {_nextCustomerHits} 帧命中）");
                    return 60;
                }
            }
            else _nextCustomerHits = 0;
            }

            // ② 打发条：两条色带 y 区间重合 → 按一次空格（按一次记一次，次数随机 1~5）
            if (r.BarVisible)
            {
                _frothBarFrames++;
                if (r.Overlap)
                {
                    var gap = (DateTime.UtcNow - _lastFrothPressUtc).TotalMilliseconds;
                    int cd = cfg != null && cfg.PressCooldownMs > 0 ? cfg.PressCooldownMs : 320;
                    if (gap >= cd)
                    {
                        if (_input.DryRun)
                            Info($"[dry-run] 识别到 判断色带 y={r.JudgeY1}~{r.JudgeY2} 与指针 y={r.PointerY1}~{r.PointerY2} 重合 → 将按一次空格（空跑不碰键盘）");
                        else
                        {
                            _input.PressSpace();
                            Info($"[打发] 判断色带 y={r.JudgeY1}~{r.JudgeY2} 与指针 y={r.PointerY1}~{r.PointerY2} 重合 → 按空格（本单第 {_frothPressCount + 1} 次）");
                        }
                        _frothPressCount++;
                        _lastFrothPressUtc = DateTime.UtcNow;
                    }
                    return 60;
                }
                if (_frothBarFrames % 15 == 0)
                    Debug($"[打发] 条在、未重合：判断 y={r.JudgeY1}~{r.JudgeY2} 指针 y={r.PointerY1}~{r.PointerY2}");
                return 40;
            }

            // ③ 没有条：含雪顶的单多等一会儿（进段有过渡），其余单尽快跳过本段
            _frothNoBarFrames++;
            if (_frothNoBarFrames % 15 == 0)
                Debug($"[打发] 探测：连续 {_frothNoBarFrames} 帧未见判断色带");
            bool needFroth = _currentDemand?.NeedsFroth == true;
            // 含雪顶用真实时间上限（FrothWaitMs，与注释一致）；其余单等 QteDoneNoBarFrames 帧没条就跳过
            bool noBarTimeout = needFroth ? _frothStageMs >= FrothWaitMs : _frothNoBarFrames >= QteDoneNoBarFrames;
            if (noBarTimeout)
            {
                FinishRound(needFroth
                    ? $"含雪顶但 {FrothWaitMs}ms 未见打发条 → 本段跳过"
                    : "本单无需打发 → 本段跳过");
                return 200;
            }
            if (_frothStageMs >= QteHardMaxMs)
            {
                FinishRound($"打发外层 {_frothStageMs}ms 兜底结束");
                return 200;
            }
            return 60;
        }

        /// <summary>新一轮挑战（初启动 or 点重新挑战后）重置本局状态；resetRounds=true 时清零本局客人数/结算计数。</summary>
        private void PrepareNextChallenge(bool resetRounds)
        {
            _heat.EndSession("新一轮挑战", Info);
            _currentDemand = null;
            _orderNeedsKnown = false;
            _stableCount = 0; _lastSig = null;
            _qteEntered = false; _qteProbeFrames = 0; _qteWatchMs = 0;
            _verifyFailRounds = 0;
            _beanPageRetry = 0;
            ResetFrothState();
            _entryWaitCount = 0;
            _settlePhase = 0;
            _retryHitCount = 0;
            _retryNoHitFrames = 0;
            _settleWaitFrames = 0;
            _settleTitleCount = 0;
            _preSettleHit = 0;
            _settleProbeTick = 0;
            if (resetRounds)
            {
                _roundsDone = 0;
                _settleCounted = false;
                _finishHoldLogged = false;
            }
        }

        /// <summary>本单结束：清本单状态、回客户需求接下一位客人。</summary>
        private void FinishRound(string reason)
        {
            _roundsDone++;
            Info($"[流程] {reason} → 本单结束（已完成 {_roundsDone} 位）→ 回客户需求接下一位客人");
            _currentDemand = null;
            _orderNeedsKnown = false;
            _stableCount = 0; _lastSig = null;
            _qteEntered = false; _qteProbeFrames = 0;
            _verifyFailRounds = 0;
            _beanPageRetry = 0;
            ResetFrothState();
            _stage = WorkshopStage.ReadingOrder;
        }

        /// <summary>
        /// 打发「疑似结束」→ 进确认窗（不立刻 FinishRound）。
        /// 理由：色带消失既可能是本单做完，也可能只是命中后换段过渡（条短暂隐藏再出现）；
        /// 等完成卡片/下一位客人认账才判结束，色带或打发页重现则判换段并复位计数继续打发。
        /// </summary>
        private void BeginFrothEndPending(string why)
        {
            if (_frothEndPending) return;
            _frothEndPending = true;
            _frothEndPendingTick = Environment.TickCount64;
            Info($"[打发] 疑似结束：{why} → 进确认窗 {FrothEndConfirmMs}ms 等完成卡片/下一位客人认账");
        }

        private void ResetFrothState()
        {
            _frothStageStartTick = Environment.TickCount64;
            _frothStageMs = 0;
            _frothBarFrames = 0;
            _frothNoBarFrames = 0;
            _frothPressCount = 0;
            _nextCustomerHits = 0;
            _frothPageGoneHits = 0;
            _frothSeenBar = false;
            _frothGoneFrames = 0;
            _lastFrothPressUtc = DateTime.MinValue;
            _frothEndPending = false;
            _frothEndPendingTick = 0;
        }

        /// <summary>取模板：自动兼容 _btu 后缀（图集里 Pot_btu / FrothMilk_btu 归到键 Pot / FrothMilk）。</summary>
        private IReadOnlyList<Mat> GetTplsAny(string key, bool color)
        {
            string k = key.EndsWith("_btu", StringComparison.OrdinalIgnoreCase) ? key[..^4] : key;
            var list = color ? _templates.GetColor(k) : _templates.Get(k);
            if (list.Count == 0) list = color ? _templates.Get(k) : _templates.GetColor(k);
            return list;
        }

        /// <summary>在 roi4（外扩 pad）内匹配模板，灰度/彩色二选一。灰度优先复用 Step 入口的 frameGray，缺失时只转该 ROI 裁剪块。</summary>
        private bool MatchTplInRect(Mat frame, string key, int[] roi4, double thr, bool color = false, int pad = 14, Mat? frameGray = null)
        {
            if (frame == null || frame.Empty() || roi4 == null || roi4.Length < 4) return false;
            var tpls = GetTplsAny(key, color);
            if (tpls.Count == 0) return false;
            int x1 = Math.Max(0, roi4[0] - pad), y1 = Math.Max(0, roi4[1] - pad);
            int x2 = Math.Min(frame.Width, roi4[2] + pad), y2 = Math.Min(frame.Height, roi4[3] + pad);
            int w = x2 - x1, h = y2 - y1;
            if (w <= 4 || h <= 4) return false;
            var searchRect = new Rect(x1, y1, w, h);

            bool MatchIn(Mat source)
            {
                foreach (var tpl in tpls)
                {
                    if (tpl.Channels() != source.Channels()) continue;
                    if (tpl.Width > source.Width || tpl.Height > source.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(source, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out _);
                    if (maxVal >= thr) return true;
                }
                return false;
            }

            if (color)
            {
                using var search = new Mat(frame, searchRect);
                return MatchIn(search);
            }
            if (frameGray != null && !frameGray.Empty() && frameGray.Width == frame.Width && frameGray.Height == frame.Height)
            {
                using var search = new Mat(frameGray, searchRect);
                return MatchIn(search);
            }
            if (frame.Channels() == 1)
            {
                using var search = new Mat(frame, searchRect);
                return MatchIn(search);
            }
            using (var colorCrop = new Mat(frame, searchRect))
            using (var grayCrop = new Mat())
            {
                Cv2.CvtColor(colorCrop, grayCrop, ColorConversionCodes.BGR2GRAY);
                return MatchIn(grayCrop);
            }
        }

        /// <summary>控火页是否出现：huohou（精确火候条 ROI）或 Pot_btu（锅 ROI）任一命中。</summary>
        private bool HeatPageVisible(Mat frame, Mat? frameGray = null)
            => MatchTplInRect(frame, "huohou", new[] { 1317, 419, 1443, 480 }, 0.75, frameGray: frameGray)
               || MatchTplInRect(frame, "Pot_btu", new[] { 1652, 823, 1798, 973 }, 0.78, frameGray: frameGray);

        /// <summary>打发牛奶页是否出现：FrothMilk_btu 或 FrothMilk_icon 任一命中。</summary>
        private bool FrothPageVisible(Mat frame, Mat? frameGray = null)
            => MatchTplInRect(frame, "FrothMilk_btu", new[] { 1659, 829, 1796, 969 }, 0.78, frameGray: frameGray)
               || MatchTplInRect(frame, "FrothMilk_icon", new[] { 1340, 746, 1425, 844 }, 0.78, frameGray: frameGray);

        private bool FrothPageKnown()
            => GetTplsAny("FrothMilk_btu", false).Count > 0 || GetTplsAny("FrothMilk_icon", false).Count > 0;

        private bool OrderIconsKnown()
            => GetTplsAny("Order_Heat", false).Count > 0 && GetTplsAny("Order_Froth", false).Count > 0;

        /// <summary>
        /// 画面是否还停在 QTE 页（打发/控火）：MakeCup 判「不是豆杯第一页」时先认一下现场。
        /// 场景：打发阶段把换段过渡误判成结束 → 回读单仍是同一张单 → MakeCup 发现不在豆杯页；此时若去点重置，
        /// 整单会被从头作废，而正确做法是切回 QTE 阶段接着做完。
        /// 顺序：先看实时 UI（色带 / 判定条 / 页面模板，最直接），再看订单栏工序图标（Order_Froth/Order_Heat 工序进行中才亮）。
        /// 命中返回 "froth" / "heat"，都不是返回 null。
        /// </summary>
        private string? DetectQteStage(Mat frame, Mat? frameGray)
        {
            var fr = _froth.Read(frame);
            if (fr.JudgeFound || fr.PointerFound) return "froth";
            if (FrothPageVisible(frame, frameGray)) return "froth";
            if (OrderIconsKnown() && MatchTplInRect(frame, "Order_Froth", new[] { 442, 924, 543, 1023 }, 0.78, frameGray: frameGray)) return "froth";
            if (_heat.HasQteGauge(frame, Debug)) return "heat";
            if (HeatPageVisible(frame, frameGray)) return "heat";
            if (OrderIconsKnown() && MatchTplInRect(frame, "Order_Heat", new[] { 307, 919, 411, 1024 }, 0.78, frameGray: frameGray)) return "heat";
            return null;
        }

        /// <summary>是否已换到新一位客人：完成卡片 finish_cup_Tea 出现，或订单栏豆子 ≠ 当前正在做的这单的豆。
        /// 注意不能只看"订单栏有没有豆"——正在做的这一单豆一直在订单栏第一位，会误判。</summary>
        private bool NewCustomerInOrderBar(Mat frame)
        {
            if (FinishCupHit(frame)) return true;
            if (_currentDemand == null || _currentDemand.BeanId == 0) return false;
            int[] area = { 130, 190, 600, 360 };
            foreach (var k in new[] { "bean_fruit", "bean_wine", "bean_wood" })
            {
                if (!MatchTplInRect(frame, k, area, 0.70, color: true, pad: 0)) continue;
                int id = k == "bean_fruit" ? 33620001 : k == "bean_wood" ? 33620003 : 33620005;
                if (id != _currentDemand.BeanId) return true;
            }
            return false;
        }

        /// <summary>
        /// 识别当前画面是不是豆杯第一页：在第一页三个豆框内匹配 bean_* 模板，任一命中即第一页。
        /// 用扩展搜索窗容忍模板与框尺寸差异；模板缺失时返回 true（不阻断，退回认账机制兜底）。
        /// </summary>
        /// <summary>
        /// 是否在「咖啡豆&杯型」第一页（用三只豆当锚点）。
        /// 阈值必须高：配料页上的牛奶瓶/糖浆瓶对豆袋模板有 0.67~0.74 的假命中（2026-12-15 实拍），
        /// 之前用 0.55 判，结果在配料页也判成豆杯页 → 去点豆 → 找图 0.658 拒点 → 重置循环 → 停。
        /// 真豆杯页实测 0.92~0.96，所以 0.85 把两者彻底分开。
        /// </summary>
        public static bool IsBeanCupPage(Mat frame, TemplateLoader templates, Action<string>? dbg = null, Mat? frameGray = null)
        {
            if (frame == null || frame.Empty()) return true;

            // 优先用页面标题判定（用户 2026-12-16 标定）：第一页标题「咖啡豆」= CoffeeBean @ 1437,140,1516,189。
            var pt = RoiCatalog.Roi.PageTitle;
            double titleScore = MatchTitle(frame, templates, pt?.Page1, frameGray);
            if (titleScore >= 0)
            {
                double thr = pt!.Threshold > 0 ? pt.Threshold : 0.85;
                dbg?.Invoke($"[流程] 第一页标题 {pt.Page1.Template} 得分 {titleScore:F3}（阈值 {thr:F2}）→ {(titleScore >= thr ? "在豆杯第一页" : "不在豆杯第一页")}");
                return titleScore >= thr;
            }

            // 兜底（标题模板缺失时）：用三只豆当锚点。
            // 只留 ±5% 一点余量（旧写法固定 0.75/0.80/0.85 是给已停用的小图块用的，会把 1:1 图块压到 0.77 → 误判不在豆杯页）
            double[] scales = { 1.00, 0.95, 1.05 };
            const double beanPageAnchor = 0.85;

            var roi = PanelVerificationService.LocateRoi(frame.Width, frame.Height);
            using var crop = new Mat(frame, roi);
            using var gray = new Mat();
            if (crop.Channels() > 1) Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
            else crop.CopyTo(gray);

            string[] anchorKeys = { "bean_fruit", "bean_wine", "bean_wood", "cup_small", "cup_medium", "cup_large" };
            double best = 0; string bestKey = "";
            foreach (var key in anchorKeys)
            {
                var colorTpls = templates.GetPanelColor(key);
                bool useColor = colorTpls.Count > 0;
                var tpls = useColor ? colorTpls : templates.GetPanel(key);
                if (tpls.Count == 0) continue;
                var src = useColor ? crop : gray;

                foreach (var tpl in tpls)
                {
                    foreach (var s in scales)
                    {
                        int tw = (int)Math.Round(tpl.Width * s), th = (int)Math.Round(tpl.Height * s);
                        if (tw < 12 || th < 12 || tw > src.Width || th > src.Height) continue;
                        using var scaled = new Mat();
                        Cv2.Resize(tpl, scaled, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
                        using var res = new Mat();
                        Cv2.MatchTemplate(src, scaled, res, TemplateMatchModes.CCoeffNormed);
                        Cv2.MinMaxLoc(res, out _, out double v, out _, out _);
                        if (v > best) { best = v; bestKey = key; }
                    }
                }
            }

            dbg?.Invoke($"[流程] 豆杯页锚点最高 {best:F3}（{bestKey}）→ {(best >= beanPageAnchor ? "在豆杯第一页" : "不在豆杯第一页")}");
            return best >= beanPageAnchor;
        }

        /// <summary>
        /// 是否在「基础配料选择」页（Step2）：只看 Step2 独有的三个图标——雪顶 + 两种糖浆。
        /// 实测配料页 0.92~0.98，豆杯页 ≤0.70，用 0.85 判；命中 ≥2 个才算，防止单个误命中。
        /// </summary>
        public static bool IsAddinsPage(Mat frame, TemplateLoader templates, Action<string>? dbg = null, Mat? frameGray = null)
        {
            if (frame == null || frame.Empty()) return false;

            // 优先用页面标题判定（用户 2026-12-16 标定）：第二页标题「基础配料选择」= BasicIngredientSelection @ 1437,140,1588,192。
            var pt = RoiCatalog.Roi.PageTitle;
            double titleScore = MatchTitle(frame, templates, pt?.Page2, frameGray);
            if (titleScore >= 0)
            {
                double thr = pt!.Threshold > 0 ? pt.Threshold : 0.85;
                dbg?.Invoke($"[流程] 第二页标题 {pt.Page2.Template} 得分 {titleScore:F3}（阈值 {thr:F2}）→ {(titleScore >= thr ? "在基础配料页" : "不在基础配料页")}");
                return titleScore >= thr;
            }

            // 兜底（标题模板缺失时）：看 Step2 独有的三个图标——雪顶 + 两种糖浆。
            var roi = PanelVerificationService.LocateRoi(frame.Width, frame.Height);
            string[] probeKeys = { "addins_snowcap", "addins_vanilla", "addins_hazelnut" };
            int hit = 0;
            foreach (var key in probeKeys)
            {
                var tpls = templates.GetPanel(key);
                if (tpls.Count == 0) continue;
                if (PanelVerificationService.LocateInFrame(frame, tpls, false, roi, out _, out double s) && s >= 0.85)
                    hit++;
            }
            dbg?.Invoke($"[流程] 配料页探测：{hit}/3 个 Step2 图标命中");
            return hit >= 2;
        }

        /// <summary>
        /// 在标定 ROI 内匹配页面标题模板（灰度，1:1 不缩放），返回最高分。
        /// 返回 -1 = 模板缺失 / ROI 非法（调用方走旧兜底）。
        /// </summary>
        private static double MatchTitle(Mat frame, TemplateLoader templates, TitleTemplateRoi? title, Mat? frameGray = null)
        {
            if (frame == null || frame.Empty() || title == null || title.Rect == null || title.Rect.Length < 4) return -1;
            if (string.IsNullOrWhiteSpace(title.Template)) return -1;
            var tpls = templates.Get(title.Template);
            if (tpls == null || tpls.Count == 0) return -1;

            int x1 = Math.Max(0, title.Rect[0]), y1 = Math.Max(0, title.Rect[1]);
            int x2 = Math.Min(frame.Width, title.Rect[2]), y2 = Math.Min(frame.Height, title.Rect[3]);
            if (x2 - x1 < 8 || y2 - y1 < 8) return -1;
            var titleRect = new Rect(x1, y1, x2 - x1, y2 - y1);

            double BestIn(Mat crop)
            {
                double bestVal = -1;
                foreach (var tpl in tpls)
                {
                    if (tpl.Width > crop.Width || tpl.Height > crop.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(crop, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double v, out _, out _);
                    if (v > bestVal) bestVal = v;
                }
                return bestVal;
            }

            // 优先复用 Step 入口的整帧灰度；没传时只把标题这一小块转灰度，不再整帧 CvtColor
            if (frameGray != null && !frameGray.Empty() && frameGray.Width == frame.Width && frameGray.Height == frame.Height)
            {
                using var crop = new Mat(frameGray, titleRect);
                return BestIn(crop);
            }
            using (var colorCrop = new Mat(frame, titleRect))
            {
                if (colorCrop.Channels() == 1) return BestIn(colorCrop);
                using var grayCrop = new Mat();
                Cv2.CvtColor(colorCrop, grayCrop, ColorConversionCodes.BGR2GRAY);
                return BestIn(grayCrop);
            }
        }

        /// <summary>是否处于客人循环阶段（这些阶段才检测结算标题旁路）。</summary>
        private static bool IsInGuestLoop(WorkshopStage stage) => stage switch
        {
            WorkshopStage.ReadingOrder or WorkshopStage.MakeCup
            or WorkshopStage.Heat or WorkshopStage.Froth => true,
            _ => false
        };

        /// <summary>时间结束探测：节流全屏匹配结算大标题，连续 2 次命中才确认。</summary>
        private bool ProbeSettlementTitle(Mat frame)
        {
            if (++_settleProbeTick % 5 != 0) return false;
            bool hit = TrySettlementHit(frame, out _, out _, out double settleBest);
            _preSettleHit = hit ? _preSettleHit + 1 : 0;
            if (!hit && _settleProbeTick % 50 == 0)
                Debug($"[结算] 探测 ClaimReward：最高分 {settleBest:F3} < 0.80（ROI 1246,961,1347,1015 外扩40，彩/灰都已试）");
            if (_preSettleHit > 0)
                Debug($"[时间] 结算大标题连续命中 {_preSettleHit}/2 次 → " +
                      (_preSettleHit >= 2 ? "确认时间结束" : "继续确认"));
            return _preSettleHit >= 2;
        }

        /// <summary>时间结束 → 松空格、清 QTE 状态、切结算态。</summary>
        private int EnterSettling()
        {
            _heat.EndSession("时间结束进结算", Info);
            _qteEntered = false;
            _preSettleHit = 0; _settleProbeTick = 0;
            _settleWaitFrames = 0;
            _settleTitleCount = 0;
            _settleStartUtc = DateTime.UtcNow;
            _settlePhase = AutoClaimReward ? 0 : 2;
            _settleCounted = false;
            _retryHitCount = 0; _retryNoHitFrames = 0; _settleWaitFrames = 0;
            Info($"[时间] 看画面：时间结束（结算页出现）→ 客人循环结束，共完成 {_roundsDone} 位 → 结算（自动领取奖励={(AutoClaimReward ? "开" : "关")}）");
            SetStatus(ActivityStatus.Running, "时间结束 → 结算领奖");
            _stage = WorkshopStage.Settling;
            return 250;
        }

        /// <summary>入口：识别并点击开始按钮 → 按钮消失 + 步骤名连续 3 帧确认进场。</summary>
        private int StepEntry(Mat frame)
        {
            var det = _entry.Detect(frame);
            if (det.Kind == EntryDetectionService.EntryKind.None)
            {
                if (_entry.IsEntered(frame))
                {
                    _entryWaitCount++;
                    Debug($"[入口] 开始按钮已消失 + 步骤名确认 {_entryWaitCount}/3 帧 → 判定进场");
                    if (_entryWaitCount >= 3)
                    {
                        Info("[入口] 进场确认完成 → 开始识别客户需求");
                        _stage = WorkshopStage.ReadingOrder;
                        _stableCount = 0; _lastSig = null;
                        return 60;
                    }
                    return 150;
                }
                _entryWaitCount = 0;
                Debug("[入口] 未识别到开始按钮，也未确认进场 → 等待（流程起点=点击开始制作）");
                return 200;
            }

            var cfg = RoiCatalog.Roi.Entry;
            var btn = det.Kind == EntryDetectionService.EntryKind.Daily ? cfg.Daily : cfg.Peak;
            var stamina = RoiCatalog.Roi.Stamina;
            if (stamina.MinToStart > 0 && stamina.CostPerRound > 0)
                Debug($"[入口] 体力闸门：每局扣 {stamina.CostPerRound} 点，需≥{stamina.MinToStart} 点（仅提示）");

            if (det.HitCenter != null && det.HitCenter.Length >= 2)
                ClickCenter(new[] { det.HitCenter[0], det.HitCenter[1], det.HitCenter[0], det.HitCenter[1] }, btn.Name);
            else if (btn.Click != null && btn.Click.Length >= 2)
                ClickCenter(new[] { btn.Click[0], btn.Click[1], btn.Click[0], btn.Click[1] }, btn.Name);
            else
                ClickCenter(btn.Rect, btn.Name);

            Info($"[入口] 识别到 {btn.Name}（得分 {det.Score:F3}）→ 已点击命中中心 " +
                 $"({det.HitCenter?[0]},{det.HitCenter?[1]})，等待进场");
            SetStatus(ActivityStatus.Running, $"识别到 {btn.Name} → 已点击，等待进场");
            _entryWaitCount = 0;
            return 400;
        }

        /// <summary>
        /// 结算：
        ///  自动领取奖励=开 → 识别 ClaimReward（1246,961,1347,1015）→ 点领奖 → 等领奖后的重新挑战（1162,960,1263,1017）
        ///  自动领取奖励=关 → 不点 ClaimReward → 直接等不领奖位置的重新挑战（908,957,1007,1018）
        ///  识别到重新挑战 → 计一次完成 → 未达运行次数上限则点它重新开始运行；达到上限则停止。
        /// </summary>
        private int StepSettling(Mat frame)
        {
            // 硬超时兜底：结算页被弹窗遮挡/模板缺失时不再无限 150ms 轮询
            if ((DateTime.UtcNow - _settleStartUtc).TotalMilliseconds >= SettleTimeoutMs)
            {
                Info($"[结算] 等待超时（{SettleTimeoutMs / 1000}s 未完成领奖/重新挑战）→ 报错停止，请检查结算页/弹窗/模板");
                SetStatus(ActivityStatus.Error, $"结算页等待超时（{SettleTimeoutMs / 1000}s）→ 停止");
                _stage = WorkshopStage.Done;
                return 300;
            }

            // 结算页独占页的 Click_Image（可能出现/不出现）：识别到连续 2 帧 → 点击图片中心（每次出现只点一次）
            if (TryMatchTpl(frame, "Click_Image", new[] { 869, 979, 989, 1026 }, 0.80, out int cix, out int ciy, out double cis))
            {
                _clickImageHits++;
                if (_clickImageHits >= 2 && !_clickImageClicked)
                {
                    Info($"[结算] 识别到 Click_Image（得分 {cis:F3} @({cix},{ciy})）→ 点击图片中心 ({cix},{ciy})");
                    ClickCenter(new[] { cix, ciy, cix, ciy }, "结算·点击图片 Click_Image");
                    _clickImageClicked = true;
                    return 500;
                }
            }
            else
            {
                if (_clickImageClicked) Debug("[结算] Click_Image 已消失");
                _clickImageHits = 0;
                _clickImageClicked = false;
            }

            if (_settlePhase == 0)
            {
                bool hit = TrySettlementHit(frame, out int lx, out int ly, out double sc);
                _settleTitleCount = hit ? _settleTitleCount + 1 : 0;
                _settleWaitFrames++;
                Debug($"[结算] ClaimReward 命中={hit}({_settleTitleCount}/2帧) 得分 {sc:F3} 等待={_settleWaitFrames}帧");
                if (_settleTitleCount >= 2)
                {
                    Info($"[结算] 识别到 领取奖励 ClaimReward（得分 {sc:F3}）→ 点击命中中心 ({lx},{ly}) → 等待重新挑战按钮");
                    ClickCenter(new[] { lx, ly, lx, ly }, "结算·领取奖励");
                    _settlePhase = 1;
                    _retryHitCount = 0; _retryNoHitFrames = 0;
                    SetStatus(ActivityStatus.Running, "已点领取奖励 → 等待重新挑战");
                    return 600;
                }
                return 150;
            }

            // phase 1 = 领奖后重新挑战位置；phase 2 = 不领奖重新挑战位置
            int[] roi = _settlePhase == 1
                ? new[] { 1162, 960, 1263, 1017 }
                : new[] { 908, 957, 1007, 1018 };
            bool rHit = TryRetryChallengeHit(frame, roi, out int rlx, out int rly, out double rsc);
            _retryHitCount = rHit ? _retryHitCount + 1 : 0;
            _retryNoHitFrames++;
            if (_retryNoHitFrames % 20 == 0 || rHit)
                Debug($"[结算] 重新挑战({(_settlePhase == 1 ? "领奖后" : "不领奖")}) 命中={rHit}({_retryHitCount}/2帧) 得分 {rsc:F3} 等待={_retryNoHitFrames}帧");
            if (_retryHitCount >= 2)
                return OnRetryChallenge(rlx, rly, rsc, roi);
            return 150;
        }

        /// <summary>识别到重新挑战：计一次完成 → 判断运行次数 → 点击重新挑战重新开始运行，或停止。</summary>
        private int OnRetryChallenge(int lx, int ly, double score, int[] roi)
        {
            if (!_settleCounted)
            {
                _settleCounted = true;
                SetRunCount(_runCount + 1);
            }
            bool reached = RunLimit > 0 && _runCount >= RunLimit;
            if (reached)
            {
                Info($"[结算] 识别到 重新挑战 RetryChallenge（得分 {score:F3}）但运行次数已达 {_runCount}/{RunLimit} → 不点重新挑战 → 停止");
                SetStatus(ActivityStatus.Completed, $"已完成 {_runCount}/{RunLimit} 次挑战 → 停止");
                _stage = WorkshopStage.Done;
                return 300;
            }
            string limitNote = RunLimit <= 0 ? "无限循环" : $"上限 {RunLimit} 次";
            Info($"[结算] 识别到 重新挑战 RetryChallenge（得分 {score:F3}）→ 点击命中中心 ({lx},{ly}) → 重新开始运行（已完成 {_runCount} 次，{limitNote}）");
            ClickCenter(new[] { lx, ly, lx, ly }, "结算·重新挑战");
            _stage = WorkshopStage.Entry;
            return 800;
        }

        /// <summary>通用模板匹配：在 ROI（外扩 pad）内匹配模板（先彩色后灰度），返回命中中心、最高分与是否 ≥ thr。</summary>
        private bool TryMatchTpl(Mat frame, string key, int[] roi, double thr, out int lx, out int ly, out double best, int pad = 14)
        {
            lx = ly = 0; best = 0;
            if (frame == null || frame.Empty() || roi == null || roi.Length < 4) return false;
            var colorTpls = _templates.GetColor(key);
            var grayTpls = _templates.Get(key);
            if (colorTpls.Count == 0 && grayTpls.Count == 0) return false;
            int x1 = Math.Max(0, roi[0] - pad), y1 = Math.Max(0, roi[1] - pad);
            int x2 = Math.Min(frame.Width, roi[2] + pad), y2 = Math.Min(frame.Height, roi[3] + pad);
            int w = x2 - x1, h = y2 - y1;
            if (w <= 4 || h <= 4) return false;
            using (var searchColor = new Mat(frame, new Rect(x1, y1, w, h)))
            {
                foreach (var tpl in colorTpls)
                {
                    if (tpl.Channels() != searchColor.Channels()) continue;
                    if (tpl.Width > searchColor.Width || tpl.Height > searchColor.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(searchColor, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                    if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
                }
            }
            if (best < thr && grayTpls.Count > 0 && frame.Channels() > 1)
            {
                // 只把 ROI 裁剪块转灰度（原实现每帧整张 1920x1080 转灰度，浪费几十毫秒）
                using var roiColor = new Mat(frame, new Rect(x1, y1, w, h));
                using var searchGray = new Mat();
                Cv2.CvtColor(roiColor, searchGray, ColorConversionCodes.BGR2GRAY);
                foreach (var tpl in grayTpls)
                {
                    if (tpl.Channels() != 1) continue;
                    if (tpl.Width > searchGray.Width || tpl.Height > searchGray.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(searchGray, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                    if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
                }
            }
            return best >= thr;
        }

        /// <summary>BusinessCompleted_Image（时间结束后页面顶部）只在状态变化时写日志：命中 INFO，消失 DEBUG；不做任何点击/按键/流程判定。</summary>
        private void ProbeBusinessCompleted(Mat frame)
        {
            bool hit = TryMatchTpl(frame, "BusinessCompleted_Image", new[] { 883, 179, 1026, 226 }, 0.80, out int lx, out int ly, out double score);
            int state = hit ? 1 : 0;
            if (state == _bizCompletedLastState) return;
            _bizCompletedLastState = state;
            if (hit)
                Info($"[识别] 识别到 BusinessCompleted_Image（得分 {score:F3} @({lx},{ly})）→ 时间结束/结算页顶部完成标识出现（仅记录，不点击不按键）");
            else
                Debug($"[识别] BusinessCompleted_Image 未命中（最高分 {score:F3} < 0.80）→ 不在结算页");
        }
        /// <summary>在指定 ROI（外扩 pad）内匹配 RetryChallenge 模板（彩色+灰度），返回命中中心与最高分。</summary>
        private bool TryRetryChallengeHit(Mat frame, int[] roi, out int lx, out int ly, out double best)
        {
            lx = ly = 0; best = 0;
            if (frame == null || frame.Empty() || roi == null || roi.Length < 4) return false;
            var colorTpls = _templates.GetColor("RetryChallenge");
            var grayTpls = _templates.Get("RetryChallenge");
            if (colorTpls.Count == 0 && grayTpls.Count == 0)
            { Debug("[结算] 没识别到：RetryChallenge 模板未加载（图集缺 RetryChallenge_btu）"); return false; }
            const int pad = 10;
            int x1 = Math.Max(0, roi[0] - pad), y1 = Math.Max(0, roi[1] - pad);
            int x2 = Math.Min(frame.Width, roi[2] + pad), y2 = Math.Min(frame.Height, roi[3] + pad);
            int w = x2 - x1, h = y2 - y1;
            if (w <= 4 || h <= 4) return false;
            using var searchColor = new Mat(frame, new Rect(x1, y1, w, h));
            foreach (var tpl in colorTpls)
            {
                if (tpl.Channels() != searchColor.Channels()) continue;
                if (tpl.Width > searchColor.Width || tpl.Height > searchColor.Height) continue;
                using var res = new Mat();
                Cv2.MatchTemplate(searchColor, tpl, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
            }
            if (best < 0.80 && grayTpls.Count > 0 && frame.Channels() > 1)
            {
                // 只把 ROI 裁剪块转灰度（原实现每帧整张 1920x1080 转灰度，浪费几十毫秒）
                using var roiColor = new Mat(frame, new Rect(x1, y1, w, h));
                using var searchGray = new Mat();
                Cv2.CvtColor(roiColor, searchGray, ColorConversionCodes.BGR2GRAY);
                foreach (var tpl in grayTpls)
                {
                    if (tpl.Channels() != 1) continue;
                    if (tpl.Width > searchGray.Width || tpl.Height > searchGray.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(searchGray, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                    if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
                }
            }
            return best >= 0.80;
        }

        /// <summary>结算页识别：在领取奖励按钮 ROI [1246,961,1347,1015]（外扩 40）内匹配 ClaimReward 模板（图集 ClaimReward_btu），彩色+灰度都试。</summary>
        private bool TrySettlementHit(Mat frame, out int lx, out int ly, out double best)
        {
            lx = ly = 0; best = 0;
            if (frame == null || frame.Empty()) return false;
            var colorTpls = _templates.GetColor("ClaimReward");
            var grayTpls = _templates.Get("ClaimReward");
            if (colorTpls.Count == 0 && grayTpls.Count == 0)
            { Debug("[结算] 没识别到：ClaimReward 模板未加载（图集缺 ClaimReward_btu）"); return false; }
            const int rx1 = 1246, ry1 = 961, rx2 = 1347, ry2 = 1015, pad = 40;
            int x1 = Math.Max(0, rx1 - pad), y1 = Math.Max(0, ry1 - pad);
            int x2 = Math.Min(frame.Width, rx2 + pad), y2 = Math.Min(frame.Height, ry2 + pad);
            int w = x2 - x1, h = y2 - y1;
            if (w <= 4 || h <= 4) return false;
            using var searchColor = new Mat(frame, new Rect(x1, y1, w, h));
            foreach (var tpl in colorTpls)
            {
                if (tpl.Channels() != searchColor.Channels()) continue;
                if (tpl.Width > searchColor.Width || tpl.Height > searchColor.Height) continue;
                using var res = new Mat();
                Cv2.MatchTemplate(searchColor, tpl, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
            }
            if (best >= 0.80) return true;
            if (grayTpls.Count > 0 && frame.Channels() > 1)
            {
                // 只把 ROI 裁剪块转灰度（原实现每帧整张 1920x1080 转灰度，浪费几十毫秒）
                using var roiColor = new Mat(frame, new Rect(x1, y1, w, h));
                using var searchGray = new Mat();
                Cv2.CvtColor(roiColor, searchGray, ColorConversionCodes.BGR2GRAY);
                foreach (var tpl in grayTpls)
                {
                    if (tpl.Channels() != 1) continue;
                    if (tpl.Width > searchGray.Width || tpl.Height > searchGray.Height) continue;
                    using var res = new Mat();
                    Cv2.MatchTemplate(searchGray, tpl, res, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out Point loc);
                    if (maxVal > best) { best = maxVal; lx = x1 + loc.X + tpl.Width / 2; ly = y1 + loc.Y + tpl.Height / 2; }
                }
            }
            return best >= 0.80;
        }

        /// <summary>订单栏第一位是否为"完成卡片"（finish_cup_Tea：上一杯已交付的咖啡杯+This is delicious!）。</summary>
        private bool FinishCupHit(Mat frame)
        {
            if (frame == null || frame.Empty()) return false;
            var tpls = _templates.GetColor("finish_cup_Tea");
            if (tpls.Count == 0) tpls = _templates.Get("finish_cup_Tea");
            if (tpls.Count == 0) return false;
            int x1 = 130, y1 = 190;
            int w = Math.Min(470, frame.Width - x1), h = Math.Min(180, frame.Height - y1);
            if (w <= 4 || h <= 4) return false;
            using var search = new Mat(frame, new Rect(x1, y1, w, h));
            foreach (var tpl in tpls)
            {
                if (tpl.Width > search.Width || tpl.Height > search.Height) continue;
                using var res = new Mat();
                Cv2.MatchTemplate(search, tpl, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out _);
                if (maxVal >= 0.80) return true;
            }
            return false;
        }

        private void ClickCenter(int[] rect, string action)
        {
            if (rect == null || rect.Length < 4) return;
            int lx = (rect[0] + rect[2]) / 2, ly = (rect[1] + rect[3]) / 2;
            if (_input.DryRun)
            {
                Info($"[dry-run] 识别到 {action} → 将点击 逻辑({lx},{ly})（空跑不碰鼠标）");
                return;
            }
            _input.ClickLogical(lx, ly, phys =>
                Info($"识别到 {action} → 点击 逻辑({lx},{ly}) 实际({phys.Px},{phys.Py})"));
        }

        private void PressNext()
        {
            if (_input.DryRun)
            {
                Info("[dry-run] 选完 → 将按空格进入下一步（空跑不碰键盘）");
                return;
            }
            // 两次"下一步"至少隔 NextPressMinGapMs：实测 50ms 连按，第二次会被动画锁吞掉，页面停在配料页，
            // 后续控火/打发探测就全程"无条"，白等 5 秒。
            var gap = (DateTime.UtcNow - _lastPressNextUtc).TotalMilliseconds;
            if (gap < NextPressMinGapMs) Thread.Sleep(NextPressMinGapMs - (int)gap);
            _lastPressNextUtc = DateTime.UtcNow;
            if (_input.PressSpace(() => Info("[输入] 选完 → 按空格 进入下一步")))
                return;
            Debug("[输入] 空格未发出（无窗口句柄），下一步未执行");
        }

        /// <summary>按空格翻页后轮询最新帧，等目标页标题出现（最长 timeoutMs）；只记录 DEBUG，不刷 INFO。</summary>
        private bool WaitForPage(bool wantSecondPage, int timeoutMs = 2500)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                using var f = _automation.GetLatestFrame();
                if (f != null && !f.Empty())
                {
                    bool ok = wantSecondPage
                        ? IsAddinsPage(f, _templates)
                        : IsBeanCupPage(f, _templates);
                    if (ok)
                    {
                        Debug($"[流程] 翻页确认：{(wantSecondPage ? "第二页(基础配料选择)" : "第一页(咖啡豆&杯型)")} 标题已出现（{sw.ElapsedMilliseconds}ms）");
                        return true;
                    }
                }
                Thread.Sleep(60);
            }
            Debug($"[流程] 按空格后 {timeoutMs}ms 内没等到{(wantSecondPage ? "第二页(基础配料选择)" : "第一页(咖啡豆&杯型)")}标题 → 按当前画面继续");
            return false;
        }

        /// <summary>点重置↺（坐标优先用标定的 Click 点，退化到矩形中心）。</summary>
        private void ClickResetButton(string action)
        {
            var reset = RoiCatalog.Roi.ResetButton;
            if (reset.Click != null && reset.Click.Length >= 2)
                ClickCenter(new[] { reset.Click[0], reset.Click[1], reset.Click[0], reset.Click[1] }, action);
            else
                ClickCenter(reset.Rect, action);
        }

        /// <summary>把标定框外扩 pad 像素（并夹进画面），用作找图的搜索区。</summary>
        private static Rect AroundRect(int[] rect, Mat frame, int pad)
        {
            int x1 = Math.Max(0, rect[0] - pad), y1 = Math.Max(0, rect[1] - pad);
            int x2 = Math.Min(frame.Width, rect[2] + pad), y2 = Math.Min(frame.Height, rect[3] + pad);
            return new Rect(x1, y1, Math.Max(8, x2 - x1), Math.Max(8, y2 - y1));
        }

        /// <summary>
        /// 归位两步走（2026-12-15 用户标定）：
        ///   ① 点重置↺（找图命中 ≥0.80 才点）；
        ///   ② 重置后必然弹出「重新制作」→ 找图命中 ≥0.80 才点它中心，这才真正回到第一位客人。
        /// 只点重置不点重新制作，会一直停在弹窗上，状态机却以为已经回豆杯页。
        /// 收严理由（2026-12-19）：全天 16 条归位找图记录得分全是 0.24~0.38（0 次成功命中），
        /// 之前命中不了就按标定中心硬点——但归位几乎都是在「按钮不在画面上」的失败现场触发的，
        /// 标定中心在那些画面上什么都没有，白点还可能误触别的按钮。现在只有模板/配置真缺失才走标定中心，
        /// 按钮不在画面上就什么都不点；归位不成功由调用方的重试计数（_beanPageRetry / _verifyFailRounds）兜底报错停。
        /// </summary>
        private void ClickResetAndRemake(string action)
        {
            // ① 重置↺
            var reset = RoiCatalog.Roi.ResetButton;
            bool clickedReset = false;
            bool resetFallback = false;   // 仅"配置/模板缺项"才允许标定中心兜底；识别低分不等于缺项，不兜底
            using (var frame = _automation.GetLatestFrame())
            {
                if (frame != null && !frame.Empty())
                {
                    var tpls = _templates.Get("Reset");
                    var roi = reset.Rect != null && reset.Rect.Length >= 4 ? AroundRect(reset.Rect, frame, 60) : (Rect?)null;
                    if (tpls.Count == 0)
                    {
                        resetFallback = true;
                        Debug("[找图] 重置↺：图集里没有 Reset 模板 → 走标定中心");
                    }
                    else if (roi == null)
                    {
                        resetFallback = true;
                        Debug("[找图] 重置↺：roi.resetButton.rect 缺失 → 走标定中心");
                    }
                    else if (PanelVerificationService.LocateInFrame(frame, tpls, false, roi.Value, out var rr, out double sc, out double sca))
                    {
                        Debug($"[找图] 重置↺：得分 {sc:F3} @尺度 {sca:F2} 框=({rr[0]},{rr[1]})-({rr[2]},{rr[3]})");
                        if (sc >= 0.80) { ClickCenter(rr, action + "·重置↺"); clickedReset = true; }
                        else Debug($"[找图] 重置↺ 得分 {sc:F3} < 0.80 → 按钮不在画面上，不点（避免乱点）");
                    }
                    else Debug("[找图] 重置↺：搜索区里没找到（按钮不在画面上）→ 不点");
                }
            }
            if (!clickedReset && resetFallback)
            {
                Debug("[找图] 重置↺：模板/配置缺项 → 按标定中心兜底");
                ClickResetButton(action + "·重置↺");
                clickedReset = true;
            }
            if (!clickedReset)
            {
                Debug($"[流程] {action}：重置↺ 没点到 → 不再处理「重新制作」");
                return;
            }

            // ② 重新制作
            Thread.Sleep(350);
            var rem = RoiCatalog.Roi.RemakeButton;
            bool clickedRemake = false;
            bool remFallback = false;
            using (var frame2 = _automation.GetLatestFrame())
            {
                if (frame2 != null && !frame2.Empty())
                {
                    var tpls2 = _templates.Get("Remake");
                    var roi2 = rem.Rect != null && rem.Rect.Length >= 4 ? AroundRect(rem.Rect, frame2, 70) : (Rect?)null;
                    if (tpls2.Count == 0)
                    {
                        remFallback = true;
                        Debug("[找图] 重新制作：图集里没有 Remake 模板 → 走标定中心");
                    }
                    else if (roi2 == null)
                    {
                        remFallback = true;
                        Debug("[找图] 重新制作：roi.remakeButton.rect 缺失 → 走标定中心");
                    }
                    else if (PanelVerificationService.LocateInFrame(frame2, tpls2, false, roi2.Value, out var r2, out double sc2, out double sca2))
                    {
                        Debug($"[找图] 重新制作：得分 {sc2:F3} @尺度 {sca2:F2} 框=({r2[0]},{r2[1]})-({r2[2]},{r2[3]})");
                        if (sc2 >= 0.80) { ClickCenter(r2, "重新制作·回第一位客人"); clickedRemake = true; }
                        else Debug($"[找图] 重新制作 得分 {sc2:F3} < 0.80 → 按钮不在画面上，不点（避免乱点）");
                    }
                    else Debug("[找图] 重新制作：搜索区里没找到（按钮不在画面上）→ 不点");
                }
            }
            if (!clickedRemake && remFallback && rem.Rect != null && rem.Rect.Length >= 4)
            {
                Debug($"[流程] 重新制作：模板/配置缺项 → 按标定中心兜底点 ({rem.Click?[0]},{rem.Click?[1]})");
                ClickCenter(rem.Rect, "重新制作·回第一位客人");
            }
            Thread.Sleep(300);
        }

        /// <summary>
        /// 回豆杯第一页：点重置↺ 清选中/回页，冷却后重读订单。
        /// 不按空格——空格单向，只会把页面推得更远（豆杯页→配料页→制作页）。
        /// </summary>
        private int ReturnToBeanPage(string reason)
        {
            Info($"[流程] {reason} → 重置↺ + 重新制作 回第一位客人，等画面稳定后重读");
            ClickResetAndRemake("归位");
            _currentDemand = null;
            _stableCount = 0; _lastSig = null;
            _qteEntered = false; _qteWatchMs = 0;
            _qteProbeFrames = 0;
            ResetFrothState();
            _heat.EndSession("重置↺归位", Info);
            _readNotBefore = DateTime.UtcNow.AddMilliseconds(ResetCooldownMs);
            _stage = WorkshopStage.ReadingOrder;
            return 400;
        }

        /// <summary>
        /// 找图点击一个面板选项：先在制作面板区域模板匹配找到图标，再点它的实测中心。
        /// 找不到（或分数 &lt; LocateMinScore）就返回 false、不点——固定坐标点空会落到别的按钮上，
        /// 那才是"点错了就开始乱点"的来源。只有模板文件缺失时才退回 roi.json 标定框（并打警告）。
        /// </summary>
        private bool ClickPanelItem(string tplKey, int[]? fallbackRect, string action, string? selectedKey = null)
        {
            // 一次没匹配上不立刻判死，隔 150ms 重新拿最新帧再匹配，最多 3 次；
            // 只有连续 3 次（每次都是新帧的全尺度扫描）都低于阈值才判“没识别到”。
            const int maxAttempts = 3;
            bool found = false; int[] rect = Array.Empty<int>(); double score = 0, scale = 0;
            PanelVerificationService.LocateOutcome outcome = PanelVerificationService.LocateOutcome.NotMatched;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                found = _verify.TryLocateItem(tplKey, out rect, out score, out scale, out outcome);
                if (found && score >= PanelVerificationService.PanelClickThreshold) break;
                if (outcome == PanelVerificationService.LocateOutcome.TemplateMissing) break; // 模板缺失重试没意义
                Debug($"[找图] {tplKey} 第 {attempt}/{maxAttempts} 次未达阈值：最高分 {score:F3} @尺度 {scale:F2}（阈值 {PanelVerificationService.PanelClickThreshold:F2}，原因={outcome}）");
                if (attempt < maxAttempts) Thread.Sleep(150);
            }
            if (found && score >= PanelVerificationService.PanelClickThreshold)
            {
                Debug($"[找图] {tplKey}：最高分 {score:F3} @尺度 {scale:F2} 框=({rect[0]},{rect[1]})-({rect[2]},{rect[3]})（阈值 {PanelVerificationService.PanelClickThreshold:F2}）");

                // 点击点 = 找图命中框中心；认账搜索窗 = 以该中心套用标定格的尺寸（选中圈画在格子右上角，
                // 图标框比格子小，直接用图标框会漏掉圈）。标定框只用来定"窗多大"，不用来定"点哪儿"。
                int[] verify = rect;
                if (fallbackRect != null && fallbackRect.Length >= 4)
                {
                    int cw = Math.Max(fallbackRect[2] - fallbackRect[0], rect[2] - rect[0]);
                    int ch = Math.Max(fallbackRect[3] - fallbackRect[1], rect[3] - rect[1]);
                    int ccx = (rect[0] + rect[2]) / 2, ccy = (rect[1] + rect[3]) / 2;
                    verify = new[] { ccx - cw / 2, ccy - ch / 2, ccx + cw / 2, ccy + ch / 2 };
                }
                // 点击点 = 找图命中框中心的实测坐标（不是 roi.json 固定坐标）；用的就是这个中心，不信固定点。
                int clickX = (rect[0] + rect[2]) / 2, clickY = (rect[1] + rect[3]) / 2;
                Info($"[找图] 点击点取命中框中心 ({clickX},{clickY})（框 ({rect[0]},{rect[1]})-({rect[2]},{rect[3]})）");
                return _verify.ClickAndVerify(verify, action, selectedKey: selectedKey, clickPoint: (clickX, clickY));
            }

            if (outcome == PanelVerificationService.LocateOutcome.TemplateMissing)
            {
                // 只有「图集确实没有该键」才允许退回标定框；空帧/未匹配一律不点
                if (fallbackRect != null && fallbackRect.Length >= 4)
                {
                    Debug($"[找图] 模板 {tplKey} 缺失（图集未加载该键）→ 退回 roi.json 标定框点 {action}（注意：这是固定坐标兜底）");
                    return _verify.ClickAndVerify(fallbackRect, action, selectedKey: selectedKey);
                }
                Debug($"[找图] 没识别到 {action}：模板 {tplKey} 缺失且无标定框 → 判失败，不点击");
                return false;
            }
            if (outcome == PanelVerificationService.LocateOutcome.EmptyFrame)
            {
                Debug($"[找图] 没识别到 {action}：截图引擎暂无最新帧（空帧）→ 不点击，不退回固定坐标");
                return false;
            }
            if (found)
            {
                Debug($"[找图] 没识别到 {action}：模板 {tplKey} 最高分 {score:F3} < {PanelVerificationService.PanelClickThreshold:F2} → 不点击（避免乱点）");
                return false;
            }
            Debug($"[找图] 没识别到 {action}：模板 {tplKey} 在搜索区所有尺度均未匹配（未匹配）→ 不点击（避免乱点）");
            return false;
        }

        private bool ClickBeanCupVerified(CoffeeOrderDemand d)
        {
            var a = RoiCatalog.Roi.PanelA;
            string? beanKey = null; int[]? beanRect = null;
            if (d.BeanId != 0)
            {
                beanKey = BeanKeyById(d.BeanId);
                beanRect = a.Beans.TryGetValue(beanKey, out var br) ? br : null;
                if (!ClickPanelItem("bean_" + beanKey, beanRect, "豆 " + beanKey)) return false;
            }
            if (d.CupId != 0)
            {
                // 优先确认咖啡豆：点杯之前再看一眼豆的选中圈，豆没选中就不允许点杯。
                if (beanRect != null)
                {
                    if (!_verify.IsSelectedNow(beanRect, "1yixuanzhong"))
                    {
                        Debug($"[流程] 点杯前复查：豆 {beanKey} 选中圈不在了 → 先补点豆，不点杯");
                        if (!ClickPanelItem("bean_" + beanKey, beanRect, "豆 " + beanKey)) return false;
                        if (!_verify.IsSelectedNow(beanRect, "1yixuanzhong"))
                        {
                            Debug($"[流程] 点杯前复查：豆 {beanKey} 仍未选中 → 放弃点杯（不乱点）");
                            return false;
                        }
                    }
                    Debug($"[流程] 点杯前复查：豆 {beanKey} 选中圈确认仍在 → 可以点杯");
                }
                var key = d.CupId switch { 1 => "small", 2 => "medium", 3 => "large", _ => "small" };
                var rect = a.Cups.TryGetValue(key, out var cr) ? cr : null;
                if (rect == null) Debug($"[主循环] 杯面板标定框缺失 key={key}（panelA.cups 未配）→ 只走找图");
                if (!ClickPanelItem("cup_" + key, rect, "杯 " + key)) return false;
            }
            return true;
        }

        private bool ClickAddinsVerified(CoffeeOrderDemand d)
        {
            var b = RoiCatalog.Roi.PanelB;
            foreach (int id in d.AddInsIds)
            {
                int[]? rect;
                string name;
                string tplKey;
                switch (id)
                {
                    case 33630001: name = "奶"; tplKey = "addins_milk"; rect = b.Base.TryGetValue("milk", out var m) ? m : null; break;
                    case 33630002: name = "冰"; tplKey = "addins_ice"; rect = b.Base.TryGetValue("ice", out var i) ? i : null; break;
                    case 33630007: name = "热水"; tplKey = "addins_hotwater"; rect = b.Base.TryGetValue("hotwater", out var h) ? h : null; break;
                    case 33630003: name = "香草"; tplKey = "addins_vanilla"; rect = b.Syrup.TryGetValue("vanilla", out var v) ? v : null; break;
                    case 33630004: name = "榛果"; tplKey = "addins_hazelnut"; rect = b.Syrup.TryGetValue("hazelnut", out var hz) ? hz : null; break;
                    case 33630005: name = "焦糖"; tplKey = "addins_caramel"; rect = b.Syrup.TryGetValue("caramel", out var c) ? c : null; break;
                    case 33630008: name = "奶盖"; tplKey = "addins_snowcap"; rect = b.Snowcap; break;
                    default: name = "未知配料" + id; tplKey = ""; rect = null; break;
                }
                if (rect == null && string.IsNullOrEmpty(tplKey)) { Debug($"[主循环] 没识别到配料坐标 id={id}（{name}）"); return false; }
                string selKey = (id == 33630001 || id == 33630002 || id == 33630007) ? "yes" : "1yixuanzhong";
                if (!ClickPanelItem(tplKey, rect, "配料 " + name, selKey)) return false;
            }
            return true;
        }

        /// <summary>配料认账/找图失败：累计连续失败轮数，达到上限报错停止，否则重置本单重做。</summary>
        private void HandleAddinsFailure(string reason)
        {
            _verifyFailRounds++;
            if (_verifyFailRounds >= MaxVerifyFailRounds)
            {
                SetStatus(ActivityStatus.Error, $"连续 {_verifyFailRounds} 次配料认账未过（{reason}）→ 停止，请检查画面");
                _stage = WorkshopStage.Done;
                return;
            }
            ResetRound($"{reason}（第 {_verifyFailRounds}/{MaxVerifyFailRounds} 轮）");
        }

        private void ResetRound(string reason = "亮灯回执失败")
        {
            Info($"[认账] {reason} → 重置↺ + 重新制作，本单重做（零成本，只扣奖励）");
            ClickResetAndRemake("本单重做");
            _currentDemand = null;
            _stableCount = 0; _lastSig = null;
            _qteEntered = false; _qteWatchMs = 0;
            _qteProbeFrames = 0;
            _beanPageRetry = 0;
            _heat.EndSession("本单重置↺", Info);
            // 重置后订单栏要刷新：冷却 700ms 再解析，否则读到滑入过渡帧（三张豆模板全 0.33~0.37）被全拒收。
            _readNotBefore = DateTime.UtcNow.AddMilliseconds(ResetCooldownMs);
            _stage = WorkshopStage.ReadingOrder;
        }

        private static string BeanKeyById(int id) => id switch
        {
            33620001 => "fruit",
            33620003 => "wood",
            33620005 => "wine",
            _ => "fruit"
        };

        private void SetStatus(ActivityStatus status, string message)
        {
            _status = status;
            Info(message);
            StatusChanged?.Invoke(status, message);
        }
    }
}
