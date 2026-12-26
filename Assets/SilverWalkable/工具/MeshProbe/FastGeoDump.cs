using System.Text;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.FastGeoStreaming;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Objects.Core.Math;
using Newtonsoft.Json;

partial class MeshProbe
{
    // 从 BodyInstance 标签属性流里取单个字段的文本值（去掉枚举类型后缀）
    static string BodyRaw(FFastGeoPrimitiveComponent c, string name)
    {
        try
        {
            var p = c.BodyInstance?.Properties?.FirstOrDefault(x => x.Name.Text == name);
            if (p == null) return null;
            var t = p.Tag;
            if (t is NameProperty np) return np.Value.Text;
            if (t is BoolProperty bp) return bp.Value ? "1" : "0";
            var s = (t as FPropertyTagType)?.GenericValue?.ToString();
            if (s != null)
            {
                int k = s.IndexOf(" (", StringComparison.Ordinal);
                if (k > 0) s = s.Substring(0, k);
            }
            return s;
        }
        catch { return null; }
    }

    static double[] BoundsArr(FBoxSphereBounds b) => new[]
    {
        R3d(b.Origin.X), R3d(b.Origin.Y), R3d(b.Origin.Z),
        R3d(b.BoxExtent.X), R3d(b.BoxExtent.Y), R3d(b.BoxExtent.Z),
        R3d(b.SphereRadius)
    };

    static Dictionary<string, object> FgRecord(string kind, string ptag, FFastGeoPrimitiveComponent c)
    {
        var wt = c.WorldTransform;
        var meshIdx = c.SceneProxyDesc?.StaticMeshSceneProxyDesc?.StaticMesh;
        var res = PkgPathOf(meshIdx);
        string mp = null;
        if (!string.IsNullOrEmpty(res))
        {
            int bar = res.IndexOf('|');
            mp = bar > 0 ? res.Substring(0, bar) : res;
        }
        return new Dictionary<string, object>
        {
            ["k"] = kind, ["p"] = ptag,
            ["n"] = c.SpCompName, ["an"] = c.SpActorName,
            ["t"] = T10(wt),
            ["lb"] = BoundsArr(c.LocalBounds), ["wb"] = BoundsArr(c.WorldBounds),
            ["m"] = meshIdx?.Name, ["res"] = res, ["mp"] = mp,
            ["vis"] = c.bVisible, ["dm"] = c.SpDetailMode,
            ["prof"] = BodyRaw(c, "CollisionProfileName"),
            ["ce"] = BodyRaw(c, "CollisionEnabled"),
            ["sim"] = BodyRaw(c, "bSimulatePhysics")
        };
    }

    static void DumpFastGeo(IPackage pkg, StreamWriter sw, string ptag, ref int cont, ref int smc, ref int ism, ref int inst)
    {
        int n = pkg.ExportsLazy.Length;
        for (int i = 0; i < n; i++)
        {
            UObject o;
            try { o = pkg.ExportsLazy[i].Value; } catch { continue; }
            if (o is not UFastGeoContainer fg) continue;
            var clusters = fg.ComponentClusters;
            if (clusters == null || clusters.Length == 0) continue;
            cont++;
            foreach (var cl in clusters)
            {
                foreach (var c in cl.StaticMeshComponents ?? [])
                {
                    var rec = FgRecord("fgsmc", ptag, c);
                    rec["cg"] = cl.Name;
                    sw.WriteLine(JsonConvert.SerializeObject(rec));
                    smc++;
                }
                foreach (var c in cl.InstancedStaticMeshComponents ?? [])
                {
                    var rec = FgRecord("fgism", ptag, c);
                    rec["cg"] = cl.Name;
                    var wt = c.WorldTransform;
                    var insts = new List<double[]>();
                    if (c.PerInstanceSMData != null)
                        foreach (var d in c.PerInstanceSMData) insts.Add(T10(d.TransformData * wt));
                    rec["ic"] = insts.Count;
                    rec["insts"] = insts;
                    sw.WriteLine(JsonConvert.SerializeObject(rec));
                    ism++; inst += insts.Count;
                }
            }
        }
    }

    // fastgeobatch <umap 键筛选串> <outJsonl> [skipKeySubstr]：批量解析 FastGeo 容器里的摆放数据
    public static void FastGeoBatch(string[] a)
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
        Console.WriteLine($"[fgb] filter={filter} files={files.Count} limit={max} skip={skip}");
        using var sw = new StreamWriter(outPath, false, new UTF8Encoding(false));
        int ok = 0, fail = 0, cont = 0, smc = 0, ism = 0, inst = 0;
        var t0 = DateTime.Now;
        foreach (var f in files)
        {
            if (ok + fail >= max) break;
            try
            {
                if (!provider.Files.TryGetValue(f, out var gf) || gf == null || gf.Size == 0)
                {
                    sw.WriteLine(JsonConvert.SerializeObject(new Dictionary<string, object> { ["p"] = f, ["k"] = "fgerr", ["err"] = "not-found" }));
                    fail++; continue;
                }
                var pkg = provider.LoadPackage(gf);
                DumpFastGeo(pkg, sw, f, ref cont, ref smc, ref ism, ref inst);
                ok++;
            }
            catch (Exception ex)
            {
                var ie = ex.InnerException ?? ex;
                sw.WriteLine(JsonConvert.SerializeObject(new Dictionary<string, object> { ["p"] = f, ["k"] = "fgerr", ["err"] = ie.GetType().Name + ": " + ie.Message }));
                fail++;
                Console.WriteLine($"[fgb] ERR {f} :: {ie.GetType().Name}: {ie.Message}");
            }
            if ((ok + fail) % 200 == 0)
                Console.WriteLine($"[fgb] done={ok + fail}/{files.Count} ok={ok} fail={fail} fg={cont} smc={smc} ism={ism} inst={inst} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s");
        }
        sw.Close();
        Console.WriteLine($"[fgb DONE] ok={ok} fail={fail} fgContainers={cont} smc={smc} ism={ism} instances={inst} elapsed={(int)(DateTime.Now - t0).TotalSeconds}s out={outPath} bytes={new FileInfo(outPath).Length}");
    }
}