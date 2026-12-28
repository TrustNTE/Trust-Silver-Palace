using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;
using TrustSP.Models.Dps;
using TrustSP.Models.AutoBattle;
using TrustSP.Models.TaskConfigs;
using TrustSP.Models.Toolkit;
using TrustSP.Models.Position;
using TrustSP.Models.Heading;
using TrustSP.Models.Macro;
using TrustSP.Models.Pathing;
using TrustSP.Models.ChildSession;

namespace TrustSP.Models
{
    public partial class AppConfig : ObservableObject
    {
        // ==========================================
        // 常驻活动模块配置
        // 这里的配置项会在玩家点击对应的任务卡片时生效
        // ==========================================
        public AutoHuntConfig Hunt { get; set; } = new();                 // 异象追猎配置（体力、目标Boss）
        public AutoPilgrimageConfig Pilgrimage { get; set; } = new();     // 异象巡礼配置
        public AutoRedeemConfig AutoRedeem { get; set; } = new();        // 自动兑奖码流程与识别参数
        public AutoDungeonConfig Dungeon { get; set; } = new();           // 自动副本配置
        public MapMatchConfig MapMatch { get; set; } = new();             // 地图追踪配置（小地图取值圆心/半径、采样保存）
        public PositionCaptureConfig PositionCapture { get; set; } = new();

        public MinimapHeadingConfig Heading { get; set; } = new(); // 小地图朝向识别参数（匹配步长/阈值/模板尺寸等）

        public PathPlayerConfig PathPlayer { get; set; } = new();   // 闭环走位参数（DegPerCount 标定值/到达半径/死区等）

        public FishingCatchBattleConfig FishingCatchBattle { get; set; } = new(); // 鱼获大作战配置（捕鱼次数、鱼池清空决策）

        public ChildSessionConfig ChildSession { get; set; } = new(); // 桌面分身偏好（窗口位置、置顶、分辨率、快捷键与声音）

        // ==========================================
        // 启动页配置
        // ==========================================
        [ObservableProperty] private string _gamePath = string.Empty;         // 游戏启动器路径
        [ObservableProperty] private string _captureMode = "① WGC";  // 截图引擎（带编号的显示名，见 ScreenCapturer.EngineDisplayNames；默认 WGC）
        [ObservableProperty] private string _triggerInterval = "50";          // 截图间隔毫秒数 (默认50ms=20帧)
        [ObservableProperty] private bool _startGameTogether = true;          // 启动引擎时，是否顺带拉起游戏
        /// <summary>启动截图引擎时是否同时启用抓包工具（Npcap 定位抓包）。默认启用。</summary>
        [ObservableProperty]
        private bool _startCaptureWithEngine = true;
        /// <summary>启动后在后台线程预加载大地图等重资产（热加载，低优先级、不卡界面）。默认关闭。</summary>
        [ObservableProperty]
        private bool _backgroundPreload = false;
        /// <summary>画中画窗口：截图引擎运行中、游戏切到后台时，在桌面置顶显示游戏画面。默认关闭。</summary>
        [ObservableProperty]
        private bool _pipEnabled = false;
        /// <summary>画中画窗口显示位置 (0=左下 1=右下 2=左上 3=右上)，默认右下角。</summary>
        [ObservableProperty]
        private int _pipPosition = 1;
        /// <summary>启动截图引擎时，是否把游戏切换为窗口模式并缩放到所选分辨率（停止引擎/退出软件时还原原始窗口）。默认启用。</summary>
        [ObservableProperty]
        private bool _windowModeOnStart = true;
        /// <summary>窗口模式下游戏客户区分辨率（文本如 "1920×1080"，16:9 档位）。默认 1920×1080。</summary>
        [ObservableProperty]
        private string _windowResolution = "1920×1080";
        /// <summary>停止截图引擎 / 退出软件时是否把游戏窗口还原成调整前的大小。false = 保持窗口大小不还原。默认 true（还原）。</summary>
        [ObservableProperty]
        private bool _restoreWindowOnStop = true;
        /// <summary>录制页录制模式（持久化用户上次选择）。枚举序列化为字符串，调整枚举顺序不破坏旧配置。</summary>
        [ObservableProperty]
        private RecordMode _recordMode = RecordMode.MacroOnly;
        [ObservableProperty] private bool _isBackgroundMode = false;          // 是否开启后台截图（防遮挡）

        [ObservableProperty] private bool _isLogEnabled = true;               // 是否开启日志总开关
        [ObservableProperty] private double _maskOpacity = 0.1;               // 游戏内遮罩背景透明度 (0-1)
        [ObservableProperty] private double _maskTextOpacity = 1.0;           // 游戏内遮罩文字透明度 (0-1)
        // 游戏内遮罩日志级别过滤：默认只显示信息(Info)，其余关闭
        [ObservableProperty] private bool _maskLogInfo = true;
        [ObservableProperty] private bool _maskLogWarn = false;
        [ObservableProperty] private bool _maskLogError = false;
        [ObservableProperty] private bool _maskLogDebug = false;
        [ObservableProperty] private bool _maskLogTrace = false;
        /// <summary>遮罩是否显示「截图」通道（CAPTURE 级：截图引擎心跳、抓帧耗时等）。</summary>
        [ObservableProperty] private bool _maskLogCapture = false;
        [ObservableProperty] private bool _enableLocalApi = true;             // 是否开启本地 8888 端口 API

        [ObservableProperty] private string _mouseDriveType = "通用点击";     // 键鼠驱动方式：物理点击 / 通用点击 / 后台点击

        // ==========================================
        // 快捷键配置
        // ==========================================
        public HotKeyConfig HotKeyConfig { get; set; } = new();

        // ==========================================
        // 开发者工具(工具箱)配置
        // ==========================================
        public DevToolsConfig DevTools { get; set; } = new();


        // ==========================================
        // 设置页配置
        // ==========================================
        [ObservableProperty] private bool _isAutoStartEnabled = false;        // 是否开启开机自启总开关
        [ObservableProperty] private bool _autoStartEngineOnLogin = false;    // 自启后，是否直接自动开始挂机
        [ObservableProperty] private string _appTheme = "深色";               // 软件主题：深色 / 浅色 / 跟随系统
        [ObservableProperty] private string _uiLanguage = "简体中文";         // 软件UI语言
        [ObservableProperty] private string _uiFontId = "system"; // 界面字体ID：system / builtin.misans / builtin.source-han-serif-sc / custom.*
        [ObservableProperty] private string _gameLanguage = "简体中文";       // 游戏内文本语言（用于OCR识别）

        // ==========================================
        // 自动更新模块配置
        // ==========================================
        [ObservableProperty] private string _notShowNewVersionNoticeEndVersion = string.Empty; // 忽略该版本及以下的更新提示

        // 兑奖码内容指纹；实时触发只在新内容出现时执行，完成整轮后才更新。
        public string RedeemCodeVersion { get; set; } = string.Empty;

        // 按角色 UID 记录兑奖码领取进度：已输入过的码下次跳过，全部处理完记 AllClaimed。
        // 用“空值兜底”写法，避免旧 config.json 里写成 null 时后续访问抛空引用。
        private RedeemAccountBook _redeemAccounts = new();
        public RedeemAccountBook RedeemAccounts
        {
            get => _redeemAccounts ??= new RedeemAccountBook();
            set => _redeemAccounts = value ?? new RedeemAccountBook();
        }

        // 最近一次识别到的角色 UID（OCR 纯数字）：用于判断是否切换了账号。
        [ObservableProperty] private string _lastRedeemUid = string.Empty;

        // ==========================================
        // 辅助操控模块
        // ==========================================
        [ObservableProperty] private bool _autoDriftEnabled = false;          // 自动飘逸开关（长按生效）

        // ==========================================
        // 实时触发模块
        // ==========================================
        [ObservableProperty] private bool _autoStoryEnabled = true;           // 自动剧情：实时识别剧情按钮并自动点击（默认开启；玩家关闭后写入 config 持久记录）
        [ObservableProperty] private bool _autoClaimMailEnabled = true;       // 自动领取邮件：定时按 ESC 打开菜单→点击邮箱→全部领取（默认开启；玩家关闭后写入 config 持久记录）
        [ObservableProperty] private bool _autoBattleEnabled = true;          // 自动战斗：进战信号→中键锁定+长按左键普攻+按 0/Shift 提示键（默认开启；玩家关闭后写入 config 持久记录）
        [ObservableProperty] private bool _autoRedeemEnabled = true;      // 自动兑换兑奖码：检测到新兑奖码内容后执行共享兑换流程
        [ObservableProperty] private AutoBattleMode _autoBattleMode = AutoBattleMode.OneKey; // 自动战斗模式：一键战斗（默认）/ 排轴战斗（后续开发）

        // ==========================================
        // 快捷键配置字典（实际生效的配置）
        // ==========================================
        public Dictionary<string, HotKeyConfigItem> HotKeySettings { get; set; } = new();







        // ==========================================
        // 游戏守护配置
        // ==========================================
        /// <summary>
        /// 启动方式：Launcher=唤醒官方启动器（默认，兼容旧配置）；Direct=免启动器直启。
        /// 默认 Launcher 保证老用户升级后行为不变。
        /// </summary>
        [ObservableProperty] private string _launchMode = TrustSP.Helpers.GameConstants.LaunchModeLauncher;
        /// <summary>
        /// 直启用的游戏本体（Shipping.exe）手动兜底路径：仅在启动器目录附近自动推导失败时才需要填，
        /// 留空时始终走自动推导。用于应对启动器与游戏本体装在不同位置的极端情况。
        /// </summary>
        [ObservableProperty] private string _directGameExePath = string.Empty;
        [ObservableProperty] private bool _autoUpdateGame = true;             // 启动器检测到更新时，是否自动更新游戏（直启模式下语义：直启失败回退启动器时是否自动更新）
        [ObservableProperty] private bool _autoEnterGame = true;              // 更新完成后，是否自动点击“进入游戏”
        [ObservableProperty] private bool _autoReconnectEnabled = true;       // 掉线时，是否自动点击重连
        [ObservableProperty] private bool _autoRestartOnCrash = true;         // 游戏闪退时，是否自动重启游戏
        [ObservableProperty] private bool _autoResumeTask = true;             // 重连/重启后，是否自动恢复之前未完成的任务
        [ObservableProperty] private bool _idleGuardEnabled = true;           // 空闲守护：引擎未启动时，是否监控掉线和进入游戏
        [ObservableProperty] private bool _taskSelfRescueRestartGame = false; // 任务自救失败（连续 5 次返回操作仍回不到主界面）时，是否重启游戏
        [ObservableProperty] private bool _mouseStealGuardEnabled = true;     // 鼠标被抢走（游戏失去前台）时，是否暂停任务
        [ObservableProperty] private int _mouseStealPauseThreshold = 3;       // 连续被抢走超过该次数才暂停；前 N 次静默等待

        // ==========================================
        // 遮罩位置配置
        // ==========================================
        // 0=左下 1=右下 2=左上 3=右上（与首页「遮罩显示位置」下拉框顺序一致）
        [ObservableProperty] private int _maskPosition = 0;

        // 快捷键遮罩提示：在游戏内日志遮罩上方再显示一层「已配置的快捷键」提示（跟随日志遮罩位置，日志遮罩关闭时一并隐藏）
        [ObservableProperty] private bool _hotkeyHintMaskEnabled = false;
        // 快捷键遮罩提示的可视行数（超过后循环滚动），范围在 HotkeyHintWindow.MinRows~MaxRows 内
        [ObservableProperty] private int _hotkeyHintRowCount = 4;
        // 快捷键遮罩提示的滚动速度（像素/秒），范围在 HotkeyHintWindow.MinScrollSpeed~MaxScrollSpeed 内
        [ObservableProperty] private int _hotkeyHintScrollSpeed = 20;

        // ==========================================
        // 日志自定义颜色 (Hex格式)
        // ==========================================
        [ObservableProperty] private bool _isDeveloperMode = false; // 开发者模式总开关
        [ObservableProperty] private string _logColorDebug = "#8A8F98";  // 调试诊断色
        [ObservableProperty] private string _logColorDefault = "#00FFFF";     // 默认文本颜色（青色）
        [ObservableProperty] private string _logColorError = "#FF5252";       // 错误日志颜色（红色）
        [ObservableProperty] private string _logColorGuard = "#FFA940";       // 守护/监管日志颜色（橙色）
        [ObservableProperty] private string _logColorHighFreq = "#7A828E";    // 高频日志颜色（灰色，防瞎眼）
        [ObservableProperty] private string _logColorMouse = "#FF00FF";       // 鼠标操作日志颜色（洋红）
        [ObservableProperty] private string _logColorKeyboard = "#00FF00";    // 键盘操作日志颜色（亮绿）


        // ==========================================
        // DPS 分析模块配置
        // ==========================================
        public DpsConfig Dps { get; set; } = new(); // DPS 抓包配置(网卡选择等)
        public bool RiskAccepted { get; set; } = false;

        // 搜索历史：最近打开过的功能条目编号，最新的排在最前（上限见 SearchPageViewModel.MaxHistory）
        public List<string> SearchHistory { get; set; } = new();
    }
}