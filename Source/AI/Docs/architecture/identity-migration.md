---
type: decision
covers: [Runtime/Web/HistoryImport.cs]
---

# 产品身份与用户数据迁移

Heron.AI 采用独立的产品标识体系：程序集与命名空间前缀为 `HeronAI`，运行时目录与插件前缀为 `heron-ai`，环境变量前缀为 `HERON_AI_`，默认状态目录为用户主目录下的 `.heron-ai`。

## 会话导入

MAF 的[会话导入](../../Runtime/Web/HistoryImport.cs)只接收历史文本，不执行历史工具调用，也不继承旧审批或凭据。启动时不会改名旧目录，也不会扫描旧用户配置。

## 开源与宿主解耦边界

公共运行时不依赖具体产品名称。旧品牌目录和标识由分发方在自己的交付边界处理。
