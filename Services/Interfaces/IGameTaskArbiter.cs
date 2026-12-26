using System;
using System.Threading;

namespace TrustSP.Services.Interfaces
{
    /// <summary>后台菜单事务占用者标识（手动一键兑换不通过此枚举排队，走独立最高优先级接管）。</summary>
    public enum GameMenuOwner
    {
        None = 0,
        Mail = 1,
        AutoRedeem = 2,
    }

    /// <summary>
    /// 后台菜单事务执行许可（Lease）：持有期间表示当前菜单流程独占画面；
    /// Token 在更高优先级任务抢占或外部剧情打断时会被取消，持有者应立即停止发键鼠。
    /// 持有者退出流程后调用 Dispose 归还许可（幂等）。
    /// </summary>
    public interface IGameMenuLease : IDisposable
    {
        GameMenuOwner Owner { get; }
        CancellationToken Token { get; }
    }

    /// <summary>
    /// 多任务画面控制权仲裁器（DI 单例）。只维护控制权状态与发/收许可，自身不发任何键鼠。
    /// 优先级：顶部手动一键兑换（立即抢占，不等空闲） &gt; 自动兑换码 &gt; 自动领取邮箱；
    /// 自动兑换码与自动邮箱都只能在主界面空闲（非战斗、非剧情）时拿到许可执行。
    /// </summary>
    public interface IGameTaskArbiter : IDisposable
    {
        /// <summary>顶部手动一键兑换是否正在独占画面。</summary>
        bool IsManualOverrideActive { get; }

        /// <summary>自动剧情当前是否允许发出点击。</summary>
        bool CanStoryClick { get; }

        /// <summary>自动战斗当前是否允许发出战斗动作（手动兑换或后台菜单流程占用时为 false）。</summary>
        bool CanBattleAct { get; }

        /// <summary>自动战斗上报自身是否在战斗状态（用于后台菜单申请前的空闲判断）。</summary>
        void ReportBattleState(bool inBattle);

        /// <summary>自动剧情真实点击成功后上报，标记剧情仍活跃。</summary>
        void ReportStoryClicked();

        /// <summary>查询当前是否处于可供后台菜单任务执行的主界面空闲态（只读判断，不占许可）。</summary>
        bool IsIdleForBackgroundMenu(out string reason);

        /// <summary>自动兑换码存在待兑码，开启对自动邮箱的优先级压制窗口。</summary>
        void NotifyAutoRedeemPending();

        /// <summary>自动兑换码待兑码已处理完（或本轮全部完成），解除对邮箱的压制。</summary>
        void ClearAutoRedeemPending();

        /// <summary>非阻塞申请后台菜单许可；非空闲、被手动独占或优先级让路时返回 null。</summary>
        IGameMenuLease? TryAcquireMenuLease(GameMenuOwner owner);

        /// <summary>手动一键兑换立即接管画面（最高优先级），并取消正在执行的后台菜单许可；返回的句柄 Dispose 后解除接管。</summary>
        IDisposable BeginManualOverride(string reason);

        /// <summary>截图引擎停止等清场场景：取消后台许可、清空战斗与优先级暂存状态。</summary>
        void ResetAll(string reason);
    }
}
