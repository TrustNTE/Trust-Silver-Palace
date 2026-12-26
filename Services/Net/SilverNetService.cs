using System;
using TrustSP.Services.Dps.Silver;
using TrustSP.Services.Gacha.Silver;
using TrustSP.Services.Position.Silver;

namespace TrustSP.Services.Net
{
    /// <summary>
    /// 白银之城网络服务总入口（对齐 TrustNTE 的“抓包 Hub + 业务服务”装配方式）：
    ///   <see cref="SilverNetKeySource"/>（只读内存取密钥）→ <see cref="SilverNetCaptureHub"/>（抓包/重组/解密/CSMsgPkg）
    ///   → 本类按 cmd 分发 → <see cref="SilverDpsEngine"/> / <see cref="SilverGachaDecoder"/> / UDP 原始数据报。
    /// UI（ViewModel）只需要 new 一个本类、订阅事件、Start()；不依赖具体网卡与句柄细节。
    /// 抽卡/定位的 UI 接入还没做（本轮先完成协议层与解码器），这里把事件出口预留好。
    /// </summary>
    public sealed class SilverNetService : IDisposable
    {
        private readonly SilverNetKeySource _keySource;
        private readonly SilverNetCaptureHub _hub;
        private bool _disposed;

        public SilverDpsEngine Dps { get; }
        public SilverNetCaptureHub Hub => _hub;
        public SilverNetKeySource KeySource => _keySource;
        public bool IsRunning => _hub.IsRunning;

        /// <summary>全部解密后的业务消息（含 cmd）。</summary>
        public event Action<SilverNetMessage>? MessageDecoded;
        /// <summary>战斗日志合入后的 DPS 快照。</summary>
        public event Action<SilverDpsSnapshot>? DpsUpdated;
        /// <summary>抽卡消息（cmd 10720–10727）解码结果。</summary>
        public event Action<SilverGachaDecoded>? GachaDecoded;
        /// <summary>UDP 原始数据报（定位通道原始帧；解密后的定位结果见 <see cref="LocationUpdated"/>）。</summary>
        public event Action<SilverUdpDatagram>? UdpDatagram;
        /// <summary>UDP 定位解密结果（cmd 20002 CS_LocationSync，逐帧触发）。</summary>
        public event Action<SilverLocationSync>? LocationUpdated;
        /// <summary>会话级诊断通知（密钥失效/重建解码会话等），由 DpsSilverEngine 写入 TRACE 日志。</summary>
        public event Action<string>? Notice;

        public SilverNetService()
        {
            _keySource = new SilverNetKeySource();
            Dps = new SilverDpsEngine();
            _hub = new SilverNetCaptureHub(_keySource);
            _hub.MessageDecoded += OnMessage;
            _hub.UdpDatagram += dg => UdpDatagram?.Invoke(dg);
            _hub.LocationReceived += loc => LocationUpdated?.Invoke(loc);
            _hub.Notice += n => Notice?.Invoke(n);
            Dps.Updated += snap => DpsUpdated?.Invoke(snap);
        }

        /// <summary>开始抓包监听。首次调用会自动尝试从游戏进程内存读取会话密钥（找不到时等后续包到达再重试）。</summary>
        public void Start(string? deviceName = null, string bpfFilter = "tcp or udp") => _hub.Start(deviceName, bpfFilter);

        public void Stop() => _hub.Stop();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _hub.Dispose();
            _keySource.Dispose();
        }

        private void OnMessage(SilverNetMessage msg)
        {
            MessageDecoded?.Invoke(msg);
            Dps.ProcessMessage(msg);
            if (msg.Cmd >= SilverCmd.CsDoGachaReq && msg.Cmd <= SilverCmd.ScGachaSelfSelectClaimRsp)
            {
                var g = SilverGachaDecoder.Decode(msg);
                if (g != null) GachaDecoded?.Invoke(g);
            }
        }
    }
}