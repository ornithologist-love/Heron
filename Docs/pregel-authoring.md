---
type: guide
covers: [Source/Pregel/Core/Dsl/**, Source/Pregel/Core/PregelGraph.cs, Source/Pregel/Automation/Scripting/PregelScript.cs]
---

# Pregel 编写范式

编写 Pregel 自动化图的核心原则是**将数据契约、构图声明与节点副作用彻底分离**：
- **构图阶段纯声明**：定义图结构（`Pregel.Define`）与装载可信 CSX 脚本顶层代码时，只声明数据流向、阶段与资源规则，**严禁在构图阶段启动进程、读写业务文件或发起网络请求**。
- **节点操作可重入**：外部副作用全部放在节点方法内执行；由于阶段（`Stage`）不是数据库事务，且取消或 `Finally` 不会自动回滚已落地的文件或远端请求，节点内的外部操作应保持幂等或支持重试覆盖。

## 节点串联与条件控制

使用 `Pregel.Define<TInput>(id)` 定义有输入图（无输入图使用 `Pregel.Define(id)`），通过 `.Then(Node)` 串联具名节点方法：

- **统一的节点方法签名**：
  - 节点方法统一接收 `(current, context, token)`，支持同步或异步返回。
  - 返回 `void` 或 `Task` 时，节点执行完毕后继续向下游传递原 `current` 值；返回 `T` 或 `Task<T>` 时，下游节点接收该新结果。需要跨节点传递的状态统一放入可序列化的流转值中。
- **前置跳过条件（`When`）与失败继续（`ContinueOnError`）**：
  - `.When(predicate)` 只读评估上游传入的当前值；若返回 `false`，该节点直接记为带原因的 `Skipped`，下游继续使用此前已提交的值。
  - `.Retry(policy)` 为当前节点配置局部重试策略；`.ContinueOnError()` 允许节点在重试耗尽后记录错误并沿用上游已提交值继续推进。
  - **类型保持约束**：改变数据流类型的转换节点（`A → B`）若被跳过或失败，下游将缺少合法的 `B` 类型实例，因此转换节点使用 `When` 或 `ContinueOnError` 会在编译构图期直接报错。
- **后置提前结束条件（`ReturnIf`）**：
  - `.ReturnIf(predicate)` 在节点成功执行后只读检查其输出值；若命中，引擎在当前屏障提交该输出并立即正常结束正文流程（跳过后续未执行的正文节点，直接进入 `Finally`）。
  - 若节点内部发起了人工审核中断（`Interrupt`），则优先暂停等待审核，恢复后才评估 `ReturnIf`。每个声明了 `ReturnIf` 的提前结束点都必须能产出与图最终输出类型一致的结果，否则编译期报错。

## 编译与运行

调用 `.Compile()` 生成不可变的 `PregelGraph<TInput, TOutput>`：
- 宿主可通过 `graph.Prepare(input, options)` 创建待运行句柄，或调用 `graph.RunAsync(input, options, token)` 直接执行，并在完成后通过 `graph.Read(result)` 读取强类型输出。
- `PregelRunOptions` 统一注入 `Engine` 与 `Observer`（默认使用内存检查点引擎，需要跨进程断点续跑时由宿主注入持久化文件引擎）。在 CSX 脚本中，顶层代码直接返回编译好的图或自动化模板交由宿主托管执行。

## 阶段（Stage）、子图复用与 Finally 收尾

- **顺序阶段（`Stage`）**：
  - `Stage(id, title, body, when)` 将一组连续步骤归入同一逻辑阶段。阶段内部允许历经中间类型转换（如 `A → B → A`），但带 `when` 跳过条件的阶段必须保证入口与出口类型相同，以便整段跳过时下游仍能拿到合法的入口值。
- **静态方法复用 vs 独立子图边界（`.Graph`）**：
  - 若只需复用几步通用逻辑且共享当前图的生命周期，直接编写普通 C# 辅助方法拼装 `Stage` 即可。
  - 若需要独立的运行实例边界（如独立声明 `Finally`、独立申请 `Mutex` 资源锁，或派发到远端机器执行），使用 `.Graph(id, childGraph, target?)` 调用已编译的子图。调用处可通过 `target: state => state.Machine` 动态指定目标机器，或紧跟 `SkipIf` 根据子图返回结果标记跳过状态（详见[引擎 Mutation 设计](pregel-engine.md#mutation预编译规则与运行拓扑)）。
- **收尾阶段（`Finally`）**：
  - `Finally(cleanup)` 在正文完成、失败或取消后固定执行一次，接收包含原始输入 `Input`、正文终态 `Status`、错误 `Error` 及是否有最终结果 `HasValue` 的 `PregelOutcome`。
  - **幂等收尾原则**：`Finally` 失败、超时或被停止时整次运行记为 `Failed`；若进程在运行中途崩溃退出，重启时不会补跑旧进程的 `Finally`，而是等用户发起“从失败处继续”时在新派生的运行中重新执行正文剩余步骤与新运行的 `Finally`。因此 `Finally` 代码必须对“资源尚未创建”或“资源已被释放”的情况安全幂等，且恢复点之后的节点不应假设上一次运行创建的临时进程或句柄仍然存活。

## 并行与按集合展开

固定分支与动态集合分支均使用 `x => x.Then(...)` 编写分支体：

- **固定并行分支（`Parallel`）**：`Parallel(a => ..., b => ...)` 让多条固定分支从同一份分叉前的值并发执行，全部到达屏障汇合后，继续向下游传递分叉前的值。
- **动态集合展开（`ForEach` 与 `Map`）**：
  - `ForEach` 对集合中的每个条目执行分支，汇合后沿用进入展开前的父状态；`Map` 则额外收集每个条目的输出，向下游返回 `PregelMapResult<TState, TItemOutput>`（包含进入展开前的 `State` 与按选择顺序排列的 `Items`，即使集合为空也保留 `State`）。两者默认为串行执行，传入 `mode: PregelMutationMode.Parallel` 可开启并行执行。
  - **选择器纯粹性与稳定业务 `Key`**：`items` 选择器只做纯内存读取（至多附加一层 `.Where(...)` 过滤），复杂分组或数据拼装应放在上游具名节点中完成。选择器仅在到达展开入口时执行一次并随展开计划持久化，崩溃恢复时直接复用该计划。每项的 `key` 选择器必须返回稳定的业务标识，由“展开规则 ID + `key`”共同锁定子运行的持久化身份。
  - **分支级 `When` 与单步 `When` 的区别**：紧跟在分支开头写的 `.When(...)` 控制整条分支——条件为假时在展开计划中记录跳过原因，该实例直接以 `Skipped` 汇合，且 `Map` 的结果列表只收集实际执行过的条目；写在某个具体 `.Then(...)` 后面的 `.When(...)` 则只跳过那一个节点。
  - **直接绑定已编译子图**：当集合中的每个条目只需执行一张现成的编译图时，可直接将该 `PregelGraph` 传给 `ForEach` 或 `Map`（无需再包一层 lambda 模板图），并支持按条目指定 `target`（跨机派发）与 `skipIf`（按结果标记跳过，跳过项的结果仍可由 `Map` 收集）。

独立 CLI 的完整脚本示例见 [Agent 编写指南](../Skills/heron-pregel/references/authoring.md)，命令行操作与生命周期管理见 [操作指南](../Skills/heron-pregel/references/operations.md)。
