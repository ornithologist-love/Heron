---
type: guide
covers: [config/upstreams.json, packages/dsh-web, pnpm-workspace.yaml, pnpm-lock.yaml]
---

# 依赖来源与固定版本

检出 Heron 后，`Source/AI` 目录即包含 DSH Web 源码。下表路径均相对此目录。依赖安装和启动步骤见[本地开发指南](../../DEVELOPMENT.md)。

| 工作区依赖 | 上游基线 | 源码维护 |
| --- | --- | --- |
| `packages/dsh-web` | [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) `dsh-v0.2.2-rc.5`，`9c2670d3bce5275e0d1610272958121af87787bb` | 从 [fork](https://github.com/ornithologist-love/deepseek-harness) 的 `1f3cf8eba67147ba603a7f6306ca77ed494a659e` 导入，保留[原许可证](../../packages/dsh-web/LICENSE)。 |
| `Runtime/ACP` | [DSH ACP Adapter](https://github.com/zaimokuza-yoshiteru/dsh-acp-adapter) `v0.2.2-rc.5.7`，`22feeb5e8bc716250a05e674cf0160193a4a337e` | 保留[原许可证](../../Runtime/ACP/LICENSE)，产品通信由 `Runtime/ACP` 的 C# 实现承载。 |
| `packages/dsh-web/clients/docking` | [Better Sidebar](https://github.com/omdsh-dev/DSH-better-sidebar) `v0.33.0`，`0f4b87c49dc6ae4aef7371be0a78f9d277a7b4e0` | 从本地 fork 提交 `582274fcfc7d7992652d6f72c4d522fb4c884786` 导入，随后随 Heron.AI 源码维护。 |
| `packages/dsh-web/clients/markdown-editor` | 与工作台相同的 Better Sidebar 基线 | 从同一 fork 提交 `582274fcfc7d7992652d6f72c4d522fb4c884786` 拆出，随后随 Heron.AI 源码维护。 |
| `packages/dsh-web/clients/browser` | 与上表相同的 DeepSeek Harness 基线 | 从叠加原生浏览器补丁的 DSH 提交 `5c81e8fd9f99868d4b1a425755fcea5e96fdf537` 迁出，随后随 Heron.AI 源码维护。 |

`packages/dsh-web/clients/mcp-manager` 源自 [MCP Manager](https://github.com/Nichts0v0/dsh-mcp-manager) 的 `335f797c30b9c3880d997c27343c609c8019f040`，`packages/dsh-web/clients/skill-manager` 源自 [Skill Manager](https://github.com/AKS1st/dsh-skill-manager) 的 `fb452031031ea50a3287292d22b54e765d1039dc`。两者随 Heron.AI 源码维护。上游来源与许可证路径记录在 `config/upstreams.json`。

Web 构建依赖由 `Source/AI` 下的 `package.json`、`pnpm-workspace.yaml` 和 `pnpm-lock.yaml` 固定。`pnpm-workspace.yaml` 的 `patchedDependencies` 引用 `packages/dsh-web/patches` 中的第三方依赖补丁。在 `Source/AI` 运行 `pnpm install --frozen-lockfile`，再用 `npm run build` 从源码构建 Web。升级时同步[依赖来源记录](../../config/upstreams.json)，步骤见 [Git 工作流](git-workflow.md)。

Windows 构建进程将自身及子工具的临时目录放在 `.cache/tmp`，不修改系统环境。esbuild 的大块源码传输会先写临时文件；系统 Temp 出现“可创建但无法删除”时，Web 壳会在转译阶段失败，项目自己的构建缓存目录可以避免这一路径上的限制。
