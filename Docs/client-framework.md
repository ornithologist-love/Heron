---
type: architecture
covers: [Source/ClientFramework/Plugins/**, Source/ClientFramework/Packaging/**, Source/ClientFramework/Abstractions/**, Source/ClientFramework/Desktop/**, Source/ClientFramework/Desktop.AI/**, Source/Client.Host/**]
---

<a id="clientframework-plugin-model"></a>

# ClientFramework 插件模型与桌面宿主

宿主声明 `host_api`、共享程序集、版型和品牌。框架负责装配、依赖隔离与桌面外壳。插件入口和业务操作由产品维护，开发与验证见[客户端插件](client-plugins.md)。

<a id="boundaries"></a>

## 分层与职责边界

| `Heron.ClientFramework` 下的库 | 职责 |
| --- | --- |
| `Plugins` | 纯 BCL 插件内核，解析清单与依赖图、校验版型、隔离加载程序集，管理版本与激活记录 |
| `Packaging` | 基于 `Plugins` 提供构建计划、产物组装、缓存、平台过滤、`ClientProductAssemblyCLI` 与 `MacDevelopmentBundle`。组装器处理已编译的包，应用插件发布脚本另行调用 `dotnet publish` |
| `Abstractions` | 定义 `IClientPluginModule`、页面、命令、状态项和可选宿主能力 |
| `Desktop` | 程序集名为 `Heron.ClientFramework.Infrastructure.dll`。负责模块生命周期、`ShellWindow`、主题、WebView、日志诊断、通知、单实例、开机自启、Velopack 更新与占用检查 |
| `Desktop.AI` | 依赖 Desktop、`HeronAI.Facade` 和 `Heron.Pregel.Automation`，提供 AI 侧栏、`AIChatWorkspace`、原生停靠布局、设置分组和会话模板 |

<a id="bitmap-lifetime"></a>

## 位图生命周期与诊断

多个 `Image` 可共享一个位图。隐藏窗口、替换属性或关闭弹窗时，最后一次绘制可能仍在进行。共享位图只撤销引用，由 Avalonia 回收。未交给界面的取消结果可以立即释放。[RenderAsEdit 图片解析器](client-controls.md#render-as-edit)会转移资源所有权，需提供独立实例。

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

`NativeWebViewPageVisibility` 仅在 `IsActive && ContentReady` 时显示原生子窗口。后台预热、切离页面或新导航重置就绪状态时立即隐藏，避免子窗口遮挡前台页面。

`PluginPageHost` 保留 `KeepMounted` 页面，只有活动页可见且接受命中测试。`NativePageDeck` 首次访问时创建视图，切页只切换可见性，`NativePageActivity` 通知页面暂停或恢复刷新。`TryReleaseView` 成功后移除缓存，下次进入重新创建。拒绝释放时保留原视图。插件移除或窗口关闭时由宿主清理。

桌面 AI 主面板由 `AINativeDock` 承载。对话 WebView 使用 `dock` 视图，与工具页共用[工作区标签条](client-controls.md#workspace-tabs)，支持同栏重排、分栏和拖出独立窗口。单会话侧栏使用 `session` 视图。视图协议与布局恢复见[宿主接入契约](../Source/AI/Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle)。

<a id="shell-window"></a>

## ShellWindow 主窗口外壳

`ShellWindow` 内已被 UI 自动化访问的父控件移除子控件时，在本轮视觉树变更结束后合并刷新父节点的自动化子列表，释放旧内容并保持新内容可访问。未创建自动化节点的父控件不因这项清理创建节点。

`ShellWindow` 在 Windows 上隐藏时保留正常或最大化状态。宿主可通过 `EnableTraySleep` 设置隐藏后的休眠延迟和页面挂起、恢复回调。重新显示会取消等待，关闭会解除计时器。只有所有窗口都隐藏时才回收工作集。

最小窗口只需 `new ShellWindow { Title = "Example", PageContent = view }`。未设置 `TitleContent` 时显示窗口标题。没有导航项、侧栏内容、主操作或用户信息时，侧栏和折叠按钮隐藏，正文不预留左边距。没有状态项和底栏内容时，底栏不占高度。集合由空变为非空时布局同步更新。

[ShellSidecar](../Source/ClientFramework/Desktop/Window/ShellSidecar.axaml) 组合 `SidebarAction` 主操作、`SidebarHeader` 头部、`NavigationItems` 工具列表、`SidebarContent` 工作区和底部用户菜单。`NavigationItemViewModel.IsListed = false` 隐藏入口，仍允许程序选中。

可观察导航集合订阅 `NavigationReordered` 后支持拖排。宿主用 `SidebarOrder.Merge` 保存页面键，用 `SidebarOrder.Apply` 恢复顺序。提供 `NavigationItemMoved` 时由宿主接管移动。

`SidebarContent` 可放入 `SidebarTree`。数据源实现 `ISidebarSource`，通过 `ISidebarItem` 与 `ISidebarChild` 提供分组、卡片和子项。每行只构建匹配的模板。快捷操作在悬停或菜单打开时创建，离开且菜单关闭后移出控件树。展开按钮仅在有子项时创建。控件统一处理搜索框、悬停、定位、拖放、菜单与快捷操作。派生视图通过 `CanMove`、`ExecuteAsync` 和 `GetMenuAsync` 绑定业务规则。AI 接入见[宿主契约](../Source/AI/Docs/architecture/HOST-INTEGRATION.md)。

- **右侧面板**由 `ShellWindow.ShowSidePanel` 挂载。分隔条只调整窗口内的列宽，开合面板保持主窗口的位置、尺寸和窗口状态。`HideSidePanel` 默认保留控件和会话，插件停用时传入 `release: true` 释放插槽。
- **插槽与业务归属**：宿主通过插槽填入产品标题、横幅公告、用户菜单项、底栏扩展与登录/更新遮罩；插件只能通过 `ClientPluginStatus` 向底栏贡献状态项，不得向标题栏或用户菜单直接塞入入口。未调用 `ShellBranding.Configure` 覆盖前，`ShellBranding` 默认为任务栏图标、顶栏图标、系统托盘（`ClientTrayHost`）及默认用户头像提供 Heron 内置徽标。
- **自绘标题栏**　`ShellWindow` 通过 `:has-titlebar` 隐藏 Semi.Avalonia 模板内受绑定控制的 `PART_TitleTextPanel`，保留自定义标题和系统窗口按钮。
- **诊断窗口与系统托盘**：`ShellDiagnosticsManager` 按唯一 ID 管理插件导出的非模态诊断窗口（`IClientDiagnosticsWindow`），重复点击直接前置已有窗口而不重建面板，关闭时隐藏、仅在应用退出时销毁并归还插件。`ClientTrayHost` 托管系统托盘生命周期，自动从 `ClientPluginRegistry` 同步插件命令。
- **侧栏折叠**：标题栏按钮切换并持久化展开状态。折叠时只显示导航图标，悬停品牌图标或用键盘聚焦时显示展开按钮，悬停不改变布局。所有页面左边界随侧栏宽度同步变化。展开时支持长按拖拽调整导航顺序并持久化。
- **三态主题与插槽 DataContext 继承**：`ThemeService` 维护跟随系统（System）、浅色（Light）、深色（Dark）三态，显式选择优先于系统上报并通过宿主回调落盘。标题栏与底栏插槽的宿主内容直接通过窗口视觉树自然继承 `DataContext`；切勿在承载插槽的 `ContentPresenter` 上显式绑定 `DataContext`（哪怕绑回窗口自身），否则插槽内 XAML 声明的子绑定会在元素填充阶段失源并退回默认可见态。
- **用户卡片与菜单**：`IShellUser` 仅负责展示（姓名、账号、部门、首字母、头像），登录态归宿主管理。用户菜单保持宿主声明的顺序，隐藏项保留原顺序；账号菜单使用[窗口内浮层](client-controls.md#窗口外壳控件)承载 `PopupCard`。

### 宿主内存预算

[HostMemoryBudget](../Source/ClientFramework/Desktop/Services/HostMemoryBudget.cs) 在后台采样进程私有提交量 `PrivateUsage`。读取失败跳过本次采样。达到阈值时，用户输入可短暂推迟回收。UI 线程先释放可重建且未受保护的隐藏页，再执行一次压缩 GC。冷却期内须达到额外增长门槛才能提前重试。它只触发回收，与托盘等其他回收入口共用进程内互斥。

<a id="desktop-notifications"></a>

## 桌面通知窗口

桌面通知在显示前将单张卡片加入队列，`DesktopNotificationWindow` 按卡片内容同时测量宽高（`SizeToContent=WidthAndHeight`），保留宽高上限。桌面窗口不使用页内通知的滑动和淡出动画。多条通知按各自实测尺寸靠右下角堆叠。窗口和卡片共享圆角半径，Windows 原生区域规则见[弹出卡片](client-controls.md#native-popup-region)。

<a id="heron-client-launcher"></a>

## Heron.App（Client.Host）

通用启动器加载 Pregel 自动化工作台与显式装配的插件，无需 AI 运行时。

### 可选的 Desktop.AI 集成

消费方通过 [Heron.AI](../Source/AI/README.md) 提供运行时，按需注册侧栏、停靠面板、设置与会话模板。

[AI 会话模板](../Source/ClientFramework/Desktop.AI/AIChatTemplate.cs) 可新建或续接会话，默认只读。任务携带工作区、模型、提示词、权限与编排选项。每次运行限 30 分钟，取消时请求停止对应回合。目标会话已归档或删除时暂停仍指向该会话的计划。

[桌面自动化工具](../Source/AI/Runtime/Web/DesktopAutomation.cs) 把任务交给同一工作台。交互会话可经审批创建、更新或停用计划。保存手动 AI 任务要求可写权限，启动已有任务还要求完全权限、匹配的 ID 和名称及用户审批。启动后返回运行 ID。计划回合只能查询自身计划或停用后续触发。

插件目录与版型选择、独立启动验证和双主题截图见[客户端插件装配](client-plugins.md#装配与独立运行)。

<a id="plugin-host-core"></a>

## 插件宿主内核（ClientPluginHostCore）

`ClientPluginHostCore` 提供与具体产品解耦的插件启动管线：从运行目录读取随包插件、版型配置与 `host-api.json` 策略，优先加载已验证健康或试用中的版本组（若已安装版本组因依赖损坏无法解析，则自动回退至随包版本并给出恢复提示），按依赖拓扑顺序激活各启动模块。

每个包有独立 DI 容器。插件用 `ImportOptional<T>` 访问声明的依赖，宿主用 `ClientPluginRegistry.ImportVisible<T>` 枚举可见服务。启动失败时逆序停止已启动模块并撤销命令、页面、状态项和服务。`restart_required` 插件停用后须重启才能再启用。需要机器可读回执的宿主可集成 `ClientSmokeRun` 处理 `--smoke-result`。

宿主可启用两项平台策略：
1. **仅随包模式（Bundled-only）**：只加载当前平台随宿主分发的插件包，不改写已安装版本记录。
2. **跟随版型模式（Follow shipped edition）**：忽略版型之外的历史已安装插件，并将低于随包版本的旧固定版本自动抬升至随包版本。

<a id="local-plugin-import"></a>

### 本地补充插件

宿主可开放用户手动导入本地 ZIP。归档根目录须有 `plugin.json`，插件会以受信任的进程内代码运行。补充插件使用独立的用户和版型激活记录，只有明确导入的版本才参与启动。随包目录的全部插件 ID 均保留给宿主，包括当前版型未选中的候选包。

[LocalPluginCatalog](../Source/ClientFramework/Plugins/LocalPluginCatalog.cs) 供桌面导入与无界面安装器共用。按已选的随包组合校验接口和依赖，在更新锁内暂存，不执行代码或替换已有待激活记录。宿主升级后同 ID 的随包插件优先。有兼容问题的补充插件单独停用。试用组合校验失败或启动失败时恢复上次健康组合。

`ClientPluginHostCore` 导入后可立即激活单个声明 `update_mode: hot_reload` 的本地包，也可调用 `TryApplyPendingLocalPluginAsync` 激活已暂存的包。正在运行的旧实例也须支持热替换。存在运行中的必需消费者、缺少已启动的必需依赖或需要同时切换多个包时，更新留待重启。停用选择和按需启动策略继续生效。

宿主可调用 `ClientPluginHostCore.TryRestartPluginAsync(id, restorePage)` 在当前版本上重启已启用且正在运行的热重载插件。该操作与换包共用停止、重新实例化和失败恢复逻辑，不改版本记录和启停偏好。存在运行中的必需消费者时返回 `false`，原实例继续运行。插件市场仅为可重启的插件提供此操作。

[PluginLifecycle](../Source/ClientFramework/Plugins/PluginLifecycle.cs) 在同一进程内撤销旧注册、停止模块并释放私有服务和加载上下文，再从新版本目录创建整个插件。宿主可在提交前重建当前页面。新实例启动、页面重建或激活记录写入失败时，先撤销新实例，再按原版本重建旧实例。停止失败时保留资源并报告错误，禁止同时运行两个版本。版本切换复用启动试用记录和更新锁。进程中断后下次启动回到健康版本。宿主不迁移业务状态，程序集由运行时异步回收。

<a id="host-interface-identity"></a>

## 宿主接口版本（`host_api`）与二进制兼容

宿主 `host-api.json` 和插件 `plugin.json` 都须声明 `host_api`。版本格式为 `major.minor`，单整数按 `major.0` 解析，独立于 NuGet 与程序集版本。

[PluginSDK.props](../Compatibility/PluginSDK.props) 指定当前插件编译目标为 `net11.0`。宿主 `5.2` 保留 `5.0` 和 `5.1` 契约。Dock 工作台 `ClientPluginTab` 从 `5.1` 开始提供，使用[独立文档页签](client-plugins.md#document-tabs)的插件须声明最低版本 `5.2`。编译目标和接口版本分别管理。

- 激活要求主版本相同，宿主次版本不低于插件要求。格式错误或不匹配时拒绝激活并报告所需版本和当前版本。
- 增加可选能力、共享程序集或带默认实现的接口成员时升次版本。删除、重命名、无类型转发的迁移、修改签名、增加抽象接口成员或改变契约语义时升主版本。参见[打包兼容基线](package-workflow.md#versions-and-source-paths)。
- 锁文件存储规范化的 `major.minor`。组装缓存指纹包含该版本和依赖解析器实现版本。

<a id="shared-assembly-compatibility"></a>

## 共享程序集兼容与私有依赖隔离

`host-api.json` 按程序集名和前缀声明共享范围，共享程序集统一绑定宿主实例。复制与加载时都校验身份。宿主可显式声明经审查的同主版本身份映射或同主次版本补丁兼容范围。

.NET 平台程序集由运行时清单识别，不进入宿主共享程序集的启动预加载列表；插件仍按既有平台绑定规则解析。仅因名称匹配 `System.*` 的非平台依赖仍遵循宿主声明的共享策略。

桌面宿主可指定少量共享程序集按需加载。它们仍须匹配共享策略与宿主依赖范围，首次请求从默认加载上下文取得宿主实例，各插件共用该实例并继续按原规则校验版本，不回退到插件私有副本。

组装和加载共用[程序集兼容规则](../Source/ClientFramework/Plugins/PluginAssemblyCompatibility.cs)。对于宿主声明共享、由 NuGet 提供的部分框架依赖（如 `System.Collections.Immutable`），只允许清单内的中性区域性程序集在 8 至 11 之间向上绑定。名称和公钥标记必须匹配。此规则不扩展到其他 `System.*`、`Microsoft.Extensions.*` 或插件契约。

其他私有依赖从插件包解析到自己的 `AssemblyLoadContext`。缺失时抛出 `FileNotFoundException`，禁止回退到宿主默认上下文。插件携带的框架扩展库若版本高于当前运行时提供的版本，可以使用包内副本。

<a id="packaging-policy-and-atomic-delivery"></a>

## 打包策略与原子交付

`ProjectBuildInputs` 用已安装的 .NET SDK 评估条件、导入、项目引用和链接文件。遍历依赖时不执行编译。`PluginAssemblyPlan` 为一次组装固定目标平台、宿主 API、依赖顺序和包集合。

`PluginBuildPlan` 依照版型、目标平台与必需依赖选择源码项目，外部包优先于同 ID 源码。并行编译时可通过 `SourceProjects` 暂缓解析版型声明的外部插件，最终交付仍须用实际包解析完整依赖图。显式指定宿主与包清单时，组装器不扫描本地编译输出。

`PluginEditionPackaging` 在交付暂存目录中共享子进程依赖，移动入口前先核对所有入口和依赖内容，冲突时保留原文件。未声明文件检查合并同一插件各模块的依赖清单，子进程使用独立清单，动态加载例外按相对路径指定。

`ClientProductAssemblyCLI` 优先使用宿主的 `FileFilterFactory`。未提供过滤器时，仅 Debug 默认使用 `PlatformRuntimeFileFilter` 筛选 `runtimes/<rid>/`。文件复制和缓存共用过滤规则，`IPluginFileFilter.Fingerprint` 参与组装指纹。

`ComponentBuildCache`、插件组装和 `ClientProductAssembler` 同时核对输入与输出内容。记录损坏或任一侧 SHA-256 变化都要重建，即便文件长度与修改时间未变。写入组件回执前再次检查构建期间输入是否改变。

`PluginEditionAssembler` 在目标目录旁暂存插件、`edition.json` 和 `plugins.lock.json`，校验成功再切换。切换失败时恢复已移走的旧内容，成功后清理临时目录。

Windows 下，`ClientProductAssembler` 切换整包目录或回滚时遇到访问拒绝、共享冲突或锁冲突，仅在源目录仍存在且目标路径不存在时重试改名，累计等待最多 2 秒。重试期间复用已校验的暂存内容，持续失败则保留原有回滚及错误处理。

<a id="desktop-hot-reload"></a>

## 桌面热重载（Debug）

在 Heron 仓根使用 .NET 11 SDK 和 PowerShell 7 启动，Ctrl+C 结束监听。

```powershell
pwsh -File Watch-Heron.ps1
pwsh -File Watch-Heron.ps1 -Gallery
pwsh -File Watch-Heron.ps1 -PluginProject Examples/ClientControls/Gallery.Plugin/Heron.Plugin.Gallery.csproj -L2 -CheckUnload
```

默认打开独立宿主和[自动化页面](pregel-avalonia.md#执行与页面生命周期)。`-Gallery` 单独打开控件示例。`-PluginProject` 将指定项目加入 SDK 监听图，宿主不静态引用插件 DLL。项目须在输出根目录生成声明该 DLL 的 plugin.json。开发版组装与启用记录在宿主的 `obj/plugin-hmr` 下，与普通 Debug 版型分开。

L1 由 SDK 应用支持的 C# 修改。[ViewHotReload](client-controls.md#view-hot-reload) 刷新挂载的视图。外壳原地更新窗口装饰、主题绑定、侧栏已显示的图标和宿主用户菜单。设置和诊断窗口只替换标题栏，正文保持挂载。Desktop.AI 被宿主引用时可更新停靠标签、编排图、工作区文件树、文档标题、Git 和会话历史行以及终端绘制，沿用现有会话和编辑缓冲区。替换 AI 模块前检查所有标签，包括隐藏的未保存文档、表格编辑、正在执行的文件操作、会话导入和终端进程。窗口初始化及启动服务的构造逻辑需重新创建对应实例。普通宿主监听使用 HotAvalonia 处理 AXAML。侧栏与底栏样式分别在 `ShellSidecar.axaml` 和 `ShellLayout.axaml` 中声明，宿主窗口重载时清空自身样式不会移除导航选中指示、图标或底栏按钮的样式。

### 插件热替换（L2）

独立宿主的 `-L2` 一次监听一个项目，要求清单声明一个 `hot_reload` 启动模块。该模块可注册多个页面。此模式关闭独立宿主的全域 HotAvalonia，保存项目中的 AXAML 或模块注册代码会触发插件编译。Gallery 只在此模式下允许整模块替换。当前页面可通过 `IDevelopmentViewState` 传递字符串状态。

集成宿主可向 `ClientPluginHostCore.WatchDevelopmentBuildsAsync` 传入多个明确选中的项目输出，并为宿主自身的非可卸载程序集单独启用 AXAML 监听。每个项目输出一个启动模块。构建完成时 `PluginWatch.targets` 在输出目录旁写入同名 `.ready` 标记。宿主校验清单、程序集标识和私有依赖，只加载带新 MVID 的入口副本。注册 Avalonia 属性的控件应由共享程序集持有属性定义，避免全局注册表长期引用已卸载类型。

`TryApplyDevelopmentBuildAsync` 只替换运行中的同清单模块。清单允许热更新或模块通过 `CanReloadForDevelopment` 同意后，宿主还会检查使用方、工具调用、页面和窗口。繁忙时只保留最新构建。明确指定的预编译单页包可走页面释放协议，要求页面允许释放、没有常驻页面或服务等其他注册，且包文件及托管程序集标识保持一致。普通版本选择与发布版重启策略不变。

替换顺序为停止、注册、恢复页面、确认版本。注册或页面恢复失败时尝试重新激活上个版本。停止失败时保留资源等待关闭。清单、依赖、项目结构变化或回退失败需重启监听。

同一页面在 `NativePageDeck` 中重建后，名称唯一的滚动容器恢复偏移量，原先获得焦点的普通文本框恢复焦点和选区。只有未绑定的文本框恢复输入内容。密码框、模板部件和重复名称不参与状态迁移。宿主只保留标量值，页面切换后不再套用之前的状态。

`Plugin L2 applied` 表示新模块已经启用，`previous ALC collected` 表示旧程序集上下文已经回收。UI 空闲时清理属性及序列化缓存。默认先等待自然 GC，连续替换结束一分钟后如仍有旧上下文，后台每分钟尝试一次回收，最多三次。Windows 尚未释放暂存文件时，后台最多重试清理八次。`-CheckUnload` 在最后一次切换后五分钟内触发诊断 GC。单个插件有八代存活时暂停替换并定期触发回收，释放后继续处理最新构建。
