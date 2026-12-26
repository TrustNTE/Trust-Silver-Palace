using Microsoft.Extensions.DependencyInjection;
using System.Windows;
using TrustSP.Models;
using TrustSP.Services.Interfaces;
using TrustSP.ViewModels.Windows;
using TrustSP.Views.Windows;

namespace TrustSP.Services.Implementations
{
    /// <summary>View 创建服务；VM 由 DI 装配，兑换窗口不包含业务代码。</summary>
    public sealed class RedeemWindowService : IRedeemWindowService
    {
        private readonly System.IServiceProvider _services;

        public RedeemWindowService(System.IServiceProvider services)
        {
            _services = services;
        }

        public void ShowRedeemWindow(RedeemCodeFeed feed)
        {
            var vm = ActivatorUtilities.CreateInstance<RedeemCodeWindowViewModel>(_services, feed);
            var window = new RedeemCodeWindow { DataContext = vm };
            window.Closed += (_, _) => vm.Dispose();
            if (Application.Current?.MainWindow is { IsLoaded: true } owner)
                window.Owner = owner;
            window.ShowDialog();
        }
    }
}
