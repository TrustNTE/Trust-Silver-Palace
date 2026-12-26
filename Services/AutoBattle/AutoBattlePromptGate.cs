using System.Collections.Generic;

namespace TrustSP.Services.AutoBattle
{
    /// <summary>
    /// 按键提示去重闸门（移植 ok-sp_ref Guard.observe 的提示语义）：
    /// · 同一提示连续命中只触发一次（20Hz 轮询不会连按）；
    /// · 提示消失超过 RearmMs 后再次出现，才允许再次触发；
    /// · 短暂闪烁（1~2 帧消失）不会重复触发；
    /// · 不同提示（btu_Resolve / btu_Shift）各自独立计状态。
    /// </summary>
    public sealed class AutoBattlePromptGate
    {
        /// <summary>提示消失后重新武装所需时间（ok-sp_ref 为 0.30s）。</summary>
        public const long RearmMs = 300;

        private readonly Dictionary<string, (bool Fired, long LastSeenMs)> _state = new();

        /// <summary>
        /// 判定本帧是否应该触发一次按键。
        /// matched = 本帧是否识别到该提示；nowMs = 单调时钟毫秒（Environment.TickCount64）。
        /// 返回 true 表示本次应按下对应按键。
        /// </summary>
        public bool ShouldFire(string name, bool matched, long nowMs)
        {
            if (!matched) return false;

            if (_state.TryGetValue(name, out var last) && last.Fired && nowMs - last.LastSeenMs <= RearmMs)
            {
                // 同一提示仍在画面上（或消失不足 RearmMs）：只刷新“最后看到时间”，不重复触发
                _state[name] = (true, nowMs);
                return false;
            }

            _state[name] = (true, nowMs);
            return true;
        }

        /// <summary>脱战 / 停止时清空状态，避免上一场残留的提示状态影响下一场。</summary>
        public void Reset() => _state.Clear();

        /// <summary>按键被安全守卫放弃时撤销某条提示的「已触发」标记，下一拍仍命中就会重试。</summary>
        public void Rearm(string name) => _state.Remove(name);
    }
}