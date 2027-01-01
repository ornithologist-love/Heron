---
type: architecture
covers: [Facade/**, Runtime/Web/**, Runtime/ACP/**, Runtime/AGUI/**, packages/dsh-web/bridge/**]
external: [Runtime/, Resources/, Web/]
---

# Heron.AI 宿主接入契约

## H1 基本模型

桌面宿主通过 `AIRuntime` 启动独立运行时进程、校验就绪回执并加载页面。消息通过 stdout/stdin 协议传递，进程停止和重启由宿主负责。Web 会话、模型、授权和工具由 .NET 服务持有。浏览器通过[页面桥接](extensions.md#随包页面和宿主服务)访问服务。原生自动化走[独立进程接口](#h9-原生自动化进程接口)。

## H2 启动参数

```text
dotnet <output>/Runtime/Heron.AI.MAF.dll --web --state-dir <data> --ready-file <ready.json>
```

Windows x64 包默认由 Facade 直接启动 `Runtime/Heron.AI.MAF.exe`，附带 .NET 和 ASP.NET Core 11。产品组装时可通过 `AIRuntimeOptions.WindowsRuntimeExecutable` 覆盖启动文件名，托管程序集名称保持不变。其他平台或显式配置 `AIRuntimeOptions.DotnetExecutable` 时，按上面的命令使用系统 .NET 11 与 ASP.NET Core 11。无头常驻服务可通过 `RuntimeHost` 或 `dotnet <app>/Runtime/Heron.AI.MAF.dll --headless serve` 运行，关闭标准输入不影响服务；上面的 `--web` 入口仍随标准输入关闭而停止。

### H2.1 参数白名单（严格）

[WebSettings.Parse](../../Runtime/Web/WebSettings.cs) 按参数和值成对读取，未知参数、缺值或重复的单值参数会导致启动失败。

| 参数 | 语义 |
| --- | --- |
| `--state-dir <dir>` | 产品状态根，默认 `~/.heron-ai` |
| `--ready-file <file>` | 将带认证信息的 ready 事件写入宿主指定的私有文件 |
| `--workspace <dir>` | 默认 `<stateDir>/workspace`，与运行时状态隔离 |
| `--port <n>` | 绑定 127.0.0.1，0 由系统分配 |
| `--host-theme light\|dark` | 首屏主题 |
| `--server-url <url>` | 随包配置启用 `useServerHost` 时提供模型目录的协议和主机，JSON 的 `providerCatalogUrl` 可覆盖 |
| `--config <file>` | JSON 配置文件。相对路径以其所在目录为基准 |
| `--skills-dir <dir>` | 允许自动读取的技能目录 |
| `--mcp-config <file>` | 工作区外的可信 MCP 配置文件 |
| `--token <hex>` | 16 至 128 位十六进制宿主控制令牌，启用 H5.1 |
| `--reserved-mcp-endpoint <url>` | 可重复，按协议、主机与端口排除保留的服务，回环主机归一化 |

### H2.2 宿主身份

自动化宿主的版型由随包 `product.json` 的 `automationEditions` 声明。`allowed` 限定可用版型，`default` 指定缺省值。请求中的 `hostEdition` 必须与启动环境一致。只有在随包绑定的 `machineEditions` 中声明的版型才能使用机器身份，请求头携带该版型原值。

| 参数 | 用途 |
| --- | --- |
| `--host-integration`、`--host-edition` | 标识宿主集成和版型。随包身份绑定可用它们选择首选渠道或机器身份 |
| `--local-root`、`--identity-file` | 前者提供本机身份文件的基准目录，后者显式指定身份文件并优先使用 |
| `--development-hmr` | 值为 `true` 时尝试启动 Web 源码监听，实际状态见 H6.1 |
| `--credential-root` | 解析时忽略此值，凭据使用本机保护存储 |

宿主控制和浏览器 API 使用各自的令牌。身份文件仅由受信的[产品绑定](../guides/provider-catalog.md#身份与凭据)或产品适配器使用，在线模型目录不能指定本机文件。

## H3 就绪协议

宿主按行解析 stdout 的 JSON，日志读 stderr。收到 `ready` 后校验并加载回执中的 `url`，保留其认证参数。指定 `--ready-file` 时，同一份回执也写入私有文件。

<a id="host-runtime-events"></a>

### H3.1 事件类型

| `event` | 载荷 | 含义 |
| --- | --- | --- |
| `ready` | `port`、`url`、`runtime`、`pid`、`startupMs`、`hmr` | 进程启动完成。`hmr` 是就绪时的监听状态 |
| `activity` | `busy` | 只在忙闲状态切换时发送 |
| `turn-completed` | `sessionId`、`turnId`、`title` | 已配置宿主令牌，非预览、非定时的成功回合保存后发送一次，不含答复正文 |
| `session-archived` | `sessionID` | 启用桌面自动化时，在归档生效后通知宿主暂停该会话关联的计划 |
| `connector-login` | `name`、`stage` | 报告连接器授权进度 |

### H3.2 宿主的校验义务

[AIRuntime](../../Facade/AIRuntime.cs) 要求 `port` 在 1–65535 内，`url` 为绝对 HTTP 地址、端口相同、无用户信息，主机为 `127.0.0.1`、`localhost` 或 IPv6 回环地址。任一校验失败即终止启动。Facade 等待进程就绪最多 30 秒，视图等待呈现就绪最多 45 秒。

### 桌面插件工具

Web 服务开启桌面桥接需要宿主控制令牌，并关闭独占网关模式。[Bridge](../../Runtime/Bridge.cs) 在 stdout 发送 `{ kind, id, data }` 请求，宿主通过 stdin 按整数 `id` 返回结果。`done` 表示结束，`error` 表示失败。

- `desktopTools` 通过 `AIRuntimeOptions.DesktopTools` 获取工具和调用回调。交互主 Agent 每轮按角色过滤，默认通过 `tool_search` 发现，`AlwaysVisible` 工具直接可见。[获准的远程回合](#远程交互权限)还需插件声明 `AllowRemote`。工具在目标桌面执行，沿用工作区、实例和写入审批。定时任务与子 Agent 无权调用远程桌面工具。
- `desktopAutomation` 通过 `AIRuntimeOptions.DesktopAutomation` 显式启用。[AIChatTemplate](../../../ClientFramework/Desktop.AI/AIChatTemplate.cs) 将请求交给宿主的 Pregel 自动化实例，处理会话归档事件并暂停关联计划。

### H3.3 外部浏览器与授权窗口

Windows Facade 优先用系统浏览器打开外链。启动失败或浏览器进程在三秒内异常退出时，改用独立 WebView。退出码 0 和 Chromium 交接码 24 表示成功交接。系统未返回可观察进程时沿用系统结果。独立窗口与 AI 页面共用 WebView2 profile，页面请求关闭、AI 重启或退出时由运行时关闭。

MCP OAuth 可由本机连接器页面发起，也可运行 `--mcp-login <服务名> --state-dir <数据目录>`。Web 路径由 `WebCapabilities` 通过系统默认程序打开 SDK 生成的授权地址，并启动短时回环监听器。宿主核对回调路径与 `state`，再把授权结果交给 MCP .NET SDK。授权最长等待三分钟，取消或关闭服务时结束监听。令牌保存在用户级凭据库。授权地址、凭据和回调参数不进入 Web 状态。

### H3.4 后台 WebView 内存

主视图与独立会话窗在窗口隐藏或最小化时将 WebView2 内存目标设为 `Low`，恢复可见时改回 `Normal`。页签切换只更新布局，后台页面保留导航、草稿与附件。诊断面板可手动重建 WebView，先捕获视图快照，再恢复并报告就绪，宿主内的 AI 运行时保持运行。

## H4 退出协议

宿主保留 stdin，正常退出时关闭它。Web 服务收到 EOF 后等待历史导入、停止会话并保存状态。`AIRuntime.StopAsync` 等待 10 秒，超时才结束进程树。并行实例分别独占自己的 `stateDir`。

## H5 页面桥接

### H5.1 宿主控制接口：预设工作区

宿主从本机直接推送候选，使用独立的 `Authorization: Bearer <token>`。未配置宿主控制令牌时返回 404，令牌错误返回 401。

| 方法 | 路径 | 语义 |
| --- | --- | --- |
| `PUT` | `/heron-ai-host/workspaces/{source}` | 以 `{ candidates: Candidate[] }` 整体替换该来源的预设；返回 `{ items, errors }` |
| `GET` | `/heron-ai-host/workspaces` | 返回当前全部项目（含普通文件夹） |
| `POST` | `/heron-ai-host/workspaces/selected` | 本机宿主提交 `{ path }` 注册选定的本地绝对目录。独占网关模式不注册此接口 |
| `POST` | `/heron-ai-host/workspaces/folders` | 提交 `{ id, add, remove? }` 增减用户追加目录。独占网关模式不注册此接口 |

`source` 匹配 `^[a-z0-9][a-z0-9-]{0,63}$`，各来源互不影响。工作区来源的推送频率、图标及业务会话的展示策略由贡献方维护。

```ts
type Candidate = {
  id: string            // 来源内唯一且稳定
  name: string          // 显示名
  ready: boolean        // false 不注册
  projectFile?: string  // 绝对路径，必须位于首个根目录内
  roots: { label: string; path: string }[]   // 1–8 个已存在的绝对目录；首项是工作区目录
}
```

每次最多提交 200 个候选，超过上限时整批拒绝。跳过 `ready: false`，其余逐项检查 ID、名称、根目录和项目文件归属，失败项返回 `errors`。移除候选保留文件和历史，会话再次执行前须通过工作区准入。[多目录工作区](../guides/multi-folder-workspaces.md)说明登记、追加目录和移除规则。

### H5.2 呈现桥接（单会话侧栏）

页面就绪后通过 WebView2 发送 `heron-ai-presentation-ready`。宿主调用 `window.heronAIPresentation.request({ id, action, value })`，页面通过 `heron-ai-presentation-result` 返回原请求 `id`、`ok` 以及 `value` 或 `error`。

| `action` | `value` | 行为 |
| --- | --- | --- |
| `selection` | 无 | 返回完整视图当前 `sessionId`；没有当前会话时**创建临时会话**。不发模型请求，不改草稿 |
| `open` | `{ sessionId }` | 在目标视图打开该会话，等会话与输入框就绪后确认 |
| `capture` | 无 | 保存当前视图的选择并刷新文字草稿持久化；有内存附件或在途提交时返回 `canRelease: false` |
| `restore` | `capture` 返回的状态 | 恢复该视图的会话和草稿，不发送消息、不激活 Agent |

单会话视图在 `ready.url` 后追加 `#heron-ai-view=session`，保留认证参数。已认证页面也接受 `view=session` 查询参数。视图隐藏侧边栏，等待 `open` 指定会话，再与主视图订阅同一会话事件流。

### H5.3 主题

`--host-theme light|dark` 决定首屏主题。之后 Facade 发送 `heron-ai-theme:light|dark`，页面按宿主消息更新。用户手选主题在当前浏览器会话内优先。

嵌入式宿主可用 `SharedDesktopFontDirectory` 提供随应用发布的桌面字体，并用 `ApplyDesktopFontStyleAsync` 同步本地视图的正文设置。MAF 仅对直连回环的桌面会话提供固定字体文件；无头模式不启用，也不会读取请求指定的任意文件。

### Native Session Archive Picker

Windows 桌面 WebView 的 `/archived` 是本地命令，仅在原生宿主声明已提供归档选择器时注册。页面发出 `heron-ai-pick-archive`，原生宿主只受理自身受信来源的请求；用户确认后返回同一个请求 ID 与 Markdown 附件，取消不返回附件。页面只为发起请求时的同一会话绑定添加草稿附件，不能发送消息。普通浏览器、远端入口不注册此命令。

### H5.4 ADE Native Browser Tab

Windows Facade 仅向自己的顶层应用文档注入 `dshDesktop.nativeBrowser`（版本 1）。[Browser Tab](../../packages/dsh-web/clients/browser/) 只在存在该桥接时注册。纯 Web 会话按浏览器规则打开链接。

页签报告 CSS 视口矩形、DPR 和可见性，Facade 乘 `DPR / RenderScaling` 转为 Avalonia DIP。浮窗遮挡、窗口隐藏或最小化时隐藏原生层，单纯失焦保留显示。页签临时卸载只隐藏页面，关闭页签、主文档导航或宿主脱离时释放控制器。

站点在独立 WebView2 顶层加载，因此其 `X-Frame-Options` 和 `frame-ancestors` 不阻止该导航。访客使用 ADE Browser 专用 WebView2 数据目录，各 Tab 共享登录状态。宿主在首次导航前禁用访客 WebMessage 和宿主对象，仅允许无 URL 凭据的 HTTP(S) 顶层导航，排除应用自身的源。用户发起的有效弹窗链接在当前 Tab 导航。桥接状态只返回 URL、标题、加载、历史能力及错误。

Windows 的 `Ctrl+W` 由获得焦点的 WebView2 控制器接收，包括焦点在隔离的预览 iframe 或原生浏览器内时。宿主只向受信顶层文档发送关闭请求，不向访客页面注入快捷键脚本。请求通过 `dshDesktop.nativeBrowser.subscribeCloseTab` 传送：`null` 表示按工作台焦点定位，访客 ID 只匹配仍可见且处于活动状态的对应页签，不回退关闭其他页签。关闭沿用工作台关闭服务与未保存草稿确认；前景弹窗不受此请求影响，长按不连续关闭页签。

## H6 Multi-Window and Lifecycle

会话分叉保留源会话的仅可查看或工作区内修改权限。本机直接发起分叉时，兼容模型可沿用源会话当前已确认的完全权限；远程、转发或网关请求不能复制这项授权，完全权限的源会话在这些请求下分叉为仅可查看。临时远程授权和全局默认值均不参与分叉。

宿主主视图（`#heron-ai-view=hosted`）隐藏 Web 侧栏，保留工作区控制器。呈现桥发送有序会话目录、工作区归属、显示偏好和可用操作，宿主在本地投影列表与搜索结果。命令和偏好写回仍由工作区控制器处理。独立 Web 保留侧栏。工作区拖动只在同层生效，会话拖动限于同一列表和同一置顶分区，排序保留被过滤的成员。

桌面 `AIChatWorkspace` 使用 `#heron-ai-view=dock`：同样隐藏 Web 侧栏并保留工作区控制器，但不挂载 DSH Docking，也不注册会话头上的抽屉开关。对话留在该 WebView；页面把 `openTab` / `openFile` 以 `heron-ai-dock-open` 交给宿主。`ClientFramework.Desktop.AI` 的 `AINativeDock` 用底边选中线 Tab 承载对话和工具 Tab。对话与其他 Tab 一样可在 Pane 内重排、与其他 Tab 同栏、拖到边缘分栏、拖出成独立窗口；关闭后可用 Pane 上的新建入口加回。新建菜单使用原生弹窗覆盖 WebView，保留当前标签的内容和可见性。关闭浮动窗后 Tab 回到主停靠树。尚未原生化的 Tab 以 `#heron-ai-view=tab` 的单 Tab WebView 打开。原生布局写在宿主本地 `native-dock-layout.v1.json`。独立浏览器、Remote 与单会话侧栏继续使用原来的 hosted / session 视图和 DSH 工作台。

原生 Dock 按会话 ID 打开标签。不同会话可同时打开，重复打开同一会话会选中已有标签，保留所在分栏和顺序。关闭当前会话标签时优先选中同栏剩余会话，关闭标签不归档会话。布局保存各栏的标签顺序、选中项和主会话。宿主在 WebView 导航完成且页面报告就绪后才同步会话，已归档或删除的会话从标签栏移除。

同栏会话复用主 WebView，已访问的会话在标签关闭前保留输入状态。其他分栏同时可见的会话各用独立 WebView。关闭最后一个会话标签后，主页面仍在后台为工作区侧栏提供服务，重新打开同一会话也会恢复标签。

桌面「文件」根 Tab 使用共享 `WorkspaceFileTree`。原生文件树只读取当前会话已授权的根目录，枚举和写操作继续使用本机会话鉴权的 `/api/sidebar` 文件接口；删除仍需确认。对话通过桌面桥报告会话选择和接收文件引用。Remote 的 Web 文件树、上传和下载不受此替换影响。

桌面打开工作区文件也使用原生标签：Markdown 复用 `RenderAsEdit`（渲染编辑、源码切换），代码和配置复用 `TextCanvas`，图片在 Avalonia 中预览（动图显示首帧，超出静态 SVG 支持范围时打开源码）。普通二进制显示文件头，大文本按页只读。对话标签和已打开标签菜单随当前会话更新 Provider 图标，未选择会话或没有匹配图标时显示 Fluent 对话气泡。Windows 终端页签、新建菜单和 Shell 选择器显示对应程序的原生图标，Git Bash 从 Git 启动器读取图标。其余 Dock 标签、文件标题和新建菜单使用 16 DIP Fluent Regular 图标，文件按类型区分。项目树保留彩色文件图标。桌面 Dock 的 Ctrl+W（macOS 原生面板为 ⌘W）与标签关闭按钮共用未保存确认。文件内容通过现有会话作用域的 `fs.read`、`fs.readPage` 或 `fs.download` 读取；`fs.write` 保留工作区权限、时间戳冲突校验及编码约定。Markdown 文档不自动加载远程资源。Remote 的文件标签仍为 WebUI。

桌面 `+ → 终端` 和终端内的「新建终端」每次创建独立的原生本机终端标签，不需要 AI 会话。打开后自动启动已安装的 Shell（如 PowerShell、Git Bash 或命令提示符），工作目录为当前会话工作区；切换会话或工作区时，不在新工作区内的终端改到该工作区根目录并重启。用户仍可改选 Shell 或启动目录。标签显示所选 Shell，布局恢复 Shell 与仍位于当前工作区内的目录，并自动运行进程。进程以桌面用户身份执行，环境不继承 AI 令牌或会话授权；Git Bash 使用内嵌 PTY 并保留启动目录。屏幕不执行 OSC 剪贴板和外链操作。切标签或拖拽不会重启进程，关闭标签或宿主释放 PTY。Remote 保留原有会话终端及其权限门槛。

本机终端支持拖选、双击选词和三击选行。复制跨行内容时，自动折行会接回原文，显式换行会保留。选区随输出进入回滚缓冲区，清屏或切换屏幕时取消。选中后按 `Ctrl+C`、`Ctrl+Insert` 或 `Ctrl+Shift+C` 复制选区并取消选择，按 `Esc` 只取消选择。没有选区时，`Ctrl+C` 发送给终端进程，`Ctrl+Shift+C` 复制全部输出。

桌面「更改」中的「Git 更改」和「历史图」共用仓库选择器、文件树和宿主提供的差异视图。已暂存文件比较 HEAD 与暂存区，未暂存文件比较暂存区与工作区。同一文件可同时出现在两组。历史图复用 SourceControl 的提交图和详情布局。同一工作区内切换会话时，Git 视图保留仓库、分支筛选、搜索、滚动位置和提交详情，后续请求使用新会话。切换工作区或仓库时取消旧请求并重新加载。手动刷新会重新读取当前仓库。

本机会话通过 `git.repositories` 枚举工作区主仓和已初始化的子模块。`repoRoot` 使用工作区相对路径。按层核对 `.gitmodules` 声明和索引中的 gitlink。使用 `.git` 文件的子模块只允许读取，每次请求都校验它指向父仓元数据的 `modules` 下对应目录，且 `core.worktree` 指回该子模块。桌面 Git 视图不提供写入动作。

「本轮文件」是原生视图，以本机会话为作用域读取 `/api/sidebar/file-activity/{sessionID}`，从运行时的会话记录投影读取、写入、编辑及已记录的补丁，不解析对话 WebView，也不重新读取磁盘文件。列表只返回摘要，预览按操作 ID 加载；切换会话丢弃旧请求。已结束回合中未完成的工具不显示为运行中。Remote 继续使用完整 Web 更改页。

桌面「任务管理」的「总览」按侧栏顺序为每个 Fleet 显示一条泳道。切换当前会话不改变总览范围。本机接口 `/api/sidebar/fleet-overview` 只返回已注册工作区内可见的主会话、成员及其进行中和近期任务摘要。冷会话从目录索引读取，跳过分叉继承的回合。组内同一投递的收发记录只展示一次，组员关系和引用不会产生发送连线。查看任务详情时使用记录所属会话及其原始节点 ID。

「阶段」「节点图」和「树形列表」跟随当前会话，展示子 Agent 和 Fleet 消息。`/api/sidebar/orchestration/{sessionID}` 沿用本机与工作区权限校验，投影嵌套编排、排队中的消息、收发记录及代查路径。仅引用会话不会创建任务。子 Agent 的运行状态跟随所属回合，异步消息的状态由收件方的回执更新。发送方结束回合后，已接收的消息仍可排队或执行。摘要数量和长度有上限，详情按节点 ID 读取，消息节点可打开对方会话。面板不创建或调度任务，Remote 保留原有 Web 子任务面板。

任务搜索及来源、状态筛选只作用于已加载的摘要；编排图和列表都保留匹配节点的完整上级链路，不带入无关兄弟节点。筛选时展开匹配链路，清除筛选后恢复原有折叠状态；替换列表项时，行模板允许虚拟化容器暂时没有数据。实时更新不重置手动调整过的画布；主动切换会话或筛选范围可重置视图。

桌面「阶段图」复用 Pregel 阶段视图的 `DependencyGraphPanel` 和 `AutomationGraph.axaml`，与编排图、树形列表共用筛选和详情选中项。每次编排独立成组；同一编排中只连接相邻的已记录轮次，同轮任务没有依赖边，筛选隐藏某轮时不跨轮补线。子任务派发的编排嵌在该子任务内，不把互相独立的派发串成执行顺序。

「阶段」沿用 Pregel 的 Stage 标题行、Step 卡片、状态图标和并行托盘，不额外把整条多轮编排包成一张 Stage 卡；原日志按钮的位置用于打开只读详情。阶段状态以该轮的全部已记录子任务计算，不因筛选而改变。

ClientFramework.Desktop.AI 提供 `WorkspaceSidebarView`、`AISidebar` 和 `SidebarCommands`。宿主提供页面导航与可选的来源图标映射。插件启动时调用 `Attach` 订阅目录和会话状态，卸载时调用 `Detach` 释放订阅和时钟。AI 会话模板由同一框架注册到宿主提供的 Pregel 自动化实例。

原生侧栏的会话行和搜索结果保留同一个来源图标键。Codex、Cursor 和 Antigravity 的遮罩图标提供 16 DIP 的固有尺寸，可在居中的图标槽内绘制。

原生菜单使用当前视图解析的操作和权限，关闭菜单后旧选择失效。移除工作区、停止活动并归档需要逐项确认。每个确认请求只结算一次，取消或权限撤回后不执行操作。独立 Web 视图保留自己的菜单和对话框。

- 同一宿主的主视图和单会话窗口共用一个进程，通过 SSE 同步会话与运行状态，各自保留导航、草稿和附件。收起侧栏只隐藏控件，退出时统一释放。
- 查看历史只读消息与配置，发送时才启动 Agent。同一会话同时只执行一个回合。草稿由[运行时](ARCHITECTURE.md#4-数据与历史迁移)管理。
- 更新运行包时先准备并激活目标目录，再调用 `RestartAtAsync`。重启直接使用目标目录，跳过首次启动的准备回调。

## H6.1 开发入口

[本地预览](../../DEVELOPMENT.md)默认使用已构建的静态页面。桌面 [Facade](../../Facade/AIRuntime.Development.cs) 在 Debug 宿主中自动请求 HMR，其他构建读取 `<stateDir>/development.json` 的 `pluginHmr`，修改后重启 AI 生效。

`--development-hmr true` 只请求启动监听。[DevelopmentHmr](../../Runtime/Web/DevelopmentHmr.cs) 还要求 `HERON_AI_HMR_ROOT` 为包含 `scripts/watch-web.mjs` 的绝对源码目录，并能启动 Node。`ready.hmr` 表示就绪时监听器是否运行。

监听器启动时对照静态包检查源码，随后根据编译依赖重建受影响的 Web 模块，包括跨模块引用的组件、样式及延迟脚本。设置 `HERON_AI_HMR_PRODUCT` 后也监听产品清单中声明的 Web 模块和已打包的 `assets/` 文件。每个模块的 `client.js`、延迟脚本和资源共用一个修订号。GET 与 HEAD 返回同一份内容的 ETag。预加载模块和 `heron-maf-bridge` 的宿主适配逻辑都支持替换。页面保存已尝试的修订号，桥接模块重启后继续监听。

本机开发页先按启动清单加载随包脚本，再应用已保存的源码改动。开发服务器为每个模块保留最近两版带 `hmr-` 前缀的修订，已淘汰的修订返回 HTTP 410。替换已启用模块时，若新版加载或启动失败，页面会尝试恢复上一版，等源码修订号改变后再试。

本机开发页还监听 [共享控件](../../packages/dsh-web/shell-src/ui-primitives)、[停靠视图](../../packages/dsh-web/shell-src/ui-dockkit/components)、品牌字体和基础样式。更新后重新挂载界面，沿用页面的 React、会话数据、输入监听器和停靠控制器。

远程页面不读取本地改动。模块加载器自身、引导脚本、清单、共享接口、停靠引擎和 .NET 服务的改动需要重新构建并重启 AI。

## H6.2 Windows 网页交互诊断

在宿主日志搜索 `AI WebView input diagnostic`，按 `ViewId` 和 `View=workspace/session` 区分主视图和侧栏。Windows Facade 在页面加载前安装被动探针。所有构建都可通过日志级别控制采样。

| 现象 | 查看内容 |
| --- | --- |
| 页面无响应 | 默认 Information 记录安装、首次 `probe-timeout` 和 `probe-recovered`，恢复时附一次详细快照。同一视图同时只发起一次探测 |
| 页面响应但点击无效 | 复现前启用 Debug。检查 `sample` 的点击位置、元素角色与矩形、`inert`、禁用状态、`pointer-events` 和模态层。事件缺失时对照采样心跳、焦点、捕获和宿主状态 |
| 外链或登录页未打开 | 在宿主日志或调试面板按 `ViewId` 对照 `[browser]` 的点击、WebView2 新窗口、Avalonia 转发、系统交接、进程退出与备用窗口。`shell-request-accepted` 只表示系统已接收请求，授权状态以回调和连接结果为准 |

探针保留有界的事件计数与尾部记录，键盘只记元数据。排除对话、选中文本、输入值、按键内容、元素 ID 和类名、URL 与凭据。探针不修改焦点或事件处理，诊断失败不阻塞导航。

## H6.3 AI 调试面板与手动重载

调试面板分别显示请求的开关和运行时报告的状态。手动热更新请求 `POST /heron-ai-host/reload`，当前公共 Web 服务未注册该路由，Facade 收到 404 会提示不支持。要验证新运行包，先构建并激活目标目录，再重启 AI。重建 WebView 只更新视图。

## H7 安全与数据

日志记录阶段、耗时和诊断状态，认证 URL、token、用户凭据与外部身份文件从日志和版本库中排除。验证材料放在本地临时目录。宿主控制令牌通过启动参数传递；ready 回执返回连接所需的认证 URL，宿主侧日志沿用同一脱敏规则。

用户配置、会话和缓存独立于应用载荷，升级、重建与回退沿用原数据目录。

## H7.1 原生宿主

原生编辑器使用[标准 AI 运行包](../guides/build.md)。接入方用匹配版本的 SDK 和编辑器工具链编译适配器，明确提供宿主身份、工作区和主题。在编辑器中核对实际加载的目录与版本，再验证工作区、主题、会话打开和正常退出。

## H8 宿主实现检查清单

- [ ] 在目标宿主确认实际加载的 `Runtime`、产品根目录、宿主身份与版型。依赖系统运行时的构建需确认 .NET 和 ASP.NET Core 11。
- [ ] 按 H3 校验 `ready` 后直接加载 `url`。每次启动需要工作区控制的实例时生成新 `--token`，按 H5.1 更新工作区。
- [ ] 多窗口共用进程，各自保留草稿，手选主题优先。关闭 stdin 后进程正常退出。
- [ ] 状态数据独立于发布包，日志排除认证地址、令牌、凭据和对话内容。

## H9 原生自动化进程接口

[AutomationHost](../../Runtime/Automation/AutomationHost.cs) 通过 `--automation <绝对请求目录>` 读取 `request.json`。追加 `--capabilities` 查询模型、技能和 MCP，追加 `--check-mcp` 预检所需服务。正式回合写入 `prompt.txt`、`generation.json` 和指定输出文件。失败写 `error.json`。`access=ask` 时宿主按 `permission.json` 的请求写入 `permission-reply.json`。冻结证据归纳只接受 `access=none`，禁用工具。未指定模型时只从 API 渠道选择。显式指定已发现的本机 Cursor、Codex 或 ACP 路由时，由该外部 Agent 执行；`access=none` 映射为只读，`access=full` 映射为完全访问。

自动化以会话 ID、原工作区、模型和权限范围续接。桌面宿主通过 `heronAIOpenAutomationSession` 将已提交的用户和助手文本预览到 Web，`heronAICancelAutomationSession` 可取消。导入时复核版本。用户手动发送后才创建 Web 会话，原工具授权不会随历史传递。

## H10 ACP

用 `--acp --state-dir <数据目录> --workspace <工作区>` 启动 ACP v1 标准流服务。UTF-8 JSON-RPC 消息逐行传输。支持初始化、创建、列表、加载、恢复、关闭、首回合前切换模型、文本和图像输入、增量消息、工具活动、逐次审批与取消。客户端只能使用宿主已配置的 MCP 服务。ACP 只列出自己的会话，恢复时复核工作区、模型和授权范围。

### Web Calling Local Agent

非独占网关模式在模型选择器和「设置 → Agent 工具」列出已发现的 Codex、Cursor、Antigravity 和显式登记的外部 Agent。浏览器通过 `externalProtocol` 区分 `codex`、`acp` 和 `ag-ui`。外部 Agent 不接受 DSH 或自动化历史。Cursor 与 Codex 的选择器默认只列出推荐模型；搜索或关闭该过滤后才展开其余路由。

#### Local agent conversations

The local history panel groups conversations by source and working directory. Codex uses `thread/list` and `thread/turns/list`. Cursor and Antigravity use ACP `session/list` and replay user and assistant text with `session/load` only for selected sessions. The runtime checks IDs and normalized directories against a fresh listing from the selected local CLI. Only the native picker may register selected directories through the host-authenticated endpoint. Web imports require registered workspaces. An unregistered folder in the Web picker allows text preview only.

Import saves the source, native session ID, transcript and original timestamp. Repeating an import reuses the active association in that workspace. Imported chats start read-only. Listing and importing send no prompts. The saved text is for display only. New input goes to the original session with Heron's current permissions through Codex `thread/resume` and `turn/start` or ACP `session/load` and `session/prompt`. A failed resume never falls back to a new session.

#### 远程交互权限

访问边界由宿主认证（本机令牌或 TOF 与中继的机器归属校验）决定；非独占网关模式下，通过认证的本机与远程请求拥有同等的工作区与对话交互能力，不再在应用层做多级权限墙或工作区白名单裁剪。

[WebAccess](../../Runtime/Web/WebAccess.cs) 只区分独占网关模式（`GatewayOnly`）与正常宿主机模式，并负责模型凭据路由（`LocalModel` 决定走本机密钥还是模型网关，`LoginOwner` 用于共享构建机复用登录态）。

[ChatPermission](../../Runtime/Web/ChatPermission.cs) 统一处理单会话的 `read-only` / `workspace-write` / `danger-full-access` 切换、分叉和回合准入。切到完全权限需显式确认；定时任务始终不自动提权到完全权限。

#### 发现与命令

- 宿主在可信的 `--config` 文件中用 `discoverLocalAgents: false` 关闭发现。显式 `externalAgents` 条目优先于同名安装项。进程型条目提供 `id`、可执行文件绝对路径 `command` 和可选的 `args`、`env`、`model`。默认协议为 `acp`。原生 Codex 使用 `protocol: "codex"`、`args: ["app-server", "--stdio"]` 和明确的 `model`，可指定 `effort`。浏览器只能选择已登记的入口。

`/skills` 按执行器与工作区列出原生条目，选择后只填入草稿。AGY 和 Cursor 读取 ACP 的 `available_commands_update`，发送时保留开头的斜杠命令。Codex 用 `skills/list` 读取已启用技能，本机进程解析路径并附加原生输入。后台发现不启动 AGY。没有缓存时，用户打开选择器才触发探测，目录查询不发送模型消息。

#### 线程、审批和插话

Web 会话保存外部线程标识。续接失败时保留历史并报告错误。CLI 自行管理登录和工具。

- Codex 使用原生 app-server。[本机发现](../../Runtime/ACP/LocalAgents.cs)优先使用模型目录及其默认推理强度，强度缺省时用 `medium`。目录为空时使用模板模型。只读会话拒绝越权请求，工作区修改模式下由父会话接收本线程和已登记子线程的审批。插话按当前 `threadId` 和 `turnId` 发送，收到同一回合的回执才确认送达。
- Cursor 使用 ACP，未取得模型目录时使用本机发现模板的备用模型。每次新建或加载会话都从服务端选项目录解析模型值。无法唯一匹配时停止发送。审批只允许本次操作，外部进程自行执行权限策略。Cursor 路由 ID 带方括号参数，宿主可能把它改写成受限本地 ID。推荐匹配按显示名中的模型家族进行，不依赖改写后的路由 ID。
- ACP 优先使用初始化明确声明且空闲行为为 `promptRequired` 的 `_session/steering` 扩展。Antigravity ACP Server 还支持用同一会话的 `session/prompt` 追加消息。收到前一个请求的 `end_turn` 后切换到新请求的回复 ID，保持当前回合和模型。其余 Agent 在回合结束后用 `session/load` 处理队列。运行期间选中的新模型在下次加载会话时协商。只读 ACP 不借用父会话的 shell 或写权限；只读子 Agent 通过独立的工作区 MCP 读文件、列目录，不获得父 Agent 的编排工具。权限拒绝导致无正文时，向编排调用方透出拒绝原因。

#### External agent questions

Interactive local agents use the DSH question composer. The parent chat stream publishes the pending questions with a turn ID and a single-use challenge. A reply must match that chat, turn, challenge, question IDs and offered choices. Questions are separate from approvals even under full access. Cancellation, stop and server withdrawal close the live request. Replaying a transcript never reopens it.

Codex `item/tool/requestUserInput` replies use the original RPC ID. An asynchronous `agentMessage` with structured questions uses the message ID and question index. Its reply steers the current turn or continues the same native thread after completion. Plain Markdown lists and async notifications without questions remain ordinary messages.

Cursor `cursor/ask_question` maps labels back to option IDs. Antigravity uses ACP `elicitation/create` form fields. Recognized legacy choice prompts carried by `session/request_permission` also require an explicit answer. Scheduled runs and delegated external workers do not open a question composer.

#### 活动与差异展示

外部命令只保留有界、经过控制序列过滤和脱敏的命令与输出预览，以及协议明确报告的退出码，复用 `TerminalBlock`，不保存原始工具参数。审批显示在对应调用内。仅在宿主能取消对应调用时提供工具级中断；原生 CLI 整轮中断仍由会话停止执行。编排活动状态以运行时记录为准，不随父 Agent 消息生成的步骤边界提前关闭。派生子线程从父会话目录投影，不创建独立会话。

内置读文件、目录与搜索、网页访问复用 DSH 的结构化工具卡片，协议未提供的结果不推断。交互本机的图片读取通过现有会话附件入口提供有界快照，不在消息或工具参数中内联图片字节。

外部编辑提供结构化差异时，[AppliedPatch](../../Runtime/AppliedPatch.cs) 保存脱敏预览，最多 128 个差异块、49,152 个 UTF-16 码元、1,200 行。工作区内保留相对路径，工作区外只显示文件名。`DiffBlock` 展示增删、行号和统计。没有结构化数据时保留摘要。旧卡片的「查看当前 Git 差异」比较当前工作树与 `HEAD`。

Codex 和 ACP 的网页搜索、网页访问复用 API 工具的展示。仅在有明确网页标识时将搜索归为 `web_search`，普通文件搜索仍归为 `grep`。可展示查询词和上游提供的结构化来源摘要，来源地址去掉查询参数和片段。未返回详情时不生成占位结果。工具按每次调用独立计时，补充详情不重置时间，缺少开始事件时不从整轮开始时间推算。

### Web 调用 AG-UI 服务

在宿主可信的 `--config` JSON 文件中登记 HTTP Agent。下面使用示例服务和环境变量名，实际令牌由宿主进程环境提供。

```json
{
  "externalAgents": [
    {
      "id": "example-agent",
      "protocol": "ag-ui",
      "model": "example-model",
      "endpoint": "https://example.org/agent",
      "credential": "EXAMPLE_AGENT_TOKEN"
    }
  ]
}
```

每个条目须提供唯一的 `id`、模型和完整请求端点。端点只接受 HTTPS 或回环 HTTP，禁止 URL 内嵌账号、查询和片段。匿名服务可省略 `credential`。配置后宿主每次请求都从同名环境变量读取 Bearer 令牌，缺失时停止请求。HTTP Agent 不接受 `command`、`args`、`env` 或 `effort`。宿主不跟随重定向，不向浏览器返回其端点或凭据引用。

宿主向端点 POST 本轮文本，通过 `forwardedProps.model` 指定模型。每轮生成新的 `runId`，首次运行生成 `threadId` 并接受服务端分配的线程标识。后续请求沿用保存的线程标识，服务端需要自行保留上下文。已绑定的线程或当前回合标识不匹配时终止处理。

SSE 文本增量进入助手消息；`REASONING_MESSAGE_*` 和旧版 `THINKING_TEXT_MESSAGE_*` 的可见文本增量进入独立推理块，不并入正文或续接输入。开始／结束标记不产生内容，加密推理、`CUSTOM` 和 `HEARTBEAT` 不展示。工具事件只展示活动：宿主不执行远端工具、不转交本机工作区权限，也不把工具原始参数或结果写进会话。服务端须发送 `RUN_FINISHED` 或 `[DONE]` 确认成功。`RUN_ERROR` 和提前断流使回合失败。取消会断开请求，不会自动重发。运行中追加的输入可排队到下一轮，AG-UI 暂无实时插话。

#### Bundled AG-UI Adapter

随包适配器显式开启 `LocalHarness` 后，主会话通过 AG-UI 的 `RunAgentInput.tools` 声明本轮获准使用的本机工具。声明名在本轮内稳定，和远端同名工具隔离。只有匹配声明的 `TOOL_CALL_START`、同一调用 ID 的参数增量和 `TOOL_CALL_END` 才能组成客户端调用。宿主收到 `RUN_FINISHED` 且整批参数校验通过后，交给 MAF 走原有审批与执行流程。缺少结束标记、重复 ID、参数无效或服务端已经给出结果时，整批本地调用均不执行。未声明的远端调用仅作为活动，适配器可以拒绝这类调用并断开请求。

续接时，宿主将助手的 `toolCalls` 和带原始 `toolCallId` 的 `role=tool` 消息放进 `messages`。聊天正文和推理文本不触发工具，工具结果不拼入用户输入。旧文本协议的会话保留本地历史，首次继续时重新绑定服务端线程。普通 HTTP 配置默认不开启本地工具。

可信的 `IWebProduct` 通过 `WebProductContext.PublishAGUIModels` 原子替换一个渠道的本机目录；目录仅在所属随包内容启用时可用，不从在线目录、用户插件或浏览器加载可执行协议适配器。适配器可用 `Credential` 存取本机保护凭据，并在 `IAGUIProtocol` 中映射已登记端点的请求和响应。宿主保留 HTTPS／回环检查、禁用重定向、终止校验和取消机制。适配器路由、账户范围及线程绑定必须稳定；宿主不替适配器生成服务端会话 ID，不接受已绑定 ID 变化。可按协议需要在完成标志后继续读取到 EOF，晚到的错误仍使回合失败。

浏览器只能选择公开的目录项，不能覆盖端点、认证或能力。适配器的推荐项可作为新建会话的默认模型，不会在模型选择器中隐藏同渠道的其他可用模型。适配器可通过 `PickerOrder` 指定渠道内的展示顺序，通过 `AccessBadge` 在倍率位置显示文本徽标；两者都不影响路由或授权。会话选项只接受当前模型声明的开关和枚举值，本轮开始时冻结；文本附件通过输入校验后拼入本轮消息，图片拒绝。主 Agent 可在本机交互编排中按目录调度此类子 Agent，持久子任务使用相同路由的远端线程；AG-UI 不担任宿主编排主控。取消或失败不自动消费排队输入。

启用尾读时，首个完成标记启动独立的短期限；到期即关闭连接，用户取消仍优先。声明 `RequiresThreadID` 的适配器若既无已有线程也未得到远端 ID，保留已收到的回复并报告失败，不自动发送队列。工具结果的状态优先于结束标记。用量按回合汇总优先、步骤汇总次之，否则按工具调用或消息 ID 去重；有实测值时，子 Agent 的配额以实测值结算。
