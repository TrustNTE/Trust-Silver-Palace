using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrustSP.Models.ScarletGambit;
using TrustSP.Services.Activities.ScarletGambit;
using TrustSP.Services.Interfaces;

namespace TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit
{
    /// <summary>
    /// 红藤秘弈自动化页 VM：只暴露运行状态、回合快照、进度日志与开始/暂停/单步命令，
    /// 不写任何计分或策略规则；所有流程编排由 RoundCoordinator 完成。
    /// </summary>
    public partial class AutomationViewModel : ObservableObject, IDisposable
    {
        private readonly RoundCoordinator _coordinator;
        private readonly ScarletMainFlow? _mainFlow;
        private readonly ILogService? _logService;
        private CancellationTokenSource? _cts;
        private bool _disposed;

        public RoundViewModel Round { get; } = new();
        public ObservableCollection<string> Logs { get; } = new();

        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private bool _isPaused;
        [ObservableProperty] private bool _autoPurchaseEnabled = true;
        [ObservableProperty] private bool _autoUseSealsEnabled = true;
        [ObservableProperty] private string _statusText = "空闲";
        [ObservableProperty] private string _lastDecisionText = "尚无决策";
        [ObservableProperty] private string _lastTraceText = string.Empty;
        [ObservableProperty] private string _engineLabel = "实机识别/点击 · 策略已接入";

        public bool CanStart => !IsRunning;
        public bool CanPause => IsRunning || IsPaused;
        public bool CanStop => IsRunning || IsPaused;
        public bool CanStep => !IsRunning && !IsPaused;
        public string PauseButtonText => IsPaused ? "继续" : "暂停";

        public AutomationViewModel(RoundCoordinator coordinator, ScarletMainFlow? mainFlow = null, ILogService? logService = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _mainFlow = mainFlow;
            _logService = logService;

            _coordinator.StateChanged += OnCoordinatorStateChanged;
            _coordinator.LogEmitted += OnCoordinatorLog;
            _coordinator.DecisionMade += OnDecisionMade;
            _coordinator.DecisionCompleted += OnDecisionCompleted;
            _coordinator.RoundUpdated += OnRoundUpdated;
            if (_mainFlow != null)
                _mainFlow.LogEmitted += OnMainFlowLog;

            ApplyRound(_coordinator.BuildSnapshot());
            StatusText = StateToText(_coordinator.State);
            if (_mainFlow != null)
            {
                AutoPurchaseEnabled = _mainFlow.AutoPurchaseEnabled;
                AutoUseSealsEnabled = _mainFlow.AutoUseSealsEnabled;
            }
            else
            {
                AutoUseSealsEnabled = _coordinator.Options.AutoUseSeals;
            }
        }

        partial void OnAutoPurchaseEnabledChanged(bool value)
        {
            if (_mainFlow != null) _mainFlow.AutoPurchaseEnabled = value;
        }

        partial void OnAutoUseSealsEnabledChanged(bool value)
        {
            if (_mainFlow != null) _mainFlow.AutoUseSealsEnabled = value;
            _coordinator.Options.AutoUseSeals = value;
        }

        partial void OnIsRunningChanged(bool value) => NotifyCanChanged();
        partial void OnIsPausedChanged(bool value)
        {
            NotifyCanChanged();
            OnPropertyChanged(nameof(PauseButtonText));
        }

        private void NotifyCanChanged()
        {
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanPause));
            OnPropertyChanged(nameof(CanStop));
            OnPropertyChanged(nameof(CanStep));
        }

        [RelayCommand]
        private async Task StartAsync()
        {
            if (IsRunning) return;

            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _coordinator.Reset();
            ClearLogsInternal();
            LastDecisionText = "尚无决策";
            LastTraceText = string.Empty;
            IsRunning = true;
            IsPaused = false;

            AppendLog("INFO", "开始自动出牌（策略=目标约束下最高分；实机截图/模板识别/OCR/输入驱动）");
            try
            {
                if (_mainFlow != null)
                    await Task.Run(() => _mainFlow.RunAsync(token), token);
                else
                    await Task.Run(() => _coordinator.RunAsync(token), token);
            }
            catch (OperationCanceledException)
            {
                // 用户停止
            }
            catch (Exception ex)
            {
                AppendLog("ERROR", $"自动任务异常退出：{ex.Message}");
            }
            finally
            {
                Dispatch(() =>
                {
                    IsRunning = _coordinator.State == ScarletAutomationState.Running;
                    IsPaused = _coordinator.IsPaused;
                    StatusText = StateToText(_coordinator.State);
                    NotifyCanChanged();
                });
            }
        }

        [RelayCommand]
        private void PauseResume()
        {
            if (_coordinator.IsPaused)
                _coordinator.Resume();
            else
                _coordinator.Pause();
            IsPaused = _coordinator.IsPaused;
            StatusText = StateToText(_coordinator.State);
        }

        [RelayCommand]
        private void Stop()
        {
            _cts?.Cancel();
            _coordinator.Stop();
            IsRunning = false;
            IsPaused = false;
            StatusText = StateToText(_coordinator.State);
            NotifyCanChanged();
            AppendLog("INFO", "已停止自动出牌");
        }

        [RelayCommand]
        private async Task StepAsync()
        {
            if (IsRunning) return;
            try
            {
                var decision = await Task.Run(() => _coordinator.RunSingleStepAsync(CancellationToken.None));
                if (decision == null)
                {
                    StatusText = StateToText(_coordinator.State);
                }
                else
                {
                    StatusText = _coordinator.Ledger.RoundEnded
                        ? StateToText(_coordinator.State)
                        : $"单步完成（{(decision.ReachesTarget ? "已过线" : "未过线")}，尚需 {decision.NeedAfterPlay:0.##}）";
                }
            }
            catch (Exception ex)
            {
                AppendLog("ERROR", $"单步执行异常：{ex.Message}");
                StatusText = "异常";
            }
            IsRunning = false;
            IsPaused = false;
            NotifyCanChanged();
        }

        [RelayCommand]
        private void Reset()
        {
            if (IsRunning || IsPaused)
            {
                _cts?.Cancel();
                _coordinator.Stop();
            }
            _coordinator.Reset();
            IsRunning = false;
            IsPaused = false;
            StatusText = StateToText(_coordinator.State);
            LastDecisionText = "尚无决策";
            LastTraceText = string.Empty;
            NotifyCanChanged();
        }

        [RelayCommand]
        private void ClearLogs() => ClearLogsInternal();

        private void ClearLogsInternal() => Dispatch(() => Logs.Clear());

        // ─────────────────────────── 事件（可能在后台线程触发）───────────────────────────

        private void OnCoordinatorStateChanged(ScarletAutomationState state)
        {
            Dispatch(() =>
            {
                StatusText = StateToText(state);
                IsRunning = state == ScarletAutomationState.Running;
                IsPaused = state == ScarletAutomationState.Paused;
                NotifyCanChanged();
            });

            if (state == ScarletAutomationState.Completed)
                _logService?.LogInfo("[红藤秘弈] 本回合自动出牌完成");
            else if (state == ScarletAutomationState.Faulted)
                _logService?.LogWarning("[红藤秘弈] 自动出牌因异常停止，详见页面日志");
        }

        private void OnCoordinatorLog(ScarletAutomationLogEntry entry)
        {
            Dispatch(() => AppendLogInternal(entry.Level, entry.Message));
            if (entry.Level == "ERROR")
                _logService?.LogWarning($"[红藤秘弈] {entry.Message}");
            else if (entry.Level == "WARN")
                _logService?.LogWarning($"[红藤秘弈] {entry.Message}");
            else
                _logService?.LogInfo($"[红藤秘弈] {entry.Message}");
        }

        private void OnMainFlowLog(string level, string message)
        {
            AppendLog(level, message);
            if (level == "ERROR" || level == "WARN")
                _logService?.LogWarning($"[红藤秘弈] {message}");
            else if (level != "DEBUG")
                _logService?.LogInfo($"[红藤秘弈] {message}");
        }

        private void OnDecisionMade(PlayDecision decision)
        {
            Dispatch(() =>
            {
                LastDecisionText = $"{ScarletCardText.GetHandTypeName(decision.HandType)} · " +
                                   $"选 [{string.Join(", ", decision.SelectedCardIds)}] · " +
                                   $"期望 {decision.ExpectedScore:0.##}（{decision.MinScore:0.##}~{decision.MaxScore:0.##}）· " +
                                   $"{ScarletCardText.GetReachabilityText(decision.Reachability)}";
            });
        }

        private void OnDecisionCompleted(DecisionTraceRecord trace)
        {
            string text = trace.ToSummaryText();
            Dispatch(() => LastTraceText = text);
        }

        private void OnRoundUpdated(ScarletRoundSnapshot snapshot)
        {
            Dispatch(() => ApplyRound(snapshot));
        }

        private void ApplyRound(ScarletRoundSnapshot snapshot)
        {
            Round.Apply(snapshot);

            if (snapshot.LastDecision != null)
            {
                var d = snapshot.LastDecision;
                LastDecisionText = $"{ScarletCardText.GetHandTypeName(d.HandType)} · " +
                                   $"选 [{string.Join(", ", d.SelectedCardIds)}] · " +
                                   $"期望 {d.ExpectedScore:0.##}（{d.MinScore:0.##}~{d.MaxScore:0.##}）· " +
                                   $"{ScarletCardText.GetReachabilityText(d.Reachability)}";
            }
        }

        private void AppendLog(string level, string message) => Dispatch(() => AppendLogInternal(level, message));

        private void AppendLogInternal(string level, string message)
        {
            Logs.Add($"[{DateTime.Now:HH:mm:ss}][{level}] {message}");
            while (Logs.Count > 300) Logs.RemoveAt(0);
        }

        private static string StateToText(ScarletAutomationState state) => state switch
        {
            ScarletAutomationState.Idle => "空闲",
            ScarletAutomationState.Running => "运行中",
            ScarletAutomationState.Paused => "已暂停",
            ScarletAutomationState.Completed => "回合结束",
            ScarletAutomationState.Faulted => "异常停止（已全量重扫）",
            ScarletAutomationState.Stopped => "已停止",
            _ => state.ToString(),
        };

        private static void Dispatch(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.Invoke(action);
            else
                action();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _coordinator.StateChanged -= OnCoordinatorStateChanged;
            _coordinator.LogEmitted -= OnCoordinatorLog;
            _coordinator.DecisionMade -= OnDecisionMade;
            _coordinator.DecisionCompleted -= OnDecisionCompleted;
            _coordinator.RoundUpdated -= OnRoundUpdated;
            if (_mainFlow != null)
                _mainFlow.LogEmitted -= OnMainFlowLog;
        }
    }
}