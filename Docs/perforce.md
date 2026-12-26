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

<a id="environment-repair"></a>

## 环境修正与本地配置合并

- `P4NetTransport.MergeConfigText` 按键大小写不敏感替换托管键（`P4USER`、`P4PORT`、`P4CLIENT` 等），保留用户注释、无等号行与原换行符，并裁剪追加前的多余尾随空行。
- `P4NetTransport.DeleteBackups` 容忍缺失文件，清理失败仅记录错误列表而不抛出，避免掩盖主流程异常。
- `RepairEnvironment` 在写入任何文件前拒绝含换行符的身份参数、不存在的工作区根目录或越出根目录范围的子目录路径。
