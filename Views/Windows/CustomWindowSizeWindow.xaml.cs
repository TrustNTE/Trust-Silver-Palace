using System;
using System.Windows;
using TrustSP.Helpers;
using TrustSP.Services.Game.WindowMode;
using Wpf.Ui.Controls;

namespace TrustSP.Views.Windows
{
    /// <summary>
    /// 自定义游戏窗口大小弹窗：输入客户区宽高，点击「应用」后立即调整当前游戏窗口。
    /// 调整由 GameService.ApplyCustomWindowSize 直接查找游戏窗口完成，不依赖截图引擎是否启动。
    /// 全局单例：重复打开只置顶不叠加。
    /// </summary>
    public partial class CustomWindowSizeWindow : FluentWindow
    {
        private const int MinCustomWidth = 640;
        private const int MaxCustomWidth = 7680;
        private const int MinCustomHeight = 360;
        private const int MaxCustomHeight = 4320;

        private static CustomWindowSizeWindow? _instance;
        private readonly Func<int, int, bool> _onApply;

        public CustomWindowSizeWindow(string initialResolution, Func<int, int, bool> onApply)
        {
            InitializeComponent();
            _onApply = onApply;

            if (WindowModeManager.TryParseResolution(initialResolution, out int w, out int h))
            {
                WidthBox.Text = w.ToString();
                HeightBox.Text = h.ToString();
            }
            else
            {
                WidthBox.Text = "1920";
                HeightBox.Text = "1080";
            }

            Loaded += (_, _) =>
            {
                WidthBox.Focus();
                WidthBox.SelectAll();
            };
            Closed += (_, _) => { if (_instance == this) _instance = null; };
        }

        public static void ShowInstance(string initialResolution, Func<int, int, bool> onApply)
        {
            if (_instance is { IsLoaded: true })
            {
                _instance.Activate();
                return;
            }
            _instance = new CustomWindowSizeWindow(initialResolution, onApply);
            _instance.Show();
        }

        private void OnApplyClick(object sender, RoutedEventArgs e)
        {
            ErrorText.Visibility = Visibility.Collapsed;

            if (!int.TryParse(WidthBox.Text.Trim(), out int width)
                || !int.TryParse(HeightBox.Text.Trim(), out int height)
                || width < MinCustomWidth || width > MaxCustomWidth
                || height < MinCustomHeight || height > MaxCustomHeight)
            {
                ShowError(TranslationService.Instance["请输入有效的宽度和高度（640–7680 × 360–4320）"]);
                return;
            }

            if (_onApply(width, height))
            {
                Close();
                return;
            }

            ShowError(TranslationService.Instance["未找到游戏窗口或调整失败，请先启动游戏并确认权限一致"]);
        }

        private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}