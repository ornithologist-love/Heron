---
type: guide
covers: [Examples/ClientControls/Gallery.Plugin/**, Source/Client.Host/**, Source/ClientFramework/Abstractions/IClientPluginModule.cs, Source/ClientFramework/Desktop/Runtime/ClientPluginRegistry.cs]
---

# 客户端插件：规则、写法与装配

客户端插件的交付单元是一个**独立的包目录**：根目录放置 `plugin.json` 清单，内部包含插件主程序集及其私有依赖。宿主应用既不直接引用插件源码，也不扫描任意目录自动加载，而是严格只装配版型（Edition）清单中显式点名的插件 ID。

本篇以控件示例插件 `Examples/ClientControls/Gallery.Plugin` 为例，说明编写与装配客户端插件的完整规范；底层加载与隔离机制见 [ClientFramework 插件模型](client-framework.md)。

## 规则

1. **只依赖框架契约与共享库**：插件编译期只能引用 `Heron.ClientFramework.Abstractions`（模块、页面、命令、状态栏契约）以及宿主在 `host-api.json` 中声明共享的程序集（如 `Heron.ClientControls`、Avalonia 等），严禁引用宿主可执行文件或宿主私有源码。
2. **插件间零直接引用，协作走可选服务句柄**：插件之间不得互相添加项目或程序集引用。需要跨插件协作时，提供方通过 `context.Export<T>` 导出共享契约接口，使用方通过 `ImportOptional<T>(pluginId)` 获取服务句柄并在每次操作时读取 `handle.Value`。句柄会动态跟踪提供方的注册、撤销与依赖版本范围；当提供方未启用、已卸载或版本不兼容时，`Value` 返回 `null`，使用方据此优雅降级。
3. **共享库不打包，私有库自包含隔离**：对宿主共享的程序集必须声明 `Private="false"` 或 `ExcludeAssets="runtime"`，不在插件包内保留副本；若插件包内残留了身份不一致的共享 DLL，装配阶段会直接拒绝。其余私有依赖随插件包分发，在插件专属的 `AssemblyLoadContext` 中隔离运行；若插件携带了比宿主运行时更新的框架扩展库（如在 8.0 运行时上使用 9.0 扩展包），运行时会优先加载插件自带的版本。
4. **`host_api` 主版本一致、次版本向后兼容**：`host_api` 的主版本（major）必须与宿主完全一致，且宿主的次版本（minor）必须不低于插件声明的次版本。只有发生破坏性契约变更时才提升主版本。
5. **UI 布局归宿主，插件只做声明式贡献**：插件通过上下文注册页面、命令和底栏状态项，由宿主统一决定呈现位置与显隐时机；插件不得自行篡改宿主的标题栏或用户菜单。
6. **注册即撤销，卸载零残留**：每次调用 `RegisterPage`、`RegisterCommand`、`RegisterStatus` 或 `Export` 均返回 `IDisposable`；插件必须在 `StopAsync` 中释放所有句柄（若 `StartAsync` 中途抛错，框架也会自动回滚撤销），确保停用或升级后不留残余入口。

## 最小实现范式

一个插件模块只需实现 `IClientPluginModule` 接口：

- **`ConfigureServices`**：向插件私有的 `IServiceCollection` 注册内部服务，该容器与其他插件完全隔离。
- **`StartAsync` / `StopAsync`**：在 `StartAsync` 中调用 `context.RegisterPage(...)` 注册页面（指定图标名、排序权重 `Order`；若包含原生 WebView 等不可重建视图，可设 `KeepMounted: true`），并在 `StopAsync` 中释放注册句柄。完整代码可直接参考 `Examples/ClientControls/Gallery.Plugin/GalleryModule.cs`。
- **工程配置与打包输出**：包目录根部的 `plugin.json` 声明 `schema_version`、`id`、`display_name`、`version`、`host_api`、`update_mode`（如 `hot_reload` 或 `restart_required`）及 `modules` 入口列表。项目文件（参考 `Heron.Plugin.Gallery.csproj`）开启 `EnableDynamicLoading`、将共享引用设为不复制，并在构建后自动生成 `plugin.json`。执行 `dotnet build Examples/ClientControls/Gallery.Plugin -c Release` 即可将完整插件包输出至 `Binaries/Heron/Plugins/<id>/<version>/`。

## 侧栏图标

插件可以在 `plugin.json` 同目录提供 `navigation.png`，供包内页面共用。把两个等大的正方形上下排列，上半为常态，下半为选中态。宿主用透明度作为蒙版，按当前主题着色。图片宽度最多 512 像素，高度为宽度的两倍，文件最多 128 KiB。

页面注销后，宿主不再从原包读取图标。图片缺失、格式错误或超出限制时，宿主沿用原有的图标选择逻辑。请继续填写页面的 `Icon` 字段，以便未支持蒙版的宿主也能显示入口。

## 装配与独立运行

把插件包放进目录不会使其自动生效，必须通过命令行参数或版型配置显式装配：

- **使用 Heron 独立启动器直接冒烟单测插件包**（无需任何业务产品宿主）：
  ```powershell
  dotnet run --project Source/Client.Host -- --plugins ../Binaries/Heron/Plugins/heron.gallery/0.2.12 --smoke
  ```
  `--plugins` 可重复传入多个包目录或包根目录；不传 `--edition` 时默认启用找到的全部插件。
- **使用版型（Edition）选择与排序插件**：在版型 JSON 的 `plugins` 数组中列出目标插件项（包含 `id`、`title`、`enabled_by_default`；外部包附加 `is_external_package: true` 与相对版型文件的 `package_path`），随后通过 `dotnet run --project Source/Client.Host -- --edition my-edition.json` 启动。版型点名但缺失插件包时，组装与启动直接失败，绝不静默回退到旧产物。

## 验证清单

- **`--smoke` 启动冒烟**：自动完成组装、启动各插件并打印每个插件的运行状态与已注册页面；任一插件激活失败时进程以非零退出码终止。
- **`--capture <目录>` 双主题无头截图**：在 Headless 模式下渲染窗口并输出浅色、深色两张截图，用于快速核对插件页面在宿主外壳中的视觉表现。
- **职责解耦验证**：插件只验证自身页面与功能；宿主的标题栏品牌、登录态与全局菜单由宿主工程独立验证。
