---
type: guide
covers: [tools/release/**, scripts/build.mjs, scripts/plugin-bundles.mjs, scripts/mcp-build-inputs.mjs]
external: [.heron-ai/build-secrets/]
---

# Heron.AI 构建与本地发布

在 `Source/AI` 执行[标准构建](../../DEVELOPMENT.md)生成 `dist/app/AIHost`，供独立应用和外部宿主复用。`npm run release` 另行生成 Windows x64 联合发布所需的 AI 包。宿主适配器、整包更新、安装回退与部署由发行方负责。

## 选择随包插件

[构建脚本](../../scripts/build.mjs)默认只组装公共组件。构建和发布均可用 `--bundle-manifest` 指定组合清单，或用 `--bundle-plugin` 指定目录，二者互斥。直接构建时可重复传目录，发布命令用分号分隔目录。

- [组合清单](../../scripts/plugin-bundles.mjs)使用版本 1。先应用 `extends`，再追加本级组件。路径相对各自清单解析，所有清单参与指纹。循环引用、继承超过八层或重复组件都会失败。
- `excludePlatforms` 在读取插件及其私有输入前过滤平台。直接构建默认采用本机平台，可用 `--target-platform` 选择 `win32`、`darwin` 或 `linux`。Windows 发布固定选择 `win32`。
- 只有选中内容包声明私有 MCP 输入时才[读取凭据](../../scripts/mcp-build-inputs.mjs)。直接提供的令牌环境变量优先。文件依次取 `HERON_AI_MCP_SECRETS_FILE`、清单的 `build.mcpSecretsFile`、`~/.heron-ai/build-secrets/mcp.json`。子清单可覆盖父级路径，`~/` 从用户主目录解析。缺少必需输入时在更新载荷前失败，凭据只写入选中的组件副本。

## 本地成品

准备与 [node-runtime.json](../../node-runtime.json) 一致的 Windows x64 Node，以下示例使用当前 `PATH` 中的安装目录。[发布命令](../../tools/release/AIReleaseCommand.cs)校验 `node.exe` 的摘要、版本和架构。Node 仅用于构建，[运行包校验](../../scripts/verify-payload.mjs)会拒绝 Node 和 `node_modules`。

~~~powershell
$nodeDir = Split-Path -Parent (Get-Command node.exe).Source
npm run release -- plan --version 2.3.0-preview.1 --editions desktop --distribution bundle
npm run release -- build --version 2.3.0-preview.1 --editions desktop --distribution bundle --node-dir "$nodeDir"
npm run release -- verify --version 2.3.0-preview.1
~~~

`build` 在暂存目录构建、校验并冒烟验证，生成运行包 ZIP、`releases.win.json`、`release.json` 和本地导入 ZIP。`--signing-certificate` 选择签名证书，`--product` 指定清单身份，默认为 `heron_ai`。协议与签名规则见 [protocol](../../tools/release/protocol/)。

默认成品目录 `dist/releases/<version>/` 禁止覆盖。文件复制和校验完成后才原子提交 `release.json`，中断时缺少此清单的目录不可消费。`verify` 复核已有成品。以上命令都不会上传或安装。
