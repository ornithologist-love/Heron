---
type: architecture
covers: [Source/Perforce/**]
---

# Heron.Perforce

`Heron.Perforce` 是独立的 .NET 11 传输与会话池库，按需引入 `p4api.net` 原生依赖。宿主通过 `P4Logging.LoggerFactory` 或构造参数提供日志。

<a id="session-pool"></a>

## 会话池与连接边界

[P4NetSessionPool](../Source/Perforce/Net/P4NetSessionPool.cs) 按 `(port, user, client)` 复用连接。任一身份字段缺失时，键还包含规范化工作目录，避免不同目录下的 `P4CONFIG` 相互影响。

- 相同键直接复用现有会话。新键遇到 5 个槽位已满时，先淘汰最久未用的空闲会话。只有全部租出时才异步等待，取消等待不影响已有租约。
- 后台每分钟检查一次，回收空闲至少 5 分钟的会话。释放池会唤醒等待者并以 `ObjectDisposedException` 结束请求，每个会话只释放一次。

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

- `RepairEnvironment` 在写入前拒绝包含换行符的身份参数、不存在的根目录或越出根目录的子目录。
- [MergeConfigText](../Source/Perforce/Net/P4NetTransport.Environment.cs) 按调用方提供的键集合替换 `P4USER`、`P4PORT`、`P4CLIENT` 等托管项。保留注释和其他配置，去除尾部空行，沿用原换行符。
- `DeleteBackups` 容忍缺失文件，清理失败只追加到调用方提供的错误列表，保留原始异常。
