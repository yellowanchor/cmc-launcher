<div align="center">

# CMC · 云存档 Minecraft 启动器

**C**loud **M**ine**C**raft Launcher — 用 C# / Avalonia 重写的 Windows Minecraft Java 版启动器

[![License](https://img.shields.io/badge/license-MIT-3DD68C?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-4CC9F0?style=flat-square)](#sec-requirements)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![Avalonia](https://img.shields.io/badge/Avalonia-11.2-8B5CF6?style=flat-square)](https://avaloniaui.net/)
[![Version](https://img.shields.io/badge/version-0.0.1--beta-FF7FA6?style=flat-square)](../../commits/main)
[![Build](https://img.shields.io/github/actions/workflow/status/yellowanchor/cmc-launcher/build.yml?branch=main&style=flat-square&label=build)](../../actions/workflows/build.yml)
[![Stars](https://img.shields.io/github/stars/yellowanchor/cmc-launcher?style=flat-square&color=FFD166)](../../stargazers)

[预览](#sec-shots) · [功能](#sec-features) · [下载](#sec-download) · [构建](#sec-build) · [文档](#sec-docs) · [FAQ](#sec-faq) · [路线图](#sec-roadmap) · [致谢](#sec-credits) · [免责](#sec-disclaimer)

</div>

---

> **一句话**：把「版本当实例」做实——每个 `versions/<id>` 是一份独立整合包，Mod / 资源包 / 光影 / 数据包 / 存档 / 启动参数全在它自己身上；再用本机内置的 [OpenList](https://github.com/OpenListTeam/OpenList) 网关（或任意 WebDAV）把**存档 + 设置 + 任务 + 地图**打包同步到个人网盘。

> **项目状态**：**0.0.1-beta · 测试版**，可日常自用（启动、装游戏、装 Mod、云存档都已跑通）。
> **微软正版登录尚未打通，因此暂时不发布安装包（Releases 为空），请从源码构建。** 版本号在正版登录完成前一直停留在 `0.0.x-beta`。

> **仓库说明**：本仓库原为 Electron + React 版本，现已整体替换为 Avalonia 版本；旧版源码完整保留在分支 [`legacy-electron-v1`](../../tree/legacy-electron-v1)，仅作历史参考、不再维护。

---

<a id="sec-shots"></a>

## 🖼️ 界面预览

<div align="center">

| 下载与安装 | 主题与背景 |
| :--: | :--: |
| <img src="docs/screenshots/download.png" width="440" alt="下载页"> | <img src="docs/screenshots/themes.png" width="440" alt="主题"> |

| 云存档（内置网关 + WebDAV） |
| :--: |
| <img src="docs/screenshots/cloud.png" width="620" alt="云存档"> |

<sub>截图为本机实拍并遮蔽了磁盘路径；不含任何账号令牌或第三方素材。[说明](docs/screenshots/README.md)</sub>

</div>

---

## 📖 目录

- [🖼️ 界面预览](#sec-shots)
- [✨ 功能特性](#sec-features)
- [🎯 为什么又造一个启动器](#sec-why)
- [💻 系统要求](#sec-requirements)
- [📥 下载与安装](#sec-download)
- [🔨 从源码构建](#sec-build)
- [📂 项目结构](#sec-structure)
- [🗂️ 数据目录](#sec-datadir)
- [☁️ 云存档是怎么工作的](#sec-cloud)
- [📚 文档](#sec-docs)
- [❓ 常见问题](#sec-faq)
- [🐛 已知限制](#sec-limits)
- [🗺️ 路线图](#sec-roadmap)
- [🤝 参与贡献](#sec-contributing)
- [📄 开源许可](#sec-license)
- [🙏 致谢与第三方许可](#sec-credits)
- [⚠️ 免责声明](#sec-disclaimer)

---

<a id="sec-features"></a>

## ✨ 功能特性

### 🚀 启动与实例

| | 能力 | 说明 |
| :-- | :-- | :-- |
| 🎮 | 一键启动 | 版本 JSON 继承合并 → rules 求值（`os` + `features`）→ 库/资源/原生库校验补齐 → 参数拼装 → 进程启动 |
| 📦 | 版本即实例 | `versions/<id>` 自带 `CMC/instance.json`：名称、加载器、内存、窗口、JVM/游戏参数、隔离 |
| ☕ | Java 自动探测 | 设置 / `JAVA_HOME` / `PATH` / 各发行商目录 / `%USERPROFILE%\.jdks` / `.minecraft\runtime` / 注册表 + 同级目录补扫 |
| ⚙️ | 启动策略 | 内存策略、GC 预设、进程优先级、启动器可见性、窗口 5 种模式（含「记住上次」）、启动前命令、自动进服 |
| 🧾 | 日志与崩溃 | **独立日志页**：全部 / 启动器 / 下载 / 游戏 四类切换（游戏日志可按会话选文件）+ 搜索 / 级别过滤 / 自动滚动 / 复制 / 打开目录；落盘 `logs/latest.log`、`logs/launcher-YYYYMMDD.log`、`logs/download/YYYYMMDD.log`、`logs/game/<实例>-YYYYMMDD-HHmmss.log`；退出码与 `Stopping!` 判定 |
| 🌀 | 启动反馈 | 启动状态机（准备 / 运行 / 结束 / 失败）+ 像素方块环绕动画（纯矢量、隐藏即停）+ 取消启动 |
| 🧩 | 启动页模块面板（Beta） | 概览底部可切换模块：运行日志 / MC 新闻（官方 RSS）/ MC 版本推送（`version_manifest_v2`）；30 分钟缓存、失败可重试、默认模块可在设置里改 |
| ⬇️ | 安装任务 | 右下角**悬浮进度胶囊**（有任务才出现，显示 `进行中 1/3 · 45%` 与速度）→ 点开「安装详情」窗口；下载页同步显示总进度与最近 3 条任务 |
| 🖱️ | 快捷跳转 | 本地游戏标题右侧刷新图标；概览的「游戏目录 / Java / 内存」卡片可点：前两个直接开文件夹，内存跳到版本设置并聚焦滑杆 |
| 🤖 | AI 崩溃分析 | 8 家服务商预设（OpenAI / DeepSeek / Kimi / 智谱 / 通义 / 硅基流动 / Ollama / 自定义）+ 一键填 baseUrl·model + 连接测试；也支持本地 agent 命令行 |
| 🧠 | AI 整合包规划（Beta，仅命令行） | `--ai-plan "<玩法描述>"`：玩法拆成需求线 → 本地并发检索 Modrinth → 求解器校验版本/加载器/依赖/同类互斥 → 产出可复现的 `plan.json` + Markdown 清单（`CMC/ai/plans/`）；无 Key 可走规则模式 |

### 🧩 内容管理

| | 能力 | 说明 |
| :-- | :-- | :-- |
| 🔌 | Mod 管理 | `.jar` ↔ `.jar.disabled` 启停、搜索、从文件安装、删除确认、元数据解析（Fabric / NeoForge / Forge / 旧 `mcmod.info`） |
| 🎨 | 资源包 / 光影 | 启停、导入、删除；启用时只改 `options.txt` 的 `resourcePacks:` 行且**不重排** |
| 🗺️ | 数据包 | 实例级 / **存档级**两种作用范围，按存档切换 |
| 🖱️ | 拖进去就装 | 把 `.mrpack` / 整合包 zip / 模组 `.jar` 拖进窗口：先做格式探测，再选实例名或目标 `mods/`，复用现有下载与复制流程 |
| 📤 | 导出 | `.zip`（解压即用）与 `.mrpack`（Modrinth 规范），可勾选 Mod 子项 / 配置 / 资源包 / 光影 |
| 🖼️ | 截图 / 服务器 | 截图浏览、`servers.dat` 读写与 ping、快捷方式 |
| 🧑‍🎨 | 皮肤 | 内置 Steve/Alex 占位、自定义皮肤，应用后自动生成本地资源包 |

### 📥 下载与安装

| | 能力 | 说明 |
| :-- | :-- | :-- |
| 🧱 | 原版 | 928 个版本，正式版 / 快照 / 远古 / 全部筛选，资源文件可选 |
| 🧵 | 加载器 | Fabric / Quilt / Forge / NeoForge 一键安装（整合进「原版安装」卡），自动装 Java 运行时 |
| ⏱️ | 任务中心 | 并发队列、速度与剩余时间、取消、清空已完成 |

### 🛒 资源中心

| | 能力 | 说明 |
| :-- | :-- | :-- |
| 🔎 | 双源检索 | [Modrinth](https://modrinth.com/) / [CurseForge](https://www.curseforge.com/)（后者需自备 API Key） |
| 🗃️ | 分类过滤 | Mod / 整合包 / 资源包 / 光影 / 数据包，按游戏版本与加载器筛选 |
| 📦 | 整合包导入 | `.mrpack`、CurseForge `manifest.json`、普通 zip，导入时自动补齐加载器 |
| 🔄 | 更新检查 | 记录整合包来源（Modrinth 项目/版本），检查新版本并下载 |

### ☁️ 云存档

| | 能力 | 说明 |
| :-- | :-- | :-- |
| 🪄 | 内置网关 | 一键下载 / 启动 OpenList，只监听 `127.0.0.1`，admin 密码 DPAPI 加密 |
| 🖥️ | 内嵌管理页 | WebView2 内嵌在启动器窗口，自动登录，直达 `/@manage` |
| 🍪 | Cookie 抓取 | 带风险确认的内嵌登录 + 一键抓取 Cookie + 自动挂载到网盘驱动（含驱动名中文化） |
| ✅ | 勾选打包 | 存档 / 设置 / 游戏设置 / 任务 / 地图 / 截图 / Mods 任选，打成一个 zip |
| 📁 | 按整合包归档 | 远端 `<remoteDir>/<整合包>/<包名>.zip`，首次上传自动建 `mcsave` |
| ♻️ | 安全还原 | 按整合包自动落位，同名世界先 `.bak-时间戳`，被覆盖文件备份到 `tmp/cloud/backup-*` |
| 🌐 | 双传输 | 内置网关走 OpenList HTTP API；外部网盘走标准 WebDAV（坚果云 / Nextcloud / 群晖 / Alist…） |

### 🎨 界面

- 自绘无边框窗口：圆角 + 投影 + 8 向缩放 + 顶栏拖动 / 双击最大化
- 7 套主题（暗夜绿 / 深海蓝 / 樱花粉 / 莓夜 / 森林 / 极简灰 / 明亮），全 UI 走 `DynamicResource`
- 背景图：模糊 0–30px、暗化 0–80%、多图轮播 30s / 1min / 5min / 10min（交叉淡入）
- 单实例运行、窗口位置与大小记忆

---

<a id="sec-why"></a>

## 🎯 为什么又造一个启动器

不是要替代谁，只是想把两件事做得更顺：

1. **「版本即实例」**——很多启动器的实例管理仍以「目录」为单位，配置散落在全局；这里把一份整合包的所有状态都收敛到 `versions/<id>/CMC/`，复制目录就是复制整份实例。
2. **云存档真的能落地**——国内个人网盘没有开放 API（暂时只支持**夸克**，百度要 `refresh_token`、迅雷要验证码，Cookie 方案挂不上），[OpenList](https://github.com/OpenListTeam/OpenList) 是唯一现实路径。于是把它内置进来：一键启用、内嵌管理页、Cookie 抓取自动挂载，用户不用自己部署一套。

| | CMC（本项目） | 传统启动器（PCL2 / HMCL 等） |
| :-- | :-- | :-- |
| 技术栈 | C# / .NET 8 / Avalonia | C# WinForms（PCL2）/ JavaFX（HMCL） |
| 实例模型 | 版本即实例，配置随目录 | 版本目录 + 全局配置 |
| 云存档 | 内置 OpenList 网关 + WebDAV | 需自行部署 Alist/WebDAV |
| 体积 | 自包含 ~99 MB（含运行时） | 单文件 / 需 Java |

> 向 [PCL2](https://github.com/Hex-Dragon/PCL2) 与 [HMCL](https://github.com/HMCL-dev/HMCL) 致敬——交互与细节大量参考了它们。

---

<a id="sec-requirements"></a>

## 💻 系统要求

| 项 | 要求 |
| :-- | :-- |
| 系统 | Windows 10 1809+ / Windows 11（x64） |
| 运行时 | 免装（自包含发布自带 .NET 8）；从源码构建需 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) |
| 可选 | WebView2 运行时（内嵌网关管理页需要，Win11 自带；Win10 可能需 [安装](https://developer.microsoft.com/microsoft-edge/webview2/)） |
| 游戏 | Java 8–21 均可，启动器会自动探测/下载（Forge 1.12 及更早建议 Java 8） |

---

<a id="sec-download"></a>

## 📥 下载与安装

1. **目前没有 Release**（正版登录未打通前不发布安装包），请按 [从源码构建](#sec-build) 自行编译；
2. 构建完成后，把 `dist-avalonia\` 解压/复制到数据根的子目录，例如：
3. 目录结构示例：

```text
D:\Minecraft\
├─ .minecraft\        ← 游戏数据（首次启动自动创建）
├─ CMC\               ← 启动器配置（首次启动自动创建）
└─ avalonia\          ← 解压到这里，运行 CmcAvalonia.exe
```

4. 双击 `CmcAvalonia.exe`。启动器会自动向上查找同时含 `.minecraft` 与 `CMC` 的目录作为数据根；也可用 `--root D:\Minecraft` 指定。

> ⚠️ 本项目**免费开源**。如果你是通过付费渠道拿到的，说明你被骗了，请从本仓库获取。

### 版本策略

| 阶段 | 版本 | 说明 |
| :-- | :-- | :-- |
| 现在 | `0.0.x-beta` | 测试版，只递增补丁位；**不发布安装包**，只提供源码 |
| 正版登录打通 | `0.1.0-beta` | 首个可下载的测试包（便携 zip） |
| 功能稳定 | `1.0.0` | 正式版 |

> 版本号同时写在 `CmcAvalonia/CmcAvalonia.csproj` 的 `<Version>` 与 `Core/Data/BuildInfo.cs` 的 `Version` 两处，发测试版时一起改。

---

<a id="sec-build"></a>

## 🔨 从源码构建

```bash
git clone https://github.com/yellowanchor/cmc-launcher.git
cd cmc-launcher

# 构建（Debug）
dotnet build CmcAvalonia.sln -c Debug --nologo

# 发布（Release，自包含，目标机免装 .NET）
dotnet publish CmcAvalonia/CmcAvalonia.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=false -o dist-avalonia

# 运行
dist-avalonia/CmcAvalonia.exe
```

> ❗**必须** `-p:PublishSingleFile=false`：单文件模式在部分机器解压 `%TEMP%` 会失败（`error code 5`）。

### 🧠 AI 整合包规划（实验性，M1 只读）

先在「设置 → AI」里配好服务商与 Key（与崩溃分析共用），然后：

```bash
# 规划一套整合包（只输出清单，不下载、不建实例）
dist-avalonia/CmcAvalonia.exe --root "D:\Minecraft" --ai-plan "1.21.1 NeoForge 修仙 + 轻科技，别太肝，画面好看点"

# 规则模式（不调模型，按下载量挑）/ 离线自测 / 复现已有计划
dist-avalonia/CmcAvalonia.exe --root "D:\Minecraft" --ai-plan "只要优化和 QoL" --ai-plan-rule
dist-avalonia/CmcAvalonia.exe --ai-plan-selftest
dist-avalonia/CmcAvalonia.exe --root "D:\Minecraft" --ai-plan-replay "D:\Minecraft\CMC\ai\plans\20261205-000919.plan.json"
```

可选参数：`--ai-plan-mc 1.21.1`、`--ai-plan-loader neoforge`、`--ai-plan-loader-version 21.1.228`、`--ai-plan-scale light|standard|large`、`--ai-plan-exclude "机械动力,光影"`、`--ai-plan-name "我的整合包"`、`--ai-plan-timeout 300`。

> ✅ 产物：`CMC/ai/plans/<yyyyMMdd-HHmmss>.plan.json` + 同名 `.md`；运行日志 `CMC/logs/cli-ai-plan.log`（WinExe 无控制台）。


<details>
<summary>为什么是 C# + Avalonia？（选型记录，点击展开）</summary>

| 方案 | 结论 |
| :-- | :-- |
| **C# + Avalonia** | ✅ 选它。与 PCL2 同语言生态；原生进程默认 Medium 完整性，不像 Electron `--no-sandbox` 会被降权导致 `ShellExecute`/`explorer` 失效 |
| C++ / Qt6 | 性能最好，但 UI 迭代慢、构建链重 |
| Rust + Tauri | 想保留 Web UI 可走，学习成本高 |
| Electron（旧版） | 界面最快，但在本机 Win11 26300 带沙箱必崩 `0x80000003`，降权后 shell 能力全废 |

</details>

---

<a id="sec-structure"></a>

## 📂 项目结构

```text
cmc-launcher/
├─ CmcAvalonia.sln
├─ CmcAvalonia/
│  ├─ Program.cs / App.axaml
│  ├─ Core/
│  │  ├─ Data/       路径、settings / accounts / instance、NBT、servers.dat
│  │  ├─ Launcher/   启动链、参数、Java 探测、GC/内存/窗口、日志、进程
│  │  ├─ Mods/       Mod、资源包、光影、数据包（启停 / 导入）
│  │  ├─ Install/    版本 JSON、库与资源、Java 运行时、原版与加载器安装
│  │  ├─ Net/        下载器、镜像源、限速与断点续传
│  │  ├─ Content/    Modrinth / CurseForge 客户端与安装
│  │  ├─ Modpack/    .mrpack / manifest / zip 导入与导出
│  │  ├─ Cloud/      云存档（打包 / 还原 / 传输 / DPAPI / 自测）
│  │  ├─ Gateway/    OpenList 网关（安装、启动、内嵌管理页、Cookie 抓取）
│  │  ├─ Auth/       离线 / 皮肤站(Yggdrasil) / 微软设备码
│  │  ├─ Ai/         崩溃上下文与报告
│  │  ├─ Updates/    Mod / 整合包更新检查
│  │  ├─ Theming/    主题、背景、皮肤与头像缓存
│  │  └─ Tasks/      并发任务中心
│  ├─ Views/
│  │  ├─ MainWindow.*          外壳、导航、顶栏、日志
│  │  ├─ Pages/                启动 / 版本 / 账户 / 下载 / 资源 / 云存档 / 设置 / 更多
│  │  └─ Dialogs/              上传勾选、还原勾选、Cookie 警告、加载提示…
│  ├─ Styles/AppStyles.axaml
│  └─ app.manifest             Windows 兼容性声明（WebView2 原生宿主必需）
├─ CmcGatewayBrowser/          （历史）独立浏览器助手，已并入主程序
├─ docs/                       设计文档（网关 / 云存档 / 微软登录）
├─ LICENSE
└─ THIRD-PARTY-NOTICES.md
```

---

<a id="sec-datadir"></a>

## 🗂️ 数据目录

```text
<数据根>\
├─ .minecraft\        versions\  libraries\  assets\  runtime\  saves\
└─ CMC\               settings.json  accounts.json  theme.json  cloud.json
                      logs\  cache\  tmp\  gateway\  ai\  background\  skins\
```

查找顺序：`--root` → 环境变量 `CMC_ROOT` → 从 exe 目录向上最多 5 层 → exe 目录。

> 💡 中文路径提示：用 `PowerShell -File` 把中文 `--root` 传给 .NET 可能乱码，优先用「exe 放子目录」的方式。

---

<a id="sec-cloud"></a>

## ☁️ 云存档是怎么工作的

```text
┌────────────┐   ① 勾选打包      ┌──────────────┐   ② 上传    ┌─────────────────┐
│  本机实例   │ ───────────────▶ │  zip（清单+   │ ─────────▶ │ 远端 mcsave/    │
│ versions/x │                   │  saves/ 等）  │            │ <整合包>/包.zip │
└────────────┘                   └──────────────┘            └─────────────────┘
       ▲                                                              │
       │ ④ 按整合包名还原（同名世界先 .bak-时间戳）                     │
       └────────────────────────────── ③ 勾选下载 ───────────────────┘
```

1. **云存档 → 一键启用**：首次从镜像下载 `openlist.exe` 到 `CMC/gateway/`，只监听 `127.0.0.1`；
2. **打开管理页**：内嵌浏览器自动登录（`admin`，密码卡片上可显示/复制）；
3. **存储 → 添加**：选「夸克网盘」，扫码登录后用本页「抓取 Cookie」自动挂载（其它网盘暂不支持）；
4. **测试连接** → 状态「已启用」后即可上传/还原。

> 🔐 风险须知：Cookie 等同网盘登录凭证；第三方驱动可能违反网盘协议，存在风控/封号风险；Cookie 会过期需重抓。所有数据只在本机处理。
>
> 🌐 外部网盘（坚果云 / Nextcloud / 群晖 / Alist）直接在「WebDAV 服务器」填地址 + 应用密码，无需网关。

---

<a id="sec-docs"></a>

## 📚 文档

| 文档 | 内容 |
| :-- | :-- |
| [微软正版登录教程](docs/微软正版登录教程.md) | 从零注册 Azure 应用、拿客户端 ID、常见错误码对照 |
| [网盘网关模块设计](docs/网盘网关模块设计.md) | 内嵌 WebView2、自动登录、Cookie 抓取与自动挂载的原理与坑 |
| [云存档重做规格](docs/云存档重做-规格.md) | 远端布局、勾选打包、还原策略、验收项 |

---

<a id="sec-faq"></a>

## ❓ 常见问题

<details>
<summary><b>启动后提示「打开文件夹失败 / 低完整性级别（Low IL）」？</b></summary>

资源管理器不让低权限进程唤起。请从桌面快捷方式或正常双击启动；如果你是在沙箱/远程会话里运行，这是环境限制，不是 bug。
</details>

<details>
<summary><b>进游戏是「试玩版」？</b></summary>

已修：旧版把版本 JSON 里 `features.is_demo_user` 规则下的 `--demo` 当成普通参数传给游戏。现在规则求值会忽略未启用特性。
</details>

<details>
<summary><b>Java 扫描不到我自定义目录里的 JDK？</b></summary>

启动器会横向补扫「某个已知 JDK 的同级目录」（如 `G:\java\jdk17`、`G:\java\zulu21`），但会拒绝扫描盘根与 `Program Files` 等敏感目录。仍找不到时，在「设置 → Java」手动填 `java.exe` 路径。
</details>

<details>
<summary><b>云存档上传报 403 / 没有权限？</b></summary>

OpenList 的 `/dav` 对 admin 只读。内置网关已改为走 OpenList HTTP API（`/api/fs/*`），外部网盘仍走 WebDAV；确认「传输方式」为「自动」或对应项。
</details>

<details>
<summary><b>内嵌管理页白屏？</b></summary>

WebView2 控制器尺寸由原生客户区决定，已修复；若仍白屏，请确认系统已安装 WebView2 运行时（Win10 常见缺失）。
</details>

<details>
<summary><b>微软正版登录怎么启用？</b></summary>

需要你自己的 Azure 应用客户端 ID（免费注册），步骤见 [微软正版登录教程](docs/微软正版登录教程.md)。仓库不含任何密钥。
</details>

---

<a id="sec-limits"></a>

## 🐛 已知限制

- 微软正版登录需自备 Azure 客户端 ID，未在真实账号上做端到端验证；
- 云存档：第三方网盘兼容性未全覆盖（只验证了本机测试服务与 OpenList 挂载）；云端列表只对 ≤4 MB 的包读内容摘要；跨整合包还原只警告不阻止；
- 资源中心：CurseForge 需 API Key；下载页 928 个版本未做虚拟化；
- AI 整合包规划：目前只有命令行（M1 只读规划），无图形界面，不会自动下载或建实例；规则模式只按下载量排序、语义相关性弱；依赖库预算会截断部分依赖并在清单里警告；
- 安装包尚未带 exe 图标与版本信息。

---

<a id="sec-roadmap"></a>

## 🗺️ 路线图

- [x] 拖入整合包 / 模组直接安装（启动、版本、下载页均可拖入）
- [x] 资源加载动画（像素方块环绕，启动中与运行中持续指示）
- [ ] 运行日志文件轮转（现在是单文件 + 内存 5000 行）
- [x] 内置常见 AI 服务商预设（OpenAI / DeepSeek / Kimi / 智谱 / 通义 / 硅基流动 / Ollama / 自定义）
- [ ] 内置本地 Agent 探测（workbuddy / dsh / codex / claude），崩溃报告直接交给它分析
- [ ] **AI 辅助整合包制作（实验性）**：用一句玩法描述生成可解释、可复现的 Mod 清单，一键装成新实例
  - [x] M1 只读规划：命令行 `--ai-plan` 产出 plan JSON + Markdown 清单（含选版本/依赖闭包/同类互斥/预算裁剪），可 replay
  - [ ] M2 一键安装 + 三栏图形界面（Beta 标、默认关闭）
  - [ ] M3 候选清单复核（勾选/换一个）+ 失败原因分类报告

欢迎在 [Issues](../../issues) 里投票或补充。

---

<a id="sec-contributing"></a>

## 🤝 参与贡献

1. Fork 本仓库，从 `main` 切分支（`feat/xxx`、`fix/xxx`）；
2. 提交前请确保 `dotnet build CmcAvalonia.sln -c Debug` **0 error**（GitHub Actions 会在 Windows runner 上跑同一命令，见 [build.yml](.github/workflows/build.yml)）；
3. PR 描述里写清：改了什么、为什么、怎么验证（截图/日志）；
4. 涉及 UI 的改动请附截图（注意打码账户信息）。

发现 bug 请提供：系统版本、启动器版本、日志 `CMC/logs/latest.log` 片段（**请脱敏**，不要贴 token/密码）。

---

<a id="sec-license"></a>

## 📄 开源许可

本仓库源码采用 **MIT License**，见 [LICENSE](LICENSE)。

> MIT 只覆盖本仓库**源码**。Minecraft 游戏本体与素材、第三方启动器/网盘服务、第三方库各遵循其原始许可（见下）。

---

<a id="sec-credits"></a>

## 🙏 致谢与第三方许可

| 组件 / 服务 | 用途 | 许可 / 条款 |
| :-- | :-- | :-- |
| [Avalonia](https://avaloniaui.net/) | UI 框架 | MIT |
| [.NET](https://dotnet.microsoft.com/) | 运行时 | MIT |
| [Microsoft WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) | 内嵌浏览器 | 微软 WebView2 分发条款 |
| [OpenList](https://github.com/OpenListTeam/OpenList) | 本机网盘网关（**运行时下载，不随仓库分发**） | **AGPL-3.0** |
| [authlib-injector](https://github.com/yushijinhun/authlib-injector) | 皮肤站登录注入（**运行时下载**） | **GPL-3.0** |
| [Modrinth API](https://docs.modrinth.com/) | 资源检索、`.mrpack` 规范 | Modrinth API 条款 |
| [CurseForge API](https://docs.curseforge.com/) | 资源检索 | CurseForge 第三方 API 条款 |
| [BMCLAPI](https://bmclapi2.bangbang93.com/) | 国内镜像 | 镜像方使用说明 |
| [LittleSkin](https://littleskin.cn/) 等皮肤站 | 皮肤站账户/皮肤 | 各站点条款 |
| [Inter](https://rsms.me/inter/) | UI 字体 | SIL OFL 1.1 |

> ⚖️ **AGPL / GPL 提醒**：OpenList(AGPL-3.0) 与 authlib-injector(GPL-3.0) **不内联、不随本仓库分发**，仅在用户点击时下载到本机运行、通过 HTTP 调用。若你要分发**包含**它们的安装包，请自行履行对应许可义务（提供源码、许可文本、修改说明等）。

**特别感谢**：[PCL2](https://github.com/Hex-Dragon/PCL2)（龙腾猫跃）、[HMCL](https://github.com/HMCL-dev/HMCL) 的交互与工程实践；[OpenList](https://github.com/OpenListTeam/OpenList) / Alist 社区；[Modrinth](https://modrinth.com/)、[CurseForge](https://www.curseforge.com/)、[BMCLAPI](https://bmclapi2.bangbang93.com/) 的开放接口；以及所有 Mod / 整合包 / 皮肤作者。

---

<a id="sec-disclaimer"></a>

## ⚠️ 免责声明

### 商标与游戏本体

- **Minecraft** 是 Microsoft Corporation / Mojang Studios 的注册商标与作品；本项目是**第三方非官方启动器**，与 Mojang、Microsoft、PCL、HMCL、OpenList 官方**均无隶属或背书关系**；
- 本仓库**不包含**任何 Minecraft 游戏本体、客户端 jar、资源/音效/语言文件、Mod、整合包、皮肤包；这些内容由用户本地提供或从官方/第三方按其条款获取；
- 使用原版登录与多人游戏需要**正版账号**；离线模式仅供个人测试与自建服务器使用，请遵守 [Minecraft 使用条款](https://www.minecraft.net/eula)。

### 内置占位素材

- `Core/Theming/BuiltinSkins.cs` 内含 **Steve / Alex 默认皮肤**（Mojang 默认皮肤），仅作离线账户的**占位头像**；如权利人要求，可立即移除或改为纯色占位；
- UI 图标与配色为自制，未使用 PCL、HMCL 等启动器的图标与界面素材；
- 旧版曾用到的壁纸、整合包封面、Mod 图标等第三方素材**未**进入本仓库，本 README 也不使用这类图片。

### 侵权处理

如认为本仓库内容侵犯你的权利，请通过 Issues（或邮件）提供**具体文件路径 + 权利证明 + 期望处理方式**，我们核实后 **72 小时内**下架、替换或补充授权说明；明显侵权内容采取「先下架、再沟通」。

### 使用风险

本项目按 **“AS IS”** 提供，不附带任何明示或暗示担保。使用本软件造成的**存档损坏、账号被风控/封禁、数据丢失、违反第三方服务条款**等后果由使用者自行承担；请务必先备份 `saves/` 与账户配置。

---

<div align="center">

**如果这个项目对你有帮助，欢迎点个 ⭐ Star**

Made with ❤️ for Minecraft Java Edition · 非官方项目

</div>
