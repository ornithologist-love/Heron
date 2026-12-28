<a id="automationtenants-server"></a>

# AutomationTenants 服务端开发指南

- 修改租户边界、通信协议或持久化状态前，先读 [服务端架构与契约](../../../Docs/automation-tenants-server.md)。
- 使用 Go 1.27，源码与标准 Go 编译缓存留在本模块内，不要创建隔离的临时编译工程。
- 本地编译：`go build -trimpath -o bin/ ./cmd/heron-automation-tenants`；通过 `--config <private.json>` 启动。
- 框架门禁检查：`go test ./...`、`go vet ./...`、`gofmt`。每个测试函数上方必须带有 `// Anchor: Docs/...` 注释指向其守护的成文契约，且只使用隔离的 Mock 租户与临时目录状态。
- 版本化发布归档统一通过仓库根入口 `pwsh -File ./Pack.ps1 -ServerOnly` 构建（详见[框架打包流程](../../../Docs/package-workflow.md)），默认目标平台为 `linux-amd64`。
- 服务仅监听本地回环地址（Loopback），人员身份由前置宿主 HTTP 网关校验；不要在服务内添加设备密钥、配对、凭据签发或流程源码审批写操作。
- 机器的租户与机器池归属来自宿主配置与管理接口；保持既有路由、JSON `snake_case` 字段、租户状态结构及原始 UTF-8 字节回执语义不变。
- 每个数据根目录严格单写入者互斥；流程发布账本（`approved_workflows_path`）为只读外部契约，仅由发布宿主写入。
- 严禁在日志中打印请求头、凭据、完整请求体或私有配置；私有配置、运行状态、编译产物与日志不得进入 Git。
