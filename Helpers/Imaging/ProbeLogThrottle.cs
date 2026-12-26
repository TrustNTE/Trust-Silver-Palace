using System;
using System.Collections.Generic;

namespace TrustSP.Helpers.Imaging
{
    /// <summary>
    /// 模板探测日志限流器：用于逐模板「找到了 / 没有找到」的 DEBUG 输出。
    /// 首次必打；同一模板命中状态翻转必打；其余同状态输出至少间隔 minIntervalMs，
    /// 避免 10Hz 级轮询把 DEBUG 刷满、把 INFO 挤出日志窗口（与 AutoStoryService 的限流策略一致）。
    /// </summary>
    public sealed class ProbeLogThrottle
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, (bool Matched, DateTime LastUtc)> _state = new();

        /// <summary>询问这次是否该输出日志；返回 true 时会同时记录本次状态与时间。</summary>
        public bool ShouldLog(string key, bool matched, int minIntervalMs)
        {
            DateTime now = DateTime.UtcNow;
            lock (_lock)
            {
                if (!_state.TryGetValue(key, out var last))
                {
                    _state[key] = (matched, now);
                    return true;
                }

                // 命中/未命中翻转（例如按钮刚出现、刚消失）不受间隔限制，立即输出一次
                if (last.Matched != matched)
                {
                    _state[key] = (matched, now);
                    return true;
                }

                if ((now - last.LastUtc).TotalMilliseconds < minIntervalMs) return false;
                _state[key] = (matched, now);
                return true;
            }
        }

        /// <summary>切换界面阶段时调用：下一阶段首帧的每张模板都能立刻打一条。</summary>
        public void Reset()
        {
            lock (_lock) _state.Clear();
        }
    }
}