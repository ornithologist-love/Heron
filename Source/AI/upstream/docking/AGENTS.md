# dsh-better-sidebar 仓库规则（AGENTS）

> 这里只放**每次动手都要遵守**的规则。细则、模板与历史记录在 docs/：

| 想找什么 | 去哪 |
| --- | --- |
| 工作台交付与上游补丁 | [Heron.AI Git 工作流](../../Docs/guides/git-workflow.md#工作台源码与上游补丁) |
| 开发规范细则（构建 / i18n / 皮肤 / 稳态 / 测试矩阵） | [docs/development.md](docs/development.md) |
| DSH 基线、支持线、抬基线清单 | [docs/dsh-version-adaptation.md](docs/dsh-version-adaptation.md) |
| 宿主契约（原 §3.4 第 1–13 条，编号不变） | [docs/host-contracts.md](docs/host-contracts.md) |
| 插件接入 API 全参考 | [docs/external-plugin-guide.md](docs/external-plugin-guide.md) |
| 设计史、历次适配与分诊记录 | [docs/plans/](docs/plans/) |

---

## 0. 仓内维护

- Docking 随 Heron.AI 主仓提交和交付。上游来源、基准和按需导入方式见 [Git 工作流](../../Docs/guides/git-workflow.md#工作台源码与上游补丁)。保留原始 [MIT 许可证](LICENSE)。
- 保留运行时包名 `dsh-better-sidebar`、`ctx.betterSidebar` 和布局存储契约。目录名 `docking` 用于仓内源码维护。

## 1. 硬约束

- 宿主接线走公开 API 或插件自有路由。确需扩展 DSH 时按 [Heron.AI 定制规范](../../Docs/architecture/dsh-customization.md) 在父仓对应范围处理。
- **挂载只走 `cordis.patch.yml` + profile 机制**：插件作为独立包被 profile 引用，不反向侵入 DSH。
- **市场受管安装约束**：`dependencies` / `peerDependencies` / `optionalDependencies` 不得出现 `cordis`；`scripts` 不得含 `preinstall` / `install` / `postinstall` / `prepare`（tests/market-manifest.spec.ts 守护）。

## 2. 门禁：改什么跑什么

| 改动 | 必跑 |
| --- | --- |
| 任何非文档改动 | typecheck + lint + test |
| 动构建产物 / 公开导出面 | 上面 + build + check:consumer-types |
| 动承载面（客户端渲染、tab、原生侧栏、编辑器、文件 / Git / 终端路由、事件通道） | 上面 + **test:mount**（真实宿主 + Chromium） |
| 动 win32 分支 / 安装脚本 | 上面 + test:windows |
| 改搜索引擎 | check:engines |
| 抬 DSH 基线 | [docs/dsh-version-adaptation.md](docs/dsh-version-adaptation.md) 的清单 |

- 本地挂载冒烟依次运行 `pnpm build`、`pnpm pack` 和 `pnpm test:mount`。它在独立测试配置中安装产物，用 Chromium 从工作台打开文件、编辑并保存，同时检查页面错误。见 [挂载冒烟](docs/development.md#挂载冒烟部署层唯一信号)。
- 环境：`NODE_OPTIONS=--max-old-space-size=4096`；**不要加 `--legacy-peer-deps`**；本机 registry 是 npmmirror，装不到新预发布时加 `--registry https://registry.npmjs.org`。
- 已知 flake：tests/fs-watch.spec.ts 满载下偶发超时（#868），隔离跑通过即可，不要为它改代码。

## 3. 构建与交付

在 Heron.AI 根目录用 `npm run build` 构建和组装产品。Docking 使用根工作区的 pnpm 和锁文件，包内门禁从根目录用 `pnpm --filter dsh-better-sidebar` 执行。

不可省的三件事：

- **版本号三处齐**：package.json / dsh.plugin.json / SIDEBAR_SERVICE_VERSION（tests/service.spec.ts 锁步校验）。
- **Release note 中英双语、面向用户**：写现象 / 变更 / 影响面，**不写内部发布细节**；**贡献者必须署名**（`@handle` + PR 链接表）。

## 4. 开发红线

每条一句话；理由、示例与例外在 [docs/development.md](docs/development.md) 对应小节。

- **构建纯度**：client bundle 禁止 value-import `@dsh-external/*` 或非白名单 `@deepseek-ai/*`（tsdown.config.ts 拦截）；跨插件交互走 `ctx.betterSidebar`。
- **懒加载 chunk**：重依赖只在 `lib/client-<name>.js`，经 `/sidebar/bundle` 下发；核心 bundle 禁止静态 import `src/client/chunks/*`；`CHUNK_NAMES` 的 5 处镜像要同步。
- **i18n**：新增 zh key 必须同步 locales-ja.ts 与其余词典（tests/locales.spec.ts 守护）。
- **保存语义**：写盘前按磁盘现状还原编码与行尾；客户端只发送 LF。
- **皮肤**：视觉值只用 `--dsw-alias-*` / `--dsw-font-*` / `--ds-*`，零硬编码颜色，插件没有任何豁免面。
- **图标**：宿主 `Icon*` 默认 16px，要 14px 显式传 `size={14}`；设置页导航图标走 `settings.section.icon` 插槽，不要用「标记行 + CSS 遮盖」。
- **稳态开销**：轮询器 / socket / 观察者按可见性门控；每会话 / 每资源的东西单例化；模块级 Map 必须有上限与淘汰。
- **单一数据源**：git 状态轮询只有 src/client/ui/git-status.ts 一条，不要自建第二个。
- **接入 API 即文档**：src/client/service.ts 与 src/client/builtins/ 的行为变更必须同步 [docs/external-plugin-guide.md](docs/external-plugin-guide.md)。
- **不写运行时兼容层**：抬基线就抬下限，旧宿主固定旧插件版本（见 [docs/dsh-version-adaptation.md](docs/dsh-version-adaptation.md)）。

## 5. 去哪找什么

- 测试契约写在每个 spec 的头注释里；子系统到 spec 的映射与跨平台三规则在 [docs/development.md](docs/development.md)。
- 用户可见变更：CHANGELOG.md（中文权威）+ CHANGELOG_EN.md。
