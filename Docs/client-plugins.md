---
type: guide
covers: [Source/ClientFramework/PluginSupport/**, Source/ClientFramework/Packaging/Publish-ApplicationPlugin.ps1, Examples/ClientControls/Gallery.Plugin/**, Source/Client.Host/**, Source/ClientFramework/Abstractions/IClientPluginModule.cs, Source/ClientFramework/Desktop/Runtime/ClientPluginRegistry.cs]
---

# 客户端插件：规则、写法与装配

一个插件包由根目录的 `plugin.json`、入口程序集和私有依赖组成。宿主通过版型或显式包路径选择插件。完整示例见 [Gallery.Plugin](../Examples/ClientControls/Gallery.Plugin/)。

## 规则

- 依赖[插件契约](../Source/ClientFramework/Abstractions/IClientPluginModule.cs)和宿主 SDK，禁止直接引用宿主程序或其他插件。共享程序集引用用 `Private="false"` 或 `ExcludeAssets="runtime"`，私有库随插件分发。提交前核对 [host_api](client-framework.md#host-interface-identity) 和[依赖隔离](client-framework.md#shared-assembly-compatibility)。
- 插件声明页面、命令、底栏状态与可选侧栏动作，宿主决定如何呈现。标题栏、登录与用户菜单由宿主管理。
- 跨插件服务使用共享契约。提供方调用 `context.Export<T>(service)`，该方法返回 `void`，运行时负责撤销。使用方先在清单中声明依赖，再用 `ImportOptional<T>(pluginId)` 获取句柄。每次操作读取 `handle.Value`，提供方未启用、已卸载或版本不兼容时按 `null` 处理。未声明依赖会抛出异常。

## 最小实现范式

参照 [GalleryModule](../Examples/ClientControls/Gallery.Plugin/GalleryModule.cs) 实现 `IClientPluginModule`。

1. `ConfigureServices` 注册插件私有服务。
2. `StartAsync` 调用 `RegisterPage`、`RegisterCommand` 或 `RegisterStatus`，保存返回的 `IDisposable`。原生 WebView 页面可声明 `KeepMounted`。需要在 Dock 的 `+` 菜单提供单个工作台时导出 `ClientPluginTab`，重复选择定位到现有页签。多文档插件可导出[独立文档页签](#document-tabs)。
3. `StopAsync` 停止并等待自有任务，关闭窗口，解除事件订阅，释放这些注册。启动失败时由[运行时](client-framework.md#plugin-host-core)回滚。

支持[本地整包热替换](client-framework.md#local-plugin-import)的插件在清单声明 `hot_reload`，每次发包递增版本。Avalonia 按程序集名解析 `avares://`，包含样式或资源的私有程序集应使用带版本的名称，并从实际程序集名构造资源地址。

[示例工程](../Examples/ClientControls/Gallery.Plugin/Heron.Plugin.Gallery.csproj) 开启 `EnableDynamicLoading`，构建后生成清单。核对 `schema_version`、`id`、`display_name`、`version`、`host_api`、`update_mode` 和 `modules` 中的程序集与入口类型。

<a id="document-tabs"></a>

## 独立文档页签

插件通过 `context.Export(new ClientPluginDocuments(title, icon, create))` 注册入口。每次选择入口创建一个未命名页签。`create` 接收 `ClientDocumentContext`，根据 `InitialPath` 加载本地文件或创建空白文档，返回带关闭确认的 `ClientPluginTabView`。

在 UI 线程调用 `Open(path)` 打开文件。同一插件下重复打开同一路径会激活原页签，传入 `null` 则新建页签。另存前用 `IsOpenElsewhere` 检查目标，路径、标题或图标变化时调用 `Update(path, title, icon)`。布局按页签保存文件路径，移动或另存不改变页签身份。`Close()` 经过正常关闭确认。插件卸载时宿主释放视图，旧视图回调随即失效，重新注册后按保留的路径重建视图。插件负责保存文档内容。

<a id="application-plugin"></a>

## 启动独立应用的插件

产品实现 `IClientPluginModule`，选择平台、应用名、启动参数、页面内容和侧栏动作。Windows x64 插件可将下列源码编入本项目。

- [PluginApplication](../Source/ClientFramework/PluginSupport/PluginApplication.cs) 解析包内可执行文件，按独立参数启动进程。模块停止时释放注册与图标，应用进程由用户管理。
- [PluginActionPage](../Source/ClientFramework/PluginSupport/PluginActionPage.cs) 显示可用操作和错误。

产品构建在 Windows 上调用 [Publish-ApplicationPlugin.ps1](../Source/ClientFramework/Packaging/Publish-ApplicationPlugin.ps1)，提供应用和插件工程、必需文件与输出目录。脚本适用于单模块且无需额外私有 DLL 的启动插件。每个产品单独输出 `<id>-<version>-win-x64.zip`。

- 包根只放 `plugin.json`、`icon.png`、`navigation.png`、入口程序集与 `.deps.json`。
- `App/` 保存独立应用及其自包含运行时。这里的依赖按进程隔离，不能按宿主共享程序集清单裁剪。解包后验证启动、参数和退出。

## 侧栏图标

插件可以在 `plugin.json` 同目录提供 `navigation.png`，供包内页面共用。把两个等大的正方形上下排列，上半为常态，下半为选中态。宿主用透明度作为蒙版，按当前主题着色。图片宽度最多 512 像素，高度为宽度的两倍，文件最多 128 KiB。

页面注销后，宿主不再从原包读取图标。图片缺失、格式错误或超出限制时，宿主沿用原有的图标选择逻辑。请继续填写页面的 `Icon` 字段，以便未支持蒙版的宿主也能显示入口。

## 装配与独立运行

从 Heron 仓根执行。以下命令会替换独立宿主输出目录里的插件组合。`--data` 将验证状态单独保存。

```powershell
$project = "Examples/ClientControls/Gallery.Plugin/Heron.Plugin.Gallery.csproj"
dotnet build $project -c Release
$version = dotnet msbuild $project -nologo -p:Configuration=Release -getProperty:Version
$package = (Resolve-Path "../Binaries/Heron/Plugins/heron.gallery/$version").Path
$state = Join-Path ([IO.Path]::GetTempPath()) ("heron-smoke-" + [guid]::NewGuid())
dotnet run --project Source/Client.Host -- --plugins "$package" --data "$state" --smoke
```

`--plugins` 可重复指定包目录或递归搜索的根目录。不指定 `--edition` 时启用找到的全部插件。需要选择和排序时用 `--edition <文件>`，普通包仍由 `--plugins` 提供。版型声明的外部包设 `is_external_package: true`，`package_path` 相对版型文件解析。缺少选定的包会终止装配。

[版型解析器](../Source/ClientFramework/Plugins/PluginEdition.cs) 允许只写插件 ID。若提供展示元数据，`title`、`description`、布尔值 `enabled_by_default` 必须同时出现。

## 验证清单

- `--smoke` 检查插件宿主和自动化调度状态，随后报告插件状态与已注册页面。除退出码外，核对目标插件 ID、版本和页面。
- `--capture <目录>` 在无头窗口输出 `host-light.png` 和 `host-dark.png`，用于核对宿主当前页面的双主题布局。原生窗口、WebView 和应用启动仍在实际宿主验证。
