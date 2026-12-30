---
type: guide
covers: [Version.props, Directory.Build.props, Directory.Build.targets, Directory.Packages.props, Pack.ps1, Pack.Server.ps1, Compatibility/**, LICENSE]
---

<a id="package-workflow"></a>

# 框架打包与交付流程

从 Heron 仓根运行 [Pack.ps1](../Pack.ps1)。默认将 NuGet 包和 Go 服务端归档交付到工作区 `Publish/Heron`。脚本不修改消费方引用。Desktop.AI 包携带 Facade。宿主按[模块构建指南](../Source/AI/DEVELOPMENT.md)组装 Runtime 与 Web 资源，随自身版本交付。

<a id="build-and-deliver"></a>

## 构建与交付命令

| 目标 | 命令与效果 |
| --- | --- |
| 预览 | `pwsh -File ./Pack.ps1 -List` 评估项目元数据并输出 JSON，不编译。`Packages` 为完整清单，`FeedPackageIds` 为同步子集 |
| 本地预检 | `pwsh -File ./Pack.ps1 -ValidateOnly` 允许未提交改动，执行 .NET 打包、契约与归档检查，不交付、不构建 Go 服务 |
| 全部交付 | `pwsh -File ./Pack.ps1` 先交付 NuGet 包，再构建 Go 归档。可用 `-Output` 改目的目录 |
| 单独交付 | `-NuGetOnly` 只处理 .NET，`-ServerOnly` 只处理 Go。两者互斥，后者也不能与 `-ValidateOnly` 同用 |
| 同步包源 | `-Feed <目录>` 额外复制 `FeedPackageIds` 中的消费库。独立工具包 `Heron.Pregel.Cli` 只进完整输出。相对目录按 Heron 仓根解析 |

正式 .NET 打包检查整个 Heron 工作树，包括 AI 模块。Go 打包只检查服务源码、打包脚本、版本、许可证与 Go 工作区文件。相应输入有未提交变更时，正式打包会停止。

项目在正常的 `bin` / `obj` 下编译，归档先暂存。每个目标目录分别用 `.heron-pack.lock` 互斥。NuGet 先检查整批同名包，再逐个复制并复核 SHA-256。同版本只允许复用相同字节。输出目录、附加包源和 Go 归档各自完成交付，后一步失败时前面已写入的文件保留。

## 包组成与仓库约定

- `Source/` 下显式启用 `IsPackable` 的框架项目使用 `Heron.` 包名。示例和 Gallery 不打包。共享属性将 README 和 MIT 许可证放入 NuGet 包，控件另附第三方声明。
- `Heron.ClientFramework.Desktop` 必须包含 WebView2 Core 与许可证，`HeronAI.Facade.dll` 只随 `Heron.ClientFramework.Desktop.AI` 交付。
- `Heron.ClientControls` 和 `Heron.Pregel.Avalonia` 在打包时按 [Directory.Build.targets](../Directory.Build.targets) 扫描 AXAML 和 XAML，生成 `build/Heron.FontCharacters.txt`。UTF-8 文件每行一个 `U+XXXX`，按码点升序去重，供宿主合并字体子集。

<a id="versions-and-source-paths"></a>

## 版本管理、API 兼容基线与符号路径

[Version.props](../Version.props) 统一包版本，打包时逐项校验 `PackageVersion`。外部依赖由 [Directory.Packages.props](../Directory.Packages.props) 管理。`AssemblyVersion` 独立保持 `1.0.0.0`。如果改变程序集、命名空间或持久化类型名，宿主须显式迁移身份。

`Heron.ClientFramework.Abstractions` 和 `Heron.ClientControls` 用 .NET Package Validation 对照[仓内基线](../Compatibility/Baseline.props)。当前基线取自首次声明 `host_api 5.0` 的提交 `84e8925`，用 `0.6.21-hostapi.5.0` 区分基线包和交付包。跨框架时，SDK 的 ApiCompat 将基线包中的 `net8.0` 程序集与当前 `net11.0` 程序集逐项比较。同一 `host_api` 主版本保留最低契约，禁止用 `ApiCompatSuppressionFile` 或 `CompatibilitySuppressions.xml` 跳过破坏性差异。破坏性升级先提升[宿主接口主版本](client-framework.md#host-interface-identity)，发布后更新基线。

[共享构建属性](../Directory.Build.props) 在 Debug 保留物理源码路径和 portable PDB，支持断点和 AXAML 热重载。Release 默认映射到 `/_/heron/` 并嵌入符号。打包脚本检查成品程序集中的 PDB 路径。

<a id="server-artifacts"></a>

## 服务端归档交付

[Pack.Server.ps1](../Pack.Server.ps1) 为[租户控制服务](automation-tenants-server.md)生成 `Heron.AutomationTenants.Server.<版本>.<runtime>.tar.gz` 和 `.sha256`。默认 `linux-amd64`，通过 `Pack.ps1 -ServerOnly -ServerRuntime windows-amd64` 可选择 Windows。Go 工具链可用 `-GoExecutable` 或 `HERON_GO` 指定。

归档仅含去符号的可执行文件、`LICENSE` 和记录提交、文件长度与 SHA-256 的 `manifest.json`。tar 的 UID/GID 为 0，时间为 Unix Epoch，程序权限 `0755`，其余 `0644`。同版本内容不同会停止交付。服务单元、私钥与租户配置由部署方提供。
