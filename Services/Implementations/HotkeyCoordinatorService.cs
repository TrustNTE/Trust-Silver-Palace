using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using TrustSP.Helpers;                 // TranslationService（弹窗文案查翻译表用）
using TrustSP.Models;
using TrustSP.Services.Interfaces;

namespace TrustSP.Services.Implementations
{
    public partial class HotkeyCoordinatorService : IDisposable
    {
        private readonly IHotKeyService _hotKeyService;
        private readonly IConfigService _configService;
        private readonly IDialogService _dialogService;
        private readonly IDispatcherService _dispatcherService;
        private readonly AutomationService _automationService;
        private readonly ILogService _logService;

        public AppConfig Config { get; set; }

        public ObservableCollection<HotKeySettingModel> HotKeys { get; } = new();

        /// <summary>
        /// 快捷键绑定发生变化（改键 / 抢占清空 / 回滚 / 导入 / 重置）时触发，UI 线程。
        /// 快捷键遮罩提示用它刷新显示内容。
        /// </summary>
        public event Action? HotKeysChanged;

        private readonly Dictionary<string, HotKey> _acceptedHotKeys = new();
        private readonly HashSet<string> _rollingBackHotKeyProperties = new();
        private bool _isInitializing = true;

        // 白银之城当前版本的游戏内快捷键占用表。
        // 绑定时若与这些键重合：底层监听写日志提醒，全局独占弹窗确认。
        private readonly Dictionary<string, string> _nteKeyConflicts = new()
        {
            { "F1", "城中大事" },
            { "F2", "待办事项" },
            { "F3", "破幕（抽卡）" },
            { "F5", "商城" },
            { "F6", "拍照" },
            { "K", "委托" },
            { "L", "侦探行令" },
            { "M", "大地图" },
            { "C", "角色列表" }
        };

        public HotkeyCoordinatorService(
            IHotKeyService hotKeyService,
            IConfigService configService,
            IDialogService dialogService,
            IDispatcherService dispatcherService,
            AutomationService automationService,
            ILogService logService)
        {
            _hotKeyService = hotKeyService;
            _configService = configService;
            _dialogService = dialogService;
            _dispatcherService = dispatcherService;
            _automationService = automationService;
            _logService = logService;

            Config = _configService.Load();
            if (Config.HotKeyConfig == null) Config.HotKeyConfig = new HotKeyConfig();

            // 录入闸门：录入框聚焦期间挂起/恢复全局热键注册
            HotKeyCaptureGate.Started += SuspendGlobalForCapture;
            HotKeyCaptureGate.Ended += ResumeGlobalAfterCapture;

            BuildTree();
            Initialize();
        }

        private void Initialize()
        {
            _hotKeyService.StartListening();
            _hotKeyService.OnKeyPressed += OnGlobalKeyPressed;
            _hotKeyService.OnKeyReleased += OnGlobalKeyReleased;

            var list = GetAllNonDirectoryHotkey(HotKeys);
            foreach (var model in list)
            {
                // 老配置残留纠正：长按功能不允许全局热键（历史配置里可能是 GlobalRegister）
                if (!model.AllowGlobal && model.HotKeyType == HotKeyTypeEnum.GlobalRegister)
                {
                    model.HotKeyType = HotKeyTypeEnum.KeyboardMonitor;
                    UpdateHotKeyConfig(model);
                }

                _acceptedHotKeys[model.ConfigPropertyName] = model.HotKey;
                model.RegisterHotKey(_hotKeyService);

                model.PropertyChanged += (sender, e) =>
                {
                    if (sender is not HotKeySettingModel m) return;
                    if (_isInitializing) return;

                    if (e.PropertyName == nameof(HotKeySettingModel.HotKey))
                    {
                        if (_rollingBackHotKeyProperties.Remove(m.ConfigPropertyName))
                        {
                            // 回滚路径：只落盘，不再触发冲突/抢占（防二次弹窗）
                            UpdateHotKeyConfig(m);
                            HotKeysChanged?.Invoke();
                        }
                        else
                        {
                            var newHotKey = m.HotKey;
                            var previousHotKey = _acceptedHotKeys.GetValueOrDefault(m.ConfigPropertyName, HotKey.None);
                            UpdateHotKeyConfig(m);
                            _acceptedHotKeys[m.ConfigPropertyName] = newHotKey;

                            // 后绑获胜：无条件立即抢占（不再被弹窗劫持）
                            var victim = RemoveDuplicateHotKey(m);

                            // 游戏键提醒：只是提醒，不阻塞绑定
                            WarnGameKeyConflictIfNeeded(m, newHotKey, previousHotKey, victim);

                            HotKeysChanged?.Invoke();
                        }
                    }
                    else if (e.PropertyName == nameof(HotKeySettingModel.HotKeyType))
                    {
                        UpdateHotKeyConfig(m);
                    }

                    m.UnRegisterHotKey(_hotKeyService);
                    m.RegisterHotKey(_hotKeyService);
                    // 注：UpdateHotKeyConfig 内部已 Save，这里不再重复落盘
                };
            }

            _isInitializing = false;
        }

        // ══════════ 录入闸门 ══════════

        private void SuspendGlobalForCapture()
        {
            foreach (var m in GetAllNonDirectoryHotkey(HotKeys))
                if (m.HotKeyType == HotKeyTypeEnum.GlobalRegister && !m.HotKey.IsEmpty)
                    m.UnRegisterHotKey(_hotKeyService);
        }

        private void ResumeGlobalAfterCapture()
        {
            foreach (var m in GetAllNonDirectoryHotkey(HotKeys))
                if (m.HotKeyType == HotKeyTypeEnum.GlobalRegister && !m.HotKey.IsEmpty)
                {
                    m.UnRegisterHotKey(_hotKeyService);
                    m.RegisterHotKey(_hotKeyService);
                }
        }

        // ══════════ 恢复持久化 ══════════

        private void RestoreOne(HotKeySettingModel m)
        {
            if (!Config.HotKeySettings.TryGetValue(m.ConfigPropertyName, out var it) || it.Key == 0) return;

            var key = KeyInterop.KeyFromVirtualKey(it.Key);

            // 历史垃圾键（如 Alt 单按录成的 System）不恢复，并从配置中自清理
            if (key is Key.None or Key.System or Key.Tab or Key.ImeProcessed or Key.DeadCharProcessed)
            {
                Config.HotKeySettings.Remove(m.ConfigPropertyName);
                return;
            }

            m.HotKey = new HotKey { Key = key, Modifiers = (ModifierKeys)it.Modifiers };
            if (Enum.TryParse<HotKeyTypeEnum>(it.HotKeyType, out var t)) m.HotKeyType = t;
        }

        // ══════════ 钩子路由（录入期静音） ══════════

        private void OnGlobalKeyPressed(HotKey pressedHotKey)
        {
            if (HotKeyCaptureGate.IsCapturing) return; // 录入中不触发任何功能

            var list = GetAllNonDirectoryHotkey(HotKeys);
            foreach (var m in list)
            {
                if (m.HotKeyType == HotKeyTypeEnum.KeyboardMonitor && SameKey(m.HotKey, pressedHotKey))
                {
                    _dispatcherService.BeginInvoke(() => m.OnKeyDownAction?.Invoke(m, EventArgs.Empty));
                    break;
                }
            }
        }

        private void OnGlobalKeyReleased(HotKey releasedHotKey)
        {
            if (HotKeyCaptureGate.IsCapturing) return; // 同上

            var list = GetAllNonDirectoryHotkey(HotKeys);
            foreach (var m in list)
            {
                if (m.IsHold && m.HotKeyType == HotKeyTypeEnum.KeyboardMonitor && SameKey(m.HotKey, releasedHotKey))
                {
                    _dispatcherService.BeginInvoke(() => m.OnKeyReleasedAction?.Invoke());
                    break;
                }
            }
        }

        // ══════════ 树遍历 ══════════

        public static List<HotKeySettingModel> GetAllNonDirectoryHotkey(IEnumerable<HotKeySettingModel> modelList)
        {
            var list = new List<HotKeySettingModel>();
            foreach (var model in modelList)
            {
                if (!model.IsDirectory) list.Add(model);
                list.AddRange(GetAllNonDirectoryChildren(model));
            }
            return list;
        }

        public static List<HotKeySettingModel> GetAllNonDirectoryChildren(HotKeySettingModel model)
        {
            var result = new List<HotKeySettingModel>();
            if (model.Children.Count == 0) return result;
            foreach (var child in model.Children)
            {
                if (!child.IsDirectory) result.Add(child);
                result.AddRange(GetAllNonDirectoryChildren(child));
            }
            return result;
        }

        // ══════════ 落盘 ══════════

        private void UpdateHotKeyConfig(HotKeySettingModel m)
        {
            if (m.HotKey.IsEmpty)
                Config.HotKeySettings.Remove(m.ConfigPropertyName);
            else
                Config.HotKeySettings[m.ConfigPropertyName] = new HotKeyConfigItem
                {
                    Id = m.ConfigPropertyName,
                    Key = KeyInterop.VirtualKeyFromKey(m.HotKey.Key),
                    Modifiers = (int)m.HotKey.Modifiers,
                    HotKeyType = m.HotKeyType.ToString()
                };
            _configService.Save(Config);
        }

        // ══════════ 绑定查询（录制热键抑制用） ══════════
        /// <summary>
        /// 按定义 ID（= ConfigPropertyName）取当前绑定的键值集合（VK code）。
        /// 键值与键盘钩子的 e.KeyValue 同源，可直接比对。
        /// 读 Config 而非 HotKeys 树：UpdateHotKeyConfig 每次改键都会同步落盘，Config 恒为最新。
        /// </summary>
        public IReadOnlyCollection<int> GetBoundKeyCodes(params string[] ids)
        {
            var result = new HashSet<int>();
            foreach (var id in ids)
            {
                if (Config.HotKeySettings.TryGetValue(id, out var item) && item.Key > 0)
                    result.Add(item.Key);
            }
            return result;
        }

        // ══════════ 抢占（后绑获胜） ══════════

        /// <summary>清掉与本项冲突的旧绑定，返回被抢占的那一项（可能为 null）</summary>
        private HotKeySettingModel? RemoveDuplicateHotKey(HotKeySettingModel current)
        {
            if (current.HotKey.IsEmpty) return null;

            foreach (var m in GetAllNonDirectoryHotkey(HotKeys))
            {
                if (m.ConfigPropertyName == current.ConfigPropertyName) continue;
                if (m.HotKey.IsEmpty) continue;

                if (SameKey(m.HotKey, current.HotKey))
                {
                    _logService.LogWarning($"[快捷键] {FormatKey(current.HotKey)} 已改绑给【{current.FunctionName}】，【{m.FunctionName}】的原绑定已自动清空");
                    m.HotKey = HotKey.None;
                    return m;
                }
            }
            return null;
        }

        /// <summary>
        /// 生成快捷键遮罩提示的内容：按树的顺序列出全部已绑定按键的功能。
        /// 根目录下的功能只显示功能名；更深层的功能前面带上它的直接父级名（如「图片编辑器 › 撤销」）。
        /// </summary>
        public static List<HotkeyHintEntry> BuildHintEntries(IEnumerable<HotKeySettingModel> roots)
        {
            var list = new List<HotkeyHintEntry>();
            WalkForHint(roots, null, true, list);
            return list;
        }

        private static void WalkForHint(IEnumerable<HotKeySettingModel> nodes, string? parentName, bool isRootLevel, List<HotkeyHintEntry> result)
        {
            foreach (var node in nodes)
            {
                if (node.IsDirectory)
                {
                    // 根目录下的功能不带前缀；根目录再往下的目录，其子项带目录名
                    WalkForHint(node.Children, isRootLevel ? null : Trans(node.FunctionName), false, result);
                    continue;
                }
                if (node.HotKey.IsEmpty) continue;
                string name = parentName == null ? node.DisplayName : $"{parentName} › {node.DisplayName}";
                result.Add(new HotkeyHintEntry(name, node.HotKey.ToString()));
            }
        }

        // ══════════ 游戏键提醒（事后、非阻塞） ══════════

        private void WarnGameKeyConflictIfNeeded(HotKeySettingModel model, HotKey newHotKey, HotKey previousHotKey, HotKeySettingModel? victim)
        {
            if (newHotKey.IsEmpty) return;
            if (newHotKey.Modifiers != ModifierKeys.None) return;
            if (!_nteKeyConflicts.TryGetValue(newHotKey.ToString(), out var gameName)) return;

            gameName = Trans(gameName);   // 游戏功能名随界面语言翻译

            // 键鼠监听不吞键：日志提醒即可，不打断
            if (model.HotKeyType == HotKeyTypeEnum.KeyboardMonitor)
            {
                _logService.LogWarning($"[快捷键] {newHotKey} 与游戏功能【{gameName}】重合（底层监听）：按下时游戏与软件会同时触发");
                return;
            }

            // 全局独占会吞键：弹确认。注意绑定与抢占此时已生效，取消则整体还原
            _dispatcherService.BeginInvoke(() => _ = WarnGlobalAsync(model, newHotKey, previousHotKey, victim, gameName));
        }

        private async Task WarnGlobalAsync(HotKeySettingModel model, HotKey newHotKey, HotKey previousHotKey, HotKeySettingModel? victim, string gameName)
        {
            try
            {
                // 标题与正文走翻译表；正文整句做 key，带 {0}={键} {1}={游戏功能} 占位符
                bool confirm = await _dialogService.ShowConfirmAsync(
                    Trans("快捷键冲突提醒"),
                    string.Format(Trans("全局热键会独占 {0}，白银之城的【{1}】将无法收到该键。\n\n确定使用吗？"), newHotKey, gameName));

                if (confirm) return;
                if (!SameKey(model.HotKey, newHotKey)) return; // 弹窗期间用户又改了键，不动

                // 还原自己
                _acceptedHotKeys[model.ConfigPropertyName] = previousHotKey;
                _rollingBackHotKeyProperties.Add(model.ConfigPropertyName);
                model.HotKey = previousHotKey;

                // 还原被抢占的对方（走 rollback 分支：只落盘，不会反向弹窗/抢占）
                if (victim != null && victim.HotKey.IsEmpty)
                {
                    _acceptedHotKeys[victim.ConfigPropertyName] = newHotKey;
                    _rollingBackHotKeyProperties.Add(victim.ConfigPropertyName);
                    victim.HotKey = newHotKey;
                }
            }
            catch (Exception ex)
            {
                // 提醒失败不影响已完成的绑定与抢占
                _logService.LogError($"[快捷键] 冲突提醒失败: {ex.Message}");
            }
        }

        // ══════════ 工具 ══════════

        /// <summary>查翻译表：简体中文下原样返回 key，缺 key 时优雅降级为中文</summary>
        private static string Trans(string key) => TranslationService.Instance[key];

        private static bool SameKey(HotKey a, HotKey b)
            => !a.IsEmpty && !b.IsEmpty && a.Key == b.Key && a.Modifiers == b.Modifiers;

        private static string FormatKey(HotKey hk)
            => (hk.Modifiers == ModifierKeys.None ? "" : $"{hk.Modifiers}+") + hk.Key;

        public void Dispose()
        {
            HotKeyCaptureGate.Started -= SuspendGlobalForCapture;
            HotKeyCaptureGate.Ended -= ResumeGlobalAfterCapture;
            _hotKeyService.OnKeyPressed -= OnGlobalKeyPressed;
            _hotKeyService.OnKeyReleased -= OnGlobalKeyReleased;
            foreach (var m in GetAllNonDirectoryHotkey(HotKeys))
                m.UnRegisterHotKey(_hotKeyService);
            _hotKeyService.StopListening();
        }
    }
}
