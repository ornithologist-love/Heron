---
type: architecture
covers: [Source/Core/**]
---

# Heron.Core

`Heron.Core` 是零外部依赖的纯 BCL（`net8.0`）基础库，供桌面宿主、服务端、CLI 与插件共同引用，不向调用方引入任何 UI、Web、日志或下载框架依赖。

<a id="scope"></a>

## 职责边界

- **子进程执行与生命周期（`Heron.Core.Process`）**：
  - `DefaultProcessRunner`（`IProcessRunner`）提供带超时、取消与有界输出捕获的子进程执行能力；标准输出（stdout）与标准错误（stderr）各自独立按字符上限和单流尾部行数上限（`MaxLinesPerStream`）淘汰早期输出，互不挤占。
  - `OwnedProcessRegistry` 与 `OwnedProcessDomains` 通过进程 PID、启动时间与可执行文件路径三重校验登记子进程，防止 PID 复用误杀无关进程。
  - `InstalledToolLocator` 负责按约定顺序检索内置工具与环境变量 `PATH`；`WindowsProcessInventory` 与 `WindowsFileLockInventory` 提供 Windows 进程树与文件句柄占用检查。
- **模块化配置读取（`Heron.Core.Config`）**：
  - `JsonConfigurationStore` 提供线程安全的 JSON 配置节读取与缓存；`IConfigurationModule<T>` 与 `ConfigurationContext` 提供可组合的强类型配置解析。
  - 产品级目录定位（如 `ConfigServices`）留在接入方维护，不进入基础库。
- **定时调度（`Heron.Core.Scheduling`）**：`DailyTaskRunner` 提供与宿主无关的每日固定时刻循环调度计算。
- **路径安全与通配匹配（`Heron.Core.Utils`）**：`PathSafety` 将路径穿越片段（`..`）及非法文件名字符清洗为安全下划线；`FnMatch` 提供大小写不敏感的通配符匹配。
