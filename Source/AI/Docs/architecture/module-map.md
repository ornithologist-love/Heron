---
type: architecture
covers: [packages, Facade, Runtime, ComputerUse]
---

# 客户端模块地图

浏览器和 WebView 共用 [DSH Web](dsh-customization.md)。[调用关系图](module-map.mmd)展示页面、.NET 服务和 Pregel 之间的关系。

## 内置功能归属

界面目录相对 `packages/dsh-web/clients/`，C# 目录相对 `Runtime/`。Web 只保留视图、交互和请求适配。模型、工作区和工具以宿主返回的状态为准。

| 模块 | Web | 宿主或工具 |
| --- | --- | --- |
| brand、ui、toolbar | 品牌定义、样式、输入栏和工具栏，图片与字体放在 `dsh-web/assets` | 产品构建提供品牌，宿主维护会话和权限 |
| agents、codex、providers | 选择宿主声明的外部 Agent、模型和选项 | `ACP/`、`AGUI/` 负责协议、续接和取消，`Web/BrowserRun.cs` 驱动回合 |
| archived-sessions、quota | 归档列表、额度面板 | `Web/WebChat.cs`、`Web/WebHost.cs`、`Web/Quota.cs` |
| docking、markdown-editor、browser | 工作台、编辑器与浏览器 Tab | `Web/Docking*.cs`、`Web/WebTerminals.cs`，原生浏览器由桌面 Facade 提供 |
| capabilities、mcp-manager、skill-manager | 连接器、技能与导入面板 | `Web/WebCapabilities.cs`、`Plugins/` 和 `MCPHost.cs` 处理来源、启停、凭据和调用 |
| [桌面控制](computer-use.md) | 无 | 可选的 `ComputerUse/` 桌面插件通过宿主工具目录提供 Windows 窗口、UI Automation、游戏输入和截图能力 |
| project-workspaces、页面桥接 | [多目录工作区](../guides/multi-folder-workspaces.md)、`dsh-web/bridge/` | `Web/Workspaces.cs`、`Web/WebModels.cs`、`Providers/` |
| 编排与委派 | 会话页显示步骤与子任务 | `Workflow/` 定义[编排工具](../../../../Docs/pregel.md#agent-编排工具)，调度和检查点由 Heron.Pregel 维护 |

新增模块应核对 [clients.json](../../packages/dsh-web/clients.json) 的入口和依赖，保留用于组件查找的[稳定标识](extensions.md#5-稳定标识)。构建与验证见[本地开发](../../DEVELOPMENT.md)。
