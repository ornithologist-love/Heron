---
type: architecture
covers: [ComputerUse/**, packages/agent-plugins/computer-use/**]
---

# 桌面控制（Computer Use）

## 双通道与前台门控

- 桌面插件 `heron.computer-use` 通过宿主工具目录注册 `computer_use`，停用时注销并释放窗口状态。它直接使用 Windows UI Automation 和 Win32，无需独立截图程序。宿主可按需组合 [操作技能](../../packages/agent-plugins/computer-use/skills/computer-use/SKILL.md)。技能只提供说明，不授予桌面权限。
- 后台语义优先：窗口枚举、无障碍树读取、离屏窗口截图、基于控件编号的点击/次级动作/赋值/文本输入/滚动以及条件等待均在后台完成，不抢占用户前台焦点，也不移动鼠标光标。
- 前台显式门控：坐标点击、双击/右键/带修饰键点击、无控件编号的文本输入、按键与快捷键、滚轮坐标滚动、鼠标拖拽，以及不支持后台 UIA 语义时的回退执行，都会切换窗口到前台并接管键鼠输入。未显式传入 `allow_foreground` 时必须直接返回 `background_unavailable` 拒绝执行，且不得发送任何键鼠事件。
- 坐标点击、拖拽和滚动默认使用当前窗口最新截图的像素。工具将横、纵坐标分别除以截图宽、高，再乘当前窗口宽、高并加上屏幕原点。没有截图时使用窗口像素。显式指定 `coordinate_space` 可选 `screenshot`、`normalized`（两轴均为 [0, 1)）或 `window`。未指定坐标空间时兼容显式 `screenshot_scale`，只换算一次。

## 无障碍树与增量差异

- UI Automation 调用在独立 MTA 工作线程上串行执行，避免与宿主 UI 线程发生 COM 死锁；每个窗口在会话内维护最近一次完整快照，用于将 `element_index` 解析为对应控件并计算增量差异。
- 过滤查询保持上下文：按 `query` 过滤无障碍树时，不仅保留命中的节点，同时补齐其完整祖先链，避免丢失控件所属容器语境；节点数超过上限或遍历深度受限时显式标记截断并输出剩余计数。
- 增量差异优先于整树回传：同一窗口连续扫描且未强制 `full_tree` 时，只返回属性变化的节点（`~` 前缀）与被移除的编号区间（`-` 前缀）；若无任何变化则输出固定无变更提示。一旦出现新增节点、父子层级或控件类型结构变化，或变更比例过高，则自动回退到完整无障碍树，避免模型基于错位编号操作。

## 动作校验与快捷键拦截

- 每次写操作与交互都返回显式校验状态（`verified` 或 `unverified`）及细粒度原因，禁止把“调用已发出”伪装成“操作已生效”：
  - 赋值操作在后台写完后立即回读控件值，与期望完全一致才标为 `verified`，回读不到标为 `accessibility action unasserted`，不一致标为 `text mismatch`。
  - 文本追加操作要求回读结果包含新写入文本且相对写入前发生变化，否则标为 `text mismatch`。
  - 语义点击与次级动作对比前后无障碍树签名，签名未变标为 `suspected noop`；所有前台合成键鼠输入默认标为 `unverified`（`synthetic input`），需结合后续状态或截图确认。
  - 目标控件处于禁用状态时在执行前即以 `element_not_enabled` 拒绝。
- 系统级高危快捷键默认拦截：未显式传入 `allow_system_shortcut` 时，拒绝 `Alt+F4`、`Win+L`、`Win+R`、`Win+X`、`Win+D`、`Ctrl+Alt+Delete`、`Ctrl+Shift+Esc` 与 `Alt+Tab`，返回 `system_shortcut_blocked`；校验先于前台切换，确保被拦截时不会误激活目标窗口。

## 窗口截图与游戏输入

- 原生工具随插件常驻。游戏坐标点击和批量点击默认返回截图，普通点击可用 `screenshot=true` 开启。批量 `points` 仅用于同一布局的 1 至 12 个左键单击，先校验全部坐标，每次输入前复查目标与焦点。
- 点击后默认采样至画面连续稳定 400 ms 或等待达到 2500 ms，仅编码最后一帧。独立截图默认立即返回。用 `stable_ms` 调整稳定时间（0 表示立即），用 `timeout_ms` 设置等待上限。`visual.state` 为 `stable` 仅代表采样变化较小，`timeout` 仍返回末帧，`capture_failed` 表示输入已发出，需重新截图确认。

- 窗口截图优先通过 `PrintWindow` 离屏捕获完整内容，纯托管编码为 RGB24 PNG 并按 `scale` 与 `max_edge` 缩放；当硬件加速窗口返回全黑或纯色空白帧时自动回退桌面区域位图抓取并标记捕获方式。截图落盘到本机临时缓存目录并按数量自动清理，不污染用户工作区。支持图片的模型直接接收截图字节，工具返回的 `image_attached` 表示是否附图，远程和本机共用会话预览。
- 窗口解析支持按句柄、进程号、进程名或标题筛选，仅限当前登录会话；匹配 0 个返回 `window_not_found`，匹配多个返回 `window_ambiguous` 并附候选列表，禁止静默猜测目标。
- 游戏窗口操作适用于任意引擎。每次用 `hwnd` 等选择器锁定唯一目标并传 `game=true`，即可按游戏方式分帧移动、按下和松开鼠标。每次按下前检查前台窗口和光标位置。窗口类名只用于自动识别，`is_game=false` 也可以显式使用游戏模式。无选择器的 `focus` 或 `game=true` 只匹配当前会话中唯一可识别的游戏窗口。仅在前台句柄与目标一致时报告聚焦成功。
