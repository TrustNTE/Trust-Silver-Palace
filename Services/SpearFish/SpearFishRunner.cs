using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenCvSharp;
using TrustSP.Helpers;
using TrustSP.Models.TaskConfigs;
using TrustSP.Services.Game;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Templates;
using Size = OpenCvSharp.Size;

namespace TrustSP.Services.SpearFish;

public sealed partial class SpearFishRunner : ObservableObject
{
    private readonly ILogService _log;
    private readonly IInputRouter _router;
    private readonly NteFishingCatchBattleTemplateService _templates;
    private readonly FishingCatchBattleConfig _config;
    private readonly SpearFishSwarmAnalyzer _analyzer = new();
    private readonly SpearFishModuleExecutor _executor;

    private ScreenCapturer? _capturer;
    private IntPtr _hwnd;
    private CancellationTokenSource? _cts;

    [ObservableProperty]
    private bool _isRunning;

    public string ToggleText => IsRunning ? "停止" : "启动";

    /// <summary>捕鱼次数（转发配置，供 UI 绑定）。</summary>
    public int FishCount => _config.FishCount;

    public SpearFishRunner(ILogService log, IInputRouter router, NteFishingCatchBattleTemplateService templates, FishingCatchBattleConfig config)
    {
        _log = log;
        _router = router;
        _templates = templates;
        _config = config;
        _executor = new SpearFishModuleExecutor(router, log);
        _config.PropertyChanged += OnConfigFishCountChanged;
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(ToggleText));

    /// <summary>配置里的捕鱼次数变化 → 转发给 UI 绑定的 FishCount。</summary>
    private void OnConfigFishCountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FishingCatchBattleConfig.FishCount))
            OnPropertyChanged(nameof(FishCount));
    }

    [RelayCommand]
    private void Toggle()
    {
        if (IsRunning) Stop(); else Start();
    }

    public void Start()
    {
        if (IsRunning) { Stop(); return; }

        if (!EngineGuard.EnsureReady()) return;

        if (!TryBindWindow())
        {
            _log.LogError("[捕鱼] 未找到游戏窗口，请先启动白银之城");
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsRunning = true;
        _log.LogInfo("[捕鱼] 启动：E>W>Q 优先级 · 切武器 + 左右键发射 · 识别鱼池已空后按配置决策 · 受截图引擎总开关管控");
        _ = Task.Run(() => MainLoop(ct));
    }

    public void Stop()
    {
        bool had = IsRunning || _cts != null;
        _cts?.Cancel();
        if (had) _log.LogInfo("[捕鱼] 停止");
    }

    /// <summary>清空捕鱼次数（供 UI「清空次数」按钮调用）。</summary>
    public void ClearFishCount()
    {
        _config.FishCount = 0;
        _log.LogInfo("[捕鱼] 已清空捕鱼次数");
    }

    /// <summary>
    /// 零异常延迟：不把令牌传给 Task.Delay（那会制造取消任务并在输出窗口刷
    /// TaskCanceledException——即使被 catch 也照样打印）。改 50ms 小步轮询，
    /// 停止最迟 50ms 内安静返回，全程不产生任何异常。
    /// </summary>
    private static async Task DelaySafe(int milliseconds, CancellationToken ct)
    {
        for (int waited = 0; waited < milliseconds; waited += 50)
        {
            if (ct.IsCancellationRequested) return;
            await Task.Delay(50);
        }
    }

    private bool TryBindWindow()
    {
        var process = Process.GetProcessesByName(
            Path.GetFileNameWithoutExtension(GameConstants.GameExe)).FirstOrDefault();
        if (process == null) return false;
        _hwnd = NativeMethods.FindWindow(GameConstants.GameWindowClass, null!);
        return _hwnd != IntPtr.Zero;
    }

    private async Task MainLoop(CancellationToken ct)
    {
        _capturer ??= new ScreenCapturer();
        int failStreak = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // ── 闸门：截图引擎停止 → 捕鱼自动停止 ──
                    if (!EngineGuard.IsReady)
                    {
                        _log.LogInfo("[捕鱼] 检测到截图引擎已停止 → 捕鱼自动停止");
                        return;
                    }

                    using var raw = _capturer.Capture(_hwnd, "PrintWindow");
                    if (raw is null || raw.Empty()) throw new InvalidOperationException("截帧为空");
                    using var frame = EnsureDesignResolution(raw);
                    failStreak = 0;

                    var fishing = _templates.MatchAny(frame, SpearFishButtonModules.Fishing.SearchRoi, SpearFishButtonModules.Fishing.TemplateName);
                    var harpoon = _templates.MatchAny(frame, SpearFishButtonModules.Harpoon.SearchRoi, SpearFishButtonModules.Harpoon.TemplateName);
                    var net = _templates.MatchAny(frame, SpearFishButtonModules.FishingNet.SearchRoi, SpearFishButtonModules.FishingNet.TemplateName);
                    var torpedo = _templates.MatchAny(frame, SpearFishButtonModules.Torpedo.SearchRoi, SpearFishButtonModules.Torpedo.TemplateName);
                    var start = _templates.MatchAny(frame, SpearFishButtonModules.StartFishing.SearchRoi, SpearFishButtonModules.StartFishing.TemplateName);
                    var blank = _templates.MatchAny(frame, SpearFishButtonModules.ClickBlank.SearchRoi, SpearFishButtonModules.ClickBlank.TemplateName);
                    var pondEmpty = _templates.MatchAny(frame, SpearFishButtonModules.FishPondEmpty.SearchRoi, SpearFishButtonModules.FishPondEmpty.TemplateName);

                    _log.LogDebug("[捕鱼][识别] " +
                        $"捕鱼F={(fishing is not null ? "找到" : "未找到")}｜" +
                        $"开始捕鱼={(start is not null ? "找到" : "未找到")}｜" +
                        $"点击空白={(blank is not null ? "找到" : "未找到")}｜" +
                        $"鱼池已空={(pondEmpty is not null ? "找到" : "未找到")}｜" +
                        $"鱼叉={(harpoon is not null ? "找到" : "未找到")}｜" +
                        $"渔网={(net is not null ? "找到" : "未找到")}｜" +
                        $"鱼雷={(torpedo is not null ? "找到" : "未找到")}");

                    // 鱼池已空 → 根据配置决策（关机 / 停止捕鱼大作战），优先于其他分支
                    if (pondEmpty is not null)
                    {
                        _log.LogInfo("[捕鱼] 识别到「鱼池已空」");
                        if (_config.ShutdownOnPondEmpty)
                        {
                            _log.LogWarning("[捕鱼] 鱼池已空 → 触发关机（60 秒后关机）");
                            Process.Start(new ProcessStartInfo("shutdown", "/s /t 60") { CreateNoWindow = true, UseShellExecute = false });
                        }
                        if (_config.StopOnPondEmpty)
                        {
                            _log.LogInfo("[捕鱼] 鱼池已空 → 停止捕鱼大作战");
                            return;
                        }
                        // 两个开关都关：仅记录，继续后续正常流程（避免本帧误判为其他状态）
                        await DelaySafe(500, ct);
                        continue;
                    }

                    if (blank is not null)
                    {
                        _log.LogInfo("[捕鱼] 识别到「点击空白继续」→ Esc 结束本轮");
                        _executor.Execute(SpearFishButtonModules.ClickBlank, _hwnd, blank.Value);
                        _config.FishCount++;
                        _log.LogInfo($"[捕鱼] 本轮结束，捕鱼次数 +1（当前 {_config.FishCount}）");
                        await DelaySafe(800, ct);
                        continue;
                    }

                    if (fishing is not null)
                    {
                        _log.LogInfo("[捕鱼] 识别到「捕鱼」交互提示 → F 进入钓鱼");
                        _executor.Execute(SpearFishButtonModules.Fishing, _hwnd, fishing.Value);
                        await DelaySafe(800, ct);
                        continue;
                    }

                    if (start is not null)
                    {
                        _log.LogInfo("[捕鱼] 识别到「开始捕鱼」→ 点击进入");
                        _executor.Execute(SpearFishButtonModules.StartFishing, _hwnd, start.Value);
                        await DelaySafe(800, ct);
                        continue;
                    }

                    bool inAimMode = harpoon is not null || net is not null || torpedo is not null;
                    var swarm = _analyzer.Analyze(frame);
                    _log.LogDebug($"[捕鱼][识别] 鱼群={(swarm.HasFish ? "检测到" : "未检测到")}｜瞄准态={(inAimMode ? "是" : "否")}");

                    if (swarm.HasFish && inAimMode)
                    {
                        var module =
                            torpedo is not null ? SpearFishButtonModules.Torpedo :
                            net is not null ? SpearFishButtonModules.FishingNet :
                            harpoon is not null ? SpearFishButtonModules.Harpoon :
                            null;

                        if (module is not null)
                        {
                            _log.LogInfo($"[捕鱼] 决策(E>W>Q)：{module.ChineseName} → 瞄准+切换+左右键发射");
                            _executor.Execute(module, _hwnd, module.SearchRoi, swarm.BestWindow);
                            await DelaySafe(1200, ct);
                            continue;
                        }
                    }
                    else if (swarm.HasFish && !inAimMode)
                    {
                        _log.LogDebug("[捕鱼] 鱼群出现但武器栏不可见（未进捕鱼模式），不开火");
                    }

                    await DelaySafe(200, ct);
                }
                catch (Exception ex)
                {
                    failStreak++;
                    if (failStreak >= 10)
                    {
                        _log.LogError($"[捕鱼] 连续截帧失败 {failStreak} 次，已自动停止：{ex.Message}");
                        return;
                    }
                    _log.LogWarning($"[捕鱼] 本帧处理失败（连续 {failStreak}/10）：{ex.Message}");
                    await DelaySafe(500, ct);
                }
            }
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static Mat EnsureDesignResolution(Mat raw)
    {
        if (raw.Width == 1920 && raw.Height == 1080)
            return raw.Clone();
        var scaled = new Mat();
        Cv2.Resize(raw, scaled, new Size(1920, 1080));
        return scaled;
    }
}
