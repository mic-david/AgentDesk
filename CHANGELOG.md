# AgentDesk v0.10.0-rc.1

Windows x64 release candidate · Windows x64 候选版

- Startup fix: a fresh download can reopen an authenticated same-account instance in its original directory without stopping the Broker, changing the pool or copying credentials. Startup errors now retain their actual details in the GUI and `runtime/launcher.log`, including failures before Broker logging starts.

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
