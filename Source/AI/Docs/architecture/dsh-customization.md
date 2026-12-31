---
type: decision
covers: [packages/dsh-web, packages/dsh-web/bridge, scripts/build.mjs, scripts/build-web-shell.mjs, scripts/build-web-clients.mjs, scripts/pack-dsh-web.mjs]
---

# 业务定制如何接入 DSH

Heron.AI 直接维护 [DSH Web 源码](../../packages/dsh-web)。内置界面直接修改相应的 TSX、CSS 和服务代码。产品名、品牌、业务数据和策略留在产品包。

## Source and Build

目录与实现入口见[模块地图](module-map.md)。`shell-src` 提供 Web 壳，`wire` 维护共享协议，`bridge` 把浏览器请求接入 .NET 宿主。

`clients.json` 静态声明客户端模块的 `id`、`entry`、服务依赖 `inject`、外部模块 `external` 与启动标记 `immediately`。已自行调用模块加载器的入口声明 `format: "factory"`，构建时只注册一次。`aliases.json` 将导入名映射到仓内源码。`graph.mjs` 按外部模块依赖排定加载顺序。

标准构建通过 `scripts/build-web-shell.mjs` 和 `scripts/build-web-clients.mjs` 调用 esbuild，由 `scripts/pack-dsh-web.mjs` 组装到 `dist/Runtime/wwwroot`。浏览器模块共用 Web 壳提供的 React 和 Cordis。.NET 宿主直接提供这些静态资源和 MAF 接口，运行期无需 DSH 的 Node 后端。

自行提供 WebView 的宿主可用 `node scripts/build.mjs --web-output <目录>` 单独生成 `<目录>/wwwroot`。它与标准构建共用 DSH 装配流程，按 `--bundle-plugin` 或 `--bundle-manifest` 选取浏览器模块、图标和品牌。输出只含浏览器资源，无需 MCP 构建凭据，也不交付托管宿主、Agent 插件或服务端配置。

## 原生扩展点

跨组件共享状态时可复用已有的 Cordis 服务和插槽。单组件插槽的覆盖会替换原组件，只有 `kind: 'chain'` 允许把控制权交给下一个注册项。例如工具行插槽 `conversation.input.controls` 通过 owner props 传递已渲染的控件，插件可以直接安排它们的布局。

复用已有服务和插槽，避免复制整份上游组件、构建后改写产物或依赖内部样式类名。上游已提供相同接口时，随[源码升级](../guides/git-workflow.md#更新-dsh-web)移除本地重复实现。

### Session and Message Feedback

`/feedback`（或 `/反馈`）及会话菜单打开反馈表单；命令附带纯文本时直接记录备注。助手回复下方可点赞、点踩、附加分类和说明，重按当前评价即撤回。只有本机浏览器会话可以访问；远程与网关不提供这些入口。反馈保存在 `<stateDir>/maf/web/chats/<id>.json`，不外发、不进入消息流或模型上下文，删除会话时清除，分叉不复制。

[WebFeedback](../../Runtime/Web/WebFeedback.cs) 的路由前缀为 `/api/chats/{id}/feedback`。评价只接受已保存的助手回复，说明限 4,096 个 UTF-8 字节。

| 操作 | 请求 | 字段 |
| --- | --- | --- |
| 追加备注 | `POST` 到路由前缀 | `text?`、`category?` |
| 列出评价 | `GET /messages` | 无 |
| 提交评价 | `PUT /messages` | `messageId`、`rating`、`note?`、`category?`、`ifVersion` |
| 撤回评价 | `POST /messages/retract` | `messageId`、`ifVersion` |

返回 `{ ok, value | error }`。重试相同内容不递增版本，重复撤回也成功。其余版本冲突返回当前项，保留已写入内容。

### 会话定时任务

会话任务由[原生 Pregel 自动化](../../../../Docs/pregel-avalonia.md)调度。Web 读取宿主的任务状态并检查归档限制。旧 DSH 计划记录不恢复调度。

## In-Repo Components

工作台的 `compat` 提供右侧页签服务与插槽，`FileTree` 渲染文件树。嵌入会话沿用本机界面，避免再次挂载工作台和宿主桥。`capabilities` 注册连接器与技能页，`mcp-manager`、`skill-manager` 提供展示组件。工作区资源归属和服务入口见[扩展架构](extensions.md#4-工作区-tab-的归属)。

桌面 `#heron-ai-view=dock` 只保留标签注册与打开请求，不挂载 Web 工作台和会话头抽屉开关。宿主负责标签条、分栏和独立窗口。`#heron-ai-view=tab` 复用单个 Web 标签组件并铺满页面。桥接协议见[宿主接入契约](HOST-INTEGRATION.md#h6-multi-window-and-lifecycle)。

文档预览保留 PDF 渲染；未注册渲染器的 Word（`.doc`、`.docx`）和 PowerPoint（`.ppt`、`.pptx`）按二进制处理，不回退为纯文本。可用的外部打开动作由宿主提供。

同一分栏内切换页签时，已打开的内容保持挂载与原有视口尺寸。未选中页签不可见、不可聚焦；切回来保留滚动位置。左右分栏之间切换焦点不改变正文和输入框的横向留白。拖动分栏仍按实际尺寸更新视口。

会话页签的重命名以被操作的页签为目标，不读取当前选中会话。工作台按目标会话的操作权限提供入口，复用工作区的重命名对话框；页签标题随会话控制器的状态更新。

会话页签通过 [RuntimeModeChip](../../packages/dsh-web/clients/docking/client/runtime-mode-chip.tsx) 切换单体与编排模式。`agentPreset` 表示下轮使用的模式，`runningAgentPreset` 表示当前回合。二者不同时页面提示下轮生效，宿主未提供模式时隐藏入口。

工作台的多选 ZIP 下载凭据只能在发起会话中消费一次。删除和 Git 写操作需要可写会话及用户确认。Git 写入限于工作区内含独立 `.git` 目录的仓库。提交使用仓库本地身份，推拉还要求完全权限和已有的 HTTPS 上游，不调用凭据助手或交互登录。

## 测试与覆盖率

按[仓内测试规范](../../AGENTS.md)验证模块注册、消息协议和宿主权限。覆盖率用于发现未执行的分支。新配置须验证默认行为，影响界面的变更须在实际宿主检查。
