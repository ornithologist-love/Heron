---
type: architecture
covers: [Source/AutomationTenants/DotNet/**, Tests/Heron.AutomationTenants.Tests/**]
---

# AutomationTenants 远程派发与租户运行时

`Heron.AutomationTenants` 把 [Pregel 自动化宿主](pregel.md)接到 [Go 租户控制服务](automation-tenants-server.md)。Worker 负责轮询、校验脚本、启动执行与回传结果，任务仍由 `AutomationHost` 排队。

## 宿主接缝与执行安全边界

[RemoteAutomationEnvironment](../Source/AutomationTenants/DotNet/RemoteAutomationEnvironment.cs) 由宿主提供状态目录、脚本目录、连接、鉴权头、发布查询和子进程管理。定时日历和租户目录缓存按宿主隔离。

目录上报读取任务登记与触发器。脚本路径、模板实例、套件和 Shared 安装版本均未变化时，Worker 复用上报版本。执行时只接受已登记的 `task_id` 和已安装的脚本根标识，拒绝远端指定的源码文件路径。每次准入都重新校验包内路径和内容哈希。

跨机子图默认从父任务同一脚本根解析。父模板可通过 `RemoteTask` 显式声明独立官方任务、目标编译图和入口路径。派发端先在目标图上核对原子图指纹及输入编码器，再使用目标任务的根图指纹和路径。调用 ID、父节点、输入、资源上下文保持不变。接收端仍在本机安装的根图中校验完整路径、根图指纹、子图指纹与编码器。

<a id="published-sources-and-snapshots"></a>

## 已发布脚本源、内容寻址快照与目录保护

1. [部署校验](../Source/AutomationTenants/DotNet/RemoteAutomationOfficialScripts.cs)同时核对脚本源码指纹和 `SharedSha256`。任一项与发布清单不符就停止安装。下载后先验证 ZIP 字节的 SHA-256，再验证解包内容，通过后才原子替换 Suite 和 Shared 目录。
2. 安装目录在 Windows 通过继承的 ACL 限制写入，在类 Unix 系统移除目录写权限。文件本身保留原属性，避免 `File.Copy` 将只读属性带到工作目录。
3. [快照库](../Source/AutomationTenants/DotNet/AutomationContentStore.cs)按内容将文件存入 `source-store/blobs/<sha256>`。版本目录优先用硬链接，不支持时复制。运行准入登记快照使用时间。回收时在锁内保留近 30 天用过的版本和每个 `SourceId` 最近使用的两个版本，再清理过期版本和无引用的文件。

<a id="delivery-and-logs"></a>

## 多租户轮询与增量日志

一台机器可在同一次轮询中接收多个租户的任务。运行、回执和日志归发起租户。[机器池子图](automation-tenants-server.md#pool-subgraph-delivery)认领后，目标解析为本机机器名，Worker 在下次轮询前保存派发身份。重连时先查找仍在独立子进程中运行的实例，同一调用复用已有执行。

- **进度**。服务器声明 `delta_reports` 后，只上报变化节点与摘要。排队和运行中的基线省略制品清单和证据目录，父节点省略子树。图结构变化、基线冲突或 Worker 重启时重发基线。审核时上报审核内容，终态上报完整快照。
- **日志**。[Utf8EventLog](../Source/AutomationTenants/DotNet/Utf8EventLog.cs) 按原始 UTF-8 字节推进游标，计入 `\n` 或 `\r\n`，末尾半行等补齐后再传。进入终态后继续上传剩余日志，按终态版本确认 `LogsComplete`。
- **重试**。状态或日志发送失败时保留已确认的游标，按运行分别退避。同一轮继续处理其他工作，已启动的任务不重复执行。

<a id="resources-and-recovery"></a>

## 分布式资源租约与故障恢复

宿主通过 `SharesManualLock` 指定与手动操作互斥的资源键。手动入口通过 `EnterManualDomain` 只申请本机文件锁。自动化取得服务端租约后还须在同一目录登记这些键，等待期间取消或超时会释放服务端租约。服务端已授权的父子图可以共享同一资源，手动操作须等待持有该键的所有自动化租约释放。

[RemotePregelResourceCoordinator](../Source/AutomationTenants/DotNet/RemotePregelResourceCoordinator.cs) 携租户 ID 和运行身份向 [Go 资源池](automation-tenants-server.md#tenant-resource-pools)申请 `Mutex`。独立 CLI 子进程可通过 `HERON_AUTOMATION_TENANT_ID` 继承租户。服务端按绝对时间 `QueueDeadlineUtc` 判定排队超时。

释放租约或撤回申请时，先将记录写入本地 `resource-releases` 目录，再发请求。正常释放尝试一次，排队期间取消遇到暂时性错误时最多尝试三次。每次超时 4 秒，重试间隔 1 秒。未确认的记录留在本地，由 `FlushReleasesAsync` 继续重试。
