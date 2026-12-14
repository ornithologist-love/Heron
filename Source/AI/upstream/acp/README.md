# ACP Agent Provider

ACP 使用公共 Agent 目录、协议执行和会话选项入口。原有传输、认证、审批、活动日志及线程恢复继续由本包维护；Cursor 与 Antigravity 的额度实现也由本包注册。

宿主组合必须同时加载 `@common/agent-protocols`，由它提供 ACP 必需的 `agentSessionOptions` 服务。

职责与会话语义见[本机 Agent](../../Docs/architecture/extensions.md#本机-agent)。
