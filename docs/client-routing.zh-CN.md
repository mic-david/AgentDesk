# 让外部 AI 使用 AgentDesk 工位

1. 将完整的 AgentDesk 安装包解压到本机并运行根目录的 `AgentDesk.exe`。请使用同一 Windows 账户运行 AgentDesk 和 AI 客户端。
2. 打开监控台顶部的「Agent 接入」，选择客户端，复制或下载 MCP 配置并合并到客户端现有设置。配置包含该机的 MCP 程序路径、Broker 地址和凭据文件路径。保留本机凭据文件，由 MCP 进程自行读取。
3. 在 AI 客户端重新加载 MCP，确认工具列表里有 `desk_acquire` 和 `desk_observe`。将「Agent 接入」里的任务提示词复制给 AI，填上任务目标、输入和验收条件。[中文任务提示词](agent-prompt.zh-CN.txt)

新安装的托管池默认可分配 2 个工位，现有安装沿用已保存的容量。Broker 按队列和容量选择、唤醒、验证并分配工位。工位全部离线也可以提交任务。工位满时后续任务排队。Windows 需要登录时，用户只在本机原生登录窗口输入凭据。

## 连接客户端

优先使用监控台生成的配置。手动使用安装包中的示例时，将示例路径替换为本机的绝对路径，并检查 Broker 端口。只合并 `agentdesk` 服务条目以保留其他 MCP 服务。保存到本机用户设置，避免把机器专用路径提交到共享项目。

便携包的示例在 `env` 内包含 `DOTNET_ROOT_X64` 和 `DOTNET_ROOT`。两项都指向当前解压目录内 `.runtime` 的绝对路径，使外部 AI 单独启动 `AgentDesk.Mcp.exe` 时可以加载随包的 .NET。使用系统安装的 .NET 时，手动合并配置可省略这两项。监控台按当前安装情况自动生成。

| 客户端 | 配置示例 | 加载与验证 |
| --- | --- | --- |
| Claude Desktop | `mcp-config.claude.json.example` | 从开发者设置打开 `claude_desktop_config.json`。将 `agentdesk` 合并进 `mcpServers`，退出并重开应用，在工具列表中查看 AgentDesk。 |
| Codex | `mcp-config.codex.toml.example` | 合并到用户的 `~/.codex/config.toml`，重新打开 Codex。在 Codex CLI 的 `/mcp` 中查看 AgentDesk 工具。 |
| VS Code | `mcp-config.vscode.json.example` | 用 `MCP: Open User Configuration` 打开用户的 `mcp.json`。将 `agentdesk` 合并进 `servers`，用 `MCP: List Servers` 启动，再在 Chat 的工具选择器中启用。 |
| 其他品牌或自研 Agent | `mcp-config.stdio.json.example` | 选择本地 MCP 的 stdio 方式，分别填写 `command`、`args` 和 `env`。自行实现客户端时，发送 `initialize` 协商协议版本，再发送 `notifications/initialized` 和 `tools/list`，向模型提供工具描述与图像结果。 |

客户端需支持本机 stdio MCP、工具调用和图像结果。由客户端决定使用哪些工具。接入后的客户端可以在会话中启用 AgentDesk 工具，并通过任务提示词指定用 AgentDesk 工位完成桌面任务。只支持远程 HTTP 的客户端需由其宿主提供本机连接。未接入的 AI 应用继续使用自身桌面工具。

启动器同时在解压目录生成 `mcp-config.local.json`，使用 Claude Desktop 的 JSON 格式。默认 Broker 地址为 `http://127.0.0.1:17900`，通过启动器使用的凭据路径为 `runtime/pool/bootstrap.token`。直接运行 Broker 并使用默认状态目录时，MCP 默认从 `%LOCALAPPDATA%/AgentDesk/broker/bootstrap.token` 读取申请凭据。自定义 Broker 启动参数 `--mcp-executable` 或环境变量 `AGENTDESK_MCP_EXECUTABLE` 可指定监控台导出的 MCP 程序路径。

## 冷启动进度

AgentDesk 沿用 MCP v0.6，`initialize` 返回 `serverInfo.version = 0.6.0`。首次 `desk_acquire` 会触发调度，`desk_task_status` 和 `desk_wait` 均返回 `startupState`、`nextAction` 与 Broker 提供的 `startup` 详情。预留期间任务仍为 `queued`，顶层 `seatId` 为空，`startup.seatId` 供查看进度。原生登录窗口关闭且 Broker 核验通过后，Agent 请求的启动流程会自动转入就绪状态。

| startupState | 当前情况 | Agent 的动作 |
| --- | --- | --- |
| `queued` | 等待分配或等待容量 | 使用 `desk_wait` |
| `starting` | `startup.phase` 显示已预留、正在启动或正在验证 | 分段等待；若 Windows 弹出登录提示，由用户在该窗口操作 |
| `awaiting_windows_credentials` | 已启动受保护的 Windows 解锁流程 | 提醒用户一次，在本机完成验证，然后继续 `desk_wait` |
| `failed` | 失败原因在 `startup.message` | 停止重复启动。原因修复且 `canRetry=true` 时调用一次 `desk_retry_startup`。当 `nextAction=request_windows_unlock` 且 `canRequestUnlock=true` 时，才传 `requestUnlock:true` 请求该任务的 Windows 原生窗口 |
| `ready` | 已分配；可用动作仍受任务是否等待批准的约束 | `nextAction=desk_observe` 时先截图，再决定输入 |
| `verification_required` | 已分配工位的截图请求失败；`canCheckAssignedDesktop=true` | 按 `verify_assigned_desktop` 传 `requestUnlock:true` 发起一次身份与桌面就绪复核。只有 Broker 随后确认锁屏并允许解锁，才再次提出原生登录请求 |
| `operator_control` | 人工接管、暂停或清理中 | 等待操作者或 Broker，保留现场 |
| `feature_unavailable` | 旧版 Broker 未声明任务级自动准备能力 | 检查该客户端连接的 Broker 版本；原有在线工位分配仍可使用 |

显式重试仅需 `taskId` 和最新 `leaseGeneration`。重试不会选择其他工位或获取其他任务的权限。未获预留的排队任务可从 `queuePosition` 和 `queueReason` 查看队列位置或暂停原因。手动暂停或人工接管后的恢复仍由操作者决定。`desk_wait` 的超时表示本次观察结束，任务将按自己的状态继续运行。

## 一次任务的调用

1. 调用 `desk_acquire`，例如 `{"requestKey":"summary-draft-1","title":"核对摘要","agentName":"写作助手"}`。同一 MCP 进程可同时保存多个任务的访问凭据。工具输出只需传递任务 ID 和版本。
2. 读取返回的 `status`。若为 `queued`，用 `desk_wait` 传入 `taskId` 和 `timeoutMs`，每次最长 30 秒。收到 `running` 后调用 `desk_observe`。返回的第一块文本含图片宽、高与两个版本号，第二块为截图。
3. 例如图中目标位于 `(120,80)`，调用 `desk_act` 并传入 `{"taskId":"<taskId>","leaseGeneration":3,"displayGeneration":2,"action":"mouse_click","args":{"x":120,"y":80,"button":"left","action":"click"}}`。将示例中的版本和坐标换成刚刚观察到的值。再次截图确认结果。`desk_capabilities` 返回 `actionSchemas`，其中列出当前工位支持的拖拽 `mouse_drag`、文字输入 `keyboard_type`、启动应用 `app_launch` 等操作和参数。
4. 暂停等待批准可调用 `desk_set_waiting`；批准后以最新任务版本清除等待状态。仅具备保存和恢复任务进度能力的 Agent 在申请时设置 `supportsCheckpoint:true`。状态出现 `checkpointRequestId` 后，持久保存并验证进度，再用 `desk_checkpoint` 提交相同请求 ID 和可恢复的 `checkpointRef`。
5. 验证完成后，用 `taskId` 和 `leaseGeneration` 调用 `desk_complete`。取消任务时用相同字段调用 `desk_cancel`。若返回清理中或需要处理，请查阅监控台。超时的输入可能已经执行，先查看状态并观察画面，再判断是否重试。工位由 Broker 分配和归还，主桌面留给用户操作。

MCP 连接每 10 秒为未结束的任务发送心跳；可用 `desk_heartbeat` 主动续期。正常关闭连接时，服务会尽力通知 Broker。对于正在运行或等待批准的任务，Broker 会冻结输入、释放按键并保留工位现场；尚在排队的请求会撤销。进程被强制终止时，由 Broker 按心跳期限处置，默认 45 秒。监控台可查看和处理失联任务。MCP 进程退出后旧凭据随之丢失。每个外部客户端应启动自己的 MCP 进程；同一进程中的调用者共享该进程已领取的任务。

客户端配置参考：[Codex MCP](https://developers.openai.com/codex/mcp/) · [Claude Desktop 本地服务](https://modelcontextprotocol.io/docs/develop/connect-local-servers) · [VS Code MCP](https://code.visualstudio.com/docs/agent-customization/mcp-servers)
