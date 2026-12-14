---
type: guide
covers: [Runtime/Web/Workspaces.cs, packages/dsh-web/clients/project-workspaces]
---

# 多目录工作区

## 预设与界面入口

宿主通过[工作区控制接口](../architecture/HOST-INTEGRATION.md#h51-宿主控制接口预设工作区)推送项目和目录。来源标识限定宿主能更新的项目集合，本地登记和其他来源的项目独立保存。宿主管理的项目由对应宿主更新。

本地项目可通过工作区入口登记、重命名或移除。工作区内仍有运行中的会话时，宿主会拒绝移除。移除登记保留磁盘目录和历史会话。

## 目录语义与写权限边界

项目的第一个目录是主要目录。每个成员目录都须满足宿主的工作区准入规则。工作区列表记录在 `<stateDir>/web/workspaces.json`。文件与命令的权限由会话和沙箱策略决定，目录展示本身不授予写权限。

## 实现与维护

入口在 `packages/dsh-web/clients/project-workspaces/` 和 `packages/dsh-web/bridge/workspaces.js`。宿主通过 [Workspaces.cs](../../Runtime/Web/Workspaces.cs) 处理目录校验、登记、持久化和会话准入。
