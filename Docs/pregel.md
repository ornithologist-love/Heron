---
type: architecture
covers: [Source/Pregel/Core/**, Source/Pregel/Automation/**, Source/Pregel/Cli/**]
---

# Heron Pregel 自动化框架

`Heron.Pregel` 是独立的 .NET 图计算与自动化执行框架，涵盖图执行内核、强类型 DSL、外部进程工具适配、Roslyn CSX 脚本装载、本地任务宿主与独立 CLI：

- **`Heron.Pregel`**：提供图执行内核与 `Heron.Pregel.Tooling` 外部进程/归档适配层。
- **`Heron.Pregel.Automation`**：提供本地自动化任务宿主（`AutomationHost`）与 `Heron.Pregel.Scripting` CSX 脚本编译装载层。
- **零业务耦合**：框架仅依赖 .NET 基础类库与公共 NuGet 包，不依赖任何具体产品源码、UI 框架或私有服务。内核执行机制详见[引擎设计](pregel-engine.md)，脚本与图编写规范详见[编写范式](pregel-authoring.md)。

## 身份与宿主边界

任务由 ID 标识。同一模板下，官方任务（ID 以 `official.` 开头）与本地任务允许同名。名称查重和按名称复用均限于各自来源。

- **单值流 DSL 与程序集身份**：
  - 框架采用单值流（Single-Value Flow）DSL；宿主升级时应同步更新脚本与共享依赖（`Shared`），升级前处于暂停态的旧拓扑运行需用新图重新发起。
  - 框架程序集的 `AssemblyVersion` 固定为 `1.0.0.0`，但修改程序集名或命名空间仍会改变持久化类型身份（影响图指纹、节点 ID 与序列化编码器）。因此 `Tooling` 与 `Scripting` 中的公共类型在计算图指纹、节点 ID 与默认 JSON 编码器身份时，继续保持合并前的逻辑程序集身份（含泛型参数与数组元素类型）。
- **宿主注入的旧名称兼容映射**：
  - 内核提供持久化名称映射入口。脚本装载仍保留 `PregelScript.SourceTransform` 钩子，供嵌入方在编译前改写脚本。
  - 需要兼容历史产品名称的嵌入方宿主，在构图和装载脚本前显式注册自己的旧名称映射表；框架自身不硬编码任何产品的历史品牌名，也不会篡改磁盘上的用户源文件内容、字符串字面量、注释或内容哈希（revision）。
- **API 源码随包分发**：
  - `Heron.Pregel` 与 `Heron.Pregel.Automation` 在 NuGet 包内附带各自的公开 API 源码清单，采用源码引用时从 `Heron/Source` 提取；两种形态从同一权威来源提取，公开签名与 `///` 摘要保持一致，不会因目录迁移而遗漏接口。
- **只读脚本快照与专用工作/缓存目录**：
  - 已安装的脚本包目录与执行快照均为只读位置，节点执行期间严禁向脚本包目录写入文件。
  - 每轮运行的临时产物统一写入节点上下文的 `WorkingDirectory`；跨运行复用的持久缓存（如编译好的辅助工具）统一通过 `AutomationScriptStorage.CacheDirectory` 获取（已准入脚本映射到包外独立缓存目录，本地未映射脚本使用排除在内容哈希之外的 `.cache` 子目录）。运行启动时会向宿主通报本次使用的快照路径，供最近使用（LRU）保留策略记账。
- **跨进程互斥、单活租约与资源准入**：
  - 同一数据目录中的桌面宿主与独立 CLI 共享执行租约。最后一项执行结束且租约已释放时，宿主在锁外通知一次空闲。启动前已完成的历史和重复的终态确认不再触发通知。
  - 同一数据目录的写入通过跨进程锁互斥（Windows 使用宿主配置的命名互斥量，Linux 使用数据目录文件锁）；远程派发与跨机资源传输由 [AutomationTenants](automation-tenants.md) 组合本地宿主完成。
  - 本地任务默认通过运行历史目录旁的 `.lease` 文件保证同一任务单实例运行（可通过任务配置 `AllowParallel` 显式放开并行）；图执行所需的业务资源锁由 Pregel 内核按图中声明的 `MutexRule` 统一向本地或远端协调器申请准入。
- **运行视图合成与真实图能力门控**：
  - 任务运行视图由持久化运行摘要与当前进程活动运行实时合并生成。入队、审核和终态保存在任务的 JSONL 历史中。运行中只原子替换该次执行的进度文件，其他进程和重启后的宿主均能读取。终态提交后以历史为准。替换失败时清理本次临时文件。
  - 宿主只缓存运行摘要和历史行偏移。读取一次执行的详情不需要反序列化其他执行的步骤和产物。
  - CSX 脚本装载后按实际编译产物暴露其真实具备的能力（是否为编译图、是否支持审核、是否支持派生重跑与子图结果读取）；“只运行所选步骤”要求目标脚本具备真实图拓扑能力，普通非图脚本在入队前即被明确拒绝。
- **审核与失败收尾边界**：
  - 待审核状态（`Interrupted`）仅由图中显式声明的人工中断节点（`HumanGate`）产生。
  - 节点执行失败、取消或抛出异常时，在当前引擎进程内先执行一次 `Finally` 收尾阶段再落入终态；若宿主进程崩溃退出，重启时发现的遗留运行直接标记为失败（“客户端退出，运行中断”），不跨进程排队补跑旧进程的 `Finally`，需要继续时统一通过“从失败处重试”从断点派生新运行。
- **独立 CLI（`heron-pregel`）**：
  - 独立命令行工具构建输出至 `Binaries/Heron/Pregel.Cli`（亦可作为 .NET Tool 安装），默认使用 `~/.heron-pregel` 作为数据根目录（可通过环境变量 `HERON_PREGEL_HOME` 覆盖）。

## Agent 编排工具

MAF 进程内的受信任宿主通过 `AgentGraphRegistry.Register` 显式登记业务图，每回合取一次快照。用 `AgentGraphDefinition.FromGraph` 绑定已编译的 `PregelGraph<TInput,TOutput>`、输入转换和结果投影，或提供从检查点计划重建的图构造函数。宿主负责选择可委派的确定性模板并验证业务输入。普通桌面进程内注册的任务不会跨进程自动公开。插件清单不能指定可执行代码。

获得授权的前台负责人可通过 `Spawn` 加 `Wait` 或 `Fanout` 委派图。图不参加 GroupChat 或 Handoff。`AgentGraphInput.RootRunId` 传递本次 MAF 根图的运行标识。子图仍有独立检查点 ID，事件通过原有 `subgraph.event` 链回到根观察器。已编译图使用 `BindChild` 在空子图构造器内执行 DSL 的 Graph 展开与结果汇合。

[`Runtime/Workflow`](../Source/AI/Runtime/Workflow/) 是[公共 AI](../Source/AI/Docs/architecture/ARCHITECTURE.md) 的编排模块，直接依赖 `Heron.Pregel`。图引擎负责动态子图、调度与检查点。

`AgentHandler` 可抛出 `AgentTaskException` 表示局部失败，错误码和可公开消息随 `AgentMessage` 一起汇合，其他分支照常提交。取消和未分类异常沿用图引擎的失败语义。失败的 Handoff 不转移所有权。

`Heron.AI.Workflow.AgentWorkflowTools` 的作用域是一次管理节点调用。宿主提供允许的 Agent 名称、处理器和稳定工具调用 ID，并将 `Functions` 注册为模型工具。模型仅指定参与者、任务、轮数或等待的任务 ID。C# 校验完整名单后构造[运行时子图](pregel-engine.md#运行时子图)，模型没有提交拓扑、表达式或执行器的入口。

- `Spawn` 返回本轮任务 ID，`Wait` 取得结果。每个管理回合最多同时持有 4 个未领取的任务，累计最多启动 16 个，`ContinueAgent` 共用这两个限额。`Wait` 领取完成的任务后释放并发名额，累计数保持不变。拒绝的请求不占名额，已用任务 ID 本轮不可重用。宿主通过 `await using` 等待未领取的子任务退出。
- `Fanout` 在同一超步独立处理同一任务，按名单顺序归集结果。Fanout 和 GroupChat 允许同一角色出现多次，按名单位置从 1 编号。图代理在同一名单中只能出现一次。`GroupChat` 允许 1 到 6 轮，总发言次数最多 64 次。参与者按轮次依次发言，每次读取前面已提交的消息。
- `Handoff` 把任务交给指定的另一位执行者，关闭本轮原管理者的派发权限。宿主应以 `Transfer` 为最终结果并停止当前管理者的推理。
- 重放需要宿主保留相同的工具调用 ID 和参数。相同 ID 对应不同参数时拒绝调用。模型会话和未落盘的推理由宿主管理。

## 脚本重新加载

已加载到内存中的 CSX 脚本实例保持其首次编译时解析的 `#load` 共享依赖（`Shared`）。当用户或宿主触发**显式重新加载（Reload）**时，即使入口 `.csx` 文件本身的字节与时间戳没有任何变化，装载器也会强制重新读取并编译入口脚本及其完整的 `#load` 依赖闭包，确保后续运行立即使用更新后的 `Shared` 逻辑。

## 构建与验证边界

框架遵循统一的[包交付流程](package-workflow.md)：`Debug` 构建保留本机物理源码路径与独立 PDB 以支持源码级调试；`Release` 构建使用虚拟根路径映射并将符号嵌入程序集内部。

内核与脚本层契约测试随仓维护在 `Tests/Heron.Pregel.Tests` 与 `Tests/Heron.Pregel.Avalonia.Tests` 中，全部使用确定性的隔离内存/临时目录夹具并通过 `[Anchor]` 绑定本仓文档事实；`TestAnchorTests` 作为文档对齐门禁长期保留，拦截任何无锚点或锚点失效的测试用例。
