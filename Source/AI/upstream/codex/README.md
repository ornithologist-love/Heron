# Codex Provider

ChatGPT 订阅的 Codex App Server 接入。运行时标识保留 `codex-native`，用于续接已有会话。

Codex 自带 Agent 循环，因此请求里的系统提示不进入对话输入，而是作为线程的 `developerInstructions` 下发；续接同一线程时重发，使当前 Agent 的人格与纪律始终生效。`developer` 角色消息是 DSH 的工具声明更新，不发送：Codex 声明自己的工具。

职责与会话语义见[本机 Agent](../../Docs/architecture/extensions.md#本机-agent)。
