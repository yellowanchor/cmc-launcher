# 第三方组件与素材声明（Third-Party Notices）

本文件列出本仓库**源码之外**的依赖、服务与素材归属。完整说明见 [README.md](README.md) 的
「第三方组件与致谢」「素材、商标与侵权说明」两节。

## 1. 通过 NuGet 引用的开源库

| 组件 | 版本 | 许可 | 版权 |
| --- | --- | --- | --- |
| Avalonia | 11.2.3 | MIT | AvaloniaUI 及贡献者 |
| Avalonia.Desktop | 11.2.3 | MIT | AvaloniaUI 及贡献者 |
| Avalonia.Themes.Fluent | 11.2.3 | MIT | AvaloniaUI 及贡献者 |
| Avalonia.Fonts.Inter | 11.2.3 | MIT | AvaloniaUI 及贡献者；Inter 字体为 SIL OFL 1.1 |
| Microsoft.Web.WebView2 | 1.0.2903.40 | Microsoft WebView2 SDK 许可 / 可分发运行时 | Microsoft Corporation |

.NET 运行时（`Microsoft.NETCore.App`、`Microsoft.WindowsDesktop.App`）为 MIT，版权归 .NET Foundation 及贡献者。

## 2. 运行时下载、不随仓库分发的可执行文件

| 组件 | 用途 | 许可 | 分发方式 |
| --- | --- | --- | --- |
| OpenList（原 Alist 社区续作） | 本机网盘网关，暴露 WebDAV / HTTP API | **AGPL-3.0** | 用户点击「一键启用」时从 GitHub Release 或镜像下载到 `<数据根>/CMC/gateway/`，本仓库不含其源码或二进制 |
| authlib-injector | 皮肤站（Yggdrasil）登录注入 | **GPL-3.0** | 用户登录皮肤站时从 BMCLAPI / GitHub / 官方站下载到 `<数据根>/CMC/authlib/`，本仓库不含其二进制 |

> 若你要分发**包含**上述二进制的安装包，请自行履行 AGPL-3.0 / GPL-3.0 的义务（提供对应源码、许可文本、修改说明等）。
> 本仓库只做「运行时按需下载」，不构成对其代码的修改或再分发。

## 3. 在线服务与接口

| 服务 | 用途 | 约束 |
| --- | --- | --- |
| Mojang / Microsoft 版本清单与资源 | 原版下载 | Minecraft 使用条款 |
| [BMCLAPI](https://bmclapi2.bangbang93.com/) | 国内镜像 | 遵守镜像方使用说明，勿滥用 |
| [Modrinth](https://modrinth.com/) | 资源检索、`.mrpack` 规范 | Modrinth API 条款 |
| [CurseForge](https://www.curseforge.com/) | 资源检索 | 需自备 API Key，遵守其第三方 API 条款 |
| [LittleSkin](https://littleskin.cn/) 等皮肤站 | 皮肤站账户/皮肤 | 各站点用户协议 |
| 用户自建 WebDAV（坚果云 / Nextcloud / 群晖 / Alist…） | 云存档 | 各服务条款；Cookie 抓取存在被风控风险 |

本仓库**不包含**任何服务的 API Key、令牌或用户凭据。

## 4. 素材与商标

- **Minecraft** 为 Microsoft Corporation / Mojang Studios 的商标与作品；本项目为非官方第三方启动器，与其无隶属或背书关系。
- 本仓库**不含**游戏本体、客户端 jar、资源/音效/语言文件、Mod、整合包、皮肤包。
- `CmcAvalonia/Core/Theming/BuiltinSkins.cs` 内含 **Steve / Alex 默认皮肤**（Mojang 默认皮肤）的 base64 常量，仅用于离线账户的占位头像渲染；如权利人要求可立即移除。
- 本仓库 README 未使用任何第三方壁纸、整合包封面或 Mod 图标。
- 旧 Electron 版（分支 `legacy-electron-v1`）中若含第三方素材，仅为历史存档，不再维护，也不随本分支分发。

## 5. 侵权处理

如认为本仓库内容侵犯你的权利，请提供「具体文件路径 + 权利证明 + 期望处理方式」，
我们核实后 **72 小时内**下架、替换或补充授权说明；明显侵权内容采取「先下架、再沟通」。

## 6. 免责

本项目按 **AS IS** 提供，不承担因使用本软件导致的存档损坏、账号封禁、数据丢失或违反第三方条款的责任。
请自行备份 `saves/` 与账户配置。
