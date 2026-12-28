# TrustSP 热更新分支（GitHub 镜像）

本分支是独立 orphan（孤儿）分支：只存放热更新清单与变化文件/补丁，不放源码，也不与 `main` 合并。

- 主通道：CNB 仓库 `TrustNTE/TrustSP` 的 `updates` 分支（国内镜像分发，新客户端优先读取）。
- 本分支：给已发布的老客户端准备的兼容镜像（它们只认 `manifest_url_template`，且域名白名单只放行 GitHub），内容与 CNB 同步。
- Release 下载页只保留完整更新包 `TrustSP_v*.zip` 与安装包 `TrustSP_Setup_v*.exe`，热更新文件全部走 updates 分支。

## 目录约定

```text
vX.Y.Z/
  files.json          # 增量更新清单
  <变化文件>           # 本版相对上一版有变化的文件，目录结构与安装目录一致
```

- 每个版本一个目录，目录名与 tag 一致（`v1.2.0` 对应版本 `1.2.0`）。
- 只放相对上一版有变化的文件，不放完整 zip、安装包或更新器本体 `TrustSP.update.exe`。

## 在线地址

- 清单：`https://raw.githubusercontent.com/TrustNTE/Trust-Silver-Palace/updates/vX.Y.Z/files.json`
- 文件：`https://raw.githubusercontent.com/TrustNTE/Trust-Silver-Palace/updates/vX.Y.Z/<相对路径>`

## files.json 格式（与 TrustSP.update 的 UpdateManifest 对齐）

```json
{
  "version": "1.2.0",
  "full": {
    "url": "https://github.com/TrustNTE/Trust-Silver-Palace/releases/download/v1.2.0/TrustSP_v1.2.0.zip",
    "sha256": "<64位十六进制>",
    "size": 0
  },
  "files": [
    {
      "path": "TrustSP.exe",
      "size": 0,
      "sha256": "<64位十六进制>",
      "url": "https://raw.githubusercontent.com/TrustNTE/Trust-Silver-Palace/updates/v1.2.0/TrustSP.exe"
    }
  ]
}
```

- `files` 是完整安装文件清单（不是差集）：客户端逐项比对本地 SHA256，只下载缺失或不一致的文件。
- 未变化的文件条目复用最后一次变化那一版的目录 URL。
- `full` 是回退用的完整 zip 地址与 SHA256：增量任一步失败时客户端回退整包更新。

## 使用规则

- 本分支由 `.github/workflows/publish.yml` 发布时自动更新，不要手工提交源码或合并回 `main`。