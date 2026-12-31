# Heron 开发指南

## 源码语言规范

- 源码注释、文档注释、TODO 和技术日志使用英文。修改注释时逐项核对对应符号、单位、条件和限制，禁止无关套话。协议、标识符、用户数据、测试输入和模型指令不机械翻译。
- C# 用户可见文案使用所属模块的 `Tr("feature.key", args)`，资源放 `I18n/*.json`，用 `HeronText` 和 `Localization.targets` 编译，复用 `TextCatalog`。`en`、`zh-Hans` 均须存在，占位符索引一致。禁止 `Pick` 内联双语、私有 `PluginText.Get` 和独立语言设置。控件原生 `ControlText`、AXAML `Localized`、Web 现有 locale registry 遵循各自契约。
- 手动检查见 [SourceLanguageCheck](Tools/SourceLanguageCheck/README.md)。不得将扫描结果代替语义审查。

## 框架边界

- Heron 维护可复用框架，Heron.AI 与 ClientFramework、Pregel、AutomationTenants 同属核心模块。Nest 各产品拥有应用、页面内容、插件入口和独立打包。Ksf 拥有产品宿主、业务模块、版型、私有适配与交付。禁止框架反向引用消费方源码、业务插件或私有服务。Perforce 传输、会话池、工作区查询和 SDK 依赖归 Nest 的 HeronSourceControl，框架只保留通用进程、日志和桌面机制。
- 先查现有契约和控件。只有去掉产品名称、业务策略和私有依赖仍有明确复用场景的机制才进框架。进程分类、事件含义、业务配色、版型名单、命令、文案、品牌、平台限制和包内必需文件由产品决定。示例和测试只用中性数据。
- 默认在主干工作，先检查当前仓和实际引用路径。改公共契约时核对宿主 API、共享程序集与消费方兼容性。迁移后清理旧引用，分别验证框架和受影响的消费方。保留无关改动。

## 模块入口

- 保持本仓的命名、分层、开发和文档规范；源码使用 `Source`，构建交付物使用 `Binaries`，NuGet 与服务端发布包使用 `Publish/Heron`（不进入 Git）。
- 修改构建或交付流程前先读 [package workflow](Docs/package-workflow.md)；新增目录按已有约定命名。
- 控件、主题与 Gallery 先读 [ClientControls](Docs/client-controls.md)；Gallery 使用 `dotnet run --project Examples/ClientControls/Gallery --configuration Debug`，输出到工作区 `Binaries`；消费方的标准开发入口继续有效。
- Pregel 内核、脚本层、独立自动化和 CLI 先读 [Pregel](Docs/pregel.md)、[图编写](Docs/pregel-authoring.md) 与 [引擎设计](Docs/pregel-engine.md)。
- 自动化原生页面、宿主贡献面板与独立启动先读 [Pregel Avalonia](Docs/pregel-avalonia.md)；页面生命周期不拥有后台执行。
- Heron.AI 先读 [Source/AI/AGENTS.md](Source/AI/AGENTS.md)。宿主按需组合 Runtime 和桌面适配层。模块不定义独立应用、安装包、签名或更新渠道。
- 写或装配客户端插件先读[客户端插件](Docs/client-plugins.md)；应用插件复用 [PluginSupport 与打包脚本](Docs/client-plugins.md#application-plugin)，用独立宿主验证解包目录。
- ClientFramework 的插件模型、桌面契约与运行时先读 [ClientFramework](Docs/client-framework.md)；宿主接口版本、业务文案、窗口策略及原生文件过滤规则由消费方维护。
- 远程 Worker、派发协议、子图传输与资源服务先读 [AutomationTenants](Docs/automation-tenants.md)；身份验证和产品接线由消费方提供。
- Go 租户控制服务先读 [AutomationTenants server](Docs/automation-tenants-server.md) 与模块 AGENTS，构建入口 `pwsh -File ./Pack.ps1 -ServerOnly`，Go 测试遵守模块中的框架契约锚点规则。

## 测试与交付

- 框架测试要写：新增或迁入的框架能力为其不变量、契约与安全属性补测试，每个测试标 `[Anchor]` 指向 `Docs/` 中成文的事实；已有测试随所属库迁移。不收业务测试（产品文案、版型、业务流程留在消费方仓）。不要为了让测试通过改断言或改行为。
- 禁止扩大任务范围或创建隔离编译目录；框架标准打包入口为 `pwsh -File ./Pack.ps1`（在项目正常的 `bin` / `obj` 目录编译，`-List` 仅评估包元数据不编译），NuGet 发布包输出到工作区 `Publish/Heron`，该目录不进入 Git。
- Debug 模式保留物理源码路径以支持源码调试与 XAML 热重载；Release 包使用共享 PathMap 与嵌入式符号。
- 宿主改名需在嵌入方显式执行身份与脚本迁移，禁止把产品的旧品牌名称硬编码进框架；`AssemblyVersion` 应独立于包版本保持稳定。
- 未经用户明确要求，禁止推送、部署、发布到远端源或创建发布 tag；本地打包不需要 commit 或 tag。
- 过程记录放已忽略的 `.work/`；长期文档放 `Docs/` 并携带治理元信息头。
