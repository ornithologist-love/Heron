---
type: architecture
covers: [Source/AutomationTenants/Server/**, Pack.Server.ps1]
---

<a id="automationtenants-server"></a>

# AutomationTenants Go 租户控制服务

`Heron.AutomationTenants.Server` 管理租户、机器池、任务派发、定时计划、运行记录、资源租约和事件投递，提供 HTTP 与 MCP 入口。执行机上的 [.NET Worker](automation-tenants.md) 负责校验脚本、执行图和恢复审核。

<a id="tenant-boundary"></a>

## 租户边界与机器成员管理

[控制服务](../Source/AutomationTenants/Server/internal/automation/config.go)只监听本机回环地址。前置网关验证身份并传递可信调用者信息。已登录用户能在所有已配置租户查看任务、机器和运行，执行、停止或调度任务。多租户操作须指定 `tenant_id`。Shared 变更由租户管理员审核，Watch 另有[可见性规则](#watch-access)。

一台机器可加入多个租户，在每个租户归属一个池。通过 `POST /internal/machine-memberships` 提交机器名和完整的 `tenant_ids`。[成员表](../Source/AutomationTenants/Server/internal/automation/memberships.go)写入 `machine-memberships.json`，优先于静态分配。原租户沿用静态配置的池，新增租户使用各自的默认池。空列表明确移除全部成员资格。

服务端在以下情况拒绝移出机器并返回 `409`。

- 机器仍是租户的 `server_machine` 或团队固定执行目标。
- 有未结束的运行、未传完的日志或仍占用机器的已认领子图。
- 有未进入 `ready` 或 `failed` 的部署。

没有静态分配或成员表记录时，单租户可使用默认池，多租户须开启 `allow_default_tenant_fallback` 才能进入默认租户的默认池。

<a id="pool-subgraph-delivery"></a>

## 机器池子图派发与证据归档

### 指定机器

- 指定机器执行官方跨机子图时，服务端在根任务创建时固定 Graph 和 Shared 的发布版本。每台支持租户脚本源的 Agent 独立接单，同步并加载指定版本后校验图指纹。历史指纹不同或尚未安装不阻止派发。单机失败独立上报，其他机器无需等待。
- 同一租户的服务器父图可通过 `child_source_id` 调用独立登记的官方任务。服务端从租户发布目录校验任务和脚本源，只接受与父图一致的 Shared 版本及归档指纹。首个获准执行的子任务固定该脚本版本，同一父运行中其余机器、后续阶段和重试复用它。子记录归入自己的任务，保留父运行、根运行和节点 ID。独立任务仅支持指定机器，禁止退回父任务。

### 按池认领

仅租户配置的服务器宿主可指定 `pool:<pool-id>`，目标池须开启 `pull_subgraphs`。只有显式列在该池内的机器可在部署时通过 `register_graph` 登记图指纹。[认领逻辑](../Source/AutomationTenants/Server/internal/automation/pool_dispatch.go)还要求机器具备子图和资源两项能力，且已安装的任务与根图指纹一致。按入队时间、运行 ID 依次选取可执行子图，机器归属和派发记录在同一事务提交。每台机器在该租户内同时只能执行一个从池中认领的子图。

1. Worker 向 `/api/agent/automation/pool-evidence/{id}/archive` 上传证据 ZIP。[归档校验](../Source/AutomationTenants/Server/internal/automation/pool_archive.go)核对长度和 SHA-256，不符返回 `409`。空包、非法路径、重复条目或特殊文件返回 `400`。校验通过后才保存收据。
2. Worker 完成本地清理，向 `/api/agent/automation/pool-evidence/{id}/cleanup` 提交相同的 SHA-256。重复确认同一份归档有效，缺少对应收据或摘要冲突返回 `409`。
3. 服务端收到归档和清理确认、运行进入已知终态且 `LogsComplete` 为真后，机器才能认领下一项。`unknown` 仍占用机器。

<a id="tenant-resource-pools"></a>

## 租户级资源池（Tenant Resource Pools）

`/api/agent/automation/resources/` 管理租户内的 Pregel `Mutex`。默认按执行机器计算容量与排队顺序。跨机子图在目标机重新申请本地资源。只有 `global_resource_keys` 列出的键在租户内跨机器共享。

- **申请**。键名忽略大小写，重复键按相同容量合并。容量至少为 1，须与该键所有持有者和排队者一致。多个新键同时可用才一起授予。前序请求保留相关键的排队位置，键不相交的请求可以先执行。
- **继承**。子运行只能继承同一作用域的祖先租约。跨机继承须先认领派发，提交的父租约须与该派发绑定。未认领或租约不符返回 `mutex_delegation_missing`。父运行先释放时，槽位保留至最后一个活跃子运行结束。
- **超时**。父端查询、派发重试和 Worker 轮询都会检查绝对截止时间 `QueueDeadlineUtc`。超时失败与拒绝资源申请同时提交，已有租约或执行证据时以执行为准。
- **回收**。资源账本和运行状态一起持久化，重启恢复持有关系与队列。断线保留租约，终态撤回待决申请并释放关联租约。

[强制取消](../Source/AutomationTenants/Server/internal/automation/controls.go) `discard` 只取消运行树中仍活跃的成员并回收相应租约，保留已有终态。即使根运行已结束也可处理活跃后代。根运行仍活跃且未等待审核时，须先请求停止，否则返回 `409`。

<a id="durability"></a>

## 持久化与单写入者协议

数据根由进程级文件锁保证单写入者。每个租户独占 `tenants/<tenant>/`，通过临时文件原子替换 `state.json`（schema 1）。

- 索引只存运行摘要和快照引用。详情在 `runs/<run>/snapshot-{1,2}.json` 间轮换。先写入未被引用的文件，再切换索引并回收旧数据。列表只取展示摘要，父图轮询只取所需结果，完整快照和制品按运行 ID 获取。
- `runs/<run>/events.jsonl` 先持久化再应答。按原始 UTF-8 字节计数，保留 CRLF。重传已确认前缀只返回当前偏移量。重启从文件重建偏移并丢弃末尾残行。
- 重复上报未改变运行、后代及日志信息时，修订号和索引保持不变。仅在线时间变化时，每个租户每 30 秒最多写一次 `heartbeats.json`。重启只为仍属于该租户的已知机器恢复较新的在线时间。

- 运行回执 `POST /api/agent/automation/runs/{id}/report` 与首次本机运行登记 `POST /api/agent/automation/observations` 可携带完整运行快照，允许最大 64 MiB。共用 JSON 读取器的其他接口上限仍为 16 MiB，超限返回 HTTP 413。
- 支持 `delta_reports` 的服务端按本机运行 ID 与基线版本接收变化的步骤。基线冲突返回 409，重传同一版本幂等。日志完成确认只引用已接收的终态版本，响应不回送完整快照。

<a id="watch-core"></a>

## Watch 持久化与批次闭合

### 事件和批次

- Watch、水位、已接收的事件 ID、批次和报告共用版本 1 的租户状态文件。接受事件时，去重记录、水位和事件产生的批次或报告变更在同一事务落盘。同租户内已记录的 `event_id` 重试返回重复回执，保留最近 2,000 条接收记录。
- Watch 到期时，后台定时器和读写入口都会推进活跃 Watch 到 `expired`。暂停期间保留原 TTL，超过 TTL 的暂停项在恢复时转为过期。Sensor 只获取活跃目标，只有活跃 Watch 能接收新事件。
- 批次以首个事件的接收时间开始计时。所有已知成员进入终态，且已收到显式闭合信号或达到预期成员数时，原子保存完整闭合和报告。显式闭合信号在等待成员期间保留。人工取消产生独立的取消记录并结束聚合。
- 批次超时后，部分闭合状态与当前事实快照一同落盘。迟到成员首次进入终态时保存增量报告，满足完整闭合条件后将批次转为完整闭合。已经落盘的报告保留各自生成时的快照。

### 单事件采样

- `trigger_rule` 按 Watch 和可选的 `target_key` 保存样本。缺少状态或数值时记录抑制原因，保留上次有效样本。重启后沿用快照。无规则时直接按单事件生成报告。
- `state_transition` 默认以首采为基线。启用 `notify_on_initial` 时按目标状态判断首采。此后只有状态变化且符合 `from_states`、`to_states` 时生成 `transition` 报告。有效样本即使被过滤也更新快照。首采静默记为 `initial_snapshot`，稳态记为 `steady_state_unchanged`。
- `threshold` 对有限数值支持 `lt`、`lte`、`gt`、`gte`、`eq`。从不满足变为满足时触发，首采满足且开启 `notify_on_initial` 也触发。持续满足记为 `threshold_already_met`，回落后可再触发。报告和唤醒携带 `transition_diff`。
- `watch_update` 整体替换触发规则。替换阈值规则时以最近的数值重算满足状态，从下一次采样开始判断边沿。传入 `null` 清除规则及其快照。

### Pregel 事件源

- 内置 Pregel 事件源观察同租户根运行首次进入成功、失败或取消终态。活跃且未到期的 `pregel` Watch 按目标中指定的任务 ID、任务名、机器池和机器名做精确合取匹配，空目标匹配全部根运行。原生 `succeeded`、`cancelled` 与 `completed`、`canceled` 分别映射为同一 Watch 结果，事实保留原状态。
- Pregel 以 Watch ID、运行 ID 和原状态构造稳定事件 ID。首次流转、去重记录、报告、策略决策及相应唤醒同事务保存，终态心跳不会重复出报告。任务 ID 或任务名作为基线与静默匹配的目标键，报告附带关联运行证据，并沿用现有回执和反查协议。

### 通知和每日预算

- `notify_policy` 和 `daily_wake_budget` 可独立启用。终态基线按 Watch 和可选的 `target_key` 保存。失败指纹使用根因、错误摘要或失败成员标识。部分批次保留进度报告，确认终态后再更新连续失败次数。唤醒携带基线差异。
- 报告、基线、暂存记录、预算计数和对应 Outbox 在同一租户事务中写入。配置通知策略后默认过滤人工取消，可显式恢复投递。全绿静默及同根因节流保留原报告和抑制原因。同根因窗口以最近一次入队时间为起点，该基线的下一次入队附上窗口内折叠的次数。
- 免打扰时段包含起点，支持跨午夜，到达结束时间即合并暂存报告。全绿摘要同样在配置的免打扰结束时间合并，未配置免打扰时在下一次 UTC 午夜合并。摘要保留条目统计、原报告标识、事实快照和证据链接。免打扰偏移量省略或为零时使用 UTC+8。
- 正预算按每条成功入队的报告计数，多个匹配 Hook 和后续重试共用该次计数。超限仍保存报告并记录熔断，包括摘要报告。免打扰偏移量决定预算自然日，未配置免打扰时使用 UTC。跨日由定时器和读写入口推进重置。

<a id="watch-access"></a>

### 可见性与记忆规则

- MCP 访问受启用租户列表约束。个人 Watch 及其报告仅对所有者可见。团队 Watch 可由同租户成员查询，生命周期变更和报告回执由所有者或租户管理员提交。具名凭据使用服务配置的身份与管理员资格。持有共享团队凭据的调用方可代传 `actor_id` 与 `is_admin`，因此凭据仅交给可信的身份转发方。
- Watch 记忆以规则存储。临时静默用大小写不敏感的子串匹配报告目标键、失败项或事实内容，命中后保留报告和 `memory_suppressed` 原因。规则到达过期时间即停止生效，仍可通过列表查询。唤醒携带发送时仍有效的偏好规则。
- 记忆查询沿用 Watch 可见性，规则写入和 Watch 更新沿用所有者与团队管理员权限。更新作用于活跃或暂停的 Watch，通知策略作为整体替换，传入 `null` 即清除策略。已打开批次保留原截止时间，已暂存的报告保留计划汇总时间。

### 唤醒、回执与审计

- 租户可选配 `watch_hooks`，沿用事件订阅的地址与密钥规则。每个 Hook 的 `channel_type` 和 `bot_role` 按指定值匹配，省略的字段匹配任意值。通过通知策略的报告与匹配 Hook 的唤醒记录在同一事务落盘，重启后继续投递。
- 唤醒原样携带创建时可选的 `route.entry_mode` 和 `route.card_tag`。入口模式支持空值、`dedicated_bot` 与 `shared_hub`。Shell 使用这些字段选择入口和标记卡片，服务端按现有 Hook 匹配规则投递。
- 唤醒沿用 [Webhook HMAC 契约](#webhook-identity)，签名覆盖精确的请求字节，事件 ID 请求头和请求体的 `delivery_id` 使用同一个稳定值。Shell 按该值去重。HTTP 2xx 移除该次唤醒，其他结果按退避重试。单次唤醒连续失败三次后，若配置了兜底地址，就持久化单次告警标记并尝试一次系统告警 POST。兜底地址仅留在服务端。
- 回执把同租户内唯一的 `external_message_id` 绑定到报告，同时移除该报告的全部待发唤醒。相同绑定的重试保留初次回执时间。回执提交后跳过尚未开始的投递，Shell 按 `delivery_id` 处理在途重试。可信回环调用方可使用 `POST /internal/watch/reports/{id}/ack` 回传消息 ID 和租户。
- 每租户保留最新 2,000 条 Watch 审计。事件接收、批次闭合、报告创建、策略抑制、唤醒入队、回执和兜底尝试登记均随对应状态事务落盘。重复事件仅持久化重放审计。按报告查询时可追溯同一事件或批次的上游记录，所有查询沿用关联 Watch 的可见性。

<a id="webhook-identity"></a>

## Webhook 事件事务与协议身份配置

运行状态变更与 Webhook 事件在同一次 `store.change` 中写入租户状态。服务按序异步投递，重启后继续发送未确认事件。接收端按稳定的 `event_id` 去重。

签名对 `<Unix秒时间戳>.<原始JSON请求体>` 的 UTF-8 字节计算 `HMAC-SHA256`。[协议配置](../Source/AutomationTenants/Server/internal/automation/protocol.go)要求宿主提供 Webhook 头前缀、MCP 质询域和服务名、身份及访问头名称、默认发布者标识。缺项时启动失败。

<a id="publication-ledger"></a>

## 流程发布账本（Publication Ledger）

宿主的审核发布服务独占写入 `approved_workflows_path`，以原子替换更新文件。Go 服务只读 `schema` 为 1 的账本，外层键由发布方定义。

```json
{"schema":1,"published":{"opaque-publication":{"tenant_id":"orchard","task_id":"mock-task","title":"Mock task","definition_id":"mock-graph"}}}
```

<a id="tenant-script-source"></a>

### 租户脚本源与任务目录

租户可用 `script_source_url` 和 `approved_workflows_path` 覆盖全局默认值。[任务目录](../Source/AutomationTenants/Server/internal/automation/workflow_sources.go)先加载静态任务，再按外层键排序遍历 `published`，只追加 `tenant_id` 匹配、`task_id` 与 `title` 非空且任务 ID 尚未登记的条目。部署从当前租户目录解析任务并校验包的租户归属。

| 账本状态 | 目录行为 |
| --- | --- |
| 未配置或文件不存在 | 只返回静态任务 |
| 启动时读取失败、JSON 损坏或版本不支持 | 配置校验失败，服务无法启动 |
| 运行中读取或解析失败 | 保留静态任务，并使用该路径上次验证通过的发布记录 |

## 交付边界

服务端归档和宿主接入职责见[框架打包流程](package-workflow.md#server-artifacts)。
