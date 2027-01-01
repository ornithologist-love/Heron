---
type: architecture
covers: [Source/ClientControls/Controls/**, Examples/ClientControls/Gallery/**, Examples/ClientControls/Gallery.Plugin/**, Source/ClientControls/Syntax.Native/**]
---

<a id="clientcontrols-与控件-gallery"></a>

# ClientControls 与控件 Gallery

<a id="localization"></a>

## 中英文资源

`Heron.ClientControls.Localization.TextCatalog` 按程序集或功能创建只读词典。每个宿主、插件自行选择设置存储和生效时机。框架不修改线程、进程或其他插件的语言。设置值为 `system`、`zh-Hans`、`en`。跟随系统时中文环境使用简体中文，其他环境使用英语。缺译时取另一种语言，缺键时显示键名。单文件重复键或两种译文都缺失时构建失败；合并多个表时遇到重复键或缺表则加载失败。

在产品项目中导入构建规则。文件按功能分开，同一词典内键名唯一。

```xml
<ItemGroup>
  <HeronText Include="I18n/*.json" />
</ItemGroup>
<Import Project="$(HeronSourceRoot)/Source/ClientControls/Localization.targets" />
```

```json
{
  "files.open": { "zh-Hans": "打开", "en": "Open" },
  "files.count": { "zh-Hans": "{0:N0} 个文件", "en": "Files ({0:N0})" }
}
```

构建时按语言分别生成 `I18n.*.en.htbl`、`I18n.*.zh-Hans.htbl` 并嵌入程序集，缺译回退在构建时完成。JSON 只作为源文件。`TextCatalog.Load(typeof(App).Assembly, setting)` 仅读取所选语言的二进制表，合并为按序号比较键的 `FrozenDictionary`。指定单表仍传入逻辑名（如 `I18n.files.json`）。C# 用 `catalog["files.open"]` 和 `catalog.Format("files.count", count)`，参数使用 .NET 复合格式。产品应在加载视图前初始化词典。

AXAML 引入 `xmlns:i="using:Heron.ClientControls.Localization"`，将产品公开的静态词典属性传给标记扩展，例如 `Text="{i:Localized files.open, Catalog={x:Static local:App.Texts}}"`。扩展在视图创建时取值，不订阅语言变化。建议修改设置后冷重启应用，在下次启动时选择语言。

控件自带的菜单、提示和无障碍名称以及 `ShellText` 的默认值来自 `ControlText.Catalog`，未配置时保持简体中文。拥有进程的宿主可在加载主题和创建控件前调用 `ControlText.Use(setting)` 选择语言。运行在其他宿主内的插件不得调用它，以免改变宿主界面。

## 控件与主题

[Heron.ClientControls](../Source/ClientControls/Controls/) 提供公共 Avalonia 控件、语义资源和工作台布局。控件库不引用产品、业务插件、Pregel 引擎或服务端。宿主提供品牌、业务图标、登录状态、导航和通知服务。

## 语义样式与控件契约

从 [Controls.axaml](../Source/ClientControls/Controls/Themes/Controls.axaml) 引入控件资源，从 [HeronTheme.axaml](../Source/ClientControls/Controls/Themes/HeronTheme.axaml) 引入语义样式。`Light` 与 `Dark` 字典保持键集合一致，控件通过 `DynamicResource` 响应主题切换。输入框焦点边框、选区背景和 Tab 选中指示条跟随 `AccentBrush`。

### 文本与按钮

`TextBlock`、`SelectableTextBlock` 共用 `textPageTitle`、`textSectionTitle`、`textBody`、`textFieldLabel`、`textSecondary`、`textMeta`、`textValue` 和 `textCode`。字号至少 11，不用 Light 字重。字段值继承界面字体。代码、命令和日志用 `CodeFonts.Mono`，Windows 首选 Consolas，macOS 首选 IBM Plex Mono，其他平台首选 Cascadia Mono。`TextBox.textCode` 只改字体。

- `IconButton` 的 `primary`、`success`、`secondary`、`quiet`、`danger`、`pause`、`link` 与完整按钮角色等价。主操作和成功操作用 `FgOnAccentBrush`。Semi.Avalonia 会在 `PART_ContentPresenter` 覆盖背景，主按钮的悬停与按下画刷须同时应用到按钮和呈现器。
- 禁用的内容按钮、图标按钮与标题栏按钮保持 `Opacity=1`，用 `ButtonDisabledBrush` 和 `TextDisabledBrush` 表示状态。`link` 与 `flat` 保持背景、边框透明。键盘焦点用 2 DIP 的 `BorderFocusBrush` 描边。
- `IconButton.IsLoading` 保持原最小宽度，显示进度和可选 `LoadingText`，阻止重复点击和命令。普通按钮可用 `isLoading` 类禁用交互并高亮边框。

### 无障碍名称

- `IconButton`、`TitleBarButton`、`StatusBadge`、`MenuCardItem`、`Avatar` 与 `ConfirmDialog` 自动从自身可见标签、首字母、标题或 `ToolTip` 推导默认的 `AutomationProperties.Name`，并在来源属性变化时自动同步；当调用方显式设置了 `AutomationProperties.Name`（含数据绑定）时，始终以显式值为准。
- `ToastCard`（`PART_CloseButton`）与 `ModalDialog`（`PART_Close`）的关闭按钮自带可独立识别的无障碍名称。

<a id="render-as-edit"></a>

## 原生 Markdown 编辑（RenderAsEdit）

[RenderAsEdit](../Source/ClientControls/Controls/Text/RenderAsEdit.cs) 基于 AvaloniaEdit 和 Markdig。`Text` 支持双向绑定，渲染与源码模式共用文档、光标和撤销历史。切换 `ShowSource` 保留原文和换行符。`IsReadOnly` 同时限制文本与表格编辑。

- `ShowSourceLineNumbers` 控制源码行号，`ShowYamlFrontMatter` 显示文档顶部的 YAML 区块，`Compact` 减少窄栏留白。未渲染的语法可切到源码查看。
- 列数一致的表格由原生网格编辑，首尾竖线可省略。列对齐取自分隔行，单元格编辑保留分隔符和留白，空间不足时只有表格横向滚动。Debug 下 `HasPendingEdit` 表示有单元格仍在编辑，切换到源码模式提交后清除，宿主据此推迟插件热替换。
- 保存、查找和外部链接由宿主管理。保存前调用 `CommitPendingEdit()` 提交当前单元格。用 [Gallery](#gallery-边界) 的 Markdown 页验证渲染、源码和只读切换。

会话等长只读内容可通过 `SetReadOnlyDocument(text, sectionOffsets)` 装入一个编辑器。各段在换行处独立解析，未闭合的代码围栏不会影响后续段；选择和复制仍使用同一个原文坐标系，可以跨段。替换文档时重置选择和滚动。只读表格随可见行创建，不保留已经滚出视口的网格。

GitHub 风格的 `> [!NOTE]`、`TIP`、`IMPORTANT`、`WARNING` 和 `CAUTION` 使用 Fluent 图标与主题语义色，保留原文。`![Codex](heron-icon:Codex)` 引用内置工具图集。

其他图片先由 `MediaResolver` 返回位图或 `DrawingImage`，无结果时再查 `ImageResolver`。控件自行释放解析器返回的可释放资源，宿主应提供独立实例。图片等比缩小，替代文本用作无障碍名称和失败占位。控件不自行访问文件或网络。

`MarkdownSvg.Load` 读取宿主授权的流，支持 `viewBox`、分组、路径、基本几何形状和纯色填充或描边。脚本、事件属性、外部引用、DTD、CSS、渐变、滤镜和未知节点或属性均会被拒绝。内联 HTML 不执行。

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

[TextSyntax](../Source/ClientControls/Controls/Text/TextSyntax.cs) 为 `TextCanvas` 和 `RenderAsEdit` 代码围栏提供分词。前者用 `SyntaxFileName` 指定文件名或扩展名，后者只处理可见代码块。`Themes/Controls.axaml` 统一引入 AvaloniaEdit 的 `Base.xaml`。

C# 持有文档和撤销历史，AvaloniaEdit 负责布局、输入与绘制。编辑、替换 `Document` 或离开控件后丢弃过期分词结果。切换主题只更新配色。原生库不可用、语言不支持或文本超限时优先使用托管语法定义，否则显示纯文本。差异视图可复用分词并保留自身配色和差异标记。

源码构建可加 `-p:HeronBuildNativeSyntax=true` 开启 Cargo 编译；可用 `-p:HeronSyntaxCargo="cargo +stable"` 选择本机工具链。启用时原生库随对应 RID 的构建或发布输出；打包时进入 `runtimes/<rid>/native/`。未启用时普通 .NET 构建和包不要求 Rust。验证原生路径时设置 `HERON_REQUIRE_NATIVE_SYNTAX=1`，缺少兼容库即测试失败。

## 图画布

`GraphViewport` 统一绘图坐标、缩放、拖动平移和点选。自绘内容与原生子控件使用同一变换，控件内部的按钮保留自己的点击行为。颜色跟随实际主题。

实时更新时，宿主可启用 `PreserveViewportOnUpdate` 保留手动缩放和平移。视口处于自动适应模式时仍按新范围调整。切换数据源时调用 `ResetView()` 可恢复自动适应。

`NodeGraphCanvas` 接收原生节点及以节点下标为端点的连线。`LayeredGraphLayout` 将无环依赖从左向右分层，同一层及不同连通分量的节点互不重叠，布局相同时按声明顺序排布。带回路的历史图也应能完成布局。条件边与普通边分别绘制，选中节点时突出与它直接相连的边。

`GraphRowPacking.Pack` 是分层布局共用的单轴避让算法。传入按需保留的节点顺序、期望中心、实际尺寸和最小间距；它移动有碰撞的区间，保留顺序并满足最小间距，无碰撞时保留期望位置。调用方可用子树尺寸代替单节点尺寸。

## 窗口外壳控件

[Chrome.axaml](../Source/ClientControls/Controls/Themes/Chrome.axaml) 随 `HeronTheme` 加载，提供 `TitleBarButton`、`ThemeModeFlyout`、`Avatar`、`PopupCard`、`MenuCardItem` 和 `StatusBadge`。`TitleBarButton` 支持胶囊与 `iconOnly` 两种样式，按下按钮不拖动窗口。主题菜单在创建呈现器前填充条目，每次打开刷新文案和勾选。只在首次 `Opening` 才填充会导致空白菜单。

[主窗口](client-framework.md#shell-window)的账号菜单和主题菜单、`ComboBox.workspaceDropDown` 下拉列表、文件树右键菜单使用窗口内浮层。桌面 AI 的新建标签菜单和拖放提示需要覆盖 WebView，使用原生 `Popup`。新建菜单按 `PopupCard` 的圆角边界裁剪绘制和命中区域。

<a id="native-popup-region"></a>

### Windows 弹出卡片与窗口区域

主题为 `PopupRoot` 启用 `NativeSurface.ClipToCard`。Win32 托盘菜单由独立的无边框 `Window` 承载。窗口不显示在任务栏且直接以 `MenuFlyoutPresenter` 为内容时，框架在打开时启用同一裁剪规则。普通窗口不受影响。

在窗口不透明或宿主设置 `NativeSurface.UseOpaqueSwapChain` 时，[NativeSurface](../Source/ClientControls/Controls/Chrome/NativeSurface.cs) 按卡片的实际边界和窗口缩放率设置 HWND 区域。阴影留白不参与绘制和命中测试。其余透明窗口保留合成效果。

弹窗从内容根节点沿唯一子项查找首个有可见背景的 `Border`、`ContentPresenter` 或 `Panel`。遇到多个子项时停止查找，因此多个控件应共用一张有背景的外层卡片。四角半径一致才做圆角裁剪，非统一圆角按矩形保留内容。独立[桌面通知](client-framework.md#desktop-notifications)按窗口本身裁剪。

<a id="workspace-tabs"></a>

## 工作区标签条

`WorkspaceTabStrip` 管理标签顺序、选中状态和横向滚动。宿主管理页面内容、关闭后的邻项选择以及双击动作。拖动时只移动标签头，选中项沿用同一个标签对象，页面仍由宿主保留。工作区可以据此重排标签，同时让远程桌面等原生内容留在原位置。

拖动时标签即时重排。指针释放、捕获丢失或取消后，发生过重排的操作只通知一次顺序变化，便于宿主保存最终顺序。关闭按钮保留独立操作，点击它不会选中或拖动标签。

`WorkspaceHeaderTab` 和 `WorkspaceHeaderTabStrip` 为源码管理和桌面 AI 提供底边高亮的标签条。`WorkspaceTab` 沿用顶边高亮。宿主可分别开启同栏重排和跨栏停靠。只有桌面 AI 开启跨栏停靠，水平或垂直拖动都能启动手势，正常释放时才向宿主报告落点。

桌面 AI 开启 `CompressTabs`，先给 `+` 按钮留出空间，再优先保留当前标签的标题和关闭按钮。后台标签逐步缩为图标，达到最小宽度后才横向滚动。压缩或溢出时，新建菜单列出当前栏的全部标签。按下后台标签准备拖动时保留原宽度，释放后再按新选中项分配宽度。源码管理不启用压缩。

`DockTree` 以标签 ID 管理同栏重排、分栏和浮动布局。重排保留选中项，移动不复制或丢失标签。宿主管理页面、独立窗口和布局存储。

停靠预览只在目标窗格的本地坐标系内绘制。边缘命中与落位范围分别计算，预览与实际分栏共用分隔条宽度。标签栏内重排不显示内容区预览。`DockLayoutPanel` 仅更新同一窗口内的窗格矩形，分栏、调整分隔条或删除空栏时保留其余窗格的挂载状态。

<a id="workspace-file-tree"></a>

## 工作区文件树

`WorkspaceFileTree` 提供虚拟列表、行布局、图标和右键菜单。宿主提供根目录、枚举、文件打开、状态色和菜单命令。只枚举已展开的目录，切换根目录后丢弃上一轮读取结果。右键选中实际点击的行，不触发打开命令。

<a id="git-history"></a>

## Git 提交历史

`GitHistoryLayout` 提供拓扑线、提交行和提交详情布局。`GitHistoryGraph` 按子提交在前的拓扑序及父提交关系计算泳道。入线连接对应提交，合并提交保留每个父提交的出线。宿主提供数据和命令。工作区没有 Git 仓库时只显示空状态和刷新入口。

<a id="side-peek"></a>

## 侧边浮层（SidePeek）

`SidePeek` 放在页面根面板末尾，贴右侧滑入。模板根不铺背景，未被面板覆盖的页面仍能交互。控件负责外壳、宽度与动画，调用方提供内容和头部操作。

- **开合时序**：`IsOpen` 双向绑定，另提供 `Open()` 与 `Close(bool animate = true)`。滑入前先把面板摆到裁剪容器之外再恢复 `Transitions`，避免首帧闪入。`Closing` 在开始关闭时立即触发，供调用方取消进行中的加载；`Closed` 在面板真正隐藏后触发，是释放内容的时机。滑出动画期间重新 `Open()` 会作废上一次的收尾；在滑出途中调用 `Close(animate: false)` 会立即收尾。
- **宽度**　`PaneWidth` 为 `NaN` 时取宿主宽度的一半。可用宽度为宿主宽度减 `ReservedHostWidth`，实际宽度限制在 `MinPaneWidth` 与可用宽度之间，空间不足时取可用宽度。拖拽或按键调整后回写实际宽度。
- **输入**　左缘手柄捕获指针并添加 `dragging` 类。键盘左右键每次调整 24 DIP，`IsResizable=false` 时隐藏手柄。手柄和关闭按钮各有无障碍名称。只有焦点在浮层内时 Esc 才关闭浮层。
- **状态**　`StatusMessage` 非空时显示居中面板，`IsBusy` 控制进度条。

## Gallery 边界

在 Heron 仓根运行 `dotnet run --project Examples/ClientControls/Gallery --configuration Debug`。独立 Gallery 按需创建当前页，离开 Toast 页时清理通知。自动化示例只用内存数据，不加载脚本、插件或执行引擎。Debug 引入 HotAvalonia 与 XAML Loader，Release 不带这两项依赖。

同一套页面也可构建为 [Gallery 插件](client-plugins.md#装配与独立运行)，主题跟随宿主。Gallery 不随 NuGet 库发布。

<a id="view-hot-reload"></a>

### ViewHotReload：C# 局部刷新

在 UI 线程上为每个自行管理、未绑定 Content 的 ContentControl 或 Window 调用一次 `ViewHotReload.Bind(slot, create, transfer, typeof(MyFactory))`。`create` 创建全新控件；可选的 `transfer` 将旧控件的状态迁入新控件，不要修改旧控件。Release 不注册更新处理器，Bind 为空操作。使用 Debug 源码构建的 ClientControls 才能收到通知。

Debug 下，`ViewHotReload.Observe(owner, refresh, ...)` 原地刷新已有控件，可列出依赖类型。`ObserveAssembly(owner, refresh, assembly)` 还接收指定程序集的变化。所有注册都只在控件挂载期间生效，重新挂载后恢复。同一批次命中当前类型、依赖或嵌套类型时，每个注册只调用一次。共享 ClientControls 程序集更新或缺少类型信息时刷新全部活动区域。静态登记表只持弱引用。

编辑器可在 Debug 下实现 `IViewHotReloadGuard`。通过 `ObserveWhenIdle` 注册的区域会等待自身及子控件的 `CanRefreshView` 全部为真后再刷新。等待期间的多次修改合并为一次刷新，区域卸载时取消等待。

`Bind` 按当前内容类型匹配。构建或迁移失败保留原视图，迁移失败释放候选视图，其他区域继续刷新。成功替换后释放实现 IDisposable 的旧视图。正常导航与关窗仍由调用方清理当前内容。

### Gallery C# Hot Reload (Debug)

在 Heron 仓根运行 `pwsh -File Watch-Heron.ps1 -Gallery` 打开独立 Gallery。插件形式使用[桌面宿主监听入口](client-framework.md#desktop-hot-reload)。

编辑当前页面的 C# 构造函数并保存。对于支持的更新，日志应显示 `View HMR`、原 PID、视图类型。插件自定义控件显示 `collectible=True`，以框架控件为根的场景（如 Markdown）显示 `collectible=False`。主预览与独立预览分别刷新各自的场景，不重建导航和窗口。输入与表格页迁移示例输入和下拉索引，其他页内状态可能重置。默认未启用自动换包。Debug 的 EditorState.Read/Apply 可显式迁移非敏感文本框的文本、选区和光标。

Gallery 在插件 L2 模式下关闭独立预览，按场景 ID 恢复主页面，输入与表格页恢复草稿和下拉索引。

## 包交付与源码引用

源码开发用 `ProjectReference` 引用控件工程。主题资源、开源声明和字体裁剪清单按[框架打包流程](package-workflow.md#包组成与仓库约定)交付。
