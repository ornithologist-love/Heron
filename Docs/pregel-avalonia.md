---
type: architecture
covers: [Source/Pregel/Avalonia/**, Source/Client.Host/HostModel.cs, Tests/Heron.Pregel.Avalonia.Tests/**]
---

# Pregel Avalonia 自动化工作台

`Heron.Pregel.Avalonia` 提供可复用的原生 Avalonia 自动化工作台界面，涵盖任务与模板选择、基于 Schema 的动态参数表单、定时触发器管理、图拓扑导航、运行历史、实时日志、产物浏览、人工审核（Review）以及从断点继续/从节点重跑交互。

工作台纯粹作为 `AutomationHost` 的视图投影层运行，自身不引入第二套执行引擎或状态存储。包依赖 `Heron.Pregel.Automation`、`Heron.ClientControls`、`Heron.ClientFramework.Desktop` 与 `Heron.AutomationTenants` 的展示模型，不耦合任何具体业务宿主、登录鉴权或内部服务地址。底层图契约见 [Heron Pregel](pregel.md)，远程派发协议见 [AutomationTenants](automation-tenants.md)。

## 宿主扩展贡献（Host Contributions）

嵌入方宿主围绕其持有的 `AutomationHost` 单例创建一个 `AutomationPageViewModel`，并可通过可选的 `AutomationPageExtensions` 工厂注入两类宿主定制面板：

- **全局参数设置面板与流程上传面板**：框架负责承载模态弹窗外壳，面板内部的内容、初始化、校验与外部副作用由宿主实现；当未提供对应工厂时，界面自动隐藏该入口。设置面板保存关闭后会通知工作台是否发生了配置变更，以便当前参数编辑器立即刷新显示的默认值。
- **存储与路径复用**：共享参数、脚本根目录与可选的发布器继续由 `AutomationRuntime` 托管；导出的界面诊断日志写入 `ClientHostProfile.LogsDirectory`。挂载或迁移该工作台不会改变既有的任务 ID、运行 ID、检查点格式或本地文件布局。

## 执行与页面生命周期

**后台自动化执行与 UI 页面生命周期严格分离——页面视图绝不拥有后台运行的所有权：**

- **离页取消前景探测，不断后台运行**：通过 `NativePageActivity` 将工作台视图与宿主页面激活态绑定。当用户切换到其他页面、最小化窗口或隐藏主窗口（触发 `SetPageActive(false)`）时，工作台立即暂停高频 UI 刷新，并自动取消正在挂起的动态表单字段发现（Field Discovery）与脚本版本检查（同时丢弃失活后迟到返回的异步选项结果，防止污染当前编辑器）；但**绝不销毁 `AutomationHost`，也绝不中断正在执行的自动化任务或定时触发器**。
- **重返页面即时同步**：当页面重新激活（`SetPageActive(true)`）时，工作台重新从 `AutomationHost` 投影最新运行状态与进度。销毁工作台视图模型仅释放事件订阅与日志读取器，后台服务与远端连接仍归原宿主服务管理。

## 阶段与节点图

编排、运行记录的执行流程及其子图共享当前页面的视图选择，默认按阶段显示。切到节点图时，[图画布](client-controls.md#图画布)直接使用原步骤视图模型，保留勾选、日志、审核和子图导航的对象身份。普通进度和状态更新只刷新卡片，保留选择和视口。依赖、阶段成员等结构变化才重新排布。

节点图递归展开阶段。同一层内按步骤键解析依赖，阶段的上游连到它的普通入口，普通出口连到下游。失败恢复步骤不作为阶段入口或出口，恢复来源用单独的条件边表示。未指定依赖时沿用顺序，显式空依赖保留并行入口。收尾沿用阶段图的最后一个来源。带子图的普通步骤保留为单个节点，进入后才展示内部步骤。

阶段视图的横向阶段区和阶段内并行分支复用 `Heron.ClientControls` 的 `DependencyGraphPanel` 及 `AutomationGraph.axaml`。其他宿主可用自己的拓扑和操作接入这些控件，无需引用 Pregel 的页面模型或执行器。

## 独立宿主与设计期预览

- **在 `Client.Host` 中独立运行真实工作台**：
  [ClientFramework 独立启动器](client-framework.md)内置了真实的 `Heron.Pregel.Avalonia` 工作台与本地自动化运行时，并通过 `IAutomationRegistry` 向插件暴露：
  - `--data <dir>`：指定独立的本地自动化数据目录。
  - `--script <path.csx>`：启动后直接打开并装载指定的 CSX 脚本（仅装载预览，不自动触发运行）。
- **Gallery 内存 Mock 与设计期隔离**：
  控件库 Gallery 中的自动化页面始终保持为纯内存 Mock，不启动真实 `AutomationHost`。工作台提供的设计期投影辅助方法仅消费隔离的静态样本数据，不会在预览器中拉起后台运行时。`Debug` 构建保留物理源码路径以支持 AXAML 热重载，`Release` 包不包含任何热重载依赖。

<a id="artifact-markdown-preview"></a>

## Markdown 产物预览

Heron 独立宿主和嵌入方使用同一产物视图。Markdown 产物以[原生只读文档](client-controls.md#render-as-edit)显示，「原文／渲染」在同一文档内切换，不丢选区；只有源码和普通文本视图提供行号选项。JSON 中的 Markdown 字符串可切回原始 JSON，其他文本保留语法高亮的原文视图。人工审核报告也使用原生只读文档，审核对话中的短消息仍走轻量渲染。产物预览不写文件、不加载 Markdown 内引用的资源；原有的打开文件命令仍由宿主触发。

## 周期与单次调度

间隔计划从固定 UTC 基准按整分钟倍数计算，缺省基准为 Unix 纪元。重新打开编辑器不改变相位。系统睡眠期间错过的间隔合并为一条跳过记录。单次计划使用所选时区的日期与时间，经过该时刻后不再产生下一次运行。多条计划同时到期只触发一次。
