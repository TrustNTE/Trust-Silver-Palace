using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using TrustSP.Models.Macro;
using TrustSP.Models.Pathing;
using TrustSP.Services.Implementations;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Pathing;
using TrustSP.Services.Position.Silver;

namespace TrustSP.ViewModels.Pages
{
    /// <summary>路线走位页 ViewModel：选路线 → 开跑 → PathPlayer 闭环走到终点。与宏回放完全独立。</summary>
    public partial class PathPlayerPageViewModel : ObservableObject
    {
        private readonly IPositionService _positionService;
        private readonly SilverLocationTracker _silverTracker;
        private readonly IHeadingService _headingService;
        private readonly IConfigService _configService;
        private readonly IFileDialogService _fileDialogService;
        private readonly ILogService _log;

        private static string RouteDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "Routes");
        private static string MacroDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "Macros");

        private CancellationTokenSource? _cts;
        private PathPlayer? _player;
        private PathRoute? _runningRoute;
        private bool _headingWasRunning;
        private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

        public sealed record RouteRow(string FileName, string Display, int WaypointCount);

        [ObservableProperty] private ObservableCollection<RouteRow> _routes = new();
        [ObservableProperty] private RouteRow? _selectedRoute;
        [ObservableProperty] private string _statusText = "待机";
        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private string _progressText = string.Empty;

        // 可编辑参数（文本框绑定，开跑时解析并持久化）
        [ObservableProperty] private string _degPerCountText = "0.07";
        [ObservableProperty] private string _arriveRadiusText = "300";
        [ObservableProperty] private string _startGateText = "5000";

        public PathPlayerPageViewModel(
            IPositionService positionService,
            SilverLocationTracker silverTracker,
            IHeadingService headingService,
            IConfigService configService,
            IFileDialogService fileDialogService,
            ILogService log)
        {
            _positionService = positionService;
            _silverTracker = silverTracker;
            _headingService = headingService;
            _configService = configService;
            _fileDialogService = fileDialogService;
            _log = log;

            var cfg = _configService.Load().PathPlayer;
            _degPerCountText = cfg.DegPerCount.ToString("0.####");
            _arriveRadiusText = cfg.ArriveRadiusCm.ToString();
            _startGateText = cfg.StartGateRadiusCm.ToString();

            _progressTimer.Tick += (_, _) =>
            {
                var p = _player; var r = _runningRoute;
                if (p is null || r is null) { ProgressText = string.Empty; return; }
                ProgressText = $"路点 {Math.Min(p.WaypointIndex + 1, r.Waypoints.Count)}/{r.Waypoints.Count} · 距目标 {p.DistanceToTargetCm:F0}cm";
            };
        }

        // ── 定位来源（白银抓包优先，旧协议作为兜底）──

        /// <summary>取最新定位姿态：白银与旧协议都可用时取时间戳更新的一路。</summary>
        private PathPose? GetLatestPose()
        {
            var silver = _silverTracker.Last;
            var silverTicks = _silverTracker.LastUpdatedTicks;
            var silverTs = silverTicks > 0 ? new DateTime(silverTicks) : DateTime.MinValue;
            var legacy = _positionService.Latest;
            if (silver != null && (legacy == null || silverTs >= legacy.Timestamp))
                return new PathPose(silver.X, silver.Y, silverTs);
            return legacy != null ? new PathPose(legacy.X, legacy.Y, legacy.Timestamp) : null;
        }

        /// <summary>是否有可用的实时定位源：白银抓包最近 2 秒内有帧，或旧协议定位服务在跑。</summary>
        private bool HasLivePositionSource()
        {
            var ticks = _silverTracker.LastUpdatedTicks;
            bool silverFresh = _silverTracker.Last != null && ticks > 0 &&
                               DateTime.Now.Ticks - ticks <= TimeSpan.FromSeconds(2).Ticks;
            return silverFresh || _positionService.IsRunning;
        }

        // ── 路线列表 ──

        [RelayCommand]
        private void RefreshRoutes()
        {
            Routes.Clear();
            Directory.CreateDirectory(RouteDir);
            foreach (var f in Directory.GetFiles(RouteDir, "*.path.json").OrderByDescending(File.GetLastWriteTime))
            {
                int n = -1;
                try
                {
                    var r = JsonSerializer.Deserialize<PathRoute>(File.ReadAllText(f));
                    n = r?.Waypoints.Count ?? -1;
                }
                catch { n = -1; }
                Routes.Add(new RouteRow(Path.GetFileName(f), $"{Path.GetFileNameWithoutExtension(f)}（{(n < 0 ? "损坏" : $"{n} 点")}）", n));
            }
        }

        /// <summary>从录制文件（含定位轨迹的宏 .json）抽稀生成路线。</summary>
        [RelayCommand]
        private void ImportRoute()
        {
            var path = _fileDialogService.PickOpenFile("宏文件 (*.json)|*.json", MacroDir);
            if (path is null) return;
            try
            {
                var mf = JsonSerializer.Deserialize<MacroFile>(File.ReadAllText(path));
                var track = mf?.PositionTrack;
                if (track is null || track.Count < 2)
                {
                    StatusText = "该文件没有定位轨迹（需用含定位的模式录制）";
                    return;
                }
                var route = PathPlayer.ThinRoute(track.Select(p => (p.Position.X, p.Position.Y, p.HeadingDeg)));
                if (route.Waypoints.Count < 2)
                {
                    StatusText = "轨迹太短，抽稀后不足 2 个路点";
                    return;
                }
                route.Name = Path.GetFileNameWithoutExtension(path);
                Directory.CreateDirectory(RouteDir);
                var target = Path.Combine(RouteDir, route.Name + ".path.json");
                File.WriteAllText(target, JsonSerializer.Serialize(route, new JsonSerializerOptions { WriteIndented = true }));
                _log.LogInfo($"[路线] 已从 {Path.GetFileName(path)} 生成 {route.Waypoints.Count} 个路点 → {target}");
                StatusText = $"已生成路线：{route.Name}（{route.Waypoints.Count} 点）";
                RefreshRoutes();
            }
            catch (Exception ex)
            {
                StatusText = $"导入失败：{ex.Message}";
            }
        }

        // ── 开跑 / 停止 ──

        [RelayCommand]
        private async Task StartAsync()
        {
            if (IsRunning) return;
            if (SelectedRoute is null) { StatusText = "请先选择一条路线"; return; }
            if (!HasLivePositionSource()) { StatusText = "请先开启抓包定位（启动页打开抓包，或先打开定位地图自动开启）"; return; }

            // 参数解析
            if (!double.TryParse(DegPerCountText, out var dpc) || dpc <= 0) { StatusText = "每计数角度必须是正数"; return; }
            if (!int.TryParse(ArriveRadiusText, out var arrive) || arrive <= 0) { StatusText = "到达半径必须是正整数"; return; }
            if (!int.TryParse(StartGateText, out var gate) || gate <= 0) { StatusText = "起点门限必须是正整数"; return; }
            _configService.Update(c =>
            {
                c.PathPlayer.DegPerCount = dpc;
                c.PathPlayer.ArriveRadiusCm = arrive;
                c.PathPlayer.StartGateRadiusCm = gate;
            });
            var cfg = _configService.Load().PathPlayer;

            PathRoute route;
            try
            {
                route = JsonSerializer.Deserialize<PathRoute>(File.ReadAllText(Path.Combine(RouteDir, SelectedRoute.FileName)))!;
            }
            catch (Exception ex) { StatusText = $"路线读取失败：{ex.Message}"; return; }

            // 朝向：wasRunning 护栏（与录制页同一纪律）
            _headingWasRunning = _headingService?.IsRunning == true;
            if (!_headingWasRunning) _headingService.Start();
            // 旧协议定位服务若在跑才加租约；白银只跑 IDpsCoreService 时不拉起旧抓包。
            bool legacyLeaseHeld = false;
            if (_positionService.IsRunning)
            {
                _positionService.Acquire("PathPlayer");
                legacyLeaseHeld = true;
            }

            IsRunning = true;
            StatusText = $"走位中：{route.Name}";
            _runningRoute = route;
            _player = new PathPlayer(GetLatestPose, _headingService, new Win32PathActuator(),
                msg => _log.LogInfo(msg));
            _cts = new CancellationTokenSource();
            _progressTimer.Start();

            try
            {
                await Task.Run(() => _player.RunAsync(route, cfg, _cts.Token));
                StatusText = _player.State == PathPlayer.RunState.Finished
                    ? $"✅ 到达终点：{route.Name}"
                    : $"⛔ 中止：{_player.AbortReason}";
            }
            catch (Exception ex)
            {
                StatusText = $"异常：{ex.Message}";
                _log.LogError($"[PathPlayer] 异常: {ex}");
            }
            finally
            {
                _progressTimer.Stop();
                ProgressText = string.Empty;
                if (legacyLeaseHeld) _positionService.Release("PathPlayer");
                if (!_headingWasRunning) _headingService.Stop();
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
                _player = null;
                _runningRoute = null;
            }
        }

        [RelayCommand]
        private void Stop()
        {
            _cts?.Cancel();
        }
    }
}
