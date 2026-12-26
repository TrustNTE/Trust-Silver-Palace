using System.Windows.Controls;
using TrustSP.ViewModels.Pages.VersionActivity.ScarletGambit;

namespace TrustSP.Views.Pages.VersionActivity.ScarletGambit
{
    /// <summary>
    /// 红藤秘弈自动出牌子页：由 DI 创建（版本活动列表行内展开），DataContext 为 AutomationViewModel。
    /// </summary>
    public partial class ScarletGambitView : UserControl
    {
        public AutomationViewModel? ViewModel { get; }

        // XAML DataTemplate 实例化需要无参构造；此时 DataContext 从父级 ContentControl 继承。
        public ScarletGambitView()
        {
            InitializeComponent();
        }

        public ScarletGambitView(AutomationViewModel viewModel) : this()
        {
            ViewModel = viewModel;
            DataContext = ViewModel;
        }
    }
}