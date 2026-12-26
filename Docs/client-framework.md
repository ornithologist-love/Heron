---
type: architecture
covers: [Source/ClientFramework.Plugins/**, Source/ClientFramework.Abstractions/**, Source/ClientFramework.Desktop/**, Source/Client.Host/**]
---

<a id="clientframework-plugin-model"></a>

# ClientFramework 插件模型与桌面宿主

`ClientFramework` 将通用的插件装配、隔离加载与桌面外壳机制从具体业务产品中解耦。宿主应用自行声明接口版本（`host_api`）、共享程序集清单、产品版型（Edition）与品牌呈现；各插件仅针对宿主公开的契约编译，严禁直接引用宿主可执行文件或相互引用其他插件的私有实现。

<a id="boundaries"></a>

## 分层与职责边界

框架按职责拆分为三个核心库：

- **`Heron.ClientFramework.Plugins`（纯 BCL 插件与装配内核）**：
  - 仅依赖 .NET 基础类库，负责解析插件清单（`plugin.json`）、计算依赖拓扑、按版型（Edition）筛选与组装构建产物、管理 `AssemblyLoadContext`（ALC）隔离加载、维护版本库与启停状态，并提供通用组装 CLI 与 macOS 开发包辅助工具（`ClientProductAssemblyCli`、`MacDevelopmentBundle`）。
  - 内核只操作已编译的产物目录，不调用编译器，也不感知业务仓库路径或原生库含义。
- **`Heron.ClientFramework.Abstractions`（插件契约层）**：
  - 定义插件模块（`IClientPluginModule`）、页面、命令、状态栏项与可选宿主能力的精简契约。
  - 业务文案、窗口关闭策略以及具体宿主能力的实现留在宿主应用。
- **`Heron.ClientFramework.Desktop`（桌面运行时与外壳层）**：
  - 编译输出为 `Heron.ClientFramework.Infrastructure.dll`（保留既有程序集名称以兼容消费共享桌面服务的插件），内含插件运行时、桌面基础设施与 `ShellWindow` 主窗口外壳。
  - **模块生命周期与原子回滚**：运行时为每个插件创建独立的私有 DI 容器，管理模块启停、可撤销的 UI 贡献注册、基于句柄的可选跨插件服务解析（`ImportOptional<T>` / `ImportVisible<T>`），并通过 `ClientSmokeRun` 写出 `--smoke-result` 原子启动回执。若插件在激活过程中（`StartAsync`）抛出异常，运行时会立即逆序停止该插件内已启动的前置模块，并悉数撤销其已注册的命令、页面、状态项与服务导出，确保注册表零残留。声明为 `restart_required` 的插件在停用后进入待重启状态，禁止在同一进程内重新启用。
  - **桌面基础设施**：涵盖运行日志、诊断窗口、实时日志查看器、原生 WebView 环境与生命周期、字体回退、Velopack 更新与安装目录占用检查、桌面通知、主题切换、开机自启与单实例激活。宿主在使用日志或 WebView 存储前通过 `ClientHostProfile.Configure` 注入显示名称、日志前缀、目录路径及主题持久化回调。包内随附 WebView2 Core 互操作程序集及许可证，确保源码构建与 NuGet 消费获得一致的运行时文件。日志默认级别为 `Information`（`Microsoft` 类别为 `Warning`），可通过环境变量 `HERON_LOG_LEVEL`、`HERON_LOG_OVERRIDES` 或 `ClientLogging.Levels` 覆盖。
  - **页面承载与隐藏保活**：`PluginPageHost` 将声明常驻的页面（如原生 WebView）叠放在同一布局格内，切换导航或隐藏插件时保持挂载状态与后台任务生命周期，仅当前激活页面可见且可接收命中测试（Hit Test）。常规原生页由 `NativePageDeck` 承载：首次访问时懒创建并常驻于视觉树，切页仅切换 `IsVisible` 而不卸载视觉树或重建控件，同时通过 `NativePageActivity` 响应可见性变化暂停/恢复页内刷新；插件通过 `TryReleaseView` 成功释放视图时，宿主同步移除对应缓存，下次进入重新创建。拒绝释放时保留原视图。插件移除或窗口关闭时可显式清理对应缓存视图。

<a id="bitmap-lifetime"></a>

## 位图生命周期与诊断

多个 `Image` 可能共享同一张图，隐藏窗口、替换属性和关闭弹窗都不保证最后一次绘制已经结束。交给界面的位图只撤销引用，由 Avalonia 在引用消失后回收。未交给界面的取消结果可以立即释放。

宿主启用 `TrackedBitmap.ObserveImageSources()` 后，`Image.Source` 的位图按控件记录使用位置，后续绑定更新和非位图图源保持原有行为。读取尺寸或绘制失败时，同步写入位图标识、操作、控件层级、数据上下文类型和调用栈，原异常继续传播。创建时使用 `TrackedBitmap` 还会记录创建位置和经过包装器的首次释放栈。日志不包含图片内容、输入路径、数据上下文值或异常消息。

<a id="settings-pages"></a>

## 设置中心

宿主用 `ShellSettingsNavigator.AddPage` 声明独立页面，用 `AddDiagnostics` 托管诊断面板。页面首次选中时创建，切换时保留。隐藏设置窗口时调用 `SuspendPagesAsync`，先移除正文和标题操作，再释放面板。重新打开时调用 `ResumePages`，同一面板的上次释放完成后才可再次创建。退出宿主须等待释放完成。

插件通过 `context.Export(new ClientSettingsGroup(...))` 导出设置分组。宿主在注册表变更时将 `ImportVisible<ClientSettingsGroup>()` 交给 `SetPluginGroups`。分组按 Order 和插件 ID 排序，组内按声明顺序显示。用 `Select("插件ID/页面ID")` 直达。搜索匹配分组、标题和 ID，仅过滤菜单。移除插件时释放其页面，保留其他插件的实例，当前页失效时回到首个可用页，没有可用页时清空选择。

`PluginsPageView` 绑定 `PluginsPageViewModel`，统一显示插件状态、错误和启停开关。宿主可用 `HeaderContent` 替换默认标题和消息，放置导入入口与产品专属操作。

<a id="install-root-check"></a>

## 安装目录占用检查

Windows 宿主在中断已识别的进程前，可以先检查安装目录中是否还有其他占用。预检仅按宿主指定的 PID 暂缓检查待退出进程。等这些进程退出后，宿主须重新扫描，终检不沿用暂缓名单。两次检查都忽略已退出的进程，保留同名外部进程的占用。

<a id="native-webview-page-visibility"></a>

## 原生 WebView 页面可见性

原生 WebView 控件（`NativeWebView`）拥有独立的操作系统子窗口句柄，其可见性由 `NativeWebViewPageVisibility` 严格按 **`IsActive && ContentReady`（所属页面处于激活态，且网页内容已完成初始导航就绪）** 控制：

- 当 WebView 在后台预热或完成导航（`ContentReady = true` 但 `IsActive = false`）时，原生表面保持隐藏，绝不刺穿当前前台页面（避免画面中央残留白线或抢占渲染层）。
- 仅当用户切换到该页面且内容已就绪时才显示原生视图；一旦切走页面（`IsActive = false`）或发起新一轮导航重置就绪态，立即恢复隐藏。

<a id="shell-window"></a>

## ShellWindow 主窗口外壳

<a id="shell-title-bar"></a>

### 窗口类型与标题栏

| 用途 | 基类 | 宿主提供的内容 |
| --- | --- | --- |
| 主工作台 | `ShellWindow` | 标题、操作、侧栏、正文与底栏插槽。由 `ShellLayout` 排版 |
| 设置、诊断、反馈和独立日志 | `ShellToolWindow` | `Title`、正文及可选的图标、短标题和遮罩 |
| 确认、配对、参数预览等原生对话框 | `Heron.ClientControls.Dialogs.ShellDialog` | 尺寸、内容、所有者、模态和返回值 |
| 需要独立管理原生句柄的窗口 | `Heron.ClientControls.Chrome.ShellWindowBase` | 系统装饰及专属窗口行为 |

工具窗默认以 `Body` 接收 XAML 子内容。代码中替换正文时赋值给 `Body`，框架保留 `Window.Content` 来承载标题和正文。`HeaderTitle` 留空值（`null`）时跟随 `Title`，可用短标题保留系统菜单中的完整窗口名。`TitleIcon` 默认使用品牌图标。`OverlayContent` 覆盖整个客户区，适合文件拖入提示。

```xml
<shell:ShellToolWindow xmlns="https://github.com/avaloniaui"
                       xmlns:shell="using:Heron.ClientFramework.Shell"
                       Title="日志 · 示例应用" HeaderTitle="日志" Width="800" Height="500">
    <Border Margin="16"><TextBlock Text="日志内容" /></Border>
</shell:ShellToolWindow>
```

默认关闭会销毁工具窗。需要保留草稿或复用面板的派生类将退出判断传给 `base(isExiting)`，应用运行时关闭仅隐藏，退出时调用 `CloseForExit()`。独立日志窗关闭后将面板交还原页面。无边框启动屏、桌面通知及页面内遮罩保留自己的布局。

`ShellWindowChrome` 统一设置窗口装饰、标题栏高度、安全边距、拖动和按钮命中区域。布局使用 DIP，随 Avalonia 缩放，扩展客户区的窗口绑定 `OffScreenMargin`。宿主无需按平台设置标题栏尺寸或实现拖动。

- macOS 保留原生红黄绿。标题栏高 28 DIP，左右留 88 和 8 DIP，品牌图标为 20 DIP。侧栏按钮为 24 DIP 正方形，与主题和操作按钮共用 12 DIP 圆角，垂直中心位于 14 DIP。折叠侧栏不移动点击区域。按钮和操作插槽排除在拖动区域之外，双击交给系统。
- Windows 标题栏高 40 DIP，主窗和工具窗左边距分别为 8 和 12 DIP，右侧预留 150 DIP。折叠按钮保持 32 DIP 的纯图标样式，展开和收起时品牌图标分别为 22 和 24 DIP。标题栏为 Win32 `Caption`，按钮为 `Client`。独立日志窗沿用系统标题栏和任务栏入口。
- 其他平台使用系统装饰。主窗口操作区保留为普通工具栏，工具窗直接展示正文。

`ShellWindow` 在 Windows 上隐藏时保留正常或最大化状态。宿主可通过 `EnableTraySleep` 设置隐藏后的休眠延迟和页面挂起、恢复回调。重新显示会取消等待，关闭会解除计时器。只有所有窗口都隐藏时才回收工作集。

最小窗口只需 `new ShellWindow { Title = "Example", PageContent = view }`。未设置 `TitleContent` 时显示窗口标题。没有导航项、侧栏内容、主操作或用户信息时，侧栏和折叠按钮隐藏，正文不预留左边距。没有状态项和底栏内容时，底栏不占高度。集合由空变为非空时布局同步更新。

`ShellSidecar` 由窗口托管，组合 `SidebarAction` 主操作、`SidebarHeader` 自定义头部、`NavigationItems` 工具列表、`SidebarContent` 工作区和底部用户菜单。设置 `NavigationItemViewModel.IsListed = false` 可隐藏重复入口，同时保留程序选中能力。对于可观察导航集合，订阅 `NavigationReordered` 即可启用框架拖排，宿主用 `SidebarOrder.Merge` 保存页面键，重新加载时用 `SidebarOrder.Apply` 恢复。提供 `NavigationItemMoved` 时由宿主接管移动。

`SidebarContent` 可放入 `SidebarTree`。数据源实现 `ISidebarSource`，通过 `ISidebarItem` 与 `ISidebarChild` 提供分组、卡片和子项。控件统一处理搜索框、悬停、定位、拖放、菜单与快捷操作。派生视图通过 `CanMove`、`ExecuteAsync` 和 `GetMenuAsync` 绑定业务规则。AI 接入见[宿主契约](../Source/AI/Docs/architecture/HOST-INTEGRATION.md)。

- **右侧面板**：通过 `RegisterAIChatFace` 注册的控件首次展开时挂载到主窗口内。收起保留控件和会话，注销或退出时释放插槽。普通窗口按屏幕工作区扩宽并在收起时恢复，最大化时在内部划分宽度。
- **插槽与业务归属**：宿主通过插槽填入产品标题、横幅公告、用户菜单项、底栏扩展与登录/更新遮罩；插件只能通过 `ClientPluginStatus` 向底栏贡献状态项，不得向标题栏或用户菜单直接塞入入口。未调用 `ShellBranding.Configure` 覆盖前，`ShellBranding` 默认为任务栏图标、顶栏图标、系统托盘（`ClientTrayHost`）及默认用户头像提供 Heron 内置徽标。
- **消除双标题栏（`:has-titlebar` 状态样式）**：启用自绘标题栏时，Semi.Avalonia 窗口装饰模板中的默认标题面板（`PART_TitleTextPanel`）受模板绑定控制，直接设置属性无法隐藏。`ShellWindowChrome` 通过 `:has-titlebar` 装饰状态样式将其隐藏，同时完整保留自定义标题内容与系统标准最小化、最大化、关闭按钮。
- **诊断窗口与系统托盘**：`ShellDiagnosticsManager` 按唯一 ID 管理插件导出的非模态诊断窗口（`IClientDiagnosticsWindow`），重复点击直接前置已有窗口而不重建面板，关闭时隐藏、仅在应用退出时销毁并归还插件。`ClientTrayHost` 托管系统托盘生命周期，自动从 `ClientPluginRegistry` 同步插件命令。
- **侧栏折叠**：标题栏按钮切换并持久化展开状态。折叠时只显示导航图标，悬停品牌图标或用键盘聚焦时显示展开按钮，悬停不改变布局。所有页面左边界随侧栏宽度同步变化。展开时支持长按拖拽调整导航顺序并持久化。
- **三态主题与插槽 DataContext 继承**：`ThemeService` 维护跟随系统（System）、浅色（Light）、深色（Dark）三态，显式选择优先于系统上报并通过宿主回调落盘。标题栏与底栏插槽的宿主内容直接通过窗口视觉树自然继承 `DataContext`；切勿在承载插槽的 `ContentPresenter` 上显式绑定 `DataContext`（哪怕绑回窗口自身），否则插槽内 XAML 声明的子绑定会在元素填充阶段失源并退回默认可见态。
- **用户卡片与无漏色菜单**：`IShellUser` 仅负责展示（姓名、账号、部门、首字母、头像），登录态归宿主管理。用户菜单保持宿主声明的顺序，隐藏项保留原坑位以免动态显示时跳位；菜单采用原生 `Popup` 承载自绘圆角卡片，避免 `FlyoutPresenter` 在圆角外漏出底色。macOS 展开后聚焦首个可用控件，Tab 在菜单内循环，Esc 收起菜单并将焦点交还账号按钮。

<a id="desktop-notifications"></a>

## 桌面通知窗口

`DesktopNotificationWindow` 将窗口高度自适应为内部 `ToastCard` 的实测高度加上外边距（`SizeToContent = Height`），同时受窗口最大高度上限约束。多条通知堆叠时直接依据该实测窗口高度计算屏幕右下角偏移，避免自动尺寸容器被右下对齐撑成全高而在卡片之间留下隐形空白。

<a id="heron-client-launcher"></a>

## Heron.App（Client.Host）

ClientFramework.Desktop 直接依赖 Pregel.Automation，随框架提供 HeronAI.Facade、AI 会话自动化模板、工作区与侧窗、通知、诊断和设置。插件通过宿主 SDK 使用同一份程序集。宿主提供状态目录、品牌、字体、页面导航和工作区来源。AI 运行包由应用统一装配。

Heron.App 使用同一个 `ShellWindow` 承载 Pregel 自动化工作台和原有 AI WebView。默认打开自动化，`--ai` 直接打开 AI。首次进入后保留 AI 页面，切换页面不会关闭会话或停止调度。Debug 默认读取 `Source/AI/dist/app`，缺少 AI 运行包时启动失败并提示构建或指定目录。发布包内置 `AIHost`。可用 `--ai-root` 指定包含 `AIHost` 的目录，用 `--ai-config` 指定配置。默认沿用 `~/.heron-ai`，指定 `--data` 后 AI 与自动化分别使用该目录下的 `ai` 和 `automation`。

工作台的「AI 会话」模板按工作区、原生模型和提示词新建只读会话，每次运行最多 30 分钟。任务取消时向同一会话发送停止请求。桌面本地 AI 可逐次申请列出任务、创建手动 AI 任务或启动已有任务。创建需要可写权限，启动需要完全权限并匹配任务 ID 和名称。启动后立即返回运行 ID，调度和历史仍归工作台管理。

启动器也支持以下选项。

- `--plugins <dir>`：指定一个或多个插件包目录（或包含多个包的父目录），启动前自动组装进启动器目录并全部启用。
- `--edition <json>`：按指定版型 JSON 选择、排序插件并解析相对包路径；版型点名但缺失包时直接启动失败。
- `--smoke`：无交互启动并输出每个插件与页面的加载状态，任一插件失败即以非零退出码终止。
- `--capture <dir>`：在 Headless 模式下渲染浅色与深色两套主题截图。插件开发与挂载流程见[客户端插件](client-plugins.md)。

<a id="plugin-host-core"></a>

## 插件宿主内核（ClientPluginHostCore）

`ClientPluginHostCore` 提供与具体产品解耦的插件启动管线：从运行目录读取随包插件、版型配置与 `host-api.json` 策略，优先加载已验证健康或试用中的版本组（若已安装版本组因依赖损坏无法解析，则自动回退至随包版本并给出恢复提示），按依赖拓扑顺序激活各启动模块。

宿主可启用两项平台策略：
1. **仅随包模式（Bundled-only）**：只加载当前平台随宿主分发的插件包，不改写已安装版本记录。
2. **跟随版型模式（Follow shipped edition）**：忽略版型之外的历史已安装插件，并将低于随包版本的旧固定版本自动抬升至随包版本。

<a id="local-plugin-import"></a>

### 本地补充插件

宿主可开放用户手动导入本地 ZIP。归档根目录须有 `plugin.json`，插件会以受信任的进程内代码运行。补充插件使用独立的用户和版型激活记录，只有明确导入的版本才参与启动。随包目录的全部插件 ID 均保留给宿主，包括当前版型未选中的候选包。

桌面导入与无界面安装器可共用纯 BCL 的 `LocalPluginCatalog`：根据宿主已选的随包组合校验接口及依赖，保留全部随包 ID，通过版本库的更新锁暂存。暂存不执行插件代码，也不替换现有的待激活记录。每次启动都以当前安装包的版型及版本为准，升级后发生 ID 重合时随包插件优先。试用组合校验失败或未成功启动时恢复上一次健康组合。升级造成的兼容问题只影响相关的本地插件，宿主随附的插件和仍兼容的补充插件继续启动。

<a id="host-interface-identity"></a>

## 宿主接口版本（`host_api`）与二进制兼容

`host_api` 由宿主应用在 `host-api.json` 中声明，采用 `major.minor` 格式（旧版单整数视为 `major.0`），独立于 NuGet 包版本与程序集版本：

- **主次版本匹配规则**：插件在 `plugin.json` 中声明其所需的最低 `host_api`。仅当**宿主与插件的 `major` 完全相同，且宿主的 `minor` 不低于插件声明的 `minor`** 时才允许加载；格式非法、主版本不同或宿主次版本过低均在激活前被拒绝，并明确报告所需版本与当前版本。
- **何时升 minor vs 何时升 major**：新增可选能力、新增共享程序集或带默认实现的接口成员属于向后兼容演进，递增 `minor`，已有插件无需重编；删除或重命名公开类型/成员、修改方法签名、新增抽象接口成员或改变契约语义属于破坏性变更，必须递增 `major`。
- **锁文件与缓存失效**：组装锁文件统一写入规范化的 `major.minor`；组装缓存指纹同时纳入规范化后的 `host_api` 与依赖解析器实现版本，确保宿主升级接口版本后不会误复用旧版组装缓存。
- **打包期 API 基线校验门禁**：在执行 `Pack.ps1` 打包时，`Heron.ClientFramework.Abstractions` 与 `Heron.ClientControls` 会强制对比 `Source/ClientFramework.Compatibility` 中已提交的发布基线包。**在相同 `host_api` 主版本（major）内严禁使用 `ApiCompatSuppressionFile` 抑制兼容性报错**；确需引入破坏性变更时，必须先提升 `host_api` 主版本并逐条审查抑制项，在该主版本发布后更新基线包。

<a id="shared-assembly-compatibility"></a>

## 共享程序集兼容与私有依赖隔离

- **共享契约强制统一**：`host-api.json` 中声明的共享程序集（及共享前缀）必须绑定到宿主上下文中的唯一实例。插件不得在自身包内夹带同名异版本的共享程序集副本企图绕过校验——无论在装配复制阶段还是运行时 ALC 解析阶段，共享程序集身份不匹配都会直接报错拒绝。宿主策略可显式配置经审查的程序集身份映射或同主版本补丁兼容范围。
- **私有依赖严格隔离**：除共享程序集与平台运行时库外，插件的私有依赖必须在插件自己的 `AssemblyLoadContext` 内从插件包目录解析；若插件包缺失某私有依赖，加载器直接报错（`FileNotFoundException`），**严禁静默回退绑定到宿主默认上下文（`AssemblyLoadContext.Default`）中的同名程序集**。
- **高版本 BCL 带外携带**：当插件携带了高于当前宿主运行时版本的带外（Out-of-band）框架扩展包（例如在 `.NET 8.0` 运行时上携带 `9.0` 的某扩展库）时，允许从插件包内加载该高版本副本，使插件无需苦等宿主升级运行时。

<a id="packaging-policy-and-atomic-delivery"></a>

## 打包策略与原子交付

`ProjectBuildInputs` 使用已安装的 .NET SDK 评估条件、导入的项目引用与链接文件，遍历依赖时不执行编译。`ComponentBuildCache`、插件组装与整包组装统一校验输入和输出内容指纹。记录损坏或输出被修改时重新生成，组件构建过程中输入内容变化时拒绝写入记录。`PluginAssemblyPlan` 在一次组装中固定目标平台、宿主 API、依赖顺序与选定包，供交付检查、缓存及复制共用。

`PluginBuildPlan` 依照版型、目标平台与必需依赖选择源码项目，外部包优先于同 ID 源码。并行编译时可通过 `SourceProjects` 暂缓解析版型声明的外部插件，最终交付仍须用实际包解析完整依赖图。显式指定宿主与包清单时，组装器不扫描本地编译输出。

组装通用插件包时，根目录下带有独立 `plugin.json` 的 `win-*`、`osx-*` 和 `linux-*` 子目录属于其他运行时的构建输出。复制时跳过这些目录，保留普通资源目录及按平台筛选的 `runtimes/` 依赖。

`PluginEditionPackaging` 在交付暂存目录中共享子进程依赖，移动入口前先核对所有入口和依赖内容，冲突时保留原文件。未声明文件检查合并同一插件各模块的依赖清单，子进程使用独立清单，动态加载例外按相对路径指定。

Windows 下，`ClientProductAssembler` 切换整包目录或回滚时遇到访问拒绝、共享冲突或锁冲突，仅在源目录仍存在且目标路径不存在时重试改名，累计等待最多 2 秒。重试期间复用已校验的暂存内容，持续失败则保留原有回滚及错误处理。

- **平台原生文件过滤（`IPluginFileFilter`）**：内置的 `PlatformRuntimeFileFilter` 自动剔除目标平台（`Win64`、`Mac`、`Linux`）之外的 `runtimes/<rid>/...` 原生二进制载荷。文件复制与组装缓存校验共用同一套过滤谓词，过滤器的 `Fingerprint` 参与组装指纹计算。
- **暂存切换与失败回滚**：`PluginEditionAssembler` 先在目标目录旁建立同级暂存目录（Staging），完成依赖校验、文件过滤复制与锁文件生成后，再执行目录切换。若最终切换中途发生 I/O 冲突或异常，组装器会将已移走的旧插件目录、`edition.json` 与 `plugins.lock.json` 完整回滚恢复到切换前状态，并在成功后清理临时备份目录。
- **输入与输出内容双指纹复用校验**：`ClientProductAssembler` 仅在**构建输入指纹与已交付输出目录的文件内容 SHA-256 指纹同时匹配**时才跳过组装。即使外部插件包或输出目录中的文件被同字节长度篡改且文件修改时间（mtime）被还原，内容指纹比对仍会精准识别漂移并重新组装修复。
