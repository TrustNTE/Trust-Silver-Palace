using System.Linq;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using TrustSP.Views.Windows;

namespace TrustSP.Services.ChildSession
{
    /// <summary>
    /// 诊断面板的窗口控制器。面板是非模态工具窗，重复点击只激活已有窗口，
    /// 不重复创建，避免多次点击叠出多个环境检查面板互相覆盖结果。
    /// </summary>
    public sealed class ChildSessionDiagnosticsWindowService
    {
        private ChildSessionDiagnosticsWindow? _window;

        public void ShowOrActivate()
        {
            if (_window is { IsLoaded: true } existing)
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }

                existing.Activate();
                return;
            }

            var window = App.ServiceProvider.GetService<ChildSessionDiagnosticsWindow>();
            if (window is null)
            {
                return;
            }

            window.Owner = Application.Current.Windows.OfType<ChildSessionWindow>().FirstOrDefault()
                           ?? Application.Current.MainWindow;
            window.Closed += (_, _) => _window = null;
            _window = window;
            window.Show();
        }
    }
}