# Heron.AI

Heron.AI 是可独立运行或由 WebView 宿主承载的本地 AI 产品。MAF 处理模型和工具调用，[Heron.AI.Workflow](../../Docs/pregel.md#agent-编排工具) 将多 Agent 编排请求转成 Heron.Pregel 执行的动态子图，Web 使用原版 DSH 工作台、会话和设置界面。公共版支持会话、工作区、Skills、MCP、外部 ACP Agent 和历史导入。

旧版 DSH 会话可以直接查阅。要继续之前的工作，在「压缩模型」里选择渠道和模型，点击「压缩并在新会话继续」。原文和附件保留在旧会话，新会话顶部可展开查看模型生成的摘要。

## 本地开发

环境与依赖固定版本见 [开发指南](DEVELOPMENT.md)。在 Heron 仓的 `Source/AI` 目录执行以下命令。

~~~powershell
pnpm install --frozen-lockfile
npm run build
npm start -- --state-dir .cache/dev-state
~~~

标准构建生成 dist/app/AIHost，并校验 .NET、Web 静态资源和插件清单。Windows x64 上可直接运行 `dist/app/AIHost/maf/Heron.AI.MAF.exe --web`。

## 宿主承载

公共 Facade 管理进程、页面与通用桥接。具体宿主适配器由接入方单独交付和构建，所需 SDK 由宿主自己的标准流程提供；本仓独立 App 不依赖该适配器。

产品与宿主的启动、ready、工作区和退出协议见[宿主契约](Docs/architecture/HOST-INTEGRATION.md)。

## 插件机制

在设置中启停插件。安装、卸载和导出通过本地 CLI 操作。个人插件安装后默认禁用。

~~~powershell
$runtime = 'dist/app/AIHost/maf/Heron.AI.MAF.exe'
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

- [产品架构](Docs/architecture/ARCHITECTURE.md)与[模块地图](Docs/architecture/module-map.md)
- [模型目录与执行接入](Docs/guides/provider-catalog.md)
- [远程会话](Docs/guides/phone-remote-access.md)与[多目录工作区](Docs/guides/multi-folder-workspaces.md)
- [依赖来源](Docs/guides/dependencies.md)、[Git 工作流](Docs/guides/git-workflow.md)与[发布](Docs/guides/release.md)
