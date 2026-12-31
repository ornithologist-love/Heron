---
type: architecture
covers: [packages/dsh-web/clients/**, packages/dsh-web/bridge/**, Runtime/Plugins/**, Runtime/Web/**, Runtime/ACP/**, Runtime/AGUI/**, Runtime/MCPHost.cs, packages/agent-plugins/**, scripts/plugin-bundles.mjs, scripts/pack-dsh-web.mjs, tools/agent-plugins/**]
---

# Heron.AI 扩展架构

## 1. 功能归属

内置页面与 .NET 服务的分工见[模块地图](module-map.md)。扩展根据所需权限选择交付方式。

| 需求 | 实现位置 | 生效方式 |
| --- | --- | --- |
| 业务目录、身份策略、品牌资源、可选页面 | 发行方随包内容和浏览器模块 | 构建时显式选择 |
| 产品专属服务 | 发行方的 `IWebProduct` 实现 | 与可信宿主一同部署 |
| 可移植技能和 MCP 声明 | 标准 Agent Plugin | 随包交付或本机安装 |

## 2. 装配

### 发行方内容

[组合清单](../guides/build.md#选择随包插件)的条目可以是包路径或 `{ path, skills?, mcpServers?, excludeFiles?, excludePlatforms? }`。构建器校验所选技能、服务和文件，再生成运行包。排除文件时，随包 Markdown 中链接到该文件的整行也会删除。

内容包通过 `package.json` 中的 `heronAI` 声明交付内容。

- `content` 映射 `provider-catalog.json`、`product.json` 和 `mcp-config.json`。构建将最后一项按服务选择写成包内 `mcp.json`。含部署凭据的包只供相应可信环境使用。
- `skills` 指向技能根，`managed.assets` 声明额外资源。内容包至少提供内容、技能或受支持的入口之一。
- `managed.brand` 提供 `label` 和包内 PNG 路径 `logo`。未提供时使用 Heron。模型图标用 `managed.providerIcons` 按渠道标识映射到 PNG、ICO 或 SVG。
- `managed.entrypoints` 仅支持唯一的 `automation` 入口，由 [C# 自动化进程](HOST-INTEGRATION.md#h9-原生自动化进程接口)执行。提供入口的包不可停用。

构建器拒绝重复包名、品牌、外部图标标识或入口。清单位于 `<安装目录>/Runtime/plugins.json`，包文件位于 `<安装目录>/Runtime/plugins/<name>/`。Web 设置可切换已接纳包的启用状态，随后重新加载模型目录。交互会话按工作区和模型网关校验续聊与手动压缩，每轮按当前启用集合加载工具。增删插件或连接器不改变历史存储键。旧会话首次通过原指纹校验后，在下次保存时记录新校验值。无人值守 ManagedAgent 仍校验完整工具配置。页面代码、品牌及宿主适配器在构建时确定，更新后需重启。

### 随包页面和宿主服务

受信内容包可用 `heronAI.managed.web` 声明浏览器子包。每个子包的 `dsh.client.platform` 为 `web`，`exports["./client"]` 指向 `./client.js`，工厂 ID 与包名一致。构建器把工厂及其 `inject` 依赖加入同一张 Web 模块图。可选的 `head` 仅接受 `./head.js`。同名客户端不能覆盖内置模块。

产品宿主可提供 `Runtime/product/Heron.AI.Product.Web.dll`。C# 从该固定位置加载唯一的公开 `IWebProduct` 实现，通过 `WebProductContext` 传入宿主配置和退出信号。产品路由限定于本机 `/api/team`，`Features` 随页面初始化数据返回。独占网关模式不加载此适配器。用户安装目录和浏览器请求都不能指定程序集。

已启用的随包内容可通过 `/api/plugins/{name}/data/{key}` 保存界面状态。[HostFeatures](../../Runtime/Web/HostFeatures.cs) 校验访问来源、包和键，每项限 2 MiB 的 JSON 对象，按包名和键隔离。凭据由宿主保护存储。

### 身份与模型通道集成

模型目录提供可选模型，宿主控制凭据和传输。只有随包 `product.json` 能为渠道配置登录、身份文件、请求头和目标服务。远程目录不具备这些权限。目录来源、解析顺序和模型网关见[模型目录与执行接入](../guides/provider-catalog.md)。

### Local Agent

[本机进程](../../Runtime/ACP/)由目标机安装、登录和更新，[AG-UI](../../Runtime/AGUI/)连接宿主登记的 HTTP 服务。模型选择、协议和续接限制见[宿主契约](HOST-INTEGRATION.md#web-calling-local-agent)。

### Skills and Tools

MAF 从 `--skills-dir` 和已启用包的 `skills/` 读取技能。本机交互和[获准的远程交互](HOST-INTEGRATION.md#远程交互权限)还可读取目标机用户的 `.agents/skills`、`.claude/skills`、`.codex/skills`。按名称去重，个人版本优先，源文件保持不变。

连接器技能页、MAF 的 `/skills` 和模型共用目录。选择技能只替换草稿中的命令标记。只读技能工具可自动批准，写入和 Shell 仍受会话授权限制。Web Agent 的 `tool_search` 见[工作区工具与发现](ARCHITECTURE.md#工作区工具与发现)。

### Plugin Connector Declaration

随包标准 Agent Plugin 在 `plugin.json` 的 `extensions["io.heron-ai"]` 下声明展示信息。下例将已存在的服务归入同一张卡片。

```json
{
  "extensions": {
    "io.heron-ai": {
      "title": "团队资料",
      "servers": { "wiki": {}, "search": {} },
      "cards": [
        {
          "title": "知识库",
          "description": { "zh": "查找团队文档", "en": "Find team documents" },
          "icon": "./assets/wiki.svg",
          "servers": ["wiki", "search"]
        }
      ]
    }
  }
}
```

`servers` 的键引用本包或其他随包内容提供的服务。C# 先读取全部随包服务，再解析卡片引用。卡片仅展示实际存在的成员。其余成员按包名或包标题归组。图标限 `./assets/` 下的 PNG 或 SVG，最大 256 KiB。服务端点来自 MCP 配置。属于本包的服务可在对应元数据中声明 `authType`、`scopes` 和 `enabled`。

### Hosted MCP Connector

Web 展示目录和实际回合共用 `WebSettings.Servers`。服务名忽略大小写，重名时依次优先采用**宿主配置、已启用的自定义服务、已启用包的服务**。插件之间重复声明服务名会被拒绝。合并后按协议、主机与端口过滤宿主保留地址，回环主机按同一主机处理。

- [WebCapabilities](../../Runtime/Web/WebCapabilities.cs) 对目录、连接检测、自定义服务管理和 OAuth 执行交互权限检查。浏览目录不启动进程或发起授权。显式检测只接受已启用的服务名，成功后返回工具名。
- 目录返回显示信息和状态。自定义服务最多展示协议、主机和端口。完整地址、命令、参数、环境变量、凭据和回调参数不进入目录响应。
- 自定义服务初始停用，支持 `streamable-http` 和 `sse`。地址限 HTTPS 或回环 HTTP，禁止内嵌账号、查询和片段。新增和启用时检查重名及保留地址。可信本机命令通过宿主 MCP 配置提供。
- 可信宿主或随包 MCP 配置可给无需鉴权的可选回环 `streamable-http` 服务设置 `keepAlive: true`。非独占网关的 Web 宿主在后台连接和探活，失败后退避重试；回合与连接器共用已建立的连接，离线不阻塞回合，也不重放已发出的工具调用。停用包、配置变更或宿主退出会释放离开的连接。个人插件和自定义服务不能启用后台连接。
- Linear 和 Notion 随公共模块交付。需要 OAuth 的包服务可由本机用户发起登录，宿主完成授权后复查所属包并记录连接。令牌由本机凭据存储管理。授权路径见[外部浏览器与授权窗口](HOST-INTEGRATION.md#h33-外部浏览器与授权窗口)。

### 标准 Agent Plugin

标准包用 `plugin.json`、可选的 `mcp.json`、`skills/` 和 `assets/` 交付。构建将随包清单改名为 `agent-plugin.json`，避免被桌面宿主识别成 .NET 插件。个人安装保留 `plugin.json`。个人包只能贡献允许的声明式内容，不能注入浏览器模块、启动本机命令或指定凭据来源。

### Import Agent Plugin

`--agent-plugin install <目录或 ZIP>` 在本机校验并安装标准包。ZIP 最大 16 MiB，内容最多 64 MiB、2,048 个路径。拒绝链接、越界或冲突路径、私密文件名和不支持的清单字段。个人包的 MCP 服务只允许无凭据的 `type` 和 `url`，传输及地址限制与自定义服务一致。

新安装的包初始停用，重装不会继承上一次授权。`--agent-plugin list` 列出目录，`enable`、`disable` 和 `remove` 按名称操作。命令行写入与 Web 共用独占锁。正在运行的 Web 可在设置里启停已安装包。随包目录只读。

源码工具 `node tools/agent-plugins/cli.mjs` 可离线发现 Claude Code、Codex、Antigravity 来源，预览并将选中的服务或技能转换到新目录。转换 stdio 声明需要显式允许。转换结果仍须通过目标宿主的准入检查。

### Export Agent Plugin

运行时 `--agent-plugin export <id> --output <新文件.zip>` 或 `--agent-plugin export --directory <目录> --output <新文件.zip>` 输出标准 ZIP。导出只读标准包内容，不读取宿主合并后的 MCP 配置或凭据库。接收者在目标环境完成授权。

离线工具 `node tools/agent-plugins/cli.mjs export` 另支持 `claude-code`、`codex` 和 `antigravity` 格式。它从指定目录读取材料，检查链接和可能的凭据。显式携带部署认证的随包服务可能生成含认证材料的产物，分发范围受相应部署策略约束。

## 3. 工作区数据流

宿主和工作台共用[工作区登记](../guides/multi-folder-workspaces.md)，每轮开始前重新检查访问条件。

### 工作区装饰

本机页面通过 `/api/workspace-decorations` 读写图标与置顶。数据位于 `<stateDir>/maf/web/workspace-decorations.json`，不受本机端口变化影响。工作台和工作区布局分别由 `/api/workbench` 与 `/api/workspace-layout` 持久化。

### 会话归档

「已归档的会话」由 DSH Web 的 `archived-sessions` 页面和 C# 会话服务共同提供。正在执行的会话需要先停止才能归档。归档撤销完全权限，取消归档恢复列表项。删除仅适用于已归档且空闲的会话。宿主清空 Web 会话内容并保留删除标记，防止旧 DSH 记录再次出现在列表中。工作区文件保持原样。

### 统一额度面板

`packages/dsh-web/clients/quota/` 展示 `/api/quota/usage` 返回的渠道信息。`Runtime/Web/Quota.cs` 从随包 `product.json` 的 `quota` 声明和支持额度的宿主身份渠道读取用量。查询和配置只对本机开放。计费服务地址由可信包指定，个人访问令牌经宿主保护存储。仅安装外部 CLI 不会注册额度服务。

## 4. 工作区 Tab 的归属

独立 Web、Remote 与 hosted 视图仍由 `packages/dsh-web/clients/docking/` 持有工作台、标签和面板。桌面 dock 视图由 `ClientFramework.Desktop.AI` 的原生壳持有分栏、底边选中线 Tab 和撕出窗口；对话继续用 WebView，并作为普通 Tab 参与同栏、分栏和撕出。尚未原生化的 Tab 以单 Tab WebView 加载同一套 DSH Tab 组件。文件、Markdown、Git 和网页按工作区管理实例，切换会话时保留资源和草稿。当前会话提供操作来源和权限。C# 的 `Runtime/Web/Docking*.cs` 负责工作区校验、文件、Git、归档和会话操作。

用户在 Git 面板主动请求生成提交信息时，宿主优先读取已暂存变更，其次读取已跟踪的未暂存变更。只有未跟踪文件时只发送文件名。文件名列表和差异各截取前 12,000 个字符。提交模型必须是可确定的普通模型，不使用网关回合授权或外部 Agent。固定模型失效或匹配不唯一时停止生成，避免将差异转发到其他端点。生成建议不会执行提交。

## 5. 稳定标识

工作区 ID、会话 ID、插件名和 Web 模块标识关联已有状态。移动源码时保留这些标识与用户目录。个人安装与启停选择的[保存位置](ARCHITECTURE.md#4-数据与历史迁移)独立于运行包。读取旧版插件和 `<stateDir>/dsh/profiles/web/agent-plugins.json` 时，以新设置为准。
