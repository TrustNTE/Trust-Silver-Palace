using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using TrustSP.Services.Interfaces;
using TrustSP.ViewModels.Activities;
using TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit;

namespace TrustSP.ViewModels
{
    /// <summary>
    /// 万能事务容器 VM：持有各活动子 VM（直接作为卡片项），
    /// 视图用 ListBox + DataTemplate 按 VM 类型匹配对应卡片视图。
    /// </summary>
    public partial class UniversalTasksViewModel : ObservableObject
    {
        public ObservableCollection<object> ActivityCards { get; } = new();

        public UniversalTasksViewModel(
            CoffeeWorkshopViewModel coffee,
            AutomationViewModel scarletGambit,
            ILogService log,
            IDispatcherService dispatcher)
        {
            ActivityCards.Add(coffee);
            // 红藤秘弈已接入真实自动化 VM，替换原占位卡片，避免在万能事务页误显示“敬请期待”。
            ActivityCards.Add(scarletGambit);
        }
    }
}
