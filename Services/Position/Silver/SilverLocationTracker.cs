using System;
using System.Threading;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Net;

namespace TrustSP.Services.Position.Silver
{
    /// <summary>
    /// 白银之城抓包定位跟踪器（UDP 30005 → cmd 20002 CS_LocationSync，AES-256-GCM 独立密钥）。
    /// 与 DPS 完全解耦：只订阅 <see cref="SilverNetService.LocationUpdated"/>，不碰 SilverDpsEngine。
    ///
    /// 生命周期：DI 单例。抓包会话启动时由 DpsSilverEngine 调 <see cref="Attach"/> 挂到当次
    /// <see cref="SilverNetService"/>，停止时 <see cref="Detach"/>；同一实例同时给定位地图窗口
    /// 等 UI 订阅（<see cref="Updated"/> / <see cref="Last"/> / <see cref="Count"/>），UI 不需要自己抓包。
    ///
    /// TRACE 节流口径（沿用旧 NTE 定位）：
    ///   首帧 / 坐标移动 ≥ MoveThreshold / map·slot·move_type·vehicle 变化 → 立即记；
    ///   否则每 HeartbeatSec 秒一条“心跳”，证明定位流仍在持续，避免每帧刷屏。
    /// 日志格式：X/Y/Z 为解包 proto Vector3Int 原值（世界坐标，单位 cm，未做任何比例换算）；
    /// 注意这只是日志节流，<see cref="Updated"/> 每帧都会触发，没有 5 秒延迟。
    /// </summary>
    public sealed class SilverLocationTracker : IDisposable
    {
        private const int MoveThreshold = 5;   // 坐标单位 cm（实测每帧移动几十~几百）
        private const int HeartbeatSec = 5;

        private readonly ILogService _log;
        private readonly object _gate = new();
        private SilverNetService? _net;
        private bool _disposed;

        private long _count;
        private long _lastUpdatedTicks;
        private int _lastX, _lastY, _lastZ;
        private ulong _lastMapId;
        private uint _lastSlot, _lastMoveType, _lastVeh;
        private DateTimeOffset _lastLog = DateTimeOffset.MinValue;

        public SilverLocationTracker(ILogService log)
        {
            _log = log;
        }

        /// <summary>当前是否已挂到某个抓包会话上。</summary>
        public bool IsAttached
        {
            get { lock (_gate) return _net != null; }
        }

        /// <summary>本次抓包会话累计收到的定位帧数（Attach 新会话时归零）。</summary>
        public long Count => Interlocked.Read(ref _count);

        /// <summary>最近一次定位（尚未收到时为 null）。Attach 新会话时清空。</summary>
        public SilverLocationSync? Last { get; private set; }

        /// <summary>最近一帧定位到达时的本机时间（DateTime.Now.Ticks）；供走位/录制判断定位新鲜度。</summary>
        public long LastUpdatedTicks => Interlocked.Read(ref _lastUpdatedTicks);

        /// <summary>每条定位帧都会触发（可能来自抓包线程，UI 需自行切回界面线程）。</summary>
        public event Action<SilverLocationSync>? Updated;

        /// <summary>挂到一条抓包会话上；重复 Attach 同一实例安全，新会话重新开始计数。</summary>
        public void Attach(SilverNetService net)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SilverLocationTracker));
            if (net == null) throw new ArgumentNullException(nameof(net));

            lock (_gate)
            {
                if (ReferenceEquals(_net, net)) return;
                if (_net != null) _net.LocationUpdated -= OnLocation;
                _net = net;
                net.LocationUpdated += OnLocation;
            }
            ResetSession();
        }

        /// <summary>从当前抓包会话解绑（保留最后位置，便于 UI 显示“最后已知位置”）。</summary>
        public void Detach()
        {
            SilverNetService? old;
            lock (_gate)
            {
                old = _net;
                _net = null;
            }
            if (old != null) old.LocationUpdated -= OnLocation;
        }

        private void ResetSession()
        {
            Interlocked.Exchange(ref _count, 0);
            Interlocked.Exchange(ref _lastUpdatedTicks, 0);
            Last = null;
            _lastX = _lastY = _lastZ = 0;
            _lastMapId = 0;
            _lastSlot = _lastMoveType = _lastVeh = 0;
            _lastLog = DateTimeOffset.MinValue;
        }

        private void OnLocation(SilverLocationSync loc)
        {
            try
            {
                long n = Interlocked.Increment(ref _count);
                Last = loc;
                Interlocked.Exchange(ref _lastUpdatedTicks, DateTime.Now.Ticks);
                Updated?.Invoke(loc);

                var now = DateTimeOffset.UtcNow;
                bool first = n == 1;
                bool moved = first
                             || Math.Abs(loc.X - _lastX) >= MoveThreshold
                             || Math.Abs(loc.Y - _lastY) >= MoveThreshold
                             || Math.Abs(loc.Z - _lastZ) >= MoveThreshold;
                bool stateChanged = first || loc.MapId != _lastMapId || loc.UsingMemberSlot != _lastSlot
                                    || loc.MoveType != _lastMoveType || loc.MoveVehicleType != _lastVeh;
                bool heartbeat = !first && (now - _lastLog).TotalSeconds >= HeartbeatSec;
                if (!moved && !stateChanged && !heartbeat) return;

                string reason = first ? "首帧" : stateChanged ? "状态变化" : moved ? "移动" : "心跳";
                _lastLog = now;
                _lastX = loc.X; _lastY = loc.Y; _lastZ = loc.Z;
                _lastMapId = loc.MapId; _lastSlot = loc.UsingMemberSlot;
                _lastMoveType = loc.MoveType; _lastVeh = loc.MoveVehicleType;
                _log.LogTrace($"[抓包定位-SILVER] POS #{n} X={loc.X} Y={loc.Y} Z={loc.Z} " +
                              $"map={loc.MapId} slot={loc.UsingMemberSlot} move={loc.MoveType} veh={loc.MoveVehicleType} | {reason}");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"[抓包定位-SILVER] 定位日志异常：{ex.Message}");
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Detach();
        }
    }
}