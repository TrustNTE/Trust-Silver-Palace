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
using CUE4Parse.UE4.Objects.UObject;
using Newtonsoft.Json;

partial class MeshProbe
{
    static double R3d(double v) => Math.Round(v, 3);
    static double[] V3d(FVector v) => new[] { R3d(v.X), R3d(v.Y), R3d(v.Z) };
    static double[] Q4d(FQuat q) => new[] { R3d(q.X), R3d(q.Y), R3d(q.Z), R3d(q.W) };
    static double[] T10(FTransform t) => new[] { R3d(t.Translation.X), R3d(t.Translation.Y), R3d(t.Translation.Z), R3d(t.Rotation.X), R3d(t.Rotation.Y), R3d(t.Rotation.Z), R3d(t.Rotation.W), R3d(t.Scale3D.X), R3d(t.Scale3D.Y), R3d(t.Scale3D.Z) };

    static string MeshPkgOf(FPackageIndex idx)
    {
        var s = PkgPathOf(idx);
        if (string.IsNullOrEmpty(s)) return null;
        int bar = s.IndexOf('|');
        return bar > 0 ? s.Substring(0, bar) : s;
    }

    static void CollectObjRefs(FPropertyTagType t, List<int> outp, int depth)
    {
        if (t == null || depth > 6) return;
        switch (t)
        {
            case ObjectProperty op:
                if (op.Value != null && op.Value.IsExport) outp.Add(op.Value.Index);
                break;
            case ArrayProperty ap:
                if (ap.Value?.Properties != null) foreach (var it in ap.Value.Properties) CollectObjRefs(it, outp, depth + 1);
                break;
            case StructProperty sp:
                if (sp.Value?.StructType is FStructFallback fb) foreach (var p in fb.Properties) CollectObjRefs(p.Tag, outp, depth + 1);
                break;
        }
    }

    // 解析单个 umap：把 StaticMesh 组件 / ISM 实例 / LevelInstance 以 JSONL 记录追加到 sw
    public static void DumpPackagePlacements(IPackage pkg, StreamWriter sw, string ptag)
    {
        int n = pkg.ExportsLazy.Length;
        var objs = new UObject[n];
        int errs = 0;
        for (int i = 0; i < n; i++)
        {
            try { objs[i] = pkg.ExportsLazy[i].Value; } catch { errs++; }
        }
        // 组件 → 所属 Actor 映射（Actor 的属性直接引用其组件：RootComponent / BlueprintCreatedComponents / StaticMeshComponents / ISMComponents 等）
        var owner = new Dictionary<int, (string cls, string name, string label)>();
        for (int i = 0; i < n; i++)
        {
            var o = objs[i];
            if (o == null || o is USceneComponent) continue;
            bool isActor = o is AActor;
            if (!isActor && !(o.GetType().Name.StartsWith("A") || o.Name.StartsWith("SP"))) continue;
            var refs = new List<int>();
            foreach (var p in o.Properties) CollectObjRefs(p.Tag, refs, 0);
            foreach (var r in refs)
            {
                if (r <= 0 || r >= n) continue;
                var cand = (o.GetType().Name, o.Name, (o as AActor)?.ActorLabel);
                if (!owner.TryGetValue(r, out var cur) || (isActor && !cur.cls.StartsWith("A") && !cur.name.StartsWith("SP"))) owner[r] = cand;
            }
        }
        int nSmc = 0, nIsm = 0, nInst = 0, nLi = 0, nFg = 0;
        long instMax = 0; string instMaxMesh = null;
        Action<Dictionary<string, object>> emit = rec => { rec["p"] = ptag; sw.WriteLine(JsonConvert.SerializeObject(rec)); };
        for (int i = 0; i < n; i++)
        {
            var o = objs[i];
            if (o == null) continue;
            if (o is UFastGeoContainer fgc) { nFg++; continue; }
            owner.TryGetValue(i, out var ow);
            if (o is ALevelInstance li)
            {
                var rec = new Dictionary<string, object> { ["k"] = "li", ["n"] = li.Name, ["e"] = i, ["lbl"] = li.ActorLabel, ["guid"] = li.LevelInstanceActorGuid.ToString() };
                try
                {
                    var rc = li.GetOrDefault<FPackageIndex>("RootComponent");
                    if (rc != null && !rc.IsNull) { var comp = rc.Load<USceneComponent>(); if (comp != null) rec["t"] = T10(ResolveWorld(comp)); rec["rout"] = rc.Name; }
                    foreach (var p in li.Properties)
                    {
                        if (p.Name.Text == "RootComponent" || p.Name.Text == "LevelInstanceComponent") continue;
                        rec["p_" + p.Name.Text] = PropSummary(p);
                    }
                    var lic = li.GetOrDefault<FPackageIndex>("LevelInstanceComponent");
                    if (lic != null && !lic.IsNull)
                    {
                        var lico = lic.Load();
                        if (lico != null) rec["lic_props"] = string.Join("; ", lico.Properties.Select(p => p.Name.Text + "=" + PropSummary(p)));
                    }
                }
                catch (Exception ex) { rec["err"] = ex.Message; }
                emit(rec); nLi++;
                continue;
            }
            try
            {
                if (o is UInstancedStaticMeshComponent ism)
                {
                    var mi = ism.GetStaticMesh();
                    var wt = ResolveWorld(ism);
                    var insts = new List<double[]>();
                    if (ism.PerInstanceSMData != null)
                        foreach (var d in ism.PerInstanceSMData) insts.Add(T10(d.TransformData * wt));
                    var rec = new Dictionary<string, object>
                    {
                        ["k"] = "ism", ["n"] = o.Name, ["e"] = i, ["m"] = mi?.Name, ["mp"] = MeshPkgOf(mi),
                        ["t"] = T10(wt), ["o"] = ow.cls, ["on"] = ow.name, ["ol"] = ow.label,
                        ["ic"] = insts.Count, ["insts"] = insts,
                        ["tags"] = string.Join(",", o.GetOrDefault<string[]>("ComponentTags", Array.Empty<string>()) ?? Array.Empty<string>())
                    };
                    try { rec["hid"] = o.GetOrDefault<bool>("bHiddenInGame", false); } catch { }
                    emit(rec); nIsm++; nInst += insts.Count;
                    if (insts.Count > instMax) { instMax = insts.Count; instMaxMesh = mi?.Name; }
                }
                else if (o is UStaticMeshComponent smc)
                {
                    var mi = smc.GetStaticMesh();
                    var wt = ResolveWorld(smc);
                    var rec = new Dictionary<string, object>
                    {
                        ["k"] = "smc", ["n"] = o.Name, ["e"] = i, ["m"] = mi?.Name, ["mp"] = MeshPkgOf(mi),
                        ["t"] = T10(wt), ["o"] = ow.cls, ["on"] = ow.name, ["ol"] = ow.label,
                        ["att"] = smc.AttachParent?.Name,
                        ["tags"] = string.Join(",", smc.GetOrDefault<string[]>("ComponentTags", Array.Empty<string>()) ?? Array.Empty<string>())
                    };
                    try { rec["hid"] = smc.GetOrDefault<bool>("bHiddenInGame", false); } catch { }
                    emit(rec); nSmc++;
                }
                else if (o is UDynamicMeshComponent dmc)
                {
                    var wt = ResolveWorld(dmc);
                    emit(new Dictionary<string, object> { ["k"] = "dmc", ["n"] = o.Name, ["e"] = i, ["t"] = T10(wt), ["o"] = ow.cls, ["on"] = ow.name });
                }
            }
            catch (Exception ex)
            {
                emit(new Dictionary<string, object> { ["k"] = "err", ["e"] = i, ["n"] = o.Name, ["err"] = ex.GetType().Name + ": " + ex.Message });
            }
        }
        if (nFg > 0) emit(new Dictionary<string, object> { ["k"] = "fginfo", ["fg"] = nFg });
        Console.WriteLine($"[ld] pkg={pkg.Name} exports={n} loadErrs={errs} smc={nSmc} ism={nIsm} insts={nInst} li={nLi} fg={nFg} maxInst={instMax}({instMaxMesh})");
    }

    // leveldump <umap检索串> <outJsonl> [exact]
    public static void LevelDump(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string key = a[1], outPath = a[2];
        bool exact = a.Length > 3 && a[3] == "exact";
        var cands = provider.Files.Keys.Where(k => k.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0 && k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).OrderBy(x => x.Length).ToList();
        if (cands.Count == 0) { Console.WriteLine("[ld] no umap"); return; }
        string target = exact ? cands.FirstOrDefault(k => k.EndsWith(key, StringComparison.OrdinalIgnoreCase)) ?? cands[0] : cands[0];
        Console.WriteLine("[ld] target " + target);
        provider.Files.TryGetValue(target, out var gf);
        var pkg = provider.LoadPackage(gf);
        using var sw = new StreamWriter(outPath, false, new UTF8Encoding(false));
        DumpPackagePlacements(pkg, sw, target);
        sw.Close();
        Console.WriteLine("[ld] out " + outPath + " bytes=" + new FileInfo(outPath).Length);
    }

    // levelbatch <key筛选串> <outJsonl> [skipKeySubstr]  —— 批量解析所有匹配的 umap 并合并写入一个 JSONL，每条记录带 p=umap 键
    public static void LevelBatch(string[] a)
    {
        string root0 = Environment.GetEnvironmentVariable("WALK_ROOT"); if (string.IsNullOrEmpty(root0)) root0 = GAME;
        MountAll(root0);
        string filter = a[1], outPath = a[2];
        string skip = a.Length > 3 ? a[3] : null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new List<string>();
        foreach (var k in provider.Files.Keys)
        {
            if (!k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) continue;
            if (k.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (!string.IsNullOrEmpty(skip) && k.IndexOf(skip, StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (seen.Add(k)) files.Add(k);
        }
        files.Sort(StringComparer.Ordinal);
        string lim = Environment.GetEnvironmentVariable("WALK_LIMIT");
        int max = string.IsNullOrEmpty(lim) ? int.MaxValue : int.Parse(lim);
        Console.WriteLine($"[lb] filter={filter} files={files.Count} limit={max} skip={skip}");
        using var sw = new StreamWriter(outPath, false, new UTF8Encoding(false));
        int ok = 0, fail = 0; var t0 = DateTime.Now;
        foreach (var f in files)
        {
            if (ok + fail >= max) break;
            try
            {
                if (!provider.Files.TryGetValue(f, out var gf) || gf == null || gf.Size == 0) { sw.WriteLine(JsonConvert.SerializeObject(new Dictionary<string, object> { ["p"] = f, ["k"] = "pkgerr", ["err"] = "not-found" })); fail++; continue; }
                var pkg = provider.LoadPackage(gf);
                Console.Out.Flush();
                DumpPackagePlacements(pkg, sw, f);
                ok++;
            }
            catch (Exception ex)
            {
                var ie = ex.InnerException ?? ex;
                sw.WriteLine(JsonConvert.SerializeObject(new Dictionary<string, object> { ["p"] = f, ["k"] = "pkgerr", ["err"] = ie.GetType().Name + ": " + ie.Message })); fail++;
                Console.WriteLine($"[lb] ERR {f} :: {ie.GetType().Name}: {ie.Message}");
            }
            if ((ok + fail) % 200 == 0) Console.WriteLine($"[lb] done={ok + fail}/{files.Count} ok={ok} fail={fail} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s");
        }
        sw.Close();
        Console.WriteLine($"[lb DONE] ok={ok} fail={fail} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s out={outPath} bytes={new FileInfo(outPath).Length}");
    }
}