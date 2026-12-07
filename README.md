<div align="center">

<img src="assets/brand/agentdesk-logo-color.png" alt="AgentDesk" width="600" />

# AgentDesk

**Give every AI agent a desktop of its own.**

A Windows desktop workspace for parallel AI automation—with task scheduling, live previews, and human takeover.

[English](README.md) · [简体中文](README.zh-CN.md)

[Quick start](#quick-start) · [MCP integration](#connect-your-agent) · [How it works](#how-it-works) · [Compatibility](#compatibility-and-current-limits)

</div>

---

AgentDesk gives AI agents independent Windows desktop sessions on your computer. Agents can observe the screen, operate applications, and work in parallel while you continue using your main desktop.

Connect an MCP-compatible client, submit a task, and let AgentDesk assign an available workstation. When all workstations are busy, tasks wait in a queue. The monitoring room shows workstation previews and task status, and lets you pause work or take over a desktop when a task needs your attention.

**You bring the agent. AgentDesk provides the desktops and coordinates access to them.**

> **Preview release.** Windows compatibility depends on the host's ability to create independent sessions. New pools default to two workstations; higher capacity should be verified on the target machine.

## Current release and downloads

The current version is **v0.10.0-rc.2**. Get the Windows portable archive and SHA-256 sidecars from [Releases](https://github.com/mic-david/AgentDesk/releases) after the Windows build and regression checks pass. The source ZIP is for inspection, modification, and building; it is not a runnable installation.

This candidate retains **.NET 8**, which Microsoft stopped supporting on November 10, 2026. Be aware of this runtime limitation when using the candidate. See [Microsoft .NET 8 support status](https://dotnet.microsoft.com/en-us/download/dotnet/8.0).

The post-reboot self-test checks session identity, online state, and frames. Actual keyboard and mouse isolation requires a separate two-workstation acceptance check. A complete Restore followed by reboot, and real Windows Update drift, remain pending live validation. See the [Windows validation and release checklist](docs/setup/windows-validation.zh-CN.md).

## Why AgentDesk?

Desktop automation becomes difficult to share when people and agents compete for the same cursor, keyboard focus, and foreground windows. Running several GUI tasks also requires a way to assign desktops, track ownership, and return each workstation to a usable state.

AgentDesk brings those responsibilities into one local workspace:

- **Keep working on your main desktop.** Give agent tasks a separate Windows session.
- **Run multiple tasks in parallel.** Assign available workstations and queue requests when capacity is full.
- **See what is happening.** Follow desktop previews, task state, and startup progress in one monitoring room.
- **Step in when needed.** Pause automation, open the native desktop, complete a manual step, and return control.
- **Use your existing agent client.** Connect through local stdio MCP instead of adopting a bundled model or chat interface.

## What you can do

| Workflow | How AgentDesk helps |
| --- | --- |
| Desktop application testing | Give an agent a workstation to exercise a GUI and capture the visible result. |
| Repetitive desktop work | Let an agent operate application windows while you work in your main session. |
| Parallel agent tasks | Give independent tasks their own workstations; excess requests wait for capacity. |
| Human-assisted automation | Handle Windows sign-in or another manual step in the native desktop, then resume the task. |
| Agent development | Inspect task states, workstation behavior, and screenshots while developing an MCP client. |

These are intended workflows, not a guarantee that every application supports multiple Windows sessions. Validate the applications and graphics workload you plan to use.

## Core capabilities

| Capability | Behavior |
| --- | --- |
| Independent Windows sessions | Workstations use separate Windows desktop sessions, with session identity checked before allocation. |
| Workstation pool and task queue | The Broker assigns capacity, tracks task ownership, and coordinates workstation startup and reuse. |
| Desktop observation and input | MCP tools expose screenshots and supported actions such as mouse input, typing, dragging, and application launch. |
| Live monitoring | A local monitoring room shows read-only previews, workstation status, and queued tasks. |
| Pause and human takeover | Operators can interrupt automation and open the assigned native desktop to perform a manual step. |
| Task lifecycle | Complete or cancel tasks through MCP; the Broker coordinates cleanup and subsequent allocation. |
| Connection handling | Heartbeats track active tasks. Interrupted tasks can retain their desktop state for operator review. |
| Local setup and diagnostics | First-run checks surface compatibility states, configuration steps, and diagnostic export options. |

Available input actions are reported by `desk_capabilities`. Clients should use the supported actions returned by their current workstation.

## Quick start

### 1. Open the Windows application

Extract the Windows x64 portable release into a writable folder and run `AgentDesk.exe`.

The portable release includes the .NET runtime required by the application. End users do not need the source-build SDKs, Python, or Node.js.

### 2. Complete the host check

Follow the first-run compatibility check. If host configuration is required, review the displayed changes and complete the local setup flow.

Some configurations require administrator approval, a normal Windows restart, and a local self-test before tasks can be assigned. Enter Windows credentials only in the native Windows sign-in window.

### 3. Connect an agent

Open **Agent integration** in the monitoring room. Export the configuration for your client, merge the AgentDesk entry into that client's existing MCP settings, and reload its MCP connection.

The repository includes examples for Claude Desktop, Codex, VS Code, and generic stdio MCP clients. Use the generated configuration for the paths and runtime layout of your installation.

### 4. Give it a small first task

For example:

> Use the AgentDesk workstation for this task. Open Notepad in the assigned desktop, type “Hello from AgentDesk”, and take a screenshot to verify the text. Use only AgentDesk tools for desktop interaction. If Windows sign-in is needed, wait for me to complete it in the native window. Complete the task when the visible result is verified.

### 5. Watch, intervene, and finish

Follow the task from the monitoring room. Pause it or take over the desktop if needed.

Closing a native desktop window only hides that window. To release an idle workstation's resources, use **Close workstation** in the monitoring room; this signs out that session and closes its applications. Finish active tasks and wait for cleanup first.

## Connect your agent

### Client requirements

The client must support **local stdio MCP, tool calls, and image results**. AgentDesk supplies the tool server; reasoning and model configuration belong to the client.

| Client | Included example |
| --- | --- |
| Claude Desktop | `mcp-config.claude.json.example` |
| Codex | `mcp-config.codex.toml.example` |
| VS Code | `mcp-config.vscode.json.example` |
| Other MCP clients | `mcp-config.stdio.json.example` |

For manual configuration, the following shows the structure of a portable installation. **Replace `C:\AgentDesk` and confirm the executable location against your package.** The integration panel is the preferred way to obtain current paths.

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

Keep machine-specific configuration and credential files local. Each external client should start its own MCP process.

See [client integration and task routing](docs/client-routing.zh-CN.md) for detailed setup and lifecycle behavior.

### Task lifecycle

| Stage | Tools | What the agent does |
| --- | --- | --- |
| Request a workstation | `desk_acquire` | Submit a task and receive its identity and allocation state. |
| Wait for readiness | `desk_task_status`, `desk_wait` | Follow queue position, startup progress, or a request for local Windows sign-in. |
| Inspect the desktop | `desk_observe`, `desk_capabilities` | Read a screenshot and discover supported actions. |
| Operate and verify | `desk_act` | Act using the current lease and display versions, then observe the result. |
| Wait for a person | `desk_set_waiting` | Mark the task as waiting for approval or operator input. |
| Finish | `desk_complete`, `desk_cancel` | End the task and let the Broker coordinate workstation cleanup. |

A workstation is ready for input only after the Broker verifies it. Clients should follow the returned task state and `nextAction` rather than guessing readiness or repeating an uncertain action.

## How it works

~~~mermaid
flowchart TD
    A["MCP agent client"] --> M["AgentDesk MCP · stdio"]
    M --> B["Local Broker · queue and leases"]
    O["Monitoring room · operator"] --> B
    B --> W1["Windows workstation A"]
    B --> W2["Windows workstation B"]
~~~

The MCP server connects your agent client to the local Broker. The Broker owns task scheduling, leases, session verification, and input gating. Native workstation components handle Windows desktop sessions. The monitoring room provides observation and operator controls.

Independent sessions separate desktop input and window focus. **They are not virtual machines or a security sandbox**: applications still share the host's CPU, memory, GPU, and storage, and workstations using the same account can access that account's files.

## Compatibility and current limits

| Area | Current behavior |
| --- | --- |
| Platform | Windows x64; the host must be able to establish independent interactive sessions. |
| New pool capacity | Two workstations by default. Existing pools retain their saved capacity. |
| More workstations | Requires machine-by-machine validation; memory, graphics initialization, and application behavior affect capacity. |
| Unverified Windows builds | Where prerequisite checks pass, the setup flow can offer explicit experimental configuration followed by restart and local self-test. |
| Blocking conditions | Damaged components, incompatible architecture, restrictive policy, or provider conflicts are surfaced by the host check. |
| Application support | Test applications individually, especially programs with single-instance behavior or demanding GPU requirements. |
| Operating scope | Local workstation automation through local stdio MCP. Clients that only support remote HTTP need a host-side connection mechanism. |
| Model access | Supplied by your agent client. AgentDesk does not bundle an AI model or model-service subscription. |

Initial host setup may enable Remote Desktop, configure same-account sessions, and register the included TermWrap/Zydis compatibility layer. The client compatibility path adjusts session restrictions in service memory rather than replacing the Windows DLL on disk. Review the setup screen for the changes applicable to your machine.

The control API listens on loopback. System RDP reachability follows the machine's existing firewall configuration; setup does not add inbound firewall rules. Remote model providers may still receive screenshots and tool results through your agent client.

Use **Recovery and configuration** to access the recorded-configuration recovery flow. A Windows update that changes a tracked backend component can pause new allocation until compatibility is checked again. See [first-run states and recovery](docs/setup/first-run.zh-CN.md).

## Build from source

Development requirements:

- Windows x64
- .NET 8 x64 SDK
- PowerShell 7.2+ and the built-in Windows PowerShell 5.1
- Python 3.11+
- Node.js 20+

Run from the source root:

~~~powershell
# Build the components and run the default automated checks
pwsh -File scripts/Build-Release.ps1

# Produce the source distribution
python -B Package.py

# Produce the Windows x64 portable distribution
python -B scripts/PortablePackage.py
~~~

The build publishes the Broker, MCP server, native controller, launcher, and host-check components. Automated checks cover simulated desktops, temporary loopback integration, MCP, and monitoring behavior. Actual Windows sign-in, graphics, and multi-session application compatibility still require host validation.

## Project structure

| Path | Responsibility |
| --- | --- |
| `src/AgentDesk.Broker` | Local API, monitoring room, and scheduling integration |
| `src/AgentDesk.Core` | Task, lease, and workstation lifecycle logic |
| `src/AgentDesk.Mcp` | stdio MCP interface for agent clients |
| `native/src` | Native Windows workstation control and desktop components |
| `src/AgentDesk.Launcher` | Application startup |
| `src/AgentDesk.Setup`, `src/AgentDesk.BackendSetup` | Host checks, assessment, and local setup/recovery helpers |
| `tests`, `native/tests` | Automated checks and integration tests |

## Contributing

Compatibility reports, reproducible bugs, documentation improvements, and code contributions are welcome.

For a workstation issue, include the application version, the Windows build reported by diagnostics, the task stage where it failed, and a short reproduction. Use the diagnostic export flow and review attachments for private information before publishing them. Do not include Windows passwords, bootstrap credentials, or task access tokens.

## License

AgentDesk's own source code is licensed under the [MIT License](LICENSE). Third-party components retain their respective licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

