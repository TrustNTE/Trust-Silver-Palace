using System.Collections;
using System.Reflection;
using System.Text;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Objects.PhysicsEngine;
using CUE4Parse.UE4.Objects.Core.Math;

partial class MeshProbe
{
    const string KEY = "3389B9E5E78537D4E1F2A5955DDB390DE62A20AF5AED733E52B1FC7C93E2F6BA";
    static string GAME = @"D:\baiyin\SilverPalaceLauncherCN\Silver Palace\SilverPalace\Saved";
    static BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static DefaultFileProvider provider;

    static void MountAll(string root)
    {
        var ev = Environment.GetEnvironmentVariable("WALK_UE");
        var evg = string.IsNullOrEmpty(ev) ? EGame.GAME_SilverPalace : (EGame)Enum.Parse(typeof(EGame), ev);
        Console.WriteLine("[game] " + evg);
        var vc = new VersionContainer(evg);
        provider = new DefaultFileProvider(root, SearchOption.AllDirectories, true, vc);
        provider.SubmitKey(default, new FAesKey("0x" + KEY));
        try { provider.Initialize(); } catch (Exception ex) { Console.WriteLine("[init] " + ex.GetType().Name); }
        try
        {
            string gf = Path.Combine(@"D:\baiyin\SilverPalaceLauncherCN\Silver Palace\SilverPalace\Content\Paks", "global.utoc");
            var asm = typeof(DefaultFileProvider).Assembly; var ioT = asm.GetType("CUE4Parse.UE4.IO.IoStoreReader");
            var gctor = ioT.GetConstructors(F).First(c => { var q = c.GetParameters(); return q.Length == 3 && q[0].ParameterType == typeof(FileInfo) && q[1].ParameterType.Name.Contains("ReadOptions"); });
            var gr = gctor.Invoke(new object[] { new FileInfo(gf), Enum.ToObject(gctor.GetParameters()[1].ParameterType, 0), vc });
            var gdT = asm.GetType("CUE4Parse.UE4.IO.IoGlobalData");
            var gd = Activator.CreateInstance(gdT, new object[] { gr });
            FieldInfo gdField = null; var bt = provider.GetType(); while (bt != null && gdField == null) { gdField = bt.GetField("<GlobalData>k__BackingField", F); bt = bt.BaseType; }
            if (gdField != null) { gdField.SetValue(provider, gd); Console.WriteLine("[global] set"); }
        }
        catch (Exception ex) { Console.WriteLine("[global ERR] " + (ex.InnerException ?? ex).Message); }
        provider.SubmitKey(default, new FAesKey("0x" + KEY));
        string kf = Environment.GetEnvironmentVariable("WALK_KEYFILE");
        if (!string.IsNullOrEmpty(kf) && File.Exists(kf))
        {
            int cnt = 0;
            foreach (var ln in File.ReadAllLines(kf))
            {
                var ps = ln.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (ps.Length < 2) continue;
                string gh = ps[0].Trim(), kh = ps[1].Trim();
                if (kh.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) kh = kh.Substring(2);
                if (Guid.TryParse(gh, out var g)) { provider.SubmitKey(g, new FAesKey("0x" + kh)); cnt++; }
            }
            try { provider.Mount(); } catch (Exception ex) { Console.WriteLine("[mount] " + ex.Message); }
            try { provider.PostMount(); } catch { }
        }
        Console.WriteLine($"[provider] files={provider.Files.Count} mounted={provider.MountedVfs.Count} unloaded={provider.UnloadedVfs.Count}");
    }

    static object MakeEmptyHeader(Type headerType)
    {
        var h = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(headerType);
        foreach (var f in headerType.GetFields(F))
        {
            if (f.IsStatic) continue;
            if (f.FieldType.IsArray) f.SetValue(h, Array.CreateInstance(f.FieldType.GetElementType(), 0));
            else if (f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(List<>)) f.SetValue(h, Activator.CreateInstance(f.FieldType));
        }
        return h;
    }

    // 绕开当前 CUE4Parse 对 .utoc ContainerHeader 的解析错误：替换每个 IoStoreReader 的 _containerHeader 懒加载为“空头”，
    // 让 TryFindStoreEntry 返回 null；IoPackage 仍可凭 Zen 包头自身信息解析包体。
    static void NeutralizeContainerHeaders()
    {
        int done = 0, fail = 0;
        foreach (var v in provider.MountedVfs)
        {
            if (!v.GetType().FullName.EndsWith(".IoStoreReader")) continue;
            try
            {
                var f = v.GetType().GetField("_containerHeader", F);
                var lazyType = f.FieldType;
                var hdrType = lazyType.GetGenericArguments()[0];
                var empty = MakeEmptyHeader(hdrType);
                var dummy = System.Linq.Expressions.Expression.Lambda(
                    typeof(Func<>).MakeGenericType(hdrType),
                    System.Linq.Expressions.Expression.Constant(empty, hdrType)).Compile();
                var newLazy = Activator.CreateInstance(lazyType, dummy);
                f.SetValue(v, newLazy);
                done++;
            }
            catch (Exception ex) { fail++; if (fail <= 3) Console.WriteLine("[neutralize ERR] " + ex.Message); }
        }
        Console.WriteLine($"[neutralize] ioStoreReaders patched={done} fail={fail}");
    }

    // bypass IoStoreReader.ContainerHeader (broken parse); IoPackage falls back to provider store entry lookup
    static IoPackage LoadZen(GameFile file)
    {
        provider.Files.FindPayloads(file, out var uexp, out var ubulks, out var uptnls);
        Console.WriteLine($"[payloads] uexp={(uexp != null)} ubulks={ubulks?.Count} uptnls={uptnls?.Count}");
        var uasset = file.CreateReader();
        Func<FByteBulkDataHeader?, FArchive?> ub = ubulks.Count > 0 ? (h => ubulks[0].SafeCreateReader(h)) : null;
        Func<FByteBulkDataHeader?, FArchive?> ut = uptnls.Count > 0 ? (h => uptnls[0].SafeCreateReader(h)) : null;
        var vfs = (IVfsFileProvider)provider;
        return new IoPackage(uasset, null, ub, ut, vfs, null, (file as VfsEntry)?.Vfs.Name);
    }

    static string Dump(object o, int depth)
    {
        if (o == null) return "null";
        var t = o.GetType();
        if (o is string || o is bool || t.IsPrimitive || t.IsEnum) return o.ToString();
        if (o is byte[] ba) return "bytes[" + ba.Length + "]";
        if (depth <= 0) return t.Name;
        if (o is IEnumerable en && !(o is IDictionary))
        {
            var parts = new List<string>(); int c = 0;
            foreach (var x in en) { c++; if (c <= 3) parts.Add(Dump(x, depth - 1)); else { parts.Add("..."); break; } }
            return t.Name + "[" + c + "]{" + string.Join(",", parts) + "}";
        }
        var sb = new StringBuilder(); sb.Append(t.Name).Append("{");
        foreach (var f in t.GetFields(F))
        {
            if (f.IsStatic) continue;
            object v = null; try { v = f.GetValue(o); } catch { }
            var sv = Dump(v, depth - 1); if (sv.Length > 200) sv = sv.Substring(0, 200) + "...";
            sb.Append(f.Name).Append("=").Append(sv).Append("; ");
        }
        foreach (var pp in t.GetProperties(F))
        {
            if (pp.GetIndexParameters().Length > 0) continue;
            object v = null; try { v = pp.GetValue(o); } catch { }
            if (v == null) continue;
            var sv = Dump(v, depth - 1); if (sv.Length > 200) sv = sv.Substring(0, 200) + "...";
            sb.Append(pp.Name).Append("=").Append(sv).Append("; ");
        }
        sb.Append("}");
        return sb.ToString();
    }

    static double[] V3(FVector v) => new[] { (double)v.X, (double)v.Y, (double)v.Z };
    static double[] Robj(FRotator r) => new[] { (double)r.Pitch, (double)r.Yaw, (double)r.Roll };

    static void Main(string[] a)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (Environment.GetEnvironmentVariable("WALK_FATAL") == "1") CUE4Parse.Globals.FatalObjectSerializationErrors = true;
        if (a.Length > 0 && a[0] == "umapinfo") { UmapInfo(a); return; }
        if (a.Length > 0 && a[0] == "fastgeo") { FastGeoInfo(a); return; }
        if (a.Length > 0 && a[0] == "cellsurvey") { CellSurvey(a); return; }
        if (a.Length > 0 && a[0] == "actordump") { ActorDump(a); return; }
        if (a.Length > 0 && a[0] == "leveldump") { LevelDump(a); return; }
        if (a.Length > 0 && a[0] == "levelbatch") { LevelBatch(a); return; }
        if (a.Length > 0 && a[0] == "fastgeobatch") { FastGeoBatch(a); return; }
        if (a.Length > 0 && a[0] == "comptest") { CompTest(a); return; }
        if (a.Length > 0 && a[0] == "batch")
        {
            string idxPath = a[1], outPath = a[2];
            int limit = a.Length > 3 ? int.Parse(a[3]) : int.MaxValue;
            string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
            MountAll(root0);
            var paths = new List<string>();
            foreach (var ln in File.ReadAllLines(idxPath))
            {
                var cols = ln.Split('\t');
                if (cols.Length < 3) continue;
                string p = cols[2].Trim();
                if (p.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) paths.Add(p);
            }
            Console.WriteLine($"[batch] uasset rows={paths.Count} limit={limit}");
            using var sw = new StreamWriter(outPath, false, new UTF8Encoding(false));
            int ok = 0, fail = 0, noBody = 0, withSimple = 0, noRender = 0;
            var swFail = new StreamWriter(outPath + ".fail.txt", false, new UTF8Encoding(false));
            foreach (var p in paths)
            {
                if (ok + fail >= limit) break;
                var rec = new Dictionary<string, object>();
                rec["path"] = p;
                try
                {
                    if (!provider.Files.TryGetValue(p, out var gf) || gf == null || gf.Size == 0)
                    {
                        rec["err"] = "not-in-provider";
                        sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec));
                        fail++; swFail.WriteLine(p + "\tnot-in-provider"); continue;
                    }
                    IPackage pkg = provider.LoadPackage(gf);
                    UStaticMesh sm = null; UBodySetup bs = null;
                    foreach (var ex in pkg.GetExports())
                    {
                        if (ex is UStaticMesh s && sm == null) sm = s;
                        else if (ex is UBodySetup b && bs == null) bs = b;
                    }
                    if (sm == null) { rec["err"] = "no-UStaticMesh-export"; sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec)); fail++; swFail.WriteLine(p + "\tno-UStaticMesh-export"); continue; }
                    rec["name"] = sm.Name;
                    rec["cooked"] = sm.bCooked;
                    try
                    {
                        var eb = sm.GetOrDefault<FBoxSphereBounds>("ExtendedBounds");
                        if (eb != null) rec["ext"] = new Dictionary<string, object> { ["o"] = V3(eb.Origin), ["e"] = V3(eb.BoxExtent), ["r"] = eb.SphereRadius };
                    }
                    catch { }
                    try
                    {
                        var rd = sm.RenderData;
                        if (rd != null)
                        {
                            var rdb = rd.Bounds;
                            if (rdb != null) rec["rb"] = new Dictionary<string, object> { ["o"] = V3(rdb.Origin), ["e"] = V3(rdb.BoxExtent), ["r"] = rdb.SphereRadius };
                            rec["lods"] = rd.LODs?.Length ?? 0;
                            if (rd.LODs != null && rd.LODs.Length > 0)
                            {
                                var l0 = rd.LODs[0];
                                rec["verts"] = l0.NumVertices;
                                if (l0.Sections != null)
                                {
                                    rec["sections"] = l0.Sections.Length;
                                    int tris = 0; foreach (var sec in l0.Sections) tris += sec.NumTriangles;
                                    rec["tris"] = tris;
                                }
                            }
                        }
                        else noRender++;
                    }
                    catch (Exception e4) { rec["rd_err"] = (e4.InnerException ?? e4).Message; noRender++; }
                    if (bs != null)
                    {
                        rec["trace"] = bs.CollisionTraceFlag.ToString();
                        rec["body_collision"] = bs.DefaultInstance?.CollisionEnabled.ToString();
                        var ag = bs.AggGeom;
                        var boxes = new List<object>(); var sphs = new List<object>(); var sphls = new List<object>(); var cvxs = new List<object>();
                        if (ag != null)
                        {
                            if (ag.BoxElems != null) foreach (var b in ag.BoxElems) boxes.Add(new Dictionary<string, object> { ["c"] = V3(b.Center), ["rot"] = Robj(b.Rotation), ["s"] = new[] { (double)b.X, (double)b.Y, (double)b.Z } });
                            if (ag.SphereElems != null) foreach (var b in ag.SphereElems) sphs.Add(new Dictionary<string, object> { ["c"] = V3(b.Center), ["r"] = b.Radius });
                            if (ag.SphylElems != null) foreach (var b in ag.SphylElems) sphls.Add(new Dictionary<string, object> { ["c"] = V3(b.Center), ["rot"] = Robj(b.Rotation), ["r"] = b.Radius, ["len"] = b.Length });
                            if (ag.ConvexElems != null) foreach (var b in ag.ConvexElems)
                            {
                                int vc = b.VertexData?.Length ?? 0;
                                double mnx = double.MaxValue, mny = double.MaxValue, mnz = double.MaxValue, mxx = double.MinValue, mxy = double.MinValue, mxz = double.MinValue;
                                if (b.VertexData != null) foreach (var v in b.VertexData) { mnx = Math.Min(mnx, v.X); mny = Math.Min(mny, v.Y); mnz = Math.Min(mnz, v.Z); mxx = Math.Max(mxx, v.X); mxy = Math.Max(mxy, v.Y); mxz = Math.Max(mxz, v.Z); }
                                cvxs.Add(new Dictionary<string, object> { ["nv"] = vc, ["ni"] = b.IndexData?.Length ?? 0, ["min"] = vc > 0 ? new[] { mnx, mny, mnz } : null, ["max"] = vc > 0 ? new[] { mxx, mxy, mxz } : null });
                            }
                            rec["taper"] = ag.TaperedCapsuleElems?.Length ?? 0;
                        }
                        rec["boxes"] = boxes; rec["spheres"] = sphs; rec["sphyls"] = sphls; rec["convex"] = cvxs;
                        if (boxes.Count + sphs.Count + sphls.Count + cvxs.Count == 0) noBody++; else withSimple++;
                    }
                    sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec));
                    ok++;
                }
                catch (Exception ex)
                {
                    rec["err"] = (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message;
                    sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec));
                    fail++; swFail.WriteLine(p + "\t" + rec["err"]);
                }
                if ((ok + fail) % 200 == 0) Console.WriteLine($"[batch] done={ok + fail} ok={ok} fail={fail} withSimple={withSimple} noSimple={noBody} noRender={noRender}");
            }
            Console.WriteLine($"[batch DONE] ok={ok} fail={fail} withSimple={withSimple} noSimple={noBody} noRender={noRender} out={outPath}");
            swFail.Close();
            return;
        }
        if (a.Length > 0 && a[0] == "members")
        {
            var asm0 = typeof(UObject).Assembly;
            foreach (var t in asm0.GetTypes().Where(x => x.FullName != null && x.FullName.Contains(a[1], StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("TYPE " + t.FullName + " base=" + t.BaseType?.FullName + " ifaces=" + string.Join(",", t.GetInterfaces().Select(i => i.Name)));
                foreach (var f in t.GetFields(F)) if (!f.IsStatic) Console.WriteLine("  FIELD " + f.FieldType.Name + " " + f.Name);
                foreach (var pp in t.GetProperties(F)) Console.WriteLine("  PROP " + pp.PropertyType.Name + " " + pp.Name + " get=" + (pp.GetMethod != null));
                foreach (var m in t.GetMethods(F)) if (m.DeclaringType == t && !m.IsSpecialName) Console.WriteLine("  METHOD " + m);
            }
            return;
        }
        string root = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root)) root = GAME;
        MountAll(root);
        bool direct = Environment.GetEnvironmentVariable("WALK_DIRECT") == "1";
        if (!direct) NeutralizeContainerHeaders();
        // 挂载阶段用 UE5_4 才能批量挂上容器；加载资产时切到 SilverPalace 枚举以启用该游戏专属的字段偏移
        var lg = Environment.GetEnvironmentVariable("WALK_LOAD_GAME");
        if (!string.IsNullOrEmpty(lg)) provider.Versions.Game = (EGame)Enum.Parse(typeof(EGame), lg);
        if (a.Length == 0) { Console.WriteLine("sm <fileSubstring> [maxProps]"); return; }
        if (a[0] == "types")
        {
            string filt = a.Length > 1 ? a[1] : "StaticMesh";
            var asm = typeof(UObject).Assembly;
            foreach (var t in asm.GetTypes().Where(x => x.FullName != null && x.FullName.Contains(filt, StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("TYPE " + t.FullName);
                if (a.Length > 2)
                    foreach (var m in t.GetMembers(F)) Console.WriteLine("   " + m.MemberType + " " + m);
            }
            return;
        }
        if (a[0] == "mesh")
        {
            string q = a[1];
            GameFile gf = null;
            foreach (var k in provider.Files.Keys.Where(k => k.Contains(q, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).Take(20))
            {
                var cand = provider.Files[k];
                if (cand != null && cand.Size > 0 && (gf == null || cand.Size > gf.Size)) gf = cand;
            }
            if (gf == null) { Console.WriteLine("[no match] " + q); return; }
            Console.WriteLine($"[file] {gf.Path} size={gf.Size}");
            try
            {
                IPackage pkg = direct ? provider.LoadPackage(gf) : (IPackage)LoadZen(gf);
                Console.WriteLine($"PackageFlags={pkg.Summary.PackageFlags} FileVersionUE={pkg.Summary.FileVersionUE} CustomVersions={(pkg.Summary.CustomVersionContainer != null ? "yes" : "no")} Ver={((FArchive)null)==null}");
                foreach (var ex in pkg.GetExports())
                {
                    if (ex is UStaticMesh sm)
                    {
                        Console.WriteLine($"STATICMESH {sm.Name} bCooked={sm.bCooked} LODForCollision={sm.LODForCollision}");
                        try
                        {
                            var rd = sm.RenderData;
                            if (rd != null)
                            {
                                var b = rd.Bounds;
                                Console.WriteLine($"  RenderBounds Origin=({b.Origin.X},{b.Origin.Y},{b.Origin.Z}) Extent=({b.BoxExtent.X},{b.BoxExtent.Y},{b.BoxExtent.Z}) SphereR={b.SphereRadius} LODs={rd.LODs?.Length}");
                                if (rd.LODs != null && rd.LODs.Length > 0)
                                {
                                    var l0 = rd.LODs[0];
                                    Console.WriteLine($"  LOD0 NumVertices={l0.NumVertices} SourceMeshBounds origin=({l0.SourceMeshBounds.Origin.X},{l0.SourceMeshBounds.Origin.Y},{l0.SourceMeshBounds.Origin.Z}) extent=({l0.SourceMeshBounds.BoxExtent.X},{l0.SourceMeshBounds.BoxExtent.Y},{l0.SourceMeshBounds.BoxExtent.Z})");
                                }
                            }
                            else Console.WriteLine("  RenderData=null");
                        }
                        catch (Exception e3) { Console.WriteLine("  RenderData ERR: " + (e3.InnerException ?? e3).Message); }
                        Console.WriteLine($"  StaticMaterials={sm.StaticMaterials?.Length} Sockets={sm.Sockets?.Length}");
                    }
                    else if (ex is UBodySetup bs)
                    {
                        Console.WriteLine($"BODY {bs.Name} TraceFlag={bs.CollisionTraceFlag}");
                        var ag = bs.AggGeom;
                        if (ag == null) { Console.WriteLine("  AggGeom=null"); continue; }
                        Console.WriteLine($"  counts boxes={ag.BoxElems?.Length} sph={ag.SphereElems?.Length} sphyl={ag.SphylElems?.Length} convex={ag.ConvexElems?.Length} taper={ag.TaperedCapsuleElems?.Length}");
                        if (ag.BoxElems != null) foreach (var bx in ag.BoxElems)
                            Console.WriteLine($"   BOX center=({bx.Center.X},{bx.Center.Y},{bx.Center.Z}) rot=({bx.Rotation.Pitch},{bx.Rotation.Yaw},{bx.Rotation.Roll}) size=({bx.X},{bx.Y},{bx.Z})");
                        if (ag.SphereElems != null) foreach (var sp in ag.SphereElems)
                            Console.WriteLine($"   SPH center=({sp.Center.X},{sp.Center.Y},{sp.Center.Z}) r={sp.Radius}");
                        if (ag.SphylElems != null) foreach (var sy in ag.SphylElems)
                            Console.WriteLine($"   SPHYL center=({sy.Center.X},{sy.Center.Y},{sy.Center.Z}) rot=({sy.Rotation.Pitch},{sy.Rotation.Yaw},{sy.Rotation.Roll}) r={sy.Radius} len={sy.Length}");
                        if (ag.ConvexElems != null) foreach (var cv in ag.ConvexElems)
                        {
                            int vc = cv.VertexData?.Length ?? 0;
                            float mnx = float.MaxValue, mny = float.MaxValue, mnz = float.MaxValue, mxx = float.MinValue, mxy = float.MinValue, mxz = float.MinValue;
                            if (cv.VertexData != null) foreach (var v in cv.VertexData) { mnx = Math.Min(mnx, v.X); mny = Math.Min(mny, v.Y); mnz = Math.Min(mnz, v.Z); mxx = Math.Max(mxx, v.X); mxy = Math.Max(mxy, v.Y); mxz = Math.Max(mxz, v.Z); }
                            Console.WriteLine($"   CONVEX verts={vc} idx={cv.IndexData?.Length} min=({mnx},{mny},{mnz}) max=({mxx},{mxy},{mxz}) elemBox=({cv.ElemBox.Min.X},{cv.ElemBox.Min.Y},{cv.ElemBox.Min.Z})-({cv.ElemBox.Max.X},{cv.ElemBox.Max.Y},{cv.ElemBox.Max.Z})");
                        }
                        if (ag.TaperedCapsuleElems != null) Console.WriteLine($"   TAPER count={ag.TaperedCapsuleElems.Length}");
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("[ERR] " + (ex.InnerException ?? ex)); }
            return;
        }
        if (a[0] == "sm" || a[0] == "smfile")
        {
            string q = a[1]; int maxProps = a.Length > 2 ? int.Parse(a[2]) : 80;
            GameFile gf = null;
            if (a[0] == "smfile")
            {
                // loose file outside provider: construct reader directly, reuse a real GameFile for provider paths? not supported yet
                Console.WriteLine("smfile not implemented"); return;
            }
            else
            {
                var hitKeys = provider.Files.Keys.Where(k => k.Contains(q, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).Take(20).ToList();
                foreach (var k in hitKeys)
                {
                    var cand = provider.Files[k];
                    if (cand != null && cand.Size > 0 && (gf == null || cand.Size > gf.Size)) gf = cand;
                }
                if (gf == null) { Console.WriteLine("[no match] " + q); return; }
            }
            Console.WriteLine($"[file] {gf.Path} size={gf.Size} type={gf.GetType().Name}");
            try
            {
                IPackage pkg = LoadZen(gf);
                Console.WriteLine($"[pkg] exports={pkg.ExportMapLength} imports={pkg.ImportMapLength} can={pkg.CanDeserialize} name={pkg.Name}");
                int n = 0;
                foreach (var ex in pkg.GetExports())
                {
                    n++;
                    Console.WriteLine($"EXP {n}: {ex.ExportType} | {ex.Name} | {ex.GetType().FullName}");
                    var props = ex.Properties; int pc = 0;
                    foreach (var pr in props)
                    {
                        pc++;
                        Console.WriteLine($"    PROP {pr.Name} : {pr.PropertyType} size={pr.Size}");
                        if (pc <= 0) continue;
                        if (maxProps > 0 && (pr.Name.ToString().Contains("Bounds") || pr.Name.ToString().Contains("Body") || pr.Name.ToString().Contains("Collision") || pr.Name.ToString().Contains("Geom") || pr.Name.ToString().Contains("Elems") || pr.Name.ToString().Contains("Trac")))
                        {
                            try { Console.WriteLine("       => " + Dump(pr, 5)); } catch (Exception e2) { Console.WriteLine("       dump err " + e2.Message); }
                        }
                    }
                    Console.WriteLine($"    [props total] {pc}");
                }
                Console.WriteLine("[done]");
            }
            catch (Exception ex) { Console.WriteLine("[ERR] " + (ex.InnerException ?? ex)); }
        }
    }
}