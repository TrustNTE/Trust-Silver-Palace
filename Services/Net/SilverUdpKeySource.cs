using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TrustSP.Services.Position.Silver;

namespace TrustSP.Services.Net
{
    /// <summary>一条已定位的 UDP 通道密钥对（含 connid 与密钥基址）。</summary>
    public sealed class SilverUdpKeyPair
    {
        /// <summary>帧头 connid 8 字节（线上原样，BE 字节序）。</summary>
        public required byte[] ConnId { get; init; }
        /// <summary>服务端→客户端密钥（30005→本地 方向的帧用它解密）。</summary>
        public required byte[] S2cKey { get; init; }
        /// <summary>客户端→服务端密钥（本地→30005 方向的帧用它解密）。</summary>
        public required byte[] C2sKey { get; init; }
        /// <summary>s2c 密钥在游戏进程内的地址（connid 地址 - 0x70），用作下次的直读缓存。</summary>
        public ulong KeyBaseAddr { get; init; }

        public ReadOnlySpan<byte> KeyFor(bool fromClient) => fromClient ? C2sKey : S2cKey;

        public bool SameConnId(ReadOnlySpan<byte> connIdWire) => ConnId.AsSpan().SequenceEqual(connIdWire);
    }

    /// <summary>
    /// 白银之城 UDP 通道（30005，cmd 20002 定位 / 120 心跳）的独立密钥来源（只读内存）。
    ///
    /// 为什么另有密钥：2026-12-20 实测 TCP 会话密钥对 UDP 帧（AES-GCM / ChaCha20 各种 nonce·AAD 组合）全失败，
    /// 且 TCP state+0x40/+0x60 的 UDP 槽为全 0；真正的 UDP 密钥在另一个“UDP 连接对象”里：
    ///   keyBase+0x00 = s2c 密钥(32B)   keyBase+0x20 = c2s 密钥(32B)
    ///   keyBase+0x68 = 1（标志）       keyBase+0x70 = connid（8B，内存里是 u64 LE，即线上 connid 字节倒序）
    /// 实测（定位.pcapng 对应会话）：keyBase=0x2a00e74c0，connid=01ac9a7dcc0a378e，
    /// 用上述两把钥匙解 55/55 帧全部通过 GCM tag 校验（含 44 条 CS_LocationSync）。
    ///
    /// 定位方式与 TCP 的 <see cref="SilverNetKeySource"/> 一致：
    ///   1) 快路径：已解析的会话对 / 上次地址缓存（直接读 keyBase+0x70 校验 connid，毫秒级）；
    ///   2) 慢路径：后台全内存扫描 connid 的 LE 字节序（倒序），命中候选 = 命中地址-0x70，
    ///      按“connid 相等 + 两把钥匙随机性 + 用候选钥匙真解当前这帧 UDP 数据报（GCM tag 通过）”三重校验，
    ///      通过即接受并写地址缓存。GCM 认证保证零误报。
    /// 全程只调用 OpenProcess(PROCESS_VM_READ) + ReadProcessMemory，不写入、不注入。
    /// </summary>
    public sealed class SilverUdpKeySource : IDisposable
    {
        public const string DefaultProcessName = SilverNetKeySource.DefaultProcessName;

        // UDP 连接对象布局（相对 keyBase = s2c 密钥起始地址；2026-12-20 实测 0x2a00e74c0）
        private const int S2cOffset = 0x00;
        private const int C2sOffset = 0x20;
        private const int ConnIdOffset = 0x70;  // connid 紧随两把钥匙之后（中间是计数/标志字段）
        private const int ReadSize = ConnIdOffset + 8;
        private const int ScanChunkSize = 4 * 1024 * 1024;

        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_GUARD = 0x100;
        private const uint PAGE_NOACCESS = 0x01;

        private readonly object _lock = new();
        private readonly object _scanLock = new();
        private IntPtr _handle = IntPtr.Zero;
        private int _pid;
        private ulong _savedKeyBase;
        private Task<SilverUdpKeyPair?>? _scanTask;
        private byte[]? _lastFailedConnId;
        private DateTime _lastFailedUtc = DateTime.MinValue;
        private int _scanning;

        private static string AddrCachePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrustSP", "silver_udp_key_addr.txt");

        public SilverUdpKeyPair? LastPair { get; private set; }
        public string? LastScanDiagnostics { get; private set; }
        public bool IsScanning => Volatile.Read(ref _scanning) != 0;
        public bool IsAttached => _handle != IntPtr.Zero;
        /// <summary>当前已绑定的游戏 PID；进程已退出时返回 0（旧实现直接返回 _pid，游戏重启后会长期给出过期 PID）。</summary>
        public int AttachedPid
        {
            get
            {
                int pid = _pid;
                return pid > 0 && IsProcessAlive(pid) ? pid : 0;
            }
        }
        /// <summary>会话级诊断通知（UDP 密钥定位成功/失败原因等）。</summary>
        public event Action<string>? Notice;

        public SilverUdpKeySource()
        {
            try
            {
                if (File.Exists(AddrCachePath))
                {
                    string s = File.ReadAllText(AddrCachePath).Trim();
                    if (ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out ulong a) && a >= 0x10000)
                        _savedKeyBase = a;
                }
            }
            catch { /* 缓存损坏不影响功能，忽略后走全量扫描 */ }
        }

        private void RememberAddress(ulong keyBase)
        {
            if (keyBase == 0 || keyBase == _savedKeyBase) return;
            _savedKeyBase = keyBase;
            try
            {
                string? dir = Path.GetDirectoryName(AddrCachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(AddrCachePath, keyBase.ToString("x"));
            }
            catch { /* 写缓存失败只影响下次启动速度 */ }
        }

        /// <summary>
        /// 快路径（抓包回调线程用，毫秒级）：已解析的会话对 → 地址缓存直读；都没有返回 null（此时请调用 <see cref="RequestScan"/>）。
        /// 所有返回的密钥对都先用 <paramref name="datagram"/> 做过真实解密校验。
        /// </summary>
        public SilverUdpKeyPair? TryQuick(byte[] datagram, bool fromClient)
        {
            if (datagram.Length < SilverUdpCipher.MinFrameSize) return null;
            lock (_lock)
            {
                if (!EnsureAttached()) return null;
                var connId = datagram.AsSpan(0, SilverUdpCipher.ConnIdSize);
                var last = LastPair;
                if (last != null && last.SameConnId(connId)) return last;
                if (_savedKeyBase != 0)
                {
                    if (TryReadAtLocked(_savedKeyBase, connId, datagram, out var p)) return p;
                    _savedKeyBase = 0; // 缓存地址失效（游戏重开/对象重建）；交给后台扫描重新定位
                }
                return null;
            }
        }

        /// <summary>
        /// 后台触发一次全内存扫描（已有扫描在跑则复用；同一 connid 刚失败过则退避 3 秒）。
        /// 不阻塞抓包回调：扫描期间到达的包直接丢弃，定位成功后后续包即可解密。
        /// </summary>
        public void RequestScan(byte[] datagram, bool fromClient)
        {
            if (datagram.Length < SilverUdpCipher.MinFrameSize) return;
            var connId = datagram.AsSpan(0, SilverUdpCipher.ConnIdSize).ToArray();
            var payloadCopy = datagram.ToArray();
            lock (_scanLock)
            {
                if (_scanTask != null && !_scanTask.IsCompleted) return;
                if (_lastFailedConnId != null && _lastFailedConnId.AsSpan().SequenceEqual(connId)
                    && (DateTime.UtcNow - _lastFailedUtc).TotalSeconds < 3) return;
                _scanTask = Task.Run(() => Scan(payloadCopy));
            }
        }

        /// <summary>已知 keyBase 时直接校验读取（诊断/工具用）。</summary>
        public bool TryReadAt(ulong keyBase, ReadOnlySpan<byte> connIdWire, byte[] datagram, out SilverUdpKeyPair pair)
        {
            lock (_lock)
            {
                if (!EnsureAttached()) { pair = null!; return false; }
                return TryReadAtLocked(keyBase, connIdWire, datagram, out pair);
            }
        }

        private bool TryReadAtLocked(ulong keyBase, ReadOnlySpan<byte> connIdWire, byte[] datagram, out SilverUdpKeyPair pair)
        {
            pair = null!;
            if (keyBase < 0x10000) return false;
            var buf = new byte[ReadSize];
            if (!ReadMemory(keyBase, buf, buf.Length)) return false;

            // 校验1：connid 相等（内存里是 u64 LE = 线上 8 字节倒序）
            for (int i = 0; i < 8; i++)
                if (buf[ConnIdOffset + i] != connIdWire[7 - i]) return false;

            var s2c = buf.AsSpan(S2cOffset, 32).ToArray();
            var c2s = buf.AsSpan(C2sOffset, 32).ToArray();
            // 校验2：两把钥匙都像随机 32B 且不相同（排除同布局的其它对象）
            if (!LooksLikeRandomKey(s2c) || !LooksLikeRandomKey(c2s)) return false;
            if (s2c.AsSpan().SequenceEqual(c2s)) return false;
            // 校验3（决定性）：拿候选钥匙真解当前抓到的这帧 UDP 数据报，GCM tag 通过才算数。
            // 两个方向都试一次：方向判定异常时也不至于误拒（反正 tag 不会误通过）。
            bool ok = SilverUdpCipher.TryDecrypt(datagram, c2s, out _) || SilverUdpCipher.TryDecrypt(datagram, s2c, out _);
            if (!ok) return false;

            pair = new SilverUdpKeyPair { ConnId = connIdWire.ToArray(), S2cKey = s2c, C2sKey = c2s, KeyBaseAddr = keyBase };
            LastPair = pair;
            RememberAddress(keyBase);
            return true;
        }

        private SilverUdpKeyPair? Scan(byte[] datagram)
        {
            Interlocked.Exchange(ref _scanning, 1);
            var sw = Stopwatch.StartNew();
            var connIdWire = datagram.AsSpan(0, SilverUdpCipher.ConnIdSize);
            // 内存里 connid 以 u64 LE 存放 → 扫描字节 = 线上 8 字节倒序
            var pattern = new byte[8];
            for (int i = 0; i < 8; i++) pattern[i] = connIdWire[7 - i];

            SilverUdpKeyPair? found = null;
            ulong scanned = 0;
            int hits = 0;
            try
            {
                // 注意：扫描全程不能持有 _lock——抓包回调线程的 TryQuick 也要拿这把锁，持锁扫描会把回调卡死 20~60 秒。
                // 这里只在开始时取一次进程句柄快照（后续候选校验走 TryReadAt 的短锁）。
                IntPtr handle;
                lock (_lock)
                {
                    if (!EnsureAttached()) return Fail(connIdWire, "未 Attach 游戏进程（需以管理员身份运行 TrustSP）");
                    handle = _handle;
                }
                const ulong maxAddress = 0x7FFF_FFFF_FFFF;
                ulong cursor = 0;
                var mbi = default(MEMORY_BASIC_INFORMATION);
                int mbiSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
                var chunk = new byte[ScanChunkSize];
                while (cursor < maxAddress)
                {
                    nuint ret = VirtualQueryEx(handle, (IntPtr)(long)cursor, out mbi, (nuint)mbiSize);
                    if (ret == 0) break;
                    ulong regionBase = (ulong)mbi.BaseAddress.ToInt64();
                    ulong regionSize = (ulong)mbi.RegionSize;
                    if (regionSize == 0) break;
                    ulong regionEnd = Math.Min(regionBase + regionSize, maxAddress);

                    // 只扫私有可写堆（UDP 连接对象在堆上），跳过映射区/镜像区可少读数 GB
                    bool readable = mbi.State == MEM_COMMIT && mbi.Type == 0x20000
                                    && (mbi.Protect & PAGE_GUARD) == 0 && (mbi.Protect & PAGE_NOACCESS) == 0
                                    && (mbi.Protect & 0xFF) != 0;
                    if (readable && regionSize <= 4UL * 1024 * 1024 * 1024)
                    {
                        ulong pos = regionBase;
                        int carry = 0;
                        while (pos < regionEnd)
                        {
                            int want = (int)Math.Min((ulong)(ScanChunkSize - carry), regionEnd - pos);
                            if (want <= 0) break;
                            if (!ReadMemory(handle, pos, chunk, want, carry))
                            {
                                pos += Math.Min((ulong)want, 0x10000UL);
                                carry = 0;
                                continue;
                            }
                            int total = carry + want;
                            scanned += (ulong)want;
                            int from = 0;
                            while (true)
                            {
                                int idx = chunk.AsSpan(from, total - from).IndexOf(pattern);
                                if (idx < 0) break;
                                int abs = from + idx;
                                ulong hitAddr = pos - (ulong)carry + (ulong)abs;
                                hits++;
                                if (hitAddr >= ConnIdOffset)
                                {
                                    ulong keyBase = hitAddr - (ulong)ConnIdOffset;
                                    if (TryReadAt(keyBase, connIdWire, datagram, out var p))
                                    {
                                        found = p;
                                        break;
                                    }
                                }
                                from = abs + 1;
                            }
                            if (found != null) break;
                            // 尾部留 7 字节重叠，防止 connid 跨块边界被漏掉
                            const int overlap = 7;
                            if (total > overlap)
                            {
                                Buffer.BlockCopy(chunk, total - overlap, chunk, 0, overlap);
                                pos += (ulong)want;
                                carry = overlap;
                            }
                            else
                            {
                                pos += (ulong)want;
                                carry = total;
                            }
                        }
                    }
                    if (found != null) break;
                    ulong next = regionBase + regionSize;
                    if (next <= cursor) break;
                    cursor = next;
                }
            }
            catch (Exception ex)
            {
                LastScanDiagnostics = $"ex={ex.Message}";
            }
            finally
            {
                Interlocked.Exchange(ref _scanning, 0);
                sw.Stop();
            }

            if (found != null)
            {
                LastScanDiagnostics = $"scanned={scanned >> 20}MB hits={hits} accepted=0x{found.KeyBaseAddr:x} elapsed={sw.Elapsed.TotalSeconds:F1}s";
                Notice?.Invoke($"UDP 密钥已定位：keyBase=0x{found.KeyBaseAddr:x} connid={Convert.ToHexString(found.ConnId).ToLowerInvariant()}（扫描 {(scanned >> 20)}MB/{sw.Elapsed.TotalSeconds:F1}s）");
                return found;
            }
            return Fail(connIdWire, $"scanned={scanned >> 20}MB hits={hits} elapsed={sw.Elapsed.TotalSeconds:F1}s");
        }

        private SilverUdpKeyPair? Fail(ReadOnlySpan<byte> connIdWire, string diag)
        {
            LastScanDiagnostics = diag;
            _lastFailedConnId = connIdWire.ToArray();
            _lastFailedUtc = DateTime.UtcNow;
            Notice?.Invoke($"UDP 密钥扫描未命中：connid={Convert.ToHexString(connIdWire).ToLowerInvariant()}（{diag}）");
            return null;
        }

        private static bool LooksLikeRandomKey(ReadOnlySpan<byte> key)
        {
            if (key.Length != 32) return false;
            Span<bool> seen = stackalloc bool[256];
            int distinct = 0, zeros = 0;
            foreach (byte b in key)
            {
                if (!seen[b]) { seen[b] = true; distinct++; }
                if (b == 0) zeros++;
            }
            // 仅做廉价排除（全零/大量重复/文本块）；不再限制可打印字节数：随机 32B 密钥出现 18 个可打印字节属正常波动，
            // 过严会把真密钥挡在 GCM 校验前（2026-12-22 实测合法 c2s key 正好 18 个可打印字节）。真伪由后面的 GCM tag 决定性判定。
            return distinct >= 20 && zeros <= 8;
        }

        private bool EnsureAttached()
        {
            if (_handle != IntPtr.Zero)
            {
                if (IsProcessAlive()) return true;
                ReleaseHandle();
            }
            using Process? p = FindGameProcess();
            if (p == null) return false;
            IntPtr h = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, p.Id);
            if (h == IntPtr.Zero) return false;
            _handle = h;
            _pid = p.Id;
            LastPair = null;
            return true;
        }

        private bool IsProcessAlive() => IsProcessAlive(_pid);

        private static bool IsProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using var p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch { return false; }
        }

        private static Process? FindGameProcess()
        {
            Process[] list = Process.GetProcessesByName(DefaultProcessName);
            Process? newest = null;
            DateTime newestStart = DateTime.MinValue;
            foreach (var p in list)
            {
                try
                {
                    // 游戏闪退后可能残留正在退出的旧进程，同时新进程已启动：优先绑定启动时间最新的存活实例。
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
            return newest;
        }

        private void ReleaseHandle()
        {
            if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; }
            _pid = 0;
        }

        public void Dispose() => ReleaseHandle();

        private bool ReadMemory(ulong addr, byte[] buffer, int size, int offset = 0) => ReadMemory(_handle, addr, buffer, size, offset);

        private static bool ReadMemory(IntPtr handle, ulong addr, byte[] buffer, int size, int offset = 0)
        {
            if (handle == IntPtr.Zero || size <= 0) return false;
            unsafe
            {
                fixed (byte* p = buffer)
                {
                    return ReadProcessMemory(handle, (IntPtr)(long)addr, (IntPtr)(p + offset), (nuint)size, out nuint read)
                           && read == (nuint)size;
                }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, IntPtr buffer, nuint size, out nuint bytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nuint VirtualQueryEx(IntPtr hProcess, IntPtr address, out MEMORY_BASIC_INFORMATION mbi, nuint length);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public uint __alignment1;
            public nuint RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public uint __alignment2;
        }
    }
}