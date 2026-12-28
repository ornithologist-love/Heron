---
type: architecture
covers: [Source/Perforce/**]
---

# Heron.Perforce

`Heron.Perforce` 是可选的独立 Perforce 传输与会话池库（`net8.0`），不合入 `Heron.Core`，避免不需要 Perforce 的消费方携带 `p4api.net` 原生库体积。日志仅依赖 `Microsoft.Extensions.Logging.Abstractions`，由宿主通过 `P4Logging.LoggerFactory` 或构造参数按需接入。

<a id="session-pool"></a>

## 会话池与连接边界

- **显式身份复用与隔离（`P4NetSessionPool<TSession>`）**：
  - 显式指定 `(port, user, client)` 时，同一工作区及其子目录复用同一个连接；账号、服务地址或工作区任一不同均严格隔离。
  - 环境身份未完全解析（缺 `port`、`user` 或 `client` 任一项）时，保留工作目录边界，不在子目录间共享连接。
- **容量、排队与释放**：
  - 最大容量为 `Capacity`（5）；满池时新身份请求异步排队，取消等待者不影响已租出的会话，相同身份仍可排队复用。
  - 空闲会话按 LRU 淘汰，并在空闲超时后清理释放；正在租出的会话不会被后台清理回收。
  - 池释放后，排队中的请求以 `ObjectDisposedException` 结束，且每个会话资源仅释放一次。

<a id="live-client-files"></a>

## 工作区文件查询

`LiveClientFiles` 批量核对明确的文件路径，只返回当前视图已映射且最新版本可用的文件。同批中部分路径不存在或被视图排除时，保留已返回的有效文件。如果同时收到连接、权限等其他错误，整批查询失败，调用方不得使用部分结果。这个规则只适用于查询，同步和同步预估仍要求显式文件存在。

P4.NET 的目录浏览、工作区文件查询、同步预估和同步遇到连接中断时按 `SyncRetryCount` 重连重试。TCP 收发失败和 Windows 连接重置都归入连接错误。查询和预估只统计最后一次成功返回的文件，任何一次失败的部分结果都丢弃。权限和身份错误优先于连接错误，不能触发重试。

<a id="workspace-queries"></a>

## 只读工作区查询

`P4WorkspaceQueries` 复用宿主注入的 `IP4Transport`。显式服务器和登录名优先于默认环境；连接的登录身份不随 Client Owner 改变。代理连接保留实际命令路由，服务端地址单独提供给调用方识别来源。调用方可以指定 Owner 查询，也可查询所有可见 Client，并自行决定 Host、Root 及去重规则。

Client View 与 Stream 的编号字段按数值顺序读取；View 解析保留带空格的引号路径和排除映射。路径映射返回传输层结果，不由框架推断本地文件是否已同步，也不执行同步或修改配置。

<a id="environment-repair"></a>

## 环境修正与本地配置合并

- `P4NetTransport.MergeConfigText` 按键大小写不敏感替换托管键（`P4USER`、`P4PORT`、`P4CLIENT` 等），保留用户注释、无等号行与原换行符，并裁剪追加前的多余尾随空行。
- `P4NetTransport.DeleteBackups` 容忍缺失文件，清理失败仅记录错误列表而不抛出，避免掩盖主流程异常。
- `RepairEnvironment` 在写入任何文件前拒绝含换行符的身份参数、不存在的工作区根目录或越出根目录范围的子目录路径。
