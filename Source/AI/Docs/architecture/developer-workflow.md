---
type: decision
---

# 开发者工作流与体验底线

插件在自己的仓库迭代，Heron.AI 提供共同的运行时和公共组件。业务脚本、提示词和工具说明随插件维护，通用机制在本仓构建；这样内容变更不必等待产品发版。

分工见 [扩展架构](extensions.md)，启动与生命周期见 [宿主契约](HOST-INTEGRATION.md)。

## 3. 当前开发循环

在 Heron 的 `Source/AI` 目录依次执行 `pnpm install --frozen-lockfile` 和 `npm run build`，以临时状态目录执行 `npm start -- --state-dir .cache/dev-state`。修改 Web 源码后重新构建并启动，或使用 [`npm run dev`](../../DEVELOPMENT.md) 一次完成构建和预览。

本机 Agent Plugin 可通过 `--agent-plugin install` 安装，在「连接器 → 已安装」中启停。随产品交付的浏览器模块由构建清单声明，涉及宿主显示的功能要在实际宿主中验证。

## 组件与扩展点

common 提供工具栏、能力开关、看图和预设基底等组件。插件按需复用，也可以直接使用 DSH 原生 API。组件维护者适配组件内部的 DSH 变化，插件作者维护自己依赖的工具、事件和界面接线。缺少通用接口时按 [底座定制规则](dsh-customization.md) 修改，不复制整份实现来遮蔽底座。

## 插件开发上下文

插件开发先查询当前运行时的公开扩展点，再按需读取实现。DSH Web 的模块入口与依赖见 `packages/dsh-web/clients.json`，浏览器和 .NET 宿主之间的接线见 `packages/dsh-web/bridge`。新增界面优先注册到现有插槽，通过注入的服务访问宿主。
