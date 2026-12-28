# Heron.AutomationTenants.Server

面向多租户自动化的本地回环（Loopback）Go 控制服务，统一管理租户与机器池归属、原生自动化任务派发、持久化运行视图与增量日志收据、租户级 `Mutex` 资源池、定时触发器、同事务 Webhook 投递以及自动化 MCP 入口。

实际图与脚本执行留在执行机侧的原生 Worker 中完成：本服务不执行用户脚本源码、不推断自定义步骤内部状态，也不会在机器断线时擅自重跑已派发任务。

架构边界与状态不变量见 [服务端架构文档](../../../Docs/automation-tenants-server.md)，打包与归档规范见 [框架打包流程](../../../Docs/package-workflow.md)，模块开发命令与约束见 [AGENTS.md](AGENTS.md)。本地调试可从 [示例配置](config.example.json) 复制修改，切勿将真实环境配置提交入库。
