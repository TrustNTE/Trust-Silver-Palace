using System.Linq;
using System.Windows;
using TrustSP.Services.Interfaces;
using TrustSP.ViewModels.Windows;
using TrustSP.Views.Windows;

namespace TrustSP.Services.Position.Silver
{
    /// <summary>
    /// 白银之城定位地图窗口生命周期：同进程独立窗口（与 DPS 窗口一致，不嵌入主窗口页面）。
    /// VM 是 DI 单例（地图缩略图与订阅长期复用）；窗口每次打开 OnWindowShown 订阅定位，关闭 OnWindowClosed 退订。
    /// </summary>
    public sealed class SilverMapWindowService : ISilverMapWindowService
    {
        private readonly SilverMapWindowViewModel _vm;

        public SilverMapWindowService(SilverMapWindowViewModel vm)
        {
            _vm = vm;
        }

        public void ShowSilverMap()
        {
            var app = Application.Current;
            if (app == null) return;

            // 防重复打开：已存在则激活
            var existing = app.Windows.OfType<SilverMapWindow>().FirstOrDefault();
            if (existing != null)
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            _vm.OnWindowShown();

            var win = new SilverMapWindow { DataContext = _vm };

            // Owner 绑主窗口：主窗口真关闭时定位地图窗口跟着关
            if (app.MainWindow is { IsLoaded: true } owner && !ReferenceEquals(owner, win))
            {
                win.Owner = owner;
                owner.Closed += (_, _) => win.Close();
            }

            win.Closed += (_, _) => _vm.OnWindowClosed();
            win.Show();
        }
    }
}