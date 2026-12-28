using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TrustSP.Models.ChildSession
{
    /// <summary>
    /// 桌面分身偏好配置。挂在 AppConfig 下，随 config.json 一起持久化；
    /// 所有需要重连 RDP 才能生效的开关都保存在这里，避免重启后回到默认值。
    /// </summary>
    [Serializable]
    public partial class ChildSessionConfig : ObservableObject
    {
        [ObservableProperty]
        private WindowPositionConfig? _normalWindowPosition;

        [ObservableProperty]
        private WindowPositionConfig? _smallWindowPosition;

        [ObservableProperty]
        private bool _topmostEnabled;

        /// <summary>RDP 画面是否自适应窗口；关闭时按 1:1 显示。</summary>
        [ObservableProperty]
        private bool _smartSizingEnabled = true;

        [ObservableProperty]
        private bool _keepAspectRatio = true;

        /// <summary>Alt+Tab、Windows 键等系统组合键是否发送到桌面分身。</summary>
        [ObservableProperty]
        private bool _sendSystemShortcutsToRemote = true;

        [ObservableProperty]
        private bool _audioMuted;

        /// <summary>观看模式只显示画面，键鼠输入不会进入桌面分身。</summary>
        [ObservableProperty]
        private bool _watchModeEnabled;
    }

    [Serializable]
    public sealed class WindowPositionConfig
    {
        public int Left { get; set; }

        public int Top { get; set; }

        public WindowPositionConfig()
        {
        }

        public WindowPositionConfig(int left, int top)
        {
            Left = left;
            Top = top;
        }
    }
}