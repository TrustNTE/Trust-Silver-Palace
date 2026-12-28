using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using TrustSP.Services.Interfaces;

namespace TrustSP.Infrastructure.ScarletGambit
{
    /// <summary>
    /// 红藤秘弈实机窗口的截图/点击最小抽象：业务层（手牌识别、桌边服务、主流程）只依赖它，
    /// 测试可替换为模拟实现，不直接依赖 WGC 与输入驱动。
    /// </summary>
    public interface IScarletScreenGateway
    {
        /// <summary>抓取当前窗口的一帧（调用方负责 using 释放）。</summary>
        Task<Mat?> CaptureAsync(CancellationToken ct = default);

        /// <summary>按 1920×1080 逻辑坐标点击；返回是否真正发出点击。</summary>
        Task<bool> ClickLogicalAsync(int logicalX, int logicalY, CancellationToken ct = default);
    }

    /// <summary>基于项目现有 IGameService / IInputRouter / IAutomationContext 的实机网关实现。</summary>
    public sealed class ScarletWindowScreenGateway : IScarletScreenGateway
    {
        private readonly IGameService _gameService;
        private readonly IInputRouter _inputRouter;
        private readonly IAutomationContext _automationContext;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);

        public ScarletWindowScreenGateway(
            IGameService gameService,
            IInputRouter inputRouter,
            IAutomationContext automationContext)
        {
            _gameService = gameService ?? throw new ArgumentNullException(nameof(gameService));
            _inputRouter = inputRouter ?? throw new ArgumentNullException(nameof(inputRouter));
            _automationContext = automationContext ?? throw new ArgumentNullException(nameof(automationContext));
        }

        public Task<Mat?> CaptureAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var (frame, _) = _gameService.CaptureFrame();
            return Task.FromResult(frame);
        }

        public Task<bool> ClickLogicalAsync(int logicalX, int logicalY, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            IntPtr hwnd = _automationContext.CurrentHwnd;
            if (hwnd == IntPtr.Zero)
                return Task.FromResult(false);

            bool clicked = _inputRouter.TryClickLogical(hwnd, logicalX, logicalY, out _, out _,
                allowWhenUserBusy: true);
            if (clicked)
            {
                // 鼠标停在刚点的牌面上会遮住牌角镜像点数，导致下一手手牌最低置信度掉到 69%；点完移回角色背景空白处。
                var pt = new POINT { X = 960, Y = 560 };
                if (ClientToScreen(hwnd, ref pt)) SetCursorPos(pt.X, pt.Y);
            }
            return Task.FromResult(clicked);
        }
    }
}