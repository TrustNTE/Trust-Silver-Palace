#!/usr/bin/env python3
"""旁路清单式增量更新发布脚本（固定引导器 + Out-of-Band Manifest 增量更新）。

每次发布做四件事：
1. 以「上一版清单」（没有清单时用上一版 Release 整包）为基线，找出本版相对上一版有变化的文件；
2. 把变化文件 + files.json 推到 CNB updates 孤儿分支（新客户端主通道）和 GitHub updates 镜像分支
   （老客户端只认 manifest_url_template + GitHub 域名白名单，保留兼容通道）；
3. 把完整 zip 与安装包 exe 上传到 CNB Release（下载页只出现这两个文件）；
4. 输出两份 files.json 的 SHA256 到 GITHUB_ENV，供 notice.json 写入 manifest_sha256。

清单里 files 始终是完整安装文件清单：未变化的文件条目复用「最后一次变化那一版」的 URL，
因此跨多个版本跳升的客户端也能按清单逐文件补齐。变化文件放 vX.Y.Z/ 目录，文件名与安装目录一致。
"""
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import urllib.parse
from pathlib import Path

import requests

# Windows 运行器默认控制台编码不是 UTF-8，日志里的中文会触发 UnicodeEncodeError，这里显式切到 UTF-8
for _stream in (sys.stdout, sys.stderr):
    try:
        _stream.reconfigure(encoding="utf-8", errors="replace")
    except Exception:  # noqa: BLE001
        pass

VERSION = os.environ["VERSION"].strip()
ZIP_SHA256 = os.environ["ZIP_SHA256"].strip().lower()
REPO = os.environ.get("REPO", "TrustNTE/Trust-Silver-Palace")
CNB_REPO = os.environ.get("CNB_REPO", "TrustNTE/TrustSP")
CNB_TOKEN = os.environ["CNB_TOKEN"].strip()
GH_TOKEN = os.environ["GH_TOKEN"].strip()
WORKSPACE = Path(os.environ.get("GITHUB_WORKSPACE") or os.getcwd())

CNB_RAW_BASE = f"https://cnb.cool/{CNB_REPO}/-/git/raw/updates"
GH_RAW_BASE = f"https://raw.githubusercontent.com/{REPO}/updates"
CNB_RELEASE_BASE = f"https://cnb.cool/{CNB_REPO}/-/releases/download"
GH_RELEASE_BASE = f"https://github.com/{REPO}/releases/download"

# 与 TrustSP.update / Program.cs 的跳过规则保持一致（目录部分只匹配第一层）
SKIP_FILE_NAMES = {"config.json", "trustsp.update.exe", "trustsp.update.pdb"}
SKIP_DIR_NAMES = {"logs", "log", "userdata", "data"}

ZIP_PATH = WORKSPACE / f"TrustSP_v{VERSION}.zip"
INSTALLER_PATH = WORKSPACE / f"TrustSP_Setup_v{VERSION}.exe"
PUBLISH_DIR = WORKSPACE / "publish"


def log(msg: str) -> None:
    print(f"[delta] {msg}", flush=True)


def run(cmd, cwd=None):
    env = os.environ.copy()
    env["GIT_TERMINAL_PROMPT"] = "0"
    proc = subprocess.run(cmd, cwd=cwd, env=env, text=True, encoding="utf-8", errors="replace", capture_output=True)
    if proc.returncode != 0:
        raise RuntimeError(f"命令失败({proc.returncode}): {cmd[0]} {cmd[1:3]}\n{proc.stdout}\n{proc.stderr}")
    return proc.stdout.strip()


def mask(text: str) -> str:
    for secret in (CNB_TOKEN, GH_TOKEN):
        if secret:
            text = text.replace(secret, "***")
    return text


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def should_skip(rel_parts) -> bool:
    if not rel_parts:
        return True
    if rel_parts[0].lower() in SKIP_DIR_NAMES:
        return True
    name = rel_parts[-1].lower()
    if name in SKIP_FILE_NAMES:
        return True
    # pdb 是调试符号，不参与增量更新（与旧版清单脚本一致）
    if name.endswith(".pdb"):
        return True
    return False


def collect_files(root: Path) -> dict:
    result = {}
    root = root.resolve()
    for p in sorted(root.rglob("*")):
        if not p.is_file():
            continue
        rel = p.relative_to(root).as_posix()
        parts = rel.split("/")
        if should_skip(parts):
            continue
        result[rel] = {"size": p.stat().st_size, "sha256": sha256_file(p)}
    return result


def parse_version(v: str):
    m = re.match(r"^v?(\d+)\.(\d+)\.(\d+)", v)
    if not m:
        return (0, 0, 0)
    return tuple(int(x) for x in m.groups())


def prepare_git_dir(target: Path, url: str, object_format: str | None = None) -> None:
    target.mkdir(parents=True, exist_ok=True)
    if object_format:
        run(["git", "init", f"--object-format={object_format}", "."], cwd=target)
    else:
        run(["git", "init", "."], cwd=target)
    # 关掉换行符转换：清单与文件必须按原始字节落库，否则下载后 SHA256 对不上
    run(["git", "config", "core.autocrlf", "false"], cwd=target)
    run(["git", "config", "core.eol", "lf"], cwd=target)
    run(["git", "config", "user.name", "TrustSP Release Bot"], cwd=target)
    run(["git", "config", "user.email", "41898282+github-actions[bot]@users.noreply.github.com"], cwd=target)
    run(["git", "remote", "add", "origin", url], cwd=target)
    run(["git", "fetch", "--depth", "1", "origin", "updates"], cwd=target)
    run(["git", "checkout", "-f", "-B", "updates", "FETCH_HEAD"], cwd=target)


def list_existing_versions(repo_dir: Path):
    versions = []
    for d in repo_dir.iterdir():
        if d.is_dir() and d.name.startswith("v") and (d / "files.json").is_file():
            versions.append(d.name)
    return sorted(versions, key=parse_version)


def find_prev_release_version():
    """从 GitHub Releases 里挑出版本号小于 VERSION 的最新一版，用于无历史清单时的基线比对。"""
    try:
        r = requests.get(
            f"https://api.github.com/repos/{REPO}/releases",
            headers={"Authorization": f"Bearer {GH_TOKEN}", "Accept": "application/vnd.github+json"},
            timeout=30,
        )
        r.raise_for_status()
        candidates = []
        for rel in r.json():
            tag = rel.get("tag_name") or ""
            if not tag.startswith("v"):
                continue
            ver = tag[1:]
            if parse_version(ver) < parse_version(VERSION):
                candidates.append(ver)
        if not candidates:
            return None
        return max(candidates, key=parse_version)
    except Exception as ex:  # noqa: BLE001
        log(f"查询历史 Release 失败：{ex}")
        return None


def download_prev_release_zip(prev_version: str, dest_dir: Path) -> dict:
    url = f"{GH_RELEASE_BASE}/v{prev_version}/TrustSP_v{prev_version}.zip"
    zip_file = dest_dir / f"prev_v{prev_version}.zip"
    log(f"无历史清单，下载上一版整包作为基线：{url}")
    with requests.get(url, stream=True, timeout=120, allow_redirects=True) as r:
        r.raise_for_status()
        with open(zip_file, "wb") as f:
            for chunk in r.iter_content(chunk_size=1024 * 1024):
                if chunk:
                    f.write(chunk)
    extract_dir = dest_dir / "extract"
    if extract_dir.exists():
        shutil.rmtree(extract_dir)
    import zipfile

    with zipfile.ZipFile(zip_file) as zf:
        zf.extractall(extract_dir)
    zip_file.unlink(missing_ok=True)
    log(f"上一版整包已解压：{extract_dir}")
    # 与历史清单分支保持一致的基线结构：path -> (size, sha256)
    return {rel: (meta["size"], meta["sha256"]) for rel, meta in collect_files(extract_dir).items()}


def main() -> int:
    if not ZIP_PATH.is_file():
        raise RuntimeError(f"缺少整包：{ZIP_PATH}")
    if not INSTALLER_PATH.is_file():
        raise RuntimeError(f"缺少安装包：{INSTALLER_PATH}")
    if not PUBLISH_DIR.is_dir():
        raise RuntimeError(f"缺少发布目录：{PUBLISH_DIR}")

    tag = f"v{VERSION}"
    work_dir = Path(tempfile.mkdtemp(prefix="trustsp_delta_"))
    log(f"工作目录：{work_dir}")

    cnb_dir = work_dir / "cnb_updates"
    gh_dir = work_dir / "gh_updates"
    prepare_git_dir(cnb_dir, os.environ.get("CNB_UPDATES_GIT_URL") or f"https://cnb:{CNB_TOKEN}@cnb.cool/{CNB_REPO}.git")
    prepare_git_dir(gh_dir, os.environ.get("GH_UPDATES_GIT_URL") or f"https://x-access-token:{GH_TOKEN}@github.com/{REPO}.git", object_format="sha256")

    new_files = collect_files(PUBLISH_DIR)
    log(f"新版本共 {len(new_files)} 个文件（已排除 pdb / 更新器本体 / 运行期数据）")

    # ---------- 读取上一版清单 / 构造基线 ----------
    existing = [v for v in list_existing_versions(cnb_dir) if v != tag]
    prev_version_dir = existing[-1] if existing else None
    prev_manifest = None
    prev_cnb_urls = {}
    prev_gh_urls = {}
    baseline = {}

    if prev_version_dir:
        prev_manifest = json.loads((cnb_dir / prev_version_dir / "files.json").read_text(encoding="utf-8"))
        for f in prev_manifest.get("files", []):
            path = f.get("path")
            if path:
                baseline[path] = (int(f.get("size", 0)), str(f.get("sha256", "")).lower())
                prev_cnb_urls[path] = f.get("url")
        gh_prev = gh_dir / prev_version_dir / "files.json"
        if gh_prev.is_file():
            gh_manifest = json.loads(gh_prev.read_text(encoding="utf-8"))
            for f in gh_manifest.get("files", []):
                if f.get("path"):
                    prev_gh_urls[f["path"]] = f.get("url")
        log(f"基线来自历史清单：{prev_version_dir}")
    else:
        prev_ver = find_prev_release_version()
        if prev_ver:
            baseline = download_prev_release_zip(prev_ver, work_dir)
            log(f"基线来自整包 v{prev_ver}：{len(baseline)} 个文件")
        else:
            log("警告：未找到上一版基线，本版所有文件都按变化处理")

    # 重跑同一版本时先清掉旧目录，保证幂等
    for repo_dir in (cnb_dir, gh_dir):
        old = repo_dir / tag
        if old.exists():
            shutil.rmtree(old)
        (repo_dir / tag).mkdir(parents=True)

    cnb_files = []
    gh_files = []
    changed = []

    def encode_rel(rel: str) -> str:
        return urllib.parse.quote(rel, safe="/")

    for rel in sorted(new_files.keys()):
        meta = new_files[rel]
        base = baseline.get(rel)
        is_changed = base is None or base[0] != meta["size"] or base[1] != meta["sha256"].lower()

        if is_changed:
            changed.append(rel)
            for repo_dir in (cnb_dir, gh_dir):
                dest = repo_dir / tag / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(PUBLISH_DIR / rel, dest)
            cnb_url = f"{CNB_RAW_BASE}/{tag}/{encode_rel(rel)}"
            gh_url = f"{GH_RAW_BASE}/{tag}/{encode_rel(rel)}"
        else:
            # 未变化文件复用最后一次变化那一版的目录 URL；首次启用清单时没有历史目录，
            # 先占位到本版目录，老客户端本地哈希一致不会请求，真缺失时会 404 并回退完整包
            cnb_url = prev_cnb_urls.get(rel) or f"{CNB_RAW_BASE}/{tag}/{encode_rel(rel)}"
            gh_url = prev_gh_urls.get(rel) or f"{GH_RAW_BASE}/{tag}/{encode_rel(rel)}"

        cnb_files.append({
            "path": rel,
            "size": meta["size"],
            "sha256": meta["sha256"].lower(),
            "url": cnb_url,
        })
        gh_files.append({
            "path": rel,
            "size": meta["size"],
            "sha256": meta["sha256"].lower(),
            "url": gh_url,
        })

    zip_size = ZIP_PATH.stat().st_size
    cnb_manifest = {
        "version": VERSION,
        "full": {
            "url": f"{CNB_RELEASE_BASE}/{tag}/TrustSP_v{VERSION}.zip",
            "sha256": ZIP_SHA256,
            "size": zip_size,
        },
        "files": cnb_files,
    }
    gh_manifest = {
        "version": VERSION,
        "full": {
            "url": f"{GH_RELEASE_BASE}/{tag}/TrustSP_v{VERSION}.zip",
            "sha256": ZIP_SHA256,
            "size": zip_size,
        },
        "files": gh_files,
    }

    def write_manifest(path: Path, data: dict) -> str:
        text = json.dumps(data, ensure_ascii=False, indent=2) + "\n"
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        return sha256_file(path)

    cnb_manifest_sha = write_manifest(cnb_dir / tag / "files.json", cnb_manifest)
    gh_manifest_sha = write_manifest(gh_dir / tag / "files.json", gh_manifest)

    changed_bytes = sum(new_files[r]["size"] for r in changed)
    log(f"本版变化文件 {len(changed)} 个，共 {changed_bytes / 1024 / 1024:.2f} MB（整包 {zip_size / 1024 / 1024:.2f} MB）")
    log(f"清单 SHA256：CNB={cnb_manifest_sha}，GitHub镜像={gh_manifest_sha}")

    if os.environ.get("DELTA_DRY_RUN"):
        log("DRY_RUN 已开启：跳过 CNB Release 上传与 updates 分支推送")
        return 0

    # ---------- 上传 CNB Release 附件（只放整包 zip + 安装包 exe） ----------
    api = f"https://api.cnb.cool/{CNB_REPO}"
    headers = {"Authorization": f"Bearer {CNB_TOKEN}", "Accept": "application/json"}

    tag_resp = requests.post(
        f"{api}/-/git/tags",
        headers=headers,
        json={"name": tag, "message": f"release {tag}", "target": "updates"},
        timeout=30,
    )
    log(f"CNB tag {tag}: HTTP {tag_resp.status_code}")

    rel_resp = requests.get(f"{api}/-/releases/tags/{tag}", headers=headers, timeout=30)
    if rel_resp.status_code == 200:
        release = rel_resp.json()
        log(f"CNB Release 已存在：id={release.get('id')}")
    else:
        create_resp = requests.post(
            f"{api}/-/releases",
            headers=headers,
            json={
                "tag_name": tag,
                "name": f"TrustSP {tag}",
                "body": f"TrustSP {tag} 完整更新包与安装包（增量更新文件走 updates 分支，不占 Release 下载页）",
                "make_latest": "true",
            },
            timeout=30,
        )
        log(f"创建 CNB Release：HTTP {create_resp.status_code}")
        if create_resp.status_code not in (200, 201):
            raise RuntimeError(f"创建 CNB Release 失败：{create_resp.status_code} {create_resp.text[:500]}")
        release = create_resp.json()

    release_id = release.get("id")
    if not release_id:
        raise RuntimeError(f"CNB Release 响应缺少 id：{str(release)[:300]}")

    for asset_path in (ZIP_PATH, INSTALLER_PATH):
        size = asset_path.stat().st_size
        log(f"申请 CNB 上传地址：{asset_path.name}（{size / 1024 / 1024:.1f} MB）")
        up = requests.post(
            f"{api}/-/releases/{release_id}/asset-upload-url",
            headers=headers,
            json={"asset_name": asset_path.name, "overwrite": True, "size": size},
            timeout=60,
        )
        if not up.ok:
            raise RuntimeError(f"申请上传地址失败：{up.status_code} {up.text[:500]}")
        info = up.json()
        upload_url = info.get("upload_url")
        if not upload_url:
            raise RuntimeError(f"响应缺少 upload_url：{str(info)[:300]}")
        with open(asset_path, "rb") as f:
            put = requests.put(
                upload_url,
                headers={"Authorization": f"Bearer {CNB_TOKEN}"},
                data=f,
                timeout=(30, 1800),
            )
        log(f"上传 {asset_path.name}：HTTP {put.status_code}")
        if not put.ok:
            raise RuntimeError(f"上传 {asset_path.name} 失败：{put.status_code} {put.text[:300]}")
        verify_url = info.get("verify_url")
        if verify_url:
            verify = requests.post(verify_url, headers=headers, timeout=(30, 300))
            log(f"确认 {asset_path.name}：HTTP {verify.status_code}")
            if not verify.ok:
                raise RuntimeError(f"确认上传 {asset_path.name} 失败：{verify.status_code} {verify.text[:300]}")

    # ---------- 提交并推送两个 updates 分支 ----------
    commit_msg = f"release: {tag} 增量更新清单（{len(changed)} 个变化文件）"

    for repo_dir, label in ((cnb_dir, "CNB"), (gh_dir, "GitHub镜像")):
        run(["git", "add", "-A", tag], cwd=repo_dir)
        status = run(["git", "status", "--porcelain"], cwd=repo_dir)
        if not status:
            log(f"{label} updates 分支没有变化")
            continue
        run(["git", "commit", "-m", commit_msg], cwd=repo_dir)
        try:
            out = run(["git", "push", "origin", "HEAD:refs/heads/updates"], cwd=repo_dir)
            log(f"{label} updates 分支已推送：{mask(out)}")
        except RuntimeError:
            # 并发发布或远端有新提交：变基后重试一次
            run(["git", "fetch", "origin", "updates"], cwd=repo_dir)
            run(["git", "rebase", "FETCH_HEAD"], cwd=repo_dir)
            out = run(["git", "push", "origin", "HEAD:refs/heads/updates"], cwd=repo_dir)
            log(f"{label} updates 分支 rebase 后已推送：{mask(out)}")

    # ---------- 输出给后续 notice.json 步骤 ----------
    github_env = os.environ.get("GITHUB_ENV")
    if github_env:
        with open(github_env, "a", encoding="utf-8") as f:
            f.write(f"MANIFEST_SHA256_CNB={cnb_manifest_sha}\n")
            f.write(f"MANIFEST_SHA256_GH={gh_manifest_sha}\n")

    log("完成")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:  # noqa: BLE001
        import traceback

        print(f"[delta] 失败：{mask(str(exc))}", file=sys.stderr)
        print(mask(traceback.format_exc()), file=sys.stderr)
        sys.exit(1)