using Microsoft.Extensions.DependencyInjection;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TrustSP.Helpers;
using TrustSP.Services;
using TrustSP.Services.AutoBattle;
using TrustSP.Services.AutoMail;
using TrustSP.Services.AutoStory;
using TrustSP.Services.MainUi;
using TrustSP.Services.Dps;
using TrustSP.Services.Dps.LocalV2;
using TrustSP.Services.Dps.Silver;
using TrustSP.Services.Implementations;
using TrustSP.Services.Interfaces;
using TrustSP.Services.Interfaces.Implementations;
using TrustSP.Services.Macro;
using TrustSP.Services.Scripting;
using TrustSP.Services.SpearFish;
using TrustSP.Services.VersionActivity;
using TrustSP.ViewModels;
using TrustSP.ViewModels.Pages;
using TrustSP.Infrastructure.ScarletGambit;
using TrustSP.Models.Ocr;
using TrustSP.Models.ScarletGambit;
using TrustSP.Services.Activities.ScarletGambit;
using TrustSP.Services.Ocr;
using TrustSP.ViewModels.Pages.VersionActivity.FishingCatchBattle;
using TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit;
using TrustSP.Views;
using TrustSP.Views.Pages;
using TrustSP.Views.Pages.VersionActivity.FishingCatchBattle;
using TrustSP.Views.Pages.VersionActivity.ScarletGambit;
using Wpf.Ui;
using Wpf.Ui.Appearance;
using Wpf.Ui.DependencyInjection;
using TrustSP.Services.Templates;
using TrustSP.Services.ChildSession;




namespace TrustSP
{
    public partial class App : Application
    {
        public static IServiceProvider ServiceProvider { get; private set; } = null!;

        // 区分 --start 和 --auto 的属性
        private static readonly HashSet<string> _loggedCrashKeys = new();
        public static bool IsAutoStartCommand { get; private set; } = false;  // --auto 或 --start：静默后台
        public static bool IsAutoStartEngine { get; private set; } = false;   // 仅 --start：静默并自动开启引擎
        /// <summary>当前进程是否由桌面分身启动到子会话中；该实例不能再嵌套启动桌面分身，退出时也不能注销自身会话。</summary>
        public static bool IsChildSessionInstance { get; private set; } = false;

        private static Mutex? _mutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            try { System.IO.Directory.CreateDirectory(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs")); } catch { }

            // 更新器自更新落地：更新器运行时无法覆盖自身，发布包把新版更新器同时放成 TrustSP.update.exe.new，
            // 由主程序在更新器已退出后启动时换成正式文件，避免主程序内置的 UpdaterSha256 与磁盘上的旧更新器对不上
            TryApplyPendingUpdater();


            _mutex = new Mutex(true, @"Local\TrustSP_SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                System.Windows.MessageBox.Show("TrustSP 已经在运行中！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                Environment.Exit(0);
                return;
            }

            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ElevationHelper.EnsureElevated();

            base.OnStartup(e);

            IsChildSessionInstance = e.Args.Contains(ChildSessionProcessLauncher.ChildSessionArgument);

            // 分别解析参数
            if (e.Args.Contains("--auto"))
            {
                IsAutoStartCommand = true; // 静默待命
            }
            if (e.Args.Contains("--start"))
            {
                IsAutoStartCommand = true; // 静默隐藏
                IsAutoStartEngine = true;  // 并自动开启截图引擎
            }

            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                args.SetObserved();
                var ex = args.Exception?.InnerException;
                if (ex is not TaskCanceledException && ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[全局拦截] 未处理的 Task 异常: {ex?.Message}");
                }
            };

            this.DispatcherUnhandledException += (s, args) =>
            {
                try
                {
                    if (args.Exception is TaskCanceledException || args.Exception is OperationCanceledException)
                    { args.Handled = true; return; }

                    string key = args.Exception.GetType().Name + "|" +
                                 (args.Exception.InnerException?.Message ?? args.Exception.Message);

                    // 只有第一次出现该异常时才写日志
                    if (_loggedCrashKeys.Add(key))
                    {
                        string logDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                        System.IO.Directory.CreateDirectory(logDir);
                        System.IO.File.AppendAllText(
                            System.IO.Path.Combine(logDir, "ui_crash.log"),
                            $"[{DateTime.Now:HH:mm:ss}] {args.Exception}\n---\n");
                    }
                    args.Handled = true;
                }
                catch { args.Handled = true; }
            };

            try
            {
                WaitForUpdaterExit(e.Args);

                var services = new ServiceCollection();

                // 基础服务
                services.AddSingleton<IConfigService, ConfigService>();
                services.AddSingleton<IGameService, GameService>();
                services.AddSingleton<IInputService, InputService>();
                services.AddSingleton<INteInteractionService, NteInteractionService>();
                services.AddSingleton<ILogService, LogService>();
                // OCR：单例模型复用，模型目录默认自动探测 Assets\Models\Ocr_Models；预热默认关闭（首次识别惰性加载）
                services.AddSingleton(new OcrOptions());
                services.AddSingleton<IOcrService, OcrService>();
                services.AddSingleton<IScarletOcrReader, ScarletOcrReaderAdapter>();
                // 白银之城战斗日志走 TCP + AES-256-GCM（cmd 23800），旧 NTE UDP 位域引擎解不出任何字段，
                // 因此 IDpsCoreService 改注册 Silver 实现；DpsLocalEngineV2 保留代码不再挂载。
                // 定位跟踪器是共享单例：DPS 抓包启动时 Attach，定位地图窗口订阅同一个实例拿实时坐标。
                services.AddSingleton<TrustSP.Services.Position.Silver.SilverLocationTracker>();
                // 邮件状态跟踪器：复用同一条白银抓包链路，AutoMailService 根据 20601/20605 判断是否需要进邮箱
                services.AddSingleton<TrustSP.Services.AutoMail.SilverMailTracker>();
                services.AddSingleton<IDpsCoreService, DpsSilverEngine>();

                services.AddSingleton<LauncherService>();
                services.AddSingleton<TrustSP.Services.LauncherButtonTemplateService>(); // 启动器 update_btn / start_btn 模板
                services.AddSingleton<AutomationService>();
                services.AddSingleton<IAutomationContext>(sp => sp.GetRequiredService<AutomationService>());
                services.AddSingleton<UpdateService>();
                services.AddSingleton<ScriptEngineService>();
                services.AddSingleton<SchedulerService>();    
                services.AddSingleton<TaskLaneCoordinator>();
                services.AddTransient<MacroPlayer>();   // 调度器与录制页各持独立实例，避免回放状态互相覆盖
                services.AddSingleton<IWindowService, WindowService>();
                                services.AddSingleton<IDialogService, DialogService>();
                services.AddSingleton<IFileDialogService, FileDialogService>();
                services.AddSingleton<IShellService, ShellService>();
                services.AddSingleton<IMapMatchService, MapMatchService>();
                services.AddSingleton<IPositionService, TrustSP.Services.Position.PositionService>();
                services.AddSingleton<IHeadingService, TrustSP.Services.Heading.MinimapHeadingService>();
                services.AddSingleton<TrustSP.Services.NteAutoDungeonTemplateService>(); // 自动副本图集
                // 副本进本：共用引擎 + 每副本一个薄 Flow
                services.AddSingleton<TrustSP.Services.Dungeon.DungeonFlowEngine>();
                services.AddSingleton<TrustSP.Services.Dungeon.ExperienceDungeonFlow>();
                services.AddSingleton<TrustSP.Services.Dungeon.AbilityMaterialDungeonFlow>();
                services.AddSingleton<TrustSP.Services.Dungeon.ArcPlateDungeonFlow>();
                services.AddSingleton<TrustSP.Services.Dungeon.EmptyCurtainDungeonFlow>();
                services.AddSingleton<TrustSP.Services.Dungeon.PilgrimageDungeonFlow>();
                services.AddSingleton<TrustSP.Services.Dungeon.HuntDungeonFlow>();

                services.AddSingleton<IInputRouter, InputRouter>();
                services.AddSingleton<NteRenderContextManager>();
                services.AddSingleton<ICoordinateMapper, CoordinateMapper>();
                services.AddSingleton<TrustSP.Services.Interfaces.IFontService, TrustSP.Services.Fonts.FontService>();
                services.AddSingleton<TrustSP.Services.Interfaces.IFontDownloadService, TrustSP.Services.Fonts.FontDownloadService>();

                // 服务区（版本活动）
                services.AddSingleton<IVersionActivityCatalogService, VersionActivityCatalogService>();
                services.AddSingleton<IVersionActivityStateService, VersionActivityStateService>();
                services.AddSingleton<NteFishingCatchBattleTemplateService>();
                // 鱼获大作战配置：与 AppConfig.FishingCatchBattle 同实例，Runner 与 VM 共享、随 AppConfig 持久化
                services.AddSingleton(sp => sp.GetRequiredService<TrustSP.Services.Interfaces.IConfigService>().Load().FishingCatchBattle);
                services.AddSingleton<SpearFishRunner>();

                // 红藤秘弈（策略自动出牌，MVVM）：真实截图/模板/OCR/点击链路。
                // 模型层只依赖纯数据与原始 16 份 JSON；基础设施按接口注入，测试可替换为 Fake。
                services.AddSingleton<IScarletConfigRepository>(_ => new JsonScarletConfigRepository());
                services.AddSingleton<ScarletStrategyOptions>();
                services.AddSingleton<ScarletCoordinatorOptions>();
                services.AddSingleton(sp => new PlayStrategyFacade(
                    new ScarletScoreCalculator(sp.GetRequiredService<IScarletConfigRepository>().Current),
                    sp.GetRequiredService<ScarletStrategyOptions>()));

                services.AddSingleton<ScarletGambitTemplateBank>();
                services.AddSingleton<ScarletHandRecognitionOptions>();
                services.AddSingleton<ScarletPlayExecutorOptions>();
                services.AddSingleton<ScarletStabilityOptions>();
                services.AddSingleton<ScarletTableSideContextOptions>();
                services.AddSingleton(new TableSideServiceOptions { AutoPurchase = true });
                services.AddSingleton<ScarletMainFlowOptions>();
                services.AddSingleton<ScarletGameStateOptions>();
                services.AddSingleton<ScarletInformantRecognitionOptions>();
                services.AddSingleton(_ => ScarletBuffCatalog.LoadDefault());

                services.AddSingleton<IScarletScreenGateway, ScarletWindowScreenGateway>();
                services.AddSingleton<ScarletInformantRecognizer>();
                services.AddSingleton<IScarletHandCardRecognizer>(sp => new ScarletHandCardRecognizer(
                    sp.GetRequiredService<IScarletScreenGateway>(),
                    sp.GetRequiredService<ScarletGambitTemplateBank>(),
                    sp.GetRequiredService<ScarletHandRecognitionOptions>()));
                services.AddSingleton<IGameStateReader>(sp => new ScarletGameStateReader(
                    sp.GetRequiredService<IScarletScreenGateway>(),
                    sp.GetRequiredService<IScarletOcrReader>(),
                    sp.GetRequiredService<ScarletGambitTemplateBank>(),
                    sp.GetRequiredService<IScarletConfigRepository>(),
                    sp.GetRequiredService<ScarletInformantRecognizer>(),
                    sp.GetRequiredService<ScarletGameStateOptions>()));
                services.AddSingleton<ScarletPlayCardExecutor>(sp => new ScarletPlayCardExecutor(
                    sp.GetRequiredService<IScarletScreenGateway>(),
                    (ScarletHandCardRecognizer)sp.GetRequiredService<IScarletHandCardRecognizer>(),
                    sp.GetRequiredService<ScarletGambitTemplateBank>(),
                    sp.GetRequiredService<ScarletPlayExecutorOptions>()));
                services.AddSingleton<IPlayCardExecutor>(sp => sp.GetRequiredService<ScarletPlayCardExecutor>());
                services.AddSingleton<IScarletDiscardExecutor>(sp => sp.GetRequiredService<ScarletPlayCardExecutor>());
                services.AddSingleton<IScarletStabilityWaiter, ScarletScreenStabilityWaiter>();
                services.AddSingleton<IScarletTableSideContextReader, ScarletTableSideContextReader>();
                services.AddSingleton<ScarletTableSideService>();
                services.AddSingleton<ScarletTableSideOptimizer>();
                services.AddSingleton<ScarletSealAutomationService>();
                services.AddSingleton<ScarletRunStateService>();
                services.AddSingleton<ScarletMainFlow>();
                // 主流程、页面 VM 与热键必须共享同一个账本实例。
                services.AddSingleton<RoundCoordinator>();

                // VM 区（Transient —— 页面关闭即释放，Dispose 已解绑事件，无泄漏）
                services.AddTransient<VersionActivityPageViewModel>();
                services.AddTransient<FishingCatchBattleViewModel>();
                services.AddTransient<RoundViewModel>();
                // 热键「红藤秘弈」与版本活动页共用同一实例（启停状态一致）
                services.AddSingleton<AutomationViewModel>();

                // UI 视图区（Transient，与 StartPage 惯例一致）
                services.AddTransient<VersionActivityPage>();
                services.AddTransient<FishingCatchBattleView>();
                services.AddTransient<ScarletGambitView>();


                //环合检测(JS vision.HuanHe 数据源)
                services.AddSingleton<TrustSP.Services.Triggers.HuanHeDetector>();




                // ── 工具箱 ──
                services.AddSingleton<TrustSP.Services.Toolkit.DevToolsWindowService>();
                services.AddSingleton<TrustSP.Services.Interfaces.IToolkitService, TrustSP.Services.Toolkit.ToolkitService>();
                services.AddSingleton<TrustSP.ViewModels.Toolkit.ToolkitSectionViewModel>();
                services.AddSingleton<TrustSP.ViewModels.DevToolsWindowViewModel>();
                services.AddSingleton<TrustSP.ViewModels.ScreenshotEditorViewModel>();
                services.AddSingleton<TrustSP.Services.Toolkit.MagnifierService>();
                services.AddSingleton<TrustSP.Services.Toolkit.ImageEditorWindowService>();



                // 图集与守护
                services.AddSingleton<NteGameStateTemplateService>();
                services.AddSingleton<NteMacroTemplateService>();
                services.AddSingleton<GameSupervisorService>();
                // 主界面判断 + 返回主界面（Assets\Auto\MainUi；统一入口 IMainUiService，自动领取邮件 / 自动副本等直接注入调用）
                services.AddSingleton<MainUiDetector>();
                services.AddSingleton<IMainUiService, MainUiService>();
                // 多任务画面控制权仲裁器：手动一键兑换最高优先立即抢占；自动兑换码 > 自动邮箱且两者仅空闲执行
                services.AddSingleton<IGameTaskArbiter, GameTaskArbiter>();
                // 鼠标被抢走守卫：任务运行时连续被抢 N 次 → 暂停任务 + 弹置顶提示
                services.AddSingleton<TrustSP.Services.Game.MouseStealGuardService>();
                // 前台闸门：失焦时任务原地挂起（不停止），回到游戏自动继续
                services.AddSingleton<TrustSP.Services.Game.GameForegroundGate>();

                // 钓鱼模块子服务

                services.AddSingleton<IDispatcherService, DispatcherService>();   // WPF UI 线程助手，保留
                services.AddSingleton<IClipboardService, ClipboardService>();
                services.AddHttpClient<IRedeemCodeService, RedeemCodeService>();
                services.AddSingleton<IRedeemWindowService, RedeemWindowService>();
                services.AddTransient<TrustSP.ViewModels.Windows.RedeemCodeWindowViewModel>();
                services.AddSingleton<TrustSP.Services.AutoRedeemCode.RedemptionTemplateService>();
                services.AddSingleton<TrustSP.Services.AutoRedeemCode.IGameUidService,
                                      TrustSP.Services.AutoRedeemCode.GameUidService>();
                services.AddSingleton<TrustSP.Services.AutoRedeemCode.IRedemptionService,
                                      TrustSP.Services.AutoRedeemCode.RedemptionService>();
                services.AddSingleton<TrustSP.Services.AutoRedeemCode.AutoRedeemTriggerService>();
                services.AddSingleton<IStartupService, StartupService>();
                services.AddSingleton<LocalApiService>();
                // 抽卡分析抓包引擎
                services.AddSingleton<TrustSP.Services.Interfaces.IGachaCaptureService, TrustSP.Services.Gacha.GachaCaptureService>();


                // ViewModels
                services.AddSingleton<MainWindowViewModel>();
                services.AddSingleton<StartPageViewModel>();
                services.AddSingleton<SettingsPageViewModel>();
                services.AddSingleton<MapTrackingPageViewModel>();
                services.AddSingleton<SchedulerViewModel>();        // 调度器页
                services.AddSingleton<JsScriptViewModel>();         // JS 脚本页
                services.AddSingleton<RecordPageViewModel>();
                services.AddSingleton<PathPlayerPageViewModel>();   // 路线走位页（闭环 PathPlayer）
                services.AddSingleton<GachaAnalysisPageViewModel>(); //抽卡分析页
                 // ===== DPS 窗口（同进程独立窗口 + MVVM，VM 全部单例） =====
                services.AddSingleton<TrustSP.Services.Dps.DpsUiOptionsStore>();
                services.AddSingleton<TrustSP.ViewModels.Dps.DpsSettingsViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Dps.DpsRiskViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Dps.DpsDashboardViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Dps.DpsCharacterDetailViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Dps.DpsWindowViewModel>();
                services.AddSingleton<IDpsWindowService, TrustSP.Services.Dps.DpsWindowService>();
                // ===== 白银之城定位地图窗口（同进程独立窗口 + MVVM；VM 单例，复用缩略图与定位订阅） =====
                services.AddSingleton<TrustSP.ViewModels.Windows.SilverMapWindowViewModel>();
                services.AddSingleton<TrustSP.Services.Interfaces.ISilverMapWindowService, TrustSP.Services.Position.Silver.SilverMapWindowService>();

                // ===== 桌面分身（Windows 子会话 + 内嵌 RDP ActiveX；窗口与 VM 按次创建，服务常驻） =====
                services.AddSingleton<ChildSessionService>();
                services.AddSingleton<ChildSessionDiagnosticsWindowService>();
                services.AddTransient<TrustSP.ViewModels.Windows.ChildSessionWindowViewModel>();
                services.AddTransient<TrustSP.Views.Windows.ChildSessionWindow>();
                services.AddTransient<TrustSP.ViewModels.Windows.ChildSessionDiagnosticsWindowViewModel>();
                services.AddTransient<TrustSP.Views.Windows.ChildSessionDiagnosticsWindow>();


                services.AddSingleton<AutoDungeonPageViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.DungeonSettingsViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.ExperienceDungeonViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.AbilityMaterialDungeonViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.ArcPlateDungeonViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.EmptyCurtainDungeonViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.PilgrimageDungeonViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.DungeonModules.HuntDungeonViewModel>();
                services.AddSingleton<HotKeySettingsPageViewModel>();
                services.AddTransient<AssistantPageViewModel>();

                // 全局功能搜索（搜索服务 + 搜索页 VM）
                services.AddSingleton<ISearchService, SearchService>();
                services.AddSingleton<SearchPageViewModel>();

                // Task Modules
                services.AddSingleton<TrustSP.ViewModels.Pages.TaskModules.AutoHuntViewModel>();
                services.AddSingleton<TrustSP.ViewModels.Pages.TaskModules.AutoPilgrimageViewModel>();

                // UI 视图
                services.AddNavigationViewPageProvider();
                services.AddSingleton<INavigationService, NavigationService>();
                services.AddTransient<StartPage>();
                services.AddTransient<SettingsPage>();
                services.AddTransient<AutoDungeonPage>();
                // ═══ 万能事务（活动聚合）═══════════════════════════════
                // 资源根：Assets/CoffeeWorkshop。RoiCatalog.Load 在 BuildServiceProvider 之后调用。
                services.AddSingleton<TrustSP.Helpers.Activity.TemplateLoader>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.OrderRecognitionService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.EntryDetectionService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.WorkshopInputService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.PanelVerificationService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.HeatControlService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.MilkFrothService>();
                services.AddSingleton<TrustSP.Services.Activities.CoffeeWorkshop.WorkshopAutomationService>();

                // 活动 VM：咖啡工坊单例（热键与页面共用同一实例）；占位 VM 在容器 VM 内直接构造，无 DI 依赖
                services.AddSingleton<CoffeeWorkshopViewModel>();
                services.AddTransient<UniversalTasksViewModel>();
                services.AddTransient<UniversalTasksView>();
                services.AddTransient<SchedulerPage>();             // 调度器页
                services.AddTransient<JsScriptPage>();              // JS 脚本页
                services.AddTransient<RecordPage>();
                services.AddTransient<MapTrackingPage>();           // 地图追踪页
                services.AddTransient<PathPlayerPage>();            // 路线走位（嵌在地图追踪页标签内）
                services.AddTransient<GachaAnalysisPage>(); // 抽卡分析页

                services.AddSingleton<AutoStoryService>();
                services.AddSingleton<AutoMailService>();
                services.AddSingleton<AutoBattleService>();
                services.AddSingleton<RealTimePageViewModel>();
                services.AddTransient<AssistantPage>();
                services.AddTransient<RealTimePage>();              // 实时触发页（自动剧情 / 自动战斗）
                services.AddSingleton<MainWindow>();
                services.AddSingleton<IHotKeyService, HotKeyService>();
                services.AddTransient<HotKeySettingsPage>();
                services.AddTransient<SearchPage>();
                services.AddTransient<CommunityLinksPage>();        // 社区-友情链接页
                services.AddTransient<CommunityPage>();             // 社区-交流社区页

                // 注册快捷键统筹服务
                services.AddSingleton<HotkeyCoordinatorService>();
                ServiceProvider = services.BuildServiceProvider();

                // 万能事务资源根加载（需 ILogService，故放在 BuildServiceProvider 之后）
                TrustSP.Helpers.Activity.RoiCatalog.Load(
                    ServiceProvider.GetRequiredService<ILogService>());
                ServiceProvider.GetRequiredService<TrustSP.Helpers.Activity.TemplateLoader>().LoadAll();

                // 装配任务车道互斥
                var laneCoordinator = ServiceProvider.GetRequiredService<TaskLaneCoordinator>();
                var automationSvc = ServiceProvider.GetRequiredService<AutomationService>();
                var scheduler = ServiceProvider.GetRequiredService<SchedulerService>();

                laneCoordinator.Bind(scheduler);

                // 引擎停止统一清场：截图引擎一停，所有依赖它的自动化程序全部终止，不允许残留点击/按键。
                var jsEngine = ServiceProvider.GetRequiredService<ScriptEngineService>();
                var spearFish = ServiceProvider.GetRequiredService<SpearFishRunner>();
                var workshop = ServiceProvider.GetRequiredService<TrustSP.Services.Activities.CoffeeWorkshop.WorkshopAutomationService>();
                var autoMail = ServiceProvider.GetService<AutoMailService>();
                var autoBattle = ServiceProvider.GetService<AutoBattleService>();
                var redemption = ServiceProvider.GetRequiredService<TrustSP.Services.AutoRedeemCode.IRedemptionService>();
                var arbiter = ServiceProvider.GetRequiredService<IGameTaskArbiter>();
                var stopLog = ServiceProvider.GetRequiredService<ILogService>();
                void StopAllRunningJobs()
                {
                    bool any = false;
                    try { arbiter.ResetAll("截图引擎已停止"); } catch { }
                    if (scheduler.IsRunning) any = true;
                    try { scheduler.Stop(); } catch { }
                    try { jsEngine.StopScript(); } catch { }
                    try { spearFish.Stop(); } catch { }
                    try { workshop.Stop(); } catch { }
                    // 自动领取邮件是多步长回合（ESC→点邮箱→等相机→领取循环），必须立刻掐断当前轮次，
                    // 否则这一轮会带着旧帧/旧句柄继续按键点击；只中止当前轮、不关闭监听，引擎重启后自动恢复
                    try { autoMail?.AbortCurrentRound(); } catch { }
                    // 自动战斗是连续长按左键的状态机：引擎一停必须立刻松开左键并回待机，只回待机、不关闭监听
                    try { autoBattle?.AbortBattle(); } catch { }
                    try { redemption.AbortCurrentRun(); } catch { }
                    // 任务账本：任务模块、自动副本、宏回放（先同步发取消信号再等待退出）
                    if (TaskRuntimeRegistry.Count > 0) any = true;
                    _ = Task.Run(() => TaskRuntimeRegistry.StopAllAsync(TimeSpan.FromSeconds(2)));
                    if (any) stopLog.LogInfo("[引擎] 截图引擎已停止 → 已终止所有正在执行的自动化任务");
                }
                automationSvc.StopDependentJobs = StopAllRunningJobs;
                //注入断线/崩溃重启时的清场钩子（同样清掉调度器、脚本、捕鱼、活动等全部任务）
                automationSvc.Supervisor.OnLanesStop = StopAllRunningJobs;

                // 鼠标被抢走守卫：任务运行时监测前台，超过阈值暂停任务并弹窗
                ServiceProvider.GetRequiredService<TrustSP.Services.Game.MouseStealGuardService>().Start();

                var configService = ServiceProvider.GetRequiredService<IConfigService>();
                var config = configService.Load();
                var logServiceForDev = ServiceProvider.GetRequiredService<ILogService>();
                logServiceForDev.VerboseEnabled = config.IsDeveloperMode || Debugger.IsAttached;

                // 自动剧情：上次开着的话，启动后自动恢复监听（需启动截图引擎后才会真正开始识别）
                if (config.AutoStoryEnabled)
                    ServiceProvider.GetRequiredService<AutoStoryService>().Start();

                // 自动领取邮件：默认开启，启动后自动恢复定时巡查（需启动截图引擎后才会真正开始识别）
                if (config.AutoClaimMailEnabled)
                    ServiceProvider.GetRequiredService<AutoMailService>().Start();

                // 自动兑奖码：实时检查 redeem-codes.json 内容版本，新码与顶部手动入口共用兑换服务
                if (config.AutoRedeemEnabled)
                    ServiceProvider.GetRequiredService<TrustSP.Services.AutoRedeemCode.AutoRedeemTriggerService>().Start();

                // 自动战斗：上次开着的话，启动后自动恢复监听（需启动截图引擎后才会真正开始识别）
                if (config.AutoBattleEnabled)
                    ServiceProvider.GetRequiredService<AutoBattleService>().Start();


                if (config.EnableLocalApi)
                {
                    var apiService = ServiceProvider.GetRequiredService<LocalApiService>();
                    apiService.Start();
                }

                // [界面字体] 应用保存的字体（必须在创建主窗口前；全局样式是 DynamicResource，窗口页面自动跟随）
                try
                {
                    var fontService = ServiceProvider.GetRequiredService<TrustSP.Services.Interfaces.IFontService>();
                    string actualFontId = fontService.ApplyFont(config.UiFontId);
                    if (actualFontId != config.UiFontId)
                    {
                        config.UiFontId = actualFontId; // 回退时把实际生效的 ID 写回配置
                        configService.Save(config);
                    }
                }
                catch (Exception fontEx)
                {
                    System.Diagnostics.Debug.WriteLine($"[字体] 启动应用字体失败: {fontEx.Message}");
                }


                TranslationService.Instance.LoadLanguage(config.UiLanguage);

                if (config.AppTheme == "浅色")
                    ApplicationThemeManager.Apply(ApplicationTheme.Light);
                else if (config.AppTheme == "深色")
                    ApplicationThemeManager.Apply(ApplicationTheme.Dark);
                else
                    ApplicationThemeManager.Apply(ApplicationTheme.Unknown);

                // 强行拉起快捷键统筹服务！启动即生效，无需点开快捷键设置页 启动软件即可使用快捷键
                ServiceProvider.GetRequiredService<HotkeyCoordinatorService>();

                // 「热加载」开关（默认关）：启动后后台线程预加载大地图等重资产。
                // 大地图本身已是后台懒加载（永不卡 UI），这里只是让它提前开始，首次地图匹配零等待。
                if (config.BackgroundPreload)
                    ServiceProvider.GetRequiredService<TrustSP.Services.Interfaces.IMapMatchService>().Warmup();

                MainWindow mainWindow = ServiceProvider.GetRequiredService<MainWindow>();
                mainWindow.Show();
                if (e.Args.Contains("--dps"))
                    ServiceProvider.GetRequiredService<IDpsWindowService>().ShowDpsAnalyzer();

                if (IsAutoStartCommand)
                {
                    mainWindow.Hide();
                }

                //     如果是 --start，自动开启截图引擎，并将日志写入文件
                if (IsAutoStartEngine)
                {
                    var logService = ServiceProvider.GetRequiredService<ILogService>();
                    try
                    {
                        automationSvc.Start();
                        logService.Log("[自启] 已自动开启截图引擎。");
                    }
                    catch (Exception ex)
                    {
                        logService.LogError($"[自启] 引擎启动失败: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"启动失败，错误信息：\n{ex.Message}\n\n堆栈：\n{ex.StackTrace}", "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
                System.Windows.Application.Current.Shutdown();
            }
        }

        private void WaitForUpdaterExit(string[] args)
        {
            var arg = args.FirstOrDefault(x => x.StartsWith("--restart-from-pid=", StringComparison.Ordinal));
            if (arg == null) return;

            if (!int.TryParse(arg[(arg.IndexOf('=') + 1)..], out var pid)) return;

            try
            {
                using var oldProc = Process.GetProcessById(pid);
                if (oldProc.ProcessName != "TrustSP.update") return;
                oldProc.WaitForExit(3000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }

        private static void TryApplyPendingUpdater()
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                string pending = System.IO.Path.Combine(dir, "TrustSP.update.exe.new");
                string target = System.IO.Path.Combine(dir, "TrustSP.update.exe");
                if (!System.IO.File.Exists(pending)) return;

                // 内容相同就保留 .new 不反复写盘：下一版清单比对时哈希一致，可避免重复下载更新器
                if (System.IO.File.Exists(target))
                {
                    byte[] pendingHash = SHA256.HashData(System.IO.File.ReadAllBytes(pending));
                    byte[] targetHash = SHA256.HashData(System.IO.File.ReadAllBytes(target));
                    if (pendingHash.AsSpan().SequenceEqual(targetHash)) return;
                }
                System.IO.File.Move(pending, target, overwrite: true);
            }
            catch { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                var autoService = ServiceProvider?.GetService<AutomationService>();

                // ① 幽灵守护收尸：IdleGuard + 引擎 + 派发器，一次性全发停止信号
                //    （_idleGuardCts 从创建起无人取消，只有这里能杀掉守护线程）
                autoService?.ShutdownForExit();

                // ② 任务先停（在引擎停止信号前，避免收尾期又被拉起）
                Task.Run(() => TaskRuntimeRegistry.StopAllAsync(TimeSpan.FromSeconds(2))).Wait(TimeSpan.FromSeconds(2.5));

                // ③ 其余组件发停止信号
                var schedulerSvc = ServiceProvider?.GetService<SchedulerService>();
                schedulerSvc?.Stop();

                var apiService = ServiceProvider?.GetService<LocalApiService>();
                apiService?.Stop();

                // ④ 引擎停止信号（幂等：ShutdownForExit 已 Cancel 过，这里显式表达语义）
                autoService?.Stop();

                // ⑤ [退出生死线] 等引擎 finally 真正跑完再退。
                //    finally 顺序：StopCapture → 等业务闲 → ReleaseAllHeldKeys → ...
                //    没有这一行，进程死在等待窗口内，keyup 永远不会发出——
                //    游戏角色会按着方向键走到天涯海角。
                autoService?.WaitForExit(3000);

                // ⑥ 兜底：抬起所有按住的键（双保险，即使 ⑤ 超时也再抬一次）
                ServiceProvider?.GetService<IInputRouter>()?.ReleaseAllHeldKeys(IntPtr.Zero);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[退出异常] {ex.Message}"); }

            if (ServiceProvider?.GetService<ILogService>() is LogService logService) logService.Flush();

            // 容器 Dispose 会连带 Dispose 所有 singleton（含 StartPageViewModel：
            // 退订日志事件 + 销毁日志刷新 timer）
            if (ServiceProvider is IDisposable disposable) disposable.Dispose();

            if (_mutex != null)
            {
                try { _mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                finally { _mutex.Dispose(); _mutex = null; }
            }

            base.OnExit(e);
        }
    }
}
