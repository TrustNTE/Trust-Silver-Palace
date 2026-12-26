using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TrustSP.Services.AutoRedeemCode
{
    /// <summary>一轮自动兑换的统计结果。</summary>
    public sealed class RedemptionRunResult
    {
        public int Total { get; set; }
        public int Success { get; set; }
        public int Invalid { get; set; }
        public int Duplicate { get; set; }

        /// <summary>“暂不可兑换，请确认兑换资格”类提示（无资格），和无效/重复同一档处理。</summary>
        public int NotEligible { get; set; }

        public int Failed { get; set; }

        /// <summary>该角色 UID 之前已处理过（成功/无效/重复）、本次跳过不重复输入的兑奖码数量。</summary>
        public int Skipped { get; set; }

        public List<string> FailedCodes { get; } = new();

        /// <summary>所有输入码均已完成判定（无效/重复也属于完成）；流程中断时为 false。</summary>
        public bool Completed { get; set; }

        /// <summary>因互斥、引擎未启动或取消而未完成整轮流程。</summary>
        public bool Aborted { get; set; }

        /// <summary>因当前非空闲窗口或被更高优先级任务占用而未进入流程（主动推迟，不计为流程失败）。</summary>
        public bool Deferred { get; set; }
    }

    /// <summary>兑换触发来源：手动一键兑换（最高优先级立即执行）或后台自动触发（仅空闲执行）。</summary>
    public enum RedemptionRunMode
    {
        Manual = 0,
        AutoTrigger = 1,
    }

    /// <summary>
    /// 自动兑奖码唯一运行入口。顶部手动兑换与实时触发自动兑换共用同一单例，
    /// 由本服务负责互斥、优先级协调、状态广播、逐步识别、自救和停止清场。
    /// </summary>
    public interface IRedemptionService
    {
        event EventHandler? StateChanged;
        bool IsRunning { get; }

        /// <summary>当前正在执行的一轮是否为手动一键兑换（自动兑换在跑时，手动入口仍可点击并抢占）。</summary>
        bool IsManualRunning { get; }
        string CurrentCode { get; }

        Task<RedemptionRunResult> RunAsync(
            IReadOnlyList<string> codes,
            bool autoStartEngine = false,
            IProgress<string>? progress = null,
            CancellationToken token = default,
            RedemptionRunMode mode = RedemptionRunMode.Manual,
            string? autoTriggerReason = null);

        void AbortCurrentRun();
    }
}
