# CMC — Cloud Minecraft Launcher

一个对标 PCL 的 **Minecraft Java 版启动器**，核心差异化能力是**通过个人云盘（夸克 / 百度 / 迅雷 / WebDAV）同步每个整合包的设置与存档**。

当前进度：**P0 脚手架 + P1 原版下载与启动已跑通**（1.21.4 / 26.3 可下载、校验、自动装 Java、离线账户进主菜单），**P2 进行中**（Fabric / Quilt 一键安装已跑通；Forge / NeoForge 安装器、模组静默更新待接入）。PCL 的四项通用设置（进程优先级 / 窗口大小 / 启动器可见性 / 内存管理 GC）已对齐。后续阶段的规划见文末路线图。

---

## 技术栈

| 层 | 选型 |
| --- | --- |
| 外壳 | Electron 45（主进程 Node 24）+ electron-vite 6 + electron-builder |
| 渲染 | React 19 + TypeScript 5.9 + Tailwind CSS 4 |
| 状态 | 纯 JSON 文件（`CMC/settings.json`、`CMC/accounts.json`、`versions/<id>/CMC/instance.json`），不引入原生模块 |
| 启动核心 | 自研（不依赖 `minecraft-launcher-core`）：版本 JSON 合并 → rules 求值 → 库/资源/原生库下载校验 → 参数拼装 → spawn |
| 账户 | 离线（MD5 UUID）已可用；正版 MSA device code、皮肤站 authlib-injector 见路线图 |

## 环境要求

* **Node ≥ 22.13**（pnpm 11 的硬性要求）。本机系统 Node 是 22.12，因此 `pnpm` 通过一个全局包装脚本固定使用 DSH 自带的 Node 24：
  * `C:\Users\djc\.local\bin\pnpm.cmd`、`pnpx.cmd`（另有给 Git Bash 用的 `pnpm` / `pnpx`），内容就是
    `"…\dependencies\node\bin\node.exe" "…\dependencies\pnpm\bin\pnpm.cjs" %*`
  * 该目录已加入**用户 PATH**，**新开一个终端**即可直接 `pnpm -v`（应为 `11.28.5`）；已经开着的终端要重开才生效。
  * 这样不会影响系统里的 `node`（仍是 22.12，本项目工具链兼容）。

## 首次安装

```powershell
cd G:\mc启动器\CMC
pnpm install
pnpm run bootstrap:electron   # pnpm 11 跳过 electron 的 postinstall，需手动铺 dist
```

`scripts/bootstrap-electron.mjs` 从 npmmirror 下载 `electron-v45.5.0-win32-x64.zip` 并解压到 `node_modules/electron/dist`。**每次重装 node_modules 后都要重跑**。

## 常用命令

| 命令 | 说明 |
| --- | --- |
| `pnpm run dev` | 开发模式（热更新） |
| `pnpm run build` | 构建 `out/main`、`out/preload`、`out/renderer` |
| `pnpm run typecheck` | `tsc --noEmit` |
| `pnpm run test` | Vitest 单测（rules / maven / 架构过滤、offline UUID、版本合并、内存分配与 JVM 参数、账户存储、版本即实例、并发写 JSON） |
| `pnpm run smoke` | 纯 Node 端到端冒烟：下载 1.21.4 → 装 Java → 启动 → 判定是否进主菜单，结果写 `.cache/smoke/report.json` |
| `pnpm run smoke:ui` | 启动构建后的应用、截图到 `.cache/smoke/ui.png` 后退出 |
| `pnpm run bootstrap:electron` | 重新铺设 Electron 二进制 |

冒烟可用环境变量：`CMC_SMOKE_VERSION`（默认 1.21.4）、`CMC_SMOKE_USER`（默认 SmokeBot）、`CMC_SMOKE_RUN_MS`（默认 150000）、`CMC_SMOKE_MODE=java`（只打印 Java 扫描结果）。

## 目录布局（PCL 风格，便携）

首次启动会在**启动器所在目录**建好下面这棵树，整个文件夹可以直接拷走：

```
<启动器目录>/
├── .minecraft/                     # 游戏目录：所有版本、库、资源、存档都在这里
│   ├── versions/<版本id>/          # <id>.json + <id>.jar + natives/
│   │   └── CMC/instance.json       # 该版本的设置（等价 PCL 的 versions/<id>/PCL/）
│   ├── libraries/  assets/         # 原版库与资源（跨版本共享）
│   ├── jdk/<大版本>/               # 自动下载的 Java 运行时
│   ├── mods/ resourcepacks/ shaderpacks/
│   ├── saves/ config/ options.txt logs/
│   └── smoke-game/                 # 冒烟测试用的隔离存档目录
└── CMC/                            # 启动器私有数据（不会被游戏改动）
    ├── settings.json               # 内存、JVM 参数、背景图路径
    ├── accounts.json               # 账户列表（离线 / 正版 / 皮肤站）
    ├── background/wallpaper.*      # 自定义启动器背景
    ├── logs/cmc-YYYYMMDD.log
    ├── instances/<id>/instance.json  # 旧版实例元数据（仍可读取）
    └── tmp/proc/                   # 探测 Java 时的临时输出
```

* **版本即实例**：一个 `.minecraft/versions/<id>` 目录就是一份整合包/实例，名字就是版本名——和 PCL 完全一致；`versions/<id>/CMC/instance.json` 存这一份的设置（内存、加载器、上次启动时间）。
* 非隔离实例与官方启动器一样直接读写 `.minecraft`；开了「版本隔离」的实例把自己的 `saves/mods/config` 放在 `versions/<实例名>/` 下（等价于 PCL 的版本隔离）。
* 启动器目录解析顺序：`CMC_DATA_DIR`（绝对路径）→ 打包版 exe 所在目录 → 开发态仓库根 → 纯 Node 下的 `process.cwd()`。
* 旧布局（`<root>/devdata/shared/...`）在启动时自动迁移到 `.minecraft/` + `CMC/`，迁移失败只记日志、不阻塞启动。

## 下载源策略

* **游戏原版资源**：官方（piston-meta / piston-data / launchermeta）优先，失败自动回落 **BMCLAPI** 镜像。
* **Java**：**清华 TUNA Adoptium 镜像优先**（`mirrors.tuna.tsinghua.edu.cn/Adoptium/{major}/jdk/x64/windows/`，解析目录页取最新 zip），官网 Adoptium API 仅作兜底（其二进制重定向到 GitHub，国内常不可达）。
* **模组 / 资源包 / 光影 / 整合包**：固定 **Modrinth + CurseForge**（P3 实现）。
* **加载器版本列表**：Fabric / Quilt 用各自 meta（`meta.fabricmc.net`、`meta.quiltmc.org`）；Forge / NeoForge 读 `maven-metadata.xml`（**BMCLAPI maven 镜像优先，官方 maven 兜底**）。注意 BMCLAPI 的旧接口 `/forge/minecraft/{mc}` 现在返回 500，已不再使用。
* **断点续传**：所有下载先写 `<文件>.part`，失败重试时带 `Range` 续传；续传一律以追加模式写入（早期版本用了 `flags:'w'`，会把已下载的部分截断，导致个别资源文件永久下载失败），并且哈希/尺寸不匹配时删除 `.part` 重新开始。资源文件整批失败后会以并发 4 再补一轮。

## 加载器一键安装（P2-b：Fabric / Quilt）

下载页选好「游戏版本 → 加载器 → 加载器版本」后点「下载 / 校验文件」，加载器版本会以一条独立版本记录落盘，之后和原版一样出现在启动页的版本下拉里。

流程（`install.ts` 的 `installLoader()`）：

1. `loaderVersionId()` 拼出 id，例如 `fabric-loader-0.19.3-1.21.4`（PCL / 官方启动器同名）。
2. 先把父版本（如 `1.21.4`）的版本 JSON 下载并保存到本地——加载器 profile 里的 `inheritsFrom` 才能被解析。
3. 拉加载器 profile（`meta.fabricmc.net/v2/versions/loader/{mc}/{loader}/profile/json`，Quilt 用 `meta.quiltmc.org/v3/...`），写入 `versions/<id>/<id>.json`。
4. 复用原版安装流水线跑一遍：库、客户端 jar（从父版本继承）、资源、原生库、`install.json` 标记（带 `mcVersion` 与 `loader` 字段，版本列表据此显示加载器徽标）。

一个容易踩的坑（已修）：**库去重键必须包含 classifier**。1.21.4 起原生库是「与 jar 同 group:artifact、不同 classifier」的独立条目（`org.lwjgl:lwjgl:3.3.3` 与 `org.lwjgl:lwjgl:3.3.3:natives-windows`），早先按 `group:artifact` 去重会把 25 个原生库全丢掉——表现是启动即 `Failed to locate library: lwjgl.dll`。

验证（`CMC_SMOKE_LOADER=fabric:0.19.3`）：Fabric 1.21.4 全流程安装 → 启动 → 进主菜单，命中 `Setting user / Backend library / OpenAL initialized / Sound engine started / Created:`；同时原版 1.21.4 回归通过。

## 加载器一键安装（P2-c：Forge / NeoForge）

Fabric / Quilt 有现成的 profile JSON，Forge 与 NeoForge **没有**——官方只提供安装器 jar。所以这两家走的是「下载安装器 → 跑 `--installClient` → 接管它产出的版本」：

1. `src/main/core/forge.ts` 的 `installerSource()` 拼出文件名与两个下载源：
   - Forge：`forge-<mc>-<build>-installer.jar`，BMCLAPI maven 优先，`maven.minecraftforge.net` 兜底；
   - NeoForge：`neoforge-<build>-installer.jar`，BMCLAPI maven 优先，`maven.neoforged.net` 兜底。
2. **先写 `launcher_profiles.json`**：安装器没有它会直接退出并打印 `There is no Minecraft launcher profile in "...", you need to run the launcher first!`（实测）。CMC 是便携启动器，从来不会生成这个文件，所以 `ensureLauncherProfiles()` 补一份 `{"profiles":{},"settings":{},"version":3}`，已存在则不动。
3. 用当前版本要用的 Java 跑 `java -jar <installer> --installClient <.minecraft>`，stdout/stderr 重定向到 `.minecraft/…/CMC/logs/installer-<loader>-<mc>-<build>.log`（沙箱下 pipe stdio 会 `spawn EPERM`，和 `spawnGame` 同一套做法），日志逐行回显到「运行日志」与任务管理。
4. 安装器退出码 0 后，`detectInstalledVersion()` 扫描 `versions/`，找出**新出现的、`inheritsFrom` 等于目标 MC 版本、名字里带加载器的**那个目录（Forge 是 `<mc>-forge-<build>`，NeoForge 是 `neoforge-<build>`，不能靠猜）。
5. 如果用户填了自定义版本名，`renameVersion()` 会移动目录并把 JSON 里的 `id` 改掉（Minecraft 认 `id` 字段）。
6. 最后复用 `installVanilla()` 补齐原版客户端 jar、资源文件、原生库与 `install.json` 标记——安装器只负责加载器那部分，原版资产仍由我们自己的镜像策略下载。

**NeoForge 的镜像自愈**：它的安装器所有库都走 `maven.neoforged.net`，而这个域名在国内经常连接超时（`java.net.SocketTimeoutException`，安装器传 `--mirror` 也不生效）。所以 `runInstaller()` 会：

- NeoForge 直接先以 `--offline` 跑一轮（快速失败，不逐个库等 30 秒超时），Forge 先正常在线跑；
- 从安装器日志里解析 `Found no cached library at <本地路径>, expecting download from <URL>`；
- 用 `mirrorUrl()` 把 `maven.neoforged.net/releases/`、`maven.minecraftforge.net/`、`files.minecraftforge.net/maven/` 改写成 `bmclapi2.bangbang93.com/maven/`，并发 6 把缺的 jar 直接塞进 `libraries/`（原 URL 兜底）；
- 再跑一轮 `--offline`，最多 4 轮。实测 NeoForge 21.1.80 / MC 1.21.1 两轮即可装完并进主菜单。

进度阶段里新增了 `installer`（任务管理显示「运行加载器安装器」）。启动日志的加载器横幅也扩了：Forge/NeoForge 打的是 `Forge mod loading, version …` / `NeoForge mod loading, version …`，不再是 Fabric 那种 `Loading Minecraft … with X Loader`，两条正则都会识别并输出「已加载 Forge 47.4.29（Minecraft 1.20.1）」。

验证命令：`CMC_SMOKE_VERSION=1.20.1 CMC_SMOKE_LOADER=forge:47.4.29 node .cache/smoke/launch-smoke.js`、`CMC_SMOKE_VERSION=1.21.1 CMC_SMOKE_LOADER=neoforge:21.1.80 node .cache/smoke/launch-smoke.js`。

## 自定义版本名（对齐 PCL）

下载页的「版本名称（可选）」留空时用默认名：**原版＝MC 版本号**（如 `1.20.1`），**加载器＝`<MC版本>-<加载器> <加载器版本>`**（如 `26.3-Fabric 0.20.1`、`1.20.1-Forge 47.4.29`），由 `src/shared/loaders.ts` 的 `defaultVersionName()` 生成 —— 与 PCL 的整合包命名习惯一致，启动页一眼就能看出这个版本是什么组合。填了就覆盖默认名，例如填「落幕曲」→ `versions/落幕曲/`：

- `install.ts` 的 `sanitizeVersionName()` 把 `<>:"/\|?*` 和控制字符换成 `_`，去掉尾部点与空格，再截到 64 字。
- `uniqueVersionId()` 冲突时自动加后缀（`落幕曲 (2)`、`落幕曲 (3)`），不会覆盖已有整合包。
- 原版别名安装走 `InstallOptions.aliasOf`：远程 JSON 仍按 `1.21.4` 解析，落盘时把 `id` 改成目标名，所以 `versions/落幕曲/落幕曲.json` + `落幕曲.jar` 都能自洽。

### 为什么"选了 Fabric 启动却是原版"

启动页的下拉默认取「最近安装的版本」，早期实现取的是 `list[0]`（MC 版本号最新），那常常是纯原版那一条 —— 于是点「启动游戏」跑的是原版，而不是刚装好的 `fabric-loader-...`。现在：

- 选择会记进 `localStorage`（`cmc.versionId`），重开启动器仍指同一个版本；
- 没有记录时取「`installed` 中 `installedAt` 最新」的那条；
- 安装完成后自动选中并记住刚装的那条。

验证：`game-stdout.log` 里若有 `Loading Minecraft 26.3 with Fabric Loader 0.20.1`，就说明确实加载了 Fabric（无 mod 时游戏画面与纯原版一致，只能靠这行日志区分）。启动器也会在运行日志里打一行 `已加载 Fabric 0.20.1（Minecraft 26.3）`。

## 版本图标（内置 + 自定义）

**图标库位置：`<启动器目录>/CMC/icons/`**（`blocks/` + `loaders/` 两个子目录，外面直接丢图片也会被识别）。启动器第一次打开图标面板时会把内置素材复制进去，之后不再覆盖——所以你自己换掉同名文件就能永久生效。

内置素材全部取自官方来源（`node scripts/fetch-icons.mjs` / `pnpm icons` 可重新生成）：

| 图标 | 来源 |
|---|---|
| 圆石 / 命令方块 / 金块 / 草方块 / 土径 / 铁砧 / 红石块 / 红石灯（开·关）/ 鸡蛋 | **游戏本体客户端 jar 内的原版材质**（`assets/minecraft/textures/...`），离线可用 |
| 布料（Fabric） | `https://fabricmc.net/assets/logo.png` |
| 拼布（Quilt） | Modrinth CDN 的 QSL 项目图标 |
| 铁砧（Forge） | `https://files.minecraftforge.net/static/images/logo.svg` |
| 放大镜（OptiFine） | `https://optifine.net/favicon.ico`（官方站点图标，像素风放大显示） |
| 狐狸（NeoForge） | **官方 128×128 图标**：`neoforged.net` 在本网络不可达，改从 NeoForge 仓库 `docs/assets/neoforged.ico`（固定 commit `100a9af5`）用 `gh api` 取回，再由内置 Python + Pillow 转 PNG |

用法：**版本设置 → 概览 →「选择版本图标」** 打开九宫格面板（「自动」= 跟随加载器内置图标）；也可以「从文件选择…」直接挑自己的图。选中的图会复制进 `versions/<id>/CMC/icon.<ext>`，路径写进该版本的 `instance.json`，所以版本目录是自包含的（换机器 / 云同步都跟着走）。

**装完自动带图标**：每次安装（原版或加载器）成功后，主进程会调 `applyDefaultIcon(versionId, loaderType)`——原版给草方块、Fabric 给布料、Forge 给铁砧、NeoForge 给狐狸……已有自定义图标的版本**不会被覆盖**（只填空）。下载页安装卡左上角会**实时预览**这次会用的图标（切加载器就换图），装完在启动页版本下拉里也能看到。

## 删除版本

启动页版本下拉里，每一行右侧都有垃圾桶按钮：点它会弹出**红色确认窗**（列出该版本的 ID、目录、加载器与 Minecraft 版本，提醒存档 / 模组 / 配置会一起删除），确认后才真正执行。两个保护：路径里出现 `/`、`\`、`.`、`..` 直接拒绝；正在运行的版本不允许删除（先点「结束游戏」）。删除只动 `versions/<id>` 一个目录，共享的 `libraries` / `assets` / `jdk` 不受影响。

渲染层通过 `version:icon` 拿 `data:` URL（dev 页面是 http，读不了 `file://`）；原版 16×16 材质用 `image-rendering: pixelated` 放大，保持像素风。「恢复默认图标」把 `icon` 置回 `null`。

`src/renderer/src/components/LoaderIcons.tsx` 仍保留 6 个手绘 SVG 作为**兜底**（图标库不可用时使用，例如打包时忘了带 `res/icons`）；平时界面显示的是真实素材。

## 模组更新提示（P2-d，静默）

「版本设置 → Mod 管理」右上角有个不起眼的「检查更新」链接，点它才会发请求，**不会主动弹窗、不会自动替换任何文件**——结果只在这张卡片里出现一行文字。

- 数据来源只有 Modrinth（不需要 API Key；CurseForge 需要企业 Key，P3 再接）。两个批量接口：`POST /v2/version_files` 用 jar 的 SHA1 查出「装的是哪个版本」，`POST /v2/version_files/update` 带上本版本的 `loaders` + `game_versions` 查出「当前 MC 版本下最新的兼容版本」；200 个模组也只有 2 次请求。
- 只有 `版本 id 不同` 才算有更新；每条显示 `旧版本号 → 新版本号`、非正式版会标「测试版 / 内测版」，右侧是 Modrinth 版本页链接，自行决定下不下。
- jar 里的元数据优先读 `fabric.mod.json`，其次 `META-INF/neoforge.mods.toml` / `META-INF/mods.toml`；`.disabled` 的模组与坏 jar 会被跳过（坏 jar 只记日志）。
- 返回 `{total, known, updates, error}`：`known` 是 Modrinth 认识的 jar 数（本地自制 / 未发布的模组不算），网络失败时 `error` 有值而界面不崩。
- 单测覆盖：元数据解析（Fabric/Forge 两种）、跳过 `.disabled` 与非 jar、只报告有更新的 jar、网络错误不抛。

## 资源中心（P3-1：Modrinth 浏览与一键安装）

「下载 → 社区资源」里的 **Mod / 整合包 / 数据包 / 资源包 / 光影包** 现在都是真的浏览器（数据来自 Modrinth，无需 API Key），布局对齐 PCL：

- **搜索卡**：`名称` 输入框、`来源`（当前只有 Modrinth）、`版本` 下拉（默认 `全部`，即不加 MC 版本限制；也可挑具体版本浏览）、**`加载器` 下拉**（全部 / Fabric / Quilt / Forge / NeoForge）、`类型` 下拉（各分类对应的 Modrinth category），加 `搜索` / `重置条件` 两个按钮。从版本设置点「下载 …」跳过来时，`版本` 与 `加载器` 会**直接选成该版本的条件**（右侧同时显示 `安装到 <版本> · Minecraft <mc> · <加载器>`），此时点「重置条件」只清空名称/类型/排序，**仍保留这组版本 + 加载器条件**（实测重置后仍是 26.3 + Fabric，共 11134 个结果）。
- 右侧一行是 `共 N 个结果 · 第 x / y 页` + `上一页` / `下一页`（每页 20 条）。
- **结果行**：图标、`标题 | slug`、分类标签、两行简介，底部一行 `◎ 加载器 1.16+` / `↓ 2.58 亿` / `↑ 11 小时前` / `◎ Modrinth`。
- **展开详情**：`转到 Modrinth` / `转到 MC 百科` / `复制名称` 按钮（前两个都走系统浏览器：`shell.openExternal`，主进程只放行 `http:`/`https:`）。MC 百科没有公开的词条 ID 映射，因此用**搜索链接** `https://www.mcmod.cn/s?key=<标题>&site=all&filter=0`（这是 PCL 在实例 Mod 页面用的同一种做法）；版本 chips（`全部` + 该项目的正式版，pre-release 过滤掉）；下面按「加载器 + MC 版本」分组折叠（如 `Fabric 26.3`），每行是一个具体文件：发布通道徽标（R/B/A）、`Sodium mc26.3-0.9.4-beta.2-fabric for Fabric 26.3`、`Fabric，sodium-…jar，下载 13.9 万次，更新于 4 天前，测试版`，右侧「安装」。
- 安装会解析 `required` 依赖（按 project 去重，能拿到 `version_id` 就用它，否则取该 MC 版本最新），连同前置一起下载到 `<gameDir>/<mods|resourcepacks|shaderpacks|datapacks>`，界面回显 `已安装 N 个文件到 mods/：…`。
- **前置资源**（对齐 PCL）：展开某个「加载器 + MC 版本」分组后，分组内先显示 `前置资源` 卡片——每个必需前置一行（图标、`Sodium | sodium`、具体文件名与大小、下载量、右侧「安装前置」按钮），下面才是 `版本列表`。顶部的 `自动安装前置` 复选框默认勾选；取消勾选后点「安装」只装本体，前置由用户按需点「安装前置」逐个装（两条路径都验证过：勾选时 Iris 一次拉 Iris + Sodium；取消后先只落 Iris，再点「安装前置」补上 Sodium）。
- 实测例子：装 Iris Shaders（1.11.7+mc26.3）→ 自动带上 Sodium，`已安装 2 个文件到 mods/`；单装 Sodium 也能从分组列表的「安装」直接落到 `versions/测试/mods/`。
- 三个 Modrinth API 细节（踩过）：`/search` 的 `facets` 必须是**字符串数组的数组**（`[["project_type:mod"],["versions:1.21.4"]]`），多嵌套一层 JSON 会 `HTTP 400`；批量取版本要用 `GET /versions?ids=[...]`（不是 POST）；搜索命中里的 `versions` 是 MC 版本、`categories` 混着加载器与分类（用 `LOADER_TAGS` 拆开）。
- 图标来自 `cdn.modrinth.com`，因此 `index.html` 的 CSP 从 `img-src 'self' data:` 放宽到 `img-src 'self' data: https:`（`connect-src` 不变，所有网络请求仍在主进程）。

## 整合包导入（P3-2：Modrinth / CurseForge / MultiMC / HMCL / 通用压缩包）

「下载 → 社区资源 → 整合包」顶部有两个入口：**`选择整合包…`**（`.zip` / `.mrpack` / `.7z`）与 **`选择懒人包文件夹…`**（直接指向「客户端」这类整包目录）。也可以把压缩包**或整个文件夹直接拖进窗口**（拖动时窗口中央出现「松开导入整合包」提示，松开后切到整合包页并弹出识别结果）。

> 拖放读到的是 **preload 里的 `webUtils.getPathForFile(file)`**，不是 `File.path`——Electron 32 起已经移除了 `File.path`，用它的话拖放会静默失效（表现就是「拖不进去」）。路径拿不到时（例如目录或个别环境）会退回到读字节交给主进程落盘识别，超过 256 MB 则提示改用按钮，避免把几个 G 的包读进内存。

包怎么读：**不用 `adm-zip`**（它 `readFileSync` 整包进内存，2 GiB 以上直接 `ERR_FS_FILE_TOO_LARGE`），改用 Windows 自带的 bsdtar（`%SystemRoot%\System32\tar.exe`，`src/main/core/archive.ts`）。它能流式读 ZIP64 / 7z / tar，4.3 GB 的包也能在 2 秒内列出目录；中文名按 ANSI 码页输出，用 `TextDecoder('gbk')` 还原。路径含 emoji 时先取 8.3 短名，再不行就把父目录 junction 到 ASCII 临时目录，bsdtar 才不会 `Failed to open`。

支持的容器（都是 ZIP，只是元数据文件不同；`src/main/core/modpack.ts` 的 `inspectModpack()` 按顺序探测）：

| 格式 | 识别标志 | MC 版本 / 加载器来源 |
| --- | --- | --- |
| Modrinth | `modrinth.index.json` | `dependencies.minecraft` + `fabric-loader` / `quilt-loader` / `forge` / `neoforge` |
| CurseForge | `manifest.json` 里有 `minecraft` | `minecraft.version` + `modLoaders[0].id`（`forge-47.2.0`、`fabric-0.15.11`，也兼容 `1.20.1-forge-47.2.0`） |
| MultiMC / Prism | `mmc-pack.json` | `components[]` 里的 `net.minecraft` 与加载器 uid；名字读 `instance.cfg` 的 `name=` |
| HMCL | `modpack.json` | 压缩包内 `versions/<id>/<id>.json` |
| 通用 | 以上都没有 | 同上，从版本 JSON 的 `id` / `inheritsFrom` 猜；连 `mods/`、`versions/`、`.minecraft/` 都没有时给「可能不是整合包」警告 |

导入前会先弹摘要（格式 / 整合包名 / Minecraft / 加载器 / 下载项数量 / 未解析数量 / 覆盖目录 / 警告），确认后才开始。摘要里还能填 **版本名** 和 **存放位置**（懒人包与直装包默认解压到 .minecraft，也可以选任意目录；选到别处时会在 .minecraft/versions/<版本>/ 镜像一份版本 JSON 让启动器能列出来，实例的 gameDir 指向真正的解压位置）：

1. 有加载器就复用一键安装（Fabric/Quilt 走 meta、Forge/NeoForge 走官方 installer + 镜像自愈），没有就装原版；
2. 把实例设为**隔离**（存档/模组/配置都放 `versions/<版本>/`，和 PCL 的整合包一致），并按摘要里给的名字写 `instance.json`；
3. 下载清单里的文件（`downloadMany` 并发 8、校验 sha1/size）到对应目录，失败的只记日志不中断；
4. 解压覆盖目录（Modrinth 的 `overrides` / `client-overrides`，CurseForge 的 `overrides`，MultiMC/HMCL/通用的 `.minecraft`——通用包会剥掉 `.minecraft/` 前缀并跳过 `versions/`）；
5. 在 `versions/<版本>/CMC/modpack.json` 写一份来源标记（格式、整合包名与版本、作者、MC、加载器、导入时间、文件数、覆盖文件数），后面做云存档与「重装整合包」时能认出来。

CurseForge 的特殊处理：它的导出清单里**只有 projectID / fileID**，没有下载地址。CMC 用 `https://api.cfwidget.com/<projectID>` 取该项目的文件列表（每个项目一份大 JSON，做了内存缓存），再按 `https://mediafilez.forgecdn.net/files/<fileId/1000>/<fileId%1000>/<文件名>` 拼出直链（另带 `edge.forgecdn.net` 兜底）。实测 `jei-26.3-neoforge-31.23.0.131.jar` → 200、7118445 字节。

实测：用 1.21.4 + Fabric 0.19.3 的 `.mrpack`（带一个 `overrides/config` 文件）导入 → 生成 `versions/1.21.4-Fabric 0.19.3/`（含 `install.json`、`CMC/modpack.json`、`config/cmc-demo.json`），启动日志 `Loading Minecraft 1.21.4 with Fabric Loader 0.19.3` 并进入主菜单。

**覆盖文件（overrides）怎么解压**：早期版本对每个 override 目录都「整包解到临时目录 → 复制出来」，1.17 GB 的包等于解压两遍再拷一遍，任务页就会长时间停在「解压整合包 99%」。现在用 bsdtar 的 `--include` 边过滤边解压，直接写进游戏目录（`extractAll(path, destDir, { stripComponents, include: ['overrides/*'], onProgress })`），实测 1.17 GB 包 / 1025 个覆盖文件 **3.16 秒**完成，进度按文件数与字节实时上报（驱动任务页的「磁盘速度」）。

## 已知环境坑（都在代码里做了规避）

1. **G: 盘上的 pnpm junction 是畸形的**（目标被写成 `\??\Global\G:\…`），Node 的 `realpathSync` 不解析 → `ERR_MODULE_NOT_FOUND`。必须用 `pnpm-workspace.yaml` 的 `nodeLinker: hoisted` + `publicHoistPattern: ['*']`（`.npmrc` 里写这些键会被 pnpm 11 忽略）。
2. **受限环境下 `stdio: 'pipe'` 直接 `spawn EPERM`**（命名管道被禁）。因此：进程探测走 `util/proc.ts`（输出重定向到文件再读回），游戏进程走 `launch.ts` 的文件日志 + tail 轮询。
3. **Electron 沙箱下 `%TEMP%` 不可写**（`EPERM: open …\cmc-proc\capture-*.log`）→ 探测临时文件改放 `<dataRoot>/tmp/proc`。
4. **`ELECTRON_RUN_AS_NODE=1` 会让 `electron .` 退化成纯 Node**（`app` undefined，报 `Cannot read properties of undefined (reading 'isPackaged')`）。普通终端没有这个变量，但 **DSH / 部分 IDE 终端会带**，在里面跑 `pnpm run dev` 前先 `Remove-Item Env:ELECTRON_RUN_AS_NODE`；`scripts/smoke/ui-shot.mjs` 已自动清除。
5. **本机 Chromium 沙箱无法初始化**：不加参数启动直接 `0xC0000005` / `0x80000003`，而 `app.commandLine.appendSwitch('no-sandbox')` **加得太晚、不生效**——必须是真正的命令行参数。所以 `dev` / `preview` 脚本写成 `electron-vite dev -- --no-sandbox`（electron-vite 会把 `--` 之后的参数透传给 Electron）。另外 `%APPDATA%\Electron` 也不可用，dev 模式把 userData 改到 `<repo>/.cache/electron-userdata`；打包版若在自己机器上闪退，可设 `CMC_NO_SANDBOX=1`（仅影响沙箱，不改其它行为）。
6. **PowerShell 的 `Invoke-WebRequest` / `curl.exe` TLS 失败**（`SEC_E_NO_CREDENTIALS`），联网验证一律用 Node。

## 代码结构

```
src/main/
├── index.ts            应用入口、单窗口、dev 截图钩子
├── ipc.ts              IPC 注册与 launch 编排
├── paths.ts            数据目录解析
├── electron.ts         惰性获取 electron 模块（便于纯 Node 测试/冒烟）
├── core/
│   ├── version.ts      版本清单、版本 JSON 合并（inheritsFrom）
│   ├── loader.ts       Fabric / Quilt / Forge / NeoForge 版本列表与 profile
│   ├── localVersions.ts 扫描本地 `versions/`，识别版本与加载器
│   ├── rules.ts        Mojang rules 求值
│   ├── maven.ts        maven 坐标 → 仓库路径、库解析（含本机架构过滤）
│   ├── assets.ts       资源索引与并发下载
│   ├── natives.ts      原生库解压
│   ├── java.ts         Java 扫描 / 选择 / 镜像下载
│   ├── install.ts      原版安装流水线（jar + 库 + 资源 + 原生库 + 标记）
│   ├── memory.ts       内存分配（PCL 四阶段自动 / 夹取 / 分段条数据）
│   └── launch.ts       参数拼装与进程管理
├── net/{urls,download}.ts   多源候选、断点续传、并发与校验
├── store/{settings,accounts,instances,versionDetail,tasks,icons}.ts
├── ai/                  AI 崩溃分析（可选，默认关闭）
│   ├── config.ts        配置与密钥（DPAPI 加密）、Agent 预设落盘
│   ├── context.ts       退出分类 + 崩溃上下文采集 + 脱敏 + 体积裁剪
│   ├── reports.ts       报告落盘 / 列表 / 读取 / 删除 / 裁剪
│   ├── provider.ts      三种提供方的公共接口与 SSE 解析
│   ├── providers/       http（OpenAI 兼容）/ anthropic / agent
│   ├── bridge.ts        onExit → 分类 → 落盘 → 自动分析（含 2 分钟冷却）
│   └── index.ts         配置视图、测试连接、分析编排
├── auth/offline.ts
└── util/{fsx,log,proc,memoryOptimize,processPriority,visibility}.ts
src/renderer/            React UI（启动 / 下载 / 设置 / 更多 四页签 + 版本设置页 + 日志面板）
├── components/Icons.tsx          内联 SVG 图标（启动/下载/设置/更多/返回/方块/垃圾桶/警告）
├── components/MemoryCard.tsx     内存分配卡（自动/自定义 + 已用/分配/空闲分段条）
├── components/VersionPicker.tsx  版本下拉（图标 + 每行删除按钮）
├── components/ConfirmDialog.tsx  红色确认窗（删除等破坏性操作）
├── components/TaskCenter.tsx     PCL2 风格任务页（总进度/速度/剩余 + 阶段列表）
├── components/AiSettingsCard.tsx AI 分析设置卡（总开关/提供方/Key/采集项/预览）
├── components/AiReportDialog.tsx 崩溃报告对话框（六节渲染 + 复制/重分析/删除）
├── components/VanillaDownload.tsx 下载页：最新版本卡 + 正式/预览/远古/特殊分组 + 安装卡
└── components/VersionSettings.tsx 版本设置页（概览 / 设置 / Mod 管理 / 快捷方式）
src/preload/index.ts     contextBridge 暴露 `window.cmc`
src/shared/{types,ai,gc,loaders}.ts  跨进程类型、IPC 通道常量与纯逻辑
res/icons/**             内置图标（原版材质 + 加载器官方 logo），首次运行拷进 `CMC/icons/`
res/agents/*.json        本地 agent 预设，首次运行拷进 `CMC/ai/agents/`
docs/ai-analysis.md      AI 分析的完整说明（触发条件/提供方/脱敏/报告结构/排错）
```

## 排错：窗口闪一下就没

启动瞬间退出（看不到 Mojang 加载画面）几乎都是 **JVM 参数被拒**：`Unrecognized VM option`、`Improperly specified VM option`、`VM option ... is experimental`。JVM 在 Minecraft 代码执行前就 abort，所以只看到一闪。

* 启动器的默认参数只保留稳定项（`-XX:+UseG1GC`、`-XX:MaxGCPauseMillis=50`、`-XX:+ParallelRefProcEnabled` 与 UTF-8 三项），**不再下发任何 G1 堆尺寸调优**：`-XX:G1NewSpaceSizePercent` 根本不存在，`-XX:G1NewSizePercent` 在 JDK 25 上是实验性选项（需 `-XX:+UnlockExperimentalVMOptions`）。
* 旧版本写入 `settings.json` 的这两个参数会在读写时被 `sanitizeJvmArgs()` 自动剔除。
* 崩溃时日志面板会打印一行 `[system] 启动失败：…`，把上面的英文错误翻译成可操作的中文提示。

看真实报错：`<启动器目录>/.minecraft/logs/game-stdout.log` 与 `game-stderr.log`（启动器用文件重定向而不是管道，避免沙箱下的 `spawn EPERM`）。

## 排错：`Failed to extract lwjgl library` / `Failed to locate library: lwjgl.dll`

26.x 把原生库当普通 classpath 依赖，由 LWJGL 在运行时解压到 `-Dorg.lwjgl.system.SharedLibraryExtractPath`（`<版本目录>/natives/lwjgl`）。LWJGL 的 `SharedLibraryLoader.canWrite` 在**目录已存在**时要求 `Files.isWritable(dir)` 为真——某些卷（如本机 G:）上这个判定恒为 false，但实际写入是正常的，于是第二次及以后每次启动都会崩，第一次却成功（那会儿目录还不存在，走"新建目录"分支）。

启动器的处理：

* `maven.ts` 按本机架构过滤 `natives-*` classifier（26.x 的版本 JSON 没有 `os.arch` 规则，会把 `natives-windows-arm64` 一起塞进 classpath）。
* `install.ts` 的 `ensureNativesExtracted()` 在安装与每次启动前：把本机 DLL 提取到 `<natives>/java` 并同时铺到 `<natives>`（兼容老版扁平 `java.library.path`），然后**清空** `natives/{lwjgl,jna,netty}` 的旧解压内容，让 LWJGL 重新走新建目录分支。

于是即使 LWJGL 解压失败，DLL 也已经在 `java.library.path` 上，游戏仍能启动；正常情况下清空后解压也会成功。


## 界面结构

顶栏是六个带图标的页签：**启动 · 下载 · 设置 · 更多 · 云存档 · AI 分析**，右侧固定为运行日志面板。

* **启动**：只列*本地*游戏版本（扫描 `<启动器目录>/.minecraft/versions`，PCL 风格），下拉选中即启动；「版本设置」按钮进入该版本独立的设置页；「账户」卡片管理离线账户（正版 / 皮肤站登录在 P5 接入，数据结构已按三种类型预留），右上角 `+` 添加账户。
* **版本设置**（针对当前选中的版本）：左侧一排分区按钮，右侧只显示当前分区——**概览**（改版本名 / 描述 / 图标、打开版本文件夹）、**设置**（单版本内存、Java 运行时、附加 JVM 参数、窗口大小、版本隔离）、**Mod 管理** / **资源包** / **光影** / **数据包** / **投影** 五个文件管理页（顶部右侧统一是「下载 …」「检查更新」（仅 Mod）「打开文件夹」三个按钮，下面是文件列表，勾选即启用/停用，本质是给文件名加 / 去 `.disabled`）、**截图**（`screenshots/` 的画廊，主进程用 `nativeImage` 生成 360px JPEG 缩略图，点开看大图）、**快捷方式**（版本 / 存档 / Mod / 日志文件夹）。改动写回 `versions/<id>/CMC/instance.json`；「下载 …」会跳到下载页并带上当前版本与加载器（`安装到 <版本> · Minecraft <mc> · <加载器>`）。
  - 各分区的目录与识别规则：Mod 认 `mods/*.jar`、资源包认 `resourcepacks/*.zip`、光影认 `shaderpacks/*.zip`、数据包认 `datapacks/*.zip`、**投影认 `schematics/*.{litematic,schematic,nbt}`**（投影没有对应的 Modrinth 项目类型，所以这页只有本地文件管理与「打开文件夹」，不给下载按钮）。
* **下载**：左栏是分类列表——「原版游戏」+「社区资源」（Mod / 整合包 / 数据包 / 资源包 / 光影包，标着 `P3`，下载在 P3 接入），运行中时多一个「任务管理」入口。点「原版游戏」右栏展开 PCL 风格的原版页：顶部「最新版本」卡（最新正式版 / 最新预览版 + 发布日期），下面是「正式版 / 预览版 / 远古版 / 愚人节 · 特殊版本」四个折叠分组（版本多时组内可滚动）；**点任意版本会自动平滑滚动到底部的安装卡**（加载器 + 加载器版本 + 自定义版本名 + 「将安装：」摘要 + 下载按钮，卡头图标随加载器实时切换）。右栏在「原版页 ↔ 社区资源占位 ↔ 任务管理 ↔ 运行日志」间切换。
* **下载时的浮动入口**：任何页面右下角都会显示「下载中 xx.x%」胶囊按钮（没有运行中的任务时自动隐藏），点它直接跳到任务管理页。
* **设置**：进程优先级、窗口大小、内存分配（自动 / 自定义 + 启动前内存优化）、Java 运行时列表、启动器背景（图片存 `CMC/background/`）、目录（`.minecraft` / 启动器目录 / 日志）。
* **更多**：常用目录入口、重新扫描 Java、功能进度（P0–P5）与关于信息。
* **云存档**（P4 接入）：说明 `mcsave/` 的目录约定（每个版本一个目录、存档与 config 打包、冲突另存 `*.conflict-日期`）、提供打开 `.minecraft` 与启动器目录的入口；**在 P4 完成前不会上传任何文件**。
* **AI 分析**：整页是 AI 崩溃分析的开关与配置（总开关 / 自动分析 / 提供方 / Key / 采集项 / 体积上限 / 预览 / 高级），下方是已存报告列表（时间、版本、提供方、六节是否齐全），点条目打开报告。
* **顶栏的 AI 开关**：「AI 分析」页签里内嵌一个小开关，直接切换总开关（不跳页面），状态与设置页、`CMC/ai/config.json` 同步。

## 任务管理（对齐 PCL2 的任务页）

`src/main/store/tasks.ts` 在主进程维护任务列表，`src/renderer/src/components/TaskCenter.tsx` 渲染：

* 每个安装任务有固定阶段：准备安装 → 获取版本清单 → 下载版本 JSON → 下载游戏主文件 → 下载支持库 → 解压原生库 → 下载资源文件 → 写入版本元数据；整合包导入多两步「下载整合包文件 → 解压整合包」。`updateTaskProgress()` 把 `Progress.phase` 映射到阶段，并记录每个阶段的 `done/total`。
* 总进度按**阶段均值**计算（`taskPercent`），不是按字节：资源阶段报的是文件数、jar 阶段报的是字节，混在一起会让进度条长时间停在 0%。「已下载」显示汇总的文件数。
* **下载速度与磁盘速度分开统计**：网络相位（`client`/`libraries`/`assets`/`modpackDownload`）进 `speedBps`，解压相位（`modpack`）进 `diskBps`。整合包解压会往磁盘写 1 GB+ 而几乎不下载，混在一个数字里就会出现「4.9 KB/s 却卡在 99%」的错觉。
* **取消**：卡片右上角的「取消」调用 `tasks:cancel` → `cancelTask()` 触发该任务绑定的 `AbortController`（安装链路共用 `launchController`），下载与解压都会立刻停下，任务标记为「已取消」。
* 任务通过 `cmc:tasks` 事件增量推给界面，渲染层首帧还会 `tasks.list()` 补一次，避免错过早期事件；已完成的任务保留 30 分钟再清理（`DONE_TTL_MS`）。
* 有任务运行时关闭启动器会中断下载，界面在这一栏下方有对应提示。

## 运行日志里的加载器提示

模组版本启动后会打印 `Loading Minecraft <mc> with <Loader> Loader <ver>`。启动器把这一行转译成一条 `system` 日志：

```
[13:53:09] system: 已加载 Fabric 0.20.1（Minecraft 26.3）
```

25 秒内没有出现这行、而实例本身是模组版本时，会提示「未检测到加载器启动信息…可能装成了原版版本」。这样即使整合包没装任何 Mod、画面和原版一模一样，也能一眼确认加载器到底跑没跑。

## 进程优先级（对齐 PCL）

设置页「进程优先级」三档，映射与 PCL `ModLaunch.vb:2111-2123` 完全一致：

| 选项 | Windows 优先级类 | 说明 |
| --- | --- | --- |
| 高 | `AboveNormal` | 优先保证游戏运行，可能造成其他程序卡顿 |
| 中（默认） | `Normal` | 平衡，也是 PCL 的默认值 |
| 低 | `BelowNormal` | 优先保证其他程序，适合挂机 |

启动器在游戏进程创建**之后**用一条 PowerShell：`$p.PriorityClass = '<class>'` 设置，并开启 `PriorityBoostEnabled`（窗口获得焦点时仍会提升）。设置完会**回读**一次 `PriorityClass` 做校验——因为 PowerShell 对「访问被拒绝」这类错误仍返回退出码 0，只看退出码会把失败当成功。任何失败都只写日志、绝不影响启动（`src/main/util/processPriority.ts`）。

## 启动器可见性（对齐 PCL）

游戏启动后启动器窗口怎么处理，五档对应 PCL 的 `LaunchArgumentVisible`（`PageSetupLaunch.xaml:62-70`，行为见 `ModLaunch.vb:2179-2196`），默认「保持不变」与 PCL 一样：

| 选项 | 启动后 | 游戏退出后 |
| --- | --- | --- |
| 游戏启动后立即关闭 | 窗口立刻隐藏 | 启动器进程退出 |
| 游戏启动后隐藏，游戏退出后自动关闭 | 窗口隐藏 | 启动器进程退出 |
| 游戏启动后隐藏，游戏退出后重新打开 | 窗口隐藏 | 窗口重新显示并聚焦 |
| 游戏启动后最小化 | 窗口最小化 | 不变 |
| 游戏启动后仍保持不变（默认） | 不变 | 不变 |

**为什么「立即关闭」是隐藏而不是真的退出**：Chromium 会把 Electron 的进程树放进一个 `KILL_ON_JOB_CLOSE` 的作业对象，主进程一退出，由它 `spawn` 的游戏进程会被一起干掉（实测：`detached: true` 也逃不掉）。所以 CMC 在「立即关闭」档位选择隐藏窗口、等游戏退出后再真正退出——用户看到的效果一致，游戏也不会被误杀。启动日志会打印 `launcher window action: hide|show|minimize|close`，便于排查。

## 窗口大小（对齐 PCL）

设置页「窗口大小」五档，取值与 PCL `LaunchArgumentWindowType`（`PageSetupLaunch.xaml:77-89`）一致，解析规则移植自 `ModLaunch.vb:1517-1538`：

| 选项 | 传给游戏的参数 | 说明 |
| --- | --- | --- |
| 全屏 | `--fullscreen` | 只传全屏开关，不传宽高 |
| 默认（PCL 默认） | `--width 854 --height 480` | 原版启动器的默认尺寸 |
| 与启动器尺寸一致 | `--width <窗口内容区宽> --height <窗口内容区高>` | 用 `BrowserWindow.getContentSize()`，已排除标题栏；拿不到窗口（CLI 冒烟）时回退 854×480 |
| 自定义尺寸 | `--width <宽> --height <高>` | 100–99999 夹取取整（PCL 的 `Math.Max(100, …)`）；个别老版本如 Forge 1.12.2 可能忽略高度 |
| 最大化 | `--width <主屏工作区宽> --height <主屏工作区高>` | 用 `screen.getPrimaryDisplay().workAreaSize`（不含任务栏） |

另外版本 JSON 里的 `${resolution_width}` / `${resolution_height}` 占位符也会被替换成解析后的尺寸（与 PCL 的 `Yield("${resolution_width}", …)` 相同）。启动日志会打印一行 `window size = 1280 × 720 (custom)` 便于排查。

### 版本设置里的「窗口大小」优先级更高

启动页选中的版本可以单独指定窗口大小：版本设置 → 设置 → 「窗口大小（这个版本单独生效）」。勾选「跟随全局」时不写任何值（`versions/<id>/CMC/instance.json` 里 `window: null`），用设置页的全局档位；取消勾选后写死一组 `{ mode, width, height }`。启动时的优先级是 **版本设置 → 全局设置**（代码在 `ipc.ts` 的 `startLaunch`）。

### 为什么改窗口大小「只有第一次生效」

Minecraft 把 `fullscreen:` 存进 `options.txt`，之后每次启动都以存档里的值为准，`--width/--height` 会被忽略——所以第一次改成非全屏后，再改回窗口化时游戏仍然是全屏。CMC 在启动前会把 `options.txt` 里的 `fullscreen:` 同步成当前设置（`src/main/core/optionsTxt.ts` 的 `applyWindowPreference()`，只改这一行、保留 CRLF；文件不存在时跳过），日志里会看到 `options.txt: fullscreen 已按窗口设置同步`。`overrideWidth/overrideHeight` 不动，那是全屏分辨率偏好。

## 内存分配（对齐 PCL）

设置页的「内存分配」卡和 PCL 一样先回答三个问题：**本机一共多少内存、别处已经占了多少、这个版本会拿到多少**。

* **自动配置**（默认）：移植 PCL `GetRam` 的四阶段算法——把「当前可用物理内存」按 100% / 70% / 40% / 15% 逐段发放，目标值随已装 Mod 数量增长（可装 Mod 的版本：`1.5 + mods/90`、`2.7 + mods/50`、`4.5 + mods/25` GB；原版：1.5 / 2.5 / 4 GB），最后**至少给系统留 1 GB**，结果按 512 MB 对齐。代码在 `src/main/core/memory.ts` 的 `autoMemoryMB()`。
* **自定义**：手动滑块（512 MB – 64 GB，512 MB 步进），保存到 `CMC/settings.json`。
* **单版本覆盖**：版本设置页的「跟随全局」勾选时（`memoryMB: null`），该版本用上面的全局结果；取消勾选才写死一个只对这个版本生效的值。启动时的优先级是 **本次传入 → 版本设置 → 全局**。
* **启动游戏前进行内存优化**：可手动「立即优化」，也可勾选在每次启动前自动跑。PCL 用 `NtSetSystemInformation(SystemMemoryListInformation)` 清 standby list（需要管理员提权 + ntdll 调用，Node 做不到）；CMC 走无提权的 `EmptyWorkingSet` 精简后台进程工作集：不需要管理员、不会动系统缓存、能回收一部分可用内存（实测可多出 ~200 MB），UI 文案里也如实写了这一点。实现见 `src/main/util/memoryOptimize.ts`。
* 硬件信息来自 `os.totalmem()/freemem()`，与 Windows 的「可用物理内存」一致；卡片每 2 秒刷新一次，分段条是 已使用 / 游戏分配 / 空闲 三段。

## 内存管理（GC）（对齐 PCL）

设置页的「内存管理（GC）」五档与 PCL 的 `LaunchAdvanceGC`（`PageSetupLaunch.xaml` 「内存管理」+ `ModLaunch.vb` `#Region "内存管理"`）一一对应，默认值与 PCL 相同（**调优 G1GC**）：

| 档位 | Java 21+ | Java 15–20 | Java 14 及以下 | 说明 |
| --- | --- | --- | --- | --- |
| 尽量使用 ZGC | 分代 ZGC | 非分代 ZGC | G1GC | ZGC 回收时几乎不卡顿，但内存占用更高 |
| 尽量使用分代 ZGC | 分代 ZGC | G1GC | G1GC | 只在 Java 21+ 用 ZGC |
| 标准 G1GC | G1GC | G1GC | G1GC | Mojang 官方参数 |
| 调优 G1GC | G1GC | G1GC | G1GC | PCL 调优参数（默认） |
| 自定义 | 不添加 | 不添加 | 不添加 | 只使用「附加 JVM 参数」 |

几条实现要点：

* **先发 `-XX:+UnlockExperimentalVMOptions`**。PCL 每个预设都先加这个参数，因为 `-XX:G1NewSizePercent` 在新 JDK 上属于实验选项——少这一句 JVM 会直接 abort（表现就是「窗口闪一下没了」）。
* **ZGC 有版本/系统门槛**：Java 15 起才有 ZGC，Java 21 起才有分代 ZGC，且需要 Windows 10 1809（build 17763）以上；不满足时自动回落到 G1GC，而不是启动失败。
* **预设会覆盖「附加 JVM 参数」里的 GC 参数**（`stripGcArgs()` 用 PCL 同款正则剔除 `-XX:*GC`、`G1*Percent`、`(Max|Min)GCPauseMillis` 等），只有「自定义」档才原样使用你填的参数。启动日志会打印 `GC 设置：<档位>（Java N）→ <实际用的 GC>`。
* 实测覆盖 Java 8 / 17 / 21 / 25 × 四个预设 = 16 种组合全部被 JVM 接受（`scripts/smoke/launch-smoke.ts` 的 `CMC_SMOKE_MODE=gc` 探针），并真机启动了 1.21.4（调优 G1GC）与 26.3（ZGC）到主菜单。

## AI 崩溃分析（可选）

**默认关闭**。打开后，游戏异常退出时启动器会把这次崩溃的日志整理成一份脱敏上下文，交给你**自己配置**的模型接口（OpenAI 兼容 / Anthropic）或本地 agent（codex / kimi / ollama），换回一份固定六节格式的中文报告，落盘在 `CMC/ai/reports/`。启动器不内置任何 API Key，也不会上传到 CMC 自己的服务器。

* 触发条件：退出码非 0、进程没起来、或退出码 0 但没打印 `Stopping!` 且存活 < 15 秒（典型「窗口一闪而过」）。玩家主动结束游戏不触发。
* 三种提供方：`http`（`/chat/completions`，SSE 流式）、`anthropic`（`/v1/messages`）、`agent`（本机 CLI，数组传参不走 shell，首次使用需勾选风险确认）。
* 八项内容可逐项开关，总量上限默认 96 KB，超限按 stderr → latest.log → stdout → 启动器日志 → 崩溃报告 的顺序裁剪。
* 脱敏：`--accessToken` / `--uuid` / JSON 里的 token / UUID / `C:\Users\<name>` 都会替换掉；发送前可在设置页**预览**完整 JSON。
* Key 用 `safeStorage`（DPAPI）加密存进 `CMC/ai/keys.json`；系统不支持 DPAPI 时拒绝明文落盘，除非显式确认。
* 「自动分析」默认也关着；开着时崩溃后自动分析，并带 2 分钟冷却。关着时日志区会出现黄色提示条，点「让 AI 分析」才发送。

报告结构（固定六节，缺节会在报告头部标出）：

```
### 一、结论   ### 二、直接原因   ### 三、证据
### 四、修复步骤   ### 五、还需要的信息   ### 六、本次上下文清单
```

目录布局与排错详见 [docs/ai-analysis.md](docs/ai-analysis.md)；端到端自测用 `pnpm run smoke:ai`（配一个本机 mock 服务即可，见该文档第 8 节）。

## 云存档思路（P4）

不依赖任何中心服务器：每个用户在自己的网盘里开一级目录 **`mcsave/`**，启动器登录该网盘账号后直接读写它。

```
mcsave/
└── <实例 id>/            # 每个整合包一份
    ├── manifest.json     # 实例元数据（MC/加载器/内存/JVM 参数）与文件清单（sha1 + 时间戳）
    ├── mods/ resourcepacks/ shaderpacks/   # 逐文件同步
    ├── config.zip
    └── saves/<世界名>.zip
```

* Provider 抽象不变：`{login, list, ensureDir, upload, download, remove}`；实现顺序 WebDAV → 夸克 → 百度 → 迅雷（实验）。
* 夸克/迅雷无官方开放 API（走私有 Web API，凭据用 `safeStorage` 保存）；百度可走官方开放平台 OAuth，但个人应用被限制在 `/apps/<应用名>/` 目录下。
* 双向同步以 manifest 的 sha1 + mtime 判定，冲突时保留 `*.conflict-YYYYMMDD`，绝不静默覆盖玩家存档。

## 路线图

* **P2** 加载器（Fabric / Quilt / Forge / NeoForge）+ Java 管理与内存设置 UI + 模组静默更新检查
* **P3** 资源中心（Modrinth + CurseForge）+ 整合包导入（`.mrpack` / CurseForge zip / HMCL / MultiMC）+ 前置依赖识别
* **P4** 云存档（用户自己网盘的 `mcsave/` 根目录），按实例同步 mods/config/saves，冲突另存
* **P5** 正版 MSA 登录、皮肤站（authlib-injector）、打包发布

## 素材与数据来源（鸣谢）

启动器里所有第三方素材、接口与参考实现的出处都记在这里，改动时请一并维护。

| 用途 | 来源 | 说明 |
| --- | --- | --- |
| 内置方块 / 物品图标 | Minecraft 客户端资源包（`assets/minecraft/textures/block|item`） | 由 `pnpm run icons` 从官方客户端 jar 抽取，仅用于界面展示；Minecraft 材质版权归 Mojang |
| Fabric / Quilt / Forge logo | FabricMC、QuiltMC、MinecraftForge 官方仓库与官网 | 通过 `scripts/fetch-icons.mjs` 下载到 `res/icons/loaders` |
| NeoForge logo | [neoforged/NeoForge](https://github.com/neoforged/NeoForge) `docs/assets/neoforged.ico` | 固定 commit 拉取后转 PNG，见脚本里的 `NEOFORGE_REF` |
| OptiFine logo | [optifine.net](https://optifine.net) favicon | 仅作加载器识别用 |
| 模组 / 整合包 / 资源包元数据 | [Modrinth API v2](https://docs.modrinth.com/api/) | 搜索、版本、依赖、更新检查全部走公开 API |
| CurseForge 整合包文件解析 | [cfwidget](https://api.cfwidget.com) + `mediafilez.forgecdn.net` | 仅用于解析已导入的 CurseForge 整合包 |
| 下载镜像 | 官方 `launchermeta.mojang.com` / `resources.download.minecraft.net`，镜像用 [BMCLAPI](https://bmclapi2.bangbang93.com) 与清华 Adoptium 镜像 | 官方优先、镜像兜底 |
| 皮肤头像 | [mc-heads.net](https://mc-heads.net) | 只按 uuid 取 64px 头像，不上传任何账号信息 |
| 交互与信息架构参考 | [PCL2](https://github.com/Hex-Dragon/PCL2)（Plain Craft Launcher 2） | 布局、文案与「版本即实例」思路的参考对象，代码为独立实现 |
| 中文模组资料跳转 | [MC 百科](https://www.mcmod.cn) | 资源详情页「转到 MC 百科」用搜索式跳转 |

如果你认为某处素材的署名或使用方式需要调整，开 issue 或提 PR，我们会尽快处理。

## 许可

MIT（代码）。Minecraft 是 Mojang / Microsoft 的商标，本项目与其无关。
