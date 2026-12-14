---
type: guide
---

# Git 工作流

公共 AI 位于 Heron 仓的 `Source/AI`，以下模块路径均相对此目录。DSH Web 源码在 `packages/dsh-web` 随 Heron 提交。日常修改直接在本仓完成，开发入口见[本地开发指南](../../DEVELOPMENT.md)，通用接口与产品逻辑的分工见[业务定制边界](../architecture/dsh-customization.md)。

## 更新 DSH Web

1. 对照 `config/upstreams.json` 记录的基线审查上游变更，只引入所需的前端源码与共享协议。保留原作者署名和许可证，核对本地通用改动，删除已由上游提供的重复实现。
2. 核对 `clients.json` 中的模块入口和依赖、`aliases.json` 中的源码路径。同步来源记录，依赖发生变化时同步 AI 的依赖声明和锁文件。
3. 在 Heron 仓的 `Source/AI` 目录运行 `pnpm install --frozen-lockfile`、`npm run build`，在实际宿主验证受影响的功能，再一并提交源码、清单与来源记录。

DSH 官方仓库只读。推送须获得用户授权。

## 工作台源码与上游补丁

工作台在 `packages/dsh-web/clients/docking` 随 Heron.AI 提交。上游 Better Sidebar 供选择性引入修复，初始来源见 [依赖来源](dependencies.md)。

上游的 `src/client/` 对应本仓的 `packages/dsh-web/clients/docking/client/`。审查上游提交后只移植相关界面与协议类型，保留原许可证和作者署名。文件、Git、终端与会话路由在 `Runtime/Web/Docking*.cs` 及 `WebTerminals.cs` 中维护。验证时运行标准构建和契约测试，并在实际宿主检查受影响的界面。
