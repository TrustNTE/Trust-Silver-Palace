using System;
using TrustSP.Models.ScarletGambit;

namespace TrustSP.Services.Activities.ScarletGambit
{
    public enum ScarletAutomationState
    {
        Idle,
        Running,
        Paused,
        /// <summary>本回合流程结束（已过线胜利或次数用尽）。</summary>
        Completed,
        /// <summary>发生不可继续的异常（识别置信度不足、点击无效、预测与实际不符等），已停止自动操作。</summary>
        Faulted,
        Stopped,
    }

    /// <summary>RoundCoordinator 运行参数（阈值都做成配置项，不写死业务数值）。</summary>
    public sealed class ScarletCoordinatorOptions
    {
        /// <summary>手牌整手最低置信度；被削弱的灰牌花色模板最高只有约 0.69，阈值需低于它才能继续出牌。</summary>
        public double MinHandConfidence { get; set; } = 0.65;
        /// <summary>单张牌最低置信度。</summary>
        public double MinCardConfidence { get; set; } = 0.65;
        /// <summary>界面读数/字段置信度阈值，低于阈值时冲突以账本为准。</summary>
        public double FieldConfidenceThreshold { get; set; } = 0.8;
        /// <summary>识别低置信度时的最大重截次数。</summary>
        public int MaxRecognizeAttempts { get; set; } = 3;
        /// <summary>执行前校验失败（状态过期/点击无效/界面无变化）时，允许放弃旧决策重新识别的最大次数。</summary>
        public int MaxDecisionRetries { get; set; } = 3;
        /// <summary>界面暂不可出牌时的最大重试次数。</summary>
        public int MaxNotPlayableRetries { get; set; } = 3;
        /// <summary>回合切换/过场期间等待牌桌 HUD 可读的最长秒数。</summary>
        public int StartupWaitSeconds { get; set; } = 15;
        /// <summary>出牌后等待结算画面或新 HUD 出现的最长秒数（覆盖结算动画）。</summary>
        public int PostPlayWaitSeconds { get; set; } = 25;
        /// <summary>单次自动运行的最大出牌步数（防御性上限）。</summary>
        public int MaxStepsPerRun { get; set; } = 200;
        /// <summary>是否允许在决策时评估火漆能否让这一手直接收尾；读不到火漆只跳过，不阻塞出牌。</summary>
        public bool AutoUseSeals { get; set; } = true;
    }

    public sealed class ScarletAutomationLogEntry
    {
        public DateTime Time { get; init; }
        public string Level { get; init; } = "INFO";
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>当前回合快照，供 RoundVM / 日志面板展示。</summary>
    public sealed class ScarletRoundSnapshot
    {
        public int FieldId { get; init; }
        public int RoundIndex { get; init; }
        public double TargetScore { get; init; }
        public double TotalScore { get; init; }
        public double NeedScore { get; init; }
        public int HandsRemaining { get; init; }
        public int DiscardsRemaining { get; init; }
        public int EffectiveHandLimit { get; init; }
        public bool RoundWon { get; init; }
        public bool RoundEnded { get; init; }
        public string HandText { get; init; } = string.Empty;
        public string ReachabilityText { get; init; } = string.Empty;
        public string LastDecisionSummary { get; init; } = string.Empty;
        public PlayDecision? LastDecision { get; init; }
    }
}