# 参与贡献 / Contributing

感谢你愿意帮忙！这是一个个人维护的开源项目，沟通尽量简单直接。

## 开始之前

- 先读 [README](README.md) 的「功能」「已知限制」「路线图」三节，避免重复劳动；
- **当前是 `0.0.x-beta` 测试版**：正版登录未打通前**不发布安装包**，所有验证都靠源码构建；
- 本项目**禁止**提交任何 Minecraft 游戏本体/素材、第三方启动器素材、壁纸、账号令牌或 API Key。

## 环境

| 项 | 要求 |
| :-- | :-- |
| 系统 | Windows 10/11 x64（WebView2 与 Win32 调用只支持 Windows） |
| SDK | [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) |

```bash
dotnet build CmcAvalonia.sln -c Debug --nologo
dotnet publish CmcAvalonia/CmcAvalonia.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=false -o dist-avalonia
```

## 分支与提交

- 从 `main` 切分支：`feat/xxx`、`fix/xxx`、`docs/xxx`；
- 提交信息用 Conventional Commits 风格（与仓库历史一致）：

```
feat(cloud): 按整合包分目录上传
fix(gateway): 首次进入管理页白屏
docs: 补充 Java 扫描说明
```

- 一个 PR 只做一件事，避免「顺手重构」把 diff 撑大。

## 提交前自检

1. `dotnet build CmcAvalonia.sln -c Debug` → **0 error**（CI 会在 Windows runner 上跑同一命令）；
2. 涉及 UI 的改动附截图（**务必遮蔽本机路径、账号名、令牌**）；
3. 涉及启动链/文件改写的改动，说明你怎么验证的（日志片段、目录截图）；
4. 不要提交 `bin/`、`obj/`、`dist-avalia/`、`CMC/` 数据目录（见 `.gitignore`）。

## 提 Issue

请用仓库的 Issue 模板：

- **Bug**：系统版本、启动器版本（更多 → 关于）、复现步骤、`CMC/logs/latest.log` 相关片段（**请脱敏**）；
- **Feature**：想解决什么问题（而不是只给方案），最好说明现状哪里不顺手。

## 代码风格

- 只改与本次目标相关的文件；
- 中文注释可以，但**术语与已有代码保持一致**（如「实例」「加载器」「整合包」）；
- 新增目录请沿用 `Core/<域>/` 的结构，命名空间随目录走；
- 不要引入新的原生依赖（除非必要），也不要开 `PublishSingleFile`。

## 第三方与素材

- 引入新的第三方库/服务，请在 PR 里附上**名称、许可、链接**，并同步 `THIRD-PARTY-NOTICES.md`；
- 严禁把 AGPL/GPL 项目的二进制提交进仓库（OpenList、authlib-injector 都是运行时下载）。

## 许可

提交 PR 即表示你同意以 [MIT License](LICENSE) 授权你的贡献。
