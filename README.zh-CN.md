<div align="center">

<img src="assets/brand/agentdesk-logo-color.png" alt="AgentDesk" width="600" />

# AgentDesk

**让每个 AI Agent 都拥有自己的桌面。**

面向 Windows 的 AI 桌面工作台，支持并行操作、任务调度、实时预览和人工接管。

[English](README.md) · [简体中文](README.zh-CN.md)

[快速开始](#快速开始) · [接入-agent](#接入-agent) · [工作原理](#工作原理) · [兼容性与当前限制](#兼容性与当前限制)

</div>

---

AgentDesk 在你的电脑上为 AI Agent 分配独立的 Windows 桌面会话。Agent 可以看屏幕、操作应用，并行完成桌面任务；你可以继续使用自己的主桌面。

接入支持 MCP 的客户端后，AgentDesk 会为任务安排可用工位。工位满时，后续任务进入队列。你可以在监控室查看桌面预览和任务状态，也可以随时暂停任务、打开对应桌面，接手需要人工处理的步骤。

**你提供 Agent，AgentDesk 提供桌面，并协调它们的使用。**

> **当前为预览版。** 可用性取决于主机是否能建立独立 Windows 会话。新工位池默认开放两个工位，增加容量需要在目标机器上逐席验证。

## 当前版本与下载

当前版本为 **v0.10.0-rc.3**。请从 [Releases](https://github.com/mic-david/AgentDesk/releases) 获取通过 Windows 构建与回归的便携包和 SHA-256 校验文件。源码 ZIP 用于阅读、修改和构建，不能直接运行。

本候选版沿用 **.NET 8**。Microsoft 已于 2026 年 11 月 10 日结束其支持；使用此候选版时应知晓这一运行时限制。详见 [Microsoft .NET 8 支持状态](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)。

重启后自测核对会话、在线状态和画面能力；实际键鼠隔离需要通过双席操作单独验收。完整 Restore 后重启、真实 Windows Update 漂移仍列为待实机验收项。详见 [Windows 验收与发布](docs/setup/windows-validation.zh-CN.md)。

## 为什么做 AgentDesk？

人和 Agent 共用一个桌面时，很容易争抢鼠标、键盘焦点和前台窗口。多个 GUI 任务一起运行，还需要解决工位分配、任务归属、现场保留和任务结束后的回收问题。

AgentDesk 将这些操作集中在一个本地工作台中：

- **主桌面继续工作。** 将 Agent 的操作放进独立 Windows 会话。
- **多个任务并行运行。** 有空位就分配，容量满时排队等待。
- **执行过程看得见。** 在监控室集中查看桌面预览、任务状态和启动进度。
- **需要时人工介入。** 暂停自动操作，进入原生桌面处理，再归还控制权。
- **接入已有 Agent。** 通过本机 stdio MCP 连接客户端，沿用自己的模型和对话流程。

## 可以用来做什么？

| 使用场景 | AgentDesk 的作用 |
| --- | --- |
| 桌面软件测试 | 为 Agent 提供工位，执行界面操作并截图检查可见结果。 |
| 重复性桌面工作 | 让 Agent 操作应用窗口，同时保留主桌面供你使用。 |
| 多 Agent 并行任务 | 将独立任务分配到不同工位，超出容量的请求进入队列。 |
| 人工辅助自动化 | 在原生窗口完成 Windows 登录或其他人工步骤，再继续任务。 |
| Agent 开发与调试 | 结合任务状态、桌面画面和工位行为，调试 MCP 客户端。 |

以上是适用方向。具体应用对多会话和图形环境的支持仍需单独验证。

## 核心能力

| 能力 | 具体行为 |
| --- | --- |
| 独立 Windows 会话 | 工位使用独立桌面会话，分配前核验真实会话身份。 |
| 工位池与任务队列 | Broker 分配容量，跟踪任务归属，协调工位启动和复用。 |
| 看屏幕与操作应用 | MCP 提供截图以及工位支持的鼠标、文字输入、拖拽和应用启动等动作。 |
| 实时监控 | 本地监控室集中展示只读预览、工位状态和排队任务。 |
| 暂停与人工接管 | 操作员可以暂停自动输入，打开任务所在的原生桌面处理问题。 |
| 任务生命周期管理 | 通过 MCP 完成或取消任务，由 Broker 协调清理和后续分配。 |
| 连接状态处理 | 使用心跳跟踪活动任务；连接中断时可保留现场，交由操作员核对。 |
| 本地配置与诊断 | 首次运行检查主机环境，显示兼容状态、配置步骤和诊断导出入口。 |

工位实际支持的输入动作由 `desk_capabilities` 返回，客户端应以当前工位的能力列表为准。

## 快速开始

### 1. 启动应用

将 Windows x64 便携版解压到有写入权限的目录，运行 `AgentDesk.exe`。

便携版包含应用所需的 .NET 运行时。普通使用者无需安装源码构建所需的 SDK、Python 或 Node.js。

### 2. 完成主机检查

按照首次运行窗口的提示，检查当前主机是否具备建立独立会话的条件。需要配置环境时，先查看界面列出的改动，再完成本地配置。

部分环境需要管理员授权、正常重启 Windows，并完成本机自测后才能分配任务。Windows 密码仅在本机原生登录窗口中输入。

### 3. 接入 Agent

打开监控室中的 **Agent 接入**，导出对应客户端的配置，将 AgentDesk 服务条目合并到客户端已有的 MCP 设置，再重新加载连接。

项目提供 Claude Desktop、Codex、VS Code 和通用 stdio MCP 配置示例。优先使用监控室生成的配置，以匹配当前安装目录和运行时布局。

### 4. 先跑一个小任务

可以把下面这段话发给已接入的 Agent：

> 请使用 AgentDesk 工位完成这项任务。在分配到的桌面打开记事本，输入“Hello from AgentDesk”，截图确认文字正确。桌面交互只使用 AgentDesk 工具。如需 Windows 登录，等待我在本机原生窗口完成。确认可见结果后结束任务。

### 5. 观察、接管与结束

在监控室跟踪执行情况。需要人工处理时，暂停任务并进入对应桌面。

关闭原生桌面窗口只会隐藏窗口。要释放空闲工位占用的资源，请在监控室使用 **关闭工位**；该操作会注销对应会话并关闭其中的应用。正在运行的任务应先结束并等待清理。

## 接入 Agent

### 客户端要求

客户端需要支持 **本机 stdio MCP、工具调用和图像结果**。AgentDesk 提供工具服务，模型选择和推理由 Agent 客户端负责。

| 客户端 | 随附配置示例 |
| --- | --- |
| Claude Desktop | `mcp-config.claude.json.example` |
| Codex | `mcp-config.codex.toml.example` |
| VS Code | `mcp-config.vscode.json.example` |
| 其他 MCP 客户端 | `mcp-config.stdio.json.example` |

下面展示便携版的 JSON 配置结构。手动配置时，**将 `C:\AgentDesk` 替换为实际目录，并核对包内可执行文件的位置**。建议直接使用 Agent 接入面板生成的当前配置。

~~~json
{
  "mcpServers": {
    "agentdesk": {
      "command": "C:\\AgentDesk\\release\\mcp-v06\\AgentDesk.Mcp.exe",
      "args": ["--stdio"],
      "env": {
        "AGENTDESK_BROKER_URL": "http://127.0.0.1:17900",
        "AGENTDESK_BOOTSTRAP_FILE": "C:\\AgentDesk\\runtime\\pool\\bootstrap.token",
        "DOTNET_ROOT_X64": "C:\\AgentDesk\\.runtime",
        "DOTNET_ROOT": "C:\\AgentDesk\\.runtime"
      }
    }
  }
}
~~~

机器专用配置和凭据文件应保留在本机。每个外部客户端应启动自己的 MCP 进程。

更详细的客户端配置、启动状态和任务处理方法，见 [客户端接入与任务路由](docs/client-routing.zh-CN.md)。

### 一次任务如何运行

| 阶段 | 工具 | Agent 要做的事 |
| --- | --- | --- |
| 申请工位 | `desk_acquire` | 提交任务，获取任务标识和分配状态。 |
| 等待就绪 | `desk_task_status`、`desk_wait` | 查看排队位置、启动进度，或等待本机 Windows 登录。 |
| 观察桌面 | `desk_observe`、`desk_capabilities` | 获取截图，确认当前可用动作。 |
| 操作与验证 | `desk_act` | 使用当前租约和画面版本执行动作，再观察结果。 |
| 等待人工 | `desk_set_waiting` | 将任务标记为等待批准或人工处理。 |
| 结束任务 | `desk_complete`、`desk_cancel` | 完成或取消任务，由 Broker 协调工位清理。 |

工位经 Broker 核验后才能接受输入。客户端应按照返回的任务状态和 `nextAction` 继续执行；对于结果不明确的动作，先观察当前状态和画面。

## 工作原理

~~~mermaid
flowchart TD
    A["MCP Agent 客户端"] --> M["AgentDesk MCP · stdio"]
    M --> B["本地 Broker · 队列与租约"]
    O["监控室 · 操作员"] --> B
    B --> W1["Windows 工位 A"]
    B --> W2["Windows 工位 B"]
~~~

MCP 服务将 Agent 客户端连接到本地 Broker。Broker 负责调度、租约、会话核验和输入控制，原生工位组件负责 Windows 桌面会话，监控室提供观察和人工操作入口。

独立会话将桌面输入与窗口焦点分开。**工位不等同于虚拟机或安全沙箱**：它们仍共享主机的 CPU、内存、GPU 和存储；使用同一账户的会话仍可访问该账户的文件。

## 兼容性与当前限制

| 项目 | 当前行为 |
| --- | --- |
| 平台 | Windows x64；主机需要具备建立独立交互会话的能力。 |
| 默认容量 | 新工位池默认两个工位；已有工位池沿用保存的容量。 |
| 增加工位 | 需要逐机验证，内存、图形初始化和应用行为都会影响实际容量。 |
| 未验证 Windows 构建 | 硬条件满足时，可在本地配置流程中明确选择实验性配置，重启并通过本机自测后再开放分配。 |
| 环境阻断 | 组件损坏、架构不匹配、策略限制或提供程序冲突会在预检中显示。 |
| 应用兼容性 | 需要逐个应用验证，尤其是单实例程序和高 GPU 负载应用。 |
| 运行范围 | 通过本机 stdio MCP 使用本地工位；仅支持远程 HTTP 的客户端需要宿主侧连接机制。 |
| 模型与推理 | 由 Agent 客户端提供，AgentDesk 不包含 AI 模型或模型服务订阅。 |

首次主机配置可能启用远程桌面、设置同账户多会话，并登记随附的 TermWrap/Zydis 兼容层。客户端兼容路径在服务内存中调整会话限制，不替换磁盘上的 Windows DLL；实际改动以本机配置窗口展示的内容为准。

控制 API 仅监听回环地址。系统 RDP 的可连接范围由主机原有防火墙配置决定，配置过程不新增入站防火墙规则。使用远程模型服务时，Agent 客户端仍可能将截图和工具结果发送给模型提供方。

可从 **恢复与配置** 进入已记录配置的恢复流程。Windows 更新改变受跟踪的后端组件后，系统可能暂停新的任务分配，等待重新核验兼容性。详见 [首次运行状态与恢复说明](docs/setup/first-run.zh-CN.md)。

## 从源码构建

开发环境需要：

- Windows x64
- .NET 8 x64 SDK
- PowerShell 7.2+ 和系统自带的 Windows PowerShell 5.1
- Python 3.11+
- Node.js 20+

在源码根目录执行：

~~~powershell
# 构建各组件并运行默认自动化检查
pwsh -File scripts/Build-Release.ps1

# 生成源码分发包
python -B Package.py

# 生成 Windows x64 便携包
python -B scripts/PortablePackage.py
~~~

构建会发布 Broker、MCP 服务、原生控制器、启动器和主机检查组件。自动化检查覆盖模拟桌面、临时回环集成、MCP 和监控台行为。真实 Windows 登录、图形环境及应用的多会话兼容性仍需实机验证。

## 项目结构

| 路径 | 职责 |
| --- | --- |
| `src/AgentDesk.Broker` | 本地 API、监控室与调度集成 |
| `src/AgentDesk.Core` | 任务、租约和工位生命周期 |
| `src/AgentDesk.Mcp` | 面向 Agent 客户端的 stdio MCP 接口 |
| `native/src` | 原生 Windows 工位控制与桌面组件 |
| `src/AgentDesk.Launcher` | 应用启动 |
| `src/AgentDesk.Setup`、`src/AgentDesk.BackendSetup` | 主机检查、配置评估与本地安装恢复助手 |
| `tests`、`native/tests` | 自动化检查与集成测试 |

## 参与贡献

欢迎提交兼容性反馈、可复现的问题、文档改进和代码贡献。

反馈工位问题时，请提供应用版本、诊断中报告的 Windows 构建、失败所处的任务阶段，以及简短的复现步骤。可以使用诊断导出功能，发布前检查附件中的私人信息。不要附带 Windows 密码、启动凭据或任务访问令牌。

## 许可证

AgentDesk 自有源码采用 [MIT 许可证](LICENSE)。第三方组件保留各自的许可证，详见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

