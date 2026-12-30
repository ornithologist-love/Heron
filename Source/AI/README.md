# Heron.AI

Heron.AI 是 Heron 的核心模块，与 ClientFramework、Pregel 和 AutomationTenants 平级。MAF 处理模型和工具调用，[Heron.AI.Workflow](../../Docs/pregel.md#agent-编排工具) 将多 Agent 编排请求转成 Heron.Pregel 执行的动态子图，Web 使用原版 DSH 工作台、会话和设置界面。模块支持会话、工作区、Skills、MCP、外部 ACP Agent 和历史导入。

旧版 DSH 会话可以直接查阅。要继续之前的工作，在「压缩模型」里选择渠道和模型，点击「压缩并在新会话继续」。原文和附件保留在旧会话，新会话顶部可展开查看模型生成的摘要。

## 本地开发

环境与依赖固定版本见 [开发指南](DEVELOPMENT.md)。在 Heron 仓的 `Source/AI` 目录执行以下命令。

~~~powershell
pnpm install --frozen-lockfile
npm run build
~~~

标准构建生成 `dist/Runtime`，校验运行时、Web 资源和插件清单。宿主选择组件并负责最终交付。

## 宿主承载

桌面宿主通过 Facade 管理独立运行时进程与 WebView。无头宿主通过 [RuntimeHost](RuntimeHost.cs) 加载同一运行时，无需桌面组件。产品入口、业务适配、签名和更新归消费方。

模块与宿主的启动、ready、工作区和退出协议见[宿主契约](Docs/architecture/HOST-INTEGRATION.md)。

## 插件机制

在设置中启停插件。安装、卸载和导出通过本地 CLI 操作。个人插件安装后默认禁用。

~~~powershell
$runtime = 'dist/Runtime/Heron.AI.MAF.exe'
& $runtime --agent-plugin list
& $runtime --agent-plugin install ./example.zip
& $runtime --agent-plugin enable example
& $runtime --agent-plugin export example --output ./export.zip
& $runtime --agent-plugin remove example
~~~

内置 [Linear](packages/agent-plugins/linear-connector/README.md) 和 [Notion](packages/agent-plugins/notion-connector/README.md) 连接器。授权和 ACP 用法见[宿主契约](Docs/architecture/HOST-INTEGRATION.md)，插件格式见[扩展架构](Docs/architecture/extensions.md)。

## 许可

公共第一方代码使用 [MIT](LICENSE)；第三方组件保留原许可，见 [Third-party notices](THIRD-PARTY-NOTICES.md)。

## 架构入口

- [模块架构](Docs/architecture/ARCHITECTURE.md)与[模块地图](Docs/architecture/module-map.md)
- [模型目录与执行接入](Docs/guides/provider-catalog.md)
- [远程会话](Docs/guides/phone-remote-access.md)与[多目录工作区](Docs/guides/multi-folder-workspaces.md)
- [Git 工作流与依赖来源](Docs/guides/git-workflow.md)与[构建与组装](Docs/guides/build.md)
