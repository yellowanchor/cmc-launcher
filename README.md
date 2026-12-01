# CMC Avalonia 版（迁移骨架）

这是把 CMC 启动器从 Electron + React 迁到 **C# / .NET 8 / Avalonia 11** 的第一个可运行版本。
目标不是马上替换旧版，而是先把「能列出实例 → 能启动 Forge 客户端 → 日志可见」这条主干打通，
已验证可以启动 `七七的小翔修仙世界0.3.377.30`（Forge 47.4.29 / 1.20.1，185 个 Mod）到 Forge 加载界面。

## 为什么是 C# + Avalonia

| 方案 | 结论 |
| --- | --- |
| C# + Avalonia | **选它**。和 PCL2 同语言生态，XAML 上手快，原生进程默认 Medium 完整性（不会像 Electron 那样被降权导致 `explorer.exe` 起不来），Win32/注册表/进程管理都是一等公民 |
| C++ / Qt6 | 性能最好，但 UI 迭代慢、构建链重，个人维护成本高 |
| Rust + Tauri | 想保留 Web UI 时可以走，但要学所有权/异步 |
| Electron（现状） | 界面最快，但本机 Win11 26300 上带沙箱必崩 `0x80000003`、只能 `--no-sandbox`，于是进程被降到 Low，`ShellExecute`/`explorer` 全部失效 |

## 目录

```
G:\mc启动器\
├─ CMC\                     原 Electron 项目（保留，数据源）
│  ├─ .minecraft\           游戏数据（.minecraft/versions、libraries、assets）
│  ├─ CMC\                  settings.json、accounts.json、cache、logs
│  └─ avalonia\             ← 本项目的发布输出（自包含，免装 .NET）
└─ cmc-avalonia\            ← 源码
   ├─ CmcAvalonia.sln
   └─ CmcAvalonia\
      ├─ Core\              CmcPaths / CmcData / MinecraftLauncher
      ├─ Styles\            AppStyles.axaml（配色、卡片、按钮、列表）
      ├─ Views\             MainWindow.axaml(.cs)
      ├─ Program.cs
      └─ App.axaml
```

## 已实现

- **数据兼容**：直接复用旧版的目录约定，`<root>\.minecraft` + `<root>\CMC`；实例元数据读
  `versions/<id>/CMC/instance.json`（`name`、`loader.type/version`、`memoryMB`、`window`、`javaPath`、
  `jvmArgs`、`gameArgs`、`isolation`），账户读 `accounts.json`（离线 UUID 用 `OfflinePlayer:<name>` 的 MD5 规则重算）。
- **实例扫描**：`versions/*` 下同时支持有 `<id>.json` 或无（仅有 instance.json）的目录。
- **启动链**：
  - `inheritsFrom` 递归合并（Forge → 1.20.1），libraries 去重、rules 按 `os.name=windows` 过滤；
  - 类路径从 `downloads.artifact.path` 或 maven 坐标推导，缺失文件跳过；
  - `natives-windows` jar 自动解压到 `versions/<id>/natives`（兼容 1.20 的 classifier，也做了老版本判断）；
  - 参数模板替换 `${auth_player_name}`、`${version_name}`、`${game_directory}`、`${assets_root}`、
    `${assets_index_name}`、`${auth_uuid}`、`${library_directory}`、`${classpath}`、`${resolution_width/height}` 等；
  - **丢弃 Forge 自带的 `-cp <classpath>` 参数对**（否则那串路径会被当成主类，抛 ClassNotFoundException）；
  - Java 查找顺序：实例 → 全局设置 → `JAVA_HOME` → `CMC/jdk` → `C:\Program Files\Java` / Adoptium / Microsoft → `G:\java`；
  - 输出实时写进日志面板，退出码回显。
- **UI**：深色卡片式布局、版本列表、实例详情（游戏目录/Java/内存/账户）、启动按钮、日志框、打开目录。

## 构建

```powershell
# 本仓库自带的 .NET 8 SDK（不入库）
$env:DOTNET_ROOT = 'G:\mc启动器\tools\dotnet'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"

cd G:\mc启动器\cmc-avalonia
dotnet build CmcAvalonia.sln -c Debug
dotnet run --project CmcAvalonia -- --root G:\mc启动器\CMC

# 发布（自包含、免装 .NET；不要用 single-file，单文件要在 %TEMP% 解包，
# 受限环境会报 "Failed to create default extraction directory"）
dotnet publish CmcAvalonia\CmcAvalonia.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -o dist-folder
```

桌面快捷方式：指向 `G:\mc启动器\CMC\avalonia\CmcAvalonia.exe`，工作目录 `G:\mc启动器\CMC`，不带参数。

## 下一步（按优先级）

1. **账户**：正版（MSA 设备码登录）、皮肤站（authlib-injector）、皮肤预览与资源包应用。
2. **下载**：版本列表、Forge/NeoForge/Fabric 安装器、资源中心（Modrinth；CurseForge 等 Core API key 审批）。
3. **Mod / 资源包管理**：列表、启停、批量更新、从文件安装、图标（读 zip 里的 pack.png）。
4. **导出**：`.mrpack` / ZIP 两种格式（复用现有 JS 版的清单结构）。
5. **UI 对齐**：顶栏页签、设置页分组、2.5D 僵尸加载动画（可以改用 Avalonia 动画/AnimatedImage）。
6. **打包**：`dotnet publish` 后加 `rcedit` 写版本信息 + 应用图标，再考虑自签名证书消除 SmartScreen。

## 已知限制

- 目前只支持「离线账户」启动（`auth_access_token=0`），正版登录未接。
- 不支持 CurseForge 安装源（旧版同样卡在 API Key 审批）。
- 资源索引缺失时不会自动补全（依赖旧版已经下好的 `assets`）。
- 截图里的 Forge 加载界面用的是 Java 25 之外的本机 runtime；版本匹配逻辑与旧版一致（推荐 Java 17/21）。
