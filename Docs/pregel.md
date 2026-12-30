---
type: architecture
covers: [Source/Pregel/Core/**, Source/Pregel/Automation/**, Source/Pregel/Cli/**]
---

# Heron Pregel 自动化框架

| 模块 | 负责的内容 |
| --- | --- |
| `Heron.Pregel` | [图执行与检查点](pregel-engine.md)、[强类型 DSL、进程与归档](pregel-authoring.md) |
| `Heron.Pregel.Automation` | `AutomationHost` 管理任务、计划、租约和历史，`Heron.Pregel.Scripting` 负责 Roslyn CSX 编译与装载 |
| [Pregel Avalonia](pregel-avalonia.md) | 原生工作台、参数、日志和审核界面 |
| [AutomationTenants](automation-tenants.md) | Worker、跨机派发和分布式资源协调 |
| [AI 编排](#agent-编排工具) | 公共 AI 依赖 Pregel，用运行时子图实现委派。图内核不依赖 AI 或 UI |

独立 CLI `heron-pregel` 输出到 `Binaries/Heron/Pregel.Cli/`，也可安装为 .NET 工具。数据根按 `--home`、`HERON_PREGEL_HOME`、`~/.heron-pregel` 依次选择。`apply` 只保存任务，`run` 执行，`serve` 常驻并触发计划。见[命令行操作](../Skills/heron-pregel/references/operations.md)。

## 身份与宿主边界

任务由 ID 标识。同一模板下，官方任务（ID 以 `official.` 开头）与本地任务允许同名。名称查重和按名称复用均限于各自来源。

图指纹、节点 ID 和默认 JSON 编码器使用持久化类型身份。`Tooling` 和 `Scripting` 保留合并前的逻辑程序集名，覆盖泛型参数和数组元素。嵌入方改名时，在构图和装载脚本之前调用 [PregelIdentity.MapName(current, former)](../Source/Pregel/Core/Primitives.cs)。需要调整旧脚本时由宿主提供 [PregelScript.SourceTransform](../Source/Pregel/Automation/Scripting/PregelScript.cs)，变换只用于编译，不回写原文件或内容版本。

### 脚本与执行目录

已安装脚本包和执行快照只读。单次产物写入节点的 `WorkingDirectory`，跨运行缓存用 `AutomationScriptStorage.CacheDirectory`。宿主可将缓存映射到包外。无映射的本地脚本用不参与内容哈希的 `.cache`。启动时向宿主报告所用快照，供[版本回收](automation-tenants.md#published-sources-and-snapshots)记录最近使用时间。

### 任务、执行与恢复

- 桌面和 CLI 共用数据目录时共享执行租约。Windows 用命名互斥量保护存储更新，其他平台用 `.store.lock`。任务默认通过历史文件旁的 `.lease` 互斥。`AllowParallel` 允许任务并行，仍受[图资源规则](pregel-authoring.md#资源互斥-mutexrule)限制。最后一项执行结束并释放租约后，宿主在锁外通知一次空闲，既有历史与重复终态不触发通知。
- 入队、审核和终态保存在任务 JSONL 历史中。运行中原子替换单次进度文件，其他进程可读，终态提交后以历史为准。宿主合并持久化摘要与当前活动运行，按行偏移读取详情，不必加载其他运行的步骤与产物。
- 宿主按脚本编译结果判定图、审核、派生重跑和子图读取能力。普通脚本缺少图拓扑，不能只执行选中步骤。图中断时保存审核请求，重启后仍可处理。失去执行进程的运行按[引擎恢复规则](pregel-engine.md#手动继续与从节点重新运行)关闭。

## Agent 编排工具

[AgentWorkflowTools](../Source/AI/Runtime/Workflow/AgentWorkflowTools.cs) 的作用域是一次管理节点调用。宿主提供允许的 Agent 名称、处理器和稳定的工具调用 ID，将 `Functions` 注册给模型。C# 校验参与者、任务和轮数，构造[运行时子图](pregel-engine.md#运行时子图)。模型不提交拓扑或执行器。

MAF 进程内的受信任宿主通过 `AgentGraphRegistry.Register` 显式登记业务图，每回合取一次快照。用 `AgentGraphDefinition.FromGraph` 绑定已编译的 `PregelGraph<TInput,TOutput>`、输入转换和结果投影，或提供从检查点计划重建的图构造函数。宿主负责选择可委派的确定性模板并验证业务输入。普通桌面进程内注册的任务不会跨进程自动公开。插件清单不能指定可执行代码。

获得授权的前台负责人可通过 `Spawn` 加 `Wait` 或 `Fanout` 委派图。图不参加 GroupChat 或 Handoff。`AgentGraphInput.RootRunId` 传递本次 MAF 根图的运行标识。子图仍有独立检查点 ID，事件通过原有 `subgraph.event` 链回到根观察器。已编译图使用 `BindChild` 在空子图构造器内执行 DSL 的 Graph 展开与结果汇合。

- `Spawn` 返回本轮任务 ID，`Wait` 取得结果。每个管理回合最多同时持有 4 个未领取的任务，累计最多启动 16 个，`ContinueAgent` 共用这两个限额。`Wait` 领取完成的任务后释放并发名额，累计数保持不变。拒绝的请求不占名额，已用任务 ID 本轮不可重用。宿主通过 `await using` 等待未领取的子任务退出。
- `Fanout` 可广播一个共享任务，也可按位置分发 `tasks`。同时指定 `agents` 时数量须一致，结果按输入顺序归集。`Fanout` 与 `GroupChat` 每次最多 16 个席位，同一角色可重复，图代理只能出现一次。`GroupChat` 支持 1 至 6 轮、最多 64 次发言，按席位依次读取已提交消息。
- `Handoff` 把任务交给指定的另一位执行者，关闭本轮原管理者的派发权限。宿主应以 `Transfer` 为最终结果并停止当前管理者的推理。
- 重放需要宿主保留相同的工具调用 ID 和参数。相同 ID 对应不同参数时拒绝调用。模型会话和未落盘的推理由宿主管理。

`AgentHandler` 可抛出 `AgentTaskException` 表示局部失败，错误码和可公开消息随 `AgentMessage` 一起汇合，其他分支照常提交。取消和未分类异常沿用图引擎的失败语义。失败的 Handoff 不转移所有权。

## 脚本重新加载

启动恢复也会复用编译失败的诊断。输入未变时保留错误提示，不重复编译。入口或依赖变化、缺失的引用或脚本补齐后，下次恢复重试。显式重新加载始终重新编译。

恢复登记脚本时，宿主先校验脚本源和执行快照。入口及递归 `#load` 的编译文本、导入、运行时、宿主和引用程序集均未变时，复用自动化数据目录 `compiled-scripts/` 中的编译结果。缓存缺失、损坏或过期时重新编译。每次加载都创建独立的可卸载上下文，绑定当前插件并重新执行模板工厂，读取当前输入配置。缓存不保存运行实例或任务状态。

已加载实例沿用加载时的 `#load` 依赖。显式重新加载时，即使入口文件未变，也重新读取并编译入口和共享依赖。升级后图指纹改变时，旧检查点不能直接恢复。

## 构建与验证边界

核心库和自动化库在 NuGet 包的 `api/` 目录附带工程源码，用于提取公开签名与 XML 摘要。版本和符号规则见[框架打包](package-workflow.md#versions-and-source-paths)。执行与 UI 契约测试分别位于 [Heron.Pregel.Tests](../Tests/Heron.Pregel.Tests/) 和 [Heron.Pregel.Avalonia.Tests](../Tests/Heron.Pregel.Avalonia.Tests/)。

C# 测试用 `[Anchor]`，Go 测试用 `// Anchor:` 标明所保护的文档契约。[TestAnchorTests](../Tests/Heron.Pregel.Tests/TestAnchorTests.cs) 检查目标文件与章节是否存在。
