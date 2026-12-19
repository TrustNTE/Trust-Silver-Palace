using System;

namespace TrustSP.Services.Interfaces
{
    /// <summary>
    /// 高级欺骗交互服务，实现类似白银之城交互的物理悬浮点击和防打断机制。
    /// </summary>
    public interface INteInteractionService
    {
        /// <summary>
        /// 执行物理悬浮点击（记录并还原鼠标位置）。
        /// 返回 true 表示真正发出了按下/抬起；false 表示被安全守卫放弃（窗口失效、坐标越界、
        /// 用户占用超时、光标未落在目标点），调用方据此决定是否写“已点击”日志、是否进入冷却。
        /// allowWhenUserBusy = true 时跳过「等待用户停手」，供自动剧情等已接管鼠标的场景使用，
        /// 避免玩家按着鼠标/修饰键时每次点击都白等 800ms。
        /// </summary>
        bool NteClick(IntPtr hwnd, int clientX, int clientY, bool isLeft = true, bool restoreCursor = true, bool allowWhenUserBusy = false);

        /// <summary>
        /// 物理悬浮中键单击（战斗锁定目标，记录并还原鼠标位置）。
        /// </summary>
        void NteMiddleClick(IntPtr hwnd, int clientX, int clientY);

        /// <summary>
        /// 发送带 ScanCode 的后台按键（按下、保持、抬起，原子动作，内部阻塞 holdMs）。
        /// </summary>
        void NteKeyPress(IntPtr hwnd, int virtualKey, int holdMs = 50);

        /// <summary>
        /// 发送按键按下消息（非阻塞）。与 <see cref="NteKeyUp"/> 配对使用，供需要持续按住的场景调用。
        /// </summary>
        void NteKeyDown(IntPtr hwnd, int virtualKey);

        /// <summary>
        /// 发送按键抬起消息（非阻塞）。与 <see cref="NteKeyDown"/> 配对使用。
        /// </summary>
        void NteKeyUp(IntPtr hwnd, int virtualKey);

        /// <summary>
        /// 在防打断的上下文（BlockInput）中执行一组操作。
        /// </summary>
        void NteOperate(Action action);

        /// <summary>
        /// 后台鼠标按下（不抬起）。与 <see cref="NteMouseUp"/> 配对使用（重击/蓄力长按场景）。
        /// 结构与 NteClick 的按下阶段一致：假前台 → 移动光标 → WM_MOUSEMOVE → BUTTON_DOWN。
        /// </summary>
        void NteMouseDown(IntPtr hwnd, int clientX, int clientY, bool isLeft = true);

        /// <summary>
        /// 后台鼠标抬起。与 <see cref="NteMouseDown"/> 配对使用；内部还原按下前的光标位置。
        /// </summary>
        void NteMouseUp(IntPtr hwnd, int clientX, int clientY, bool isLeft = true);

    }
}
