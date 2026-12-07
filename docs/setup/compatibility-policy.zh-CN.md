# Windows 兼容性与恢复

预检交叉核对实际内核版本、注册表版本、架构、系统 `termsrv.dll` 签名与指纹，并检查服务提供程序、组策略、随包组件和受保护安装记录。注册表的 Windows 产品名可能仍显示旧名称。判断系统时结合实际内核、构建号、UBR 与文件版本。

| 预检状态 | 处理 |
| --- | --- |
| `legacyConfigured` / `nativeHostDetected` | 按已有部署继续，实际登录后核验独立工位。 |
| `configurationRequired` 且设置窗可安装 | 按界面说明明确确认配置，批准本机 UAC，保存工作后正常重启。 |
| `unverifiedBuild` | 历史指纹未匹配。完整性、签名、架构、服务与策略满足条件时，可明确选择「实验性尝试」。 |
| `restartPending` | 保存工作并正常重启，再打开相同实例。 |
| `experimentalConfigured` | 重启后在监控室完成本机自测。只有核对会话、在线状态和画面后才开放分配，并保留实验标识。 |
| `recoveryReview` 或设置窗提示系统更新漂移 | 保留原始快照。根据检查结果重新实验性登记并自测，或恢复原始配置。 |
| `unsupported` / `unknown` | 按显示的具体阻断项检查，导出只读报告交给本机编程 Agent。 |

实验路径记录本机真实的 `termsrv.dll` 哈希、用户选择和组件指纹。历史指纹只对应原验证环境，单台主机自测的结果只适用于该机。Windows Update 改变已登记文件的指纹时，旧验证失效，Broker 暂停新任务分配。

安装写入固定的服务提供程序和策略，并保存四项原值与类型。设置助手在跨 UAC 时复核动作、包完整性和目标文件指纹。系统磁盘上的 `termsrv.dll` 保持原样。组件继续通过固定哈希检查，系统 DLL 真实性校验允许 Windows 正常的 WinSxS 硬链接。

恢复从 `AgentDesk.exe --show-onboarding` 进入「恢复原始配置」。设置助手依靠受保护快照复核当前提供程序与原值。缺少安装 payload 时可使用内置恢复路径。UAC 批准并完成后，按提示正常重启。出现快照损坏或外部配置冲突时，保留记录并导出诊断。

[首次打开](first-run.zh-CN.md) · [实机验收](windows-validation.zh-CN.md) · [部署交接](../../deploy.md)
