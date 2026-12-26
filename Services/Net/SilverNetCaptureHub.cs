using SharpPcap;
using SharpPcap.LibPcap;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using TrustSP.Services.Position.Silver;

namespace TrustSP.Services.Net
{
    /// <summary>
    /// 白银之城网络抓包 Hub：SharpPcap 抓包 → IPv4/TCP/UDP 解析 → TCP 流重组 →
    /// <see cref="SilverNetSession"/> 解密分发。结构对齐 TrustNTE 的 PacketCaptureHub。
    ///
    /// 只监听，不发送、不修改任何网络流量；密钥来源是 <see cref="SilverNetKeySource"/> 的只读内存读取。
    /// 在当前实现中 TCP 会话按“游戏登录连接”单会话处理（实测抽卡/战斗都走同一条 2038↔30045 长连接），
    /// 若检测到密钥变化会自动重建解码会话。
    /// </summary>
    public sealed class SilverNetCaptureHub : IDisposable
    {
        private sealed class TcpFlow
        {
            public uint NextSeq;
            public bool Started;
            public readonly SortedDictionary<uint, byte[]> Pending = new();
        }

        private readonly SilverNetKeySource? _keySource;
        private readonly SilverNetKeyState? _staticKeys;
        private readonly object _lock = new();
        private readonly List<LibPcapLiveDevice> _devices = new();
        private readonly Dictionary<ulong, TcpFlow> _flows = new();
        private readonly HashSet<uint> _localIps = new();
        private SilverNetSession? _session;
        private byte[]? _sessionS2c;
        private byte[]? _sessionC2s;
        private bool _disposed;

        // 2026-12-20 18:05 修复“UI 一直无数据”的根因：实测游戏会在同一条 TCP 长连接（3383↔30005）中途重新协商会话密钥
        // （旧 state 0x25ca404c0 被释放，新 state 0x2a3cc8980 装着全新 s2c/c2s 密钥；抓包帧用新密钥可正常解开）。
        // 原先 HandleTcp 只在 _session==null 时调用 EnsureSession，会话一旦建好就再也不重读内存密钥 —— 重协商后
        // 旧会话拿着旧密钥对每一帧都 GCM 校验失败：解密帧/业务消息不再增长、23800 永远不再出现、UI 停在旧快照。
        // 现在每个游戏 TCP 段都核对一次密钥（1 秒节流，热路径开销仅一次 768B ReadProcessMemory）：密钥不变复用会话，
        // 失效则触发后台扫描，扫描出密钥后由 EnsureSession 重建会话。
        private DateTime _lastKeyCheckUtc = DateTime.MinValue;
        private const int KeyRecheckIntervalMs = 1000;
        /// <summary>跨会话累计的成功解密帧数（重建会话后不清零，便于日志辨别“真的在持续解密”还是“会话重建后计数回退”）。</summary>
        private long _totalDecryptedFrames;
        public long DecryptedFramesTotal => Interlocked.Read(ref _totalDecryptedFrames);

        // ---- 游戏 TCP 流过滤（2026-12-20 16:02 修复：2040 个 TCP 段只解出 2 帧）----
        // 问题根因：抓包回调把网卡上“所有 TCP 连接”（浏览器/豆包客户端/平台 443 等）的载荷都喂进同一条
        // 解码会话的两个方向缓冲，和游戏流混在一起 → 滑窗 resync 被持续打断，几乎对齐不上（解密帧=2/2040段）。
        // 解决：用 iphlpapi GetExtendedTcpTable 按 PID 取出游戏进程正在用的本地端口，只放行“本地端口属于游戏进程
        // 且对端不是常见 Web 端口(80/443/8080/8443)”的 TCP 流；每 2 秒刷新一次端口表（游戏重连换端口能跟上）。
        private readonly HashSet<ushort> _gameTcpLocalPorts = new();
        private DateTime _gamePortsRefreshedAt = DateTime.MinValue;
        private long _gameTcpSegmentCount;
        /// <summary>通过游戏流过滤的 TCP 段数（真正送入解码器的段）。</summary>
        public long GameTcpSegmentCount => Interlocked.Read(ref _gameTcpSegmentCount);
        /// <summary>已观测到的游戏网关端口：PID 查询暂不可用时的兜底放行列表。</summary>
        private static readonly HashSet<ushort> KnownGameServerPorts = new() { 30021, 30045, 30059 };

        public string? DeviceName { get; private set; }
        public bool IsRunning { get; private set; }

        public long TcpSegmentCount { get; private set; }
        public long UdpDatagramCount { get; private set; }
        public long MessageCount { get; private set; }
        public SilverNetSession? CurrentSession => _session;

        // ---- UDP 定位通道（30005，独立密钥）----
        // 2026-12-20 破解：UDP 帧 = [connid 8][nonce 12][密文][tag 16]，AES-256-GCM、AAD=connid、独立于 TCP 的密钥；
        // 密钥由 SilverUdpKeySource 从游戏进程内存里按 connid 定位（见该类注释）。
        // 解密出来的 cmd 20002 CS_LocationSync 通过 LocationReceived 抛给业务层（DPS 引擎写 TRACE）。
        private readonly object _udpKeyLock = new();
        private SilverUdpKeySource? _udpKeySource;
        private readonly HashSet<ushort> _gameUdpLocalPorts = new();
        private readonly HashSet<ushort> _seenGameUdpRemotePorts = new();
        private int _gameUdpPid;
        private DateTime _gameUdpPortsRefreshedAt = DateTime.MinValue;
        private long _udpDecryptedFrames;
        private long _locationsDecoded;
        /// <summary>成功解密并通过明文解析的 UDP 数据报数（含 ping/pong）。</summary>
        public long UdpDecryptedFrames => Interlocked.Read(ref _udpDecryptedFrames);
        /// <summary>解出的 CS_LocationSync（cmd 20002）条数。</summary>
        public long LocationsDecoded => Interlocked.Read(ref _locationsDecoded);

        /// <summary>解密后的业务消息（全部 cmd，业务层按 <see cref="SilverNetMessage.Cmd"/> 过滤）。</summary>
        public event Action<SilverNetMessage>? MessageDecoded;
        /// <summary>会话级诊断通知（密钥失效/重建会话等），由上层写入 TRACE 日志。</summary>
        public event Action<string>? Notice;
        /// <summary>UDP 原始数据报（定位协议通道）。</summary>
        public event Action<SilverUdpDatagram>? UdpDatagram;
        /// <summary>UDP 定位解密结果：CS_LocationSync（cmd 20002）逐条触发。</summary>
        public event Action<SilverLocationSync>? LocationReceived;

        public SilverNetCaptureHub(SilverNetKeySource keySource)
        {
            _keySource = keySource;
            CollectLocalIps();
        }

        /// <summary>
        /// 离线回放/单元测试用：直接用已知密钥构造，不访问进程内存。
        /// 配合 <see cref="ProcessPacket"/> 可把抓包文件（时间戳+以太网帧 hex）整条链路重放一遍。
        /// </summary>
        public SilverNetCaptureHub(SilverNetKeyState staticKeys)
        {
            _staticKeys = staticKeys;
            _session = CreateSession(staticKeys);
            _sessionS2c = staticKeys.S2cKey;
            _sessionC2s = staticKeys.C2sKey;
            CollectLocalIps();
        }

        private void CollectLocalIps()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        _localIps.Add(BinaryPrimitives.ReadUInt32BigEndian(b));
                    }
                }
            }
            catch { /* 取本地地址失败只影响方向判定，不影响抓包 */ }
            _localIps.Add(0x7F000001); // 127.0.0.1
        }

        public void Start(string? deviceName = null, string bpfFilter = "tcp or udp")
        {
            if (IsRunning) return;
            var list = LibPcapLiveDeviceList.Instance;
            LibPcapLiveDevice dev;
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                dev = list.FirstOrDefault(d => d.Name == deviceName)
                      ?? throw new InvalidOperationException($"未找到抓包网卡：{deviceName}");
            }
            else
            {
                dev = list.FirstOrDefault(d => d.Addresses.Any(a =>
                    a.Addr?.ipAddress is IPAddress ip &&
                    ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)))
                      ?? throw new InvalidOperationException("没有可用抓包网卡，请确认已安装 Npcap。");
            }
            dev.Open(new DeviceConfiguration { Immediate = true, ReadTimeout = 100 });
            _devices.Add(dev);
            dev.Filter = bpfFilter;
            dev.OnPacketArrival += OnPacketArrival;
            dev.StartCapture();
            DeviceName = dev.Name;
            IsRunning = true;
        }

        public void Stop()
        {
            foreach (var d in _devices)
            {
                try { d.OnPacketArrival -= OnPacketArrival; d.StopCapture(); d.Close(); }
                catch { /* 关闭异常可忽略 */ }
            }
            _devices.Clear();
            _gameTcpLocalPorts.Clear(); _gamePortsRefreshedAt = DateTime.MinValue; Interlocked.Exchange(ref _gameTcpSegmentCount, 0);
            _gameUdpLocalPorts.Clear(); _seenGameUdpRemotePorts.Clear(); _gameUdpPid = 0; _gameUdpPortsRefreshedAt = DateTime.MinValue;
            lock (_lock) { _flows.Clear(); _session = null; _sessionS2c = null; _sessionC2s = null; _lastKeyCheckUtc = DateTime.MinValue; }
            IsRunning = false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
            lock (_udpKeyLock) { _udpKeySource?.Dispose(); _udpKeySource = null; }
        }

        // ------------------------------------------------------------------ 抓包回调

        private void OnPacketArrival(object sender, PacketCapture e)
        {
            try
            {
                var raw = e.GetPacket();
                HandlePacketData(raw.Data, (int)raw.LinkLayerType, new DateTimeOffset(raw.Timeval.Date.ToUniversalTime()));
            }
            catch { /* 无关/损坏包静默丢弃，不能让异常冒到 SharpPcap 线程 */ }
        }

        /// <summary>
        /// 离线回放入口：喂一个完整链路层帧（以太网帧字节）。离线测试/回放工具复用与实时抓包
        /// 完全相同的解析与重组代码路径，避免“测试过的逻辑”和“线上逻辑”分叉。
        /// </summary>
        public void ProcessPacket(byte[] data, int linkLayerType, DateTimeOffset ts) => HandlePacketData(data, linkLayerType, ts);

        private void HandlePacketData(byte[] data, int linkLayerType, DateTimeOffset ts)
        {
            int link = RawLinkOffset((PacketDotNet.LinkLayers)linkLayerType);
            if (link < 0) return;
            int ip = ParseLinkToIp(data, link);
            if (ip < 0 || data.Length < ip + 20) return;
            if ((data[ip] >> 4) != 4) return;

            int ihl = (data[ip] & 0x0F) * 4;
            if (ihl < 20 || data.Length < ip + ihl + 8) return;
            // 分片包本轮不处理（TCP 重组不适合跨 IP 分片；定位 UDP 包很小不会分片）
            if ((((data[ip + 6] << 8) | data[ip + 7]) & 0x3FFF) != 0) return;

            int totalLen = (data[ip + 2] << 8) | data[ip + 3];
            int ipEnd = Math.Min(data.Length, totalLen >= ihl ? ip + totalLen : data.Length);
            byte proto = data[ip + 9];
            int l4 = ip + ihl;
            if (l4 > ipEnd) return;

            uint srcIp = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(ip + 12, 4));
            uint dstIp = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(ip + 16, 4));

            if (proto == 6) HandleTcp(data, l4, ipEnd, srcIp, dstIp, ts);
            else if (proto == 17) HandleUdp(data, l4, ipEnd, srcIp, dstIp, ts);
        }

        private void HandleTcp(byte[] data, int l4, int ipEnd, uint srcIp, uint dstIp, DateTimeOffset ts)
        {
            if (l4 + 20 > ipEnd) return;
            ushort sport = (ushort)((data[l4] << 8) | data[l4 + 1]);
            ushort dport = (ushort)((data[l4 + 2] << 8) | data[l4 + 3]);
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(l4 + 4, 4));
            int doff = (data[l4 + 12] >> 4) * 4;
            if (doff < 20 || l4 + doff > ipEnd) return;
            int payloadLen = ipEnd - (l4 + doff);
            if (payloadLen <= 0) return;

            TcpSegmentCount++;
            if (!IsGameTcpFlow(srcIp, dstIp, sport, dport)) return; // 非游戏 TCP 流混入会破坏解码会话的对齐，直接丢弃
            Interlocked.Increment(ref _gameTcpSegmentCount);
            bool fromClient = ResolveFromClient(srcIp, dstIp, sport, dport);

            ulong flowKey = FlowKey(srcIp, sport, dstIp, dport);
            lock (_lock)
            {
                // 不能只在 _session==null 时检查：同一 TCP 连接中途游戏会重新协商密钥（见字段 _lastKeyCheckUtc 注释），
                // EnsureSession 内部对“已有会话”做 1 秒节流核对，密钥变化/地址失效时自动重建会话。
                EnsureSession();
                if (_session == null) return; // 没有密钥（游戏没开/权限不够）：数据直接丢

                if (!_flows.TryGetValue(flowKey, out var flow))
                {
                    flow = new TcpFlow();
                    _flows[flowKey] = flow;
                }

                var payload = new ReadOnlySpan<byte>(data, l4 + doff, payloadLen);
                // 记录/丢弃来自非期望方向的“同流”数据由 session 自己按方向解密校验
                foreach (var chunk in Reassemble(flow, seq, payload))
                {
                    _session.Feed(fromClient, chunk, ts);
                }
            }
        }

        /// <summary>TCP 流重组：处理乱序/重传/重叠，只有连续序号的数据才交给会话解码。</summary>
        private static IEnumerable<byte[]> Reassemble(TcpFlow flow, uint seq, ReadOnlySpan<byte> payload)
        {
            var output = new List<byte[]>();
            if (!flow.Started)
            {
                // 抓包可能从连接中途开始：以第一段序号为基准（之前的数据本来也收不到）
                flow.Started = true;
                flow.NextSeq = seq;
            }

            int diff = unchecked((int)(seq - flow.NextSeq));
            if (diff < 0)
            {
                int skip = -diff;
                if (skip >= payload.Length) return output;
                payload = payload.Slice(skip);
                seq = flow.NextSeq;
            }
            else if (diff > 0)
            {
                if (flow.Pending.Count < 64 && payload.Length > 0)
                    flow.Pending[seq] = payload.ToArray();
                return output;
            }

            // seq == NextSeq：交付，并尝试继续排空乱序缓存
            output.Add(payload.ToArray());
            flow.NextSeq = unchecked(flow.NextSeq + (uint)payload.Length);
            while (flow.Pending.Count > 0)
            {
                KeyValuePair<uint, byte[]> first;
                using (var en = flow.Pending.GetEnumerator()) { if (!en.MoveNext()) break; first = en.Current; }
                int d = unchecked((int)(first.Key - flow.NextSeq));
                if (d > 0) break;
                flow.Pending.Remove(first.Key);
                int skip = -d;
                if (skip >= first.Value.Length) continue;
                var piece = skip == 0 ? first.Value : first.Value.AsSpan(skip).ToArray();
                output.Add(piece);
                flow.NextSeq = unchecked(flow.NextSeq + (uint)piece.Length);
            }
            return output;
        }

        private void HandleUdp(byte[] data, int l4, int ipEnd, uint srcIp, uint dstIp, DateTimeOffset ts)
        {
            if (l4 + 8 > ipEnd) return;
            int udpLen = (data[l4 + 4] << 8) | data[l4 + 5];
            if (udpLen < 8) return;
            int end = Math.Min(l4 + udpLen, ipEnd);
            int payloadLen = end - l4 - 8;
            if (payloadLen <= 0) return;
            ushort sp = (ushort)((data[l4] << 8) | data[l4 + 1]);
            ushort dp = (ushort)((data[l4 + 2] << 8) | data[l4 + 3]);

            UdpDatagramCount++;
            var payload = data.AsSpan(l4 + 8, payloadLen).ToArray();
            var dg = new SilverUdpDatagram
            {
                SrcPort = sp,
                DstPort = dp,
                Payload = payload,
                Timestamp = ts,
                FromClient = ResolveFromClient(srcIp, dstIp, sp, dp),
            };
            UdpDatagram?.Invoke(dg);

            // 只对“游戏进程自己的 UDP 流”尝试定位解密（浏览器 QUIC/DNS 等杂包不触发内存扫描）
            if (_staticKeys == null && IsGameUdpFlow(srcIp, dstIp, sp, dp, payload))
                TryDecodeGameUdp(dg);
        }

        /// <summary>
        /// 解密一条游戏 UDP 数据报（定位 20002 / 心跳 ping-pong）。
        /// 密钥取法：SilverUdpKeySource 快路径（已解析对/地址缓存，毫秒级）；
        /// 拿不到就先放行这包并在后台触发一次全内存扫描（不阻塞 SharpPcap 回调），命中后后续包即可解密。
        /// </summary>
        private void TryDecodeGameUdp(SilverUdpDatagram dg)
        {
            var payload = dg.Payload;
            // 实测游戏 UDP 帧 53~76B；放宽到 256B 以容纳未来更长的定位包（多字段时 proto 会略变长）
            if (!IsSilverUdpShape(payload))
                return;
            try
            {
                SilverUdpKeySource ks;
                lock (_udpKeyLock)
                {
                    if (_udpKeySource == null)
                    {
                        _udpKeySource = new SilverUdpKeySource();
                        _udpKeySource.Notice += n => Notice?.Invoke(n);
                    }
                    ks = _udpKeySource;
                }

                var pair = ks.TryQuick(payload, dg.FromClient);
                if (pair == null)
                {
                    ks.RequestScan(payload, dg.FromClient);
                    return;
                }
                if (!SilverUdpCipher.TryDecode(payload, pair.KeyFor(dg.FromClient), out var pkt)) return;

                Interlocked.Increment(ref _udpDecryptedFrames);
                if (pkt.Kind == SilverUdpPacketKind.Data && pkt.Location != null)
                {
                    Interlocked.Increment(ref _locationsDecoded);
                    LocationReceived?.Invoke(pkt.Location);
                }
            }
            catch { /* UDP 解密失败不能影响抓包回调线程 */ }
        }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

        /// <summary>判断一条 UDP 数据报是否属于游戏进程（按存活 PID 取本地 UDP 端口表，2 秒刷新一次）。</summary>
        private bool IsGameUdpFlow(uint srcIp, uint dstIp, ushort sport, ushort dport, ReadOnlySpan<byte> payload)
        {
            var now = DateTime.UtcNow;
            if ((now - _gameUdpPortsRefreshedAt).TotalSeconds >= 2) RefreshGameUdpPorts();

            bool srcLocal = _localIps.Contains(srcIp);
            bool dstLocal = _localIps.Contains(dstIp);
            if (srcLocal == dstLocal) return false; // 回环/两端都不在本地：不是游戏网关流
            ushort localPort = srcLocal ? sport : dport;
            ushort remotePort = srcLocal ? dport : sport;
            if (remotePort == 80 || remotePort == 443 || remotePort == 8080 || remotePort == 8443) return false;
            if (_gameUdpLocalPorts.Count > 0)
            {
                if (!_gameUdpLocalPorts.Contains(localPort)) return false;
                _seenGameUdpRemotePorts.Add(remotePort); // 记住动态对端端口，游戏重启瞬间端口表未刷新时用于兜底
                return true;
            }
            // 游戏刚重启/端口表尚未刷新：不再写死旧端口 30005，按白银 UDP 帧外形 + 游戏端口池/历史端口兜底放行。
            // 真伪由 TryDecodeGameUdp 内的 connId、密钥与 GCM tag 校验决定；TryQuick 会在这里重新 Attach 新进程。
            return _gameUdpPid > 0 && IsSilverUdpShape(payload)
                   && (IsKnownGameUdpRemotePort(remotePort) || _seenGameUdpRemotePorts.Contains(remotePort));
        }

        internal static bool IsSilverUdpShape(ReadOnlySpan<byte> payload)
            => payload.Length >= SilverUdpCipher.MinFrameSize && payload.Length <= 256 && payload[0] == 0x01;

        internal static bool IsKnownGameUdpRemotePort(ushort remotePort)
            => remotePort is >= 30000 and <= 30100 || KnownGameServerPorts.Contains(remotePort);

        /// <summary>解析当前存活的白银之城 PID：优先用密钥源已绑定的存活 PID，失效时按进程名取启动时间最新的实例。</summary>
        private int ResolveGamePid()
        {
            int pid = _keySource?.AttachedPid ?? 0;
            if (pid > 0) return pid;
            try
            {
                Process[] list = Process.GetProcessesByName(SilverNetKeySource.DefaultProcessName);
                Process? newest = null;
                DateTime newestStart = DateTime.MinValue;
                foreach (var p in list)
                {
                    try
                    {
                        if (!p.HasExited && p.StartTime > newestStart)
                        {
                            newest?.Dispose();
                            newestStart = p.StartTime;
                            newest = p;
                            continue;
                        }
                    }
                    catch { /* 进程可能在枚举期间退出，忽略 */ }
                    p.Dispose();
                }
                int id = newest?.Id ?? 0;
                newest?.Dispose();
                return id;
            }
            catch { return 0; }
        }

        /// <summary>用 GetExtendedUdpTable(UDP_TABLE_OWNER_PID) 取游戏进程当前占用的本地 UDP 端口。</summary>
        private void RefreshGameUdpPorts()
        {
            _gameUdpPortsRefreshedAt = DateTime.UtcNow;
            _gameUdpLocalPorts.Clear();
            _gameUdpPid = ResolveGamePid();
            int pid = _gameUdpPid;
            if (pid <= 0) return;

            const int AF_INET = 2;
            const int UDP_TABLE_OWNER_PID = 1;
            int size = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
            if (size <= 0) return;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedUdpTable(buf, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0) != 0) return;
                int n = Marshal.ReadInt32(buf, 0);
                long rows = buf.ToInt64() + 4;
                for (int i = 0; i < n; i++)
                {
                    // MIB_UDPROW_OWNER_PID（12 字节）: localAddr(0) localPort(4) owningPid(8)
                    IntPtr row = new IntPtr(rows + i * 12);
                    uint owningPid = (uint)Marshal.ReadInt32(row, 8);
                    if (owningPid != (uint)pid) continue;
                    uint rawPort = (uint)Marshal.ReadInt32(row, 4);
                    ushort lp = (ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                    if (lp > 0) _gameUdpLocalPorts.Add(lp);
                }
            }
            catch { /* 过滤失败不能影响抓包：回退到兜底端口 */ }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ------------------------------------------------------------------ 游戏流过滤

        /// <summary>判断一条 TCP 段是否属于游戏进程的连接（只读查询，不发送/修改任何流量）。</summary>
        private bool IsGameTcpFlow(uint srcIp, uint dstIp, ushort sport, ushort dport)
        {
            if (_staticKeys != null) return true; // 回放/单测构造：输入本来就是游戏流，不做过滤

            var now = DateTime.UtcNow;
            if ((now - _gamePortsRefreshedAt).TotalSeconds >= 2) RefreshGameTcpPorts();

            bool srcLocal = _localIps.Contains(srcIp);
            bool dstLocal = _localIps.Contains(dstIp);
            if (srcLocal && dstLocal) return false; // 本机回环/自连（游戏内部 IPC 如 127.0.0.1:7613↔7614）不属于网关协议流
            ushort localPort = srcLocal ? sport : dport;
            ushort remotePort = srcLocal ? dport : sport;
            // 平台登录/支付等 Web 连接（443/80）不是游戏业务帧协议，排除
            if (remotePort == 80 || remotePort == 443 || remotePort == 8080 || remotePort == 8443) return false;

            if (_gameTcpLocalPorts.Count > 0) return _gameTcpLocalPorts.Contains(localPort);
            // PID 查询不可用（未提到权/游戏刚启动）时兜底：按已观测到的游戏网关端口放行
            return KnownGameServerPorts.Contains(remotePort);
        }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int dwOutBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

        /// <summary>用 GetExtendedTcpTable(TCP_TABLE_OWNER_PID_CONNECTIONS) 取游戏进程当前占用的本地 TCP 端口。</summary>
        private void RefreshGameTcpPorts()
        {
            _gamePortsRefreshedAt = DateTime.UtcNow;
            _gameTcpLocalPorts.Clear();
            int pid = ResolveGamePid();
            if (pid <= 0) return;

            const int AF_INET = 2;
            const int TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
            if (size <= 0) return;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                // 返回 0 = NO_ERROR；缓冲区不够会返回 ERROR_INSUFFICIENT_BUFFER，这里直接放弃本轮（下轮再试）
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0) != 0) return;
                int n = Marshal.ReadInt32(buf, 0);
                long rows = buf.ToInt64() + 4;
                for (int i = 0; i < n; i++)
                {
                    // MIB_TCPROW_OWNER_PID（24 字节）: state(0) localAddr(4) localPort(8) remoteAddr(12) remotePort(16) owningPid(20)
                    IntPtr row = new IntPtr(rows + i * 24);
                    uint owningPid = (uint)Marshal.ReadInt32(row, 20);
                    if (owningPid != (uint)pid) continue;
                    uint rawPort = (uint)Marshal.ReadInt32(row, 8);
                    ushort lp = (ushort)IPAddress.NetworkToHostOrder((short)(rawPort & 0xFFFF));
                    if (lp > 0) _gameTcpLocalPorts.Add(lp);
                }
            }
            catch { /* 过滤失败不能影响抓包：回退到兜底端口表 */ }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ------------------------------------------------------------------ 会话

        private bool ResolveFromClient(uint srcIp, uint dstIp, ushort sport, ushort dport)
        {
            bool srcLocal = _localIps.Contains(srcIp);
            bool dstLocal = _localIps.Contains(dstIp);
            if (srcLocal != dstLocal) return srcLocal; // 正常实时抓包：一端是本机网卡地址
            // 两端都不在本地地址表（离线回放抓包，或网卡未列出该地址）：退回端口启发式
            // 实测客户端端口 2038，服务端端口 30045/30059，后者明显更大
            return sport < dport;
        }

        private void EnsureSession()
        {
            if (_staticKeys != null)
            {
                if (_session == null)
                {
                    _session = CreateSession(_staticKeys);
                    _sessionS2c = _staticKeys.S2cKey;
                    _sessionC2s = _staticKeys.C2sKey;
                }
                return;
            }
            if (_keySource == null) return;

            // 已有会话时也重读一次密钥（1 秒节流）：游戏在长连接中途重新协商密钥后，旧会话只会持续 GCM 失败。
            // 密钥未变时下面的 SequenceEqual 直接复用会话，零副作用。
            var nowUtc = DateTime.UtcNow;
            if (_session != null && (nowUtc - _lastKeyCheckUtc).TotalMilliseconds < KeyRecheckIntervalMs) return;
            _lastKeyCheckUtc = nowUtc;

            // 只走非阻塞快路径：拿不到密钥就触发一次后台扫描并立即返回（本批包丢弃，不卡 SharpPcap 回调）。
            // 扫描完成后的下一批包会在这里拿到密钥并建立解码会话——会话自带滑窗 resync（GCM tag 校验），
            // 所以从帧中间接上流也能对齐到下一个完整帧。
            var keys = _keySource.TryQuick();
            if (keys == null)
            {
                bool wasScanning = _keySource.IsScanning;
                _ = _keySource.ScanInBackground();
                if (!wasScanning && _session != null)
                    Notice?.Invoke("会话密钥地址已失效（游戏重新协商/重连），后台全内存扫描新密钥中，命中后自动重建解码会话");
                return;
            }
            if (_session != null && _sessionS2c != null && _sessionC2s != null
                && _sessionS2c.AsSpan().SequenceEqual(keys.S2cKey) && _sessionC2s.AsSpan().SequenceEqual(keys.C2sKey))
                return; // 密钥未变，复用会话

            // 密钥变了（重连/同连接重协商）：丢弃旧会话与旧流重组缓存，重建解码器
            bool rebuilt = _session != null;
            _session = CreateSession(keys);
            _sessionS2c = keys.S2cKey;
            _sessionC2s = keys.C2sKey;
            _flows.Clear();
            if (rebuilt)
                Notice?.Invoke($"会话密钥已更新@0x{keys.Address:x}（s2c={Convert.ToHexString(keys.S2cKey, 0, 4)}… c2s={Convert.ToHexString(keys.C2sKey, 0, 4)}…），已重建解码会话");
        }

        private SilverNetSession CreateSession(SilverNetKeyState keys)
        {
            var s = new SilverNetSession(keys.S2cKey, keys.C2sKey);
            s.PlaintextDecoded += (_, _, _) => Interlocked.Increment(ref _totalDecryptedFrames);
            s.MessageDecoded += msg =>
            {
                MessageCount++;
                MessageDecoded?.Invoke(msg);
            };
            return s;
        }

        private static ulong FlowKey(uint srcIp, ushort sport, uint dstIp, ushort dport)
        {
            // 仅用于字典分组，不做协议语义
            ulong a = ((ulong)srcIp << 32) | ((ulong)dstIp << 16) | (uint)sport;
            return a ^ ((ulong)dport << 40);
        }

        private static int RawLinkOffset(PacketDotNet.LinkLayers t) => (int)t switch
        {
            1 => 14, 0 => 4, 114 => 4, 101 => 0,
            12 => 0, 113 => 16, 276 => 20, _ => -1
        };

        private static int ParseLinkToIp(byte[] data, int link)
        {
            if (link != 14) return link;
            if (data.Length < 14) return -1;
            int etherType = (data[12] << 8) | data[13];
            int off = 14;
            while (etherType is 0x8100 or 0x88A8 or 0x9100)
            {
                if (data.Length < off + 4) return -1;
                etherType = (data[off + 2] << 8) | data[off + 3];
                off += 4;
            }
            return etherType == 0x0800 ? off : -1;
        }
    }
}