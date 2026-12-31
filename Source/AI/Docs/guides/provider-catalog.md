---
type: guide
covers: [Runtime/Providers/provider-catalog.json, Runtime/ModelProvider.cs, Runtime/Web/WebModels.cs, Runtime/Web/HostedModels.cs, Runtime/Web/ProviderLogin.cs, Runtime/Web/ModelSettings.cs]
---

# 模型目录与执行接入

## 选择接入方式

- 个人模型在「设置 → 模型」填写渠道、端点和模型 ID，或先查询端点的 `/models`。保存后成为默认模型。支持 `openai-completions` 和 `openai-responses`。
- 部署方在[随包内容](../architecture/extensions.md#发行方内容)中提供 `provider-catalog.json`。需要账号登录或宿主身份时，把 `product.json` 放进同一个内容包。
- Codex、ACP 和 AG-UI 使用宿主配置的 [外部 Agent](../architecture/HOST-INTEGRATION.md#web-calling-local-agent)，单独管理线程和工具。

## 声明目录

公共包的 `Runtime/Providers/provider-catalog.json` 是空目录。下面的示例描述一个可由本机直接访问的模型，部署时替换为实际服务地址和模型 ID。目录里只放模型元数据。

```json
{
  "schema_version": 1, "default_provider": "local",
  "providers": {
    "local": {
      "name": "本机服务", "transport": "llm", "api": "openai-completions",
      "base_url": "http://127.0.0.1:8000/v1", "default_model": "example",
      "models": [{"id":"example","name":"示例模型","context_window":32768,"max_tokens":4096}]
    }
  }
}
```

[WebModels.LoadAsync](../../Runtime/Web/WebModels.cs) 分开处理通用目录和发行方的模型更新。

1. 读取已启用内容包中的 `provider-catalog.json`，只允许一个包提供。若同包 `product.json` 声明 `providerCatalogUrl`，且未另指定目录或地址一致，则仅用该地址更新已有渠道中 API 匹配的模型列表和默认模型。端点和认证保留随包值，获取失败沿用本地目录。
2. 通用在线目录依次取 `--config` 的 `providerCatalogUrl`、`HERON_MAF_PROVIDER_CATALOG`，再按随包 `product.json` 的声明解析。只有启用 `useServerHost` 才使用 `--server-url` / `serverUrl` 的协议和主机，端口与路径仍取随包 `providerCatalogUrl`。上一步已处理的地址不重复加载。没有在线地址和随包目录时读取程序旁的公共目录。
3. 非独占网关模式再加载个人配置与宿主登记的外部 Agent。优先选中仍可用的上次默认模型，否则按目录的 `default_provider` 和 `default_model` 选择。

普通模型和通用在线目录只接受 HTTPS 或回环 HTTP，禁止用户信息、查询和片段。随包更新地址可用 HTTP 或 HTTPS，不允许内嵌用户信息。目录请求不跟随重定向。渠道 ID、端点、API 和模型 ID 共同标识一条模型路由。

## 身份与凭据

普通渠道的密钥由 .NET 在本机保护存储，按渠道 ID、端点和 API 隔离。同渠道换端点后不会把原密钥发送到新地址。非回环普通模型需要凭据。

随包目录的 `integration` 对应提供该目录的包名，`product.json` 中的 `providerBindings` 按渠道 ID 声明身份策略。

- `auth: "api-key"` 支持个人密钥。登录绑定要求端点与目录一致。声明 `discover` 时，设置页先显示凭据入口，成功获取可用模型后再保存密钥和模型名。发现结果按渠道与端点缓存。
- `public: true` 的共享渠道使用 `auth: "identity"` 和 `openai-completions`。宿主从本地身份或匹配的机器版型取得授权。只有可信随包内容能声明身份字段、请求头及同源服务路径。身份可用且当前宿主或版型匹配时，`public_default_provider` 指定的共享渠道可成为首选。

`modelFieldAliases` 可把 `heron_ai_picked` 和 `heron_ai_agent_unsupported` 映射到部署目录中的布尔字段名。未映射时读取原字段。标记为 Agent 不支持的模型不进入选择器。

### DeepSeek 账号

「设置 → DeepSeek 账号」和模型设置共用 `deepseek` 渠道的保护存储。不提供浏览器 OAuth 或账号资料。运行时只向 `https://api.deepseek.com` 发送 Bearer 密钥：`GET /models` 校验新密钥并提供模型 ID，`GET /user/balance` 读取可用性和按币种拆分的总额、赠送与充值余额。金额保留十进制字符串。401 为密钥无效，402 或 `is_available: false` 为余额不足，429 为限流；限流和服务异常不视为余额不足或密钥失效。无效的新密钥不会覆盖已保存的密钥。`account/watch` 只向本机界面流送无凭据的快照，通知根据当前状态生成，可在当前页面生命周期内关闭。

### CodeBuddy

在可信的 `--config` 中设置 `codeBuddy`。`endpoint` 是不带 `/chat/completions` 的基址，`models` 列出启用的模型 ID，`defaultModel` 可选。`auth` 默认为 `x-api-key`，也可为明确支持它的网关选择 `bearer`。在「设置 → 模型 → CodeBuddy」填写密钥。运行时按 OpenAI Chat Completions 格式请求配置的聊天端点，不跟随重定向。

可信随包目录可声明 `template: "codebuddy"` 复用公共协议和模型元数据，并覆盖每个已列出模型的字段。目录不自动加入公共模板里的其他模型。企业的模型清单、端点、登录查询参数、账号域和请求头由随包配置提供；已加载的发行渠道优先于独立配置。在线目录更新模型清单和默认模型，不得改变该端点或认证配置。

## 模型网关

Web 宿主从配置 `modelGatewayUrl` 或环境变量 `HERON_AI_MODEL_GATEWAY_URL` 读取网关地址。地址限制与普通模型相同，路径须以 `/api/model-gateway/` 结尾。默认使用独占网关，设置 `modelGatewayMode: "remote"` 后仅远程回合使用网关，本机保留普通模型、账号渠道和外部 Agent。

网关接管声明了 `credential` 对象的非共享 `openai-completions` 渠道，排除 `automation`。远程代理标记 `X-Dsh-Model-Remote: 1`，并通过 `X-Dsh-Model-Grant` 传递本轮短期授权。宿主核对会话、请求、用户字段和有效期。缺少有效授权或选择不支持网关的渠道时拒绝请求，不使用本机凭据。[排队消息](../architecture/ARCHITECTURE.md#web-interjection-and-queueing)的连接仅留在内存。无头自动化使用自己的服务凭据。
