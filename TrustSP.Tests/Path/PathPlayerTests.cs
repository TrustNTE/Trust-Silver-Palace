using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models.Heading;
using TrustSP.Models.Pathing;
using TrustSP.Models.Position;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Pathing;
using Xunit;

namespace TrustSP.Tests.Pathing
{
    /// <summary>PathPlayer 闭环核心测试：纯函数 + Fake 传感器/执行器的整跑。</summary>
    public class PathPlayerTests
    {
        // ── Fake ──
        private sealed class FakePos : IPositionService
        {
            public PositionSample? Latest { get; set; }
            public bool IsRunning => true;
            public int FrameCount => 0;
            public string? DeviceName => null;
            public string ProfileText => "fake";
            public event Action<PositionSample>? PositionChanged;
            public event Action<string>? StatusChanged;
            public void Acquire(string owner) { }
            public void Release(string owner) { }
            public void Start() { }
            public void Stop() { }
        }

        private sealed class FakeHead : IHeadingService
        {
            public HeadingResult? Latest { get; set; }
            public bool IsRunning => true;
            public event Action<HeadingResult>? HeadingChanged;
            public event Action<string>? StatusChanged;
            public HeadingResult? Detect(OpenCvSharp.Mat fullFrame) => Latest;
            public HeadingResult? DetectMinimap(OpenCvSharp.Mat minimap) => Latest;
            public void Start() { }
            public void Stop() { }
        }

        private sealed class FakeAct : IPathActuator
        {
            public int WDown, WUp;
            public List<int> Injects = new();
            public void KeyDown(int vk) { if (vk == PathPlayer.VkW) WDown++; }
            public void KeyUp(int vk) { if (vk == PathPlayer.VkW) WUp++; }
            public void MouseMoveRelative(int dx, int dy) => Injects.Add(dx);
        }

        private static PositionSample Pos(double x, double y)
            => new PositionSample(x, y, 0, 0, 0, 0, "野外", DateTime.Now, "main");

        private static HeadingResult Head(double deg)
            => new HeadingResult(deg, 0.95, default, default, DateTime.Now);

        private static PathPlayerConfig FastCfg() => new PathPlayerConfig
        {
            TickMs = 10, TurnCooldownMs = 20, StuckWindowMs = 500, StuckMinMoveCm = 50,
            PositionStaleMs = 5000, HeadingStaleMs = 5000, PositionStaleAbortMs = 60000,
            MaxCountsPerTick = 500, DeadbandDeg = 2, ArriveRadiusCm = 300, StartGateRadiusCm = 5000,
        };

        // ── 纯函数 ──
        [Theory]
        [InlineData(0, -100, 0)]      // 向 -Y（上）= 0°
        [InlineData(100, 0, 90)]      // 向 +X（右）= 90°
        [InlineData(0, 100, 180)]     // 向 +Y（下）= 180°
        [InlineData(-100, 0, 270)]    // 向 -X（左）= 270°
        public void Bearing_四象限(double dx, double dy, double expect)
            => Assert.Equal(expect, PathPlayer.BearingDeg(dx, dy), 3);

        [Theory]
        [InlineData(10, 10)]
        [InlineData(350, -10)]
        [InlineData(179, 179)]
        [InlineData(-179, -179)]
        public void Wrap180_规范化(double deg, double expect)
            => Assert.Equal(expect, PathPlayer.Wrap180(deg), 3);

        [Fact]
        public void Steer_死区不注入()
            => Assert.Equal(0, PathPlayer.SteerCounts(3, 0.07, 500, 6));

        [Fact]
        public void Steer_限幅小步转()
        {
            var c = PathPlayer.SteerCounts(90, 0.07, 70, 6);
            Assert.Equal(70, c);                       // 90° 应注入 1286，但被限到 70
            Assert.Equal(-70, PathPlayer.SteerCounts(-90, 0.07, 70, 6));
        }

        [Fact]
        public void Thin_抽稀保留间距()
        {
            var pts = new List<(double, double, double?)>
            {
                (0, 0, null), (50, 0, null), (300, 0, 10.0), (340, 0, null), (700, 0, null),
            };
            var r = PathPlayer.ThinRoute(pts, 200);
            Assert.Equal(3, r.Waypoints.Count);
            Assert.Equal(700, r.Waypoints[2].X);
        }

        // ── 整跑（Fake）──

        [Fact]
        public async Task 直线路线_假传感器跟随_最终到达()
        {
            var pos = new FakePos { Latest = Pos(0, 0) };
            var head = new FakeHead { Latest = Head(0) };   // 角色面朝上（0°）
            var act = new FakeAct();
            var player = new PathPlayer(pos, head, act);

            // 路线：从 (0,0) 到 (0,-5000)，50cm/步 直线。Fake：每次鼠标注入后让"角色"朝目标方向修正一点
            var route = new PathRoute { Name = "t", Waypoints = new() };
            for (int i = 0; i <= 10; i++) route.Waypoints.Add(new PathWaypoint { X = 0, Y = -500.0 * i });

            using var cts = new CancellationTokenSource(30_000);
            // 注入即转向的模拟：后台推进位置/朝向（模拟游戏角色 450cm/s 跟随转向）
            var sim = Task.Run(async () =>
            {
                double x = 0, y = 0, hdg = 0;
                // 注意：不能在这里用 player.State == Running 当循环条件——Task.Run 可能先于 RunAsync 设置 Running 执行，
// 导致模拟线程直接退出、位置永不更新而被卡住检测误杀。改为跑到取消为止（RunAsync 返回后测试会 Cancel）。
                while (!cts.IsCancellationRequested)
                {
                    foreach (var dx in act.Injects.ToArray())
                    {
                        act.Injects.Clear();
                        hdg = (hdg + dx * 0.07) % 360;
                    }
                    // 朝当前 hdg 前进 45cm/tick
                    var rad = hdg * Math.PI / 180;
                    x += Math.Sin(rad) * 45; y += -Math.Cos(rad) * 45;
                    pos.Latest = Pos(x, y);
                    head.Latest = Head((hdg + 360) % 360);
                    await Task.Delay(10);
                }
            });

            await player.RunAsync(route, FastCfg(), cts.Token);
            cts.Cancel();
            await sim;

            Assert.Equal(PathPlayer.RunState.Finished, player.State);
            Assert.True(act.WDown >= 1);
            Assert.Equal(act.WDown, act.WUp);   // W 必须成对释放
        }

        [Fact]
        public async Task 起点超门限_拒绝开跑()
        {
            var pos = new FakePos { Latest = Pos(99999, 0) };
            var player = new PathPlayer(pos, new FakeHead(), new FakeAct());
            var route = new PathRoute { Name = "t", Waypoints = { new PathWaypoint { X = 0, Y = 0 } } };

            await player.RunAsync(route, FastCfg(), CancellationToken.None);

            Assert.Equal(PathPlayer.RunState.Aborted, player.State);
            Assert.Contains("起点偏离", player.AbortReason);
        }

        [Fact]
        public async Task 无定位_拒绝开跑()
        {
            var player = new PathPlayer(new FakePos(), new FakeHead(), new FakeAct());
            var route = new PathRoute { Name = "t", Waypoints = { new PathWaypoint { X = 0, Y = 0 } } };

            await player.RunAsync(route, FastCfg(), CancellationToken.None);

            Assert.Equal(PathPlayer.RunState.Aborted, player.State);
            Assert.Contains("无定位", player.AbortReason);
        }

        [Fact]
        public async Task 位置不动_卡住中止且释放W()
        {
            var pos = new FakePos { Latest = Pos(0, 0) };   // 永远不动 → 卡住
            var head = new FakeHead { Latest = Head(90) };  // 朝向偏离 → 会一直注入转向
            var act = new FakeAct();
            var player = new PathPlayer(pos, head, act);
            var route = new PathRoute { Name = "t", Waypoints = { new PathWaypoint { X = 0, Y = 0 }, new PathWaypoint { X = 0, Y = -2000 } } };

            await player.RunAsync(route, FastCfg(), CancellationToken.None);

            Assert.Equal(PathPlayer.RunState.Aborted, player.State);
            Assert.Contains("卡住", player.AbortReason);
            Assert.Equal(act.WDown, act.WUp);
        }
    }
}
