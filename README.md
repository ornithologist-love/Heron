# Heron

Heron 是面向 Avalonia 桌面应用与持久化工程自动化的 .NET 10 可复用基础框架，并配套独立的 Go 多租户自动化控制服务。同仓的 [Heron.AI](Source/AI/README.md) 提供本地 AI 运行时、Web 工作台和独立桌面应用，按[开发指南](Source/AI/DEVELOPMENT.md)单独构建。

## 模块与架构文档导航

- **[Heron.Core](Docs/core.md)**：零外部依赖的纯 BCL 基础库（有界双流子进程执行、受控进程登记、模块化 JSON 配置、安全路径与通配匹配）。
- **[ClientControls 与控件 Gallery](Docs/client-controls.md)**：通用 Avalonia 控件库、明暗双主题语义 Token、窗口外壳组件，以及支持独立运行或作为插件挂载的控件工作台（含纯内存自动化 Mock）。
- **[ClientFramework 插件模型与桌面宿主](Docs/client-framework.md)**：版型（Edition）原子装配、ALC 隔离加载、`host_api` 主次版本兼容、激活失败回滚、`ShellWindow` 主窗口外壳、原生 WebView 可见性门控与桌面基础设施。
- **[客户端插件编写指南](Docs/client-plugins.md)**：客户端插件的六条边界规则、最小实现代码、独立启动器冒烟与版型装配方法。
- **[Heron Pregel 自动化框架](Docs/pregel.md)**：持久化图计算、Roslyn CSX 脚本装载与热重载、旧名称兼容映射及独立 CLI（`heron-pregel`）。
- **[Pregel 图执行引擎设计](Docs/pregel-engine.md)**：超步同步屏障、确定性归约、检查点 CAS、动态子图展开（Mutation）、断点继续/从节点重跑与手动跳过（ManualSkip）内核不变量。
- **[Pregel 编写范式](Docs/pregel-authoring.md)**：强类型单值流 DSL、条件控制（`When` / `ReturnIf`）、阶段（`Stage`）、幂等收尾（`Finally`）与并行集合展开（`Parallel` / `ForEach` / `Map`）。
- **[Pregel Avalonia 自动化工作台](Docs/pregel-avalonia.md)**：可复用的原生自动化界面、宿主扩展面板接缝，以及页面失活取消前景探测而不断后台执行的生命周期契约。
- **[AutomationTenants 远程派发运行时](Docs/automation-tenants.md)**：远程 Worker 协议、内容寻址脚本快照、双指纹部署校验、增量日志字节回执与跨机资源恢复。
- **[AutomationTenants Go 租户控制服务](Docs/automation-tenants-server.md)**：本地回环 Go 控制服务，承载多租户与机器池归属、池化子图认领与证据归档校验、租户级 `Mutex` 资源池、持久化状态账本、同事务 Webhook Outbox 与只读发布账本。
- **[框架打包与交付流程](Docs/package-workflow.md)**：版本锁定、API 兼容基线校验、Debug/Release 符号路径契约以及 `.nupkg` 与 Go 服务端归档的构建交付规范。

## 常用开发与验证命令

环境要求：PowerShell 7、支持 .NET 10 的 .NET SDK（Go 服务端构建另需 Go 工具链）。

- **预览打包计划或构建全量框架包**（产物输出到工作区 `Publish/Heron`，不进入 Git）：
  ```powershell
  pwsh -File ./Pack.ps1 -List
  pwsh -File ./Pack.ps1
  ```
- **启动控件 Gallery 工作台**：
  ```powershell
  dotnet run --project Examples/ClientControls/Gallery --configuration Debug
  ```
- **使用独立宿主打开真实自动化工作台并装载示例脚本**：
  ```powershell
  dotnet run --project Source/Client.Host -- --script Examples/Pregel/hello/Hello.csx
  ```
- **运行全量框架契约测试**：
  ```powershell
  dotnet test Heron.sln --configuration Release
  ```

快速上手示例可参考 [Hello 示例图](Examples/Pregel/hello/Hello.csx)、[人工审核示例图](Examples/Pregel/review/Review.csx)、[Pregel 编写范式](Docs/pregel-authoring.md) 或 [Pregel 技能指南](Skills/heron-pregel/SKILL.md)。

Heron 采用 [MIT 许可证](LICENSE)开源；改编的第三方控件与图标声明见 [第三方开源声明](Source/ClientControls/Controls/THIRD-PARTY-NOTICES.md)。
