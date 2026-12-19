using System;
using System.Runtime.InteropServices;
using TrustSP.Helpers;

namespace TrustSP.Services.Game
{
    /// <summary>
    /// 运行自动化功能期间的「游戏窗口不可最小化/隐藏」守卫。
    /// 引擎/首屏循环每轮调用一次：只要发现窗口被最小化（IsIconic）、被 ShowWindow(SW_HIDE) 隐藏
    /// 或处于虚拟桌面切换等 Cloaked 状态，就立刻用 ShowWindow 强制恢复显示；销毁窗口（句柄无效）时
    /// 不做处理，交由上层的崩溃重启/等待流程接管。
    /// </summary>
    public static class GameWindowVisibilityGuard
    {
        /// <summary>检查并在窗口被最小化/隐藏时强制恢复；返回 true 表示本次执行了恢复动作。</summary>
        public static bool EnsureRestored(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd)) return false;

            bool iconic = NativeMethods.IsIconic(hwnd);
            bool hidden = !NativeMethods.IsWindowVisible(hwnd);
            bool cloaked = false;
            try
            {
                if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DwmwaCloaked, out int cloakedValue, sizeof(int)) == 0)
                    cloaked = cloakedValue != 0;
            }
            catch { /* dwmapi 不可用时忽略，仅按 IsIconic/IsWindowVisible 判断 */ }

            if (!iconic && !hidden && !cloaked) return false;

            // 先 SW_SHOW 取消隐藏/虚拟桌面隐藏，再 SW_RESTORE 还原最小化（最大化状态不会被还原成窗口化）
            if (hidden || cloaked)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SwShow);
            if (iconic)
                NativeMethods.ShowWindow(hwnd, NativeMethods.SwRestore);
            // 兜底确保窗口可见（不移动、不改尺寸、不抢焦点）
            NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpShowWindow);
            return true;
        }
    }
}