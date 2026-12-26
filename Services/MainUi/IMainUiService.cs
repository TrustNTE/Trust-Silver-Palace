using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;

namespace TrustSP.Services.MainUi
{
    /// <summary>单张模板在一个 ROI 内的探测结果（中心为 1080P 逻辑坐标）。</summary>
    public sealed record UiTemplateProbe(string Name, bool Matched, double Score, int CenterX, int CenterY);

    /// <summary>返回/关闭类动作模板的执行方式。</summary>
    public enum MainUiActionKind
    {
        /// <summary>点击模板中心（笔记.txt：带 _btu 的模板都是点击图片中心）。</summary>
        ClickCenter,

        /// <summary>按 ESC 键（纯提示类模板 Esc_Image，不点击）。</summary>
        PressEsc,
    }

    /// <summary>动作模板分类：决定返回主界面时是否参与（战斗退出类可按调用场景屏蔽）。</summary>
    public enum MainUiActionCategory
    {
        /// <summary>返回 / 关闭页面 / 弹窗继续（通用返回主界面动作）。</summary>
        Return,

        /// <summary>退出战斗相关（ExitBattle_btu / ConfirmExitBattle_btu / Yes_btu）。</summary>
        BattleExit,
    }

    /// <summary>返回主界面的动作模板定义（数组顺序即优先级，ROI 为 1080P 逻辑坐标）。</summary>
    public sealed record MainUiActionTemplate(
        string Name,
        string FileName,
        Rect Roi,
        MainUiActionKind Kind,
        MainUiActionCategory Category,
        string LogText);

    /// <summary>单个动作模板的探测结果。</summary>
    public sealed record MainUiActionProbe(
        MainUiActionTemplate Template,
        bool Matched,
        double Score,
        int CenterX,
        int CenterY);

    /// <summary>一帧的主界面探测快照（纯数据，不做任何输入）。</summary>
    public sealed class MainUiSnapshot
    {
        public required IReadOnlyList<UiTemplateProbe> Anchors { get; init; }
        public required IReadOnlyList<MainUiActionProbe> Actions { get; init; }

        public int AnchorHitCount => Anchors.Count(a => a.Matched);

        /// <summary>笔记.txt：任意找到 2 个主界面证明模板即在主界面。</summary>
        public bool IsMainUi => AnchorHitCount >= MainUiDetector.RequiredAnchorHits;

        public string HitAnchorText => string.Join("、", Anchors.Where(a => a.Matched).Select(a => a.Name));

        /// <summary>按优先级取第一个命中的动作；includeBattleExit=false 时跳过退出战斗类模板。</summary>
        public MainUiActionProbe? FindFirstAction(bool includeBattleExit = true)
        {
            foreach (var p in Actions)
            {
                if (!p.Matched) continue;
                if (!includeBattleExit && p.Template.Category == MainUiActionCategory.BattleExit) continue;
                return p;
            }
            return null;
        }
    }

    /// <summary>返回主界面的调用选项。</summary>
    public sealed record MainUiEnsureOptions
    {
        /// <summary>最多执行的返回操作次数（默认 5，对应设置页「连续自救 5 次」文案）。</summary>
        public int MaxReturnSteps { get; init; } = 5;

        /// <summary>是否允许点退出战斗类模板；后台巡查（如自动领取邮件）可设为 false，避免替玩家退本。</summary>
        public bool IncludeBattleExit { get; init; } = true;

        /// <summary>失败时是否按设置 TaskSelfRescueRestartGame 重启游戏。</summary>
        public bool AllowRestartOnFailure { get; init; } = true;

        /// <summary>失败只写 DEBUG（后台低频巡查用，避免每轮刷 WARN/ERROR）。</summary>
        public bool QuietFailure { get; init; } = false;

        public static MainUiEnsureOptions Default { get; } = new();
    }

    /// <summary>EnsureMainUiAsync 的结束方式。</summary>
    public enum MainUiEnsureOutcome
    {
        /// <summary>一开始就在主界面，没有动过手。</summary>
        AlreadyMainUi,

        /// <summary>经过返回操作回到了主界面。</summary>
        Returned,

        /// <summary>次数用尽仍失败，未触发重启。</summary>
        Failed,

        /// <summary>失败且按设置触发了重启游戏。</summary>
        Restarting,
    }

    /// <summary>EnsureMainUiAsync 的结果。</summary>
    public sealed record MainUiEnsureResult(MainUiEnsureOutcome Outcome, int Steps, string Trail)
    {
        public bool Success => Outcome is MainUiEnsureOutcome.AlreadyMainUi or MainUiEnsureOutcome.Returned;
    }

    /// <summary>
    /// 主界面判断 + 返回主界面 的统一入口（单例，通过 DI 注入）。
    /// 其他模块（自动领取邮件、自动副本、后续任务）直接注入本接口调用，不需要再二次封装。
    /// </summary>
    public interface IMainUiService
    {
        /// <summary>只判断是否在主界面，不做任何输入。</summary>
        bool IsMainUi(Mat frame);

        /// <summary>全量扫描：6 个主界面证明模板 + 返回/关闭动作模板（不做任何输入）。</summary>
        MainUiSnapshot Scan(Mat frame);

        /// <summary>
        /// 确保回到主界面：优先判断主界面（已在则 INFO「已在主界面」）；
        /// 不在则按优先级逐个探测返回模板（DEBUG 逐模板「找到了 / 没有找到」）并执行首个命中动作。
        /// </summary>
        Task<MainUiEnsureResult> EnsureMainUiAsync(CancellationToken token = default, MainUiEnsureOptions? options = null);
    }
}