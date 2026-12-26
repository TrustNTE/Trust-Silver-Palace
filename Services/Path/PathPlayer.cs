using System;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models.Pathing;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Pathing
{
    /// <summary>
    /// PathPlayer 闭环走位：按坐标走路，不按时间走路。
    ///
    /// 与 MacroPlayer（开环时间轴回放）互补：宏管战斗/UI，PathPlayer 管"从 A 走到 B"。
    /// 每拍循环：读定位 + 读朝向 → 算到当前路点的方位角偏差 → 小步注入鼠标修正 → 按住 W 推进 →
    /// 接近路点切下一个 → 末点到达收工。角色速度只影响耗时，不影响能否到达（任意角色/按不按 Shift 都收敛）。
    ///
    /// 安全网：起点门限 / 定位陈旧先保直行后硬中止 / 朝向陈旧停用转向保直行 / 卡住检测中止（统一收摊释放 W）。
    /// 线程模型：RunAsync 在后台线程跑（Task.Run 调用）；UI 层通过 StatusChanged/进度属性轮询展示。
    /// </summary>
    public sealed class PathPlayer
    {
        public const int VkW = 0x57;

        public enum RunState { Idle, Running, Finished, Aborted }

        private readonly Func<PathPose?> _poseProvider;
        private readonly IHeadingService _headingService;
        private readonly IPathActuator _actuator;
        private readonly Action<string>? _log;

        private volatile RunState _state = RunState.Idle;
        private string _abortReason = string.Empty;
        private int _waypointIndex;
        private double _distanceToTargetCm;

        public RunState State => _state;
        public string AbortReason => _abortReason;
        public int WaypointIndex => _waypointIndex;
        public double DistanceToTargetCm => _distanceToTargetCm;

        /// <summary>状态/进度文本（后台线程触发，UI 订阅需自行切线程）。</summary>
        public event Action<string>? StatusChanged;

        public PathPlayer(IPositionService positionService, IHeadingService headingService,
                          IPathActuator actuator, Action<string>? log = null)
            : this(() => positionService.Latest is { } s ? new PathPose(s.X, s.Y, s.Timestamp) : null,
                   headingService, actuator, log)
        {
        }

        /// <summary>通用定位来源入口：白银抓包定位等可直接传入最新姿态（X/Y 厘米 + 时间戳）。</summary>
        public PathPlayer(Func<PathPose?> poseProvider, IHeadingService headingService,
                          IPathActuator actuator, Action<string>? log = null)
        {
            _poseProvider = poseProvider;
            _headingService = headingService;
            _actuator = actuator;
            _log = log;
        }

        // ── 纯函数（可单测）──

        /// <summary>方位角：0°= -Y 方向（上），顺时针。与录制数据验证过的公式一致（误差 ≤3.3°）。</summary>
        public static double BearingDeg(double dx, double dy)
            => (Math.Atan2(dx, -dy) * 180.0 / Math.PI + 360.0) % 360.0;

        /// <summary>角度差规范化到 (-180, 180]。</summary>
        public static double Wrap180(double deg)
            => ((deg + 180.0) % 360.0 + 360.0) % 360.0 - 180.0;

        /// <summary>单拍转向量：偏差角 → 鼠标计数（限幅小步转 + 死区）。返回 0 表示不注入。</summary>
        public static int SteerCounts(double errDeg, double degPerCount, int maxCounts, double deadbandDeg)
        {
            if (Math.Abs(errDeg) < deadbandDeg) return 0;
            var counts = (int)Math.Round(errDeg / degPerCount);
            if (counts > maxCounts) counts = maxCounts;
            if (counts < -maxCounts) counts = -maxCounts;
            return counts;
        }

        /// <summary>路点抽稀：相邻路点最小间距（厘米），生成路线文件用。</summary>
        public static Models.Pathing.PathRoute ThinRoute(System.Collections.Generic.IEnumerable<(double X, double Y, double? Heading)> points, int minGapCm = 200)
        {
            var route = new Models.Pathing.PathRoute();
            double? lx = null, ly = null;
            foreach (var (x, y, h) in points)
            {
                if (lx.HasValue)
                {
                    var ddx = x - lx.Value; var ddy = y - ly.Value;
                    if (Math.Sqrt(ddx * ddx + ddy * ddy) < minGapCm) continue;
                }
                route.Waypoints.Add(new PathWaypoint { X = x, Y = y, HeadingHint = h });
                lx = x; ly = y;
            }
            return route;
        }

        // ── 主循环 ──

        /// <summary>跑一条路线（阻塞直到完成/中止/取消；调用方放 Task.Run）。</summary>
        public async Task RunAsync(PathRoute route, PathPlayerConfig cfg, CancellationToken ct)
        {
            if (_state == RunState.Running) throw new InvalidOperationException("PathPlayer 已在运行");
            if (route.Waypoints.Count == 0) throw new ArgumentException("路线为空", nameof(route));
            _state = RunState.Running;
            _abortReason = string.Empty;
            _waypointIndex = 0;
            var wDown = false;
            try
            {
                Say($"[PathPlayer] 开跑：{route.Name}，{route.Waypoints.Count} 个路点");

                // 起点门限：离首路点太远说明起点不对，硬拒绝
                var p0 = _poseProvider();
                if (p0 is not { } start) { Abort("无定位数据：请先开启抓包定位"); return; }
                var d0 = DistCm(start.X, start.Y, route.Waypoints[0]);
                if (d0 > cfg.StartGateRadiusCm) { Abort($"起点偏离首路点 {d0:F0}cm，超过门限 {cfg.StartGateRadiusCm}cm"); return; }

                var stuckAnchor = start;
                var stuckAnchorMs = NowMs();
                var staleSinceMs = 0L;
                var hasStaleAnchor = false;
                long lastInjectMs = 0; // 不能写 long.MinValue：now - long.MinValue 会溢出成负数，转向注入永远不触发
                // 先转后走状态：朝向偏差大时先松 W 原地转，进入滞回角再按 W；转不动则临时降级直行。
                var wasTurning = false;
                var turnSinceMs = 0L;
                var turnStartErr = 0.0;
                var noProgressWarned = false;
                var forceWalkUntilMs = 0L;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var now = NowMs();
                    var posOpt = _poseProvider();

                    // ── 定位新鲜度 ──
                    if (posOpt is not { } pos || now - pos.Timestamp.Ticks / TimeSpan.TicksPerMillisecond > cfg.PositionStaleMs)
                    {
                        if (!hasStaleAnchor) { staleSinceMs = now; hasStaleAnchor = true; }
                        if (now - staleSinceMs > cfg.PositionStaleAbortMs)
                            { Abort("定位长时间无更新（切图/掉线？），中止"); return; }
                        await TickDelay(cfg, ct);   // 保直行等待
                        continue;
                    }
                    hasStaleAnchor = false;

                    // ── 路点推进 ──
                    while (_waypointIndex < route.Waypoints.Count - 1 &&
                           DistCm(pos.X, pos.Y, route.Waypoints[_waypointIndex]) < cfg.ArriveRadiusCm)
                    {
                        _waypointIndex++;
                        Say($"[PathPlayer] 到达路点 {_waypointIndex}/{route.Waypoints.Count}");
                    }
                    var last = route.Waypoints[^1];
                    var distLast = DistCm(pos.X, pos.Y, last);
                    _distanceToTargetCm = distLast;
                    if (_waypointIndex == route.Waypoints.Count - 1 && distLast < cfg.ArriveRadiusCm)
                    {
                        _state = RunState.Finished;
                        Say($"[PathPlayer] 到达终点（{distLast:F0}cm 内），收工");
                        return;
                    }

                    var target = route.Waypoints[_waypointIndex];
                    var bearing = BearingDeg(target.X - pos.X, target.Y - pos.Y);

                    // ── 朝向：角色当前朝哪边，决定现在是先转还是直接走（参考 TrustNTE PathPlayer）──
                    var h = _headingService.Latest;
                    var headingFresh = h != null &&
                        now - h.Timestamp.Ticks / TimeSpan.TicksPerMillisecond <= cfg.HeadingStaleMs &&
                        h.Confidence >= cfg.MinHeadingConfidence;
                    var err = headingFresh ? Wrap180(bearing - h!.HeadingDegrees) : 0.0;
                    var absErr = Math.Abs(err);

                    bool turning;
                    if (!headingFresh) turning = false;                 // 朝向不可用：只能直行兜底（有卡住检测）
                    else if (now < forceWalkUntilMs) turning = false;   // 刚判定转向无效，先直行试探一段
                    else if (wasTurning) turning = absErr > cfg.TurnResumeDeg;   // 滞回：转到滞回角内才起步
                    else turning = absErr > cfg.TurnFirstDeg;

                    // 转向无效（朝向卡住/注入没生效）→ 降级直行试探，避免原地死转
                    if (turning)
                    {
                        if (!wasTurning) { turnSinceMs = now; turnStartErr = absErr; }
                        else if (now - turnSinceMs > cfg.TurnNoProgressMs && absErr > turnStartErr - 5)
                        {
                            if (!noProgressWarned)
                            {
                                noProgressWarned = true;
                                Say($"[PathPlayer] 转向 {cfg.TurnNoProgressMs / 1000}s 偏差没收敛（{absErr:F0}°），降级直行试探");
                            }
                            turning = false;
                            forceWalkUntilMs = now + cfg.TurnNoProgressMs;
                            turnSinceMs = 0;
                        }
                    }
                    else if (now >= forceWalkUntilMs)
                    {
                        turnSinceMs = 0;
                        noProgressWarned = false;
                    }
                    wasTurning = turning;

                    // ── W 控制：朝向没对准时松开，对准后才按 W 前进 ──
                    if (!turning)
                    {
                        if (!wDown)
                        {
                            _actuator.KeyDown(VkW);
                            wDown = true;
                            stuckAnchorMs = now; // 重新起步，卡住窗口从头计时
                        }
                    }
                    else if (wDown)
                    {
                        _actuator.KeyUp(VkW);
                        wDown = false;
                    }

                    // ── 转向注入：偏差按 (目标方位 - 角色朝向) 计算，小步鼠标修正 ──
                    if (headingFresh && now - lastInjectMs >= cfg.TurnCooldownMs)
                    {
                        var counts = SteerCounts(err, cfg.DegPerCount, cfg.MaxCountsPerTick, cfg.DeadbandDeg);
                        if (counts != 0)
                        {
                            _actuator.MouseMoveRelative(counts, 0);
                            lastInjectMs = now;
                        }
                    }

                    // ── 卡住检测（只在按住 W 推进时检查；原地转向不算卡住）──
                    if (!wDown)
                    {
                        stuckAnchor = pos;
                        stuckAnchorMs = now;
                    }
                    else if (now - stuckAnchorMs >= cfg.StuckWindowMs)
                    {
                        var mdx = pos.X - stuckAnchor.X; var mdy = pos.Y - stuckAnchor.Y;
                        var moved = Math.Sqrt(mdx * mdx + mdy * mdy);
                        if (moved < cfg.StuckMinMoveCm)
                            { Abort($"卡住：{cfg.StuckWindowMs / 1000}s 位移仅 {moved:F0}cm（撞墙/被挡？）"); return; }
                        stuckAnchor = pos;
                        stuckAnchorMs = now;
                    }

                    await TickDelay(cfg, ct);
                }
            }
            catch (OperationCanceledException)
            {
                _state = RunState.Aborted;
                _abortReason = "手动停止";
                Say("[PathPlayer] 手动停止");
            }
            finally
            {
                if (wDown) _actuator.KeyUp(VkW);
            }

            void Abort(string reason)
            {
                _state = RunState.Aborted;
                _abortReason = reason;
                Say($"[PathPlayer] 中止：{reason}");
            }
        }

        private static Task TickDelay(PathPlayerConfig cfg, CancellationToken ct)
            => Task.Delay(cfg.TickMs, ct);

        private static double DistCm(double x, double y, PathWaypoint wp)
        {
            var dx = wp.X - x; var dy = wp.Y - y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static long NowMs() => DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond;

        private void Say(string msg)
        {
            _log?.Invoke(msg);
            StatusChanged?.Invoke(msg);
        }
    }
}
