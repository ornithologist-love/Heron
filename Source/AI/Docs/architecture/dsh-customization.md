---
type: decision
covers: [packages/dsh-web, packages/dsh-web/bridge, scripts/build-web-shell.mjs, scripts/build-web-clients.mjs, scripts/pack-dsh-web.mjs]
---

# 业务定制如何接入 DSH

Heron.AI 直接维护 [DSH Web 源码](../../packages/dsh-web)。内置界面直接修改相应的 TSX、CSS 和服务代码。产品名、品牌、业务数据和策略留在产品包。

## 源码与构建

| 位置 | 职责 |
| --- | --- |
| `packages/dsh-web/clients/brand` | 直接编译品牌组件与设置定义，产品包提供名称和图片 |
| `packages/dsh-web/shell-src` | Web 壳及共享平台模块 |
| `packages/dsh-web/clients` | DSH 浏览器模块和界面 |
| `packages/dsh-web/wire` | 前端使用的共享协议与工具 |
| `packages/dsh-web/bridge` | 为浏览器提供会话、连接和文件上传等服务，接入 `Runtime/Web` 的 .NET 宿主 |

`clients.json` 静态声明客户端模块的 `id`、`entry`、服务依赖 `inject`、外部模块 `external` 与启动标记 `immediately`。已自行调用模块加载器的入口声明 `format: "factory"`，构建时只注册一次。`aliases.json` 将导入名映射到仓内源码。`graph.mjs` 按外部模块依赖排定加载顺序。

标准构建通过 `scripts/build-web-shell.mjs` 和 `scripts/build-web-clients.mjs` 调用 esbuild，由 `scripts/pack-dsh-web.mjs` 组装到 `dist/app/AIHost/wwwroot`。浏览器模块共用 Web 壳提供的 React 和 Cordis。.NET 宿主直接提供这些静态资源和 MAF 接口，运行期无需 DSH 的 Node 后端。

## 原生扩展点

跨组件共享状态时可复用已有的 Cordis 服务和插槽。单组件插槽的覆盖会替换原组件，只有 `kind: 'chain'` 允许把控制权交给下一个注册项。例如工具行插槽 `conversation.input.controls` 通过 owner props 传递已渲染的控件，插件可以直接安排它们的布局。

通用改动保持最小范围，一事一提交。提交说明写清用途，保持简短，不附 `Upstream-PR` 尾注。源码升级时按 [Git 工作流](../guides/git-workflow.md) 核对上游已提供的接口。

### 会话与消息反馈

`/feedback`（或 `/反馈`）及会话菜单打开反馈表单；命令附带纯文本时直接记录备注。助手回复下方可点赞、点踩、附加分类和说明，重按当前评价即撤回。只有本机浏览器会话可以访问；远程与网关不提供这些入口。反馈保存在 `<stateDir>/maf/web/chats/<id>.json`，不外发、不进入消息流或模型上下文，删除会话时清除，分叉不复制。

已认证的 `/api/chats/{id}/feedback` 接收 `POST` 追加 `{ text?, category? }`。`/messages` 用 `GET` 列出评价，用 `PUT` 按 `{ messageId, rating, note?, category?, ifVersion }` 写入；`/messages/retract` 用 `POST` 按 `{ messageId, ifVersion }` 撤回。消息目标必须是该会话已落盘的助手回复。相同内容重试不改变版本，已撤回时重复撤回成功；其余版本冲突返回当前项、不覆盖它。业务结果用 `{ ok, value | error }`，说明文字限制为 4096 UTF-8 字节。

### 会话定时任务

旧 DSH Schedule 的目录、规则和投递历史没有 Web Remote；旧记录不恢复调度。会话定时任务由[原生 Pregel 自动化](../../../../Docs/pregel-avalonia.md)管理，Web 只消费宿主的会话计划投影并保留归档拦截，不运行第二套时钟。

## 薄替换

已退役，不再新增。复制整份上游组件会让同一个修复需要维护两份。禁止在构建后改写产物，或依赖 DOM 结构和内部样式类名实现定制。

## 仓内组件

Web 构建直接编译 `packages/dsh-web/clients/docking/client/index.tsx`，会话布局、侧边卡片设置和内置工具由该工作台注册。桌面原生 Dock 视图不挂载该工作台，也不注册会话头抽屉开关，只保留 Tab 注册与打开请求；单 Tab 视图用同一套 Tab 组件铺满页面。桌面 Tab 条、分栏和撕出由宿主原生壳处理。工作台的 `compat` 持有右侧页签服务和插槽契约，文件树由 docking 的 `FileTree` 渲染。`packages/dsh-web/clients/markdown-editor` 提供 Markdown 编辑器，`packages/dsh-web/clients/browser` 在桌面桥可用时注册浏览器。工作台通过 `Runtime` 的本机会话接口访问文件、Git、任务、临时对话与终端。连接器与技能页由 `capabilities` 注册并访问 MAF 管理目录；`mcp-manager` 和 `skill-manager` 仅提供展示组件。工作台保留 Better Sidebar 的上游来源，按需引入具体修复（见 [Git 工作流](../guides/git-workflow.md#工作台源码与上游补丁)）。

文档预览保留 PDF 渲染；未注册渲染器的 Word（`.doc`、`.docx`）和 PowerPoint（`.ppt`、`.pptx`）按二进制处理，不回退为纯文本。可用的外部打开动作由宿主提供。

同一分栏内切换页签时，已打开的内容保持挂载与原有视口尺寸。未选中页签不可见、不可聚焦；切回来保留滚动位置。左右分栏之间切换焦点不改变正文和输入框的横向留白。拖动分栏仍按实际尺寸更新视口。

会话页签的重命名以被操作的页签为目标，不读取当前选中会话。工作台按目标会话的操作权限提供入口，复用工作区的重命名对话框；页签标题随会话控制器的状态更新。

会话页签的右侧动作区显示该会话的运行模式（单体模式 / 编排模式），值取会话列表投影 `agentPreset` 的 `solo` / `orchestrated`，只读展示。桌面工作台以标签栏替代原生会话头部，因此由页签承担原生头部的模式标签。

[WebProduct](../../Runtime/Web/WebProduct.cs) 只加载随产品组装的 `AIHost/product/Heron.AI.Product.Web.dll`。产品私有 API 挂在 `/api/team`，由宿主验证本地访问权限。公共包无该程序集时独立工作。内嵌会话沿用本机界面，禁止再次挂载桌面工作台和宿主桥。

工作台的多选 ZIP 下载凭据只能在发起会话中消费一次。删除和 Git 写操作需要可写会话及用户确认。Git 写入限于工作区内含独立 `.git` 目录的仓库。提交使用仓库本地身份，推拉还要求完全权限和已有的 HTTPS 上游，不调用凭据助手或交互登录。

## 测试与覆盖率

覆盖率只说明测试运行时每一行、每个分支、每个函数至少执行过一次，不说明结果正确：没有断言的调用也算覆盖；代码里压根没写的必要检查不产生分支，覆盖率照样满；分支各走一遍不代表并发、时序与配置组合都试过；为凑覆盖率补的测试常常只是把当前实现抄成断言。它也与运行性能无关，最后几个百分点多是防御分支，补齐成本高、收益低。

因此 DSH Web 改动的验收以行为为准。测试断言用户可见的结果（角色、名称、文本、Remote 结果），新配置的默认值保持现有行为，宿主可见行为在真实宿主里验证。覆盖率在提交前看一次，只确认新增和修改的行都被执行到，不在开发循环里追 100%。

本地测试按[仓内规则](../../AGENTS.md)执行。向 DSH 上游提交前，按对应上游版本的测试与覆盖率要求验证。

## 提交上游

是否向上游提交通用改动、何时提交由仓库维护者决定。上游接受后，在下次更新 Web 源码时改用官方接口，移除重复实现。
