using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.Generic;
using TrustSP.Models;

namespace TrustSP.ViewModels.Windows
{
    public partial class RedeemCodeGroupViewModel : ObservableObject
    {
        [ObservableProperty] private string _title = string.Empty;
        [ObservableProperty] private List<string> _codes = new();
        public string Server { get; }
        [ObservableProperty] private bool _isCopying;
        [ObservableProperty] private bool _isCopied;

        public RedeemCodeGroupViewModel(RedeemCodeItem item)
        {
            Title = item.Title;
            Codes = item.Codes;
            Server = item.Server;
        }
    }
}
