namespace TrustSP.Services.Interfaces
{
    /// <summary>
    /// 白银之城定位地图窗口服务：窗口生命周期（防重复打开、Owner 绑主窗口、跟随主窗口关闭）与 VM 挂接。
    /// </summary>
    public interface ISilverMapWindowService
    {
        /// <summary>显示白银之城定位地图窗口；已打开则激活置前。</summary>
        void ShowSilverMap();
    }
}