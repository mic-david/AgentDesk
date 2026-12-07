# Security reporting · 安全问题反馈

Report suspected security issues privately using **Security → Report a vulnerability** if the repository enables private vulnerability reporting. Otherwise contact a maintainer privately. Include the AgentDesk release or commit, Windows build and architecture, affected operation, and the shortest safe reproduction. Share only the relevant reviewed excerpts from the offline report.

如发现安全问题，请使用 GitHub 仓库的私密漏洞报告入口，或私下联系维护者。说明 AgentDesk 版本、Windows 构建与架构、受影响动作及安全复现步骤。公开问题单仅放脱敏说明。检查导出的诊断，去除个人路径、账号名和 SID。密码、引导令牌、租约令牌、UI 令牌、票据、桌面截图、原始快照、MCP 私有配置和 `runtime/pool` 须留在本机。

AgentDesk uses a local loopback control plane. The optional Windows client backend changes Remote Desktop service configuration with explicit local administrator authorization and records the original configuration for restoration. Access to the Windows RDP listener remains subject to the host's firewall and policy. [Compatibility and recovery](docs/setup/compatibility-policy.zh-CN.md)
