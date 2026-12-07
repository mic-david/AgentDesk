# AgentDesk 部署与本机 Agent 交接

## 选择交给本机 Agent 的文件

| 文件 | 用途 |
| --- | --- |
| `AgentDesk-v0.10.0-rc.1-win-x64.zip` 和同名 `.sha256` | 核对后完整解压运行，包含 .NET 8 运行时。 |
| `AgentDesk-v0.10.0-rc.1-source.zip` 和同名 `.sha256` | 供编程 Agent 阅读、修复、回归和重建 Windows 便携版。 |
| `AgentDesk-Compatibility-Report.json` | 由目标电脑生成。审阅后交给负责这一台电脑的 Agent。 |

可以先只部署便携版。如果当前只有源码包，编程 Agent 可以在 Windows x64 开发机准备依赖、运行构建和测试，再把新便携包放到目标电脑。 [构建命令](README.md#从源码构建--build-from-source)

## 部署与适配

1. 用 `Get-FileHash -Algorithm SHA256` 核对 ZIP 与同名 `.sha256`，再解压到新的可写目录。保留目录结构和旧实例目录，避免覆盖运行中的程序、复用旧凭据或混用组件。
2. 打开 `AgentDesk.exe`。已配置的环境进入监控室。历史已验证配置可选「配置独立工位」，满足硬条件的未知构建可选「实验性尝试」。前者和后者都需要在本机确认对应操作，并由用户批准 Windows UAC。
3. 如果提示重启，保存工作并由用户正常重启，然后打开同一个 `AgentDesk.exe`。在本机 Windows 登录窗口完成需要的凭据输入。实验模式按监控室提示让当前容量所需的工位同时上线，默认两席。完成只读能力自测后，通过各席实际输入验证隔离。 [验收步骤](docs/setup/windows-validation.zh-CN.md)
4. 从「Agent 接入」导出当前实例的 MCP 配置，只将 `agentdesk` 条目合并到本机客户端。重新加载客户端，确认 `desk_acquire` 和 `desk_observe` 可用。 [客户端接入](docs/client-routing.zh-CN.md)

如果配置被拦截、重启后未就绪或遇到 Windows 更新，先使用配置窗口「导出诊断报告」，或双击随包 `tools\diagnostics\Collect-Compatibility.cmd`。脚本在同目录生成 `AgentDesk-Compatibility-Report.json`。本机 Agent 也可用 Windows PowerShell 直接运行同目录的 `Collect-Compatibility.ps1`，以 `-OutputPath` 指定报告位置。收集器仅投影类型和取值已核对的字段，原始错误文本与自定义服务路径不直接导出。分享前仍应审阅报告，移除额外手工添加的任何敏感内容。 [状态与可用动作](docs/setup/compatibility-policy.zh-CN.md)

## 复制给本机编程 Agent 的提示词

```text
请在这台 Windows 电脑上部署当前版本的 AgentDesk，并按验收文档验证两席。我会提供便携包、配套源码包及校验文件；已有诊断时会提供审阅过的报告。

先核对 ZIP 校验值和已有部署，再读 deploy.md、README.md 和 docs/setup/windows-validation.zh-CN.md。运行只读诊断，以工具的实际预检状态决定启动、实验配置、恢复核对或定位阻断。把解压、依赖准备、日志收集、构建、测试和 MCP 配置合并做完。需要我在 Windows 原生窗口输入密码、确认实际配置或恢复的 UAC，或保存工作后正常重启时，告诉我具体要做的那一步，完成后继续。

如果要改代码，先看 docs/setup/local-adaptation-prompt.zh-CN.txt。保留文件完整性、系统签名、架构、策略、服务冲突、事务快照和真实会话核验。对改动运行完整 Windows 回归并新建便携包，磁盘上的 Windows DLL 保持原样。实验安装必须保持明确选择与实验标识。完成后给出新包和校验值、当前可用状态、实测项目及剩余未验证项。密码只由我在 Windows 原生窗口输入。保留快照到恢复验收结束。
```

## Windows 更新与恢复

更新后出现指纹漂移时，从实验横幅点「恢复与配置」。当前服务配置保持一致且满足硬条件时，可以明确选择「重新实验性登记」，再完成本机自测。如果选择退出实验部署，通过环境设置的「恢复原始配置」批准 UAC，保存工作并按提示正常重启。恢复读取安装时保存的四项原值及类型，设置助手可以在安装 payload 缺失时使用受保护快照。出现快照或服务冲突时保留现场，先做只读核对。

---

**English handoff.** Give your local coding agent the matching portable ZIP, source ZIP, checksum sidecars, and a reviewed compatibility report if available. The agent can unpack, diagnose, build, run regression tests, and merge the local MCP configuration. The operator handles consent for system changes, Windows sign-in, and any required reboot in person. Use the Windows validation checklist to record deployment and recovery results for this machine.
