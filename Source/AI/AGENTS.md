# Heron.AI 核心模块

本目录与 ClientFramework、Pregel 和 AutomationTenants 同属 Heron 核心模块。维护模型与会话、工具调用、无头运行、Web 工作台和 Facade。宿主决定入口、身份、业务组合与分发。禁止在模块内增加独立产品、安装器、签名或更新渠道。企业后台、私有插件及其部署配置不在公开目录中；不要依赖原维护者的工作区、账号、证书或本地历史。

测试只覆盖框架层：宿主接缝、插件清单与装配、协议和安全边界，每个用例以 `// Anchor: Docs/...` 指向仓内成文事实；业务细节与端到端为主的用例不收。`npm test` 仅在最终冒烟验收阶段按需执行，开发中只做定向验证；向 DSH 上游提交时沿用其自身测试规范。不扩大任务范围，不隔离编译，不覆盖用户状态。在 Heron 仓的 `Source/AI` 目录执行以下命令。

```powershell
pnpm install --frozen-lockfile
npm run build
```

修改运行时组合后确认就绪及受影响的真实操作。模块默认输出到 `dist/Runtime`。Web 预览只用于开发，宿主集成由消费方验证。构建不能以 HMR 代替；缺少依赖必须失败，不使用旧产物顶替。

具体宿主适配器由外部贡献方通过其 SDK 构建；公共运行时不引用该适配器的源码，也不负责其产品更新或部署。

内置功能按[模块地图](Docs/architecture/module-map.md)维护。Web 页面与桥接代码放在 `packages/dsh-web/`，.NET 运行时放在 `Runtime/`，随包内容放在 `packages/agent-plugins/`。`Runtime/Workflow/` 定义 [Agent 编排工具](../../Docs/pregel.md#agent-编排工具)。动态子图、调度和检查点由 [Heron.Pregel](../../Docs/pregel-engine.md) 维护。宿主适配放 Facade 或宿主包，业务数据和部署凭据由外部可选插件提供。新增插件不得成为未声明的默认依赖；原有会话、配置和插件启停选择必须保留。

架构入口：[模块架构](Docs/architecture/ARCHITECTURE.md)、[宿主契约](Docs/architecture/HOST-INTEGRATION.md)、[扩展架构](Docs/architecture/extensions.md)。

公共 AI 源码随 Heron 提交，第三方源码保留公开来源和许可证。凭据、真实会话、缓存和个人部署配置不进 Git；推送与部署仍需用户明确授权。
