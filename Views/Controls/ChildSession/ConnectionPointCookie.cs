using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TrustSP.Views.Controls.ChildSession
{
    /// <summary>
    /// 手动建立 ActiveX 控件的 COM 连接点，让 RDP 客户端事件能回调到托管事件接收器。
    /// 直接使用 COM 的 IConnectionPointContainer / IConnectionPoint，不依赖 WinForms 内部类型，
    /// 避免运行时版本差异导致找不到内部实现。
    /// </summary>
    internal sealed class ConnectionPointCookie
    {
        private IConnectionPoint? _connectionPoint;
        private int _cookie;

        internal ConnectionPointCookie(object source, object sink, Type eventInterface)
        {
            if (source is not IConnectionPointContainer container)
            {
                throw new InvalidCastException("RDP ActiveX 控件未提供连接点容器。");
            }

            var eventInterfaceId = eventInterface.GUID;
            container.FindConnectionPoint(ref eventInterfaceId, out _connectionPoint);
            if (_connectionPoint is null)
            {
                throw new InvalidOperationException("RDP ActiveX 控件未提供所需的事件连接点。");
            }

            _connectionPoint.Advise(sink, out _cookie);
        }

        internal void Disconnect()
        {
            if (_connectionPoint is null)
            {
                return;
            }

            try
            {
                if (_cookie != 0)
                {
                    _connectionPoint.Unadvise(_cookie);
                }
            }
            finally
            {
                _cookie = 0;
                Marshal.ReleaseComObject(_connectionPoint);
                _connectionPoint = null;
            }
        }
    }
}