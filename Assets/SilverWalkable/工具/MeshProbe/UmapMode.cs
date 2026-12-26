using System.Reflection;
using System.Text;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Actor;
using CUE4Parse.UE4.Assets.Exports.Component;
using CUE4Parse.UE4.Assets.Exports.Component.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;

partial class MeshProbe
{
    static string F3(FVector v) => $"({v.X:0.##},{v.Y:0.##},{v.Z:0.##})";

    // 摘要打印一个属性值（对象引用给包内索引+名字，数组给前若干项）
    static string PropSummary(FPropertyTag p, int depth = 0)
    {
        var t = p.Tag;
        if (t == null) return "null";
        switch (t)
        {
            case ObjectProperty op:
                return $"obj#{op.Value?.Index}({op.Value?.Name})";
            case SoftObjectProperty sp:
                return $"soft({sp.Value.AssetPathName.Text}|{sp.Value.SubPathString})";
            case ArrayProperty ap:
                {
                    var arr = ap.Value; if (arr == null) return "arr:null";
                    var items = arr.Properties;
                    if (items == null || items.Count == 0) return $"arr[{arr.InnerType}] len=0";
                    var parts = new List<string>(); int c = 0;
                    foreach (var it in items)
                    {
                        if (c++ >= 10) { parts.Add("...len=" + items.Count); break; }
                        parts.Add(it switch
                        {
                            null => "null",
                            ObjectProperty o2 => "obj#" + o2.Value?.Index + "(" + o2.Value?.Name + ")",
                            IntProperty i2 => i2.Value.ToString(),
                            FloatProperty f2 => f2.Value.ToString("0.###"),
                            DoubleProperty d2 => d2.Value.ToString("0.###"),
                            NameProperty n2 => n2.Value.Text,
                            StrProperty s2 => s2.Value,
                            SoftObjectProperty so => "soft(" + so.Value.AssetPathName.Text + ")",
                            StructProperty st2 => "struct(" + (st2.Value?.StructType is FStructFallback fb2 ? string.Join(",", fb2.Properties.Take(8).Select(q => q.Name.Text + "=" + PropSummary(q, depth + 1))) : st2.Value?.StructType?.GetType().Name ?? "?") + ")",
                            _ => it.GetType().Name
                        });
                    }
                    return $"arr[{arr.InnerType}]{{{string.Join(",", parts)}}}";
                }
            case StructProperty st:
                {
                    var v = st.Value?.StructType;
                    if (v is FStructFallback fb)
                        return "struct{" + string.Join(",", fb.Properties.Take(16).Select(q => q.Name.Text + "=" + PropSummary(q, depth + 1))) + "}";
                    return "struct:" + (v?.ToString() ?? "null");
                }
            case MapProperty:
                return "map";
            default:
                try { var gv = (t as FPropertyTagType)?.GenericValue; return gv?.ToString() ?? t.GetType().Name; } catch { return t.GetType().Name; }
        }
    }

    // 打印匹配的 Actor/导出对象的全部属性（用于确认自定义类如 SPInstancedActor / BP_* 的结构）
    public static void ActorDump(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string key = a[1], filter = a[2];
        int max = a.Length > 3 ? int.Parse(a[3]) : 8;
        var cands = provider.Files.Keys.Where(k => k.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 && k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Length).ToList();
        if (cands.Count == 0) { Console.WriteLine("[ad] no umap"); return; }
        provider.Files.TryGetValue(cands[0], out var gf);
        var pkg = provider.LoadPackage(gf);
        Console.WriteLine($"[ad] {cands[0]} exports={pkg.ExportsLazy.Length}");
        int shown = 0;
        for (int i = 0; i < pkg.ExportsLazy.Length && shown < max; i++)
        {
            UObject o;
            try { o = pkg.ExportsLazy[i].Value; } catch (Exception ex) { if (filter == "*") Console.WriteLine($"[ad] export {i} ERR {(ex.InnerException ?? ex).Message}"); continue; }
            if (o == null) continue;
            var tn = o.GetType().Name;
            var lbl = (o as AActor)?.ActorLabel;
            bool match = string.Equals(filter, "*", StringComparison.Ordinal) || tn.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || o.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || (lbl != null && lbl.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
            if (!match) continue;
            shown++;
            Console.WriteLine($"[{i}] {tn} name={o.Name} label={lbl}");
            if (o is AActor && o.Properties.Count == 0) Console.WriteLine("    (props in template?)");
            foreach (var p in o.Properties)
            {
                string s;
                try { s = PropSummary(p); } catch (Exception ex) { s = "ERR " + ex.Message; }
                if (s.Length > 420) s = s.Substring(0, 420) + "…";
                Console.WriteLine($"    {p.Name.Text} [{p.PropertyType.Text}] = {s}");
            }
        }
    }
    static string R3(FRotator r) => $"({r.Pitch:0.##},{r.Yaw:0.##},{r.Roll:0.##})";
    static string S3(FVector v) => $"({v.X:0.###},{v.Y:0.###},{v.Z:0.###})";

    public static void FastGeoInfo(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string key = a[1];
        int maxComp = a.Length > 2 ? int.Parse(a[2]) : 4;
        var cands = provider.Files.Keys.Where(k => k.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 && k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Length).ToList();
        if (cands.Count == 0) { Console.WriteLine("[fg] no umap"); return; }
        string target = cands[0];
        Console.WriteLine("[fg] target " + target);
        provider.Files.TryGetValue(target, out var gf);
        var pkg = provider.LoadPackage(gf);
        Console.WriteLine($"[fg] exports={pkg.ExportsLazy.Length}");
        for (int i = 0; i < pkg.ExportsLazy.Length; i++)
        {
            UObject o;
            try { o = pkg.ExportsLazy[i].Value; } catch (Exception ex) { Console.WriteLine($"[fg] export {i} ERR {ex.GetType().Name}: {(ex.InnerException ?? ex).Message}"); continue; }
            if (o is not UFastGeoContainer fg) continue;
            Console.WriteLine($"[fg] container {fg.Name} assets={fg.Assets?.Length} clusters={fg.ComponentClusters?.Length}");
            if (fg.Assets != null)
            {
                for (int ai = 0; ai < Math.Min(fg.Assets.Length, 12); ai++)
                    Console.WriteLine($"   asset[{ai}] idx={fg.Assets[ai]?.Index} name={fg.Assets[ai]?.Name} resolved={PkgPathOf(fg.Assets[ai])}");
            }
            int shown = 0, totSmc = 0, totIsm = 0, totInst = 0;
            foreach (var cl in fg.ComponentClusters ?? [])
            {
                int sc = cl.StaticMeshComponents?.Length ?? 0, ic = cl.InstancedStaticMeshComponents?.Length ?? 0;
                totSmc += sc; totIsm += ic;
                int inst = 0; if (cl.InstancedStaticMeshComponents != null) foreach (var x in cl.InstancedStaticMeshComponents) inst += x.PerInstanceSMData?.Length ?? 0;
                totInst += inst;
                Console.WriteLine($"  cluster '{cl.Name}' idx={cl.ComponentClusterIndex} smc={sc} ism={ic} inst={inst}");
                foreach (var c in cl.StaticMeshComponents ?? [])
                {
                    if (shown++ >= maxComp) continue;
                    var wt = c.WorldTransform; var wr = wt.Rotation.Rotator();
                    Console.WriteLine($"    SMC[{c.ComponentIndex}] wloc={F3(wt.Translation)} wrotP/Y/R={R3(wr)} wscl={S3(wt.Scale3D)} vis={c.bVisible} meshIdx={c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh?.Index} mesh={c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh?.Name} resolved={PkgPathOf(c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh)}");
                    Console.WriteLine($"        lb={F3(c.LocalBounds.Origin)}/{F3(c.LocalBounds.BoxExtent)} wb={F3(c.WorldBounds.Origin)}/{F3(c.WorldBounds.BoxExtent)} bodyProps={string.Join(",", c.BodyInstance?.Properties?.Select(p => p.Name.Text) ?? [])}");
                }
                foreach (var c in cl.InstancedStaticMeshComponents ?? [])
                {
                    int cnt = c.PerInstanceSMData?.Length ?? 0;
                    if (shown++ >= maxComp) continue;
                    var wt = c.WorldTransform; var wr = wt.Rotation.Rotator();
                    Console.WriteLine($"    ISM[{c.ComponentIndex}] wloc={F3(wt.Translation)} wrotP/Y/R={R3(wr)} wscl={S3(wt.Scale3D)} vis={c.bVisible} meshIdx={c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh?.Index} mesh={c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh?.Name} resolved={PkgPathOf(c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh)} instances={cnt}");
                    for (int k = 0; k < Math.Min(cnt, 3); k++)
                    {
                        var it = c.PerInstanceSMData[k].TransformData; var ir = it.Rotation.Rotator();
                        Console.WriteLine($"        inst[{k}] loc={F3(it.Translation)} rotP/Y/R={R3(ir)} scl={S3(it.Scale3D)}");
                    }
                }
            }
            Console.WriteLine($"[fg] TOTAL clusters={fg.ComponentClusters?.Length} smc={totSmc} ism={totIsm} instances={totInst}");
        }
    }

    // 取 FPackageIndex 指向对象的包名/对象名（不触发外部包加载）
    static string PkgPathOf(FPackageIndex idx)
    {
        if (idx == null || idx.IsNull) return null;
        try
        {
            var ro = idx.ResolvedObject;
            if (ro != null)
            {
                var path = ro.GetPathName();
                var p = ro.Package?.Name;
                if (!string.IsNullOrEmpty(p)) return p + "|" + path;
                return path;
            }
        }
        catch { }
        return "raw:" + idx.Name;
    }

    // 沿 AttachParent 链累乘相对变换得到组件世界变换
    public static CUE4Parse.UE4.Objects.Core.Math.FTransform ResolveWorld(USceneComponent c)
    {
        var t = c.GetRelativeTransform();
        var parent = c.GetAttachParent();
        int guard = 0;
        while (parent != null && guard++ < 32)
        {
            t = t * parent.GetRelativeTransform();
            parent = parent.GetAttachParent();
        }
        return t;
    }

    // 抽样调查一批 umap（世界分区块）：导出类型分布 + FastGeo 组件簇/实例数
    public static void CellSurvey(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string filter = a[1], outPath = a[2];
        int stride = a.Length > 3 ? int.Parse(a[3]) : 1;
        int limit = a.Length > 4 ? int.Parse(a[4]) : int.MaxValue;
        var files = provider.Files.Keys.Where(k => k.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 && k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Console.WriteLine($"[survey] matched={files.Count} stride={stride} limit={limit}");
        using var sw = new StreamWriter(outPath, false, new UTF8Encoding(false));
        int done = 0, err = 0, ok = 0; var t0 = DateTime.Now;
        for (int i = 0; i < files.Count && done < limit; i += Math.Max(1, stride))
        {
            string f = files[i]; done++;
            var rec = new Dictionary<string, object>();
            rec["file"] = Path.GetFileNameWithoutExtension(f);
            rec["key"] = f;
            try
            {
                if (!provider.Files.TryGetValue(f, out var gf) || gf == null) { rec["err"] = "not-found"; sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec)); err++; continue; }
                rec["size"] = gf.Size;
                var pkg = provider.LoadPackage(gf);
                rec["exports"] = pkg.ExportsLazy.Length;
                var types = new SortedDictionary<string, int>();
                var fgs = new List<object>();
                int act = -1;
                for (int ei = 0; ei < pkg.ExportsLazy.Length; ei++)
                {
                    try
                    {
                        var o = pkg.ExportsLazy[ei].Value;
                        if (o == null) continue;
                        var tn = o.GetType().Name;
                        types[tn] = types.GetValueOrDefault(tn) + 1;
                        if (o is UFastGeoContainer fg)
                        {
                            int smc = 0, ism = 0, inst = 0, cln = 0;
                            if (fg.ComponentClusters != null)
                            {
                                cln = fg.ComponentClusters.Length;
                                foreach (var cl in fg.ComponentClusters)
                                {
                                    smc += cl.StaticMeshComponents?.Length ?? 0;
                                    if (cl.InstancedStaticMeshComponents != null) { ism += cl.InstancedStaticMeshComponents.Length; foreach (var x in cl.InstancedStaticMeshComponents) inst += x.PerInstanceSMData?.Length ?? 0; }
                                }
                            }
                            fgs.Add(new Dictionary<string, object> { ["type"] = o.GetType().Name, ["assets"] = fg.Assets?.Length ?? -1, ["clusters"] = fg.ComponentClusters == null ? -1 : cln, ["smc"] = smc, ["ism"] = ism, ["inst"] = inst });
                        }
                        else if (o is ULevel lvl) act = lvl.Actors?.Length ?? -1;
                    }
                    catch (Exception ex) { types["<ERR:" + ex.GetType().Name + ">"] = types.GetValueOrDefault("<ERR:" + ex.GetType().Name + ">") + 1; }
                }
                rec["types"] = types; rec["fg"] = fgs; rec["actors"] = act;
                ok++;
            }
            catch (Exception ex)
            {
                rec["err"] = (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message;
                err++;
            }
            sw.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(rec));
            if (done % 50 == 0) Console.WriteLine($"[survey] done={done}/{Math.Min(files.Count, limit * stride)} ok={ok} err={err} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s last={rec["file"]} ex={(rec.ContainsKey("exports") ? rec["exports"] : "-")}");
        }
        Console.WriteLine($"[survey DONE] done={done} ok={ok} err={err} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s out={outPath}");
    }

    // comptest <umap键子串> <组件名子串> ：查看某个组件的属性及其 Template 链（定位模板网格，如 BP 拆分材质的子组件）
    public static void CompTest(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        var cands = provider.Files.Keys.Where(k => k.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0 && k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).Distinct().OrderBy(x => x.Length).ToList();
        if (cands.Count == 0) { Console.WriteLine("[ct] no umap"); return; }
        provider.Files.TryGetValue(cands[0], out var gf);
        var pkg = provider.LoadPackage(gf);
        Console.WriteLine("[ct] pkg " + cands[0]);
        for (int i = 0; i < pkg.ExportsLazy.Length; i++)
        {
            UObject o;
            try { o = pkg.ExportsLazy[i].Value; } catch { continue; }
            if (o == null || o.Name.IndexOf(a[2], StringComparison.OrdinalIgnoreCase) < 0) continue;
            Console.WriteLine($"[{i}] {o.GetType().Name} {o.Name}");
            foreach (var p in o.Properties) { var s = PropSummary(p); if (s.Length > 300) s = s.Substring(0, 300); Console.WriteLine($"    {p.Name.Text} [{p.PropertyType.Text}] = {s}"); }
            if (o is UStaticMeshComponent smc)
            {
                var mi = smc.GetStaticMesh();
                Console.WriteLine($"    >> mesh={mi?.Name} resolved={PkgPathOf(mi)} isNull={mi?.IsNull}");
                try
                {
                    var tpl = o.GetOrDefault<FPackageIndex>("Template", null);
                    Console.WriteLine($"    >> Template idx={tpl?.Index} name={tpl?.Name} resolved={PkgPathOf(tpl)}");
                    if (tpl != null && !tpl.IsNull)
                    {
                        var t1 = tpl.Load<UObject>();
                        Console.WriteLine($"    >> tpl loaded {t1?.GetType().Name} {t1?.Name} pkg={t1?.Owner?.Name}");
                        if (t1 is UStaticMeshComponent ts)
                        {
                            var tm = ts.GetStaticMesh();
                            Console.WriteLine($"    >> tpl mesh={tm?.Name} resolved={PkgPathOf(tm)}");
                        }
                        if (t1 != null)
                        {
                            var tpl2 = t1.GetOrDefault<FPackageIndex>("Template", null);
                            Console.WriteLine($"    >> tpl.Template idx={tpl2?.Index} name={tpl2?.Name} resolved={PkgPathOf(tpl2)}");
                        }
                    }
                }
                catch (Exception ex) { Console.WriteLine("    >> Template ERR " + (ex.InnerException ?? ex).Message); }
            }
        }
    }

    public static void UmapInfo(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string key = a[1];
        int maxShow = a.Length > 2 ? int.Parse(a[2]) : 5;
        var cands = provider.Files.Keys.Where(k => k.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        Console.WriteLine($"[umap] candidates={cands.Count}");
        foreach (var c in cands.OrderBy(x => x.Length).Take(15)) Console.WriteLine("  cand " + c);
        var target = cands.Where(k => k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Length).FirstOrDefault() ?? cands.OrderBy(x => x.Length).FirstOrDefault();
        if (target == null) { Console.WriteLine("[umap] no file"); return; }
        Console.WriteLine("[umap] target " + target);
        provider.Files.TryGetValue(target, out var gf);
        var pkg = provider.LoadPackage(gf);
        Console.WriteLine($"[umap] pkgtype={pkg.GetType().Name} exports={pkg.ExportsLazy.Length} imports={pkg.ImportMapLength} pkgName={pkg.Name}");
        var counts = new SortedDictionary<string, int>();
        int errs = 0;
        var levelObjs = new List<ULevel>();
        var smcs = new List<UStaticMeshComponent>();
        var lis = new List<UObject>();
        for (int i = 0; i < pkg.ExportsLazy.Length; i++)
        {
            try
            {
                var o = pkg.ExportsLazy[i].Value;
                if (o == null) continue;
                var tn = o.GetType().Name;
                counts[tn] = counts.GetValueOrDefault(tn) + 1;
                if (o is ULevel lvl) levelObjs.Add(lvl);
                else if (o is UStaticMeshComponent smc) smcs.Add(smc);
                else if (tn.Contains("LevelInstance")) lis.Add(o);
            }
            catch (Exception ex) { errs++; if (errs <= 12) Console.WriteLine($"[err idx={i}] {ex.GetType().Name}: {(ex.InnerException ?? ex).Message}"); }
        }
        Console.WriteLine($"[umap] errors={errs} types={counts.Count}");
        foreach (var kv in counts.OrderByDescending(k => k.Value).Take(40)) Console.WriteLine($"  type {kv.Value,6} {kv.Key}");
        foreach (var lvl in levelObjs)
        {
            Console.WriteLine($"[level] {lvl.Name} actors={lvl.Actors?.Length ?? -1}");
            if (lvl.Actors != null)
            {
                var ac = new SortedDictionary<string, int>();
                foreach (var ai in lvl.Actors)
                {
                    if (ai == null || ai.IsNull) { ac["<null>"] = ac.GetValueOrDefault("<null>") + 1; continue; }
                    string cn = "?";
                    try { cn = ai.ResolvedObject?.Class?.Name.Text ?? "?"; } catch { }
                    ac[cn] = ac.GetValueOrDefault(cn) + 1;
                }
                foreach (var kv in ac.OrderByDescending(k => k.Value).Take(30)) Console.WriteLine($"    actor {kv.Value,6} {kv.Key}");
            }
        }
        Console.WriteLine($"[smc] count={smcs.Count}");
        int sh = 0;
        foreach (var s in smcs)
        {
            if (sh >= maxShow) break; sh++;
            try
            {
                var mi = s.GetStaticMesh();
                var wt = ResolveWorld(s);
                var wr = wt.Rotation.Rotator();
                Console.WriteLine($"  smc {s.Name} meshIdx={(mi?.Index ?? 0)} meshName={mi?.Name} resolved={PkgPathOf(mi)} attach={(s.AttachParent?.Name ?? "-")}");
                Console.WriteLine($"     world loc=({wt.Translation.X:0.##},{wt.Translation.Y:0.##},{wt.Translation.Z:0.##}) rot(P,Y,R)=({wr.Pitch:0.##},{wr.Yaw:0.##},{wr.Roll:0.##}) scl=({wt.Scale3D.X:0.###},{wt.Scale3D.Y:0.###},{wt.Scale3D.Z:0.###})");
                Console.WriteLine($"     props: {string.Join(",", s.Properties.Select(p => p.Name.Text + ":" + p.PropertyType.Text))}");
            }
            catch (Exception ex) { Console.WriteLine("  smc ERR " + (ex.InnerException ?? ex).Message); }
        }
        Console.WriteLine($"[LI] count={lis.Count}");
        int lh = 0;
        foreach (var li in lis)
        {
            if (lh >= maxShow) break; lh++;
            Console.WriteLine($"  LI {li.Name} type={li.GetType().Name} label={(li as AActor)?.ActorLabel}");
            foreach (var p in li.Properties)
            {
                try { Console.WriteLine($"       {p.Name.Text} [{p.PropertyType.Text}] = {Dump(p.Tag, 2)}"); }
                catch (Exception ex) { Console.WriteLine($"       {p.Name.Text} ERR {ex.Message}"); }
            }
        }
    }
}