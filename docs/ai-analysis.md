# AI 崩溃分析（可选）

> 一句话：启动器**默认关闭**这个功能；打开后，游戏异常退出时它会把这次崩溃相关的日志整理成一份脱敏上下文，交给你**自己配置**的模型接口或本地 agent，换回一份固定格式的中文报告，保存在 `CMC/ai/reports/`。

启动器本身不内置任何 API Key，也不会把内容上传到 CMC 自己的服务器。

## 1. 什么时候会触发

只有**判定为崩溃**的退出才会触发：

| 情况 | 判定 | 说明 |
| --- | --- | --- |
| 玩家点了「结束游戏」 | 正常 | 不触发 |
| 退出码非 0 | 崩溃 | Java 自己报错退出 |
| 进程根本没起来（`spawn` 失败） | 崩溃 | 例如 Java 路径失效 |
| 退出码 0，但没打印 `Stopping!` 且存活 < 15 秒 | 崩溃 | 典型的「窗口一闪而过」 |
| 正常关游戏（打印了 `Stopping!`） | 正常 | 不触发 |

崩溃后启动器先落盘上下文（这时就有一份 `context.json` / `context.md` 可看），然后：

* **自动分析**开着：冷却 2 分钟后自动调用你配置的提供方；
* **自动分析**关着：运行日志上方出现黄色提示条，点「让 AI 分析」才发送。

## 2. 三种提供方

| 提供方 | 需要的配置 | 说明 |
| --- | --- | --- |
| 自定义接口（OpenAI 兼容） | Base URL、模型名、API Key | 走 `/chat/completions`，支持 SSE 流式；`extraBody` 里可以塞 `reasoning_effort` 这类非标准字段 |
| Anthropic | 模型名、API Key | 走 `/v1/messages`，`x-api-key` + `anthropic-version: 2023-06-01` |
| 本地 agent | 选一个预设、勾选风险确认 | 直接执行本机的 CLI（codex / kimi / ollama…），不经过网络请求 |

示例（自定义接口）：

* 「服务商」下拉里已经预置了常见厂商，选中后会自动填好 Base URL 与主推模型：
  OpenAI / DeepSeek / 阿里通义千问（兼容模式）/ 智谱 GLM / Moonshot Kimi / 硅基流动 / OpenRouter / 本地 Ollama，最后一档「自定义」可以手填。
* 模型下拉里选「自定义模型名…」就能填服务商文档里的任意模型。
* 本地 `llama.cpp` / `vLLM`：Base URL 填 `http://127.0.0.1:8080/v1`。
* 只填到 `/chat/completions` 也可以，启动器会自动去重。

### API Key 怎么存

* Windows 上走 Electron `safeStorage`（DPAPI），密钥加密后写入 `CMC/ai/keys.json`；
* 系统不支持 DPAPI 时会拒绝写盘，必须你显式确认才允许明文保存；
* 密钥**只**在发请求时读取，日志里永远只有 `sk-…abcd` 这种掩码。

### 本地 agent 的安全约定

* 命令以**数组**形式保存（`["codex","exec","--skip-git-repo-check","-"]`），不经过 shell，避免拼接注入；
* 界面上的命令是只读展示，第一次使用需要勾选「我知道这条命令会执行任意程序」；
* 预设放在 `res/agents/*.json`，首次启动复制到 `CMC/ai/agents/`，**不会覆盖**你自己的修改；
* 自带预设：`codex-cli`、`kimi-cli`、`ollama`、`workbuddy`、`deepseek-harness`（后两个的命令名可能与本机不同，直接改对应 JSON 里的 `detect` / `command` 即可；列表里显示「未检测到」表示当前 PATH 里没有这个命令）；
* agent 的 stdout/stderr 会写进报告目录（`agent.stdout.log`），方便复盘它到底做了什么；
* 占位符：`{context}`（context.json）、`{contextMd}`、`{report}`（报告目录）、`{prompt}`、`{promptFile}`、`{gameDir}`。

## 3. 会发送什么

设置页里八项可以逐项开关：

* 启动器日志（`CMC/logs/cmc-*.log`，默认取最后 400 行）
* 游戏 stdout（`game-stdout.log`，600 行）
* 游戏 stderr（`game-stderr.log`，200 行）
* 游戏 latest.log（400 行，不含体积巨大的 `debug.log`）
* 崩溃报告（`crash-reports/crash-*.txt`，最多 32 KB）
* 版本设置（内存 / Java / 窗口 / 隔离 / JVM 参数）
* Mod 清单（`mods/` 里的文件名与启用状态）
* 系统信息（系统版本、CPU 核数、总内存、Electron 与 Node 版本）

上下文总量有上限（默认 96 KB，可调 8–1024 KB）。超限时按「stderr → latest.log → stdout → 启动器日志 → 崩溃报告」的顺序反复裁剪，保留每段最后 75% 的行，并在 `notes` 里写明裁剪过。

**发送前可以预览**：设置页「预览将要发送的内容」会把最终 JSON 原样给你看。

## 4. 脱敏

落盘与发送前统一过一遍：

* `--accessToken xxx`、`--uuid xxx` → `<redacted>`
* JSON 里的 `"accessToken"` / `"refreshToken"` → `<redacted>`
* 任意 UUID → `<uuid>`
* `C:\Users\<你的用户名>\...` → `%USERPROFILE%\...`

玩家名不会自动替换，因为它经常是排查多账号问题的关键信息；如果你介意，可以在预览里看到它再决定是否发送。

## 5. 报告长什么样

固定六节（缺节会在报告头部标出来）：

```
### 一、结论
### 二、直接原因
### 三、证据
### 四、修复步骤
### 五、还需要的信息
### 六、本次上下文清单
```

文件结构：

```
CMC/ai/reports/
├── latest.md                 # 最近一次报告（给 DSH 技能/脚本读）
├── latest.context.json       # 最近一次上下文
└── 20261129-145633-1.21.4/
    ├── context.json          # 完整上下文（脱敏后）
    ├── context.md            # 人读版本
    ├── report.md             # 报告：元信息表格 + AI 分析 + 固定提示词
    └── meta.json             # id / 时间 / 版本 / 提供方 / 字节数 / 是否六节齐全
```

## 6. 让本地 agent 直接接手修复

仓库里附带一个 DSH 技能 `cmc-crash-fix`：它读 `CMC/ai/reports/latest.md` 与 `latest.context.json`，调用你本机的 agent，改完代码后跑 `pnpm typecheck && pnpm test` 再回报。用法见技能本身的说明。

## 7. 排错

| 现象 | 处理 |
| --- | --- |
| 提示「还没有填写 API Key」 | 设置 → AI 崩溃分析 → 填 Key → 保存 |
| 401 / 403 | Key 失效或没有该模型权限 |
| 404 | Base URL 少了 `/v1`，或模型名不存在 |
| 429 | 触发频率/额度限制，等一会儿或换模型 |
| 报告「小节完整：否」 | 模型没按格式输出，换更强的模型或重试；报告仍然可用 |
| 想彻底停用 | 关掉总开关即可，此时不会收集也不会请求 |

## 8. 端到端自测

```powershell
# 1) 起一个 OpenAI 兼容的 mock（SSE 流式）
node .cache/mock-ai-server.cjs

# 2) 写入 CMC/ai/config.json（enabled/autoAnalyze 打开、baseUrl 指向 mock）
#    然后跑崩溃流水线冒烟，它会自己造一份崩溃上下文并分析
pnpm run smoke:ai
```

正常会打印 `EVENT context-ready → sending → receiving… → done`、`REPORTS 1`，并把报告写到 `CMC/ai/reports/`。
