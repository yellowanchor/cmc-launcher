# CMC — Cloud Minecraft Launcher（Avalonia 版）

一个面向 Windows 的 **Minecraft Java 版启动器**，用 **C# / .NET 8 / Avalonia 11** 重写，主打两件事：

1. **版本即实例**：`versions/<id>` 里的每个版本就是一份整合包，各自带 Mod / 资源包 / 光影 / 数据包 / 存档 / 启动参数；
2. **云存档**：通过本机内置的 [OpenList](https://github.com/OpenListTeam/OpenList) 网关（或任何 WebDAV 网盘）把整合包的**存档、设置、任务、地图**打包上传，换机后按整合包名自动还原到对应位置。

> 本仓库此前是 Electron + React 版本，现已整体替换为 Avalonia 版本。
> 旧版源码完整保存在分支 [`legacy-electron-v1`](../../tree/legacy-electron-v1)，仅作历史参考，不再维护。

---

## 目录

- [功能](#功能)
- [技术栈](#技术栈)
- [目录结构](#目录结构)
- [数据目录约定](#数据目录约定)
- [构建与运行](#构建与运行)
- [云存档与网盘网关](#云存档与网盘网关)
- [已知限制](#已知限制)
- [路线图](#路线图)
- [开源许可](#开源许可)
- [第三方组件与致谢](#第三方组件与致谢)
- [素材、商标与侵权说明](#素材商标与侵权说明)

---

## 功能

### 启动

- 实例扫描：读 `versions/*`，兼容 `CMC/instance.json`（名称、加载器、内存、窗口、JVM/游戏参数、隔离）与旧版数据；
- 启动链：版本 JSON `inheritsFrom` 合并 → rules 求值（含 `os` 与 `features`，正确处理 `--demo` 之类特性参数）→ 库/资源/原生库校验补齐 → 参数拼装 → 进程启动；
- Java 自动探测：当前设置 / `JAVA_HOME` / `PATH` / 各发行商安装目录 / `%USERPROFILE%\.jdks` / `.minecraft\runtime` / 注册表 `JavaSoft`，以及同级目录横向补扫（如 `G:\java\jdk17`、`G:\java\zulu21` 这种平铺多 JDK 的自定义目录）；
- 内存策略（自动 / 自定义）、GC 预设、进程优先级、启动器可见性、窗口 5 种模式（含「记住上次」写 `instance/CMC/window.json`）；
- 启动前命令、`options.txt` 同步、自动进服、日志落盘与崩溃判定。

### 实例（版本）管理

- **概览**：名称/描述、路径、Java、内存、窗口、实例 ID；
- **设置**：内存、窗口、Java、JVM / 游戏参数；
- **Mod 管理**：`.jar` ↔ `.jar.disabled` 启停、搜索、从文件安装、删除确认、元数据解析（`fabric.mod.json` → `neoforge.mods.toml` / `mods.toml` → `mcmod.info` → 文件名）；
- **资源包 / 光影 / 数据包**：启停、删除、导入；数据包支持「实例级 / 存档级」作用范围切换；启用资源包时只改 `options.txt` 的 `resourcePacks:` 行且不重排；
- **导出**：`.zip`（解压即用）与 `.mrpack`（Modrinth 规范），可勾选 Mod 子项、配置文件、资源包、光影；
- **截图 / 服务器（servers.dat 读写 + ping）/ 快捷方式**；
- **皮肤**：内置 Steve/Alex 占位皮肤、自定义皮肤，应用后生成本地资源包并写入 `options.txt`。

### 账户

- **离线**：名称 + `OfflinePlayer:<name>` 的 MD5 UUID；
- **皮肤站（authlib）**：Yggdrasil 登录、`authlib-injector` 自动下载校验并注入 `-javaagent`、启动前 validate、头像从皮肤站拉取（24h 缓存，失败回退内置皮肤）；
- **微软正版（MSA）**：设备码登录 → Xbox Live → XSTS → `login_with_xbox` → profile，`refresh_token` 静默续期。**需要自备 Azure 应用客户端 ID**（见 [微软正版登录教程](docs/微软正版登录教程.md)），本仓库不含任何客户端密钥。

### 下载与安装

- 原版：928 个版本列表、正式版/快照/远古/全部筛选、资源文件可选；
- 加载器：Fabric / Quilt / Forge / NeoForge 一键安装（整合进「原版安装」卡，选加载器即可），Java 运行时按需下载；
- 任务中心：并发队列、速度/剩余时间、取消、清空已完成、失败重试。

### 资源中心

- Modrinth / CurseForge 双源检索（CurseForge 需自备 API Key），Mod / 整合包 / 资源包 / 光影 / 数据包分类与加载器过滤；
- 一键安装到指定实例、已安装标记、分页、图标缓存；
- 整合包导入：`.mrpack`、CurseForge `manifest.json`、普通 zip，导入时自动补齐加载器；
- 整合包来源记录与更新检查（Modrinth 项目 ID → 最新版本 → 下载新版本）。

### 云存档

- 内置 **OpenList 网关**：一键下载、初始化、只监听 `127.0.0.1`、admin 密码 DPAPI 加密保存；
- 管理页**内嵌**在启动器窗口（WebView2），自动登录，直达 `/@manage`；
- **Cookie 抓取**（带风险确认）→ 一键挂载夸克网盘等驱动；驱动名中文化；
- 上传/还原**勾选页**：存档 / 设置 / 游戏设置 / 任务 / 地图 / 截图 / Mods 任选，打成一个 zip；
- 远端布局 `<remoteDir>/<整合包>/<包名>.zip`，首次上传自动创建 `mcsave`；
- 还原时按整合包自动落到对应实例，同名世界先改名 `<世界>.bak-yyyyMMdd-HHmmss`，被覆盖文件备份到 `CMC/tmp/cloud/backup-*`；
- 两种传输：内置网关走 OpenList HTTP API，外部网盘走标准 WebDAV（坚果云 / Nextcloud / 群晖 / AList…）。

### 其它

- 自绘无边框窗口（圆角/投影/8 向缩放/顶栏拖动与双击最大化）；
- 主题系统：7 套预设（暗夜绿 / 深海蓝 / 樱花粉 / 莓夜 / 森林 / 极简灰 / 明亮），全 UI 走动态资源；
- 背景图：模糊 0–30px、暗化 0–80%、多图轮播（30s / 1min / 5min / 10min，交叉淡入）；
- AI 崩溃分析（可选，自带 API Key；含本地假服务自测开关）；
- 单实例运行、窗口位置/大小记忆、运行日志面板。

---

## 技术栈

| 层 | 选型 |
| --- | --- |
| 运行时 | .NET 8（`net8.0-windows`，自包含发布，免装 .NET） |
| UI | Avalonia 11.2.3 + Fluent 主题 + Inter 字体（`DynamicResource` 换肤） |
| 内嵌浏览器 | Microsoft WebView2（Core API + `NativeControlHost`，**不引用** WinForms/WPF 控件） |
| 网络 | 自研 `HttpClient` 封装（重试/限速/断点续传/sha1 校验/代理/宽松证书开关） |
| 数据 | 纯 JSON 文件（无数据库、无原生依赖）：`settings.json`、`accounts.json`、`versions/<id>/CMC/instance.json`、`theme.json`、`cloud.json` |
| 打包 | `dotnet publish -r win-x64 --self-contained`（**不要**用 `PublishSingleFile`，见下） |

---

## 目录结构

```
cmc-avalonia/
├─ CmcAvalonia.sln
├─ CmcAvalonia/
│  ├─ Core/
│  │  ├─ Data/        CmcPaths、settings/accounts/instance 读写、NBT、servers.dat
│  │  ├─ Launcher/    启动链、参数、Java 探测、GC/内存/窗口、日志、进程上下文
│  │  ├─ Mods/        Mod 与资源包/光影/数据包（启停、导入、排序）
│  │  ├─ Install/     版本 JSON、库/资源下载、Java 运行时、原版与加载器安装
│  │  ├─ Net/         下载器、BMCLAPI/Mojang 源、限速与续传
│  │  ├─ Content/     Modrinth / CurseForge 客户端与安装器
│  │  ├─ Modpack/     .mrpack / CurseForge manifest / zip 导入与导出
│  │  ├─ Cloud/       云存档（打包、还原、WebDAV / OpenList 传输、DPAPI、自测）
│  │  ├─ Gateway/     OpenList 网关（安装、启动、管理页内嵌、Cookie 抓取、存储挂载）
│  │  ├─ Auth/        离线 / Yggdrasil 皮肤站 / 微软设备码
│  │  ├─ Ai/          崩溃检测、上下文采集、报告
│  │  ├─ Updates/     Mod / 整合包更新检查
│  │  ├─ Theming/     主题、背景图、皮肤与头像缓存
│  │  └─ Tasks/       并发任务中心
│  ├─ Views/
│  │  ├─ MainWindow.*            外壳、导航、顶栏、日志
│  │  ├─ Pages/                  启动 / 版本 / 账户 / 下载 / 资源 / 云存档 / 设置 / 更多
│  │  └─ Dialogs/                上传勾选、还原勾选、Cookie 警告、加载提示、路径输入…
│  ├─ Styles/AppStyles.axaml
│  └─ app.manifest               声明 Win10/11 兼容（WebView2 原生宿主必需）
├─ CmcGatewayBrowser/            （历史）独立浏览器助手，已并入主程序，保留源码
└─ .gitignore
```

---

## 数据目录约定

启动器**不把游戏数据放在程序目录**，而是找一个同时包含 `.minecraft` 与 `CMC` 的目录作为「数据根」：

```
<数据根>\
├─ .minecraft\    versions\  libraries\  assets\  runtime\  saves\
└─ CMC\           settings.json  accounts.json  theme.json  cloud.json
                  logs\  cache\  tmp\  gateway\  ai\  background\  skins\
```

查找顺序：`--root <path>` → 环境变量 `CMC_ROOT` → 从 exe 所在目录向上最多 5 层 → exe 目录。
因此发布产物建议放在数据根的子目录（如 `<数据根>\avalonia\`），双击即用。

> **中文路径提示**：用 `PowerShell -File` 把中文 `--root` 传给 .NET 可能乱码，优先用「exe 放子目录」的方式。

---

## 构建与运行

环境：Windows 10/11 x64、[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```bash
# 构建
dotnet build CmcAvalonia.sln -c Debug --nologo

# 发布（自包含，目标机免装 .NET）
dotnet publish CmcAvalonia/CmcAvalonia.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=false -o dist-avalonia

# 运行
dist-avalonia/CmcAvalonia.exe
```

**必须 `-p:PublishSingleFile=false`**：单文件模式在部分机器解压到 `%TEMP%` 会失败（`error code 5`）。

---

## 云存档与网盘网关

1. 「云存档 → 一键启用」：首次会从镜像下载 `openlist.exe` 到 `<数据根>/CMC/gateway/`，只监听 `127.0.0.1`；
2. 「打开管理页」：在启动器内嵌浏览器里直接打开后台（自动登录，账号 `admin`，密码卡片上可见/可复制）；
3. 在管理页「存储 → 添加」选夸克 / 百度 / 迅雷 / 115 / 123 等驱动，按提示扫码或填 Cookie；
   也可以在本页用「抓取 Cookie」在启动器内登录网盘后自动抓取并挂载；
4. 回到「云存档」点「测试连接」，状态「已启用」后即可上传/还原。

**风险须知**：Cookie 等同于网盘登录凭证；这类第三方驱动可能违反网盘用户协议，存在被风控/封号的风险；Cookie 会过期，需要重新抓取。本项目只在本机内处理这些数据，不上传任何服务器。

外部网盘（坚果云 / Nextcloud / 群晖 / Alist 等）直接在「WebDAV 服务器」里填地址、用户名、应用密码即可，无需网关。

---

## 已知限制

- 微软正版登录需要自备 Azure 应用客户端 ID，端到端未在真实账号上验证；
- 云存档：真实第三方网盘只验证过本机测试服务与 OpenList 挂载，未覆盖所有网盘差异；云端列表只对 ≤4 MB 的包读内容摘要；跨整合包还原只给警告，不阻止；
- 资源中心：CurseForge 需 API Key；下载页 928 个版本未做虚拟化；
- 安装包尚未带图标与版本信息（`dotnet publish` 默认 exe 图标）。

---

## 路线图

- [ ] 拖入整合包直接安装（拖拽到窗口即导入）
- [ ] 资源加载动画（替代旧版 Web 动画的轻量实现）
- [ ] 运行日志模块化（级别/分类过滤 + 文件轮转）
- [ ] 内置常见 AI 服务商预设（OpenAI / DeepSeek / 通义 / Kimi / 智谱 / 硅基流动 / OpenRouter / Ollama / LM Studio）
- [ ] 内置本地 Agent 探测（workbuddy / dsh / codex / claude），崩溃报告直接交给它分析

---

## 开源许可

本项目源码采用 **MIT License**，见 [LICENSE](LICENSE)。

> 注意：MIT 只覆盖本仓库内的**源码**。Minecraft 游戏本体、游戏素材、第三方启动器/网盘服务、第三方库都不在授权范围内，各自遵循其原始许可（见下节）。

---

## 第三方组件与致谢

感谢以下项目与服务，本启动器才能工作。表中「许可」按其官方仓库/站点标注整理，**以各自最新声明为准**。

| 组件 / 服务 | 用途 | 许可 / 条款 | 链接 |
| --- | --- | --- | --- |
| [Avalonia](https://avaloniaui.net/) | UI 框架 | MIT | https://github.com/AvaloniaUI/Avalonia |
| [.NET](https://dotnet.microsoft.com/) | 运行时 | MIT | https://github.com/dotnet/runtime |
| [Microsoft WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) | 内嵌浏览器（网关管理页） | 微软 WebView2 运行时分发条款 | https://learn.microsoft.com/microsoft-edge/webview2/ |
| [OpenList](https://github.com/OpenListTeam/OpenList) | 本地网盘网关（**运行时下载，不随仓库分发**） | AGPL-3.0 | https://github.com/OpenListTeam/OpenList |
| [authlib-injector](https://github.com/yushijinhun/authlib-injector) | 皮肤站登录注入（**运行时下载**） | GPL-3.0 | https://github.com/yushijinhun/authlib-injector |
| [Modrinth API](https://docs.modrinth.com/) | 资源检索与整合包规范（`.mrpack`） | Modrinth API 使用条款 | https://modrinth.com/ |
| [CurseForge API](https://docs.curseforge.com/) | 资源检索 | CurseForge 第三方 API 条款 | https://www.curseforge.com/ |
| [BMCLAPI](https://bmclapi2.bangbang93.com/) | 国内 Minecraft 资源镜像 | 由镜像方提供，遵守其使用说明 | https://bmclapi2.bangbang93.com/ |
| [LittleSkin](https://littleskin.cn/) 等皮肤站 | 皮肤站账户与皮肤（Yggdrasil 协议） | 由各站点条款约束 | https://littleskin.cn/ |
| [Inter](https://rsms.me/inter/) | UI 字体 | SIL Open Font License 1.1 | https://rsms.me/inter/ |

**特别说明**：OpenList 与 authlib-injector 采用 **AGPL-3.0 / GPL-3.0**，本项目**不修改、不内联、不随源码仓库分发**它们，只在用户点击时从官方/镜像地址下载可执行文件并在本机运行，通过 HTTP 接口调用。如果你再分发包含它们的安装包，需要自行遵守其许可（提供对应源码等）。

---

## 素材、商标与侵权说明

### 1. 商标与游戏本体
- **Minecraft** 是 Microsoft Corporation / Mojang Studios 的注册商标与作品；
- 本项目是**第三方非官方启动器**，与 Mojang、Microsoft、PCL、HMCL、OpenList 官方**均无隶属或背书关系**；
- 本仓库**不包含**任何 Minecraft 游戏本体、客户端 jar、资源/音效/语言文件、Mod、整合包、皮肤包；这些内容一律由用户在本地提供，或从官方/第三方服务按其条款获取；
- 使用原版登录与多人游戏需要**正版账号**；离线模式仅供个人测试与自建服务器使用，请遵守 [Minecraft 使用条款](https://www.minecraft.net/eula)。

### 2. 内置占位素材
- `Core/Theming/BuiltinSkins.cs` 内含 **Steve / Alex 的 64×64 默认皮肤**（Mojang 默认皮肤），仅作为「离线账户无自定义皮肤」时的**占位渲染**，不含任何付费或第三方作者素材；如权利人要求，可立即移除或改为纯色占位；
- UI 图标/配色为自制，未使用 PCL、HMCL 等启动器的图标与界面素材。

### 3. 不随仓库分发的素材
- 旧 Electron 版曾使用的**背景壁纸、整合包封面、Mod 图标**等（多为第三方版权作品）**未**进入本仓库；本仓库的 README 也不使用这类图片；
- 用户在本机设置的背景图、皮肤、截图、存档，均只存在于用户自己的数据目录，不进版本库。

### 4. 侵权处理
如果你是本仓库中某项素材/代码/名称的权利人，认为使用不当：
1. 请在 Issues 中提出（或邮件联系仓库维护者），说明**具体文件/位置 + 权利证明 + 期望处理方式**；
2. 我们会在**核实后 72 小时内**删除、替换或补充授权说明；
3. 对明显侵权的素材，采取「先下架、再沟通」的原则。

### 5. 免责声明
本项目按 **“AS IS”** 提供，不附带任何明示或暗示担保。使用本软件造成的**存档损坏、账号被风控/封禁、数据丢失、违反第三方服务条款**等后果，由使用者自行承担；请务必先备份 `saves/` 与账户配置。

---

## 文档

- [微软正版登录（Azure 客户端 ID）配置教程](docs/微软正版登录教程.md)
- [网盘网关模块设计](docs/网盘网关模块设计.md)（内嵌 WebView2、自动登录、Cookie 抓取与自动挂载）
- [云存档重做规格](docs/云存档重做-规格.md)（远端布局、勾选打包、还原策略）

---

## 致谢

- 思路与交互大量参考 [PCL2](https://github.com/Hex-Dragon/PCL2)（作者 龙腾猫跃）与 [HMCL](https://github.com/HMCL-dev/HMCL)，向这些长期维护的开源启动器致敬；
- 感谢 [OpenList](https://github.com/OpenListTeam/OpenList) / Alist 社区提供的网关能力，让个人网盘同步成为可能；
- 感谢 [Modrinth](https://modrinth.com/)、[CurseForge](https://www.curseforge.com/)、[BMCLAPI](https://bmclapi2.bangbang93.com/) 提供的公开接口与镜像；
- 感谢所有 Mod / 整合包 / 皮肤作者——没有他们的作品，启动器毫无意义。

---

<p align="center">Made with ❤️ for Minecraft Java Edition · 非官方项目</p>
