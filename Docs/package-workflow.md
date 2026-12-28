---
type: guide
covers: [Version.props, Directory.Build.props, Directory.Build.targets, Directory.Packages.props, Pack.ps1, Pack.Server.ps1, Compatibility/**, LICENSE]
---

<a id="package-workflow"></a>

# 框架打包与交付流程

Heron 独立于下游宿主应用构建并交付框架包。默认打包输出目录为工作区 `Publish/Heron`（不进入 Git）；可在发布时通过显式参数指定其他包源路径，打包脚本绝不隐式修改下游项目的项目引用或包版本配置。

`Source/AI` 使用[独立的构建流程](../Source/AI/DEVELOPMENT.md)。`Pack.ps1` 负责框架包和配套服务，AI 运行包和桌面应用由 AI 入口单独交付。

## 包组成与仓库约定

- **许可证与溯源元数据**：根目录的 MIT 许可证（`LICENSE`）通过共享构建属性打入所有 NuGet 包与服务端归档，包元数据记录公开仓库地址与 SourceLink 源码提交哈希。`Heron.ClientControls` 额外内置 `THIRD-PARTY-NOTICES.md`，保留所改编控件与图标的原始开源声明。
- **字体裁剪字符清单（`Heron.FontCharacters.txt`）**：`Heron.ClientControls` 与 `Heron.Pregel.Avalonia` 在构建时自动扫描各自 XAML 属性与文本中的 Unicode 标量值，按升序将去重后的大写码点（每行一个 `U+XXXX`，UTF-8 编码）写入包内 `build/Heron.FontCharacters.txt`，供执行字体子集裁剪（Font Subsetting）的宿主与自身字符集合并。
- **目录与可打包边界**：源码统一位于 `Source/`，长期架构与指南文档位于 `Docs/`，临时过程记录放入已忽略的 `.work/`，框架发布包输出至不进 Git 的 `Publish/Heron`；其他构建交付物输出至 `Binaries/Heron`。`Source/` 下对外发布的框架库显式声明 `IsPackable=true` 且包名统一以 `Heron.` 开头；控件 Gallery 与示例工程保持不可打包，独立 Pregel CLI 则打包为 .NET 工具包 `Heron.Pregel.Cli`。

<a id="versions-and-source-paths"></a>

## 版本管理、API 兼容基线与符号路径

- **统一版本锁定**：`Version.props` 统一定义所有框架包的发布版本号，`Directory.Packages.props` 集中管理外部 NuGet 依赖版本。`Pack.ps1` 在打包前逐项核对各项目的实际 `PackageVersion`，防止个别项目私自覆写版本号导致同批次发布分裂。
- **稳定的程序集身份**：`AssemblyVersion` 默认保持稳定（如 `1.0.0.0`），不随 NuGet 包版本递增，从而让非破坏性升级无需重编下游插件。但固定程序集版本不能替代重命名兼容——若修改程序集名、命名空间或持久化类型名，仍须在宿主侧显式注册身份迁移映射。
- **API 兼容基线门禁**：`Heron.ClientFramework.Abstractions` 与 `Heron.ClientControls` 启用 .NET Package Validation，直接与仓内 `Compatibility/` 已提交的基线包比对（无需联网或依赖下游仓库）。
  - 基线包锁定当前 `host_api` 主版本（major）支持的最小契约表面，向后兼容的次版本升级保持该基线不变。
  - **在相同 `host_api` 主版本内严禁添加 API 兼容抑制文件（`ApiCompatSuppressionFile` / `CompatibilitySuppressions.xml`）**；若确需引入经评审的破坏性变更，必须同步提升 `Source/Client.Host/host-api.json` 的主版本号（详见[宿主接口版本](client-framework.md#host-interface-identity)），并在该主版本发布后更新基线包。
- **Debug 与 Release 符号路径契约**：
  - `Debug` 构建使用独立便携式符号（`DebugType=portable`）并保留本机物理源码路径，支持断点源码调试与 AXAML 热重载。
  - `Release` 构建开启确定性编译（`Deterministic=true`），通过 `PathMap` 将仓库物理根目录统一映射为虚拟根 `/_/Heron/`，并将符号直接嵌入程序集内部（`DebugType=embedded`），彻底杜绝后处理工具向发布产物写入本机物理 PDB 路径。

<a id="build-and-deliver"></a>

## 构建与交付命令

- **仅预览打包计划（不触发编译）**：
  ```powershell
  pwsh -File ./Pack.ps1 -List
  ```
- **标准全量构建与本地交付（.NET 包 + Go 服务端）**：
  ```powershell
  pwsh -File ./Pack.ps1
  ```
  仅构建 .NET NuGet 包可使用 `pwsh -File ./Pack.ps1 -NuGetOnly`；仅构建 Go 租户控制服务归档可使用 `pwsh -File ./Pack.ps1 -ServerOnly`。
- **同步核心包到指定包源（`-Feed`）**：
  默认输出目录接收全部可打包项目（含 `Heron.Pregel.Cli`）；若指定 `-Feed`，脚本会将 `FeedPackageIds` 列出的核心消费库（`Heron.Core`、`Heron.ClientControls`、`Heron.ClientFramework.Plugins`、`Heron.ClientFramework.Packaging`、`Heron.ClientFramework.Abstractions`、`Heron.ClientFramework.Desktop`、`Heron.ClientFramework.Desktop.AI`、`Heron.Perforce`、`Heron.Pregel`、`Heron.Pregel.Automation`、`Heron.Pregel.Avalonia`、`Heron.AutomationTenants`）同步复制到该包源目录（相对路径始终以 Heron 仓根为基准解析）。主仓开发构建不使用这些包，包源只供发布线使用：
  ```powershell
  pwsh -File ./Pack.ps1 -Feed <包源目录>
  ```
- **预检模式（`-ValidateOnly`）**：
  `pwsh -File ./Pack.ps1 -ValidateOnly` 在允许工作区存在未提交改动的前提下，完整运行 .NET 打包、API 兼容性基线校验与归档结构检查，但不向输出目录交付任何文件，适合在提交公开 API 改动前本地自检。
- **全批暂存、文件锁与同版本防篡改保护**：
  - 正式交付要求 Git 工作树干净。所有项目先在临时暂存区完成打包与符号校验，最后通过 `.heron-pack.lock` 互斥锁一次性写入目标目录。
  - **同版本归档不可变**：若目标目录已存在同名同版本的 `.nupkg`，仅当新旧归档的字节 SHA-256 完全一致时才允许幂等复用；若同版本号的归档字节发生任何差异，脚本立即报错中止且完整保留原有归档文件。

<a id="server-artifacts"></a>

## 服务端归档交付（Server Artifacts）

`Pack.ps1`（或 `pwsh -File ./Pack.ps1 -ServerOnly`）同时构建 [AutomationTenants 服务端](automation-tenants-server.md)的发布归档，输出至 `Publish/Heron/Heron.AutomationTenants.Server.<版本>.<runtime>.tar.gz`（及配套 `.sha256` 校验文件）：

- **构建工具链与目标平台**：Go 编译复用模块标准缓存，可通过 `-GoExecutable` 或环境变量 `HERON_GO` 指定工具链路径。默认目标平台为 `linux-amd64`，本地集成测试可传 `-ServerRuntime windows-amd64`。
- **确定性归档与不可变校验**：归档内包含去符号静态编译的可执行文件、`LICENSE` 以及记录源码提交哈希与各文件字节长度、SHA-256 的 `manifest.json`。所有 tar 条目的路径、权限位（可执行文件 `0755`，其余 `0644`）、UID/GID（`0/0`）与时间戳（Unix Epoch）均完全确定；同版本号归档若字节哈希不同同样拒绝覆盖。
- **零私有配置**：框架交付的服务端归档不包含任何 `systemd` 单元文件、私钥或租户配置，这些部署期配置由接入方独立持有。
