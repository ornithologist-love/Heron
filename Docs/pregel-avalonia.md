---
type: architecture
covers: [Source/Pregel/Avalonia/**, Source/Client.Host/HostModel.cs, Tests/Heron.Pregel.Avalonia.Tests/**]
---

# Pregel Avalonia 自动化工作台

`Heron.Pregel.Avalonia` 在 `AutomationHost` 之上显示任务、模板、动态表单、触发器、图、日志、审核和产物。执行与状态存储归[自动化宿主](pregel.md)，远端连接和协议见 [AutomationTenants](automation-tenants.md)。

## 宿主扩展贡献（Host Contributions）

嵌入方将持有的 `AutomationHost` 传给 `AutomationPageViewModel`。通过 [AutomationPageExtensions](../Source/Pregel/Avalonia/AutomationPageExtensions.cs) 可分别提供历史面板 `CreateHistoryPanel`、全局设置 `CreateSettingsPanel` 和流程上传 `CreateWorkflowUploadPanel`。没有对应工厂时隐藏该入口。框架提供弹窗，宿主负责内容、初始化和保存校验，设置变更后刷新参数编辑器的默认值。

共享参数、脚本根目录与可选发布器由 `AutomationRuntime` 提供。导出的诊断日志写入 `ClientHostProfile.LogsDirectory` 下的 `Automation`。更换页面不改变任务和运行 ID、检查点格式或数据布局。

## 执行与页面生命周期

宿主用 `NativePageActivity` 传递页面激活状态。`SetPageActive(false)` 暂停刷新、取消脚本检查和表单选项加载，忽略迟到结果。正在执行的任务和定时触发器继续运行。`SetPageActive(true)` 重新读取脚本目录、任务进度与运行记录。销毁视图模型只释放页面资源，后台服务由宿主关闭。

Debug [桌面监听](client-framework.md#desktop-hot-reload)中，自动化 UI 程序集或共享控件的 C# 更新只替换内层页面。外层保留宿主的页面活动绑定和视图模型，旧页面解除事件订阅。参数设置区域恢复滚动位置，已打开的模态对话框关闭后再刷新。

## 阶段与节点图

编排、运行记录的执行流程及其子图共享当前页面的视图选择，默认按阶段显示。切到节点图时，[图画布](client-controls.md#图画布)直接使用原步骤视图模型，保留勾选、日志、审核和子图导航的对象身份。普通进度和状态更新只刷新卡片，保留选择和视口。依赖、阶段成员等结构变化才重新排布。

节点图递归展开阶段。同一层内按步骤键解析依赖，阶段的上游连到它的普通入口，普通出口连到下游。失败恢复步骤不作为阶段入口或出口，恢复来源用单独的条件边表示。未指定依赖时沿用顺序，显式空依赖保留并行入口。收尾沿用阶段图的最后一个来源。带子图的普通步骤保留为单个节点，进入后才展示内部步骤。

阶段视图的横向阶段区和阶段内并行分支复用 `Heron.ClientControls` 的 `DependencyGraphPanel` 及 `AutomationGraph.axaml`。其他宿主可用自己的拓扑和操作接入这些控件，无需引用 Pregel 的页面模型或执行器。

## 独立宿主与设计期预览

[Heron.App](client-framework.md#heron-client-launcher) 持有本地运行时，通过 `IAutomationRegistry` 向插件开放注册。`--data <目录>` 指定宿主状态根，自动化使用其 `automation/` 子目录。`--script <文件.csx>` 可重复传入，启动时打开所在目录并装载脚本，不直接发起运行。设计期预览和 [Gallery](client-controls.md#gallery-边界) 使用隔离的内存样例，不启动 `AutomationHost`。

<a id="artifact-markdown-preview"></a>

## Markdown 产物预览

Heron 独立宿主和嵌入方使用同一产物视图。Markdown 产物以[原生只读文档](client-controls.md#render-as-edit)显示，「原文／渲染」在同一文档内切换，不丢选区；只有源码和普通文本视图提供行号选项。JSON 中的 Markdown 字符串可切回原始 JSON，其他文本保留语法高亮的原文视图。人工审核报告也使用原生只读文档，审核对话中的短消息仍走轻量渲染。产物预览不写文件、不加载 Markdown 内引用的资源；原有的打开文件命令仍由宿主触发。

## 周期与单次调度

间隔计划从固定 UTC 基准按整分钟倍数计算，缺省基准为 Unix 纪元。重新打开编辑器不改变相位。系统睡眠期间错过的间隔合并为一条跳过记录。单次计划使用所选时区的日期与时间，经过该时刻后不再产生下一次运行。多条计划同时到期只触发一次。
