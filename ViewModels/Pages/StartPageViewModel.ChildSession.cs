using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using TrustSP.Helpers.Presentation;

namespace TrustSP.ViewModels.Pages
{
    public partial class StartPageViewModel
    {
        /// <summary>
        /// 启动页“打开桌面分身”入口。子会话内再次打开会嵌套创建下一层桌面，因此先拦下并说明原因。
        /// </summary>
        [RelayCommand]
        private async Task OpenChildSessionAsync()
        {
            if (App.IsChildSessionInstance)
            {
                await UiMessageBox.InfoAsync(
                    "TrustSP 桌面分身",
                    "当前 TrustSP 已经运行在桌面分身中，不能再嵌套打开桌面分身。");
                return;
            }

            _childSessionService.ShowWindow();
        }
    }
}