using System.Windows;
using System.Windows.Controls;
using TrustSP.Views.Windows;

namespace TrustSP.Views.Pages.Components
{
    public partial class ChildSessionCardControl : UserControl
    {
        public ChildSessionCardControl() => InitializeComponent();

        /// <summary>使用封装好的阅读器窗口展示桌面分身文档，与启动页其他“文档”按钮保持一致。</summary>
        private void OpenChildSessionDoc_Click(object sender, RoutedEventArgs e)
        {
            DocViewerWindow.ShowDoc("TrustSP 桌面分身", "child-session.md");
        }
    }
}