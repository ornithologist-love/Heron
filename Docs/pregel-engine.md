---
type: architecture
covers: [Source/Pregel/Core/**]
---

# Pregel 图执行引擎

[PregelEngine](../Source/Pregel/Core/PregelEngine.cs) 根据编译图和最近一次已提交的检查点推进运行。节点产生写入，屏障统一提交，下一超步才能看到结果。脚本写法见[编写范式](pregel-authoring.md)，任务、执行租约和用户审核归[自动化宿主](pregel.md)。

## 核心设计规则

1. **编译图保持只读。** `Compile()` 校验 ID、边、触发器和类型，冻结展开模板。运行拓扑由编译图和本次运行已提交的展开计划生成。`Send` 只产生一次 `PUSH` 调用。
2. **同一超步读取同一检查点。** 节点的局部写入对其他调用不可见。通道按 `(Invocation.Path, WriteIndex)` 的稳定顺序执行 `Apply(current, orderedWrites)`。归约后若已有值的编码字节未变，通道不升版本，也不进入 `UpdatedChannels`。
3. **调用和尝试分别标识。** `LogicalInvocationId` 由调用路径、节点、超步及触发或发送索引确定，跨重试与恢复稳定。每次物理尝试使用自己的 `AttemptId`。
4. **先保存调用结果，再提交屏障。** `PutOutcomeAsync` 保存结果。必需调用成功、跳过或允许失败继续后，`CommitBarrierAsync` 才按基准检查点 ID 提交。基准过期报 `checkpoint_conflict`，已存结果保留。单个节点失败也不抹去同批成功结果。
5. **区分节点结果和存储故障。** 节点失败、中断、取消分别记录为 `Failed`、`Interrupted`、`Cancelled`。存储 I/O 异常直接中止推进。`PregelException` 提供错误码，运行和节点标识从对应检查点与事件读取。
6. **恢复先校验图指纹。** `ResumeAsync` 和 `ResumeWithValueAsync` 拒绝与检查点不匹配的图。`MaxSupersteps` 限制超步数，`MaxMutationInstances` 限制展开数量。

## 实现现状

公开 DSL 用 `ChannelRef<TState, TUpdate>`、`NodeRef<TInput>` 和 `ICheckpointCodec<T>` 约束类型，内核通过 `IChannelRuntime`、`INodeRuntime` 调度。图变量写入 `__var:{name}` 通道，只有声明进入指纹。启动前拒绝缺失的必填变量和未声明的变量，分别报 `missing_graph_variable` 和 `unknown_graph_variable`，不创建运行记录。

[Planner](../Source/Pregel/Core/Planner.cs) 对版本超过节点已见版本的通道生成 `PULL`，对上轮提交的 `Send` 生成 `PUSH`。恢复时复用已有结果。同一检查点和输入生成相同的下一步调度计划，节点未提交的外部副作用仍由业务处理。

### 文件检查点

[FilePregelCheckpointStore](../Source/Pregel/Core/FilePregelCheckpointStore.cs) 为每次运行创建 `<root>/run-<运行 ID 的 SHA-256>/`。恢复时以该目录的 `manifest.json` 指向的检查点为准。

| 写入顺序 | 恢复依据 |
| --- | --- |
| `outcomes/<基准检查点哈希>/<逻辑调用哈希>.json` | 保存各调用结果，屏障尚未提交时可复用 |
| `checkpoints/<超步号>-<检查点哈希>.json` | 写入下一份快照。清单尚未切换时，独立快照不视为已提交 |
| `manifest.json` | 原子切换当前检查点并记录已消费的结果。随后清理旧结果，清理中断不撤销提交 |

读取历史从当前清单沿 `ParentCheckpointId` 回溯。不能用目录中最大的超步号或最新时间戳选择恢复点。

### 条件与运行状态

阶段条件在入口求值并写入检查点。`When` 读取节点输入，`ReturnIf` 在成功后读取输出并提交 `End`。中断和跳过优先。条件中写通道或发控制命令会使调用失败。重试耗尽且启用 `ContinueOnError` 时，正文错误记入 `Checkpoint.ContinuedErrors`，收尾错误记入 `Finalization.Errors`。收尾继续执行仍保留失败结果。

`Running` 表示正在推进。`Interrupted` 是可恢复的暂停，可由节点或运行选项触发。终态为 `Completed`、`Failed`、`Cancelled`。暂停时不执行 [Finally](pregel-authoring.md#阶段stage子图复用与-finally-收尾)。

## Mutation：预编译规则与运行拓扑

`ForEach`、`Map` 和 `Graph` 编译为 `CompiledPregelGraph.Mutations`。规则记录 ID、并行模式、入口、汇合点、编解码器与子图模板。父图指纹包含规则、格式版本和子图指纹。CSX 的临时程序集随机后缀不参与持久化类型身份，泛型参数和默认 JSON 编码器同样处理。

1. 入口从已提交状态选取集合，将带 `Key` 的 `Mutate` 命令写入调用结果。
2. 屏障校验条目数量和键唯一性后，将计划提交到 `Checkpoint.Mutations`，递增 `RunGraphRevision` 并发布 `mutation.committed`。只有修订变化才重建实例节点与控制边。
3. 恢复时复用已提交计划，不重新执行选择器。格式或模板指纹不兼容时分别报 `mutation_format_mismatch`、`mutation_template_mismatch`。

`Target` 为空时本地子图复用当前存储，使用确定的 `ChildRunId`。非空目标交给 `IPregelMutationRunner`，缺失时报 `mutation_runner_missing`。本机执行、机器池派发和目标校验见 [AutomationTenants](automation-tenants.md)。

## 运行时子图

节点调用 `PregelNodeContext.RunChildAsync` 时，父运行 ID、逻辑调用 ID 和调用键共同确定本地子运行 ID。每次物理尝试中同一调用键只能使用一次。子运行复用当前引擎与检查点存储，独立推进超步和并发配额，父节点等待子图时不占用子图的执行名额。

首次调用用强类型计划和框架构图函数生成独立编译图。计划作为初始通道值参与指纹并写入首个子检查点。恢复时直接读取已保存计划，由同一构图函数重建拓扑并核对指纹，已完成的子运行直接读取输出。构图函数应只依据计划决定拓扑，执行器语义变化时应更新图版本。此入口仅用于本地运行至完成的子图，不转发人工中断或远程派发。

## 手动继续与从节点重新运行

[派生运行](../Source/Pregel/Core/PregelEngine.Reexecution.cs) 使用新的运行 ID，原运行的检查点、日志和产物保持只读。`PreviewReexecutionAsync` 和 `CreateReexecutionAsync` 共用校验，前者只返回恢复基线和可复用节点，不创建运行。根运行与收尾都须结束，待审核时使用原审核入口。

| 操作 | 恢复点 |
| --- | --- |
| `Continue` | 只接受失败或取消的运行，从最后一个正文检查点继续 |
| `FromNode` | 按展开实例 ID 路径和节点 ID，回到本次实际调度该节点之前的屏障。节点未调度报 `reexecution_node_unavailable`，执行过多轮报 `reexecution_node_ambiguous` |

恢复点之前的状态与同一超步内其他成功或跳过的结果作为种子写入新检查点，复用节点发布 `node.reused`。选中节点和后续超步重新执行。本地子图按子运行历史递归恢复，远端子图缺少本地检查点时只能整体重跑，定位内部节点报 `reexecution_subgraph_unsupported`。

宿主确认原进程退出后调用 `CloseStoppedRunAsync`。已有终态和暂停状态保持不变，仍在运行的记录按失败关闭，旧收尾不跨进程补跑。派生运行有自己的收尾。

## 手动跳过节点与 Stage

`PregelRunOptions.ManualSkip` 接受本次根图的节点或 Stage ID 及非空原因。未知节点、内部屏障控制节点和未知 Stage 在启动前报 `invalid_manual_skip`。被跳过的成员不调用业务方法，记录 `Skipped` 并沿出边传递上游值，阶段入口仍推进。

选择本身不进入图指纹或检查点。`Graph`、`ForEach`、`Map` 和 `RunChildAsync` 的本地子运行都清空 `ManualSkip`，同名子节点照常执行。
