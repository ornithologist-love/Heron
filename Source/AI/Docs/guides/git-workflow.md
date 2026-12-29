---
type: guide
covers: [config/upstreams.json, packages/dsh-web, pnpm-workspace.yaml, pnpm-lock.yaml]
---

# Git 工作流与依赖维护

公共 AI 源码在 Heron 仓的 `Source/AI` 直接维护。DSH 官方仓只读，推送须经授权。日常开发见[本地开发指南](../../DEVELOPMENT.md)，通用接口与产品逻辑的分工见[定制边界](../architecture/dsh-customization.md)。

## 依赖来源

[config/upstreams.json](../../config/upstreams.json) 逐项记录上游地址、基线、实际导入提交、源码目录与许可证。更新这份记录不会更新源码。排查版本差异时要同时比对上游提交、导入提交和之后的本仓修改。

| 来源 | 本仓维护范围 |
| --- | --- |
| DeepSeek Harness | [DSH Web](../../packages/dsh-web/) 和 [浏览器](../../packages/dsh-web/clients/browser/) |
| DSH ACP Adapter | [C# ACP 接入](../../Runtime/ACP/) |
| Better Sidebar | [工作台](../../packages/dsh-web/clients/docking/)和 [Markdown 编辑器](../../packages/dsh-web/clients/markdown-editor/) |
| MCP Manager、Skill Manager | [连接器展示](../../packages/dsh-web/clients/mcp-manager/)和[技能展示](../../packages/dsh-web/clients/skill-manager/) |

Web 依赖由 [package.json](../../package.json)、[pnpm-workspace.yaml](../../pnpm-workspace.yaml) 和 [pnpm-lock.yaml](../../pnpm-lock.yaml) 固定。`patchedDependencies` 指向[第三方补丁](../../packages/dsh-web/patches/)。

## 更新 DSH Web

1. 对照来源记录只引入所需的前端源码和共享协议。保留许可证与作者署名，移除上游已经提供的重复实现。
2. 核对 [clients.json](../../packages/dsh-web/clients.json) 中的模块入口及依赖、[aliases.json](../../packages/dsh-web/aliases.json) 中的源码路径。同步来源记录，依赖变更时更新声明、补丁与锁文件。
3. 按[开发指南](../../DEVELOPMENT.md)从锁文件安装并构建，运行受影响的契约测试，在真实宿主确认界面。源码、清单与来源记录一并提交。

## 工作台源码与上游补丁

Better Sidebar 的 `src/client/` 对应 `packages/dsh-web/clients/docking/client/`。只移植相关界面和协议类型。文件、Git、终端和会话路由由 `Runtime/Web/Docking*.cs` 与 `Runtime/Web/WebTerminals.cs` 维护。
