---
type: architecture
covers: [Facade/HeronAI.Facade/**, Runtime/Web/**, Runtime/ACP/**, Runtime/AGUI/**, packages/dsh-web/bridge/**]
external: [AIHost/, Resources/, Web/]
---

# Heron.AI 宿主接入契约

本文定义公共 Facade、独立 App 与其他 WebView 或浏览器宿主之间的进程和页面协议。具体产品的宿主适配器消费这些接口，并在自己的交付边界维护兼容性。

### 原生会话归档选择器

Windows 桌面 WebView 的 `/archived` 是本地命令，仅在原生宿主声明已提供归档选择器时注册。页面发出 `heron-ai-pick-archive`，原生宿主只受理自身受信来源的请求；用户确认后返回同一个请求 ID 与 Markdown 附件，取消不返回附件。页面只为发起请求时的同一会话绑定添加草稿附件，不能发送消息。普通浏览器、远端入口不注册此命令。

[Heron.App](../../../../Docs/client-framework.md) 通过 `AIProductOptions.DesktopAutomation` 显式启用本地自动化。MAF 通过标准输入输出桥发送 `desktopAutomation` 请求，桌面按请求 ID 返回结果或错误。其他宿主默认关闭该能力。

## H1 基本模型

宿主负责三件事，其余全部归产品：

1. **启动进程**并传入参数；
2. **承载返回的 URL**；
3. **管理进程生命周期**。

Web 会话、模型、授权和工具由 .NET 服务持有。浏览器加载 `packages/dsh-web/clients/` 中的工作台和随包页面。`packages/dsh-web/bridge/` 把 .NET 状态快照、会话事件和审批接入原有 DSH 会话与工作区控制器。扩展边界见[随包页面和宿主服务](extensions.md#随包页面和宿主服务)。独立自动化入口见 H9。

```text
宿主                          AIHost 进程
 │  spawn + 启动参数            │
 ├─────────────────────────────►│
 │                              │ 解析参数 → 启动 Kestrel
 │  stdout 逐行 JSON            │
 │◄─────────────────────────────┤ {"event":"ready","port":..,"url":..}
 │  加载 url（WebView2 等）       │
 │                              │
 │  保持 stdin 打开              │
 ├─────────────────────────────►│
 │                              │
 │  关闭 stdin（正常退出）        │
 ├─────────────────────────────►│ 取消 → 持久化 → 退出
```

## H2 启动参数

```text
dotnet <app>/AIHost/Heron.AI.MAF.dll --web --state-dir <data> --ready-file <ready.json>
```

Windows x64 包默认由 Facade 直接启动 `AIHost/HeronAI.exe`，附带 .NET 和 ASP.NET Core 8。产品组装时可通过 AIProductOptions.WindowsRuntimeExecutable 覆盖启动文件名，托管程序集名称保持不变。其他平台或显式配置 `AIProductOptions.DotnetExecutable` 时，按上面的命令使用系统 .NET 8 与 ASP.NET Core 8。工作目录是产品根目录，用户数据放在运行包之外。

### H2.1 参数白名单（严格）

`Runtime/Web/WebSettings.cs` 解析参数。未知参数或缺值导致启动失败。

| 参数 | 语义 |
| --- | --- |
| `--state-dir <dir>` | 产品状态根，默认 `~/.heron-ai` |
| `--ready-file <file>` | 将带认证信息的 ready 事件写入宿主指定的私有文件 |
| `--workspace <dir>` | 默认 `<stateDir>/workspace`，与运行时状态隔离 |
| `--port <n>` | 绑定 127.0.0.1，0 由系统分配 |
| `--host-theme light\|dark` | 首屏主题 |
| `--server-url <url>` | 推导模型目录，JSON 的 `providerCatalogUrl` 可覆盖 |
| `--config <file>` | JSON 配置文件。相对路径以其所在目录为基准 |
| `--skills-dir <dir>` | 允许自动读取的技能目录 |
| `--mcp-config <file>` | 工作区外的可信 MCP 配置文件 |
| `--token <hex>` | 16 至 128 位十六进制宿主控制令牌，启用 H5.1 |
| `--reserved-mcp-endpoint <url>` | 可重复，按协议、主机与端口排除保留的服务，回环主机归一化 |

### H2.2 宿主身份

Web 入口还接受以下宿主参数。它们与 H2.1 的参数一样都需要显式的值。

| 参数 | 用途 |
| --- | --- |
| `--host-integration`、`--host-edition` | 标识宿主集成和版型。随包身份绑定可用它们选择首选渠道或机器身份 |
| `--local-root`、`--identity-file` | 前者提供本机身份文件的基准目录，后者显式指定身份文件并优先使用 |
| `--credential-root`、`--development-hmr` | 接受但忽略。Web 读取本机保护存储中的凭据，静态页面不使用热更新 |

宿主控制和浏览器 API 使用各自的令牌。身份文件仅由受信的[产品绑定](../guides/provider-catalog.md#身份与凭据)或产品适配器使用，在线模型目录不能指定本机文件。

## H3 就绪协议

- **stdout 是逐行 JSON**，不是纯文本；日志写 stderr。
- 宿主**等待** `{ "event": "ready", "port": ..., "url": ..., "runtime": "maf" }`，然后加载其中的 `url`。
- **不要自行拼接认证 URL。** `url` 由产品生成，含认证 query。
- `ready` 还带 `pid`、`startupMs`；若传了 `--ready-file`，同一份 JSON 也会写进该文件。

### 桌面插件工具

宿主通过 `AIProductOptions.DesktopTools` 提供工具目录和调用回调。桌面本地交互主 Agent 每轮通过 `desktopTools` 请求可用工具，按角色过滤后由 `tool_search` 延迟公开。调用使用宿主会话工作区和本轮获取的注册 ID，写工具进入审批流程。远程请求、定时任务和子 Agent 无此入口。该通道复用进程管道，独立于 MCP 和桌面自动化调度。

<a id="host-runtime-events"></a>

### H3.1 事件类型

| `event` | 载荷 | 含义 |
| --- | --- | --- |
| `ready` | `port`、`url`、`runtime`、`pid`、`startupMs`、`hmr` | 可加载页面；hmr 表示自动热更新是否开启 |
| `activity` | `busy: boolean` | Agent 或工具是否在忙（只在变化时发） |
| `turn-completed` | `sessionId`、`turnId`、`title` | 有宿主控制令牌的 Web 运行时，在非预览、非定时的成功回合保存后发送一次；不回放历史，不含回答正文 |

```json
{"event":"ready","port":51823,"pid":41200,"url":"http://127.0.0.1:51823/?...","runtime":"maf","startupMs":1830}
{"event":"activity","busy":true}
```

### H3.2 宿主的校验义务

Heron.AI 的 C# 运行时在收到 `ready` 时会做以下校验，任何一项失败都视为**启动失败**（`InvalidDataException`），宿主实现应照做或更严格：

- `port` 必须是 1–65535 的整数；
- `url` 必须可解析为绝对 URI；
- `url.Scheme == http`；
- `url.Port == port`；
- `url.UserInfo` 必须为空；
- `url.Host` 必须是 loopback。

超时建议 30 秒（当前宿主实现值）；桌面 Facade 的 UI 加载态上限是 45 秒。

### H3.3 外部浏览器与授权窗口

Windows Facade 承接页面发出的普通外链。Debug 与发布版都先打开系统浏览器。启动失败，或返回的浏览器进程在三秒内异常退出时，再打开独立 WebView。退出码零和 Chromium 的正常实例交接码 24 都视为成功交接；系统没有返回可观察进程时保持系统交接结果。交接成功仍须通过用户可见页面和授权回调确认，不能据此宣称授权已完成。

MCP OAuth 可由本机连接器页面发起，也可运行 `--mcp-login <服务名> --state-dir <数据目录>`。Web 路径由 `WebCapabilities` 通过系统默认程序打开 SDK 生成的授权地址，并启动短时回环监听器。宿主核对回调路径与 `state`，再把授权结果交给 MCP .NET SDK。授权最长等待三分钟，取消或关闭服务时结束监听。令牌保存在用户级凭据库。授权地址、凭据和回调参数不进入 Web 状态。

独立 WebView 由 AI 运行时持有，与 AI 页面共用 WebView2 profile。页面请求关闭时关闭对应窗口，AI 重启或退出时关闭其持有的外链窗口，系统浏览器由用户管理。

### H3.4 后台 WebView 内存

Windows Facade 根据 WebView 所属窗口的状态管理内存目标。窗口可见时保持 `Normal`，切换页签只更新原生布局。窗口隐藏或最小化时设为 `Low`，恢复显示时回到 `Normal`。内存回收由 WebView2 尽力执行，目标切换不承诺固定回收量。

主视图与独立会话窗的 WebView 不再按空闲时间自动销毁：窗口隐藏或最小化只把内存目标降为 `Low`，回到前台恢复 `Normal`。页面在后台保持存活，不会因宿主长时间隐藏而丢失导航、编辑器草稿或附件。诊断面板的“重建 WebView”仍可按需销毁并重建控制器，重建前通过呈现桥接保存快照、重建后先恢复再宣布就绪；该路径不重启 AI 运行时。

## H4 退出协议

**正常退出 = 关闭 stdin。**

1. 宿主关闭 stdin；
2. Web 服务取消在途调用并保存回合状态；
3. 宿主等待进程退出。

`AIProductRuntime.StopAsync` 关闭 stdin 后等待 10 秒，超时再结束进程树。Web 进程把 stdin 的 EOF 作为退出信号，忽略 stdin 中的普通文本行。

多个实例分别使用自己的 `stateDir`，运行期间独占该目录。

## H5 页面桥接

### H5.1 宿主控制接口：预设工作区

宿主直接向 sidecar 推送工作区候选，不经过页面。只有传了 `--token` 才注册；请求必须来自 loopback，并带 `Authorization: Bearer <token>`。无令牌启动时接口不存在（404），令牌错误返回 401。

| 方法 | 路径 | 语义 |
| --- | --- | --- |
| `PUT` | `/heron-ai-host/workspaces/{source}` | 以 `{ candidates: Candidate[] }` 整体替换该来源的预设；返回 `{ items, errors }` |
| `GET` | `/heron-ai-host/workspaces` | 返回当前全部项目（含普通文件夹） |
| `POST` | `/heron-ai-host/workspaces/selected` | 本机宿主提交 `{ path }` 注册选定的本地绝对目录。独占网关模式不注册此接口 |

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

产品只做通用校验（绝对路径、目录存在、项目文件归属、数量上限 200）；项目布局、引擎版本等宿主规则由宿主负责。单个候选不合格时进入 `errors`，其余照常注册。

Web 服务将候选记录存放在 `<stateDir>/maf/web/workspaces.json`，首个根目录用于工具访问。移除候选会阻止该目录下的会话继续执行，原记录和文件保留。


### H5.2 呈现桥接（单会话侧窗）

页面就绪后经 WebView2 发 `heron-ai-presentation-ready`；宿主随后调用：

```js
window.heronAIPresentation.request({ id, action, value })
```

结果通过 `heron-ai-presentation-result` 返回，含原请求 `id`、`ok`，以及 `value` 或 `error`。

| `action` | `value` | 行为 |
| --- | --- | --- |
| `selection` | 无 | 返回完整视图当前 `sessionId`；没有当前会话时**创建临时会话**。不发模型请求，不改草稿 |
| `open` | `{ sessionId }` | 在目标视图打开该会话，等会话与输入框就绪后确认 |
| `capture` | 无 | 保存当前视图的选择并刷新文字草稿持久化；有内存附件或在途提交时返回 `canRelease: false` |
| `restore` | `capture` 返回的状态 | 恢复该视图的会话和草稿，不发送消息、不激活 Agent |

单会话页面通过 `ready.url` 保留认证参数并追加片段 `#heron-ai-view=session`；已认证页面也接受 `view=session` query。

页面按 URL 模式决定是否显示侧边栏。单会话视图等待宿主经 `open` 指定会话，两端订阅同一会话的 SSE 事件流。

### H5.3 主题

- 首屏：`--host-theme light|dark`；
- 之后：Facade 发送 `heron-ai-theme:light|dark`，宿主的页面模块接收后调用通用主题机制更新呈现；
- **用户手动选过主题后，产品保留其选择**，宿主不得强行覆盖。

页面在当前浏览器会话中保存手动选择的亮暗主题。

嵌入式宿主可用 `SharedDesktopFontDirectory` 提供随应用发布的桌面字面，并用 `ApplyDesktopFontStyleAsync` 同步本地视图的正文设置。MAF 仅对直连回环的桌面会话提供固定字面文件；不会为独立运行时启用，也不会读取请求指定的任意文件。

### H5.4 ADE 原生 Browser Tab

Windows Facade 只在自己的顶层应用文档注入 `dshDesktop.nativeBrowser`（版本 1）。`packages/dsh-web/clients/browser/` 仅在提供桌面浏览器桥接时向工作台注册 Browser Tab，纯 Web 会话按链接原本的浏览器打开行为处理。Browser Tab 报告占位区的 CSS 视口矩形、DPR 和可见性，再把导航命令发给宿主。工作台浮窗在遮挡占位区时隐藏原生浏览器。Facade 用 `DPR / RenderScaling` 将 CSS 坐标转为 Avalonia DIP，并在窗口隐藏或最小化时立即隐藏原生层；窗口仍可见时，失焦不影响原生层。Tab 暂时卸载只隐藏页面，关闭 Tab、主文档导航或宿主脱离时释放控制器。

站点在独立 WebView2 顶层加载，因此其 `X-Frame-Options` 和 `frame-ancestors` 不阻止该导航。访客使用 ADE Browser 专用 WebView2 数据目录，各 Tab 共享登录状态。宿主在首次导航前禁用访客 WebMessage 和宿主对象，仅允许无 URL 凭据的 HTTP(S) 顶层导航，排除应用自身的源。用户发起的有效弹窗链接在当前 Tab 导航。桥接状态只返回 URL、标题、加载、历史能力及错误。

Windows 的 `Ctrl+W` 由获得焦点的 WebView2 控制器接收，包括焦点在隔离的预览 iframe 或原生浏览器内时。宿主只向受信顶层文档发送关闭请求，不向访客页面注入快捷键脚本。请求通过 `dshDesktop.nativeBrowser.subscribeCloseTab` 传送：`null` 表示按工作台焦点定位，访客 ID 只匹配仍可见且处于活动状态的对应页签，不回退关闭其他页签。关闭沿用工作台关闭服务与未保存草稿确认；前景弹窗不受此请求影响，长按不连续关闭页签。

## H6 多窗口与生命周期

会话分叉保留源会话的仅可查看或工作区内修改权限。本机直接发起分叉时，兼容模型可沿用源会话当前已确认的完全权限；远程、转发或网关请求不能复制这项授权，完全权限的源会话在这些请求下分叉为仅可查看。临时远程授权和全局默认值均不参与分叉。

宿主主视图（`#heron-ai-view=hosted`）隐藏 Web 侧栏，保留工作区控制器。呈现桥发送有序会话目录、工作区归属、显示偏好和可用操作，宿主在本地投影列表与搜索结果。命令和偏好写回仍由工作区控制器处理。独立 Web 保留侧栏。工作区拖动只在同层生效，会话拖动限于同一列表和同一置顶分区，排序保留被过滤的成员。

桌面 `AIChatWorkspace` 与 `Heron.App` 使用 `#heron-ai-view=dock`：同样隐藏 Web 侧栏并保留工作区控制器，但不挂载 DSH Docking，也不注册会话头上的抽屉开关。对话留在该 WebView；页面把 `openTab` / `openFile` 以 `heron-ai-dock-open` 交给宿主。`ClientFramework.Desktop.AI` 的 `AINativeDock` 用底边选中线 Tab 承载对话和工具 Tab。对话与其他 Tab 一样可在 Pane 内重排、与其他 Tab 同栏、拖到边缘分栏、拖出成独立窗口；关闭后可用 Pane 上的新建入口加回。新建菜单使用原生弹窗覆盖 WebView，保留当前标签的内容和可见性。关闭浮动窗后 Tab 回到主停靠树。尚未原生化的 Tab 以 `#heron-ai-view=tab` 的单 Tab WebView 打开。原生布局写在宿主本地 `native-dock-layout.v1.json`。独立浏览器、Remote 与单会话侧窗继续使用原来的 hosted / session 视图和 DSH 工作台。

桌面「文件」根 Tab 使用共享 `WorkspaceFileTree`；带具体路径的编辑器 Tab 保持 WebView。原生文件树只读取当前会话已授权的根目录，枚举和写操作继续使用本机会话鉴权的 `/api/sidebar` 文件接口；删除仍需确认。对话通过桌面桥报告会话选择和接收文件引用。Remote 的 Web 文件树、上传和下载不受此替换影响。

桌面打开工作区文件也使用原生标签：Markdown 复用 `RenderAsEdit`（渲染编辑、源码切换），代码和配置复用 `TextCanvas`，图片在 Avalonia 中预览（动图显示首帧，超出静态 SVG 支持范围时打开源码）。普通二进制显示文件头，大文本按页只读。对话标签和已打开标签菜单随当前会话更新 Provider 图标，未选择会话或没有匹配图标时显示 Fluent 对话气泡。其余 Dock 标签、文件标题和新建菜单使用 16 DIP Fluent Regular 图标，文件按类型、终端按 Shell 区分。项目树保留彩色文件图标。桌面 Dock 的 Ctrl+W（macOS 原生面板为 ⌘W）与标签关闭按钮共用未保存确认。文件内容通过现有会话作用域的 `fs.read`、`fs.readPage` 或 `fs.download` 读取；`fs.write` 保留工作区权限、时间戳冲突校验及编码约定。Markdown 文档不自动加载远程资源。Remote 的文件标签仍为 WebUI。

桌面 `+ → 终端` 和终端内的「新建终端」每次创建独立的原生本机终端标签，不需要 AI 会话。打开后自动启动已安装的 Shell（如 PowerShell、Git Bash 或命令提示符），工作目录为当前会话工作区；切换会话或工作区时，不在新工作区内的终端改到该工作区根目录并重启。用户仍可改选 Shell 或启动目录。标签显示所选 Shell，布局恢复 Shell 与仍位于当前工作区内的目录，并自动运行进程。进程以桌面用户身份执行，环境不继承 AI 令牌或会话授权；Git Bash 使用内嵌 PTY 并保留启动目录。屏幕不执行 OSC 剪贴板和外链操作。切标签或拖拽不会重启进程，关闭标签或宿主释放 PTY。Remote 保留原有会话终端及其权限门槛。

桌面「更改」的 Git 视角使用 SourceControl 的共享提交历史呈现，通过现有会话作用域读取拓扑、提交文件和补丁，不添加写入动作。「本轮文件」也是原生视图，以本机会话为作用域读取 `/api/sidebar/file-activity/{sessionID}`，从运行时的会话记录投影读取、写入、编辑及已记录的补丁，不解析对话 WebView，也不重新读取磁盘文件。列表只返回摘要，预览按操作 ID 加载；切换会话丢弃旧请求。已结束回合中未完成的工具不显示为运行中。Remote 继续使用完整 Web 更改页。

桌面「子任务」使用原生编排图、树形列表和只读详情，跟随当前对话会话。`/api/sidebar/orchestration/{sessionID}` 在原有本机与工作区校验下投影已记录的编排、轮次和子任务，嵌套编排挂在实际派发它的子任务下。列表只返回有界摘要，任务说明和输出按节点 ID 单独读取。只有活动回合能显示运行中；切换会话丢弃旧请求。界面不创建或调度任务，Remote 保留原有 Web 子任务面板。

子任务搜索及状态筛选只作用于已加载的摘要；编排图和列表都保留匹配节点的完整上级链路，不带入无关兄弟节点。筛选时展开匹配链路，清除筛选后恢复原有折叠状态；替换列表项时，行模板允许虚拟化容器暂时没有数据。实时更新不重置手动调整过的画布；主动切换会话或筛选范围可重置视图。

桌面「阶段图」复用 Pregel 阶段视图的 `DependencyGraphPanel` 和 `AutomationGraph.axaml`，与编排图、树形列表共用筛选和详情选中项。每次编排独立成组；同一编排中只连接相邻的已记录轮次，同轮任务没有依赖边，筛选隐藏某轮时不跨轮补线。子任务派发的编排嵌在该子任务内，不把互相独立的派发串成执行顺序。

「阶段」沿用 Pregel 的 Stage 标题行、Step 卡片、状态图标和并行托盘，不额外把整条多轮编排包成一张 Stage 卡；原日志按钮的位置用于打开只读详情。阶段状态以该轮的全部已记录子任务计算，不因筛选而改变。

ClientFramework.Desktop.AI 提供 `WorkspaceSidebarView`、`AISidebar` 和 `SidebarCommands`。宿主提供页面导航与可选的来源图标映射。插件启动时调用 `Attach` 订阅目录和会话状态，卸载时调用 `Detach` 释放订阅和时钟。AI 会话模板由同一框架注册到宿主提供的 Pregel 自动化实例。

原生侧栏的会话行和搜索结果保留同一个来源图标键。Codex、Cursor 和 Antigravity 的遮罩图标提供 16 DIP 的固有尺寸，可在居中的图标槽内绘制。

原生菜单使用当前视图解析的操作和权限，关闭菜单后旧选择失效。移除工作区、停止活动并归档需要逐项确认。每个确认请求只结算一次，取消或权限撤回后不执行操作。独立 Web 视图保留自己的菜单和对话框。

- **一个宿主的多个 WebView 共用一个 sidecar**；不得为每个窗口重复启动相同 dataRoot。
- 同一 sidecar 可同时承载完整工作区与单会话 WebView，两边同时可见、可输入。
- 会话消息和运行状态通过 Web 事件流同步；**各页面保留自己的导航、未发送草稿和附件**，不搬运或覆盖编辑器状态。
- 展开会话侧栏时完整工作区保持可用，收起时仅隐藏侧栏控件；退出时由**运行时所有者**统一释放。
- 运行时更新后需要重新初始化（`RestartAtAsync`）。调用方先准备并激活目标产物，重启直接使用该目录，不再调用首次启动的准备回调，避免重复准备或覆盖已选定的目标；不在重启过程中编译或组装。
- **浏览不等于执行**：打开或恢复历史页面只读消息与配置，不恢复 Agent、不申请会话日志写入所有权；只有发送消息才把草稿配置交给 Agent，同一会话一次只接受一个新回合。草稿与正式日志的存储边界见 [ARCHITECTURE](ARCHITECTURE.md)，宿主不得读写草稿目录。

## H6.1 开发入口

Web 入口使用构建好的静态页面，`ready.hmr` 为 false。`npm run dev` 构建并启动服务，`npm run dev:mobile` 打开窄屏布局。开发与验证命令见 [AGENTS.md](../../AGENTS.md)。

## H6.2 Windows 网页交互诊断

Windows facade 在产品页面加载前安装被动交互观察脚本，以有界缓冲保留鼠标按下、抬起、点击、拖放、捕获、滚轮、焦点及选区状态变化；键盘仅记事件元数据和计数，不采集按键内容。默认 Information 级别的输入探针仅记录安装、异常与恢复，常态探针只检查 JavaScript 能否返回，不构造 DOM 快照或写交互日志。Debug 日志级别启用后，宿主才采样读取缓冲及视图状态；该能力同时适用于 Debug 和发布构建。观察不会取消事件、改变焦点或修复页面状态。

在宿主现有日志中搜索 `AI WebView input diagnostic`，按 `ViewId` 与 `View=workspace/session` 对照主页面和侧窗。Debug 级别的 `sample` 包含事件累计计数、有限事件尾部、点击位置的元素标签/角色/矩形、`inert`、禁用状态、`pointer-events` 和模态层数量，空闲心跳也只写 Debug。`probe-timeout` 表示该视图的 JavaScript 探针未及时返回，同一异常不重复刷屏；恢复后记录 `probe-recovered`，并额外保留一次 Information 级别的详细快照。探针保持单飞，诊断失败不会阻止产品导航。只记超时不能覆盖 JavaScript 仍响应、点击却被遮挡的故障，此类复现需预先开启详细日志。

只记录白名单中的类型、布尔值和有界数字，不记录聊天或选中文本、输入值、按键内容、元素 ID/类名、URL 和凭据。原页面收到事件但命中遮罩或禁用元素时检查前端；事件缺失时结合故障时间、采样心跳及宿主状态检查输入链路，不能仅凭事件缺失归因于 C# 或 WebView2。

外链点击另有即时的 `[browser]` 诊断，同时写入宿主日志与 AI 调试面板；按 `ViewId` 对照页面点击、WebView2 原生新窗口、Avalonia 转发、系统 Shell 交接、浏览器进程退出和独立 WebView 兜底。只记录协议、布尔值、PID、耗时及错误码。`shell-request-accepted` 和 MCP 的浏览器启动器退出成功只证明系统接受了请求，不能证明授权页已经显示或 OAuth 回调已经到达；后者须以 MCP 的回调、授权结果和连接状态确认。

## H6.3 AI 调试面板与手动重载


Web 页面或运行时更新后需重建载荷并重启进程。调试面板读取宿主诊断信息，静态页面刷新只会加载当前载荷。


## H7 安全与数据

日志记录阶段、耗时和诊断状态，认证 URL、token、用户凭据与外部身份文件从日志和版本库中排除。验证材料放在本地临时目录。宿主控制令牌通过启动参数传递；ready 回执返回连接所需的认证 URL，宿主侧日志沿用同一脱敏规则。

用户配置、会话和缓存独立于应用载荷，升级、重建与回退沿用原数据目录。

## H7.1 原生宿主

原生宿主启动同一 MAF 程序，stdin、stdout 和退出沿用本契约。业务服务和部署策略由宿主维护。

## H8 宿主实现检查清单

给接入 Heron.AI 的新宿主逐条对：

- [ ] 验证 `AIHost` 载荷，依赖系统运行时的版本还需检查 .NET 与 ASP.NET Core 8
- [ ] `WorkingDirectory` = productRoot，数据写 `stateDir`，不回写发布包
- [ ] 只传 H2.1 与 H2.2 声明的参数，宿主标识与版型匹配交付配置
- [ ] 解析 stdout 的**逐行 JSON**，日志从 stderr 读
- [ ] 等 `ready` 事件，用 `url` 字段加载，不拼 URL
- [ ] 校验 port / loopback / 无 UserInfo（H3.2）
- [ ] 正常退出关闭 stdin，强杀只作兜底
- [ ] 多窗口共用一个 sidecar
- [ ] 主题切换走所属宿主包约定的消息，尊重用户手动选择
- [ ] 需要预设工作区时：每次启动生成新令牌传 `--token`，经 H5.1 推送
- [ ] 日志不含认证 URL / Token / 凭据 / 对话内容

## H9 原生自动化进程接口

通过 `--automation <绝对请求目录>` 读取 `request.json`，附加 `--capabilities` 查询模型、技能和 MCP，附加 `--check-mcp` 预检所需服务。正式回合写入 prompt.txt、generation.json 和请求指定的输出文件。失败写 error.json。使用 access=ask 时，宿主按 permission.json 的挑战写入 permission-reply.json。冻结证据归纳仅接受 access=none，禁用工具。

自动化以会话 ID、原工作区、模型和权限范围续接。桌面宿主通过 `heronAIOpenAutomationSession` 将已提交的用户和助手文本预览到 Web，`heronAICancelAutomationSession` 可取消。导入时复核版本。用户手动发送后才创建 Web 会话，原工具授权不会随历史传递。

## H10 ACP

用 `--acp --state-dir <数据目录> --workspace <工作区>` 启动 ACP v1 标准流服务。UTF-8 JSON-RPC 消息逐行传输。支持初始化、创建、列表、加载、恢复、关闭、首回合前切换模型、文本和图像输入、增量消息、工具活动、逐次审批与取消。客户端只能使用宿主已配置的 MCP 服务。ACP 只列出自己的会话，恢复时复核工作区、模型和授权范围。

### Web 调用本机 Agent

非独占网关模式在模型选择器和「设置 → Agent 工具」列出已安装的 Codex、Cursor 和显式登记的外部 Agent。浏览器通过 `externalProtocol` 区分 `codex`、`acp` 和 `ag-ui`。外部 Agent 不接受导入的历史。Cursor 与 Codex 的选择器默认只列出推荐模型；搜索或关闭该过滤后才展开其余路由。

远程请求由宿主通过 `IWebProduct.CanUseRemoteAgents` 逐次授权，默认拒绝。授权后，远程模型列表和发现进度包含目标机的 Codex 与 ACP，允许查看和操作其会话。AG-UI 仅本机可用。浏览器按模型 ID 选择已登记的 Agent，启动命令、登录和凭据保留在目标机，远程选择不会修改本机默认 Agent 或推理强度。

本机 CLI 使用自己的登录和工具。`/skills` 按当前会话的执行器与工作区显示原生条目，选择后只将指令写入草稿，不发送消息、不混入 API 技能。AGY 和 Cursor 从 ACP 的 `available_commands_update` 读取命令（未报告的技能不伪造），发送时保留斜杠指令在开头。Codex 从 `skills/list` 读取已启用技能，发送时由本机进程解析技能路径并附加原生技能输入；编排和恢复上下文不遮住原生命令。后台命令发现不启动 AGY；没有缓存时，只有用户主动打开选择器才探测，且目录查询不发送模型消息。Web 会话保存外部线程标识，续接失败会保留历史并报告错误。

外部命令只保留有界、经过控制序列过滤和脱敏的命令与输出预览，以及协议明确报告的退出码，复用 `TerminalBlock`，不保存原始工具参数。审批挑战不是独立工具调用，不额外生成时间线行。仅在宿主能取消对应调用时提供工具级中断；原生 CLI 整轮中断仍由会话停止执行。编排活动状态以运行时记录为准，不随父 Agent 消息生成的步骤边界提前关闭。派生子线程从父会话目录投影，不创建独立会话。

内置读文件、目录与搜索、网页访问复用 DSH 的结构化工具卡片，协议未提供的结果不推断。交互本机的图片读取通过现有会话附件入口提供有界快照，不在消息或工具参数中内联图片字节。

外部编辑有结构化差异时，生成有界且脱敏的 `AppliedPatch`（沿用内置补丁的 48 KiB / 1200 行上限与凭据遮盖，保留工作区相对路径，工作区外只显示文件名），在界面中复用 `DiffBlock` 展示行级增删、行号与变更统计；缺少差异数据时不推断改动内容。历史旧摘要编辑卡片的「查看当前 Git 差异」比较该文件当前工作树与 `HEAD`，不冒充历史调用的逐次补丁。

Codex 和 ACP 的网页搜索、网页访问复用 API 工具的展示。仅在有明确网页标识时将搜索归为 `web_search`，普通文件搜索仍归为 `grep`。可展示查询词和上游提供的结构化来源摘要，来源地址去掉查询参数和片段。未返回详情时不生成占位结果。工具按每次调用独立计时，补充详情不重置时间，缺少开始事件时不从整轮开始时间推算。

- Codex 使用原生 app-server，默认模型为 `gpt-6-luna`，推理强度为 `low`。只读会话拒绝越权请求，工作区修改模式下由当前父会话接收本线程和已登记子线程的审批。插话按当前 threadId 和 turnId 发送，收到同一回合的回执才确认送达。
- Cursor 使用 ACP，默认选择 `grok-4.7`。每次新建或加载会话都从服务端选项目录解析模型值。无法唯一匹配时停止发送。审批只允许本次操作，外部进程自行执行权限策略。Cursor 路由 ID 带方括号参数，宿主可能把它改写成受限本地 ID；推荐匹配按显示名中的模型家族进行，不依赖改写后的路由 ID。
- ACP 优先使用初始化明确声明且空闲行为为 `promptRequired` 的 `_session/steering` 扩展。Antigravity ACP Server 还支持用同一会话的 `session/prompt` 追加消息。收到前一个请求的 `end_turn` 后切换到新请求的回复 ID，保持当前回合和模型。其余 Agent 在回合结束后用 `session/load` 处理队列。运行期间选中的新模型在下次加载会话时协商。只读 ACP 不借用父会话的 shell 或写权限；只读子 Agent 通过独立的工作区 MCP 读文件、列目录，不获得父 Agent 的编排工具。权限拒绝导致无正文时，向编排调用方透出拒绝原因。
- 宿主在可信的 `--config` 文件中用 `discoverLocalAgents: false` 关闭发现。显式 `externalAgents` 条目优先于同名安装项。进程型条目提供 `id`、可执行文件绝对路径 `command` 和可选的 `args`、`env`、`model`。默认协议为 `acp`。原生 Codex 使用 `protocol: "codex"`、`args: ["app-server", "--stdio"]` 和明确的 `model`，可指定 `effort`。浏览器只能选择已登记的入口。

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

#### 随包 AG-UI 适配器

可信的 `IWebProduct` 通过 `WebProductContext.PublishAGUIModels` 原子替换一个渠道的本机目录；目录仅在所属随包内容启用时可用，不从在线目录、用户插件或浏览器加载可执行协议适配器。适配器可用 `Credential` 存取本机保护凭据，并在 `IAGUIProtocol` 中映射已登记端点的请求和响应。宿主保留 HTTPS／回环检查、禁用重定向、终止校验和取消机制。适配器路由、账户范围及线程绑定必须稳定；宿主不替适配器生成服务端会话 ID，不接受已绑定 ID 变化。可按协议需要在完成标志后继续读取到 EOF，晚到的错误仍使回合失败。

浏览器只能选择公开的目录项，不能覆盖端点、认证或能力。适配器的推荐项可作为新建会话的默认模型，不会在模型选择器中隐藏同渠道的其他可用模型。适配器可通过 `PickerOrder` 指定渠道内的展示顺序，通过 `AccessBadge` 在倍率位置显示文本徽标；两者都不影响路由或授权。会话选项只接受当前模型声明的开关和枚举值，本轮开始时冻结；文本附件通过输入校验后拼入本轮消息，图片拒绝。主 Agent 可在本机交互编排中按目录调度此类子 Agent，持久子任务使用相同路由的远端线程；AG-UI 本身不运行宿主编排或本机工具。取消或失败不自动消费排队输入。

启用尾读时，首个完成标记启动独立的短期限；到期即关闭连接，用户取消仍优先。声明 `RequiresThreadID` 的适配器若既无已有线程也未得到远端 ID，保留已收到的回复并报告失败，不自动发送队列。工具结果的状态优先于结束标记。用量按回合汇总优先、步骤汇总次之，否则按工具调用或消息 ID 去重；有实测值时，子 Agent 的配额以实测值结算。
