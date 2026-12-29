---
type: guide
covers: [Runtime/Web/Workspaces.cs, packages/dsh-web/clients/project-workspaces]
---

# 多目录工作区

## 目录从哪里来

宿主通过[工作区控制接口](../architecture/HOST-INTEGRATION.md#h51-宿主控制接口预设工作区)按来源更新项目。第一项是主目录。用户可以为项目追加目录，刷新宿主列表时按工作区 ID 和主路径匹配这些选择。每个新增目录须为通过准入检查的绝对路径，追加后总数不能超过 8 个。目录登记不改变会话和沙箱的读写权限。

用户可重命名默认工作区和本地项目，只有本地登记的项目可以从界面移除。移除同时取消其子项目登记，保留磁盘目录和会话。变更成员目录前须停止该工作区的运行回合，移除项目时还会检查子项目。

## 保存位置

[Workspaces.cs](../../Runtime/Web/Workspaces.cs) 将登记列表写入 `<stateDir>/maf/web/workspaces.json`，用户追加的目录单独保存在同目录的 `workspace-members.json`。界面入口见 [project-workspaces](../../packages/dsh-web/clients/project-workspaces/) 和[工作区桥接](../../packages/dsh-web/bridge/workspaces.js)。
