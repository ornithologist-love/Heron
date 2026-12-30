---
type: guide
covers: [scripts/build.mjs, scripts/plugin-bundles.mjs, scripts/mcp-build-inputs.mjs]
external: [.heron-ai/build-secrets/]
---

# Heron.AI 构建与组装

从 `Source/AI` 执行 `npm run build`，默认输出 `dist/Runtime`。宿主用 `node scripts/build.mjs --output <目录> --bundle-manifest <清单> --target-platform <平台>` 组装 `<目录>/Runtime`。模块版本由 Heron 的 Version.props 统一管理，构建器从 .NET 依赖清单读取实际版本，写入 Runtime/package.json。模块不生成安装包或更新清单。

## 选择随包插件

[构建脚本](../../scripts/build.mjs)默认只组装公共组件。构建可用 `--bundle-manifest` 指定组合清单，或用 `--bundle-plugin` 指定目录，二者互斥。可以重复传入插件目录。

- [组合清单](../../scripts/plugin-bundles.mjs)使用版本 1。先应用 `extends`，再追加本级组件。路径相对各自清单解析，所有清单参与指纹。循环引用、继承超过八层或重复组件都会失败。
- `excludePlatforms` 在读取插件及其私有输入前过滤平台。直接构建默认采用本机平台，可用 `--target-platform` 选择 `win32`、`darwin` 或 `linux`。
- 只有选中内容包声明私有 MCP 输入时才[读取凭据](../../scripts/mcp-build-inputs.mjs)。直接提供的令牌环境变量优先。文件依次取 `HERON_AI_MCP_SECRETS_FILE`、清单的 `build.mcpSecretsFile`、`~/.heron-ai/build-secrets/mcp.json`。子清单可覆盖父级路径，`~/` 从用户主目录解析。缺少必需输入时在更新载荷前失败，凭据只写入选中的组件副本。

## 宿主交付

[校验脚本](../../scripts/verify-payload.mjs)检查托管程序集、Web 资源、许可证和插件清单，拒绝夹带 Node 与 node_modules。Windows x64 运行时附带 .NET 11，命令行操作可用 Heron.AI.MAF.exe。Linux 宿主提供 .NET 11。版本、打包、签名、更新和回退由消费方维护。
