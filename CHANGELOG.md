# AgentDesk v0.10.0-rc.3

Monitoring-room refresh / 监控室更新

- Opening a new portable release can refresh an already running compatible v9 monitoring room, including the new Logo, without restarting the Broker or workstation controllers. The existing account, task pool and credentials stay in their original directory.
- The launcher verifies the existing process identity, protocol, capabilities, serving directory and new public-asset manifest. It stages assets at unique URLs, backs up the original HTML and atomically switches the entry page. Repeated launches preserve the current UI; an older release cannot downgrade it.
- A verified experimental configuration shows a compact “本机已验证 · N 席” header button. Click it to expand the experimental status, exact coverage, diagnostics and recovery controls. Pending verification, drift and failures always show the full banner. The backend compatibility checks remain active.
- 新版启动时同步更新旧监控室页面和 Logo，已有工位保持运行。通过验证后顶部提示收起为小标记；验证异常自动展开。

Download **AgentDesk-v0.10.0-rc.3-win-x64.zip**, extract the complete archive and run `AgentDesk.exe`. This release updates public monitoring-room files on a verified compatible running instance; it does not replace a running Broker executable or reinstall the Windows backend. The original page backup is stored under the original directory's `runtime/monitor-backup-*.html`.

---

# AgentDesk v0.10.0-rc.2

Startup reliability update / 启动可靠性修复

- Fixes exit code 1 with no `broker.log` when a newly extracted portable copy finds an existing AgentDesk instance. Normal startup verifies the instance's Windows identity, process and original registration, then opens its monitoring room. Existing workstations stay running; credentials and pool state are not copied between directories.
- Shows the actual startup failure in the error dialog and saves it in `runtime/launcher.log`, including errors before the Broker starts. Large UTF-8 process output is drained without blocking startup.
- Explicit automation roots and test invocations retain their original scope and reject instances from other directories.
- Windows CI passed both the startup-fix branch and PR: source export, full build/regressions, startup reuse, HTTP/MCP integration, monitoring-room tests, and portable archive verification. The release workflow repeats those checks before publication.
- 修复重新下载、解压后因旧实例仍在运行而启动失败的问题；正常启动会核验并打开原监控室，保留已有工位。启动失败时显示具体原因，并写入 `runtime/launcher.log`。

Download **AgentDesk-v0.10.0-rc.2-win-x64.zip** for the complete application. Extract the entire archive to a writable directory and run `AgentDesk.exe`. The source ZIP is for developers. This update covers startup reliability; Windows session-backend compatibility and the live Restore/Windows Update acceptance limits below still apply.

---

# AgentDesk v0.10.0-rc.1

Windows x64 release candidate · Windows x64 候选版

- Exits cleanly with an error when another Broker already claims the requested workstation controllers, avoiding an unhandled startup exception and delayed Windows crash reporting.
- Adds an explicit experimental setup path for eligible Windows x64 client builds outside the historical verified profile. After a restart the monitor verifies simultaneous independent sessions and frames for the configured capacity before opening task allocation. It continues to show the experimental status.
- Detects changes to the Windows service DLL fingerprint and pauses new task allocation until compatibility is verified again. Restores from the original configuration snapshot even when the install payload or historical build match is unavailable.
- Adds offline diagnostics and a local-agent deployment handoff. Accepts the authentic Windows service DLL's WinSxS hard link while continuing to protect installer and state paths. Sets UTF-8 output for backend diagnostics.
- Shows cleanup recovery controls on the seat card when cleanup requires attention.
- Ships Windows release automation that builds and tests from the exported source ZIP, then produces the Windows x64 portable ZIP with .NET 8. Both archives have SHA-256 sidecars. The TermWrap v0.7 and Zydis binaries are bundled with their source-project notices.

在满足条件的未知 Windows x64 客户端上，可明确选择实验配置。重启和本机自测通过后开放分配，监控室继续显示实验标记。更新可能触发重新核验。恢复依靠原始配置快照，同时附带离线诊断与本机编程 Agent 交接。

The incoming implementation was tested on one Windows 11 Pro x64 25H2 machine, build `26200.7840`, before release preparation. That run covered two live seats, keyboard and mouse isolation, MCP queuing, takeover, and seat shutdown and wake. Full Restore with a reboot and a real Windows Update were still pending on that host.

Publication preparation compiled the current components on Windows x64 with .NET SDK 8.0.428. C# regression runners, native protocol checks, HTTP/MCP integration, source/portable packaging tests, diagnostic privacy checks, and 61 monitoring-room tests passed. The backend transaction suite reached a real temporary HKCU registry fixture that the execution sandbox denied; the complete suite still requires a successful Windows CI run before the portable release is published. A symbolic-link fixture was skipped where link creation was unavailable. The transaction fixtures isolate intentionally unsafe files and provide inheritable fixture ACLs without changing the production access policy.

This candidate carries the existing .NET 8 runtime requirement. Microsoft ended .NET 8 support on November 10, 2026. [Microsoft .NET 8 download and support status](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
