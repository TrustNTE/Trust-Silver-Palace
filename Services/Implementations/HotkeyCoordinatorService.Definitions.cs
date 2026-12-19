using System;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using TrustSP.Models;
using TrustSP.ViewModels;
using TrustSP.ViewModels.Activities;
using TrustSP.ViewModels.Pages;
using TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit;
using TrustSP.Services.SpearFish;
using TrustSP.Services.Toolkit;

namespace TrustSP.Services.Implementations
{
    public partial class HotkeyCoordinatorService
    {
        private void BuildTree()
        {
            // ── 根：启动停止 ──
            HotKeys.Add(new HotKeySettingModel("启动停止 TrustSP", "StartStop", "", nameof(HotKeyTypeEnum.KeyboardMonitor), (_, _) => _dispatcherService.BeginInvoke(() =>
            {
                if (_automationService.CurrentHwnd == IntPtr.Zero)
                    _automationService.Start();
                else
                    _automationService.Stop();
            })));

            // ── 启动控制 ──
            var ctl = new HotKeySettingModel("启动控制");
            // 接线 1：打开日志窗口
            ctl.Children.Add(Item("OpenLog", "打开日志", () => _dispatcherService.BeginInvoke(() => LazyGet<StartPageViewModel>().OpenLogWindowCommand.Execute(null))));
            // 接线 2：打开遮罩日志
            ctl.Children.Add(Item("OpenMaskLog", "打开遮罩日志", () => _dispatcherService.BeginInvoke(() => LazyGet<StartPageViewModel>().ToggleMaskCommand.Execute(null))));
            // 接线 3：打开预览窗口窗口
            ctl.Children.Add(Item("OpenPreview", "打开预览窗口窗口", () => _dispatcherService.BeginInvoke(() => LazyGet<StartPageViewModel>().TogglePreviewWindowCommand.Execute(null))));
            HotKeys.Add(ctl);

            // ── 版本活动 ──
            var versionActivity = new HotKeySettingModel("版本活动");
            versionActivity.Children.Add(Item("FishingCatchBattle", "鱼获大作战", () => _dispatcherService.BeginInvoke(ToggleFishingCatchBattle)));
            HotKeys.Add(versionActivity);

            // ── 万能事务（按下 = 没跑就启 / 跑着就停） ──
            var universalTasks = new HotKeySettingModel("万能事务");
            universalTasks.Children.Add(Item("CoffeeWorkshop", "咖啡工坊", () => _dispatcherService.BeginInvoke(() => ToggleActivity(() => LazyGet<CoffeeWorkshopViewModel>(), "咖啡工坊"))));
            universalTasks.Children.Add(Item("ScarletGambit", "红藤秘弈", () => _dispatcherService.BeginInvoke(ToggleScarletGambit)));
            HotKeys.Add(universalTasks);

            // ── 自动化（一次性动作：按下执行一次，与点页面按钮等效；地图追踪暂不做） ──
            var automation = new HotKeySettingModel("自动化");
            automation.Children.Add(Item("SchedulerRunGroup", "调度器：运行当前组", () => _dispatcherService.BeginInvoke(() => ExecutePageCommand<SchedulerViewModel>(vm => vm.RunGroupCommand, "调度器：运行当前组"))));
            automation.Children.Add(Item("SchedulerStop", "调度器：停止", () => _dispatcherService.BeginInvoke(() => ExecutePageCommand<SchedulerViewModel>(vm => vm.StopCommand, "调度器：停止"))));
            automation.Children.Add(Item("JsScriptRun", "JS脚本：运行", () => _dispatcherService.BeginInvoke(() => ExecutePageCommand<JsScriptViewModel>(vm => vm.RunCommand, "JS脚本：运行"))));
            automation.Children.Add(Item("JsScriptStop", "JS脚本：停止", () => _dispatcherService.BeginInvoke(() => ExecutePageCommand<JsScriptViewModel>(vm => vm.StopCommand, "JS脚本：停止"))));
            automation.Children.Add(Item("RecordStart", "录制回放：开始录制", () => _dispatcherService.BeginInvoke(StartRecording)));
            automation.Children.Add(Item("RecordStop", "录制回放：停止录制", () => _dispatcherService.BeginInvoke(StopRecording)));
            HotKeys.Add(automation);

            // ── 工具箱：开发者工具 → { 截图, 图片编辑器 → 各工具热键 }。
            // 均为标准节点注册，自动继承 Coordinator 的重复绑定抢占、游戏键占用提醒、
            // 键位类型切换与配置持久化。截图沿用原 ToolkitScreenshot 配置 ID，旧绑定不丢。
            var toolkit = new HotKeySettingModel("工具箱");
            var devTools = new HotKeySettingModel("开发者工具");
            devTools.Children.Add(Item("ToolkitScreenshot", "截图", () => _dispatcherService.BeginInvoke(TriggerToolkitScreenshot)));
            var imgEditor = new HotKeySettingModel("图片编辑器");
            imgEditor.Children.Add(Item("EditorMoveCanvas", "移动画布", () => _dispatcherService.BeginInvoke(() => EditorAction("移动画布", vm => vm.SetToolByHotkey(EditorTool.Move)))));
            imgEditor.Children.Add(Item("EditorMoveSelection", "移动选区", () => _dispatcherService.BeginInvoke(() => EditorAction("移动选区", vm => vm.SetToolByHotkey(EditorTool.MoveSelection)))));
            imgEditor.Children.Add(Item("EditorRectSelect", "矩形选框", () => _dispatcherService.BeginInvoke(() => EditorAction("矩形选框", vm => vm.SetToolByHotkey(EditorTool.Rect)))));
            imgEditor.Children.Add(Item("EditorCircleSelect", "圆形选框", () => _dispatcherService.BeginInvoke(() => EditorAction("圆形选框", vm => vm.SetToolByHotkey(EditorTool.Circle)))));
            imgEditor.Children.Add(Item("EditorMagicWand", "魔术棒", () => _dispatcherService.BeginInvoke(() => EditorAction("魔术棒", vm => vm.SetToolByHotkey(EditorTool.MagicWand)))));
            imgEditor.Children.Add(Item("EditorBrush", "画笔工具", () => _dispatcherService.BeginInvoke(() => EditorAction("画笔工具", vm => vm.SetToolByHotkey(EditorTool.Brush)))));
            imgEditor.Children.Add(Item("EditorFillBucket", "油漆桶", () => _dispatcherService.BeginInvoke(() => EditorAction("油漆桶", vm => vm.SetToolByHotkey(EditorTool.Fill)))));
            imgEditor.Children.Add(Item("EditorPickColor", "吸管", () => _dispatcherService.BeginInvoke(() => EditorAction("吸管", vm => vm.SetToolByHotkey(EditorTool.Pick)))));
            imgEditor.Children.Add(Item("EditorZoomIn", "放大", () => _dispatcherService.BeginInvoke(() => EditorAction("放大", vm => vm.ZoomInCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorZoomOut", "缩小", () => _dispatcherService.BeginInvoke(() => EditorAction("缩小", vm => vm.ZoomOutCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorZoomActual", "1:1", () => _dispatcherService.BeginInvoke(() => EditorAction("1:1", vm => vm.ZoomActualSizeCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorAutoCrop", "剪裁", () => _dispatcherService.BeginInvoke(() => EditorAction("剪裁", vm => vm.AutoCropCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorDeleteOutside", "删选区外", () => _dispatcherService.BeginInvoke(() => EditorAction("删选区外", vm => vm.DeleteOutsideCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorClearSel", "取消选区", () => _dispatcherService.BeginInvoke(() => EditorAction("取消选区", vm => vm.ClearSelCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorUndo", "撤销", () => _dispatcherService.BeginInvoke(() => EditorAction("撤销", vm => vm.UndoCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorRedo", "重做", () => _dispatcherService.BeginInvoke(() => EditorAction("重做", vm => vm.RedoCommand.Execute(null)))));
            imgEditor.Children.Add(Item("EditorRevert", "还原", () => _dispatcherService.BeginInvoke(() => EditorAction("还原", vm => vm.RevertCommand.Execute(null)))));
            // 截图到编辑器（编辑器开着才执行；连续截图请继续用上面开发者工具里的「截图」热键，纯落盘不卡 UI）
            imgEditor.Children.Add(Item("EditorCapture", "截图到编辑器", () => _dispatcherService.BeginInvoke(TriggerEditorCapture)));
            devTools.Children.Add(imgEditor);
            toolkit.Children.Add(devTools);
            HotKeys.Add(toolkit);

            // ── 辅助操控 ──
            var assist = new HotKeySettingModel("辅助操控");
            AddHold(assist, "Drift", "自动飘逸", c => c.AutoDriftEnabled);
            for (int i = 2; i <= 5; i++)
                assist.Children.Add(new HotKeySettingModel($"待开发功能{i}", $"Assist{i}", "", "None"));
            HotKeys.Add(assist);

            // 从字典恢复持久化绑定
            foreach (var m in GetAllNonDirectoryHotkey(HotKeys))
                RestoreOne(m);

            // 按层级缩进：根=0，每层 +1（UI 的 TreeLevelToIndentConverter 按此换算左缩进）
            AssignLevels(HotKeys, 0);
        }

        /// <summary>递归给整棵树节点赋 Level（根=0）。目录与功能项同一层级，UI 文字对齐</summary>
        private static void AssignLevels(IEnumerable<HotKeySettingModel> nodes, int level)
        {
            foreach (var n in nodes)
            {
                n.Level = level;
                AssignLevels(n.Children, level + 1);
            }
        }

        // ────────────── 定义工厂 ──────────────

        private static HotKeySettingModel Item(string id, string name, Action onKeyDown, bool isHold = false, bool allowGlobal = true) =>
            new(name, id, "", nameof(HotKeyTypeEnum.KeyboardMonitor), (_, _) => onKeyDown()) { IsHold = isHold, AllowGlobal = allowGlobal };

        private void AddHold(HotKeySettingModel parent, string id, string name, Expression<Func<AppConfig, bool>> prop)
        {
            var setter = CreateSetter(prop);
            void Set(bool v) => _dispatcherService.BeginInvoke(() =>
            {
                try
                {
                    setter(Config, v);
                    _configService.Save(Config);
                }
                catch (Exception ex)
                {
                    _logService.LogError($"[热键] {name} 失败: {ex.Message}");
                }
            });
            var item = new HotKeySettingModel(name, id, "", nameof(HotKeyTypeEnum.KeyboardMonitor), (_, _) => Set(true)) { IsHold = true, AllowGlobal = false };
            item.OnKeyReleasedAction = () => Set(false);
            parent.Children.Add(item);
        }

        private static Action<AppConfig, bool> CreateSetter(Expression<Func<AppConfig, bool>> prop)
        {
            var pi = (System.Reflection.PropertyInfo)((MemberExpression)prop.Body).Member;
            return (cfg, v) => pi.SetValue(cfg, v);
        }

        private static T LazyGet<T>() where T : class => App.ServiceProvider.GetRequiredService<T>();

        // ────────────── 热键动作 ──────────────

        /// <summary>
        /// 万能事务活动启停切换：与页面按钮走同一 VM 实例的 Start/Stop 命令。
        /// 启动是长耗时任务，命令不等待其结束（停止仍走同一 VM 的 StopCommand）。
        /// </summary>
        private void ToggleActivity(Func<ActivityViewModelBase> getVm, string name)
        {
            try
            {
                var vm = getVm();
                if (vm.IsRunning)
                {
                    vm.StopCommand.Execute(null);
                    _logService.Log($"[热键] 停止：{name}");
                }
                else
                {
                    _ = vm.StartCommand.ExecuteAsync(null);
                    _logService.Log($"[热键] 启动：{name}");
                }
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] {name} 启停失败: {ex.Message}");
            }
        }

        /// <summary>红藤秘弈自动出牌：切换版本活动页同一实例 AutomationViewModel 的启动/停止。</summary>
        private void ToggleScarletGambit()
        {
            try
            {
                var vm = LazyGet<AutomationViewModel>();
                if (vm.IsRunning || vm.IsPaused)
                {
                    vm.StopCommand.Execute(null);
                    _logService.Log("[热键] 停止：红藤秘弈");
                }
                else
                {
                    _ = vm.StartCommand.ExecuteAsync(null);
                    _logService.Log("[热键] 启动：红藤秘弈");
                }
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 红藤秘弈 启停失败: {ex.Message}");
            }
        }

        /// <summary>鱼获大作战：切换 SpearFishRunner（与鱼获页面按钮同一个 ToggleCommand）。</summary>
        private void ToggleFishingCatchBattle()
        {
            try
            {
                var runner = LazyGet<SpearFishRunner>();
                runner.ToggleCommand.Execute(null);
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 鱼获大作战切换失败: {ex.Message}");
            }
        }

        /// <summary>解析页面 VM（均为 Singleton，与页面同一实例）并执行其命令。</summary>
        private void ExecutePageCommand<TVm>(Func<TVm, System.Windows.Input.ICommand> pick, string actionName) where TVm : class
        {
            try
            {
                var cmd = pick(LazyGet<TVm>());
                if (cmd.CanExecute(null))
                    cmd.Execute(null);
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] {actionName} 执行失败: {ex.Message}");
            }
        }

        /// <summary>开始录制：仅当当前没在录时触发（底层是同一个 ToggleRecord 命令）。</summary>
        private void StartRecording()
        {
            try
            {
                var vm = LazyGet<RecordPageViewModel>();
                if (!vm.IsRecording)
                    vm.ToggleRecordCommand.Execute(null);
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 开始录制失败: {ex.Message}");
            }
        }

        /// <summary>停止录制：仅当正在录时触发。</summary>
        private void StopRecording()
        {
            try
            {
                var vm = LazyGet<RecordPageViewModel>();
                if (vm.IsRecording)
                    vm.ToggleRecordCommand.Execute(null);
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 停止录制失败: {ex.Message}");
            }
        }

        /// <summary>工具箱截图热键：完全静默 —— 不拉起/激活工具箱窗口、不抢焦点、不弹任何引导窗或编辑器。
        /// 直接交给单例 VM 后台抓帧并按截图器设置落盘。</summary>
        private void TriggerToolkitScreenshot()
        {
            try
            {
                // 只探测不弹窗：EnsureReady 会弹 StartErrorWindow，这里绝不能用。
                // 引擎没就绪时静默跳过并记日志，绝不因为一个热键打断用户当前窗口。
                if (!EngineGuard.IsReady)
                {
                    _logService.LogDebug("[热键] 工具箱截图跳过：截图引擎未就绪（静默，不弹引导窗）");
                    return;
                }
                LazyGet<DevToolsWindowViewModel>().AutoScreenshotFromHotkey();
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 工具箱截图失败: {ex.Message}");
            }
        }

        /// <summary>编辑器截图热键：编辑器没开 → 静默跳过；开着 → 抓最新游戏帧换入画布。
        /// 与编辑器【截图】按钮等效，但守卫全部静默（不弹引导窗、不激活窗口、不抢焦点）。</summary>
        private void TriggerEditorCapture()
        {
            try
            {
                if (!LazyGet<ImageEditorWindowService>().IsOpen)
                {
                    _logService.LogDebug("[热键] 截图到编辑器跳过：编辑器未打开（静默）");
                    return;
                }
                // 只探测不弹窗：热键绝不能弹 StartErrorWindow 打断用户
                if (!EngineGuard.IsReady)
                {
                    _logService.LogDebug("[热键] 截图到编辑器跳过：截图引擎未就绪（静默）");
                    return;
                }
                LazyGet<DevToolsWindowViewModel>().CaptureToEditorFromHotkey();
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 截图到编辑器失败: {ex.Message}");
            }
        }

        /// <summary>图片编辑器热键统一入口：编辑器没开 → 静默跳过 + debug 日志（不拉窗、不抢焦点）；
        /// 开着 → 执行与按钮同款的操作（切工具 / 放大缩小 / 剪裁 / 撤销等）。</summary>
        private void EditorAction(string name, Action<ViewModels.ScreenshotEditorViewModel> act)
        {
            try
            {
                if (!LazyGet<ImageEditorWindowService>().IsOpen)
                {
                    _logService.LogDebug($"[热键] 图片编辑器[{name}] 跳过：编辑器未打开（静默）");
                    return;
                }
                act(LazyGet<ViewModels.ScreenshotEditorViewModel>());
            }
            catch (Exception ex)
            {
                _logService.LogError($"[热键] 图片编辑器[{name}] 执行失败: {ex.Message}");
            }
        }
    }
}
