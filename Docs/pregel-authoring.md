---
type: guide
covers: [Source/Pregel/Core/Tooling/**, Source/Pregel/Core/PregelEngine.Finally.cs, Source/Pregel/Core/Dsl/**, Source/Pregel/Core/PregelGraph.cs, Source/Pregel/Automation/Scripting/PregelScript.cs]
---

# Pregel 编写范式

在 `Pregel.Define` 和可信 CSX 顶层代码中声明数据、步骤和资源。进程、业务文件和网络操作放到节点内。`Stage`、取消和 `Finally` 都不会自动回滚外部操作，节点应能安全重试。

## 节点串联与条件控制

有输入图用 `Pregel.Define<TInput>(id)`，无输入图用 `Pregel.Define(id)`。`.Then(Node)` 串联具名方法。节点接收 `(current, context, token)`，返回 `void` 或 `Task` 时保留 `current`，返回 `T` 或 `Task<T>` 时传递新值。跨节点状态须可序列化。

| 写法 | 行为与限制 |
| --- | --- |
| `.When(predicate)` | 执行前只读检查输入。条件为假时记 `Skipped`，传递原值 |
| `.Retry(policy)` 与 `.ContinueOnError()` | 局部重试耗尽后，启用失败继续的节点记录错误并传递原值。改变流类型的节点不能使用 `When` 或 `ContinueOnError`，否则下游缺少目标类型的值 |
| `.ReturnIf(predicate)` | 成功后只读检查输出，命中时在屏障提交并结束正文，随后执行收尾。提前返回值须与图的最终输出类型一致。人工中断先暂停，恢复后再判断 |

## 编译与运行

`.Compile()` 返回不可变的 `PregelGraph<TInput,TOutput>`。直接执行用 `graph.RunAsync(input, options, token)`，结束后用 `graph.Read(result)` 读取输出。需要控制暂停时用 `graph.Prepare(input, options)` 创建句柄。CSX 顶层将编译图或自动化模板返回宿主。

`PregelRunOptions` 可注入 `Engine` 和 `Observer`，跨进程恢复须配置[持久化检查点](pregel-engine.md#文件检查点)。同一运行句柄只能串行执行。`RunUntilAsync` 在目标节点前暂停，随后对同一句柄调用 `RunAsync` 继续。节点用 `context.Interrupt` 请求决策，恢复时重新核对外部状态。终态再次运行返回已有结果。更换输入要创建新运行。

## 资源互斥 `[MutexRule]`

资源约束属于图，与模板身份无关。在图类、属性或构图方法上标注规则后，构图时须显式调用 `.MutexRules(typeof(图类), nameof(图属性))` 读取。

- 键可用常量或初始输入路径，如 `{Resource.Name}`。显式变量图也可用 `{workspace}`。路径必须解析为非空标量，不能依赖界面、任务对象或节点的中间输出。
- `MaxConcurrency` 是同一键跨图共享的容量，最小为 1，默认独占。同一标注内的键共用上限。同键声明与运行或排队中的上限冲突时报 `mutex_limit_conflict`。`MaxDegreeOfParallelism` 单独限制图内节点并发。
- 默认通过本机应用数据目录的 `Pregel/resource-locks` 跨进程协调。将 `ResourceLockDirectory` 设为 `null` 则仅在进程内协调。执行前一次性申请全部资源，等待时发出 `run.waiting`，可取消。`ResourceQueueTimeout` 只限制申请阶段，超时报 `mutex_queue_timeout`。
- 用 `ResourceCoordinator` 或 `PregelResourceScope.Enter` 指定协调器。子图可借用父图已持有的同容量资源，最后一个借用者退出后释放。父图应声明全程所需资源，避免持有部分名额再等待其他资源。
- 恢复时按检查点中的初始键和上限重新申请。规则与上限进入图指纹，变更后不能沿用旧图的中断检查点。

## 阶段（Stage）、子图复用与 Finally 收尾

`Stage(id, title, body, when)` 对连续步骤分组。带条件的阶段要求首尾类型相同，内部可转换类型。复用当前图生命周期时，用 C# 辅助方法拼装阶段。需要独立运行、收尾、资源申请或跨机执行时，用 `.Graph(id, childGraph, target?)`。`target: state => state.Machine` 可动态选择目标。`.SkipIf` 紧跟 `.Graph`，按子图结果标记跳过。

### Finally 收尾

`Finally(cleanup)` 在正文完成、失败或取消后执行一次，人工中断时等恢复后执行。`PregelOutcome` 提供原始输入 `Input`、正文终态 `Status`、错误 `Error` 和是否有最终结果 `HasValue`。

收尾成功时沿用正文状态，失败、超时或停止时通常记为 `Failed`。正文已取消且 `FinalizationCancellationToken` 停止收尾时，若无其他收尾错误，结果仍是 `Cancelled`。详见[终态判定](../Source/Pregel/Core/PregelEngine.Finally.cs)。

收尾默认预算两分钟，超时或被停止后最多再等五秒。独立清理步骤可用 `ContinueOnError` 记录错误并继续。进程崩溃后不会补跑旧运行的收尾。派生运行拥有自己的收尾，需要处理资源尚未创建、已经释放或旧句柄失效的情况。

## 并行与按集合展开

| 结构 | 汇合后向下游传递的值 |
| --- | --- |
| `Parallel(a => ..., b => ...)` | 固定分支从同一值并发执行，汇合后保留分叉前的值 |
| `ForEach` | 每项执行一条分支，汇合后保留父状态 |
| `Map` | 返回 `PregelMapResult<TState,TItemOutput>`，`State` 保留父状态，`Items` 按选择顺序排列，空集合也保留 `State` |

`ForEach` 和 `Map` 默认串行，`mode: PregelMutationMode.Parallel` 开启并行。`items` 应只读取内存中的输入，复杂分组放在上游节点。每项的 `key` 须稳定且唯一。只有[展开计划已提交](pregel-engine.md#mutation预编译规则与运行拓扑)后，恢复才可直接复用该计划。

分支开头的 `.When(...)` 跳过整项，`Map` 不收集该项。紧跟 `.Then(...)` 的条件只跳过一个节点。直接传编译好的子图时还可按项指定 `target` 和 `skipIf`。后者按执行结果标记跳过，`Map` 仍可收集返回值。

## 事件、日志与进度

- `context.Log(text)` 发节点日志，`context.Output(text, source)` 发输出块，`context.Notify(kind, message, data)` 发结构化通知；Engine 补 run/node/invocation/attempt/时间/序号。一次 Start/Resume 有独立 `ExecutionId`，`Sequence` 在其内递增，恢复不重放旧输出。事件只是观察信息，不进 checkpoint，不参与调度或恢复。
- 同一执行段串行通知 `IPregelRunObserver`，多个运行可以并发通知同一实例。共享观察者要同步状态，界面更新切到 UI 线程。回调异常写入诊断日志，不改变节点结果。需要文件记录时显式提供 `FilePregelRunObserver(root)`。
- `context.ReportProgress` 接收 0 到 1 的进度，未知时传 `null`。进度不进入检查点，完成与否看运行结果。`PregelProgressForwarder` 转发当前内部操作的进度，整图权重由调用方计算。高频更新可节流，保留首次与末次通知，避免用 `long.MinValue` 参与时间差运算。

## 进程与文件来源（Tooling）

- `ProcessExecution.RunAsync`：等退出、并行读两路输出、取消时终止自己启动的进程；退出码由节点解释，`RunCheckedAsync` 非零即失败；只消费流时 `captureOutput: false`。`RunScriptAsync(path, workingDirectory, context, token)` 统一处理批处理的 cmd 路径引用、实时输出、取消收尾，不依赖业务 `GraphInput`。
- `ProcessExecution.Start` 用于用户拥有的长驻进程：不留无人读取的重定向管道，取消不强杀；返回的 `StartedProcess` 含 PID 与启动时间，`Open()` 验证身份，**PID 本身不能作为安全重连依据**；句柄由调用者释放。等待用户进程退出用 `WaitForExitAsync(process, context, token)`（取消等待不杀进程）。
- `FileOutputReader.ReadAsync/ForwardAsync` 读追加文本，处理可检测的替换/截断；读到的是文本块，不保证每块一行，解析完整行要处理跨块。忽略运行前内容：先 `Capture(path)`，启动生产者后把 cursor 传给读取器。轮询间完全消失的内容无法恢复。跟读**必须在节点退出前停止并等待结束**，不能让后台任务在所属 attempt 结束后继续发布输出。
- 实时输出需要实现带输出回调的执行接口，只有返回值的执行器在结束时才提供结果。

## 产物归档

归档是 Tooling 内置节点（[ArtifactNodes](../Source/Pregel/Core/Tooling/Artifacts/ArtifactNodes.cs)）：业务准备 `ArtifactArchiveRequest`，图显式 `.Then(ArtifactNodes.Archive)`；Kernel 不引入隐式附件机制，Core 不认识产物类别（类别仅供展示）。归档复制文件并记录原路径、字节数、SHA-256，产出 `manifest.json`；缺必需文件直接失败，同位置重入时校验而不覆盖不同版本；先写暂存目录，全部成功后整体提交。

手动派生运行时，归档目标改为新运行工作目录下的独立节点目录，避免冻结输入中的旧归档路径覆盖原制品；始终使用节点返回的实际 manifest/文件路径，不自行拼接原请求目录。`context.Reexecution` 可读取派生来源；外部工作文件和远端副作用仍由业务遵守幂等契约，详见 [内核派生运行契约](pregel-engine.md#手动继续与从节点重新运行)。

独立 CLI 的完整脚本示例见 [Agent 编写指南](../Skills/heron-pregel/references/authoring.md)，命令行操作与生命周期管理见 [操作指南](../Skills/heron-pregel/references/operations.md)。
