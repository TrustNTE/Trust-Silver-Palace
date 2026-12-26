using System;
using TrustSP.Helpers;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.AutoBattle
{
    /// <summary>
    /// 自动战斗输入层（移植 ok-sp_ref 的 BasicAttack + 提示按键）：
    /// · 开战：中键在屏幕中心锁定目标一次（IInputRouter.MiddleClick）；
    /// · 长按：左键在屏幕中心按住普攻（IInputRouter.MouseDownWith），脱离战斗 / 停止 / 失焦时松开（MouseUp）；
    /// · 提示：化解提示（Image_Resolve / btu_Resolve）→ 右键（IInputRouter.TryClickLogical isLeft:false）；Shift 提示 → 按 Shift（IInputRouter.KeyPress）；
    /// 全部走统一 IInputRouter，键鼠驱动跟随启动页选择；长按台账由 InputRouter 托管，停止时 ReleaseAllHeldKeys 兜底。
    /// </summary>
    public sealed class AutoBattleCombatInput
    {
        /// <summary>屏幕中心（1080P 逻辑坐标）：ok-sp_ref 的锁定与长按普攻都在这里落点。</summary>
        private const int CenterX = 960;
        private const int CenterY = 540;

        private const int KeyHoldMs = 50;

        private readonly IInputRouter _router;
        private readonly ILogService _log;
        private readonly object _lock = new();
        private bool _attackHeld;
        private IntPtr _attackHwnd = IntPtr.Zero;

        public bool IsAttackHeld
        {
            get { lock (_lock) return _attackHeld; }
        }

        public AutoBattleCombatInput(IInputRouter router, ILogService log)
        {
            _router = router;
            _log = log;
        }

        /// <summary>开战中键锁定目标（屏幕中心）。</summary>
        public void LockTarget(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            var (px, py) = _router.MiddleClick(hwnd, CenterX, CenterY);
            _log.LogInfo($"[自动战斗] 锁定目标 {_router.ClickTag(px, py, "中键单击")}");
        }

        /// <summary>长按左键普攻（幂等：已按住时直接返回）。</summary>
        public void BeginAttack(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            lock (_lock)
            {
                if (_attackHeld) return;
                _router.MouseDownWith(_router.CurrentDrive, hwnd, CenterX, CenterY, isLeft: true);
                _attackHeld = true;
                _attackHwnd = hwnd;
            }
            _log.LogInfo($"[自动战斗] 长按左键普攻（{CenterX},{CenterY}）[{_router.CurrentDrive.ToConfigString()}]");
        }

        /// <summary>松开长按的左键（幂等）；reason 写入 INFO 日志便于排查为何松开。</summary>
        public void EndAttack(string reason)
        {
            IntPtr hwnd;
            lock (_lock)
            {
                if (!_attackHeld) return;
                hwnd = _attackHwnd;
                _attackHeld = false;
                _attackHwnd = IntPtr.Zero;
            }
            _router.MouseUp(hwnd, isLeft: true);
            _log.LogInfo($"[自动战斗] 松开左键（{reason}）");
        }

        /// <summary>
        /// 化解提示 → 在屏幕中心点一次鼠标右键（ok-sp_ref 的 guard：只按右键不移动准星）。
        /// 返回 false 表示点击被安全守卫放弃（未真正按下），调用方需让提示闸门重新武装以便下一拍重试。
        /// </summary>
        public bool PressRightClick(IntPtr hwnd, string promptName)
        {
            if (hwnd == IntPtr.Zero) return false;
            bool ok = _router.TryClickLogical(hwnd, CenterX, CenterY, out int px, out int py,
                isLeft: false, allowWhenUserBusy: true);
            if (!ok)
            {
                _log.LogDebug($"[自动战斗] {promptName} 右键被安全守卫放弃，下一拍重试");
                return false;
            }

            _log.LogInfo($"[自动战斗] 识别到 {promptName} 提示 {_router.ClickTag(px, py, "右键化解")}");
            return true;
        }

        /// <summary>按一次提示键（Shift 等）。</summary>
        public void PressPromptKey(IntPtr hwnd, int virtualKey, string promptName)
        {
            if (hwnd == IntPtr.Zero) return;
            _router.KeyPress(hwnd, virtualKey, KeyHoldMs);
            _log.LogInfo($"[自动战斗] 识别到 {promptName} 提示 {_router.KeyTag(virtualKey)}");
        }
    }
}