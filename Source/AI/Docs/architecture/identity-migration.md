---
type: decision
covers: [tools/identity-migration, Runtime/Web/HistoryImport.cs]
---

# 产品身份与用户数据迁移

Heron.AI 采用独立的产品标识体系：程序集与命名空间前缀为 `HeronAI`，运行时目录与插件前缀为 `heron-ai`，环境变量前缀为 `HERON_AI_`，默认状态目录为用户主目录下的 `.heron-ai`。

## 旧身份由分发方声明

[身份迁移工具](../../tools/identity-migration/legacy-identity.mjs)由分发方显式调用。调用方传入包列表和解析目录，工具检查各包的 `heronAi.legacyIdentity` 描述文件。MAF 启动时不会执行目录改名或扫描旧用户配置。

描述文件版本为 1。路径必须留在所属包内，不得经过符号链接。未知字段、越界路径和相互冲突的标识映射会被拒绝。标识替换先匹配完整名称，再按声明顺序匹配前缀。未提供描述时保持原有目录和标识。

## 状态目录与聊天数据迁移

显式调用 [prepareStateDirectory](../../tools/identity-migration/branding.mjs) 时，只有默认目录尚不存在才会将声明中的旧目录改名。合并聊天文件遇到同名异内容时用内容哈希区分。指定其他状态目录则直接使用该目录。

## 配置与凭据兼容

离线工具按声明处理旧版配置标识。MAF 的[会话导入](../../Runtime/Web/HistoryImport.cs)只接收历史文本，不执行历史工具调用，也不继承旧审批或凭据。

## 开源与宿主解耦边界

各分发方维护各自的旧标识声明。公共运行时不依赖具体产品名称。
