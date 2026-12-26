using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TrustSP.Services.Net
{
    /// <summary>游戏进程中的一条白银之城会话密钥状态（只读快照）。</summary>
    public sealed class SilverNetKeyState
    {
        public ulong Address { get; init; }
        public required byte[] S2cKey { get; init; }
        public required byte[] C2sKey { get; init; }
        /// <summary>state+0x40：UDP 密钥槽 A（实测登录会话里为全 0，说明 UDP 密钥可能另行安装，尚未确认）。</summary>
        public byte[] UdpKeyA { get; init; } = new byte[SilverNetCipher.KeySize];
        /// <summary>state+0x60：UDP 密钥槽 B。</summary>
        public byte[] UdpKeyB { get; init; } = new byte[SilverNetCipher.KeySize];

        public bool HasUdpKey => !IsAllZero(UdpKeyA) || !IsAllZero(UdpKeyB);

        public bool SameKeys(SilverNetKeyState other) =>
            S2cKey.AsSpan().SequenceEqual(other.S2cKey) && C2sKey.AsSpan().SequenceEqual(other.C2sKey);

        internal static bool IsAllZero(ReadOnlySpan<byte> s)
        {
            foreach (byte b in s) if (b != 0) return false;
            return true;
        }
    }

    /// <summary>
    /// 从《白银之城》客户端进程内存（只读）获取会话密钥。
    /// 为什么需要读内存：TCP 会话密钥是 X25519 临时协商 + HKDF 派生后仅存于进程内，
    /// 离线抓包无法重算（连接结束即销毁），所以实时解密必须读取运行中进程的状态结构。
    ///
    /// 状态结构布局（实测 0x25f2334c0，跟随 worker+0x148 指针）：
    ///   +0x00 K_s2c(32B)  +0x20 K_c2s(32B)  +0x40/+0x60 UDP 槽
    ///   +0x80 发送计数(8B) +0x90 接收计数(8B) +0xb8=1
    ///   +0xd0 字符串长度(8B) +0xd8 起为 "/Game/LogicRes/DevelopGame/..." ASCII 路径
    /// 定位方式：全内存搜索该路径签名，候选基址 = 命中地址 - 0xd8，再读 +0x00/+0x20 校验熵。
    /// 全程只调用 OpenProcess(PROCESS_VM_READ) + ReadProcessMemory，不写入、不注入。
    /// </summary>
    public sealed class SilverNetKeySource : IDisposable
    {
        public const string DefaultProcessName = "SilverPalaceClient-Win64-Shipping";

        /// <summary>状态结构内的路径签名（+0xd8 起）。用路径串而非 vtable 指针：不含重定位/ASLR 噪声，扫描命中率高。</summary>
        private static readonly byte[] StateSignature = Encoding.ASCII.GetBytes("/Game/LogicRes/DevelopGame");
        private const int SignatureOffset = 0xD8;
        // 必须覆盖 +0xD8 起的整段路径串（实测 141 字符，D8+141=0x165 处才是结尾 0）：
        // 只读 0x100 时找不到串尾 0，长度自洽校验会把真实状态也全部拒掉（2026-12-19 实测踩坑）。
        // 取 0x300（可容纳最长 552 字符的路径）足够覆盖已见的所有交互物/NPC 路径。
        private const int StateReadSize = 0x300;
        private const int ScanChunkSize = 4 * 1024 * 1024;

        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_GUARD = 0x100;
        private const uint PAGE_NOACCESS = 0x01;

        private IntPtr _handle = IntPtr.Zero;
        private int _pid;
        private ulong _lastAddr;
        // 上次成功定位的状态地址（跨进程重启持久化到本地文件）：
        // 游戏每次重启后状态结构地址大概率不变（已见两次都是 0x25f2334c0），有缓存就能毫秒级取到密钥，
        // 免去每次启动都全内存扫描（读 12GB 工作集需 1~3 分钟）；缓存过期时 TryReadState 的签名/长度/熵校验会拒掉并回退扫描。
        private ulong _savedAddr;
        private static string AddrCachePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrustSP", "silver_key_addr.txt");
        // 快路径（TryQuick，抓包线程每包都会调）与全量扫描（Refresh，~60s）分开加锁：
        // 扫描不能持有 _stateLock，否则抓包线程的 TryQuick 会被扫描阻塞 60s，直接卡住 SharpPcap 回调。
        private readonly object _stateLock = new();
        private readonly object _scanLock = new();
        private Task<SilverNetKeyState?>? _backgroundScan;
        private int _scanning;

        public SilverNetKeySource()
        {
            try
            {
                if (File.Exists(AddrCachePath))
                {
                    string s = File.ReadAllText(AddrCachePath).Trim();
                    if (ulong.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out ulong a) && a >= 0x10000)
                        _savedAddr = a;
                }
            }
            catch { /* 缓存损坏不影响功能，忽略后走全量扫描 */ }
        }

        public string ProcessName { get; set; } = DefaultProcessName;
        public SilverNetKeyState? LastState { get; private set; }
        /// <summary>上次全量扫描的诊断信息（命中数/被拒原因），供排障显示。</summary>
        public string? LastScanDiagnostics { get; private set; }
        /// <summary>过了“路径签名+长度自洽”却没通过熵/布局/计数校验的候选详情（最多 64 条）。用于判断真状态是否被某条校验误拒。</summary>
        public System.Collections.Generic.List<string> LastCandidateDetails { get; } = new();
        public bool IsAttached => _handle != IntPtr.Zero;
        /// <summary>当前已绑定的游戏 PID；进程已退出时返回 0，避免抓包端口过滤继续用过期 PID 查表。</summary>
        public int AttachedPid
        {
            get
            {
                int pid = _pid;
                return pid > 0 && IsProcessAlive(pid) ? pid : 0;
            }
        }
        /// <summary>是否正在跑全内存扫描（诊断显示“扫描中”用）。</summary>
        public bool IsScanning => Volatile.Read(ref _scanning) != 0;
        /// <summary>本轮扫描开始时间（UTC），与 IsScanning 配合算已耗时。</summary>
        public DateTimeOffset? ScanStartedAtUtc { get; private set; }
        /// <summary>上次扫描耗时（毫秒）。</summary>
        public int LastScanElapsedMs { get; private set; }
        /// <summary>无法绑定游戏进程的原因（找不到进程 / OpenProcess 被拒），绑定成功时为 null。之前只显示“未取得”，排障分不清是没权限还是没扫完。</summary>
        public string? LastAttachError { get; private set; }

        private void RememberAddress(ulong addr)
        {
            if (addr == 0 || addr == _savedAddr) return;
            _savedAddr = addr;
            try
            {
                string? dir = Path.GetDirectoryName(AddrCachePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(AddrCachePath, addr.ToString("x"));
            }
            catch { /* 写缓存失败只影响下次启动速度，不影响本次 */ }
        }

        /// <summary>
        /// 取当前密钥：优先读上次地址（快，毫秒级）；读不到再看进程是否已换（重启）并全量扫描。
        /// 这是阻塞版本（--keys 校验/工具用）；抓包热路径请用 <see cref="TryQuick"/> + <see cref="ScanInBackground"/>。
        /// </summary>
        public SilverNetKeyState? Refresh(bool allowScan = true)
        {
            var quick = TryQuick();
            if (quick != null) return quick;
            if (!allowScan) return null;
            lock (_scanLock)
            {
                quick = TryQuick();
                if (quick != null) return quick;
                Interlocked.Exchange(ref _scanning, 1);
                ScanStartedAtUtc = DateTimeOffset.UtcNow;
                var sw = Stopwatch.StartNew();
                try
                {
                    return ScanAndRecord() ? LastState : null;
                }
                finally
                {
                    sw.Stop();
                    LastScanElapsedMs = (int)sw.ElapsedMilliseconds;
                    ScanStartedAtUtc = null;
                    Interlocked.Exchange(ref _scanning, 0);
                }
            }
        }

        /// <summary>非阻塞快路径：只读已缓存的状态地址（毫秒级），读不到返回 null，绝不触发全量扫描。</summary>
        public SilverNetKeyState? TryQuick()
        {
            lock (_stateLock)
            {
                if (!EnsureAttached()) return null;
                if (_lastAddr == 0) return null;
                if (TryReadState(_lastAddr, out var quick, pathOptional: true))
                {
                    LastState = quick;
                    return quick;
                }
                _lastAddr = 0; // 地址失效（游戏重连/释放）；交给后台扫描重新定位
                return null;
            }
        }

        /// <summary>
        /// 后台触发一次全量扫描（已有扫描在跑则复用同一任务，不重复扫）。
        /// 为什么必须异步：全内存扫描实测约 60 秒，如果在 SharpPcap 回调线程里同步扫，
        /// 抓包回调会停摆 60 秒、内核缓冲溢出丢包；这里丢给线程池后抓包线程立刻返回继续收包。
        /// </summary>
        public Task<SilverNetKeyState?> ScanInBackground()
        {
            lock (_scanLock)
            {
                if (_backgroundScan == null || _backgroundScan.IsCompleted)
                    _backgroundScan = Task.Run(() => Refresh(allowScan: true));
                return _backgroundScan;
            }
        }

        private bool ScanAndRecord()
        {
            if (!TryScanProcess(out var found, out ulong hitAddr)) return false;
            lock (_stateLock)
            {
                _lastAddr = hitAddr;
                LastState = found;
            }
            RememberAddress(hitAddr);
            return true;
        }

        /// <summary>直接按地址读一次（已知地址时的最小开销路径）。</summary>
        public bool TryReadAt(ulong stateAddr, out SilverNetKeyState state)
        {
            lock (_stateLock)
            {
                state = null!;
                if (!EnsureAttached()) return false;
                if (TryReadState(stateAddr, out var s, pathOptional: true))
                {
                    _lastAddr = stateAddr;
                    LastState = s;
                    state = s;
                    RememberAddress(stateAddr);
                    return true;
                }
                return false;
            }
        }

        private bool EnsureAttached()
        {
            if (_handle != IntPtr.Zero)
            {
                if (IsProcessAlive()) return true;
                ReleaseHandle();
            }
            using Process? p = FindGameProcess();
            if (p == null)
            {
                LastAttachError = $"未找到游戏进程 {ProcessName}";
                return false;
            }
            IntPtr h = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, p.Id);
            if (h == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                // err=5 即 ERROR_ACCESS_DENIED：游戏进程受保护/提权了，TrustSP 必须以管理员身份运行才能读内存
                LastAttachError = $"OpenProcess 被拒(err={err}{(err == 5 ? "，需以管理员身份运行 TrustSP" : "")})";
                return false;
            }
            _handle = h;
            _pid = p.Id;
            LastAttachError = null;
            _lastAddr = _savedAddr; // 新进程：先试上次成功定位过的地址（校验不过会自动作废并转全量扫描）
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

        private Process? FindGameProcess()
        {
            Process[] list = Process.GetProcessesByName(ProcessName);
            Process? newest = null;
            DateTime newestStart = DateTime.MinValue;
            foreach (var p in list)
            {
                try
                {
                    // 闪退残留的旧进程可能还没完全退出：绑定启动时间最新的存活实例，避免反复 Attach 到旧句柄。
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

        public void ReleaseHandle()
        {
            if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; }
            _pid = 0;
        }

        public void Dispose() => ReleaseHandle();

        // ------------------------------------------------------------------ 读单地址

        private bool TryReadState(ulong addr, out SilverNetKeyState state, bool pathOptional = false)
        {
            state = null!;
            if (addr < 0x10000) return false;
            var buf = new byte[StateReadSize];
            if (!ReadMemory(addr, buf, buf.Length)) return false;

            // 2026-12-20 17:20 实测（游戏重开后会话 state 0x25ca404c0）：
            //   +0xD0/+0xD8 不再是 FString 路径，而是随机字节（路径区被复用/结构内容变化），declaredLen≠0 且解码不出路径。
            //   旧逻辑里 pathOptional 只在 declaredLen==0 时跳过路径检查，否则仍要求 +0xD8 等于路径签名，结果把真状态拒掉，
            //   导致 worker vtable 明明命中（2 个）却每次扫描都 0 命中（日志“全内存扫描中”重复 120s 循环）。
            //   修正：pathOptional 时完全跳过路径校验——这条路径的候选来自 worker vtable(+0x148) 强锚点，
            //   后面的密钥熵、B8=1、收发计数三道校验已足够排除误报（同 vtable 的另一个 worker 状态全 0 会被熵校验拒掉）。
            if (!pathOptional)
            {
                // 校验1：路径签名。字符串在二进制/资源里到处都有，它只能把候选缩小，不能单独定案
                if (!buf.AsSpan(SignatureOffset, StateSignature.Length).SequenceEqual(StateSignature)) return false;

                // 校验2：UE FString 长度自洽。+0xD0 是字符数（不含结尾 0），必须等于 +0xD8 起 C 串的实际长度。
                // 这是排除“资源里恰好有同样路径字符串、但前面不是状态结构”的误报最有力的条件。
                ulong declaredLen = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0xD0, 8));
                int nul = Array.IndexOf(buf, (byte)0, SignatureOffset, buf.Length - SignatureOffset);
                if (nul < 0) return false;
                if (declaredLen != (ulong)(nul - SignatureOffset)) return false;
            }

            var s2c = buf.AsSpan(0, 32).ToArray();
            var c2s = buf.AsSpan(32, 32).ToArray();
            // 校验3：密钥熵。真实 AES-256 密钥近似均匀随机（去重字节数 ~28-32、可打印字符占比 ~38%）；
            // ASCII 碎片/指针数组的可打印占比高、去重数低，会被这一条筛掉。
            if (!LooksLikeRandomKey(s2c) || !LooksLikeRandomKey(c2s)) return false;
            if (s2c.AsSpan().SequenceEqual(c2s)) return false;

            // 校验4：状态结构软特征。同一对象类里 +0xD0 都是 FString 路径（扫描实测 7850 个候选），
            // 只有真正的会话状态才同时满足：+0xB8=1、+0x80 发送计数/+0x90 接收计数为合理的会话级数值。
            // 这两项来自对 0x25f2334c0 实测快照的观察，用来排除“布局相似但 +0 不是密钥”的同类对象。
            bool fresh = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0xB8, 8)) == 1;
            ulong sent = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x80, 8));
            ulong recv = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x90, 8));
            bool countersOk = sent < (1UL << 40) && recv < (1UL << 40) && (sent > 0 || recv > 0);
            if (!fresh || !countersOk) return false;

            state = new SilverNetKeyState
            {
                Address = addr,
                S2cKey = s2c,
                C2sKey = c2s,
                UdpKeyA = buf.AsSpan(0x40, 32).ToArray(),
                UdpKeyB = buf.AsSpan(0x60, 32).ToArray(),
            };
            return true;
        }

        private static bool LooksLikeRandomKey(ReadOnlySpan<byte> key)
        {
            if (key.Length != 32) return false;
            Span<bool> seen = stackalloc bool[256];
            int distinct = 0, printable = 0, zeros = 0;
            foreach (byte b in key)
            {
                if (!seen[b]) { seen[b] = true; distinct++; }
                if (b >= 0x20 && b < 0x7F) printable++;
                if (b == 0) zeros++;
            }
            // 32 个随机字节：去重数期望 ~30（阈值 24 误拒概率 <0.1%），可打印字符期望 ~12 个，零字节期望 0.125 个。
            // 指针数组/ASCII 碎片的典型特征是大量 0x00 和高位 0x7F（可打印占比高）、去重数低，会被三条一起筛掉。
            return distinct >= 24 && printable <= 16 && zeros <= 2;
        }

        
        // ------------------------------------------------------------------ 全内存扫描

        /// <summary>
        /// worker 对象的 vtable 在游戏主模块内的 RVA（2026-12-20 15:40 实测：模块基址 0x140000000 时 worker 对象
        /// 0x2b4408300 的首 qword = 0x14a0103e0 = base + 0xA0103E0；同 vtable 扫出 2 个对象，只有一个是有效会话）。
        /// worker+0x148 存着会话状态指针，在状态路径串被清空后作为第二锚点使用。
        /// </summary>
        private const ulong WorkerVtableRva = 0xA0103E0;

        /// <summary>worker 对象 vtable 的绝对地址（主模块基址 + RVA）；拿不到模块基址返回 0，此时退回纯路径签名扫描。</summary>
        private ulong GetWorkerVtable()
        {
            try
            {
                using var p = Process.GetProcessById(_pid);
                foreach (ProcessModule m in p.Modules)
                {
                    if (m.ModuleName.StartsWith("SilverPalace", StringComparison.OrdinalIgnoreCase))
                        return (ulong)m.BaseAddress.ToInt64() + WorkerVtableRva;
                }
            }
            catch { /* 模块枚举失败不影响路径签名扫描 */ }
            return 0;
        }

        private bool TryReadU64(ulong addr, out ulong v)
        {
            var b = new byte[8];
            if (!ReadMemory(addr, b, 8)) { v = 0; return false; }
            v = BinaryPrimitives.ReadUInt64LittleEndian(b);
            return true;
        }

        private bool TryScanProcess(out SilverNetKeyState state, out ulong foundAddr)
        {
            state = null!;
            foundAddr = 0;
            LastCandidateDetails.Clear();
            if (_handle == IntPtr.Zero) return false;

            const ulong maxAddress = 0x7FFF_FFFF_FFFF;
            ulong cursor = 0;
            int sigHits = 0;
            int vtHits = 0;
            int entropySamples = 0;
            var rejects = new System.Collections.Generic.Dictionary<string, int>();
            var mbi = default(MEMORY_BASIC_INFORMATION);
            int mbiSize = Marshal.SizeOf<MEMORY_BASIC_INFORMATION>();
            var chunk = new byte[ScanChunkSize];
            // 同一趟扫描里同时找两个锚点：
            //   ① 状态结构里的路径签名（旧方法，路径非空时命中）；
            //   ② worker 对象首 qword 的 vtable 指针（worker+0x148 → state，路径被清空时靠它定位）。
            // 两个锚点在同一个窗口里检索，不重复读内存，避免最坏情况下扫两遍 18GB 花 2~5 分钟。
            ulong workerVt = GetWorkerVtable();
            byte[] vtPattern = workerVt != 0 ? BitConverter.GetBytes(workerVt) : Array.Empty<byte>();
            int overlap = Math.Max(StateSignature.Length - 1, vtPattern.Length - 1);

            while (cursor < maxAddress)
            {
                nuint ret = VirtualQueryEx(_handle, (IntPtr)(long)cursor, out mbi, (nuint)mbiSize);
                if (ret == 0) break;
                ulong regionBase = (ulong)mbi.BaseAddress.ToInt64();
                ulong regionSize = (ulong)mbi.RegionSize;
                if (regionSize == 0) break;
                ulong regionEnd = Math.Min(regionBase + regionSize, maxAddress);

                // 只扫私有可写堆：会话状态和 worker 对象都分配在堆上（MEM_PRIVATE=0x20000）；
                // 跳过 exe/dll/pak 的映射区（MEM_IMAGE/MEM_MAPPED），可少读数 GB 文件映射页、明显缩短扫描时间。
                bool readable = mbi.State == MEM_COMMIT && mbi.Type == 0x20000 && (mbi.Protect & PAGE_GUARD) == 0 && (mbi.Protect & PAGE_NOACCESS) == 0
                                && (mbi.Protect & 0xFF) != 0;
                if (readable && regionSize <= 4UL * 1024 * 1024 * 1024)
                {
                    ulong pos = regionBase;
                    int carry = 0;
                    while (pos < regionEnd)
                    {
                        int want = (int)Math.Min((ulong)(ScanChunkSize - carry), regionEnd - pos);
                        if (want <= 0) break;
                        if (!ReadMemory(pos, chunk, want, carry))
                        {
                            // 偶尔会遇到读取失败的页，跳 64KB 继续，不影响整体扫描
                            pos += Math.Min((ulong)want, 0x10000UL);
                            carry = 0;
                            continue;
                        }
                        int total = carry + want;
                        var window = chunk.AsSpan(0, total);
                        int from = 0;
                        while (true)
                        {
                            int idx = window.Slice(from).IndexOf(StateSignature);
                            if (idx < 0) break;
                            int abs = from + idx;
                            ulong hitAddr = pos - (ulong)carry + (ulong)abs;
                            ulong candidate = hitAddr - SignatureOffset;
                            sigHits++;
                            if (TryReadState(candidate, out var s))
                            {
                                state = s;
                                foundAddr = candidate;
                                LastScanDiagnostics = $"sigHits={sigHits} vtHits={vtHits} accepted=0x{candidate:x}";
                                return true;
                            }
                            string why = ClassifyRejection(candidate, out string detail);
                            rejects[why] = rejects.TryGetValue(why, out int rc) ? rc + 1 : 1;
                            // 稀有失败（layout/counters/samekey）最可能是真状态被校验误拒，全量保留；
                            // 熵不过的几乎都是资源串/指针碎片，只留前 8 条采样即可（之前 cap=64 被它们占满，把唯一的 layout 候选挤掉了）
                            if (why == "layout" || why == "counters" || why == "samekey" || why == "accepted?")
                            {
                                if (LastCandidateDetails.Count < 200)
                                    LastCandidateDetails.Add($"0x{candidate:x} why={why} {detail}");
                            }
                            else if (why == "entropy" && entropySamples < 8)
                            {
                                entropySamples++;
                                LastCandidateDetails.Add($"0x{candidate:x} why={why} {detail}");
                            }
                            from = abs + 1;
                        }

                        if (vtPattern.Length > 0)
                        {
                            int vfrom = 0;
                            while (true)
                            {
                                int idx = window.Slice(vfrom).IndexOf(vtPattern);
                                if (idx < 0) break;
                                int abs = vfrom + idx;
                                ulong workerAddr = pos - (ulong)carry + (ulong)abs;
                                vtHits++;
                                // worker+0x148 → 状态指针；按“路径可为空”的松校验读状态（其余校验不变）
                                if (TryReadU64(workerAddr + 0x148, out ulong stAddr) && stAddr >= 0x10000
                                    && TryReadState(stAddr, out var ws, pathOptional: true))
                                {
                                    state = ws;
                                    foundAddr = stAddr;
                                    LastScanDiagnostics = $"sigHits={sigHits} vtHits={vtHits} accepted=0x{stAddr:x}(via worker 0x{workerAddr:x})";
                                    return true;
                                }
                                // 未通过时记录具体被哪道校验拒掉（entropy/layout/counters），避免以后只看到“state invalid”无从判断
                                LastCandidateDetails.Add($"worker 0x{workerAddr:x} vt hit but state invalid 0x{stAddr:x} why={ClassifyWorkerStateRejection(stAddr, out string wd)} {wd}");
                                vfrom = abs + 1;
                            }
                        }

                        // 保留尾部 overlap 字节，防止签名跨块边界被漏掉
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
                ulong next = regionBase + regionSize;
                if (next <= cursor) break;
                cursor = next;
            }
            LastScanDiagnostics = $"sigHits={sigHits} vtHits={vtHits} workerVt=0x{workerVt:x} rejects=[{string.Join(", ", rejects)}]";
            return false;
        }

        /// <summary>诊断用：worker 指针候选（pathOptional 路径）被哪道校验拒掉；不改变校验逻辑本身。</summary>
        private string ClassifyWorkerStateRejection(ulong addr, out string detail)
        {
            detail = "";
            var buf = new byte[StateReadSize];
            if (!ReadMemory(addr, buf, buf.Length)) return "read";
            var s2c = buf.AsSpan(0, 32); var c2s = buf.AsSpan(32, 32);
            ulong b8 = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0xB8, 8));
            ulong sent = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x80, 8));
            ulong recv = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x90, 8));
            detail = $"B8=0x{b8:x} sent=0x{sent:x} recv=0x{recv:x} s2c[{KeyStat(s2c)}] c2s[{KeyStat(c2s)}]";
            if (!LooksLikeRandomKey(s2c) || !LooksLikeRandomKey(c2s)) return "entropy";
            if (s2c.SequenceEqual(c2s)) return "samekey";
            if (b8 != 1) return "layout";
            bool countersOk = sent < (1UL << 40) && recv < (1UL << 40) && (sent > 0 || recv > 0);
            if (!countersOk) return "counters";
            return "accepted?";
        }

        /// <summary>诊断用：说明某个签名候选为什么没通过校验（不改变校验逻辑本身）。</summary>
        private string ClassifyRejection(ulong addr, out string detail)
        {
            detail = "";
            if (addr < 0x10000) return "lowaddr";
            var buf = new byte[StateReadSize];
            if (!ReadMemory(addr, buf, buf.Length)) return "read";
            if (!buf.AsSpan(SignatureOffset, StateSignature.Length).SequenceEqual(StateSignature)) return "sig";
            ulong declared = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0xD0, 8));
            int nul = Array.IndexOf(buf, (byte)0, SignatureOffset, buf.Length - SignatureOffset);
            if (nul < 0 || declared != (ulong)(nul - SignatureOffset)) return "len";
            var s2c = buf.AsSpan(0, 32); var c2s = buf.AsSpan(32, 32);
            ulong b8 = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0xB8, 8));
            ulong sent = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x80, 8));
            ulong recv = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(0x90, 8));
            // 候选详情：让“真状态被哪条校验拒掉”一眼可见（2026-12-20 15:07 出现 sigHits=6935 全拒，需要靠这个定位）
            detail = $"B8=0x{b8:x} sent=0x{sent:x} recv=0x{recv:x} s2c[{KeyStat(s2c)}] c2s[{KeyStat(c2s)}]";
            if (!LooksLikeRandomKey(s2c) || !LooksLikeRandomKey(c2s)) return "entropy";
            if (s2c.SequenceEqual(c2s)) return "samekey";
            if (b8 != 1) return "layout";
            bool countersOk = sent < (1UL << 40) && recv < (1UL << 40) && (sent > 0 || recv > 0);
            if (!countersOk) return "counters";
            return "accepted?";
        }

        private static string KeyStat(ReadOnlySpan<byte> key)
        {
            Span<bool> seen = stackalloc bool[256];
            int distinct = 0, printable = 0, zeros = 0;
            foreach (byte b in key)
            {
                if (!seen[b]) { seen[b] = true; distinct++; }
                if (b >= 0x20 && b < 0x7F) printable++;
                if (b == 0) zeros++;
            }
            return $"distinct={distinct} printable={printable} zeros={zeros} head={Convert.ToHexString(key[..4])}";
        }

        private bool ReadMemory(ulong addr, byte[] buffer, int size, int offset = 0)
        {
            if (_handle == IntPtr.Zero || size <= 0) return false;
            unsafe
            {
                fixed (byte* p = buffer)
                {
                    return ReadProcessMemory(_handle, (IntPtr)(long)addr, (IntPtr)(p + offset), (nuint)size, out nuint read)
                           && read == (nuint)size;
                }
            }
        }

        // ------------------------------------------------------------------ P/Invoke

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