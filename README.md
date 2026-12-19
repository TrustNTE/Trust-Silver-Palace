# TrustSP

> 《白银之城》桌面自动化工具（Windows / WPF / .NET 8）

TrustSP 是一款面向 PC 端《白银之城》的图形化辅助工具，基于 .NET 8 + WPF 开发，提供版本活动自动化、任务调度、地图追踪、伤害统计、抽卡分析等功能。

> **本项目仅供学习交流，禁止商用。** 使用前请阅读文末的[许可协议](#许可协议)与[免责声明](#免责声明)。

---

## 功能特性

- **活动与日常自动化**：版本活动（ScarletGambit 等）、自动秘境、自动剧情等，基于截图识别 + 键鼠模拟驱动
- **任务调度器**：把多个任务按顺序/条件组合成调度组，支持定时与串行执行
- **地图追踪**：抓包定位（UDP 解码）+ 主城 1:1 瓦片地图，实时显示角色位置
- **DPS 统计**：本机抓包统计队伍伤害，战场结算分析、角色详情、排行
- **抽卡分析**：解析抽卡记录并输出统计
- **脚本扩展**：内置 JavaScript 脚本引擎（ClearScript），提供截图、找色、OCR、点击等 API，支持自定义脚本
- **截图与窗口**：WGC / BitBlt 截图引擎、PiP 画中画、窗口模式设置
- **热键与宏**：全局热键、按键宏录制与回放
- **自动更新**：检查 GitHub Releases 更新，支持在线下载、校验 SHA256 并自动替换

## 系统要求

- Windows 10 1809 及以上 / Windows 11，x64
- 需要以管理员权限运行（游戏窗口提权 / 全局输入需要）
- Release 发布包为自包含（SelfContained）单包，无需单独安装 .NET 运行时

## 下载与安装

**下载渠道**（任选其一）：

| 渠道 | 地址 | 说明 |
| --- | --- | --- |
| GitHub Releases | [Trust-Silver-Palace/releases](https://github.com/TrustNTE/Trust-Silver-Palace/releases) | 开源渠道，国内下载速度较慢 |
| Mirror酱 | [mirrorchyan.com/zh/projects?rid=TrustSP](https://mirrorchyan.com/zh/projects?rid=TrustSP) | 已有 Mirror酱 CDK？前往 Mirror酱高速下载 |
| 蓝奏云 | [ilanzou.com/s/Wu1ypoHc1](https://www.ilanzou.com/s/Wu1ypoHc1) | 国内网盘，下载快 |

**安装步骤**：

1. 从上述任一渠道下载最新版本的压缩包 `TrustSP_v{版本号}.zip`（或安装包 `TrustSP_Setup_v{版本号}.exe`）
2. 解压到任意目录（安装包直接运行安装），运行 `TrustSP.exe`
3. 程序内「检查更新」会读取仓库根目录的 [`notice.json`](notice.json) 获取新版本信息，并在下载后校验 SHA256

> 更新包内的 `TrustSP.update.exe` 由主程序启动，负责校验并替换文件；请保持压缩包内文件完整，不要只拷贝 `TrustSP.exe`。

## 从源码构建

**环境**：Windows x64、[.NET SDK 10.0](https://dotnet.microsoft.com/)（见 `global.json`）、Visual Studio 2022（可选）

```powershell
# 还原 & 日常编译验证
dotnet build TrustSP.csproj -c Debug -p:Platform=x64

# 发布自包含版本（与 CI 一致）
dotnet publish TrustSP.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o publish
```

更新器（`TrustSP.update`）由主程序的 Publish 目标自动编译并拷贝到发布目录；CI 环境下会先独立编译更新器并把其 SHA256 注入主程序（`-p:UpdaterSha256=...`），用于运行时校验。

## 发布流程

推送形如 `v1.0.0` 的标签即可触发 [`.github/workflows/publish.yml`](.github/workflows/publish.yml) 自动发布：

```powershell
git tag v1.0.0
git push origin v1.0.0
```

工作流会依次执行：

1. 编译更新器并计算 SHA256
2. 带 `-p:UpdaterSha256` 注入发布主程序，合并更新器产物
3. 打包 `TrustSP_v{版本}.zip` 并计算 SHA256
4. 创建 GitHub Release 并上传压缩包
5. 回写 `notice.json` 的 `version` 与 `sha256[版本]` 并提交到 `main`

也可以在 Actions 页面手动触发（版本号取 `TrustSP.csproj` 中的 `<Version>`）。

## 项目结构

```
TrustSP/
├─ Assets/              # 图片、字体、OCR 模型、地图瓦片、文档等资源
├─ Helpers/             # 通用工具（输入、截图、更新令牌等）
├─ Models/              # 数据模型与配置
├─ Services/            # 业务服务（抓包定位、DPS、活动自动化、脚本、更新等）
├─ ViewModels/          # MVVM 视图模型
├─ Views/               # WPF 页面与窗口
├─ Themes/              # 样式主题
├─ TrustSP.update/      # 独立更新器（单文件 exe）
├─ TrustSP.Tests/       # 单元测试
├─ notice.json          # 更新清单（版本、下载地址、SHA256）
├─ setup.iss            # Inno Setup 安装脚本
└─ .github/workflows/   # GitHub Actions 发布流水线
```

## 许可协议

本项目采用 **[PolyForm Noncommercial License 1.0.0](LICENSE)** 授权：

- ✅ 允许个人出于学习、研究、爱好等**非商业目的**使用、修改和分享
- ❌ **禁止任何商业用途**（包括但不限于商业产品销售、付费服务、商业项目集成等）
- 分发时需附带本协议及版权声明

## 免责声明

- 本项目仅用于技术学习与交流，与游戏开发商、发行商无关
- 使用本工具可能违反游戏服务条款，由此产生的一切后果（包括账号封禁等）由使用者自行承担
- 请在遵守当地法律法规的前提下使用