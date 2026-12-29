---
type: architecture
covers: [Source/Core/**]
---

# Heron.Core

`Heron.Core` 是仅依赖 .NET 11 基础类库的公共库。桌面、服务端、CLI 和插件共用基础能力，产品目录定位和业务配置由接入方提供。

<a id="scope"></a>

## 职责边界

| 模块 | 契约 |
| --- | --- |
| [ProcessRunner](../Source/Core/Process/ProcessRunner.cs) | `DefaultProcessRunner` 支持超时和取消。默认捕获完整输出。传入 `ProcessOutputCapture` 时，stdout 与 stderr 分别按字符数和 `MaxLinesPerStream` 保留尾部，互不挤占 |
| [OwnedProcessRegistry](../Source/Core/Process/OwnedProcessRegistry.cs) | 调用方以字符串标记所属范围并定义分类，框架只提供 `OwnedProcessRegistry.DefaultDomain` 作为空值或未指定时的默认值。终止前按 PID 查找进程并复核启动时间，登记时取得了可执行文件路径才额外比对路径，避免误杀复用 PID 的进程 |
| `Process` 平台工具 | `InstalledToolLocator` 查找内置工具与 `PATH`。Windows 的 `WindowsProcessInventory` 和 `WindowsFileLockInventory` 分别查询进程树和文件占用 |
| `Config` | `JsonConfigurationStore` 线程安全地读取和缓存 JSON 配置节，`IConfigurationModule<T>` 与 `ConfigurationContext` 负责强类型解析 |
| `Scheduling` | `DailyTaskRunner` 按每日固定时刻调度 |
| `Utils` | `PathSafety.SanitizePathSegment` 清理单个路径段的 `..`、分隔符和非法字符，`SanitizeFileName` 先取末级文件名。`FnMatch` 按忽略大小写的 `*`、`?` 通配符匹配 |
