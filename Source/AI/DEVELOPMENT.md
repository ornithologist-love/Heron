# Heron.AI 本地开发

从 Heron 仓根进入 `Source/AI`，本页的命令和生成目录均以此处为基准。DSH Web、Docking、MCP Manager 与 Skill Manager 随 Heron.AI 源码维护。来源和许可证见[依赖来源](Docs/guides/dependencies.md)。

## 拉取与启动

使用 Git、Node 24+、pnpm 11.28.5 与 .NET SDK。Node 用于构建，.NET 宿主提供 Web 服务。`Workflow` 直接引用同仓的 [Pregel](../Pregel/Core/Heron.Pregel.csproj) 工程，构建 AI 无需预先打包框架。

~~~powershell
pnpm install --frozen-lockfile
npm run build
npm start -- --state-dir .cache/dev-state
~~~

标准构建生成 `dist/app/AIHost`，Web 资源位于 `AIHost/wwwroot`。运行 `npm run start:app` 打开 Heron.App 的 AI 页。`npm run build:all` 先构建 AI 再发布统一桌面应用，已有最新 AI 产物时可直接执行 `npm run build:app`。输出位于工作区 `Binaries/Heron/ClientHost/Release/net8.0/publish`。`HeronAI.App` 作为类库保留给 Team 独立版使用。详见[桌面宿主](../../Docs/client-framework.md)。

普通构建是 Public 组合。业务内容、宿主适配、远程服务和更新策略由外部包提供；发行方通过显式组合清单预装，或由用户使用原生插件管理器安装。公共构建不查找原维护者的工作区。

认证 URL、凭据、状态和验证数据不提交。调试使用临时 stateDir，应用载荷与用户数据分开。具体宿主的 SDK、C# 插件包装和部署由接入方的标准入口负责。

## 手机预览

运行 npm run dev:mobile，构建后启动本地 sidecar 并打开手机视口。它预览公共响应式页面，不模拟手机操作系统、远程登录或软键盘。视口切换保留页面状态，停止终端结束该预览。

## 修改 Web 前端

在 `packages/dsh-web` 中修改 Web 壳（`shell-src`）、客户端模块（`clients`）或共享协议（`wire`）。增减模块时同步 `clients.json`，具体分工见[业务定制边界](Docs/architecture/dsh-customization.md)。

`npm run dev` 执行标准构建，启动 .NET 宿主并在收到 ready 后打开浏览器。默认状态目录为 `.cache/dev-state`。涉及宿主显示的改动还要在实际宿主中验证，启动协议见[宿主契约](Docs/architecture/HOST-INTEGRATION.md)。

## 修改与提交

公共机制放在 `packages/` 的对应目录，具体业务和产品策略由可选包维护。底座缺少能力时按[业务定制边界](Docs/architecture/dsh-customization.md)补通用接口；不把业务回流到底座。

执行标准构建并验证受影响的实际入口。测试遵循[源码指南](AGENTS.md)，Agent 编排测试位于 [Tests/Heron.AI.Tests](../../Tests/Heron.AI.Tests/)。未经授权不推送、不远程部署；Git 与依赖维护规则见[Git 工作流](Docs/guides/git-workflow.md)。
