using System.Threading;
using System.Threading.Tasks;
using TrustSP.Models;

namespace TrustSP.Services.Interfaces
{
    public interface IRedeemCodeService
    {
        /// <summary>优先拉取远端；网络不可用时回退到随程序发布的 redeem-codes.json。</summary>
        Task<RedeemCodeFeed?> GetLatestFeedAsync(CancellationToken token = default);
    }
}
