---
type: architecture
covers: [Runtime, packages/dsh-web, packages/agent-plugins, scripts/build.mjs, scripts/build-receipt.mjs, scripts/payload-inputs.mjs, node-runtime.json]
---

# Heron.AI 架构

本文说明产品的运行形态、装配流程、数据边界与跨仓职责。业务组件与公共组件的分工见 [扩展架构](extensions.md)，协议细节见 [宿主契约](HOST-INTEGRATION.md)。

## 1. 运行形态

```text
浏览器 / WebView2
   │  HTTP + SSE，127.0.0.1
Heron.AI.MAF --web（ASP.NET Core 8）
   ├─ WebChat / BrowserRun → MAF Harness → Microsoft.Extensions.AI.OpenAI
   ├─ Heron.AI.Workflow → Heron.Pregel → 动态子图
   └─ MAF 工具和审批、MCP .NET SDK、Microsoft.Mxc.Sdk
```

DSH Web 源码由 Heron.AI 直接维护在 `packages/dsh-web/`。`shell-src` 提供浏览器入口和共享组件，`clients` 包含会话、输入框、设置、侧栏等界面，`wire` 提供浏览器端协议类型和消息解析。`scripts/pack-dsh-web.mjs` 按 `clients.json` 构建页面和静态模块清单。`packages/dsh-web/bridge` 把 DSH 的会话、工作区、设置和审批服务接到 .NET 的 HTTP 与 SSE 接口。页面从 `AIHost/maf/wwwroot` 加载，刷新只重新订阅事件。模型、会话、凭据和工具由同一 .NET 进程持有。

## 2. 启动与插件组合

Windows x64 发行包内含 .NET 和 ASP.NET Core 8。`Runtime/Heron.AI.csproj` 直接引用同仓的 `Heron.Pregel`，编排工具在 `Runtime/Workflow/` 内随运行时编译。AI 运行包与框架 NuGet 包分别交付。Facade 和自动化宿主直接执行 `AIHost/maf/HeronAI.exe`。开发环境也可用 `dotnet AIHost/maf/Heron.AI.MAF.dll`。Web 服务独占状态目录的写入锁，生成随机浏览器令牌，在标准输出报告就绪。工作区控制使用独立令牌，详见[宿主契约](HOST-INTEGRATION.md)。

同一程序按启动参数提供 Web、无头推理、ACP、自动化和插件管理。构建工具将受信的内容包和 Agent Plugin 投影为 `<app>/AIHost/maf/plugins.json` 与 `<app>/AIHost/maf/plugins/`。运行时从清单、个人安装目录和启停选择生成工具及技能目录。发行包包含 DSH Web 静态资源和许可。

## 3. 产品扩展层职责

### 原生模型回合

Web 与无头模式共用 `TurnEngine`、`TurnRuntime` 和 `TurnStore`。渠道来自随包目录、宿主指定的目录或本地设置，支持 OpenAI Chat Completions 和 Responses。配置远程网关时，远程请求须提供绑定会话和回合且未过期的授权，签名由网关验证。网关只支持 Chat Completions。密钥独立存储，浏览器只获取渠道元数据。内置工作区为 `<stateDir>/workspace`，宿主可以指定目录或推送候选工作区。仅首个根目录参与工具授权。

Web 新建的 MAF 会话默认使用单体模式。宿主开放编排时，可在首条消息发送前通过工作区旁的模式菜单切换。选择随会话保存，与模型和权限独立。单体模式不注入委派工具，编排模式允许 Agent 按需委派。Codex 和 ACP 主会话在编排模式下通过临时 stdio MCP 服务调用同一组 Heron 编排工具。每轮使用独立的当前用户命名管道，随回合关闭。子任务使用同一个外部模型的独立会话，受角色与父会话权限限制，不再注入编排服务。外部 CLI 内部推理不可见，子任务按输入和返回文本估算用量。AG-UI 保持单体模式。

Codex 和 ACP 接收 UTF-8 文档及图片，ACP 图片要求对端声明图片能力。分叉只继承选定的回合前缀。MAF 优先从该回合已提交的会话快照恢复消息与工具结果。外部会话首次发送时回放可用的附件、对话和工具活动摘要，不复用原线程、授权或子任务句柄。

编排模式下，前台 Agent 通过 Spawn、Wait、Fanout、GroupChat 和 Handoff 提交业务参数，[Agent 编排工具](../../../../Docs/pregel.md#agent-编排工具)在 C# 中校验参数并构造临时子图，Heron.Pregel 负责[执行和恢复](../../../../Docs/pregel-engine.md#运行时子图)。设置 `allowAgentOrchestration: false` 可关闭委派。页面从事件流读取工具和子节点的关联、进度、回复及用量。Handoff 结束当前推理循环，写入交接工具结果、接管者的回答和新负责人。

桌面会话创建时固定工作区，默认允许工作区内修改。空闲会话可切换权限。未发送首条消息且没有导入历史的空白会话可选择任意可用渠道。已有内容的会话按执行器筛选模型。MAF 会话可在当前已授权的 API 渠道间切换，保留会话 ID 和历史。Codex 和 ACP 会话仅可在原执行器内换模型，保留原线程。更换执行器须新建会话。跨渠道的子任务委派不改变主会话。文件工具使用 MAF 文件存储，受限 Shell 走 MXC。桌面工作区可附加目录，含主目录最多 8 个。附加目录独立于宿主目录保存，下一轮按当前目录清单分别授权，不开放公共父目录。完全权限须由本机用户显式确认：可为当前会话单独启用，也可设为此后兼容本机新会话的默认值。不支持完全权限的模型按仅查看创建；已有会话、远程会话、导入、预览、分叉和定时任务不会继承这个默认授权。完全权限下 Shell 在宿主执行。前台主 Agent 的工作区文件工具在完全权限下免逐次审批。前台完全权限会话自动批准已获准工具的调用，包括读取和启动桌面任务。受限会话和定时任务仍按原规则审批。本机会话保存用户选择，重启后恢复。降权、归档或删除会撤销完全权限，临时对话不继承授权。Windows 工作台在完全权限下允许用户手动打开本机终端，撤回授权会关闭该会话的终端。对需要批准的工具，MAF 挂起请求，Web 只接受当前会话、当前回合的一次性审批码。重连可以继续审批，旧码和重复回复无效。追加指令经 MAF 注入主 Agent 或指定运行中的子 Agent。停止会取消该回合的子图和工具。

前台 MAF 会话通过 `exec_command` 读取文件、查找和执行命令，通过 `apply_patch` 对工作区内的文本文件增删改和移动。只读权限不提供补丁。无 Shell 权限的只读角色使用受工作区限制的 `read`、`read_lines`、`ls` 和 `grep`。Windows 和 Linux 下，允许图片输入的模型可用 `view_image` 读取工作区和附加目录内的 PNG、JPEG、GIF、WebP。每步最多 8 张，合计不超过 8 MiB。图片仅随下一次推理发送，会话工具记录只保存路径和结果描述。

前台主 Agent 用 `update_plan` 整体替换有序计划，每项为待办、进行中或已完成，最多一项进行中。未完成的计划随会话保存。网页搜索与抓取、技能加载和编排工具按配置直接提供。`tool_search` 统一检索记忆、技能资源与脚本、侧栏、桌面自动化和 MCP。精确名称只返回对应工具，关键词按 BM25 最多返回 6 个。命中项从同一 Agent 本回合的下一步起可见，沿用原审批规则。未授权搜索的显式白名单沿用固定工具集。

本机文件树通过已认证的 WebSocket 订阅当前工作区可见目录。C# 合并变更通知，客户端重读受影响的目录。Docking 隐藏时取消订阅，监听不可用时沿用批量轮询。

会话定时任务支持新建和续接 Codex、ACP 会话。任务按自身配置使用只读或工作区写入权限，受会话只读限制。外部 Agent 请求交互授权时自动拒绝，不等待前台确认。

### 本机后台命令

本机完全权限下，MAF 主 Agent 的 `exec_command` 通过管道启动命令，默认等待 10 秒。进程未退出或仍有输出时返回会话内的 `session_id`。`write_stdin` 通过该 ID 发送输入或读取增量输出，空字符串轮询，U+0003 取消进程树，U+0004 关闭输入。进程可跨轮保留，降权或关闭会话时清理。每个进程最多缓存最近 65536 个字符，每个会话最多并发 8 个命令。工作区沙箱仍使用 30 秒限时单次命令，Windows 下只读挂载已安装的 Git、.NET 和 rg，可指定授权目录内的工作目录。

正常结束回合后任务可继续运行。停止回合会取消该回合启动的任务，撤回完全权限、归档和宿主正常退出会停止该会话的全部任务。任务只保存在内存中。临时共享授权、子 Agent、定时任务和 MXC 沙箱不提供后台任务管理。

### Web 插话与排队

本地 Web 沿用 DSH 输入框和队列。运行时默认按 Enter 排队、Ctrl/Cmd+Enter 插话，可在设置中交换两者。排队消息可编辑纯文本、移除或改为插话。空草稿下 Ctrl/Cmd+Enter 按顺序将排队消息转为插话。MAF 通过 `MessageInjectingChatClient` 将插话送到指定 Agent 的下一次推理，模型认领消息后才写入对话。当前回合成功结束时，连续的跟进消息按顺序进入同一个新回合。停止和重启保留未认领的前台消息，不自动唤醒，恢复后仍检查工作区和权限。

外部 Agent 只接受其协议明确支持的插话。前台输入与回合结束竞争时，只有确认未被处理且原回合、权限仍匹配，才能转为跟进。回执不明确时不会自动重发，子 Agent 的定向消息不会转给父会话。远程网关凭据绑定本次请求，不能用于自动接续。

### 角色与委派授权

本地「Agent 编排」默认跟随主会话模型与工作区授权。用户可指定普通子任务模型、并行请求数和只读上限，设置在下一轮本地交互编排生效。宿主配置的 `HERON_MAF_MAX_CONCURRENCY` 优先于界面设置。显式指定的子任务模型不可用时，返回失败并保留主会话。外部主会话继续使用自身执行器。

当可用名单包含 implementer 时，`Spawn(task)` 默认使用它，`Fanout(tasks)` 按位置分别下发任务，结果按输入顺序合并。指定 `agents` 时要求与 `tasks` 一一对应，原有共享 `task` 调用仍然有效。MAF 的 Handoff 传递最近的对话文本，工具调用与工具结果不随这段文本转交。

「高级 · Agent 编辑器」管理自定义角色。内置和插件角色只供查看与复制。保存前校验当前文件修订和完整目录，整文件原子替换，下一轮重新读取。远程和仅网关模式不提供此入口。

`AgentDefinition` 定义谁接任务、用哪个执行器、能做什么、任务结束后保留什么。定义可复用，每次派发都有独立的运行 ID、上下文和用量。稳定名称 `name` 用于委派，`displayName` 和 `description` 让负责人按用途选择，`avatar` 为展示元数据。完整指令只交给执行者。

本地交互式 MAF 负责人可将任务交给另一个已注册渠道。可信定义用 `execution.provider` 和顶层 `model` 指定渠道和模型，或用 `execution.external` 指定已注册 Codex / ACP 执行器 ID。两种绑定互斥。无法唯一匹配、远程和计划任务都不提供这些显式绑定。定义不接收命令或凭据。`execution.reasoningEffort` 可指定推理强度。外部执行器自管工具，不接受 MAF 工具、技能和委派清单。

`lifetime` 默认 Persistent，Ephemeral 完成后不保存可续跑的子会话。显式绑定和临时 Agent 不接管主会话。续跑只展示执行路线匹配的持久快照。受信任自定义负责人可用 `delegates` 指定交接后允许派发的名称，空数组关闭委派。子任务仍只有一层。

`AgentCatalog` 在回合开始时合并 manager、researcher、reviewer、implementer、运行态目录下的 `agent-roles.json` 和已启用插件根目录下的同名文件。Web、带配置的无头入口及自动化的运行态目录为 `<state-dir>/maf`，直接无头入口使用传入的状态目录。`HERON_MAF_ROLES` 可指定替代配置路径。定义采用 JSON 数组，同名角色、非法权限及非正配额会被拒绝。

```json
[{
  "name": "auditor",
  "instructions": "核对证据并给出文件路径。",
  "access": "ReadOnly",
  "allowedTools": ["read", "grep"],
  "tokenQuota": 4096
}]
```

角色可声明 Pregel 的 `mutexRules`。例如在可信 `agent-roles.json` 数组中加入 `{"name":"reviewer","mutexRules":[{"key":"review","maxConcurrency":1}]}`，即可让同一回合各临时子图中的复核任务串行执行。相同资源键可跨角色使用，未声明时允许同角色并发。内置角色只接受资源规则覆盖，保留原权限和指令。

默认权限为 `ReadOnly`。受信任配置还可声明 `WorkspaceWrite`、`FullAccess` 以及当前提供方下的 `model`。`skills` 与宿主已选技能取交集。插件角色只能只读且沿用当前模型。省略 `allowedTools` 时沿用权限范围，空数组禁用工具，非空数组按工具名精确取交集。模型返回的工具调用和回放记录均校验名单。角色配额按回合内同名角色累计，与总预算共同生效，检查点恢复沿用已计用量。缺少服务端用量时按字节估算，并发在途请求结算后可能超额。扩展角色不持有宿主原生工具或桌面调度权限。确定性图通过[编排工具](../../../../Docs/pregel.md#agent-编排工具)单独注册。

### 会话连续性和恢复

提供方、模型与会话 ID 确定会话，用户消息 ID 确定回合。会话同一时刻只有一个写入者。新回合以最近一次成功提交的负责人继续，Handoff 交接的内置角色可以再交回 manager。前台角色通过会话状态跨进程延续。Web 和无头入口都可通过 ContinueAgent 恢复已提交的 Spawn 子会话，任务 ID 仅在当前回合有效。委派深度为一层，子 Agent 不共享父会话记忆，不能继续派发。交互式内置可写负责人可向内置可写子任务传递当前可用的宿主工具。

前台直接处理单步问答和已知单文件小改动。委派仅用于多维并行取证、隔离长上下文检索、独立交叉复核或明确移交职责。只有独立复核发现相互冲突的证据且需要讨论时才使用 GroupChat。数量限制由[编排工具](../../../../Docs/pregel.md#agent-编排工具)在创建子图前执行。

委派传递目标、约束和文件路径或 Artifact 引用，子 Agent 按需读取，并返回结论、证据位置和未解决的问题。每次运行按当前负责人、目标角色和会话授权共同限制工具，包含 Handoff 后续回合和 ContinueAgent。researcher 与 reviewer 只读，禁用文件写入、Shell、宿主原生工具和可写记忆。工作区内读取、分行读取、目录列举、检索和已授权技能读取使用 MAF 内置只读审批规则。manager、implementer 与显式授予 WorkspaceWrite 的配置角色可在交互式可写会话继承写工具，工作区写入角色使用 MXC 沙盒 Shell。内置可写子任务和可信配置显式指定 FullAccess 的角色，在负责人和交互会话都已授予完全权限时可使用本机 Shell。只读角色、仅查看上限和无人值守任务不继承该权限。父子共用本轮 MCP 连接，各自维护搜索结果和工具表。审批归属由当前运行的父回合确定，历史会话关系不授予权限。Web 的父会话审批面板按到达顺序展示来源角色、子会话标识和工具参数。即使模型重复使用调用 ID，每次申请也有独立的一次性审批码。子 Agent 的工具审批沿用父回合授权。父回合取消时撤销所有待处理申请，恢复子会话时重新审批。

同一回合使用稳定的 Pregel 运行 ID。Web 用回合 ID 去重。刷新页面先获取完整记录，再订阅增量。主机重启后按已提交的会话指针修复未写完的页面记录，其他未完成回合标记中断，不重派工具或恢复审批授权。后续回合从最近一次提交继续。

无头与标准流桥接入口可用相同输入和回合 ID 恢复可重放的图。模型返回的完整消息和工具调用 ID 在进入工具循环前保存。恢复时重放已记录的决策，由 Pregel 复用已完成的子图。原生工具在派发前登记，确认后写入结果。派发结果不明时停止，防止重复副作用。成功提交的回合重复请求只返回已有答案。已取消或失败的回合使用新 ID 重新发起。回合记录位于 `<stateDir>/maf` 或直接模式指定的状态目录，可能包含对话、工具参数和结果、模型回放数据，按用户会话数据管理。

交互对话、定时会话与无头自动化默认不限制整轮或子任务累计 Token。模型窗口控制历史压缩，单次输出遵循模型配置。HERON_MAF_MAX_TOKENS、HERON_MAF_CHILD_MAX_TOKENS 和角色配额可显式限制用量。设置整轮上限时，默认给主 Agent 预留 10%（最多 16384），单个子任务默认最多使用四分之一（编排最多 250000，其他模式最多 65536）。HERON_MAF_ROOT_RESERVE_TOKENS 可指定主 Agent 预留量。HERON_MAF_MAX_CONCURRENCY 默认允许 4 个并发请求。界面保留完整用量统计，重放不重复计费。原生模型流没有有效回复，或在提供工具时只返回 XML 工具调用文本，最多请求模型纠正一次。文本不授权执行工具，真实调用和已输出的正文不重试。

直连子 Agent 的文件读取、目录列表和检索结果超过 49152 个 UTF-16 码元时，只向模型提供前缀并提示缩小范围或按行读取。

渠道提供的网页搜索与网页获取共享每回合 8 次联网请求额度，父子 Agent、并行调用和不同渠道共用。已发出的请求即使失败也计数。额度耗尽后拒绝新联网请求，并从后续模型请求中移除这两个工具，让模型用已有材料作答；其他工具和回合不受影响。

子工具活动挂在所属子会话 ID 下，审批、执行、结束使用同一条记录。MAF 会话为普通工具单独保存参数和结果预览，各限 4096 字符，遮盖常见凭据字段。预览仅用于展示，不进入分支提示词。单个分支用尽额度、重复申请被拒或推理失败时，主 Agent 收到带 `error` 的回复，其他参与者继续。失败的 Handoff 保留原负责人。用户取消、整轮预算耗尽、检查点损坏或宿主工具结果不确定时终止整轮。

### 独立无头回合

`npm run --silent maf -- <OpenAI 兼容服务根地址> <模型名> [状态目录 [会话 ID [回合 ID]]]` 启动同一个 .NET 程序的 `--headless` 入口。提示文本从标准输入读取至 EOF，回复流写标准输出，调度事件及运行 ID 写标准错误。可直接用 `dotnet dist/app/AIHost/maf/Heron.AI.MAF.dll --headless` 加相同参数，不需要 Node、DSH 或浏览器进程。

直接模式用 `Microsoft.Extensions.AI.OpenAI` 连接模型。直接指定地址时凭据由进程环境 `HERON_MAF_API_KEY` 提供。仅回环端点允许 HTTP 或无密钥。每次调用处理一个回合。省略的 ID 随机生成，固定会话 ID 可通过 MAF 的 AgentSession 续聊。直接模式共享 Web 的 MAF Harness 和 Pregel 编排工具，不依赖 DSH 提供模型和工具服务。直接模式的前台 Agent 使用 MAF 的 Todo、Plan / Execute 和会话文件记忆。记忆仅位于对应会话目录。设置 `HERON_MAF_SKILLS` 后，MAF 从指定目录发现技能，自动批准读取技能和资源，未注册脚本执行器。非交互式无头子 Agent 可按 `HERON_MAF_WORKSPACE` 读取工作区，并读取已授权技能。`--automation` 的子 Agent 同样仅可读取已授权的工作区与技能，`access=none` 不提供文件工具。两种入口均不向子 Agent 注册写入、Shell 和 MCP，冻结归纳模式继续禁用工具。

也可以用 `--provider <渠道 ID> <模型 ID>` 代替地址和模型名，两者均可使用 `default`。运行时从 `HERON_MAF_PROVIDER_CATALOG` 指向的可信目录 URL 或随包的 `provider-catalog.json` 读取版本 1 的渠道和模型目录，采用模型声明的上下文和输出预算，显式环境变量可覆盖。仅支持 `llm` 渠道的 `openai-completions` 与 `openai-responses`（实验性）。通过标准输入管道为 `dotnet dist/app/AIHost/maf/Heron.AI.MAF.dll --provider-key <渠道 ID>` 提供一行密钥。密钥使用 .NET Data Protection 保护，按当前用户、渠道、地址及 API 隔离。Web、ACP 服务端和自动化共用此凭据存储。指定 `--headless --state-dir <profile>` 时，无头推理加载该配置下的模型目录与技能，交互模式还加载启用的 MCP 服务。

`Spawn` 子 Agent 完成时保存 MAF 会话，回合成功提交后公布会话 ID。后续回合用 `ContinueAgent(sessionId, task)` 从该快照开始新分支，再用 `Wait` 等待任务。`Spawn` 和 `ContinueAgent` 均由 `Heron.AI.Workflow` 构造临时子图，交给 Heron.Pregel 执行。每个会话最多暴露 16 个子会话快照，当前回合优先，同回合按 ID 排序。

桌面对话、无头与自动化的直连模型共享窗口和输出预算。优先使用模型目录的 `context_window` 和 `max_tokens`，其次使用渠道配置。未声明时沿用 DSH 的 1,000,000 上下文、128,000 单次输出（直连 api.deepseek.com 为 256,000）。仅缺少输出配置时，默认输出不超过窗口一半。角色指定同渠道的其他目录模型时，跟随实际模型的窗口和输出配置。无头入口可用 `HERON_MAF_CONTEXT_TOKENS` 和 `HERON_MAF_OUTPUT_TOKENS` 覆盖。单次输出、角色限额和整轮预算分别生效。

每次模型请求通过 MAF 的 `CompactionStrategy.AsChatReducer()` 重新分组并估算消息和工具定义的大小。输入预算为窗口减去输出上限。压缩阈值取窗口的 80% 和输入预算减 65,536 的较小值，至少保留输入预算 16% 的最近完整消息组。预留 65,536 后不足以保留尾部时，小窗口改为预留输入预算的 20%。系统指令保留，工具调用与结果成组处理。原模型对旧前缀生成禁用工具的摘要，摘要写入回合日志并随会话保存，对话内保留原始记录并展示可展开的摘要。手动压缩后用同一套 MAF 消息分组估算剩余历史占用，下一次模型请求返回用量后以实际输入量为准。手动压缩在开始时固定模型，期间切换模型只影响下一轮。MAF 跨模型续聊时传递摘要、对话正文和附件，省略旧模型的推理、工具调用和工具结果。仍有压力时最多再压缩一次。服务端在首帧前报告上下文超限时，可强制压缩后重试一次。

### 交互式无头回合

在模型地址前添加 `--interactive`，第一行作为任务，后续普通文本通过 MAF 消息队列注入前台会话。模型在下一次推理时收到追加指令。已开始的工具调用继续执行。运行中的子 Agent 在标准错误输出定向入口，输入 `/steer <ID> <指令>` 可向指定 MAF 会话追加消息。未知或已结束的目标不会收到消息，也不会转发给前台。标准错误输出审批请求，输入 `/approve <一次性码>` 或 `/deny <一次性码>`，输入流关闭时拒绝。收到追加指令或批准外部操作后若异常中止，运行时拒绝自动重放该未完成回合，需先核对外部影响。

此模式可通过 `HERON_MAF_WORKSPACE` 指定文件工具根目录。文件操作和 MCP 调用逐次审批。在 `--interactive` 后指定 `--sandbox` 且配置工作区时，MAF 注册逐次审批的 `run_shell(command)`。宿主通过 `HERON_MAF_ACCESS` 选择 `workspace-write`（默认）或 `read-only`。只读模式同时关闭 MAF 文件写工具。工作区、技能目录、MCP 地址、访问模式或沙盒开关变化会切换会话存储范围。

### 无头 MCP

交互模式下，`HERON_MAF_MCP_CONFIG` 指向工作区外的可信配置文件。支持 Heron 产品清单的 `mcpServers` 对象与 MCP Manager 的 `servers` 数组。每回合由前台 Agent 并行连接启用的服务，结束时释放。stdio 服务是受信任的宿主进程，启动无需模型调用，不受 Shell 的 MXC 约束。子进程只接收必要的系统变量和显式配置的 `env`。HTTP 支持 HTTPS 或回环 HTTP、静态请求头、Bearer、OAuth 与 SSE。可选服务启动失败时隔离故障，声明 `failOnStartupError` 的服务失败则中断回合。单地址入口 `HERON_MAF_MCP_URL` 与配置文件互斥。

多服务工具名为 `mcp__服务名__工具名`。收到 `notifications/tools/list_changed` 时标记目录失效，在下次推理前刷新模型可见工具和 MAF 调用表。失效版本不能继续执行，新工具仍需逐次审批。Web、ACP 服务端和自动化共用 .NET MCP Host。

OAuth 可复用 MCP Manager 的有效访问令牌。独立登录在设置配置路径后执行 `dotnet dist/app/AIHost/maf/Heron.AI.MAF.dll --mcp-login <服务名>`，按 MCP SDK 提示完成回调。独立令牌用 Data Protection 保护，由 SDK 处理刷新。运行时不改写宿主配置，也不使用宿主管理的刷新令牌。

### MXC 进程隔离

受限 Web 会话、ACP 服务端、已授权的自动化和交互式无头 Shell 共用 C# `MXCSandbox`。ACP 通过权限请求等待对端选择，自动化通过请求目录的权限文件等待宿主答复。自动化未指定 access 时默认完全访问，仍经同一 Shell 沙盒。MCP 服务、外部 ACP 进程与模型请求在进程沙盒之外。

每次调用通过 `Microsoft.Mxc.Sdk` 独立启动进程，Windows 要求 ProcessContainer 的 BaseContainer（PSEC），Linux 选择 Bubblewrap，macOS 选择 Seatbelt。后端不可用或策略无效时拒绝执行。命令使用独立环境，禁止网络出入及宿主回环，工作区按权限开放，已有的 `.git`、`.agents`、`.codex` 目录拒绝访问。Windows 为 PowerShell 开放系统和工作区所在卷根的枚举权限，独立临时目录随命令清理。超时 30 秒，取消时终止子进程。

## 4. 数据边界：运行包只读，状态全在 stateDir

运行时的会话、工作区和工具状态位于状态目录。用户级密钥独立保管，页面草稿留在各视图。原宿主部署和迁移技能时保留用户现有文件。

| 位置 | 内容 |
| --- | --- |
| `<stateDir>/maf/web/` | Web 会话、工作区候选、自定义渠道的非密钥配置 |
| `<stateDir>/maf/sessions/` | MAF 会话、模型消息、工具调用、记忆和子会话快照 |
| `<stateDir>/dsh/sessions/` | 历史 v4 JSONL 或 Zstd 记录，Web 只读导入用户和助手文本，续聊创建新会话 |
| `<stateDir>/maf/managed/` | ACP 与自动化记录，按来源隔离，同一 ID 不能跨入口恢复 |
| `<stateDir>/maf/automation/sessions/` | 自动化工作区和续接元数据 |
| `<stateDir>/maf/agent-plugins/`、`plugins.json`、`connectors.json` | 个人安装包、启停选择和连接状态 |
| `<stateDir>/dsh/agent-plugins/` | 原有个人插件和原 Web profile 中的启停选择只读导入 |
| 当前用户的本地应用数据目录 | 经 Data Protection 保护的原生渠道密钥和 MCP OAuth 令牌 |

认证 URL、对话、附件、工具参数、授权和身份数据属于用户私有数据。Web 不导入旧密钥或重放旧工具。工作区须与运行时数据隔离。技能目录与工作区外的可信 MCP 配置通过显式参数或环境变量提供。

## 5. 新功能的归属

- **公共运行时**：持有模型与原生 Agent、技能注册、MCP 生命周期、工作区与宿主协议。
- **公共前端**使用 DSH Web 的侧栏、会话、输入框、工作区文件浏览、模型设置和审批。侧栏「连接器」提供 MCP、技能和已安装包的管理入口。旧版历史在侧栏按需打开。Web 端只装配已声明的[浏览器插件](extensions.md)，依赖 DSH Node 服务的终端、任务调度和动态 Cordis 管理面板未启用。
- **可选扩展包**：持有业务编排、业务 Skill、远程服务策略、自动化请求与产品更新（装配边界见 [扩展架构](extensions.md)）。

### 工作区文件菜单

聊天文件引用和交付卡片的菜单首先显示可复制的路径。宿主无法确认文件时仍显示引用路径，但不允许下载或在文件管理器中定位。路径标题不是可执行的菜单项。远程会话标记远程路径，当前不提供工作区文件下载或本机定位。定位仅由支持此能力的本机桌面宿主提供；定位和下载在宿主端重新验证会话及工作区路径，不接受工作区外的文件。下载使用与文件树相同的原始字节接口，不走文本预览接口。

## 6. 构建与发行

- **产物与输入分离**：构建将源码与依赖组装为独立运行包，输出目录与源码输入严格隔离；`mirror` 仅写入已校验的输出范围，发行包以真实文件交付。
- **构建回执**记录源码和产物的内容摘要。构建成功且输入未变时写入 `.cache/components/`。外部插件须显式指定，缺少所选内容直接失败。
- **装配**先生成 .NET 发布目录、Web 静态文件和插件清单，校验后同步到产品目录。Node 工具链用于构建和测试。
- **发布入口**：公共构建产出 `dist/app/AIHost`，供独立 App 与外部宿主共同使用；发布通过 `plan / build / verify` 三阶段校验，协议兼容范围由 `tools/release/protocol/` 维护。

## 7. 本地环境与验证

当前主要面向 Windows x64，Node 版本锁定在 `node-runtime.json`；本地依赖通过 junction 复用（需对应系统权限）。修改后需通过标准构建、`verify-payload` 及真实宿主界面渲染验证（命令见 `AGENTS.md`）。

## 8. 宿主集成与分层边界

```text
公共 AI（MAF + Heron.AI.Workflow + Heron.Pregel）→ 宿主契约 → 业务包 / 宿主包（平级、互不引用）
```

- **宿主与扩展平级解耦**：业务包决定“面向哪个团队”，宿主包决定“嵌入哪个宿主”；移除这两层后，公共 App 仍可独立运行。
- **公共 Facade 与独立宿主适配**：公共 Facade 管理进程、WebView、就绪回执、退出与通用宿主控制；具体宿主适配器由接入方通过各自 SDK 独立编译、打包并接入公共运行时。远程登录、机器登记、中继与更新策略由对应插件和服务端独立提供，通过统一的原生会话、工作区与权限协议协作。
- **工作区接入**使用 [H5.1](HOST-INTEGRATION.md#h51-宿主控制接口预设工作区) 的目录候选契约。原 DSH 工作台的多目录机制见[多目录工作区](../guides/multi-folder-workspaces.md)。
