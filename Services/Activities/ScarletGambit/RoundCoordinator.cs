using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    /// <summary>
    /// 一次自动出牌的流程编排（应用服务）：
    /// 等待稳定 → 同步回合状态 → 识别手牌（低置信度重截）→ 生成不可变快照+版本号 →
    /// 只调用一次 PlayStrategyFacade → 执行前校验 → CardId 映射最新坐标执行 →
    /// 等待结果并对账（确定性候选预测≠实际则暂停并全量重扫）→ 未过线等待补牌进入下一循环 / 已过线立即结束。
    /// 手牌识别器不直接调用策略，识别、策略、执行都可分别替换与测试。
    /// </summary>
    public sealed class RoundCoordinator
    {
        private readonly IScarletConfigRepository _configRepo;
        private readonly PlayStrategyFacade _facade;
        private readonly IScarletHandCardRecognizer _handRecognizer;
        private readonly IPlayCardExecutor _playExecutor;
        private readonly IGameStateReader _stateReader;
        private readonly IScarletStabilityWaiter _stabilityWaiter;
        private readonly IScarletDiscardExecutor? _discardExecutor;
        private readonly ScarletCoordinatorOptions _options;
        private readonly ScarletScoreCalculator _calculator;
        private readonly ScarletSealAutomationService? _sealAutomation;
        private readonly ScarletRunStateService _runState;
        private int _discardsUsedInRound;
        private bool _sealSkippedForRound;
        // 行星牌带来的牌型等级属于整局成长，回合间重置账本时不能丢；只有重新挑战开新局才清零。
        private readonly Dictionary<HandType, int> _runHandLevels = ScarletGameState.CreateDefaultHandLevels();

        private readonly List<DecisionTraceRecord> _decisionHistory = new();
        private readonly object _historyLock = new();

        private volatile bool _paused;
        private TaskCompletionSource<bool> _resumeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ScarletAutomationState _state = ScarletAutomationState.Idle;
        private PlayDecision? _lastDecision;
        private string _lastDecisionSummary = string.Empty;
        private string _lastHandText = string.Empty;
        private string _lastReachabilityText = string.Empty;

        public RoundCoordinator(
            IScarletConfigRepository configRepository,
            PlayStrategyFacade facade,
            IScarletHandCardRecognizer handRecognizer,
            IPlayCardExecutor playExecutor,
            IGameStateReader stateReader,
            IScarletStabilityWaiter stabilityWaiter,
            ScarletCoordinatorOptions? options = null,
            IScarletDiscardExecutor? discardExecutor = null,
            ScarletSealAutomationService? sealAutomation = null,
            ScarletRunStateService? runState = null)
        {
            _configRepo = configRepository ?? throw new ArgumentNullException(nameof(configRepository));
            _facade = facade ?? throw new ArgumentNullException(nameof(facade));
            _handRecognizer = handRecognizer ?? throw new ArgumentNullException(nameof(handRecognizer));
            _playExecutor = playExecutor ?? throw new ArgumentNullException(nameof(playExecutor));
            _stateReader = stateReader ?? throw new ArgumentNullException(nameof(stateReader));
            _stabilityWaiter = stabilityWaiter ?? throw new ArgumentNullException(nameof(stabilityWaiter));
            _discardExecutor = discardExecutor;
            _options = options ?? new ScarletCoordinatorOptions();
            _calculator = new ScarletScoreCalculator(_configRepo.Current);
            _sealAutomation = sealAutomation;
            _runState = runState ?? new ScarletRunStateService();
            _runState.SetHandLevels(_runHandLevels, _configRepo.Current);
        }

        public ScarletLedger Ledger { get; } = new();
        public ScarletRunStateService RunState => _runState;
        public ScarletAutomationState State => _state;
        public bool IsPaused => _paused;
        public PlayDecision? LastDecision => _lastDecision;
        public IReadOnlyList<string> LastOwnedJokerNames { get; private set; } = Array.Empty<string>();
        public ScarletCoordinatorOptions Options => _options;

        public IReadOnlyList<DecisionTraceRecord> DecisionHistory
        {
            get { lock (_historyLock) return _decisionHistory.ToList(); }
        }

        public event Action<ScarletAutomationState>? StateChanged;
        public event Action<ScarletAutomationLogEntry>? LogEmitted;
        public event Action<PlayDecision>? DecisionMade;
        public event Action<DecisionTraceRecord>? DecisionCompleted;
        public event Action<ScarletRoundSnapshot>? RoundUpdated;

        public void Pause()
        {
            if (_state != ScarletAutomationState.Running) return;
            _paused = true;
            _resumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            SetState(ScarletAutomationState.Paused);
        }

        public void Resume()
        {
            _paused = false;
            _resumeTcs.TrySetResult(true);
            if (_state == ScarletAutomationState.Paused)
                SetState(ScarletAutomationState.Running);
        }

        public void Stop()
        {
            _paused = false;
            _resumeTcs.TrySetResult(true);
            if (_state is ScarletAutomationState.Running or ScarletAutomationState.Paused)
                SetState(ScarletAutomationState.Stopped);
        }

        public void Reset()
        {
            _paused = false;
            _resumeTcs.TrySetResult(true);
            lock (_historyLock) _decisionHistory.Clear();
            Ledger.Reset();
            _discardsUsedInRound = 0;
            _sealSkippedForRound = false;
            _lastDecision = null;
            _lastDecisionSummary = string.Empty;
            _lastHandText = string.Empty;
            _lastReachabilityText = string.Empty;
            SetState(ScarletAutomationState.Idle);
            RaiseRoundUpdated();
        }

        /// <summary>重新挑战/开新局时清除整局牌型等级成长，避免上一局的行星牌升级带入新局。</summary>
        public void ResetRunProgress()
        {
            foreach (var key in _runHandLevels.Keys.ToList())
                _runHandLevels[key] = 1;
            _runState.ResetRun();
            _runState.SetHandLevels(_runHandLevels, _configRepo.Current);
            if (Ledger.State != null)
            {
                foreach (var key in _runHandLevels.Keys.ToList())
                    Ledger.State.HandLevels[key] = 1;
            }
        }

        /// <summary>记录一次行星牌购买带来的牌型升级，并立刻同步到当前回合账本。</summary>
        public void RecordRunPurchase(ScarletBuffEntry? buff, string fallbackName, int price, int? roundNumber,
            HandType? upgradedType = null)
        {
            _runState.RecordPurchase(buff, fallbackName, price, roundNumber, _configRepo.Current, upgradedType);
            var last = _runState.Purchases.LastOrDefault();
            if (last != null)
                EmitLog("INFO", $"购买记录：整局第 {last.RunPurchaseIndex} 次（本店第 {last.ShopPurchaseIndex} 次）" +
                                $"{(last.IsRedSeal ? "红色火漆" : last.CategoryName)}·{last.Name} {last.Price}金" +
                                (string.IsNullOrEmpty(last.TargetHandTypeName) ? string.Empty : $" → {last.TargetHandTypeName}升级") +
                                $"；当前主牌型={(_runState.FocusHandType.HasValue ? ScarletCardText.GetHandTypeName(_runState.FocusHandType.Value) : "未定")}");
        }

        /// <summary>记录一次行星牌购买带来的牌型升级，并立刻同步到当前回合账本。</summary>
        public void UpgradeRunHandLevel(HandType type, string sourceName)
        {
            int next = (_runHandLevels.TryGetValue(type, out int lv) ? lv : 1) + 1;
            _runHandLevels[type] = next;
            _runState.SetHandLevels(_runHandLevels, _configRepo.Current);
            if (Ledger.State != null)
            {
                Ledger.State.HandLevels[type] = next;
                Ledger.BumpVersion();
            }
            EmitLog("INFO", $"行星牌升级：{sourceName} → {ScarletCardText.GetHandTypeName(type)} Lv{next}");
        }

        private void SyncRunHandLevelsFromUi(IReadOnlyDictionary<HandType, int> levels)
        {
            bool changed = false;
            foreach (var kv in levels)
            {
                if (kv.Value <= 0) continue;
                if (!_runHandLevels.TryGetValue(kv.Key, out int old) || old != kv.Value)
                {
                    _runHandLevels[kv.Key] = kv.Value;
                    changed = true;
                }
            }
            if (changed)
                EmitLog("INFO", $"从牌型面板同步实际等级：{FormatRunHandLevels()}");
            _runState.SetHandLevels(_runHandLevels, _configRepo.Current);
        }

        private void ApplyRunHandLevels(ScarletGameState state)
        {
            foreach (var kv in _runHandLevels)
                state.HandLevels[kv.Key] = kv.Value;
        }

        private string FormatRunHandLevels()
        {
            var parts = _runHandLevels
                .Where(kv => kv.Value > 1)
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"{ScarletCardText.GetHandTypeName(kv.Key)}Lv{kv.Value}");
            return string.Join(",", parts);
        }

        public ScarletRoundSnapshot BuildSnapshot()
        {
            var config = _configRepo.Current;
            return new ScarletRoundSnapshot
            {
                FieldId = Ledger.FieldId,
                RoundIndex = Ledger.RoundIndex,
                TargetScore = Ledger.State.TargetScore,
                TotalScore = Ledger.State.TotalScore,
                NeedScore = Math.Max(0, Ledger.State.TargetScore - Ledger.State.TotalScore),
                HandsRemaining = Ledger.State.HandsRemaining,
                DiscardsRemaining = Ledger.State.DiscardsRemaining,
                EffectiveHandLimit = Ledger.ComputeEffectiveHandLimit(config),
                RoundWon = Ledger.RoundWon,
                RoundEnded = Ledger.RoundEnded,
                HandText = _lastHandText,
                ReachabilityText = _lastReachabilityText,
                LastDecisionSummary = _lastDecisionSummary,
                LastDecision = _lastDecision,
            };
        }

        /// <summary>自动出牌主循环：循环执行单步直到过线/回合结束/异常/取消。</summary>
        public async Task RunAsync(CancellationToken ct)
        {
            if (_state == ScarletAutomationState.Running) return;
            SetState(ScarletAutomationState.Running);

            try
            {
                int steps = 0;
                while (!ct.IsCancellationRequested && steps < Math.Max(1, _options.MaxStepsPerRun))
                {
                    await WaitIfPausedAsync(ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;

                    var decision = await RunSingleStepAsync(ct).ConfigureAwait(false);
                    if (decision == null)
                    {
                        // 非重试型终止：异常已置 Faulted，或回合已结束
                        if (_state == ScarletAutomationState.Faulted || Ledger.RoundEnded) break;
                        // 其他情况（如重试额度耗尽）由单步内部处理；继续下一轮保护性检查
                        if (_state != ScarletAutomationState.Running) break;
                        continue;
                    }

                    steps++;
                    if (Ledger.RoundEnded) break;
                }

                if (_state == ScarletAutomationState.Running)
                    SetState(Ledger.RoundEnded ? ScarletAutomationState.Completed : ScarletAutomationState.Stopped);
            }
            catch (OperationCanceledException)
            {
                SetState(ScarletAutomationState.Stopped);
            }
            catch (Exception ex)
            {
                EmitLog("ERROR", $"自动出牌流程异常：{ex.Message}");
                SetState(ScarletAutomationState.Faulted);
            }
        }

        /// <summary>
        /// 执行一轮闭环（识别→决策→校验→出牌→对账）。
        /// 返回本次完成对账的决策；返回 null 表示回合结束或发生异常并已停止。
        /// </summary>
        public async Task<PlayDecision?> RunSingleStepAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Ledger.RoundEnded)
            {
                if (Ledger.RoundWon) EmitLog("INFO", "本回合已过线胜利，不再执行后续出牌");
                return null;
            }

            int decisionRetries = 0;
            int notPlayableRetries = 0;
            int discardsThisStep = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var config = _configRepo.Current;

                // ── 1) 等待回合稳定 ──
                await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);

                // ── 2) 同步回合状态（回合切换/过场动画期间等待 HUD 可读）──
                var ui = await WaitStartupUiAsync(ct).ConfigureAwait(false);
                if (ui == null)
                {
                    EmitLog("ERROR", "界面状态读数置信度不足，停止自动操作");
                    SetState(ScarletAutomationState.Faulted);
                    return null;
                }

                if (ui.IsSettlementScreen)
                {
                    EmitLog("INFO", $"检测到结算/继续画面（{ui.RawText}），等待主流程点击继续");
                    return null;
                }

                SyncRound(ui, config, out bool roundEndedFromUi);
                if (roundEndedFromUi || Ledger.RoundEnded)
                {
                    EmitLog("INFO", Ledger.RoundWon ? "检测到本回合已过线胜利，结束自动出牌" : "检测到本回合已结束");
                    RaiseRoundUpdated();
                    SetState(ScarletAutomationState.Completed);
                    return null;
                }

                if (!ui.IsPlayable)
                {
                    notPlayableRetries++;
                    EmitLog("WARN", $"界面当前不可出牌（第 {notPlayableRetries}/{_options.MaxNotPlayableRetries} 次等待）");
                    if (notPlayableRetries > _options.MaxNotPlayableRetries)
                    {
                        EmitLog("ERROR", "界面长时间不可出牌，停止自动操作");
                        SetState(ScarletAutomationState.Faulted);
                        return null;
                    }
                    continue;
                }

                // ── 3) 识别手牌（低置信度重截，不交给策略）──
                var snapshot = await RecognizeWithRetryAsync(ct).ConfigureAwait(false);
                if (snapshot == null)
                {
                    EmitLog("ERROR", "手牌识别置信度不足，停止自动操作（不出牌）");
                    SetState(ScarletAutomationState.Faulted);
                    return null;
                }

                _lastHandText = snapshot.ToHandText();
                Ledger.ApplyHandSnapshot(snapshot.Cards.Select(c => c.ToCard()).ToList());

                // ── 4) 生成不可变快照 + 状态版本号 ──
                int effectiveLimit = Ledger.ComputeEffectiveHandLimit(config);
                if (snapshot.Cards.Count > effectiveLimit)
                    effectiveLimit = snapshot.Cards.Count;

                var ctx = PlayDecisionContext.Create(
                    config, Ledger.State, _facade.Options,
                    Ledger.FieldId, Ledger.RoundIndex, Ledger.StateVersion, effectiveLimit,
                    _runState.FocusHandType);

                // ── 5) 调用策略门面（唯一入口，只调用一次）──
                var sw = Stopwatch.StartNew();
                PlayDecision decision;
                try
                {
                    decision = _facade.Decide(ctx);
                }
                catch (Exception ex)
                {
                    EmitLog("ERROR", $"策略决策失败：{ex.Message}");
                    SetState(ScarletAutomationState.Faulted);
                    return null;
                }
                sw.Stop();

                decision.Trace!.RecognitionConfidence = snapshot.HandConfidence;
                decision.Trace.RecognitionRawText = snapshot.RawText;

                _lastDecision = decision;
                _lastReachabilityText = ScarletCardText.GetReachabilityText(decision.Reachability);
                _lastDecisionSummary =
                    $"{ScarletCardText.GetHandTypeName(decision.HandType)} [{string.Join(",", decision.SelectedCardIds)}] " +
                    $"期望 {decision.ExpectedScore:0.##}（{decision.MinScore:0.##}~{decision.MaxScore:0.##}） " +
                    $"过线概率 {decision.ClearProbability:P0} · {_lastReachabilityText}";
                DecisionMade?.Invoke(decision);

                EmitLog("INFO",
                    $"[决策] 候选 {decision.Trace.TotalCandidateCount} 个，耗时 {sw.ElapsedMilliseconds}ms；{_lastDecisionSummary}；{decision.Reason}");
                if (sw.ElapsedMilliseconds >= 20000)
                    EmitLog("WARN", $"决策耗时 {sw.ElapsedMilliseconds}ms 已接近/超过 20 秒操作倒计时");

                // ── 5.5) 火漆：只在能让这一手直接收尾时用；读不到就跳过，绝不阻塞出牌 ──
                bool sealAppliedThisStep = false;
                if (_options.AutoUseSeals && _sealAutomation != null
                    && !_sealSkippedForRound && !decision.ReachesTarget)
                {
                    try
                    {
                        var sealResult = await _sealAutomation.TryUseForFinishAsync(ctx, snapshot, decision, ct, EmitLog)
                            .ConfigureAwait(false);
                        if (sealResult.AppliedForFinish && sealResult.Plan != null && sealResult.Plan.ShouldUse)
                        {
                            foreach (var change in sealResult.Plan.Changes)
                                Ledger.ApplyCardModification(change.CardId, change.BuffType, change.Suit);

                            int effectiveLimitAfterSeal = Ledger.ComputeEffectiveHandLimit(config);
                            if (snapshot.Cards.Count > effectiveLimitAfterSeal)
                                effectiveLimitAfterSeal = snapshot.Cards.Count;
                            ctx = PlayDecisionContext.Create(
                                config, Ledger.State, _facade.Options,
                                Ledger.FieldId, Ledger.RoundIndex, Ledger.StateVersion, effectiveLimitAfterSeal,
                                _runState.FocusHandType);
                            decision = _facade.Decide(ctx);
                            if (decision.Trace != null)
                            {
                                decision.Trace.RecognitionConfidence = snapshot.HandConfidence;
                                decision.Trace.RecognitionRawText = snapshot.RawText;
                            }

                            _lastDecision = decision;
                            _lastReachabilityText = ScarletCardText.GetReachabilityText(decision.Reachability);
                            _lastDecisionSummary =
                                $"{ScarletCardText.GetHandTypeName(decision.HandType)} [{string.Join(",", decision.SelectedCardIds)}] " +
                                $"期望 {decision.ExpectedScore:0.##}（{decision.MinScore:0.##}~{decision.MaxScore:0.##}） " +
                                $"过线概率 {decision.ClearProbability:P0} · {_lastReachabilityText}";
                            DecisionMade?.Invoke(decision);
                            EmitLog("INFO",
                                $"[火漆] {sealResult.Message}；已按用印后的手牌重新决策：{_lastDecisionSummary}；{decision.Reason}");
                            sealAppliedThisStep = true;
                        }
                        else if (sealResult.Changed)
                        {
                            EmitLog("INFO", $"[火漆] {sealResult.Message}");
                            await Task.Delay(600, ct).ConfigureAwait(false);
                            await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
                            continue;
                        }
                        else if (!sealResult.Ready)
                        {
                            _sealSkippedForRound = true;
                            EmitLog("WARN", $"[火漆] {sealResult.Message}；本回合跳过火漆，继续正常出牌");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _sealSkippedForRound = true;
                        EmitLog("WARN", $"火漆处理异常：{ex.Message}；本回合跳过火漆，继续正常出牌");
                    }
                }

                // ── 6) 弃牌补强：保留当前组合，弃掉组合外低点数牌重抽 ──
                // 弃牌不消耗出牌次数；弱牌先滚成高张组合，避免高目标回合只靠对子/高牌硬撑。
                if (!sealAppliedThisStep && discardsThisStep < 3 && TryPlanDiscard(decision, snapshot, ui, out var discardIds))
                {
                    var discardResult = await _discardExecutor!.DiscardCardsAsync(discardIds, ct).ConfigureAwait(false);
                    if (discardResult.Executed)
                    {
                        _discardsUsedInRound++;
                        discardsThisStep++;
                        EmitLog("INFO", $"弃牌补强（本回合第 {_discardsUsedInRound} 次）：丢弃 [{string.Join(",", discardIds)}]，等待补牌后重新识别");
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
                        continue;
                    }
                    decisionRetries++;
                    EmitLog("WARN", $"弃牌未生效：{discardResult.ErrorMessage}；重新识别后再决策（{decisionRetries}/{_options.MaxDecisionRetries}）");
                    if (decisionRetries > _options.MaxDecisionRetries) return Fault("弃牌点击持续无变化");
                    await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
                    continue;
                }

                // ── 7) 执行前校验 ──
                if (!ValidateBeforePlay(decision, ctx, snapshot, config, out string validationError))
                {
                    decisionRetries++;
                    EmitLog("WARN", $"执行前校验未通过：{validationError}；放弃旧决策，重新识别（{decisionRetries}/{_options.MaxDecisionRetries}）");
                    if (decisionRetries > _options.MaxDecisionRetries) return Fault("执行前校验连续失败");
                    continue;
                }

                // 再次读取界面，确认状态未变化
                var preUi = await ReadUiWithRetryAsync(ct).ConfigureAwait(false);
                if (preUi == null) return Fault("出牌前界面状态置信度不足");
                if (!IsUiConsistentWithContext(preUi, ctx, out string preMismatch))
                {
                    decisionRetries++;
                    EmitLog("WARN", $"执行前状态已变化：{preMismatch}；放弃旧决策，重新识别（{decisionRetries}/{_options.MaxDecisionRetries}）");
                    if (decisionRetries > _options.MaxDecisionRetries) return Fault("执行前状态持续变化");
                    continue;
                }

                // ── 7) 执行出牌：CardId → 最新坐标 ──
                var execResult = await _playExecutor.PlayCardsAsync(decision.SelectedCardIds, ct).ConfigureAwait(false);
                if (!execResult.Executed)
                {
                    decisionRetries++;
                    EmitLog("WARN", $"出牌未生效：{execResult.ErrorMessage}；重新识别，不连续盲点（{decisionRetries}/{_options.MaxDecisionRetries}）");
                    if (decisionRetries > _options.MaxDecisionRetries) return Fault("点击后界面持续无变化");
                    continue;
                }
                EmitLog("DEBUG", $"已点击 CardId=[{string.Join(",", execResult.ClickedCardIds)}] 坐标=" +
                                 string.Join(" ", execResult.ClickedPositions.Select(p => $"({p.X:0},{p.Y:0})")));

                // ── 8) 等待结果并对账（覆盖出牌/计分动画与结算转场）──
                await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
                var postUi = await WaitPostPlayUiAsync(ctx.TotalScore, ctx.HandsRemaining, ct).ConfigureAwait(false);
                if (postUi == null)
                {
                    return await FaultAndRescanAsync("出牌后界面状态置信度不足，暂停并全量重扫", null, decision, null, ct).ConfigureAwait(false);
                }

                // 出牌后若直接进入结算/继续画面，顶部 HUD 已被隐藏，不能再按旧 HUD 做数值对账；
                // 用结算标题/能否保底过线确认胜负，再继续由主流程点击“继续”进入下一阶段。
                if (postUi.IsSettlementScreen)
                {
                    bool settlementDeterministic = Math.Abs(decision.MinScore - decision.MaxScore) < 1e-9;
                    bool predictedWin = decision.MinScore >= ctx.TargetScore - ctx.TotalScore - 1e-6;
                    bool won = postUi.IsRoundWon || (!postUi.IsRunEnded && predictedWin);
                    double credited = won ? Math.Max(0, decision.ExpectedScore) : 0;

                    var settlementState = ctx.SimulateState();
                    var settlementCards = decision.SelectedCardIds
                        .Select(id => settlementState.HandCards.First(c => string.Equals(c.Id, id, StringComparison.Ordinal)))
                        .ToList();
                    _calculator.Calculate(settlementState, settlementCards,
                        settlementDeterministic ? ScarletRandomMode.WorstCase : ScarletRandomMode.Expected);
                    Ledger.ApplyConfirmedPlay(decision, settlementState, credited);
                    Ledger.MarkRoundEnded(won);

                    var settlementTrace = decision.Trace!;
                    settlementTrace.ActualPlayedCardIds = string.Join(",", execResult.ClickedCardIds);
                    settlementTrace.ActualScore = credited;
                    settlementTrace.PredictedScore = decision.ExpectedScore;
                    settlementTrace.ReconciledTotalScore = Ledger.State.TotalScore;
                    settlementTrace.ReconciledHandsRemaining = Ledger.State.HandsRemaining;
                    settlementTrace.ReconciledMatched = won;
                    AddHistory(settlementTrace);
                    DecisionCompleted?.Invoke(settlementTrace);
                    RaiseRoundUpdated();

                    EmitLog(won ? "INFO" : "WARN",
                        $"结算画面确认{(won ? "本回合成功" : "本回合失败")}（{postUi.RawText}）；" +
                        $"按预测得分 {credited:0.##} 入账，累计 {Ledger.State.TotalScore:0.##}/{Ledger.State.TargetScore:0.##}");
                    SetState(ScarletAutomationState.Completed);
                    return decision;
                }

                double actualScore = postUi.TotalScore - ctx.TotalScore;
                bool uiUnchanged = postUi.TotalScore <= ctx.TotalScore + 1e-9
                                   && postUi.HandsRemaining == ctx.HandsRemaining
                                   && !postUi.IsRoundWon;
                if (uiUnchanged)
                {
                    decisionRetries++;
                    EmitLog("WARN", $"点击后界面无变化（累计分/次数未更新）；重新识别，不连续盲点（{decisionRetries}/{_options.MaxDecisionRetries}）");
                    if (decisionRetries > _options.MaxDecisionRetries)
                        return await FaultAndRescanAsync("点击后界面持续无变化", postUi, decision, actualScore, ct).ConfigureAwait(false);
                    continue;
                }

                bool deterministic = Math.Abs(decision.MinScore - decision.MaxScore) < 1e-9;
                bool matched = deterministic
                    ? Math.Abs(actualScore - decision.ExpectedScore) < 1e-6
                    : actualScore >= decision.MinScore - 1e-6 && actualScore <= decision.MaxScore + 1e-6;

                if (!matched)
                {
                    // 实际得分受界面附加效果影响会高于本地模拟；界面已给出真实读数时以界面为准继续，
                    // 不能因预测偏差中断整局自动流程。
                    string detail = deterministic
                        ? $"确定性候选预测 {decision.ExpectedScore:0.##} 与实际 {actualScore:0.##} 不一致"
                        : $"随机候选实际 {actualScore:0.##} 超出预测范围 [{decision.MinScore:0.##}, {decision.MaxScore:0.##}]";
                    EmitLog("WARN", detail + "；按界面读数校准账本并继续");
                    var mismatchTrace = decision.Trace!;
                    mismatchTrace.ActualPlayedCardIds = string.Join(",", execResult.ClickedCardIds);
                    mismatchTrace.ActualScore = actualScore;
                    mismatchTrace.PredictedScore = decision.ExpectedScore;
                    mismatchTrace.ReconciledMatched = false;
                    AddHistory(mismatchTrace);
                    DecisionCompleted?.Invoke(mismatchTrace);

                    double mth = _options.FieldConfidenceThreshold;
                    double mTotal = ScarletLedger.ReconcileField("累计分(偏差校准)", Ledger.State.TotalScore, postUi.TotalScore,
                        postUi.TotalScoreConfidence, mth, out string? mn1);
                    double mHands = ScarletLedger.ReconcileField("剩余出牌(偏差校准)", Ledger.State.HandsRemaining, postUi.HandsRemaining,
                        postUi.HandsRemainingConfidence, mth, out string? mn2);
                    double mTarget = ScarletLedger.ReconcileField("目标分(偏差校准)", Ledger.State.TargetScore, postUi.TargetScore,
                        postUi.TargetScoreConfidence, mth, out string? mn3);
                    if (mn1 != null) EmitLog("WARN", mn1);
                    if (mn2 != null) EmitLog("WARN", mn2);
                    if (mn3 != null) EmitLog("WARN", mn3);
                    Ledger.ApplyUiState((int)Math.Round(mTotal), (int)Math.Round(mHands), mTarget, postUi.IsRoundWon);
                    mismatchTrace.ReconciledTotalScore = Ledger.State.TotalScore;
                    mismatchTrace.ReconciledHandsRemaining = Ledger.State.HandsRemaining;
                    EmitLog("INFO", $"[对账] 偏差校准：累计 {Ledger.State.TotalScore:0.##}/{Ledger.State.TargetScore:0.##}，剩余出牌 {Ledger.State.HandsRemaining}");
                    RaiseRoundUpdated();
                    if (Ledger.RoundWon)
                    {
                        EmitLog("INFO", $"已过线（累计 {Ledger.State.TotalScore:0.##} ≥ 目标 {Ledger.State.TargetScore:0.##}），立即结束本回合自动出牌，不执行任何额外操作");
                        SetState(ScarletAutomationState.Completed);
                        return decision;
                    }
                    if (Ledger.RoundEnded)
                    {
                        EmitLog("WARN", "出牌次数已用尽仍未过线，本回合结束");
                        SetState(ScarletAutomationState.Completed);
                        return decision;
                    }
                    continue;
                }

                // 确认入账：按本次决策再模拟一次拿到成长后的状态（确定性候选与实际完全一致）
                var simulatedAfter = ctx.SimulateState();
                var simCards = decision.SelectedCardIds
                    .Select(id => simulatedAfter.HandCards.First(c => string.Equals(c.Id, id, StringComparison.Ordinal)))
                    .ToList();
                _calculator.Calculate(simulatedAfter, simCards, deterministic ? ScarletRandomMode.WorstCase : ScarletRandomMode.Expected);

                Ledger.ApplyConfirmedPlay(decision, simulatedAfter, actualScore);

                // 字段级对账：账本与界面读数冲突时按字段置信度分别处理
                double th = _options.FieldConfidenceThreshold;
                double resolvedTotal = ScarletLedger.ReconcileField("累计分", Ledger.State.TotalScore, postUi.TotalScore,
                    postUi.TotalScoreConfidence, th, out string? totalNote);
                double resolvedHands = ScarletLedger.ReconcileField("剩余出牌", Ledger.State.HandsRemaining, postUi.HandsRemaining,
                    postUi.HandsRemainingConfidence, th, out string? handsNote);
                double resolvedTarget = ScarletLedger.ReconcileField("目标分", Ledger.State.TargetScore, postUi.TargetScore,
                    postUi.TargetScoreConfidence, th, out string? targetNote);
                if (totalNote != null) EmitLog("WARN", totalNote);
                if (handsNote != null) EmitLog("WARN", handsNote);
                if (targetNote != null) EmitLog("WARN", targetNote);

                Ledger.ApplyUiState((int)Math.Round(resolvedTotal), (int)Math.Round(resolvedHands), resolvedTarget, postUi.IsRoundWon);

                // 回放记录补全
                var trace = decision.Trace!;
                trace.ActualPlayedCardIds = string.Join(",", execResult.ClickedCardIds);
                trace.ActualScore = actualScore;
                trace.PredictedScore = decision.ExpectedScore;
                trace.ReconciledTotalScore = Ledger.State.TotalScore;
                trace.ReconciledHandsRemaining = Ledger.State.HandsRemaining;
                trace.ReconciledMatched = true;
                AddHistory(trace);
                DecisionCompleted?.Invoke(trace);

                EmitLog("INFO",
                    $"[对账] 匹配：预测 {decision.ExpectedScore:0.##} / 实际 {actualScore:0.##}；累计 {Ledger.State.TotalScore:0.##}/{Ledger.State.TargetScore:0.##}，剩余出牌 {Ledger.State.HandsRemaining}");
                RaiseRoundUpdated();

                if (Ledger.RoundWon)
                {
                    EmitLog("INFO", $"已过线（累计 {Ledger.State.TotalScore:0.##} ≥ 目标 {Ledger.State.TargetScore:0.##}），立即结束本回合自动出牌，不执行任何额外操作");
                    SetState(ScarletAutomationState.Completed);
                    return decision;
                }
                if (Ledger.RoundEnded)
                {
                    EmitLog("WARN", "出牌次数已用尽仍未过线，本回合结束");
                    SetState(ScarletAutomationState.Completed);
                    return decision;
                }

                EmitLog("INFO", $"未过线：尚需 {Math.Max(0, Ledger.State.TargetScore - Ledger.State.TotalScore):0.##}，剩余出牌 {Ledger.State.HandsRemaining}；等待补牌稳定后重新识别");
                return decision;
            }
        }

        // ─────────────────────────── 内部流程 ───────────────────────────

        private async Task WaitIfPausedAsync(CancellationToken ct)
        {
            while (_paused)
            {
                var task = _resumeTcs.Task;
                if (!task.IsCompleted)
                    await task.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        private bool IsUiHighConfidence(GameUiState ui)
        {
            double th = _options.FieldConfidenceThreshold;
            return ui.StateConfidence >= th
                   && ui.TotalScoreConfidence >= th
                   && ui.HandsRemainingConfidence >= th
                   && ui.TargetScoreConfidence >= th;
        }

        private async Task<GameUiState?> WaitStartupUiAsync(CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, _options.StartupWaitSeconds));
            int attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                attempt++;
                var ui = await _stateReader.ReadAsync(ct).ConfigureAwait(false);
                if (ui != null && (ui.IsSettlementScreen || IsUiHighConfidence(ui)))
                    return ui;
                if (attempt == 1 || attempt % 4 == 0)
                    EmitLog("WARN", $"等待牌桌界面稳定（第 {attempt} 次）：{ui?.RawText ?? "无读数"}");
                await Task.Delay(450, ct).ConfigureAwait(false);
            }
            return null;
        }

        /// <summary>
        /// 出牌后等待界面给出有效变化或进入结算画面。计分与胜利动画期间 HUD 会短暂消失/滚动，
        /// 不能拿中间帧直接做确定性和对账，否则会把正常结算误判为预测不一致。
        /// </summary>
        private async Task<GameUiState?> WaitPostPlayUiAsync(double previousTotal, int previousHands, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, _options.PostPlayWaitSeconds));
            GameUiState? lastValid = null;
            int attempt = 0;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                attempt++;
                var ui = await _stateReader.ReadAsync(ct).ConfigureAwait(false);
                if (ui == null)
                {
                    if (attempt == 1 || attempt % 6 == 0)
                        EmitLog("DEBUG", $"出牌后等待界面刷新…（第 {attempt} 次）");
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }
                if (ui.IsSettlementScreen) return ui;
                if (!IsUiHighConfidence(ui))
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }

                // 出牌后“剩余出牌”会先于计分动画减 1；必须等到累计分真正增加或进入结算，
                // 否则会拿分数尚未更新的中间帧误判为实际得分 0。
                bool changed = ui.TotalScore > previousTotal + 1e-9 || ui.IsRoundWon;
                if (!changed)
                {
                    await Task.Delay(350, ct).ConfigureAwait(false);
                    continue;
                }

                // 计分数字滚动时可能出现中间值，间隔后再读一帧一致才采纳
                await Task.Delay(350, ct).ConfigureAwait(false);
                var confirm = await _stateReader.ReadAsync(ct).ConfigureAwait(false);
                if (confirm != null && confirm.IsSettlementScreen) return confirm;
                if (confirm != null && IsUiHighConfidence(confirm)
                    && Math.Abs(confirm.TotalScore - ui.TotalScore) < 1e-6
                    && confirm.HandsRemaining == ui.HandsRemaining)
                    return confirm;
            }

            EmitLog("WARN", $"出牌后等待界面稳定超时（{_options.PostPlayWaitSeconds}s）");
            return lastValid;
        }

        private async Task<GameUiState?> ReadUiWithRetryAsync(CancellationToken ct)
        {
            for (int attempt = 1; attempt <= Math.Max(1, _options.MaxRecognizeAttempts); attempt++)
            {
                var ui = await _stateReader.ReadAsync(ct).ConfigureAwait(false);
                bool ok = ui != null && IsUiHighConfidence(ui);
                if (ok) return ui;

                EmitLog("WARN", $"界面回合状态读数置信度不足（第 {attempt}/{_options.MaxRecognizeAttempts} 次）：{ui?.RawText ?? "无读数"}");
                await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
            }
            return null;
        }

        private async Task<HandRecognitionSnapshot?> RecognizeWithRetryAsync(CancellationToken ct)
        {
            string lastReason = string.Empty;
            for (int attempt = 1; attempt <= Math.Max(1, _options.MaxRecognizeAttempts); attempt++)
            {
                var s = await _handRecognizer.RecognizeAsync(ct).ConfigureAwait(false);
                bool incompleteDeal = s != null && s.Cards.Count > 0
                                      && s.Cards.Count < ScarletGambitLayout.HandSlotCount;
                if (s != null && s.Cards.Count > 0 && !incompleteDeal
                    && s.HandConfidence >= _options.MinHandConfidence
                    && s.MinCardConfidence >= _options.MinCardConfidence)
                    return s;

                lastReason = s == null || s.Cards.Count == 0
                    ? "未识别到手牌"
                    : incompleteDeal
                        ? $"手牌尚未发齐（仅 {s.Cards.Count} 张）"
                        : $"整手置信度 {s.HandConfidence:P0}，最低单牌置信度 {s.MinCardConfidence:P0}";
                EmitLog("WARN", $"手牌识别置信度不足（{lastReason}），第 {attempt}/{_options.MaxRecognizeAttempts} 次，重新截图");
                if (attempt < _options.MaxRecognizeAttempts)
                {
                    // 发牌动画期间先到的牌会被误认为完整手牌；等一小段时间再重截，避免只拿 1~2 张就决策。
                    if (incompleteDeal) await Task.Delay(900, ct).ConfigureAwait(false);
                    await _stabilityWaiter.WaitStableAsync(ct).ConfigureAwait(false);
                }
            }
            EmitLog("ERROR", $"手牌识别重试耗尽：{lastReason}");
            return null;
        }

        /// <summary>
        /// 同步回合状态：新回合初始化账本（累计分归零、目标分查表并核验界面）；
        /// 同一回合则按字段置信度对账。
        /// </summary>
        private void SyncRound(GameUiState ui, ScarletGambitConfig config, out bool ended)
        {
            ended = false;
            if (ui.InformantNames != null)
                LastOwnedJokerNames = ui.InformantNames.ToList();
            if (ui.HandLevels != null)
                SyncRunHandLevelsFromUi(ui.HandLevels);
            _runState.ObserveUi(ui, config);
            bool isNewRound = Ledger.FieldId != ui.FieldId || Ledger.RoundIndex != ui.RoundIndex || Ledger.StateVersion == 0;

            if (isNewRound)
            {
                _discardsUsedInRound = 0;
                _sealSkippedForRound = false;
                double target = ui.TargetScore;
                bool hasTable = config.PveFields.TryGetValue((ui.FieldId, ui.RoundIndex), out var field);
                if (hasTable && field != null && field.GoalPoint > 0)
                {
                    target = field.GoalPoint;
                    if (Math.Abs(ui.TargetScore - field.GoalPoint) > 1e-6)
                    {
                        if (ui.TargetScoreConfidence >= _options.FieldConfidenceThreshold)
                        {
                            EmitLog("WARN", $"目标分与配置表不一致：界面 {ui.TargetScore:0.##} / 表 {field.GoalPoint:0.##}（置信度 {ui.TargetScoreConfidence:P0}），采纳界面值");
                            target = ui.TargetScore;
                        }
                        else
                        {
                            EmitLog("WARN", $"目标分与配置表不一致：界面 {ui.TargetScore:0.##} / 表 {field.GoalPoint:0.##}（置信度 {ui.TargetScoreConfidence:P0} 低于阈值），采纳配置表值");
                        }
                    }
                }

                var initial = new ScarletGameState();
                if (ui.Jokers != null)
                    initial.Jokers = ui.Jokers.Select(j => j.Clone()).ToList();
                if (ui.HandLevels != null)
                {
                    foreach (var kv in ui.HandLevels)
                        initial.HandLevels[kv.Key] = kv.Value;
                }
                ApplyRunHandLevels(initial);

                // 默认次数 = 配置初始值 + 知情者修正
                initial.HandsRemaining = Math.Max(1,
                    config.GameConstants.InitialHands + initial.Jokers.Sum(j => j.GetHandsPerRoundModifier()));
                initial.DiscardsRemaining = Math.Max(0,
                    config.GameConstants.InitialDiscards + initial.Jokers.Sum(j => j.GetDiscardsPerRoundModifier()));

                Ledger.InitializeRound(ui.FieldId, ui.RoundIndex, target, initial);
                string levelsText = FormatRunHandLevels();
                EmitLog("INFO", $"新回合开始：Field={ui.FieldId} Round={ui.RoundIndex} 目标分={target:0.##} 规则版本={ScarletGambitConfig.RuleVersion}" +
                    (levelsText.Length > 0 ? $" 牌型等级={levelsText}" : string.Empty) +
                    $"；整局状态：{_runState.Describe()}；{ui.RawText}");

                // 新回合默认累计 0、次数为配置值；若界面高置信读数不同（中途进入/次数被小丑修正），按字段对账采纳
                double thNew = _options.FieldConfidenceThreshold;
                double newTotal = ScarletLedger.ReconcileField("累计分", Ledger.State.TotalScore, ui.TotalScore,
                    ui.TotalScoreConfidence, thNew, out string? newTotalNote);
                double newHands = ScarletLedger.ReconcileField("剩余出牌", Ledger.State.HandsRemaining, ui.HandsRemaining,
                    ui.HandsRemainingConfidence, thNew, out string? newHandsNote);
                double newTarget = ScarletLedger.ReconcileField("目标分", Ledger.State.TargetScore, ui.TargetScore,
                    ui.TargetScoreConfidence, thNew, out string? newTargetNote);
                if (newTotalNote != null) EmitLog("WARN", newTotalNote);
                if (newHandsNote != null) EmitLog("WARN", newHandsNote);
                if (newTargetNote != null) EmitLog("WARN", newTargetNote);
                Ledger.ApplyUiState((int)Math.Round(newTotal), (int)Math.Round(newHands), newTarget, ui.IsRoundWon);
                if (ui.HandsRemainingConfidence >= thNew && Ledger.State.DiscardsRemaining != ui.DiscardsRemaining)
                {
                    Ledger.State.DiscardsRemaining = ui.DiscardsRemaining;
                    Ledger.BumpVersion();
                }
            }
            else
            {
                double th = _options.FieldConfidenceThreshold;
                double resolvedTarget = ScarletLedger.ReconcileField("目标分", Ledger.State.TargetScore, ui.TargetScore,
                    ui.TargetScoreConfidence, th, out string? targetNote);
                double resolvedTotal = ScarletLedger.ReconcileField("累计分", Ledger.State.TotalScore, ui.TotalScore,
                    ui.TotalScoreConfidence, th, out string? totalNote);
                double resolvedHands = ScarletLedger.ReconcileField("剩余出牌", Ledger.State.HandsRemaining, ui.HandsRemaining,
                    ui.HandsRemainingConfidence, th, out string? handsNote);
                if (targetNote != null) EmitLog("WARN", targetNote);
                if (totalNote != null) EmitLog("WARN", totalNote);
                if (handsNote != null) EmitLog("WARN", handsNote);

                // 界面上仍显示可出牌，但账本认为已结束 → 以界面为准重开该回合（新一局或重进）
                if (Ledger.RoundEnded && !ui.IsRoundWon && ui.IsPlayable)
                {
                    EmitLog("WARN", $"账本记录上一回合已结束，但界面显示仍可出牌，重置为界面状态继续：累计 {ui.TotalScore:0.##}，剩余次数 {ui.HandsRemaining}");
                    var initial = new ScarletGameState();
                    if (ui.Jokers != null) initial.Jokers = ui.Jokers.Select(j => j.Clone()).ToList();
                    if (ui.HandLevels != null)
                        foreach (var kv in ui.HandLevels) initial.HandLevels[kv.Key] = kv.Value;
                    ApplyRunHandLevels(initial);
                    initial.TotalScore = ui.TotalScore;
                    initial.HandsRemaining = ui.HandsRemaining;
                    initial.DiscardsRemaining = ui.DiscardsRemaining;
                    Ledger.InitializeRound(ui.FieldId, ui.RoundIndex, resolvedTarget, initial);
                    Ledger.State.TotalScore = ui.TotalScore;
                    Ledger.ApplyHandSnapshot(new List<ScarletCard>());
                    Ledger.BumpVersion();
                }
                else
                {
                    Ledger.ApplyUiState((int)Math.Round(resolvedTotal), (int)Math.Round(resolvedHands), resolvedTarget, ui.IsRoundWon);
                    if (Ledger.State.DiscardsRemaining != ui.DiscardsRemaining)
                    {
                        Ledger.State.DiscardsRemaining = ui.DiscardsRemaining;
                        Ledger.BumpVersion();
                    }
                }
            }

            ended = ui.IsRunEnded || ui.IsRoundWon || Ledger.RoundEnded;
            RaiseRoundUpdated();
        }

        private bool TryPlanDiscard(PlayDecision decision, HandRecognitionSnapshot snapshot, GameUiState ui,
            out List<string> discardIds)
        {
            discardIds = new List<string>();
            if (_discardExecutor == null) return false;
            // ui.DiscardsRemaining 是剩余次数而不是已用次数，只能拿它判 0，不能与"已用次数"比较。
            if (_discardsUsedInRound >= 3 || ui.DiscardsRemaining <= 0) return false;
            if (decision.GuaranteedClear || decision.ClearProbability >= 0.999 || decision.ReachesTarget) return false;
            if (snapshot.Cards.Count == 0) return false;

            int maxDiscard = Math.Min(5, _facade.Options.MaxCardsPerPlay);
            HashSet<string> keep;
            bool strongMadeHand = decision.HandType is HandType.FullHouse or HandType.FourOfAKind
                or HandType.StraightFlush or HandType.Flush or HandType.Straight
                or HandType.ThreeOfAKind or HandType.TwoPair;
            // 当前是顺子/三条等副牌型、但本局主牌型（如同花）还有机会做出来时按听牌弃换，不直接锁死低分副牌型。
            if (_runState.FocusHandType.HasValue && decision.HandType != _runState.FocusHandType
                && decision.HandType is HandType.Straight or HandType.ThreeOfAKind or HandType.TwoPair or HandType.FullHouse)
                strongMadeHand = false;

            if (strongMadeHand)
            {
                // 已成型的强牌型只丢组合外低点数牌，不拆牌。
                keep = new HashSet<string>(decision.SelectedCardIds, StringComparer.Ordinal);
            }
            else
            {
                // 弱牌型（高牌/对子）优先保留同花色或顺子听牌，其次保留对子/三条本体；同分时优先留下更多牌。
                var cards = snapshot.Cards.ToList();
                var bestKeep = FindBestDrawKeep(cards, decision.SelectedCardIds);
                if (bestKeep.Count == 0) return false;
                keep = bestKeep;
            }

            discardIds = snapshot.Cards
                .Where(c => !keep.Contains(c.CardId))
                .OrderBy(c => c.Number == 1 ? 14 : c.Number)
                .ThenBy(c => c.Suit)
                .Take(maxDiscard)
                .Select(c => c.CardId)
                .ToList();

            // 候选保留组如果已经覆盖全部手牌（或只多出一张不可弃的牌），不强拆。
            return discardIds.Count > 0;
        }

        private HashSet<string> FindBestDrawKeep(IReadOnlyList<RecognizedHandCard> cards,
            IReadOnlyList<string> selectedIds)
        {
            var best = new HashSet<string>(StringComparer.Ordinal);
            double bestScore = -1;
            int maxKeep = Math.Max(5, Math.Min(13, _facade.Options.MaxCardsPerPlay));
            var focus = _runState.FocusHandType;
            double focusFlushBonus = focus == HandType.Flush ? 1000 : 0;
            double focusStraightBonus = focus == HandType.Straight ? 1000 : 0;
            double focusRankBonus = focus is HandType.Pair or HandType.TwoPair or HandType.ThreeOfAKind or HandType.FullHouse
                ? 1000
                : 0;
            // 同花听牌：保留全部同花色牌（至少 3 张）；主牌型是同族时优先。
            foreach (var group in cards.GroupBy(c => c.Suit))
            {
                var list = group.ToList();
                if (list.Count < 3) continue;
                double score = 3000 + focusFlushBonus + list.Count * 100 + list.Max(c => CardRankForStraight(c.Number));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new HashSet<string>(list.Select(c => c.CardId), StringComparer.Ordinal);
                }
            }

            // 顺子听牌：找 5 张窗口内最多不同点数的组合，4 张听牌优先于 3 张。
            foreach (int low in Enumerable.Range(1, 10))
            {
                int high = low + 4;
                var picked = new List<RecognizedHandCard>();
                var seenNumbers = new HashSet<int>();
                foreach (var card in cards)
                {
                    int n = CardRankForStraight(card.Number);
                    bool inWindow = (n >= low && n <= high)
                                    || (low == 1 && high == 5 && card.Number == 1);
                    if (!inWindow) continue;
                    if (!seenNumbers.Add(card.Number)) continue;
                    picked.Add(card);
                }
                if (picked.Count < 3) continue;
                double score = (picked.Count >= 4 ? 3500 : 1800) + focusStraightBonus + picked.Count * 100 + picked.Count * 10;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new HashSet<string>(picked.Take(maxKeep).Select(c => c.CardId), StringComparer.Ordinal);
                }
            }

            // 点数组合（三条/两对/对子）：保留同点数本体，等后续补牌。
            foreach (var group in cards.GroupBy(c => c.Number))
            {
                var list = group.ToList();
                if (list.Count < 2) continue;
                double score = (list.Count >= 3 ? 2800 : 2500) + focusRankBonus + list.Count * 100 + CardRankForStraight(list[0].Number);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = new HashSet<string>(list.Select(c => c.CardId), StringComparer.Ordinal);
                }
            }

            // 没有任何听牌时保留当前策略选定的牌，只弃组合外的低点数牌。
            if (best.Count == 0 && selectedIds.Count > 0)
                best = new HashSet<string>(selectedIds, StringComparer.Ordinal);
            return best;
        }

        private static int CardRankForStraight(int number) => number == 1 ? 14 : number;

        private bool ValidateBeforePlay(PlayDecision decision, PlayDecisionContext ctx, HandRecognitionSnapshot snapshot,
            ScarletGambitConfig config, out string error)
        {
            error = string.Empty;
            if (decision.StateVersion != Ledger.StateVersion)
            {
                error = $"状态版本过期（决策 v{decision.StateVersion}，当前 v{Ledger.StateVersion}）";
                return false;
            }
            if (decision.SelectedCardIds.Count == 0)
            {
                error = "选牌为空";
                return false;
            }
            if (decision.SelectedCardIds.Distinct(StringComparer.Ordinal).Count() != decision.SelectedCardIds.Count)
            {
                error = "选牌包含重复 CardId";
                return false;
            }
            int maxSelectable = Math.Min(_facade.Options.MaxCardsPerPlay, ctx.EffectiveHandLimit);
            if (decision.SelectedCardIds.Count > maxSelectable)
            {
                error = $"选牌数量 {decision.SelectedCardIds.Count} 超过上限 {maxSelectable}";
                return false;
            }
            foreach (var id in decision.SelectedCardIds)
            {
                if (snapshot.FindCard(id) == null)
                {
                    error = $"CardId {id} 不在最新识别手牌中";
                    return false;
                }
                if (!Ledger.State.HandCards.Any(c => string.Equals(c.Id, id, StringComparison.Ordinal)))
                {
                    error = $"CardId {id} 不在账本手牌中";
                    return false;
                }
            }
            if (Ledger.State.HandsRemaining <= 0 || Ledger.RoundEnded)
            {
                error = "当前已不可出牌（次数耗尽或回合结束）";
                return false;
            }
            return true;
        }

        private bool IsUiConsistentWithContext(GameUiState ui, PlayDecisionContext ctx, out string mismatch)
        {
            mismatch = string.Empty;
            if (!ui.IsPlayable)
            {
                mismatch = "界面已不可出牌";
                return false;
            }
            if (ui.FieldId != ctx.FieldId || ui.RoundIndex != ctx.RoundIndex)
            {
                mismatch = $"回合切换（决策 Field={ctx.FieldId}/Round={ctx.RoundIndex}，当前 Field={ui.FieldId}/Round={ui.RoundIndex}）";
                return false;
            }
            double th = _options.FieldConfidenceThreshold;
            if (ui.TotalScoreConfidence >= th && Math.Abs(ui.TotalScore - ctx.TotalScore) > 1e-6)
            {
                mismatch = $"累计分变化（决策 {ctx.TotalScore:0.##}，当前 {ui.TotalScore:0.##}）";
                return false;
            }
            if (ui.HandsRemainingConfidence >= th && ui.HandsRemaining != ctx.HandsRemaining)
            {
                mismatch = $"剩余出牌次数变化（决策 {ctx.HandsRemaining}，当前 {ui.HandsRemaining}）";
                return false;
            }
            return true;
        }

        private PlayDecision? Fault(string message)
        {
            EmitLog("ERROR", message + "；停止自动操作");
            SetState(ScarletAutomationState.Faulted);
            return null;
        }

        /// <summary>预测与实际不符等故障：记录回放、全量重扫（界面读数 + 手牌）后停止自动操作。</summary>
        private async Task<PlayDecision?> FaultAndRescanAsync(string detail, GameUiState? postUi,
            PlayDecision decision, double? actualScore, CancellationToken ct)
        {
            EmitLog("ERROR", detail);

            var trace = decision.Trace;
            if (trace != null)
            {
                trace.ActualPlayedCardIds = string.Join(",", decision.SelectedCardIds);
                trace.ActualScore = actualScore;
                trace.PredictedScore = decision.ExpectedScore;
                trace.ReconciledMatched = false;
                AddHistory(trace);
                DecisionCompleted?.Invoke(trace);
            }

            // 全量重扫：以界面高置信字段同步账本，并重新识别手牌
            try
            {
                var ui = postUi ?? await _stateReader.ReadAsync(ct).ConfigureAwait(false);
                if (ui != null)
                {
                    double th = _options.FieldConfidenceThreshold;
                    int total = (int)Math.Round(ScarletLedger.ReconcileField("累计分(重扫)", Ledger.State.TotalScore, ui.TotalScore,
                        ui.TotalScoreConfidence, th, out string? n1));
                    int hands = (int)Math.Round(ScarletLedger.ReconcileField("剩余出牌(重扫)", Ledger.State.HandsRemaining, ui.HandsRemaining,
                        ui.HandsRemainingConfidence, th, out string? n2));
                    double target = ScarletLedger.ReconcileField("目标分(重扫)", Ledger.State.TargetScore, ui.TargetScore,
                        ui.TargetScoreConfidence, th, out string? n3);
                    if (n1 != null) EmitLog("WARN", n1);
                    if (n2 != null) EmitLog("WARN", n2);
                    if (n3 != null) EmitLog("WARN", n3);
                    Ledger.ApplyUiState(total, hands, target, ui.IsRoundWon);
                }

                var snapshot = await _handRecognizer.RecognizeAsync(ct).ConfigureAwait(false);
                if (snapshot != null && snapshot.Cards.Count > 0)
                {
                    Ledger.ApplyHandSnapshot(snapshot.Cards.Select(c => c.ToCard()).ToList());
                    _lastHandText = snapshot.ToHandText();
                    EmitLog("INFO", $"全量重扫完成：手牌 {_lastHandText}；账本累计 {Ledger.State.TotalScore:0.##}/{Ledger.State.TargetScore:0.##}，剩余次数 {Ledger.State.HandsRemaining}");
                }
            }
            catch (Exception ex)
            {
                EmitLog("WARN", $"全量重扫期间出现异常：{ex.Message}");
            }

            RaiseRoundUpdated();
            SetState(ScarletAutomationState.Faulted);
            return null;
        }

        private void AddHistory(DecisionTraceRecord trace)
        {
            lock (_historyLock)
            {
                _decisionHistory.Add(trace);
                if (_decisionHistory.Count > 200)
                    _decisionHistory.RemoveAt(0);
            }
        }

        private void RaiseRoundUpdated() => RoundUpdated?.Invoke(BuildSnapshot());

        private void SetState(ScarletAutomationState state)
        {
            if (_state == state) return;
            _state = state;
            StateChanged?.Invoke(state);
        }

        private void EmitLog(string level, string message)
        {
            LogEmitted?.Invoke(new ScarletAutomationLogEntry
            {
                Time = DateTime.Now,
                Level = level,
                Message = message,
            });
        }
    }
}