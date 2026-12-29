---
type: architecture
covers: [Source/ClientControls/Controls/**, Examples/ClientControls/Gallery/**, Examples/ClientControls/Gallery.Plugin/**, Source/ClientControls/Syntax.Native/**]
---

<a id="clientcontrols-与控件-gallery"></a>

# ClientControls 与控件 Gallery

`Heron.ClientControls` 承载通用 Avalonia 控件、颜色 Token、语义样式以及自动化工作台的通用布局样式。控件库保持严格的单向依赖：不引用任何产品宿主、业务插件、Pregel 自动化引擎或服务端工程；品牌标识、业务图标、登录状态、页面导航与桌面通知服务均由宿主应用提供。

源码位于 `Source/ClientControls/Controls`，程序集、命名空间与 NuGet 包名统一为 `Heron.ClientControls`。主资源入口为 `Themes/Controls.axaml`，语义样式入口为 `Themes/HeronTheme.axaml`。所有颜色 Token 与组件样式均通过动态资源（`DynamicResource`）同时支持浅色（Light）与深色（Dark）两套主题变体，接入方直接使用语义资源键，无需复制主题定义。

## 语义样式与控件契约

- **双主题对称与 Accent 映射**：
  - `Light` 与 `Dark` 主题字典声明完全一致的资源键集合，每个语义画刷在两套主题下均支持动态资源绑定。
  - 输入框焦点边框（`TextBoxFocusBorderBrush`）、文本选区背景（`TextBoxSelectionBackground`）与 Tab 选中指示条（`TabItemLinePipeSelectedBackground`）均绑定到当前主题的 `AccentBrush`，在运行时切换明暗主题后自动同步更新。
- **文本语义分级**：
  - 8 种文本角色类（`textPageTitle`、`textSectionTitle`、`textBody`、`textFieldLabel`、`textSecondary`、`textMeta`、`textValue`、`textCode`）同时支持 `TextBlock` 与 `SelectableTextBlock`，字号不小于 11，且不使用 `Light` 字重以保证跨屏可读性。
  - 普通数据字段使用 `textValue`，继承宿主的界面字体。代码、命令与日志使用 `textCode`，由 `CodeFonts.Mono` 统一选择等宽字体，Windows 首选 Consolas，macOS 首选 IBM Plex Mono。`TextBox.textCode` 只设置字体，保留输入框原有排版。
- **按钮角色与模板呈现层覆盖**：
  - `IconButton` 的短类名（`primary`、`success`、`secondary`、`quiet`、`danger`、`pause`、`link`）与完整按钮角色类（`buttonPrimary` 等）语义等价；主操作（`primary`）与成功操作（`success`）统一使用 `FgOnAccentBrush` 作为前景色。
  - Semi.Avalonia 会在按钮模板内部的 `ContentPresenter`（`PART_ContentPresenter`）上覆盖悬停与按下背景，因此 `buttonPrimary` 同时覆盖外层按钮与内层呈现器：悬停时使用 `ButtonPrimaryHoverBrush`，按下时使用 `ButtonPrimaryPressedBrush`，前景始终保持 `FgOnAccentBrush`。
  - 内容按钮、`IconButton` 与窗口标题栏按钮在禁用态（`IsEnabled = false`）下保持不透明（`Opacity = 1`），通过禁用语义画刷（`ButtonDisabledBrush`、`TextDisabledBrush`）表达状态；`link` 与 `flat` 变体禁用时保持透明背景与透明边框。键盘焦点统一使用 2px 的 `BorderFocusBrush` 描边。
- **加载态（Loading）防抖与宽度保持**：
  - `IconButton` 进入 `IsLoading = true` 时保留进入前的最小宽度（防止按钮文案切换引发相邻布局抖动），显示加载指示器与可选的 `LoadingText`，并拦截重复的 `Click` 与 `Command` 触发。
  - 普通 `Button` 可附加 `isLoading` 样式类禁用交互并高亮加载边框。
- **无障碍名称（Accessibility）回退链**：
  - `IconButton`、`TitleBarButton`、`StatusBadge`、`MenuCardItem`、`Avatar` 与 `ConfirmDialog` 自动从自身可见标签、首字母、标题或 `ToolTip` 推导默认的 `AutomationProperties.Name`，并在来源属性变化时自动同步；当调用方显式设置了 `AutomationProperties.Name`（含数据绑定）时，始终以显式值为准。
  - `ToastCard`（`PART_CloseButton`）与 `ModalDialog`（`PART_Close`）的关闭按钮自带可独立识别的无障碍名称。

<a id="render-as-edit"></a>

## 原生 Markdown 编辑（RenderAsEdit）

`Heron.ClientControls.Text.RenderAsEdit` 基于 AvaloniaEdit 和 Markdig，不使用 WebView。`Text` 可双向绑定；渲染、源码共用同一份文档、光标和撤销历史，切换 `ShowSource` 不改写原文，也不改变换行符。`IsReadOnly` 同时约束文字与表格编辑。需要把 YAML 作为文档顶部区块呈现时，显式启用 `ShowYamlFrontMatter`。`Compact` 为窄栏减少留白。列数规整的 Markdown 表格（首尾竖线可省略）在原生网格中编辑，列宽不足时仅表格横向滚动；单元格修改保留原有分隔符和单元格留白。未投影的语法仍可在源码模式查看。

表格遵循分隔行的左／中／右列对齐；宿主可用 `ShowSourceLineNumbers` 控制源码行号。控件不会自行访问文件、网络或打开链接。图片由宿主按需提供 `ImageResolver`，返回的 Bitmap 归控件管理；不提供解析器时只显示占位。保存、查找 UI、文件策略和业务状态由宿主管理；保存前可调用 `CommitPendingEdit()` 合并仍在编辑的表格单元格。桌面控件 Gallery 的「Markdown」页提供渲染、源码和只读切换的样例。

会话等长只读内容可通过 `SetReadOnlyDocument(text, sectionOffsets)` 装入一个编辑器。各段在换行处独立解析，未闭合的代码围栏不会影响后续段；选择和复制仍使用同一个原文坐标系，可以跨段。替换文档时重置选择和滚动。只读表格随可见行创建，不保留已经滚出视口的网格。

GitHub 风格的 `> [!NOTE]`、`TIP`、`IMPORTANT`、`WARNING`、`CAUTION` 显示紧凑直角提示标题、Fluent 图标与主题语义色，不改写 Markdown。`![Codex](heron-icon:Codex)` 等引用内置 AI 工具图集，不访问文件或网络。图片按可用宽度等比缩小、不放大，用替代文本作无障碍名称和失败占位。宿主可用 `MediaResolver` 提供位图或矢量 `DrawingImage`，旧的 `ImageResolver` 仍可用。

`MarkdownSvg.Load` 将宿主已授权的流转换为原生静态矢量，支持 `viewBox`、分组、路径、矩形、圆、椭圆、线段和纯色填充／描边。它不是完整 SVG 引擎：拒绝脚本、事件属性、外部引用、DTD、CSS、渐变、滤镜及未支持的属性或节点，不执行内联 HTML，也不负责打开文件。

围栏代码在正文中原位编辑，不新建第二个编辑器。原生块头显示语言和 `⋯` 操作，语言可就地更改，操作菜单可复制不含围栏的代码；只读时不提供语言修改或编辑。渲染模式下光标在代码正文，按 `Ctrl+A`／`Cmd+A` 先选代码，再按一次选整篇文档。更改语言只改围栏首行的语言标识，保留围栏字符、额外参数和换行，并与正文共用撤销历史。未知语言可保留原标识并按纯文本显示。

围栏与 `TextCanvas` 文件编辑共用[语法分词和主题映射](#shared-syntax)。

编辑模式下，光标所在行临时显示 ATX 标题、列表、强调、行内代码及链接的语法标记。移开光标恢复渲染，移动光标不改原文、不产生撤销步骤；只读时不揭示语法。任务列表 `- [ ]`／`- [x]` 使用原生复选框，切换只修改方括号里的状态字符，可撤销；只读时不可切换。

<a id="mermaid"></a>

### Mermaid 图表

独立且闭合的 `mermaid` 围栏默认显示原生图表。目前支持 `graph`／`flowchart` 和 `stateDiagram`／`stateDiagram-v2`。Mermaider 提供语法解析与布局坐标，Heron 用 Avalonia 绘制节点、连线、标签和分组，不生成或加载 SVG、HTML，不执行回调，不联网；标签按纯文本显示，图色跟随应用主题，不应用文档内联样式。大图在块内滚动。解析失败、超出预览限制或不支持的图类型显示提示，原文始终保留。

「编辑图表」就地展开该围栏的原文，使用同一份 Markdown、光标和撤销栈；「预览图表」回到画布。只读文档可在块内查看源码，但不允许写入。查找定位到图表原文会自动展开当前围栏。没有闭合的围栏或嵌套围栏继续按普通代码块显示。

短说明、发版摘要等只读内容仍可使用轻量的 `SelectableMarkdownTextBlock`。脑图节点、会话消息的持久化与列表布局不属于共用编辑器。

Windows UI Automation 通过文档的 `ValuePattern` 读取 Markdown 原文；可编辑时整篇替换进入同一撤销栈，只读或禁用时拒绝写入。可编辑表格单元格提供 `InvokePattern` 进入原位编辑，只读表格不提供编辑动作。此接口不提供 UIA `TextPattern` 范围操作。

<a id="shared-syntax"></a>

## 共享语法着色

`Source/ClientControls/Syntax.Native` 是独立的 Rust Tree-sitter 库。它只接收语言和源码，输出按原始文本定位的有序、互不重叠的 UTF-16 半开区间和语法类别，不访问文件、不返回颜色、不依赖 UI 或产品。路径识别只读取传入字符串。同一份源码可作为 Rust 库直接引用，也可经 `heron_syntax` C ABI 供 .NET 调用；ABI v1 用固定宽度的区间字段和明确的分配／释放接口。

`TextCanvas`（通过 `SyntaxFileName` 声明语法文件或扩展名）与 `RenderAsEdit` 的围栏在原生库可用时使用同一语法后端（公开入口 `TextSyntax`）和 Heron 主题角色；AvaloniaEdit 基础模板由 `Themes/Controls.axaml` 统一引入，调用方无需逐控件合并 `Base.xaml`。C# 保有文档与撤销历史；AvaloniaEdit 负责文字布局、输入与绘制。分词在后台进行，编辑、替换 `Document` 或离开控件后过期结果不再应用，Markdown 只为进入视口的代码块发起分词。切换主题不重新分词。原生库不可用、语言不支持或文本超出限制时，有现成托管语法定义则使用它，否则保留纯文本。宿主可以继续使用自己的配色；例如源码差异视图可通过 `TextSyntax` 复用同一份 `heron_syntax` 原生库并保留原有的主题和差异标记。

源码构建可加 `-p:HeronBuildNativeSyntax=true` 开启 Cargo 编译；可用 `-p:HeronSyntaxCargo="cargo +stable"` 选择本机工具链。启用时原生库随对应 RID 的构建或发布输出；打包时进入 `runtimes/<rid>/native/`。未启用时普通 .NET 构建和包不要求 Rust。验证原生路径时设置 `HERON_REQUIRE_NATIVE_SYNTAX=1`，缺少兼容库即测试失败。

## 图画布

`GraphViewport` 统一绘图坐标、缩放、拖动平移和点选。自绘内容与原生子控件使用同一变换，控件内部的按钮保留自己的点击行为。颜色跟随实际主题。

`NodeGraphCanvas` 接收原生节点及以节点下标为端点的连线。`LayeredGraphLayout` 将无环依赖从左向右分层，同一层及不同连通分量的节点互不重叠，布局相同时按声明顺序排布。带回路的历史图也应能完成布局。条件边与普通边分别绘制，选中节点时突出与它直接相连的边。

实时更新的宿主可显式启用 `PreserveViewportOnUpdate`：替换图和改变图的范围时保留手动缩放及平移；仍在适应模式时按新范围调整。切换数据上下文可显式调用 `ResetView()`；默认宿主行为不变。

`GraphRowPacking.Pack` 是分层布局共用的单轴避让算法。传入按需保留的节点顺序、期望中心、实际尺寸和最小间距；它移动有碰撞的区间，保留顺序并满足最小间距，无碰撞时保留期望位置。调用方可用子树尺寸代替单节点尺寸。

## 窗口外壳控件

`Chrome/` 目录提供拼装宿主主窗口所需的通用外壳控件，样式定义在 `Themes/Chrome.axaml` 并随 `HeronTheme.axaml` 一并加载：

- **控件组成**：标题栏按钮（`TitleBarButton`，支持胶囊态与纯图标态 `iconOnly`，在标题栏按下时不触发窗口拖拽）、三态主题切换菜单（`ThemeModeFlyout`）、头像控件（`Avatar`，支持位图或首字母缩写）、弹出卡片（`PopupCard`）、菜单卡片项（`MenuCardItem`）以及带呼吸光点的状态徽标（`StatusBadge`）。
- **窗口内弹出菜单**：账号菜单使用 `PopupCard`，主题菜单使用 `ThemeModeFlyout`。这两个菜单、`ComboBox.workspaceDropDown` 的模板弹层和 `ListBox.workspaceFileTree` 的右键菜单使用窗口内 overlay，避免 Windows 原生弹窗在圆角外显示黑框。Dock 新建菜单和拖放提示使用原生 Popup 覆盖 WebView。新建菜单的 `PopupCard` 在 Windows 上按缩放后的圆角边界裁剪弹窗，命中区域与卡片一致。见 [ShellWindow](client-framework.md#shell-window)。
- **三态主题菜单初始化时机**：菜单项集合必须在菜单呈现器创建前完成初始化，并在每次打开时刷新宿主自定义文案与当前勾选态；若延迟到 `Opening` 事件才首次填充集合，Avalonia 的菜单呈现器会绑定到初始空集合而弹出空白菜单。

<a id="workspace-tabs"></a>

## 工作区标签条

`WorkspaceTabStrip` 管理标签顺序、选中状态和横向滚动。宿主管理页面内容、关闭后的邻项选择以及双击动作。拖动时只移动标签头，选中项沿用同一个标签对象，页面仍由宿主保留。工作区可以据此重排标签，同时让远程桌面等原生内容留在原位置。

拖动时标签即时重排。指针释放、捕获丢失或取消后，发生过重排的操作只通知一次顺序变化，便于宿主保存最终顺序。关闭按钮保留独立操作，点击它不会选中或拖动标签。

`WorkspaceHeaderTab` 和 `WorkspaceHeaderTabStrip` 是 Source Control 和桌面 AI Dock 共用的底边高亮标签与标签条。标签条默认不接管拖动；宿主可独立启用同栏重排和外部停靠手势。启用外部停靠后，水平或垂直拖动都能启动手势，正常释放才向宿主报告落点；宿主决定合并、分栏或撕出。只有桌面 AI 启用外部停靠，Source Control 保持关闭。不改变原 `WorkspaceTab` 的顶边高亮样式。

桌面 AI 的标签条启用 `CompressTabs`：只在 `+` 按钮之外的可用宽度中分配标签，优先保留当前标签的标题和关闭按钮，较窄的后台标签逐步缩为图标；最小宽度仍放不下时才横向滚动。有压缩或溢出时，`+` 菜单同时列出当前栏中已打开的标签。按住后台标签准备拖拽时，先保留原有宽度，释放后才把宽度优先给新的当前标签。分栏和撕出通过拖拽完成。Source Control 不启用压缩。

`DockTree` 管理通用标签 ID 的停靠树、分栏及浮动布局。重排保留选中项，移动标签不会复制或丢失标签。页面内容、独立窗口及布局存储由宿主管理。

停靠预览在目标 Pane 的本地坐标系内计算和绘制，不覆盖相邻窗格。边缘命中与落位范围分别计算；分栏预览与实际分栏共用分隔条宽度，标签栏上的重排不画内容区预览。

`DockLayoutPanel` 只按停靠树更新同一窗口内的 Pane 矩形。分栏、调整分隔条和裁掉空栏，不重新挂载仍属于同一窗口的 Pane。

<a id="workspace-file-tree"></a>

## 工作区文件树

`WorkspaceFileTree` 源于 HeronSourceControl 的项目面板。共享虚拟列表、行布局、图标和原生右键菜单样式；宿主提供根目录、枚举、文件打开、状态色和菜单命令。只枚举已展开的目录，更新根目录后丢弃上一轮读取结果。右键选中实际点击的行，不执行行的打开命令。

<a id="git-history"></a>

## Git 提交历史

`GitHistoryLayout` 将 SourceControl 的拓扑线、提交行和提交详情布局共享给桌面 AI。`GitHistoryGraph` 从子提交在前的拓扑序及父提交关系计算泳道；每条入线接到对应提交，合并提交保留各父提交的出线。数据和命令仍由宿主提供。当前工作区不是 Git 仓库时，历史页只保留空状态和刷新，不显示提交搜索、分支选择或详情分栏。

<a id="side-peek"></a>

## 侧边浮层（SidePeek）

`Overlays/SidePeek` 是嵌在页面根面板最后一个子节点上的**非模态**侧边浮层：贴右缘滑入，背景页面保持可交互（模板根不铺背景，不拦截命中测试），`ZIndex` 抬高层级。控件负责外壳、宽度策略、滑入滑出与调宽手柄；内容、头部自定义操作与业务数据由调用方提供。样式定义在 `Themes/SidePeek.axaml`，随 `Themes/Controls.axaml` 一并加载。

- **开合时序**：`IsOpen` 双向绑定，另提供 `Open()` 与 `Close(bool animate = true)`。滑入前先把面板摆到裁剪容器之外再恢复 `Transitions`，避免首帧闪入。`Closing` 在开始关闭时立即触发，供调用方取消进行中的加载；`Closed` 在面板真正隐藏后触发，是释放内容的时机。滑出动画期间重新 `Open()` 会作废上一次的收尾；在滑出途中调用 `Close(animate: false)` 会立即收尾。
- **宽度策略**：`PaneWidth` 为 `NaN` 时取宿主宽度的一半；否则以调用方给定的宽度优先，并夹到 `[Min(最小宽度, 可用宽度), Bounds.Width - ReservedHostWidth]`。`ReservedHostWidth` 是留给背景页面的宽度，宿主变窄时浮层随之收缩。拖拽或方向键改宽度后，回写 `PaneWidth` 为夹取后的实际值。
- **调宽手柄**：左缘手柄可用指针拖拽（按下即捕获指针并加 `dragging` 类），也可聚焦后用左右方向键按 24px 步进；`IsResizable = false` 时隐藏手柄。手柄与关闭按钮自带可独立识别的无障碍名称。
- **状态面板**：`StatusMessage` 非空时在内容区叠加居中的状态面板，`IsBusy` 控制其中的不确定进度条；两者都由调用方写入，控件不推断加载状态。
- **键盘**：焦点在浮层内按 Esc 关闭。控件不接管全局 Esc，非模态语义下不抢背景页面的按键。

## Gallery 边界

`Examples/ClientControls/Gallery` 是独立可运行的控件工作台，仅依赖 `Heron.ClientControls` 与公共 UI 包，不引用任何宿主应用源码或插件 SDK：

- **按需实例化与内存隔离**：工作台按两级 Tab 组织，切换分类时仅创建当前展示页；离开 Toast 演示页时自动清理已弹出的通知。唯一的综合布局演示页为纯内存驱动的自动化工作台 Mock，不加载真实脚本、参数编辑器、插件或自动化引擎。
- **双形态交付（独立应用 + 插件包）**：
  - 本地直接启动独立 Gallery（输出至 `Binaries/Heron/Gallery/`）：
    ```powershell
    dotnet run --project Examples/ClientControls/Gallery --configuration Debug
    ```
  - 同一套页面源码同时编译为客户端插件 `heron.gallery`（`Examples/ClientControls/Gallery.Plugin`，输出至 `Binaries/Heron/Plugins/heron.gallery/<版本>/`）。宿主在版型（Edition）中声明该 ID 即可将 Gallery 作为内置页面挂载，此时主题跟随宿主，隐藏 Gallery 自带的主题切换器（插件写法见[客户端插件](client-plugins.md)）。
- **热重载门控**：`Debug` 构建启用原生 AXAML 热重载；`Release` 构建完全剥离 `HotAvalonia` 与运行时 XAML Loader 依赖。

## 包交付与源码引用

控件包遵循统一的[包交付流程](package-workflow.md)，内置主题资源、控件实现与第三方开源声明（`THIRD-PARTY-NOTICES.md`），Gallery 本身不随 NuGet 库发布。项目开发默认通过 `ProjectReference` 相对引用仓内 `Heron/Source`；NuGet 产物用于发布线并输出到 `Publish/Heron`。

宿主与所有插件必须共享同一份 `Heron.ClientControls` 程序集实例。若宿主迁移或重命名共享程序集，必须同步更新 `avares://` 资源 URI、`host-api.json` 共享程序集名单、SDK 导出列表与构建输入指纹。
