using System.Windows;
using TrustSP.ViewModels.Windows;
using Wpf.Ui.Controls;

namespace TrustSP.Views.Windows
{
    public partial class ChildSessionDiagnosticsWindow : FluentWindow
    {
        public ChildSessionDiagnosticsWindow(ChildSessionDiagnosticsWindowViewModel viewModel)
        {
            DataContext = viewModel;
            InitializeComponent();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}