using System;
using System.Collections.Generic;
using TrustSP.ViewModels.Pages;
using TrustSP.Views.Pages;
using TrustSP.Views.Pages.Components;

namespace TrustSP.Models.Search
{
    /// <summary>
    /// 全局搜索登记清单。
    ///
    /// 新增页面内功能点时做两件事：
    ///   1. 在功能所在的 XAML 元素上加定位标记：helpers:Searchable.Id="组.名称"
    ///   2. 在下方 Entries 里加一行，AnchorId 填同一个编号
    /// 侧栏页面、工具箱条目、版本活动由程序自动收集，不需要在这里登记。
    /// TrustSP.Tests/SearchCatalogTests 会检查这里的编号和 XAML 上的标记是否一一对应。
    /// </summary>
    public static class SearchCatalog
    {
        private const string Start = "启动";
        private const string Dungeon = "自动副本";
        private const string Settings = "设置";

        private static readonly Type StartPage = typeof(StartPage);
        private static readonly Type AutoDungeonPage = typeof(AutoDungeonPage);
        private static readonly Type SettingsPage = typeof(SettingsPage);

        public static IReadOnlyList<SearchEntry> Entries { get; } = new[]
        {
            // ── 启动页 ──
            new SearchEntry
            {
                Id = "start.capture", Name = "TrustSP 截图器，启动！", Location = Start, PageType = StartPage,
                AnchorId = "start.capture", IconName = "Camera24",
                Keywords = new[] { "截图", "截图器", "截图引擎", "启动截图器", "capture" }
            },
            new SearchEntry
            {
                Id = "start.capture.engine", Name = "截图引擎选择", Location = Start, PageType = StartPage,
                AnchorId = "start.capture.engine", IconName = "Camera24",
                Keywords = new[] { "截图引擎", "截图方式", "WGC", "PrintWindow", "DXGI", "BitBlt", "DWM", "黑屏", "后台截图", "capture" }
            },
            new SearchEntry
            {
                Id = "start.capture.interval", Name = "抓帧间隔（毫秒）", Location = Start, PageType = StartPage,
                AnchorId = "start.capture.interval", IconName = "Timer24",
                Keywords = new[] { "抓帧", "间隔", "帧率", "截图频率", "帧间隔" }
            },
            new SearchEntry
            {
                Id = "start.capture.network", Name = "同时启用抓包工具", Location = Start, PageType = StartPage,
                AnchorId = "start.capture.network", IconName = "NetworkCheck24",
                Keywords = new[] { "抓包", "网卡", "Npcap", "定位", "网络设置" }
            },
            new SearchEntry
            {
                Id = "start.capture.mouse", Name = "键鼠驱动", Location = Start, PageType = StartPage,
                AnchorId = "start.capture.mouse", IconName = "Cursor24",
                Keywords = new[] { "键鼠", "驱动", "鼠标", "键盘", "输入方式", "后台输入" }
            },
            new SearchEntry
            {
                Id = "start.capture.preview", Name = "截图画面预览与画中画", Location = Start, PageType = StartPage,
                AnchorId = "start.capture.preview", IconName = "PictureInPicture24",
                Keywords = new[] { "画中画", "预览", "画面预览", "打开预览", "后台画面", "游戏画面", "置顶显示", "pip" }
            },
            new SearchEntry
            {
                Id = "start.launcher", Name = "同时启动白银之城启动器", Location = Start, PageType = StartPage,
                AnchorId = "start.launcher", IconName = "Rocket24",
                Keywords = new[] { "启动器", "自动启动游戏", "启动游戏", "launcher", "白银之城启动器" }
            },
            new SearchEntry
            {
                Id = "start.api", Name = "本地 API 服务", Location = Start, PageType = StartPage,
                AnchorId = "start.api", IconName = "PlugConnected24",
                Keywords = new[] { "api", "http", "外部脚本", "ai", "接口", "本地接口", "local api" }
            },
            new SearchEntry
            {
                Id = "start.log", Name = "日志设置", Location = Start, PageType = StartPage,
                AnchorId = "start.log", IconName = "DocumentText24",
                Keywords = new[] { "日志", "悬浮窗", "悬浮遮罩", "游戏内日志", "打开日志", "log" }
            },
            new SearchEntry
            {
                Id = "start.keytest", Name = "按键与点击测试", Location = Start, PageType = StartPage,
                AnchorId = "start.keytest", IconName = "Keyboard24",
                Keywords = new[] { "按键测试", "点击测试", "坐标测试", "输入测试", "键鼠测试" }
            },

            // ── 自动副本 ──
            new SearchEntry
            {
                Id = "dungeon.settings", Name = "副本设置", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.settings", IconName = "Settings24",
                Keywords = new[] { "体力", "体力补充", "挑战次数", "副本次数" }
            },
            new SearchEntry
            {
                Id = "dungeon.exp", Name = "经验及甲硬币", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.exp", IconName = "Money24",
                Keywords = new[] { "经验", "经验本", "副本", "硬币", "甲硬币" }
            },
            new SearchEntry
            {
                Id = "dungeon.ability", Name = "异能升级材料", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.ability", IconName = "Sparkle24",
                Keywords = new[] { "异能", "升级材料", "材料本", "异能材料" }
            },
            new SearchEntry
            {
                Id = "dungeon.arcplate", Name = "弧盘突破材料", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.arcplate", IconName = "ShieldTask24",
                Keywords = new[] { "弧盘", "突破", "突破材料", "弧盘材料" }
            },
            new SearchEntry
            {
                Id = "dungeon.emptycurtain", Name = "空幕", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.emptycurtain", IconName = "Window24",
                Keywords = new[] { "空幕", "副本" }
            },
            new SearchEntry
            {
                Id = "dungeon.pilgrimage", Name = "异象巡礼", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.pilgrimage", IconName = "Star24",
                Keywords = new[] { "巡礼", "周本", "周本挑战", "异象" }
            },
            new SearchEntry
            {
                Id = "dungeon.hunt", Name = "异象追猎", Location = Dungeon, PageType = AutoDungeonPage,
                AnchorId = "dungeon.hunt", IconName = "Target24",
                Keywords = new[] { "追猎", "boss", "BOSS挑战", "异象" }
            },

            // ── 设置 ──
            new SearchEntry
            {
                Id = "settings.lang.ui", Name = "软件界面语言", Location = Settings + " › 语言设置", PageType = SettingsPage,
                AnchorId = "settings.lang.ui", IconName = "LocalLanguage24",
                Keywords = new[] { "语言", "界面语言", "中文", "切换语言", "language" }
            },
            new SearchEntry
            {
                Id = "settings.lang.game", Name = "游戏内语言", Location = Settings + " › 语言设置", PageType = SettingsPage,
                AnchorId = "settings.lang.game", IconName = "LocalLanguage24",
                Keywords = new[] { "游戏语言", "语言", "识别语言" }
            },
            new SearchEntry
            {
                Id = "settings.font.ui", Name = "软件界面字体", Location = Settings + " › 语言设置", PageType = SettingsPage,
                AnchorId = "settings.font.ui", IconName = "Font24",
                Keywords = new[] { "字体", "界面字体", "更换字体", "恢复默认字体", "font" }
            },
            new SearchEntry
            {
                Id = "settings.font.files", Name = "字体文件", Location = Settings + " › 语言设置", PageType = SettingsPage,
                AnchorId = "settings.font.files", IconName = "Font24",
                Keywords = new[] { "字体", "字体包", "下载字体", "字体目录", "删除字体", "font" }
            },
            new SearchEntry
            {
                Id = "settings.theme", Name = "应用主题", Location = Settings, PageType = SettingsPage,
                AnchorId = "settings.theme", IconName = "Color24",
                Keywords = new[] { "主题", "外观", "深色", "浅色", "暗色", "dark", "light" }
            },
            new SearchEntry
            {
                Id = "settings.update", Name = "版本更新", Location = Settings, PageType = SettingsPage,
                AnchorId = "settings.update", IconName = "ArrowDownload24",
                Keywords = new[] { "更新", "检查更新", "新版本", "测试版", "beta", "升级" }
            },
            new SearchEntry
            {
                Id = "settings.autostart", Name = "开机自启动 (登录静默)", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.autostart", IconName = "Power24",
                Keywords = new[] { "自启", "开机启动", "自启动", "静默启动" }
            },
            new SearchEntry
            {
                Id = "settings.autostart.run", Name = "自启后自动挂机", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.autostart.run", IconName = "Play24",
                Keywords = new[] { "自启", "自动挂机", "挂机", "开机挂机" }
            },
            new SearchEntry
            {
                Id = "settings.idleguard", Name = "停止截图后继续守护", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.idleguard", IconName = "ShieldCheckmark24",
                Keywords = new[] { "守护", "掉线重连", "闪退重启", "重连", "守护进程" }
            },
            new SearchEntry
            {
                Id = "settings.selfrescue.restart", Name = "任务自救失败时重启游戏", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.selfrescue.restart", IconName = "ArrowClockwise24",
                Keywords = new[] { "自救", "重启", "重启游戏", "主界面", "自救失败" }
            },
            new SearchEntry
            {
                Id = "settings.mousesteal", Name = "鼠标被抢走时暂停任务", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.mousesteal", IconName = "Cursor24",
                Keywords = new[] { "鼠标", "抢走", "暂停", "失去前台", "接管" }
            },
            new SearchEntry
            {
                Id = "settings.preload", Name = "启动时热加载地图", Location = Settings + " › 其他设置", PageType = SettingsPage,
                AnchorId = "settings.preload", IconName = "Map24",
                Keywords = new[] { "地图", "预加载", "热加载", "大地图" }
            },
            new SearchEntry
            {
                Id = "settings.about", Name = "关于 TrustSP", Location = Settings, PageType = SettingsPage,
                AnchorId = "settings.about", IconName = "Info24",
                Keywords = new[] { "关于", "项目信息", "about" }
            },
        };

        /// <summary>动态条目（工具箱、版本活动等）的关键词，按条目编号补充。</summary>
        public static IReadOnlyDictionary<string, string[]> DynamicKeywords { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["tool:devtools"] = new[] { "开发者工具", "开发工具", "取色器", "截图编辑", "图像编辑", "放大镜", "devtools", "开发者" },
            ["tool:dps"] = new[] { "dps", "伤害统计", "输出统计", "伤害分析" },
            ["tool:gacha"] = new[] { "抽卡", "抽卡分析", "卡池", "祈愿", "gacha" },
        };
    }
}
