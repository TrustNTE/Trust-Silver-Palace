using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TrustSP.Services.Dps.Silver;
using TrustSP.Services.Gacha.Silver;
using TrustSP.Services.Net;
using TrustSP.Services.Position.Silver;

namespace TrustSP.Tests.DebugTools
{
    /// <summary>
    /// 白银之城协议栈离线回放校验：把 live_cap_battle.txt（时间戳 + 以太网帧 hex）整条链路重放：
    /// 抓包 Hub → TCP 重组 → AES-256-GCM 解密 → CSMsgPkg → SilverDpsEngine / 抽卡解码 / 定位 UDP 帧，
    /// 再逐项对比 Python 侧已验证过的基准值。
    /// 用法：dotnet run --project TrustSP.Tests -- --silver-replay [抓包dump路径]
    /// </summary>
    public static class SilverReplayTool
    {
        // 实测会话密钥（登录连接 state=0x25f2334c0：+0x00=s2c，+0x20=c2s）
        private static readonly byte[] KS2C = Convert.FromHexString("3f994e3d7b4581189e0dbed4671249d7178ea5fec0a76495e934635cedd4aa61");
        private static readonly byte[] KC2S = Convert.FromHexString("cac8125f34f453a4351797ac7bea06a348256768cbe88d38cc98b1be264bb993");

        public static int Run(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            // --silver-live 模式：真实抓包 + 只读内存取密钥的端到端冒烟（需管理员权限 + 游戏在运行 + 角色在移动）
            // 验证：TCP DPS 链路仍在工作 + UDP 定位（独立密钥扫描/缓存直读 → CS_LocationSync）能秒级出坐标。
            if (args.Length > 1 && string.Equals(args[1], "--silver-live", StringComparison.OrdinalIgnoreCase))
            {
                int secs = args.Length > 2 && int.TryParse(args[2], out int secArg) ? secArg : 45;
                using var svc = new SilverNetService();
                int locCount = 0;
                SilverLocationSync? lastLoc = null;
                svc.LocationUpdated += l => { System.Threading.Interlocked.Increment(ref locCount); lastLoc = l; };
                svc.Notice += n => Console.WriteLine($"[notice] {n}");
                svc.Start(null, "tcp or udp");
                Console.WriteLine($"[live] 开始抓包 {secs}s …");
                for (int i = 0; i < secs; i++)
                {
                    System.Threading.Thread.Sleep(1000);
                    if (i % 5 == 4)
                        Console.WriteLine($"[live {i + 1}s] TCP段={svc.Hub.TcpSegmentCount}(游戏流={svc.Hub.GameTcpSegmentCount}) 解密帧={svc.Hub.DecryptedFramesTotal} " +
                                          $"UDP包={svc.Hub.UdpDatagramCount} UDP解帧={svc.Hub.UdpDecryptedFrames} 定位={svc.Hub.LocationsDecoded} locEvt={locCount}");
                }
                var l0 = lastLoc;
                Console.WriteLine(l0 == null
                    ? "[live] 未收到任何 CS_LocationSync（角色是否在活动中？或 UDP 密钥尚未命中，见 notice）"
                    : $"[live] 最后一帧定位: X={l0.X} Y={l0.Y} Z={l0.Z} map={l0.MapId} slot={l0.UsingMemberSlot} move={l0.MoveType} veh={l0.MoveVehicleType} (共{locCount}帧)");
                svc.Stop();
                return locCount > 0 ? 0 : 1;
            }

            // --keys 模式：实测“只读内存取会话密钥”这条路径（需要管理员权限 + 游戏在运行）
            if (args.Length > 1 && string.Equals(args[1], "--keys", StringComparison.OrdinalIgnoreCase))
            {
                using var ks = new SilverNetKeySource();
                bool forceScan = args.Any(a => string.Equals(a, "--scan", StringComparison.OrdinalIgnoreCase));
                if (!forceScan && ks.TryReadAt(0x25f2334c0UL, out var known))
                {
                    Console.WriteLine($"[keys] 已知地址 0x25f2334c0 直读成功: s2c={Convert.ToHexString(known.S2cKey)[..16]}... udp={known.HasUdpKey}");
                }
                else if (!forceScan)
                {
                    Console.WriteLine("[keys] 已知地址 0x25f2334c0 直读失败（可能游戏已重连，地址变化；进程权限不足也会失败）");
                }
                else
                {
                    Console.WriteLine("[keys] --scan：跳过已知地址，强制全内存扫描定位状态结构");
                }
                var st = ks.Refresh();
                if (st == null)
                {
                    Console.WriteLine("[keys] 未找到游戏进程或会话密钥（需管理员权限，且游戏已登录进入世界）");
                    if (ks.LastAttachError != null) Console.WriteLine($"[keys] attach: {ks.LastAttachError}");
                    Console.WriteLine($"[keys] diag: {ks.LastScanDiagnostics ?? "(未执行扫描)"}");
                    foreach (var d in ks.LastCandidateDetails.Take(40)) Console.WriteLine($"[keys] cand {d}");
                    return 1;
                }
                Console.WriteLine($"[keys] pid={ks.AttachedPid} state=0x{st.Address:x}");
                Console.WriteLine($"[keys] s2c={Convert.ToHexString(st.S2cKey)}");
                Console.WriteLine($"[keys] c2s={Convert.ToHexString(st.C2sKey)}");
                Console.WriteLine($"[keys] udpKeyInstalled={st.HasUdpKey}");
                return 0;
            }

            string path = args.Length > 1 ? args[1] : @"D:\TrustSP\Assets\UDP\tools\dump\live_cap_battle.txt";
            if (!File.Exists(path)) { Console.WriteLine($"[FAIL] 抓包 dump 不存在: {path}"); return 2; }

            var keys = new SilverNetKeyState { Address = 0x25f2334c0, S2cKey = KS2C, C2sKey = KC2S };
            using var hub = new SilverNetCaptureHub(keys);
            var names = SilverNameTable.LoadDefault();
            Console.WriteLine($"[info] 名称表加载={(names.Loaded ? "成功" : "失败(占位名)")}  角色名[1001]={names.CharacterName(1001)} 敌人名[31005]={names.EnemyName(31005)}");
            var engine = new SilverDpsEngine(names);
            var cmdCounts = new Dictionary<uint, int>();
            var cmdDir = new Dictionary<uint, (int c2s, int s2c)>();
            int totalMsgs = 0, gachaDecoded = 0, udpCount = 0, udpParsed = 0;
            var udpConnIds = new HashSet<string>();

            hub.MessageDecoded += msg =>
            {
                totalMsgs++;
                cmdCounts[msg.Cmd] = cmdCounts.TryGetValue(msg.Cmd, out int n) ? n + 1 : 1;
                (int c2s, int s2c) d = cmdDir.TryGetValue(msg.Cmd, out var dd) ? dd : (0, 0);
                cmdDir[msg.Cmd] = msg.FromClient ? (d.c2s + 1, d.s2c) : (d.c2s, d.s2c + 1);
                engine.ProcessMessage(msg);
                if (SilverGachaDecoder.Decode(msg) != null) gachaDecoded++;
            };
            hub.UdpDatagram += dg =>
            {
                udpCount++;
                if (SilverUdpFrame.TryParse(dg.Payload, out var connId, out _, out _))
                {
                    udpParsed++;
                    udpConnIds.Add(Convert.ToHexString(connId).ToLowerInvariant());
                }
            };

            int lines = 0, packetErrors = 0;
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int sp = line.IndexOf(' ');
                if (sp <= 0) continue;
                if (!double.TryParse(line.AsSpan(0, sp), NumberStyles.Float, CultureInfo.InvariantCulture, out double ts)) continue;
                var hex = line.Substring(sp + 1).Trim();
                byte[] bytes;
                try { bytes = Convert.FromHexString(hex); } catch { continue; }
                var when = DateTimeOffset.FromUnixTimeMilliseconds((long)(ts * 1000));
                try { hub.ProcessPacket(bytes, 1 /* Ethernet */, when); lines++; }
                catch { packetErrors++; }
            }

            var s = hub.CurrentSession;
            Console.WriteLine($"[info] 回放包数={lines} 异常包={packetErrors} 业务消息={totalMsgs} 抽卡消息解码={gachaDecoded}");
            if (s != null)
                Console.WriteLine($"[info] 解密帧={s.DecryptedFrames} 握手帧={s.HandshakeFrames} resync丢弃字节={s.ResyncDroppedBytes}");
            Console.WriteLine($"[info] UDP 数据报={udpCount} 可解析头={udpParsed} connId=[{string.Join(",", udpConnIds)}]");
            foreach (var kv in cmdCounts.OrderByDescending(k => k.Value).Take(12))
                Console.WriteLine($"       cmd {kv.Key}  x{kv.Value}  (c2s={cmdDir[kv.Key].c2s}, s2c={cmdDir[kv.Key].s2c})");

            var snap = engine.Snapshot();
            int fails = 0;
            void Check(string name, bool ok, string detail = "")
            {
                Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name} {detail}");
                if (!ok) fails++;
            }

            Check("有战斗快照", snap != null);
            if (snap != null)
            {
                Console.WriteLine();
                Console.WriteLine(snap.Format());
                Console.WriteLine("— 技能明细（玩家）—");
                foreach (var p in snap.Players)
                {
                    Console.WriteLine($"  {p.CharacterId} {p.Name}: " + string.Join(" | ", p.Skills.Take(4).Select(k => $"{k.Name} {k.Damage:N0}({k.Hits})")));
                }

                Check("battle_uid", snap.BattleUid == 76100164913055051UL, snap.BattleUid.ToString());
                // 该 dump 从段 37（frame 191061）开始录，段 35–36 在抓包开始前已发出，所以只覆盖 44 段
                Check("dump 覆盖分段数=44（段37–80）", snap.SegmentCount == 44, snap.SegmentCount.ToString());
                var expect = new Dictionary<int, ulong>
                {
                    [1001] = 856_490_000, [1501] = 323_870_000, [1505] = 21_230_000, [1009] = 4_160_000,
                };
                foreach (var kv in expect)
                {
                    var e = snap.Players.FirstOrDefault(x => x.CharacterId == kv.Key);
                    Check($"玩家 {kv.Key} 伤害={kv.Value:N0}", e != null && e.Damage == kv.Value, e == null ? "缺失" : $"{e.Name} {e.Damage:N0}");
                }
                var enemy = snap.Enemies.FirstOrDefault(x => x.CharacterId == 31005);
                Check("敌方 31005 伤害=92,070,000", enemy != null && enemy.Damage == 92_070_000, enemy == null ? "缺失" : $"{enemy.Name} {enemy.Damage:N0}");
                int totalHits = snap.Players.Sum(p => p.Hits) + snap.Enemies.Sum(e => e.Hits);
                Check("dump 覆盖命中次数=498（含0伤害命中）", totalHits == 498, totalHits.ToString());
                Check("battle_end 已收到", snap.BattleEnded);
                Check("死亡事件=1", snap.Deaths == 1, snap.Deaths.ToString());
                Check("结束帧=199223", snap.EndFrame == 199223, snap.EndFrame.ToString());
            }

            // ------------------------------------------------------------------
            // 第二轮：用另一 AI 的 46 段完整明文（battle_msgs.json）直喂引擎，复核全量基准
            // （这份数据含段 35–36，可以覆盖抓包 dump 缺失的开头两段）
            // ------------------------------------------------------------------
            string jsonPath = @"E:\TrustSP\协议解析\data\battle_msgs.json";
            if (File.Exists(jsonPath))
            {
                var engine2 = new SilverDpsEngine(names);
                int reports = 0, applied = 0;
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.GetProperty("dir").GetString() != "c2s") continue;
                    string? rawHex = el.GetProperty("raw").GetString();
                    if (string.IsNullOrEmpty(rawHex)) continue;
                    var raw = Convert.FromHexString(rawHex);
                    if (!SilverMsgPkg.TryParse(raw, out uint cmd, out byte[] body)) continue;
                    if (cmd != SilverCmd.CsBattleLogReport) continue;
                    reports++;
                    if (engine2.ApplyBody(body)) applied++;
                }
                var full = engine2.Snapshot();
                Console.WriteLine();
                Console.WriteLine($"[json] 23800 消息={reports} 新段合入={applied}");
                if (full != null)
                {
                    Console.WriteLine(full.Format());
                    Check("全量: 分段数=46", full.SegmentCount == 46, full.SegmentCount.ToString());
                    int fullHits = full.Players.Sum(p => p.Hits) + full.Enemies.Sum(e => e.Hits);
                    Check("全量: 命中次数合计=498", fullHits == 498, fullHits.ToString());
                    int casts = full.Players.Sum(p => p.SkillCasts) + full.Enemies.Sum(e => e.SkillCasts);
                    Check("全量: 施法次数=245（玩家216+敌方29）", casts == 245 && full.Players.Sum(p => p.SkillCasts) == 216, casts.ToString());
                    Check("全量: 玩家总伤害=1,205,750,000", full.TotalPlayerDamage == 1_205_750_000UL, full.TotalPlayerDamage.ToString("N0"));
                    Check("全量: 敌方总伤害=92,070,000", full.TotalEnemyDamage == 92_070_000UL, full.TotalEnemyDamage.ToString("N0"));
                    var g = full.Players.FirstOrDefault(x => x.CharacterId == 1501);
                    Check("全量: 灰姑娘命中=275（非零260+零伤15）", g != null && g.Hits == 275, g == null ? "缺失" : g.Hits.ToString());
                    var en = full.Enemies.FirstOrDefault(x => x.CharacterId == 31005);
                    Check("全量: 安保部队长命中=27（非零13+零伤14）", en != null && en.Hits == 27 && en.SkillCasts == 29, en == null ? "缺失" : $"{en.Hits}/{en.SkillCasts}");
                }
            }

            // ------------------------------------------------------------------
            // 第三轮：抽卡/定位解码器冒烟（构造最小 protobuf 样本，验证字段号没写错）
            // ------------------------------------------------------------------
            {
                // SC_Get_Pool_Info_Ack{ result=0, pool_info=[{pool_id=101, single_cost=1, mult_cost=10, ssr_trigger_left_draw=45, accumulate_draw_count=7}], is_first_gacha=true }
                var pool = new List<byte>();
                pool.AddRange(Field(2, 0, 101));               // pool_id=2
                pool.AddRange(Field(5, 0, 1));                 // single_cost=5
                pool.AddRange(Field(6, 0, 10));                // mult_cost=6
                pool.AddRange(Field(10, 0, 45));               // ssr_trigger_left_draw=10
                pool.AddRange(Field(17, 0, 7));                // accumulate_draw_count=17
                var ackBody = new List<byte>();
                ackBody.AddRange(Field(1, 0, 0));              // result=1 → 0
                ackBody.AddRange(Field(2, 2, pool.ToArray()));
                ackBody.AddRange(Field(3, 0, 1));              // is_first_gacha=3 → true
                bool okAck = SilverGachaDecoder.TryParsePoolInfoAck(ackBody.ToArray(), out var ack)
                             && ack.Result == 0 && ack.PoolInfos.Count == 1 && ack.PoolInfos[0].PoolId == 101
                             && ack.PoolInfos[0].MultCost == 10 && ack.PoolInfos[0].SsrTriggerLeftDraw == 45
                             && ack.PoolInfos[0].AccumulateDrawCount == 7 && ack.IsFirstGacha;
                Check("抽卡: SC_Get_Pool_Info_Ack 解码", okAck);

                // CS_Do_Gacha_Req{pool_id=101, is_mult=true, action_id=123456789}
                var reqBody = new List<byte>();
                reqBody.AddRange(Field(1, 0, 101));
                reqBody.AddRange(Field(2, 0, 1));
                reqBody.AddRange(Field(3, 0, 123456789));
                bool okReq = SilverGachaDecoder.TryParseDoGachaReq(reqBody.ToArray(), out uint pid, out bool mult, out ulong act)
                             && pid == 101 && mult && act == 123456789;
                Check("抽卡: CS_Do_Gacha_Req 解码", okReq);

                // CS_LocationSync{location{x=1,y=-2,z=3}, map_id=90001, using_member_slot=2, move_type=1, move_vehicle_type=0}
                var vec = new List<byte>(); vec.AddRange(Field(1, 0, 1)); vec.AddRange(Field(2, 0, unchecked((ulong)(long)-2))); vec.AddRange(Field(3, 0, 3));
                var locBody = new List<byte>();
                locBody.AddRange(Field(1, 2, vec.ToArray()));
                locBody.AddRange(Field(2, 0, 90001));
                locBody.AddRange(Field(3, 0, 2));
                locBody.AddRange(Field(4, 0, 1));
                bool okLoc = SilverLocationDecoder.TryParseLocationSync(locBody.ToArray(), out var loc)
                             && loc.X == 1 && loc.Y == -2 && loc.Z == 3 && loc.MapId == 90001 && loc.UsingMemberSlot == 2 && loc.MoveType == 1;
                Check("定位: CS_LocationSync 解码", okLoc);

                // UDP 定位帧真实样本（定位.pcapng，2026-12-20）：connid=01ac9a7dcc0a378e，UDP 独立密钥（s2c/c2s 各一把）
                // 帧 = [connid 8][nonce 12][密文][tag16]，AES-256-GCM、AAD=connid。以下 76B 帧是客户端外出定位帧（c2s 密钥）。
                const string udpC2sKeyHex = "ed9efa36f02e5a2dd43d823b371fd7925e4e1e645d2c5c9e09eff92df3b2be32";
                const string udpC2sFrameHex = "01ac9a7dcc0a378e962d00000000000000000000d7a903dd3a3596f451f0a1a4697a7c468c4618b6dbc983fa12e598bffdd28cfdbf592e9b80f5b164d4c25b93abda8ab161dd643bb954d9de";
                // 53B 帧是服务端 pong（s2c 密钥），明文 = 03 + 回显客户端时间 ms(BE u64) + 服务端时间 ms(BE u64)
                const string udpS2cKeyHex = "74fdd9bf96b5b815cab33906b73260305e69c1edb53e3b546db4e94ee0a65654";
                const string udpS2cFrameHex = "01ac9a7dcc0a378edb040000000000000000000003e179aad03fcaa4a3187ab0597f923c31f77716a21e36154975e07307d8080727";
                bool okUdp = SilverUdpCipher.TryDecode(Convert.FromHexString(udpC2sFrameHex), Convert.FromHexString(udpC2sKeyHex), out var udpPkt)
                             && udpPkt.Kind == SilverUdpPacketKind.Data && udpPkt.Cmd == SilverCmd.CsLocationSync
                             && udpPkt.Location != null
                             && udpPkt.Location.X == 121387 && udpPkt.Location.Y == 121623 && udpPkt.Location.Z == 33075
                             && udpPkt.Location.MapId == 100001002002UL && udpPkt.Location.UsingMemberSlot == 1
                             && udpPkt.Location.MoveType == 2 && udpPkt.Location.MoveVehicleType == 1;
                Check("定位: UDP 真实定位帧解密(CS_LocationSync 121387,121623,33075)", okUdp);
                bool okPong = SilverUdpCipher.TryDecode(Convert.FromHexString(udpS2cFrameHex), Convert.FromHexString(udpS2cKeyHex), out var pongPkt)
                              && pongPkt.Kind == SilverUdpPacketKind.Pong
                              && pongPkt.TimeA == 0x1a2932b6cefUL && pongPkt.TimeB == 0x1a2932b37c1UL;
                Check("定位: UDP 真实 pong 帧解密", okPong);
                // 错钥匙（用 c2s 钥匙解 s2c 帧）必须被 GCM 拒掉，不能误通过
                bool okReject = !SilverUdpCipher.TryDecrypt(Convert.FromHexString(udpS2cFrameHex), Convert.FromHexString(udpC2sKeyHex), out _);
                Check("定位: UDP 错方向密钥被 GCM 拒绝", okReject);

                // 游戏闪退重启后 TrustSP 不重启：新进程动态 UDP 对端端口（实测 30058）与端口表刷新瞬间的兜底条件
                var shapeOk = new byte[53]; shapeOk[0] = 0x01;
                var shapePrefixBad = new byte[53]; shapePrefixBad[0] = 0x08;
                Check("网络: 游戏重启后动态 UDP 端口兜底（30058 放行 / 53 拒绝 / 非白银帧拒绝）",
                    SilverNetCaptureHub.IsSilverUdpShape(shapeOk)
                    && !SilverNetCaptureHub.IsSilverUdpShape(shapePrefixBad)
                    && !SilverNetCaptureHub.IsSilverUdpShape(new byte[35])
                    && SilverNetCaptureHub.IsKnownGameUdpRemotePort(30058)
                    && SilverNetCaptureHub.IsKnownGameUdpRemotePort(30005)
                    && !SilverNetCaptureHub.IsKnownGameUdpRemotePort(53),
                    "shape/prefix/len/port-pool");
            }

            // ------------------------------------------------------------------
            // 第四轮：流对齐 resync（实时抓包常见场景——抓包开始或密钥就绪时，流已经在一帧中间）
            // ------------------------------------------------------------------
            {
                var sess = new SilverNetSession(KS2C, KC2S);
                int msgCount = 0;
                uint lastCmd = 0;
                sess.MessageDecoded += m => { msgCount++; lastCmd = m.Cmd; };
                byte[] MakeFrame(uint cmd, byte[] body)
                {
                    var pkg = new List<byte>();
                    pkg.AddRange(Field(2, 2, body));               // 客户端顺序：body(2) 在前
                    var head = new List<byte>();
                    head.AddRange(Field(1, 0, 1));                  // version
                    head.AddRange(Field(2, 0, cmd));                // cmd
                    head.AddRange(Field(3, 0, 1));                  // game_id
                    pkg.AddRange(Field(1, 2, head.ToArray()));
                    return SilverNetCipher.EncryptFrame((byte)SilverFrameType.Data, pkg.ToArray(), KC2S, 7);
                }
                var f1 = MakeFrame(SilverCmd.CsBattleLogReport, new byte[] { 0x08, 0x01 });
                var f2 = MakeFrame(SilverCmd.CsBattleLogReport, new byte[] { 0x08, 0x02 });
                var f3 = MakeFrame(SilverCmd.CsBattleLogReport, new byte[] { 0x08, 0x03 });
                var all = f1.Concat(f2).Concat(f3).ToArray();
                // 从第 1 帧正中间开始喂：前半帧是残片，必须靠滑窗丢弃并对齐到第 2、3 帧
                sess.Feed(true, all.AsSpan(f1.Length / 2));
                Check("流对齐: 帧中间接流能 resync 并解出后续 2 帧", msgCount == 2 && lastCmd == SilverCmd.CsBattleLogReport,
                    $"msg={msgCount} dropped={sess.ResyncDroppedBytes}");

                // 密文篡改（非本密钥/错位）不应被误当成合法帧
                var bad = (byte[])f1.Clone();
                bad[bad.Length - 20] ^= 0xFF;
                var sess2 = new SilverNetSession(KS2C, KC2S);
                int badMsgs = 0;
                sess2.MessageDecoded += _ => badMsgs++;
                sess2.Feed(true, bad);
                Check("流对齐: 篡改帧不会误通过 GCM", badMsgs == 0 && sess2.DecryptedFrames == 0);
            }

            // ------------------------------------------------------------------
            // 第五轮：地图元数据（Assets\SilverMaps\map_meta.json）加载 / 换算 / 瓦片完整性
            // ------------------------------------------------------------------
            {
                try
                {
                    var meta = SilverMapMeta.LoadDefault();
                    Check("地图: map_meta 加载（6×4 瓦片 1024², 画布 6144×4096）",
                        meta.TileSize == 1024 && meta.Grid.Cols == 6 && meta.Grid.Rows == 4
                        && Math.Abs(meta.Canvas.Width - 6144) < 0.01 && Math.Abs(meta.Canvas.Height - 4096) < 0.01
                        && Math.Abs(meta.PixelSizeRateCm - 39.0625) < 1e-6
                        && meta.Subregions.Count == 12 && meta.Landmarks.Count == 19,
                        $"tile={meta.TileSize} grid={meta.Grid.Cols}x{meta.Grid.Rows} canvas={meta.Canvas.Width}x{meta.Canvas.Height} sub={meta.Subregions.Count} lm={meta.Landmarks.Count}");

                    var (px, py) = meta.WorldToPixel(121387, 121623);
                    var (col, row, _, _) = meta.PixelToTile(px, py);
                    Check("地图: UDP 实测帧(121387,121623) → 像素/瓦片",
                        Math.Abs(px - 3725.69) < 0.05 && Math.Abs(py - 3230.63) < 0.05
                        && col == 3 && row == 3 && meta.TileIdAt(col, row) == 1063,
                        $"px=({px:F2},{py:F2}) tile=({col},{row}) id={meta.TileIdAt(col, row)}");

                    // 反向换算自洽
                    var (wx, wy) = meta.PixelToWorld(px, py);
                    Check("地图: 像素 → 世界坐标往返一致", Math.Abs(wx - 121387) < 0.01 && Math.Abs(wy - 121623) < 0.01,
                        $"world=({wx:F2},{wy:F2})");

                    // 19 条地标：公式换算与 JSON 里预计算的 px/py 一致，且落在各自子区域框内
                    int badLm = 0;
                    foreach (var lm in meta.Landmarks)
                    {
                        var (lpx, lpy) = meta.WorldToPixel(lm.World.X, lm.World.Y);
                        var sr = meta.FindSubregion(lm.MapId);
                        bool inBox = sr != null && sr.BoxPx.Count == 4
                                     && lpx >= sr.BoxPx[0] && lpx <= sr.BoxPx[2] && lpy >= sr.BoxPx[1] && lpy <= sr.BoxPx[3];
                        if (Math.Abs(lpx - lm.Px) > 0.02 || Math.Abs(lpy - lm.Py) > 0.02 || !inBox) badLm++;
                    }
                    Check("地图: 19 条地标换算一致且落在对应子区域框内", badLm == 0, $"bad={badLm}");

                    // 实机 live 帧（134154, 32032, map_id=100001001001）落在对应子区域框内
                    var (vx, vy) = meta.WorldToPixel(134154, 32032);
                    var liveSr = meta.FindSubregion(100001001001UL);
                    Check("地图: 实机 live 帧落在 100001001001 子区域框内",
                        liveSr != null && liveSr.BoxPx.Count == 4
                        && vx >= liveSr.BoxPx[0] && vx <= liveSr.BoxPx[2] && vy >= liveSr.BoxPx[1] && vy <= liveSr.BoxPx[3],
                        $"px=({vx:F1},{vy:F1}) box=[{string.Join(",", liveSr?.BoxPx ?? Array.Empty<double>())}]");

                    // 官方中文子区域名（C_SubRegionData）
                    Check("地图: 12 个子区域均带官方中文名（布客区/教堂南区等）",
                        meta.Subregions.Count == 12 && meta.Subregions.All(s => !string.IsNullOrEmpty(s.Name))
                        && meta.FindSubregion(100001002001UL)?.Name == "布客区"
                        && meta.FindSubregion(100001004002UL)?.Name == "教堂南区",
                        $"names={string.Join("/", meta.Subregions.Select(s => s.Name))}");

                    // 24 张瓦片文件齐全（6×4，tile_{row}_{col}.png）
                    int missingTiles = 0;
                    for (int r = 0; r < meta.Grid.Rows; r++)
                        for (int c = 0; c < meta.Grid.Cols; c++)
                            if (!File.Exists(Path.Combine(meta.TileDirectory, $"tile_{r}_{c}.png"))) missingTiles++;
                    bool hasThumb = File.Exists(meta.ThumbnailPath);
                    Check("地图: 24 张瓦片 + 整图缩略图文件齐全", missingTiles == 0 && hasThumb,
                        $"missingTiles={missingTiles} thumb={hasThumb} dir={meta.TileDirectory}");
                }
                catch (Exception ex)
                {
                    Check("地图: map_meta 自检异常", false, ex.Message);
                }
            }

            // ------------------------------------------------------------------
            // 第六轮：室内/下水道楼层元数据（Assets\SilverMaps\indoor_meta.json）+ 实机轨迹
            // ------------------------------------------------------------------
            {
                try
                {
                    var indoor = SilverIndoorMeta.LoadDefault();
                    Check("室内: indoor_meta 加载（10 层：下水道 7 层 + 数探事务所 3 层）",
                        indoor.Floors.Count == 10
                        && indoor.FloorsOfIndoor(116).Count == 4
                        && indoor.FloorsOfIndoor(101).Count == 3
                        && indoor.Floors.Any(f => f.FloorId == 11701)
                        && indoor.Floors.Any(f => f.FloorId == 11801)
                        && indoor.Floors.Any(f => f.FloorId == 11901)
                        && indoor.Floors.Count(f => f.Category == "sewer") == 7
                        && indoor.Floors.Count(f => f.Category == "surface_indoor") == 3,
                        $"floors={indoor.Floors.Count} indoor101={indoor.FloorsOfIndoor(101).Count} indoor116={indoor.FloorsOfIndoor(116).Count}");

                    // 实机 live 帧：19:41 在丰草区下水道，map_id=100001001003，坐标 (96365, 31959, 31348)
                    var park = indoor.FindFloor(100001001003UL, 96365, 31959, 31348);
                    var (ppx, ppy) = park?.WorldToPixel(96365, 31959) ?? (0, 0);
                    Check("下水道: Park 实机帧(map=100001001003, Z=31348) 命中 11901 且像素(1932.25,864.45)",
                        park != null && park.FloorId == 11901 && park.IndoorId == 119
                        && park.GridCols == 3 && park.GridRows == 1
                        && Math.Abs(park.CanvasWidth - 3072) < 0.01 && Math.Abs(park.CanvasHeight - 1024) < 0.01
                        && Math.Abs(park.PixelSizeRateCm - 20.0) < 1e-6
                        && Math.Abs(ppx - 1932.25) < 0.05 && Math.Abs(ppy - 864.45) < 0.05,
                        $"floor={park?.FloorId} px=({ppx:F2},{ppy:F2})");

                    // 地下但 UDP 仍报地表子区域：官方触发盒 XY+Z 命中；同 XY 地面高度不误判
                    var parkScene = indoor.FindFloor(106001001001UL, 94653, 30015, 31248);
                    var parkSurface = indoor.FindFloor(100001001003UL, 93330, 30255, 33843);
                    var csScreenshot = indoor.FindFloor(100001002001UL, 130903, 89788, 29095);
                    var csSurface = indoor.FindFloor(100001002001UL, 130903, 89788, 33500);
                    Check("下水道: 截图帧(130903,89788,29095,map=布客区) → 教堂南 11701；同 XY 地面不误判",
                        parkScene?.FloorId == 11901 && parkSurface == null
                        && csScreenshot?.FloorId == 11701 && csSurface == null,
                        $"park={parkScene?.FloorId} parkSurface={parkSurface?.FloorId.ToString() ?? "null"} " +
                        $"cs={csScreenshot?.FloorId} csSurface={csSurface?.FloorId.ToString() ?? "null"}");

                    var cnTrigger = indoor.FindFloor(100001001001UL, 155000, 19000, 31435);
                    var cnSurface = indoor.FindFloor(100001001001UL, 155000, 19000, 33908);
                    var fcTrigger = indoor.FindFloor(100001002006UL, 82480, 102710, 29000);
                    var fcSurface = indoor.FindFloor(100001002006UL, 82480, 102710, 36000);
                    Check("下水道: 教堂北/环塔触发盒命中，同 XY 地面高度不误判",
                        cnTrigger?.FloorId == 11801 && cnSurface == null
                        && fcTrigger?.FloorId == 11601 && fcSurface == null,
                        $"cn={cnTrigger?.FloorId} cnSurface={cnSurface?.FloorId.ToString() ?? "null"} " +
                        $"fc={fcTrigger?.FloorId} fcSurface={fcSurface?.FloorId.ToString() ?? "null"}");

                    // 下水道世界子区域 ID（WorldID 103~106）：MapId 直接命中；106 在非丰草区矩形不串区
                    var fcSewer = indoor.FindFloor(103001001004UL, 82480, 102710, 29000);
                    var csSewer = indoor.FindFloor(104001001001UL, 137400, 90000, 29095);
                    var cnSewer = indoor.FindFloor(105001001001UL, 161840, 32280, 29000);
                    var wrongArea = indoor.FindFloor(106001001001UL, 137400, 90000, 36000);
                    var csByBoxNotMapId = indoor.FindFloor(106001001001UL, 137400, 90000, 29095);
                    var officialNames = indoor.FloorsOfIndoor(116).All(f => f.Area == "中心环塔")
                        && indoor.FloorsOfIndoor(116).All(f => f.MatchesMapId(103001001002UL))
                        && indoor.Floors.First(f => f.FloorId == 11701).Area == "教堂南区"
                        && indoor.Floors.First(f => f.FloorId == 11801).Area == "教堂北区"
                        && indoor.Floors.First(f => f.FloorId == 11901).Area == "丰草区"
                        && indoor.Floors.All(f => f.TriggerBoxes.Count > 0)
                        && indoor.Floors.All(f => !f.MatchesMapId(100001001003UL));
                    Check("下水道: 子区域 ID 直达 + 官方区域名/触发盒齐全 + 106 不串区",
                        fcSewer?.FloorId == 11601 && csSewer?.FloorId == 11701 && cnSewer?.FloorId == 11801
                        && wrongArea == null && csByBoxNotMapId?.FloorId == 11701 && officialNames,
                        $"fc={fcSewer?.FloorId} cs={csSewer?.FloorId} cn={cnSewer?.FloorId} wrong={wrongArea?.FloorId.ToString() ?? "null"} " +
                        $"boxFallback={csByBoxNotMapId?.FloorId} names/boxes={officialNames}");

                    // 数探事务所（C_IndoorTable 101）：地面室内，3 层；map_ids 为空，靠官方触发盒 + Z 切分 + 图面占用掩码。
                    var wsFloors = indoor.FloorsOfIndoor(101);
                    bool wsMetaOk = wsFloors.Count == 3
                        && wsFloors.Select(f => f.FloorId).SequenceEqual(new[] { 10101, 10102, 10103 })
                        && wsFloors.All(f => f.Category == "surface_indoor" && f.IsSurfaceIndoor && f.MapIds.Count == 0
                            && f.RequireFootprint && f.TriggerBoxes.Count > 0 && f.PixelSizeRateCm == 5.0
                            && f.CanvasWidth == 1024 && f.CanvasHeight == 1024)
                        && wsFloors.First(f => f.FloorId == 10101).FullLabel == "室内 · 数探事务所 · 一层"
                        && wsFloors.First(f => f.FloorId == 10102).FullLabel == "室内 · 数探事务所 · 二层"
                        && wsFloors.First(f => f.FloorId == 10103).FullLabel == "室内 · 数探事务所 · 三层"
                        && wsFloors.First(f => f.FloorId == 10101).IsDefault
                        && wsFloors.Count(f => f.IsDefault) == 1;
                    var ws1 = indoor.FindFloor(100001001001UL, 133731, 32693, 32379);
                    var wsStairLow = indoor.FindFloor(100001001001UL, 131608, 31639, 32706);
                    var wsStairHigh = indoor.FindFloor(100001001001UL, 131818, 31498, 32841);
                    var ws2 = indoor.FindFloor(100001001001UL, 133539, 31822, 33028);
                    var ws3 = indoor.FindFloor(100001001001UL, 133000, 31500, 33800);
                    var wsExit = indoor.FindFloor(100001001001UL, 134156, 33685, 33088);
                    var wsTransparent = indoor.FindFloor(100001001001UL, 134350, 30060, 32400);
                    Check("室内: 数探事务所 3 层映射 + 实机 1F/2F 楼梯切换 + 3F/出门/透明底判定",
                        wsMetaOk
                        && ws1?.FloorId == 10101 && wsStairLow?.FloorId == 10101
                        && wsStairHigh?.FloorId == 10102 && ws2?.FloorId == 10102
                        && ws3?.FloorId == 10103 && wsExit == null && wsTransparent == null,
                        $"meta={wsMetaOk} 1F={ws1?.FloorId} stairLow={wsStairLow?.FloorId} stairHigh={wsStairHigh?.FloorId} " +
                        $"2F={ws2?.FloorId} 3F={ws3?.FloorId} exit={wsExit?.FloorId.ToString() ?? "null"} transparent={wsTransparent?.FloorId.ToString() ?? "null"}");

                    string arrowPath = Path.Combine(SilverMapMeta.ResolveDefaultDirectory(), "img_map_arrow.png");
                    Check("地图: 原版玩家箭头贴图存在", File.Exists(arrowPath), arrowPath);

                    int missing = 0, badCanvas = 0, badMask = 0;
                    foreach (var f in indoor.Floors)
                    {
                        for (int r = 0; r < f.GridRows; r++)
                            for (int c = 0; c < f.GridCols; c++)
                                if (!File.Exists(Path.Combine(f.TileDirectory, $"tile_{r}_{c}.png"))) missing++;
                        if (string.IsNullOrEmpty(f.ThumbnailPath) || !File.Exists(f.ThumbnailPath)) missing++;
                        if (Math.Abs(f.CanvasWidth - f.GridCols * f.TileSize) > 0.01
                            || Math.Abs(f.CanvasHeight - f.GridRows * f.TileSize) > 0.01) badCanvas++;
                        if (f.RequireFootprint && (f.FootprintMask == null || f.FootprintMask.Length != f.FootprintWidth * f.FootprintHeight)) badMask++;
                    }
                    Check("室内: 10 层瓦片 + 缩略图 + 图面掩码齐全且画布=网格×TileSize", missing == 0 && badCanvas == 0 && badMask == 0,
                        $"missing={missing} badCanvas={badCanvas} badMask={badMask}");
                }
                catch (Exception ex)
                {
                    Check("下水道: sewer_meta 自检异常", false, ex.Message);
                }
            }

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "== 全部通过 ==" : $"== {fails} 项失败 ==");
            return fails == 0 ? 0 : 1;
        }

        // 最小 protobuf 编码助手：只用于构造冒烟样本
        private static byte[] Field(int field, int wire, ulong value)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((field << 3) | wire));
            WriteVarint(ms, value);
            return ms.ToArray();
        }

        private static byte[] Field(int field, int wire, byte[] bytes)
        {
            using var ms = new MemoryStream();
            WriteVarint(ms, (ulong)((field << 3) | wire));
            WriteVarint(ms, (ulong)bytes.Length);
            ms.Write(bytes, 0, bytes.Length);
            return ms.ToArray();
        }

        private static void WriteVarint(Stream s, ulong v)
        {
            while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
            s.WriteByte((byte)v);
        }
    }
}