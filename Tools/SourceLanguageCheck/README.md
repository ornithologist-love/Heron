# Heron / Nest 源码语言检查

只读扫描两仓工作树（已跟踪及未忽略的新文件，含 Nest/BetterTaskManager），不扫描宿主仓。只提供手动图，不登记任务、创建定时器、修改 Git 或安装 hook。

## 手动运行

需要 Python 3.11+、Git、本机 Node 和 Heron AI 已安装的 TypeScript（TS 语法复核）、rustup stable 的 rustfmt（Rust 2024 语法复核，仅 stdin 到 stdout）。在本目录运行 `python -m pip install -r requirements.txt`，`python -B -m unittest test_audit`。按需在表单指定两个 Git 根；相对路径以本目录为基准。默认布局为工作区内 Heron 和工作区同级 Nest。先初始化 Nest 自有子模块。

```powershell
ksf graph validate SourceLanguageCheck.csx --input Input.json
ksf graph run SourceLanguageCheck.csx --input Input.json --standalone --yes
python -B audit.py ../.. ../../../../Nest "$env:TEMP/HeronNestReport"
```

直接运行 Python 时第三参数为专用报告目录，覆盖同名产物。图内写入本次运行的 artifacts。index.html 按规则展开；summary.json 为计数，findings.json 和 findings.csv 包含相对路径、行号（0 表示文件级）及片段。仅供本地审阅，不要公开源码片段。

## 判断规则

- 退出 1：SL001 注释含汉字等非英语文字、SL006 已知资源域静态键不存在、SL007 双语列不完整、SL008 占位符不一致、SL009 重复键、SL012 内联双语 Pick、INPUT 输入或解析异常。先写报告再返回非零，不能把任务失败直接当作执行器崩溃。
- 仅审阅：SL002 中文片段、SL003 其他访问方式或未声明表、SL004 UI/异常候选、SL005 日志、SL010 疑似未引用、SL011 重复文档注释、DYNAMIC 动态键和未知绑定、DATA 测试/提示词/语言资源。不能根据未引用候选直接删键。复核注释和实际符号、数值单位、返回值、异常条件是否一致。
- 按 csproj 的 HeronText Include 读取 JSON，按最近的项目目录关联 C# Tr、ControlText 和 AXAML Localized。支持 HeronSourceControl App 的 .win 优先键、语言选择器自称、命名提示词变量；故意缺列的 sample.partial 标为测试数据。AI Web 客户端通过 `ctx.locale.register` 成对注册的相对路径词表，将对应导出的静态词条标为 DATA，不豁免同文件中的注释或其他业务字符串。不做完整 MSBuild 求值，也不推断动态键、跨项目链接、条件编译或所有 Web 注册表。
- 规则只覆盖 audit.py 的 LANG 和可解析节点。排除生成物、依赖目录及明确的生成文件。非英语字符筛查不等于英语语义证明。统计单位为语法片段，不是唯一文案。未覆盖的格式与跨模块映射须单独人工验收。
