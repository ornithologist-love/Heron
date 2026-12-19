---
type: architecture
covers: [packages, Facade, Runtime]
---

# 客户端模块地图

浏览器和桌面宿主共用 [DSH Web](dsh-customization.md) 和 .NET 服务。图源见 [module-map.mmd](module-map.mmd)。

~~~mermaid
flowchart TB
  Browser[浏览器或 WebView2] --> UI[packages/dsh-web]
  UI --> Clients[clients.json]
  Clients --> Bridge[dsh-web/bridge]
  Bridge -->|HTTP / SSE| Web[Runtime/Web]
  Web --> Runtime[Heron.AI.MAF]
  Web --> External[ACP / Codex / AG-UI]
  Runtime --> Harness[MAF Harness]
  Runtime --> Workflow[Runtime/Workflow]
  Workflow --> Graph[Heron.Pregel]
  Runtime --> MCP[MCP 与 Skills]
  AgentPlugins[packages/agent-plugins] --> MCP
  Runtime --> Sessions[工作区与会话]
~~~

## 内置功能归属

界面目录相对 `packages/dsh-web/clients/`，C# 目录相对 `Runtime/`。Web 只保留视图、交互和请求适配。模型、工作区和工具以宿主返回的状态为准。

| 模块 | Web | 宿主或工具 |
| --- | --- | --- |
| brand、ui、toolbar | 品牌定义、样式、输入栏和工具栏，图片与字体放在 `dsh-web/assets` | 产品构建提供品牌，宿主维护会话和权限 |
| agents、agent-protocols、acp、codex、ag-ui | `agents` 与 `providers` 展示宿主声明的外部 Agent 和模型 | `ACP/`、`AGUI/` 负责协议、续接和取消，`Web/BrowserRun.cs` 驱动回合 |
| archived-sessions、quota | 归档列表、额度面板 | `Web/WebChat.cs`、`Web/WebHost.cs`、`Web/Quota.cs` |
| docking、markdown-editor、browser | 原版工作台、编辑器与浏览器 Tab | `Web/Docking*.cs`、`Web/WebTerminals.cs`，原生浏览器由桌面 Facade 提供 |
| capabilities、mcp-manager、skill-manager | 连接器、技能与导入面板 | `Web/WebCapabilities.cs`、`Plugins/` 和 `MCPHost.cs` 处理来源、启停、凭据和调用 |
| runtime | `project-workspaces`、`providers` 及 `dsh-web/bridge/` | `Web/Workspaces.cs`、`Web/WebModels.cs`、`Providers/` 和 MAF 回合执行 |
| google-connector | 独立连接器自带界面 | `connectors/google/` 保留原宿主接口，未随 MAF 启用 |

## 构建与验证

- 产品只装配 `packages/dsh-web`、`Runtime`、`packages/agent-plugins` 和宿主显式选择的内容。稳定的浏览器模块 ID 供原组件互相查找，见[扩展架构](extensions.md#5-稳定标识)。
- `tools/` 下的 Agent 迁移、身份迁移与内容包转换只在显式调用时运行。旧 DSH 宿主源码留在 `upstream/` 供协议和行为对照，原有契约由 `npm run test:upstream` 单独验证。`npm test` 先通过标准构建校验并复用或更新产物，再运行现行测试与上游契约。直接运行 MAF 测试时，缺失运行时会使测试失败。
