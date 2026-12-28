---
type: architecture
covers: [Source/Pregel/Core/**]
---

# Pregel 图执行引擎

> 本篇阐述 `Heron.Pregel` 图执行内核的架构设计、执行语义与恢复不变量。如何定义图与编写节点请先读 [Pregel 编写范式](pregel-authoring.md)。

## 概述与职责边界

`Heron.Pregel` 是可独立构造、执行、测试与崩溃恢复的纯 C# 图计算内核，负责驱动一张编译图（`CompiledPregelGraph`）的单次运行（`Run`）：在每个超步（Superstep）中，内核根据图定义与最新已提交检查点（`Checkpoint`）计算待执行的节点调用（`Invocation`），并发或串行执行节点，先持久化待提交写入（`Pending Writes`），再在同步屏障（`Barrier`）处原子合并状态并推进至下一超步，直至整张图完成、失败、中断或取消。

- **内核范围**：只管理 `Graph`、`Stage`、`Node`、`Edge`、`Channel`、`Reducer`、`Invocation`、`Attempt`、`Superstep`、`Barrier`、`Trigger`、`Send`、`Mutation`（动态子图展开）、`Retry`、`Interrupt`、`Resume`、`Cancellation` 与 `Checkpoint`。
- **单向外部适配**：子进程执行与文件归档由同程序集内的 `Heron.Pregel.Tooling` 适配层单向调用内核完成；业务配置文件、凭据、远程通信与桌面 UI 均由外层宿主负责，不反向渗入内核。

## 为什么采用 Pregel 模型

长周期工程自动化任务普遍包含条件分支、集合并发、局部重试、动态子图展开与人工审核关卡。传统脚本将执行状态隐式留在调用栈与内存变量中，一旦进程重启或局部失败就只能从头重跑。

Pregel 模型通过**显式通道（Channel）+ 同步屏障（Superstep Barrier）**将状态演进与宿主进程生命周期彻底解耦：
1. **编译期强类型契约**：C# 强类型接口在构图与编译阶段直接拦截通道类型不匹配与悬空边引用。
2. **确定的并发提交边界**：同一超步内的并行节点互不干扰，所有写入在屏障处按确定性顺序统一归约。
3. **跨进程断点续跑与派生重跑**：每个屏障提交完整的状态快照与调用历史，进程退出或单步失败后可精确从检查点恢复或派生新运行。

## 核心设计规则

1. **编译定义不可变**：
   - 图在 `Compile()` 时完成全部静态校验（节点/通道/阶段 ID 唯一、边与触发器引用存在、输入输出类型相容）并冻结 `Mutations` 展开模板。
   - 运行期拓扑由不可变的编译定义加上当前运行已提交的展开计划（`ExpansionPlan`）纯函数投影得出，绝不就地修改共享的编译图对象。
2. **Channel 契约驱动与确定性归约**：
   - 每个通道自行定义 `Apply(current, orderedWrites) -> next`，内核不假设业务含义。
   - **稳定归约顺序**：为保证崩溃重放与并发执行结果完全一致，屏障在合并写入前严格按 **`(Invocation.Path, WriteIndex)`** 排序，不受并行节点实际完成的先后次序影响。
   - **同值不升版本不变量**：新运行启动时预置各通道初值；在屏障处应用写入后，**若某通道已存在状态值且归约后的持久化编码字节与写入前完全相同，则该通道版本号保持不变，且不记入 `UpdatedChannels`（不误触发下游 Pull 节点）**。对于 `Ephemeral` 通道，其“是否可用（`IsAvailable`）”标记包含在编码字节内，被消费重置后再写入相同载荷仍会产生新的可用信号；从缺键检查点恢复并首次写入初值时，正常建立通道状态并递增版本。触发器（Trigger）严格依据通道版本号演进，不读取系统墙钟。
3. **Superstep 同步屏障语义**：
   - 同一超步内的所有 `Invocation` 读取同一份已提交检查点，仅产生局部 `Pending Writes`，在屏障提交前对其他节点和下一超步完全不可见。
   - 仅当本超步所有必需 `Invocation` 均已持久化 `Succeeded`、`Skipped` 或允许继续的 `Failed`（`ContinueOnError`）结果后，内核才推进屏障提交。配置了 `ContinueOnError` 的失败节点只触发后续控制边，不提交该次失败调用产生的半成品通道写入或流程命令。
4. **确定性逻辑身份与 CAS 屏障提交**：
   - `LogicalInvocationId` 由调用路径、节点 ID、超步号及触发/发送索引哈希确定（非随机 GUID），跨重试与崩溃恢复保持不变；`AttemptId` 则标识单次物理尝试。
   - 节点的成功结果必须先经幂等的 `PutOutcome` 落盘，随后 `CommitBarrierAsync` 以基准检查点 ID 执行 CAS（Compare-And-Swap）原子提交；若基准检查点已过期，存储层立即拒绝提交并抛出 `checkpoint_conflict`，同时完整保留已记录的 `Pending Outcomes` 供恢复诊断，绝不产生半提交状态。
5. **结构化 Outcome 与基础设施故障隔离**：
   - 节点业务代码抛出的异常在 `Invocation` 边界被捕获并封装为 `Failed` / `Interrupted` / `Cancelled` 结构化结果落盘；而检查点存储自身的 I/O 失败则直接作为基础设施异常中止内核推进，不伪造业务失败记录。
6. **中断与恢复（Interrupt / Resume）拓扑指纹保护**：
   - 遇到人工审核中断时，内核在确定位置暂停并保留检查点与未消费的待决写入。
   - 调用 `ResumeAsync` 或 `ResumeWithValueAsync` 恢复运行时，内核在入口处强制校验当前图与检查点的 `GraphFingerprint`；若拓扑指纹发生漂移，立即抛出 `graph_fingerprint_mismatch` 拒绝恢复，且存储中的原中断检查点状态、超步号与待审核项保持原封不动。
7. **四态终态模型与递归上限**：
   - 运行终态严格只有四种：`Completed`、`Failed`、`Interrupted`、`Cancelled`（`Finally` 收尾不是第五种终态）。
   - 内核强制执行 `MaxSupersteps` 与展开实例上限保护，防止死循环耗尽资源。
8. **带完整上下文的结构化异常**：
   - 所有内核异常均携带明确错误码与当时可用的 `RunId`、`CheckpointId`、`Superstep`、`NodeId`、`LogicalInvocationId`、`AttemptId` 上下文。

## 实现现状

- **强类型 API 与内部类型擦除**：公开 DSL 使用强类型引用（`ChannelRef<TState, TUpdate>`、`NodeRef<TInput>`、`ICheckpointCodec<T>`），内部通过非公开的 `IChannelRuntime` / `INodeRuntime` 统一调度。
- **双轨调度计算（Planner）**：纯函数 Planner 根据“通道当前版本 > 节点已见版本”生成 `PULL` 调用，根据上一轮提交的 `Send` 数据包生成 `PUSH` 调用；已在当前超步拥有成功持久化 Outcome 的 `LogicalInvocationId` 自动进入重放跳过集合，崩溃恢复时不重复执行。
- **Append-only 文件检查点协议**：`FilePregelCheckpointStore` 采用 `runs/{run-id}/{run.json, checkpoints/, pending/, commits/}` 目录结构，以 `commits/` 下的提交清单（Manifest）作为屏障提交成功的唯一权威事实，读取历史时严格沿父检查点链回溯，自动忽略崩溃残留的孤立文件。
- **图变量启动前严格预检**：通过 `__var:{name}` 专用通道持久化每次运行的输入变量（图指纹只含变量声明，不含运行期变量值）。在调用 `StartAsync` 创建运行前，内核严格校验所供给的变量表：缺失无默认值的必填变量时抛出 `missing_graph_variable`，传入未声明的额外变量时抛出 `unknown_graph_variable`，且在校验失败时绝不向存储层写入任何脏 Run 记录。
- **顺序阶段（Stage）与节点条件（`When` / `ReturnIf`）**：
  - `Stage` 在入口节点评估阶段条件并写入检查点；若阶段条件为假，阶段内所有成员节点均记录带原因的 `Skipped` 结果并沿原出边推进。
  - 节点的 `When` 在运行前只读评估输入，为假则记 `Skipped`；`ReturnIf` 在节点成功执行后只读评估输出，为真则将该节点的写入与 `End` 提前结束命令一同提交至屏障（中断与跳过优先于 `ReturnIf`）。条件求值期间若违规写入通道或发出控制命令，该次调用直接判为失败。
- **失败继续（`ContinueOnError`）**：普通节点与 `Finally` 节点均可启用。耗尽重试策略后，错误信息记入 `Checkpoint.ContinuedErrors`（正文阶段）或 `Finalization.Errors`（收尾阶段）并继续推进后续节点；若 `Finally` 中存在任何失败，收尾结束后整次运行仍归结为 `Failed`。

## Mutation：预编译规则与运行拓扑

图的动态集合展开（`ForEach`、`Map`）与子图调用（`Graph`）统一编译为 `CompiledPregelGraph.Mutations` 规则：

- **编译期模板绑定**：每条规则记录规则 ID、串行/并行模式、展开入口、汇合节点、输入输出编码器及已编译子图模板；父图指纹同时涵盖规则结构、子图指纹与规则格式版本。
- **展开计划原子提交与恢复校验**：
  - 展开入口节点从上游已提交状态读取集合，生成带稳定业务 `Key` 的 `Mutate` 命令并暂存于 `Pending Outcome`。
  - 同步屏障校验实例数量与 `Key` 唯一性后，将展开计划原子提交至 `Checkpoint.Mutations` 并递增 `RunGraphRevision`，随后才对外发布 `mutation.committed` 事件。
  - **崩溃恢复与版本门控**：恢复运行时直接从检查点已提交的展开计划还原实例拓扑，绝不重新执行集合选择逻辑；若持久化展开计划的格式版本或子图模板指纹与当前编译图不兼容，恢复入口立即拒绝并分别抛出 `mutation_format_mismatch` 或 `mutation_template_mismatch`。
- **按 `RunGraphRevision` 缓存拓扑投影**：
  - `PregelMutationGraph` 将已提交的展开计划投影为父运行内的实例节点与串行/并行控制边。
  - 引擎在进入超步循环时从检查点还原一次投影，此后**仅在新增展开计划推进了 `RunGraphRevision` 时才重新构建拓扑投影**，普通节点的结果提交与汇合均直接复用当前投影。
- **本地与跨机目标路由（`Target`）**：
  - `Target` 为空时由当前引擎直接作为本地子运行执行，共用同一 `CheckpointStore` 与确定性的 `ChildRunId`。
  - `Target` 非空时交由 `IPregelMutationRunner` 路由（未配置执行器时报 `mutation_runner_missing`）。本地宿主命中本机机器名时仍走本地 `RunMutationAsync`，其余交由远程执行器派发；Worker 端若收到不匹配当前机器或未绑定机器池的目标，以 `subgraph_target_mismatch` 拒绝。
- **Roslyn CSX 临时程序集名擦除**：CSX 脚本每次编译会产生带随机后缀的临时程序集名；内核在提取类型身份、方法签名与默认 JSON 编码器标识时自动剥离该随机后缀（含泛型参数内部），保证同一份 CSX 源码重载后图指纹稳定不变。

## 运行时子图

节点调用 `PregelNodeContext.RunChildAsync` 时，父运行 ID、逻辑调用 ID 和调用键共同确定本地子运行 ID。每次物理尝试中同一调用键只能使用一次。子运行复用当前引擎与检查点存储，独立推进超步和并发配额，父节点等待子图时不占用子图的执行名额。

首次调用用强类型计划和框架构图函数生成独立编译图。计划作为初始通道值参与指纹并写入首个子检查点。恢复时直接读取已保存计划，由同一构图函数重建拓扑并核对指纹，已完成的子运行直接读取输出。构图函数应只依据计划决定拓扑，执行器语义变化时应更新图版本。此入口仅用于本地运行至完成的子图，不转发人工中断或远程派发。

## 手动继续与从节点重新运行

`PregelEngine.CreateReexecutionAsync` 支持从终态运行的已提交检查点**派生（Derive）**一次全新的运行，原运行的终态、日志与产物保持只读不变：

- **两种派生模式与只读预检**：
  - `Continue`（从失败处继续）：仅接受 `Failed` 或 `Cancelled` 的运行，从最后一个正文检查点恢复。
  - `FromNode`（从指定节点重新运行）：接受本次运行实际调度过的节点地址（逐层 mutation 实例 ID + 节点 ID），回退到调度该节点之前的屏障检查点。
  - `PreviewReexecutionAsync` 使用与创建完全一致的校验逻辑返回恢复基线、可继承节点与同批复用节点，**纯只读、绝不向存储层创建任何临时或派生 Run 记录**；任何会被 `CreateReexecutionAsync` 拒绝的请求，在预检阶段同样被拒绝。
- **多轮循环节点歧义拦截**：若图中存在循环导致同一节点地址在单次运行中执行了多个轮次（多条历史记录），在不带轮次消歧的节点地址上调用 `PreviewReexecutionAsync` 或 `CreateReexecutionAsync` 时，内核一律拒绝并抛出 **`reexecution_node_ambiguous`**，且不产生任何派生 Run。
- **屏障级复用与子图递归恢复**：
  - 恢复边界为同步屏障：恢复点之前的已提交状态与同超步内其他已成功/已跳过节点的 Outcome 作为种子随派生运行的初始检查点一同落盘（仅对这批继承与种子节点发布 `node.reused` 事件），选中节点及其后的超步重新执行。
  - 本地持久化子图按 `CheckpointStore` 中的子运行历史逐层递归恢复；缺少本地子检查点的远端子图（非空 `Target`）不支持直接定位其内部节点，请求时返回 `reexecution_subgraph_unsupported`。
- **Finally 收尾的确定性边界**：
  - `Finally` 是正文超步循环结束后固定执行一次的收尾阶段（若正文因人工审核 `Interrupt` 暂停则不执行 `Finally`）。
  - 进程崩溃退出的遗留运行由重启后的宿主调用 `CloseStoppedRunAsync` 直接落为 `Failed`，不跨进程补跑旧运行未完成的 `Finally`；当用户随后发起 `Continue` 派生新运行时，新运行拥有自己完整的 `Finally` 阶段。因此业务 `Finally` 逻辑必须具备幂等性，能够安全处理已释放或不存在的资源。

## 手动跳过节点与 Stage

当用户希望在单次运行中临时跳过部分步骤时，宿主通过 `PregelRunOptions.ManualSkip` 传入要跳过的**根图**节点 ID 或 Stage ID 集合：

- **执行语义**：被点名的节点不执行业务委托，直接生成带原因的 `Skipped` 结果并沿出边传递上游已提交值；被点名的 Stage 等同于其阶段条件为假，跳过阶段内全部成员节点（阶段入口仍正常评估推进）。并行分支的内部屏障汇合控制节点不允许被手动点名跳过，未知节点、未知 Stage 或内部控制节点在启动前即以 `invalid_manual_skip` 拒绝。
- **作用域严格限制在根图**：`ManualSkip` 仅属于单次运行选项，不计入图指纹、也不写入检查点；**本地 Mutation 子运行（如 `.Graph(...)`、`ForEach`、`Map` 展开的子图）绝不继承根图的 `ManualSkip` 选择**——即使子图内部恰好存在与根图被跳过节点同名的局部节点 ID，子图内的节点依然正常执行。

## 核心不变量清单

1. **纯粹性**：内核只负责通用图状态机推进，不包含任何业务域模型或 UI 状态。
2. **拓扑只读**：`Send` 命令仅产生单次 `PUSH` 调用，不改变图拓扑结构。
3. **屏障隔离**：当前超步尚未通过 `CommitBarrierAsync` 提交的写入，对同超步其他节点及下一超步完全不可见。
4. **局部故障保留**：单个节点执行失败不会抹除同超步内其他已成功节点的持久化 `Pending Writes`。
5. **精确恢复**：从任意检查点恢复或重放时，已提交的计算不重复执行，且相同图、相同检查点与输入必然产生完全一致的下一步调度计划。
