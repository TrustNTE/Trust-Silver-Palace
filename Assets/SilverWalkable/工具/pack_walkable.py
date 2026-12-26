import json, os, gzip, collections, time, shutil

WS = r"C:\Users\Administrator\AppData\Local\Doubao\User Data\Default\.doubao\agent_mode\workspace\.sessions\38461613384964610\agents\m_0cwrF7AZXNT"
OUT = os.path.join(WS, "pack_out")
SRC_COLLISION = r"E:\TrustSP\jiebao\ArtRes静态网格_全量解包\04_静态网格碰撞与包围盒.jsonl"
os.makedirs(OUT, exist_ok=True)

PREFIX = "SilverPalace/Content/Maps/WP/"

def norm_p(p):
    if not p:
        return p
    if p.startswith(PREFIX):
        p = p[len(PREFIX):]
    if p.endswith(".umap"):
        p = p[:-5]
    return p

def rnd(v, n=2):
    if isinstance(v, (int, float)) and not isinstance(v, bool):
        return round(float(v), n)
    if isinstance(v, list):
        return [rnd(x, n) for x in v]
    return v

def round_tf(t):
    return [rnd(x) for x in t]

def round_bounds(b):
    return [rnd(x) for x in b]

CE_MAP = {
    "ECollisionEnabled::QueryAndPhysics": "QueryAndPhysics",
    "ECollisionEnabled::QueryOnly": "QueryOnly",
    "ECollisionEnabled::NoCollision": "NoCollision",
}

def pack_fastgeo(raw_name, out_name):
    src = os.path.join(WS, raw_name)
    dst = os.path.join(OUT, out_name)
    stats = collections.Counter()
    prof = collections.Counter()
    ce = collections.Counter()
    meshc = collections.Counter()
    unresolved = 0
    mn = [1e18] * 3
    mx = [-1e18] * 3
    cells = set()
    with open(src, "r", encoding="utf-8") as fi, gzip.open(dst, "wt", encoding="utf-8", compresslevel=6) as fo:
        for l in fi:
            r = json.loads(l)
            k = r.get("k")
            if k == "fgerr":
                stats["fgerr"] += 1
                continue
            stats[k] += 1
            cells.add(r["p"])
            m = r.get("m")
            mp = r.get("mp")
            if not m or m == "None":
                m = None
            if mp and mp.startswith("raw:"):
                mp = None
            if m is None:
                unresolved += 1
            meshc[m] += 1
            prof[r.get("prof")] += 1
            ce[CE_MAP.get(r.get("ce"), r.get("ce"))] += 1
            wb = r["wb"]
            for i in range(3):
                mn[i] = min(mn[i], wb[i] - wb[i + 3])
                mx[i] = max(mx[i], wb[i] + wb[i + 3])
            o = collections.OrderedDict()
            o["k"] = "smc" if k == "fgsmc" else "ism"
            o["p"] = norm_p(r["p"])
            o["n"] = r.get("n")
            o["an"] = r.get("an")
            o["m"] = m
            o["mp"] = mp
            o["t"] = round_tf(r["t"])
            o["lb"] = round_bounds(r["lb"])
            o["wb"] = round_bounds(r["wb"])
            o["vis"] = bool(r.get("vis"))
            o["prof"] = r.get("prof")
            o["ce"] = CE_MAP.get(r.get("ce"), r.get("ce"))
            if r.get("sim") is not None:
                o["sim"] = r.get("sim") == "1"
            if o["k"] == "ism":
                o["ic"] = r.get("ic")
                o["insts"] = [round_tf(t) for t in (r.get("insts") or [])]
                stats["instances"] += len(r.get("insts") or [])
            fo.write(json.dumps(o, ensure_ascii=False, separators=(",", ":")))
            fo.write("\n")
    print(f"[fg] {raw_name} -> {out_name}: {dict(stats)} cells={len(cells)} raw={os.path.getsize(src)/1048576:.1f}MB gz={os.path.getsize(dst)/1048576:.2f}MB")
    return {
        "文件": out_name,
        "记录": dict(stats),
        "涉及单元或关卡数": len(cells),
        "碰撞配置分布": dict(prof.most_common()),
        "碰撞启用分布": dict(ce.most_common()),
        "唯一网格数": len(meshc),
        "无网格名记录数": unresolved,
        "世界包围盒范围": {"最小": [round(x, 1) for x in mn], "最大": [round(x, 1) for x in mx]},
    }

KEEP_SMC = ["n", "m", "mp", "t", "o", "on", "ol", "att"]
KEEP_ISM = ["n", "m", "mp", "t", "o", "on", "ic", "insts"]

def pack_placements(raw_name, out_name):
    src = os.path.join(WS, raw_name)
    dst = os.path.join(OUT, out_name)
    stats = collections.Counter()
    with open(src, "r", encoding="utf-8") as fi, gzip.open(dst, "wt", encoding="utf-8", compresslevel=6) as fo:
        for l in fi:
            r = json.loads(l)
            k = r.get("k")
            if k in ("fginfo", "pkgerr"):
                stats[k] += 1
                continue
            stats[k] += 1
            o = collections.OrderedDict()
            o["k"] = k
            o["p"] = norm_p(r.get("p"))
            if k in ("smc", "ism"):
                keys = KEEP_SMC if k == "smc" else KEEP_ISM
                for f in keys:
                    if f not in r:
                        continue
                    v = r[f]
                    if f in ("t",):
                        v = round_tf(v)
                    elif f == "insts":
                        v = [round_tf(x) for x in v]
                        stats["instances"] += len(v)
                    elif f == "m" and (v is None or v == "None"):
                        v = None
                    if v in (None, "", []):
                        continue
                    o[f] = v
            else:
                for f, v in r.items():
                    if f in ("k", "p", "e"):
                        continue
                    if f == "t":
                        v = round_tf(v)
                    o[f] = v
            fo.write(json.dumps(o, ensure_ascii=False, separators=(",", ":")))
            fo.write("\n")
    print(f"[pl] {raw_name} -> {out_name}: {dict(stats)} raw={os.path.getsize(src)/1048576:.1f}MB gz={os.path.getsize(dst)/1048576:.2f}MB")
    return {"文件": out_name, "记录": dict(stats)}

summary = {"说明": "《白银之城》SilverPalace 解包数据清单与统计；坐标单位为厘米，世界变换 t=[x,y,z,qx,qy,qz,qw,sx,sy,sz]", "数据集": []}

# 01 静态网格碰撞（保留原字段，仅压缩）
dst01 = os.path.join(OUT, "01_静态网格_包围盒与简单碰撞.jsonl.gz")
cnt = 0; ok = 0; withbody = 0
with open(SRC_COLLISION, "rb") as fi, gzip.open(dst01, "wb", compresslevel=6) as fo:
    shutil.copyfileobj(fi, fo, 1024 * 1024)
with gzip.open(dst01, "rt", encoding="utf-8") as fi:
    for l in fi:
        r = json.loads(l); cnt += 1
        if r.get("err"):
            continue
        ok += 1
        if any(r.get(k) for k in ("boxes", "spheres", "sphyls", "convex")):
            withbody += 1
print(f"[sm] 01: rows={cnt} ok={ok} withSimple={withbody} gz={os.path.getsize(dst01)/1048576:.2f}MB")
summary["数据集"].append({"文件": "01_静态网格_包围盒与简单碰撞.jsonl.gz", "记录": {"总行数": cnt, "成功": ok, "含简单碰撞": withbody, "无简单碰撞或失败": cnt - withbody}})

summary["数据集"].append(pack_placements("placements_sp_ow_main.jsonl", "02_关卡摆放_SP_OW_Main持久.jsonl.gz"))
summary["数据集"].append(pack_placements("placements_sp_ow_p_cells.jsonl", "03_关卡摆放_主城SP_OW_P单元.jsonl.gz"))
summary["数据集"].append(pack_placements("placements_sp_ow_main_cells.jsonl", "04_关卡摆放_SP_OW_Main单元.jsonl.gz"))
summary["数据集"].append(pack_placements("placements_special.jsonl", "05_关卡摆放_独立副本.jsonl.gz"))
summary["数据集"].append(pack_fastgeo("fg_placements_sp_ow_p_cells.jsonl", "06_FastGeo_主城SP_OW_P单元.jsonl.gz"))
summary["数据集"].append(pack_fastgeo("fg_placements_sp_ow_main_cells.jsonl", "07_FastGeo_SP_OW_Main单元.jsonl.gz"))

with open(os.path.join(OUT, "00_统计摘要.json"), "w", encoding="utf-8") as f:
    json.dump(summary, f, ensure_ascii=False, indent=1)
print("pack done")