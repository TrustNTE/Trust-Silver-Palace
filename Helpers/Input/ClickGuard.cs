using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TrustSP.Helpers
{
    /// <summary>
    /// 点击安全守卫：「目标窗口存活 / 未最小化 / 客户区尺寸未变 /
    /// 真实光标仍在目标点 / 用户没在占用鼠标」的前置校验与点击后复核，
    /// 抽成无状态工具，供通用点击（NteInteractionService）与后台点击（InputService）共用。
    ///
    /// 注意：这里刻意不做「目标点是否被其他窗口盖住」的检测。
    /// 通用点击和后台点击都是 PostMessage 直接把消息投递给游戏窗口，游戏在后台、被浏览器或其他窗口盖住时
    /// 仍然能正常收到点击；如果在桌面层面查遮挡，挂机时切去用别的软件反而会把所有点击拦掉。
    ///
    /// 设计原则：
    /// 1. 只读判断 + 有限等待，不移动光标、不发消息，调用方据此决定「跳过本次点击」；
    /// 2. 所有校验失败都带可读原因，调用方直接写日志，方便现场定位是遮挡、失焦还是用户占用；
    /// 3. 宁可漏点一次，也不把鼠标从用户手里抢走或在错误位置按下。
    /// </summary>
    public static class ClickGuard
    {
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out Win32Input.RECT lpRect);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Win32Input.POINT lpPoint);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);

        /// <summary>
        /// 光标落点容差（像素）。从 2px 放宽到 6px：SetCursorPos 在系统 DPI 缩放（如 125%/150%）下
        /// 会被取整，实测常差 3~5px；6px 仍远小于剧情按钮（几十像素），不会点出控件，
        /// 却能避免“明明挪到位了却因 3px 误差把整次点击放弃”。
        /// </summary>
        private const int CursorTolerancePx = 6;

        /// <summary>判定用户「已停手」所需的连续安静时长：太短会在用户刚松开按键的抖动里误判空闲。</summary>
        private const int IdleQuietMs = 100;

        /// <summary>用户占用检测的轮询间隔。</summary>
        private const int IdlePollMs = 30;

        // 鼠标左/右/中/侧键 + Shift/Ctrl/Alt + 左右 Win 键：
        // 任一处于按下状态都说明用户正在操作鼠标或键盘，此时不该去碰真实光标。
        // 只监测鼠标键和修饰键而不监测普通字母键：游戏里按住 W 跑图属于正常挂机状态，不能误判成用户占用。
        private static readonly int[] UserBusyKeys = { 0x01, 0x02, 0x04, 0x05, 0x06, 0x10, 0x11, 0x12, 0x5B, 0x5C };

        /// <summary>
        /// 目标窗口在点击开始时的快照：句柄、所属进程、客户区尺寸。
        /// 后续每次复核都拿它比对，任何一项变化（关窗、句柄被复用、最小化、改分辨率/切全屏）都意味着
        /// 之前识别出来的坐标可能已经失效，必须放弃本次点击。
        /// </summary>
        public readonly struct TargetGuard
        {
            public IntPtr Hwnd { get; init; }
            public uint Pid { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
        }

        /// <summary>创建目标窗口快照。句柄无效、窗口已关闭、已最小化或读不到客户区尺寸时返回 false。</summary>
        public static bool TryCreate(IntPtr hwnd, out TargetGuard guard, out string reason)
        {
            guard = default;
            reason = string.Empty;

            if (hwnd == IntPtr.Zero) { reason = "窗口句柄为空"; return false; }
            if (!IsWindow(hwnd)) { reason = "目标窗口已关闭"; return false; }
            if (IsIconic(hwnd)) { reason = "目标窗口已最小化"; return false; }
            if (!GetClientRect(hwnd, out var rc)) { reason = "读不到目标窗口客户区尺寸"; return false; }

            int width = rc.Right - rc.Left;
            int height = rc.Bottom - rc.Top;
            if (width <= 0 || height <= 0) { reason = $"目标窗口客户区尺寸无效（{width}x{height}）"; return false; }

            GetWindowThreadProcessId(hwnd, out uint pid);
            guard = new TargetGuard { Hwnd = hwnd, Pid = pid, Width = width, Height = height };
            return true;
        }

        /// <summary>目标窗口是否还存在且仍属于同一进程（不要求未最小化/尺寸不变）。用于决定抬起消息是否还值得发。</summary>
        public static bool TargetExists(in TargetGuard guard)
        {
            if (!IsWindow(guard.Hwnd)) return false;
            GetWindowThreadProcessId(guard.Hwnd, out uint pid);
            return pid == guard.Pid;
        }

        /// <summary>窗口是否仍然存活（不比对进程，供没有快照的收尾路径使用）。</summary>
        public static bool IsWindowAlive(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);

        /// <summary>强校验：窗口存活、进程未变、未最小化、客户区尺寸与快照完全一致。</summary>
        public static bool IsAlive(in TargetGuard guard, out string reason)
        {
            reason = string.Empty;

            if (!IsWindow(guard.Hwnd)) { reason = "目标窗口已关闭"; return false; }
            GetWindowThreadProcessId(guard.Hwnd, out uint pid);
            if (pid != guard.Pid) { reason = "窗口句柄已被其他进程复用"; return false; }
            if (IsIconic(guard.Hwnd)) { reason = "目标窗口已最小化"; return false; }
            if (!GetClientRect(guard.Hwnd, out var rc)) { reason = "读不到目标窗口客户区尺寸"; return false; }

            int width = rc.Right - rc.Left;
            int height = rc.Bottom - rc.Top;
            if (width != guard.Width || height != guard.Height)
            {
                reason = $"客户区尺寸已变化（{guard.Width}x{guard.Height} → {width}x{height}）";
                return false;
            }
            return true;
        }

        /// <summary>点击坐标必须落在客户区范围内，防止坐标越界点到窗口外或标题栏。</summary>
        public static bool IsInsideClient(in TargetGuard guard, int clientX, int clientY, out string reason)
        {
            if (clientX < 0 || clientY < 0 || clientX >= guard.Width || clientY >= guard.Height)
            {
                reason = $"点击坐标 ({clientX},{clientY}) 超出客户区 {guard.Width}x{guard.Height}";
                return false;
            }
            reason = string.Empty;
            return true;
        }

        /// <summary>真实光标是否仍在目标点附近。</summary>
        public static bool IsCursorAt(int screenX, int screenY, out string reason)
        {
            reason = string.Empty;
            if (!GetCursorPos(out var now))
            {
                reason = "读不到当前光标位置";
                return false;
            }
            int dx = Math.Abs(now.X - screenX);
            int dy = Math.Abs(now.Y - screenY);
            if (dx > CursorTolerancePx || dy > CursorTolerancePx)
            {
                reason = $"光标不在目标点（期望 {screenX},{screenY}，实际 {now.X},{now.Y}）";
                return false;
            }
            return true;
        }

        /// <summary>用户是否正在操作鼠标/键盘（鼠标键或修饰键处于按下状态）。</summary>
        public static bool IsUserBusy()
        {
            foreach (int vk in UserBusyKeys)
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
            }
            return false;
        }

        /// <summary>
        /// 等待用户停手：要求连续 <see cref="IdleQuietMs"/> 毫秒内没有按键按下、光标也不再移动。
        /// 已经空闲时只做一次快检（多等 <see cref="IdlePollMs"/> 毫秒）即放行，避免拖慢平常点击；
        /// 用户持续操作超过 maxWaitMs 则返回 false，由调用方放弃本次点击——宁可漏点，也不和用户抢光标。
        /// （原来只判按键按下，用户单纯移动鼠标时直接放行，自动化挪光标会和用户抢，实测落点差 7~22px 被安全校验拦下。）
        /// </summary>
        public static bool WaitUserIdle(int maxWaitMs, out string reason)
        {
            reason = string.Empty;

            GetCursorPos(out var last);
            bool sawActivity = IsUserBusy();
            int waited = 0;
            int quiet = 0;

            while (waited < maxWaitMs)
            {
                Thread.Sleep(IdlePollMs);
                waited += IdlePollMs;

                bool busy = IsUserBusy();
                bool cursorValid = GetCursorPos(out var now);
                bool moved = !cursorValid || Math.Abs(now.X - last.X) + Math.Abs(now.Y - last.Y) >= CursorTolerancePx;
                if (cursorValid) last = now;

                if (busy || moved)
                {
                    sawActivity = true;
                    quiet = 0;
                    continue;
                }

                // 本来就没按键、光标也没动：一次快检直接放行
                if (!sawActivity) return true;

                quiet += IdlePollMs;
                if (quiet >= IdleQuietMs) return true;
            }

            reason = $"用户正在操作鼠标/键盘（等待 {maxWaitMs}ms 仍未停手）";
            return false;
        }
    }
}