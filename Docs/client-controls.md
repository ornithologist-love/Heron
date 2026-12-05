---
type: architecture
covers: [Source/Client.Controls/**, Source/Client.Controls.Gallery/**, Source/Client.Controls.Gallery.Plugin/**]
---

<a id="clientcontrols-与控件-gallery"></a>

# ClientControls 与控件 Gallery

`Heron.ClientControls` 承载通用 Avalonia 控件、颜色 Token、语义样式以及自动化工作台的通用布局样式。控件库保持严格的单向依赖：不引用任何产品宿主、业务插件、Pregel 自动化引擎或服务端工程；品牌标识、业务图标、登录状态、页面导航与桌面通知服务均由宿主应用提供。

源码位于 `Source/Client.Controls`，程序集、命名空间与 NuGet 包名统一为 `Heron.ClientControls`。主资源入口为 `Themes/Controls.axaml`，语义样式入口为 `Themes/HeronTheme.axaml`。所有颜色 Token 与组件样式均通过动态资源（`DynamicResource`）同时支持浅色（Light）与深色（Dark）两套主题变体，接入方直接使用语义资源键，无需复制主题定义。

## 语义样式与控件契约

- **双主题对称与 Accent 映射**：
  - `Light` 与 `Dark` 主题字典声明完全一致的资源键集合，每个语义画刷在两套主题下均支持动态资源绑定。
  - 输入框焦点边框（`TextBoxFocusBorderBrush`）、文本选区背景（`TextBoxSelectionBackground`）与 Tab 选中指示条（`TabItemLinePipeSelectedBackground`）均绑定到当前主题的 `AccentBrush`，在运行时切换明暗主题后自动同步更新。
- **文本语义分级**：
  - 7 种文本角色类（`textPageTitle`、`textSectionTitle`、`textBody`、`textFieldLabel`、`textSecondary`、`textMeta`、`textCode`）同时支持 `TextBlock` 与 `SelectableTextBlock`，字号不小于 11，且不使用 `Light` 字重以保证跨屏可读性。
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

## 窗口外壳控件

`Chrome/` 目录提供拼装宿主主窗口所需的通用外壳控件，样式定义在 `Themes/Chrome.axaml` 并随 `HeronTheme.axaml` 一并加载：

- **控件组成**：标题栏按钮（`TitleBarButton`，支持胶囊态与纯图标态 `iconOnly`，在标题栏按下时不触发窗口拖拽）、三态主题切换菜单（`ThemeModeFlyout`）、头像控件（`Avatar`，支持位图或首字母缩写）、弹出卡片（`PopupCard`）、菜单卡片项（`MenuCardItem`）以及带呼吸光点的状态徽标（`StatusBadge`）。
- **无漏色原生弹出菜单**：菜单采用透明 `PopupRoot` 承载自绘圆角卡片，而不使用标准 `FlyoutPresenter`，避免原生 Flyout 在圆角外缘漏出矩形底色。组装这些外壳件的主窗口为 [`ShellWindow`](client-framework.md#shell-window)。
- **三态主题菜单初始化时机**：菜单项集合必须在菜单呈现器创建前完成初始化，并在每次打开时刷新宿主自定义文案与当前勾选态；若延迟到 `Opening` 事件才首次填充集合，Avalonia 的菜单呈现器会绑定到初始空集合而弹出空白菜单。

<a id="workspace-tabs"></a>

## 工作区标签条

`WorkspaceTabStrip` 管理标签顺序、选中状态和横向滚动。宿主管理页面内容、关闭后的邻项选择以及双击动作。拖动时只移动标签头，选中项沿用同一个标签对象，页面仍由宿主保留。工作区可以据此重排标签，同时让远程桌面等原生内容留在原位置。

拖动时标签即时重排。指针释放、捕获丢失或取消后，发生过重排的操作只通知一次顺序变化，便于宿主保存最终顺序。关闭按钮保留独立操作，点击它不会选中或拖动标签。

## Gallery 边界

`Source/Client.Controls.Gallery` 是独立可运行的控件工作台，仅依赖 `Heron.ClientControls` 与公共 UI 包，不引用任何宿主应用源码或插件 SDK：

- **按需实例化与内存隔离**：工作台按两级 Tab 组织，切换分类时仅创建当前展示页；离开 Toast 演示页时自动清理已弹出的通知。唯一的综合布局演示页为纯内存驱动的自动化工作台 Mock，不加载真实脚本、参数编辑器、插件或自动化引擎。
- **双形态交付（独立应用 + 插件包）**：
  - 本地直接启动独立 Gallery（输出至 `Binaries/Heron/Gallery/`）：
    ```powershell
    dotnet run --project Source/Client.Controls.Gallery --configuration Debug
    ```
  - 同一套页面源码同时编译为客户端插件 `heron.gallery`（`Source/Client.Controls.Gallery.Plugin`，输出至 `Binaries/Heron/Plugins/heron.gallery/<版本>/`）。宿主在版型（Edition）中声明该 ID 即可将 Gallery 作为内置页面挂载，此时主题跟随宿主，隐藏 Gallery 自带的主题切换器（插件写法见[客户端插件](client-plugins.md)）。
- **热重载门控**：`Debug` 构建启用原生 AXAML 热重载；`Release` 构建完全剥离 `HotAvalonia` 与运行时 XAML Loader 依赖。

## 包与源码联调

控件包遵循统一的[包交付流程](package-workflow.md)，内置主题资源、控件实现与第三方开源声明（`THIRD-PARTY-NOTICES.md`），Gallery 本身不随 NuGet 库发布。接入方默认消费已打包的 NuGet 产物，仅在显式开启源码联调时切换至本地项目引用。

宿主与所有插件必须共享同一份 `Heron.ClientControls` 程序集实例。若宿主迁移或重命名共享程序集，必须同步更新 `avares://` 资源 URI、`host-api.json` 共享程序集名单、SDK 导出列表与构建输入指纹。
