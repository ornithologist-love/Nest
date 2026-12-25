# 会话归档 · Heron 原生插件

0.3.7 需要支持 `RegisterTool`、并提供 `RenderAsEdit.SetReadOnlyDocument` 的 Windows x64 Heron 客户端。插件启动时注册只读工具 `memory_search`，本地交互主 Agent 可以通过 `tool_search` 发现它，只查询当前工作区的记忆摘要。无需配置 MCP。

构建前将环境变量 `KsfPluginSdkDir` 指向包含 `Heron.ClientFramework.Abstractions.dll` 和新版 `Heron.ClientControls.dll` 的客户端 SDK 目录。从 `Nest/SessionArchive/` 目录运行 `pwsh -NoProfile -File ./Facade/Heron/SessionArchive/Pack.ps1`，在客户端插件市场导入 `.work/SessionArchive/` 下的 ZIP 并重启。桌面页使用 Avalonia 和 .NET 8，随包提供 SQLite 和 Zstd。采集和查看会话无需 Node.js、Python 或模型凭据。

## 使用

工作台沿用效率优先的桌面风格：直角按钮和下划线标签、紧凑双栏、可拖动列表分隔线，窄窗切换列表与详情。来源图标、浅色和深色使用 Heron 共享资源。 「立即归档」固定在会话工具栏左端，执行中同位取消，结果在底栏显示；刷新索引是独立的次要操作。

- 点「立即归档」扫描 Heron.AI 的 MAF 与历史 DSH 会话、Codex、Claude Code 和 Antigravity。可中途取消。查看各来源的读取状态和本次新增、未变化、失败数量。
- 用标题、会话 ID 或工作区查找，按需打开「搜索正文」和「含自动化」。会话列表也会读取尚未归档的 MAF 记录。可复制 Markdown，或导出 Markdown 和 JSON。仅保留可见消息及工具摘要，排除思考过程、工具返回正文和附件原件。
- 选中会话后，详情用单个只读 Markdown 编辑器展示整段会话。代码块和表格原生渲染，可跨消息选择并复制所选 Markdown；正文搜索会跳到首个匹配。各条消息分别解析，未闭合的代码围栏不会把后续消息吞进去。列表、记忆闪卡和审核队列保持轻量，整篇复制、导出和附加格式不变。
- 记忆闪卡从 `~/.ksf/session-memory` 读取，可筛选工作区、复制摘要并从证据跳回来源会话。审核队列支持保留闪卡、跳过合并。写入前获取任务锁并校验版本，仅更新 `review-queue.json`。HY 的向量和记忆库写入仍由记忆任务维护。

<a id="audit"></a>

## 审计

在「审计」查看近 7／30／90 天的每日总量柱状图、按来源或类型的堆叠图，以及每日总量和 7 日移动平均曲线。图表可用鼠标或方向键定位一天，显示准确计数。独立窗口可用 `SessionArchive.exe --audit` 直达。

- **归档版本**：按首次写入时间 `exported_at` 统计仍有 JSON 和配套 Markdown 的归档版本。同一会话的不同版本分别计数，Heron 的两种归档来源合并显示；不包含未归档会话。
- **现存记忆**：按创建日统计现存经验与有效事实，不重建被删除、失效或合并的历史记忆。
- 天按本机时区划分；没有记录的日期保留为零。7 日均值包含显示区间前最多 6 天的数据，今天是未完成的一天。审计只读，不扫描原始会话、不读取正文或向量、不运行采集或记忆任务。

<a id="memory-settings"></a>

## 记忆流水线设置

从会话归档工具栏打开「设置」，填写 Embedding 接口、模型、维度和密钥文件路径，选择已在康师傅配置的 MAF 渠道与 LLM 模型，按需设置推理强度和首次回补天数。可直接运行独立桌面端 `SessionArchive.exe --settings` 打开同一个面板，不用安装或重启康师傅。独立端可用 `dotnet publish Facade/Standalone/SessionArchive.Desktop.csproj -c Release -r win-x64 --self-contained true` 构建（非标准目录布局可设置 `HeronSourceRoot`）。

设置保存在 `~/.ksf/session-memory/settings.json`。首次打开时可预填旧 `Input.json` 中的参数，只有点击保存才创建配置，不修改旧任务或触发器。密钥始终留在单独的密钥文件里（默认 `embedder.key`），JSON 只保存路径。向量库在同目录的 `data/data/vector_db/`；已有库时面板禁止更改 Embedding 模型或维度，避免混写不兼容的向量。

计划任务以 `settings.json` 为唯一记忆配置来源，不采用任务表单、旧 `Input.json` 或命令行的模型覆盖值。一次运行只接受启动时选定的配置版本；运行期间更改文件会阻止后续阶段使用新旧混合的参数，请在任务空闲时保存。调度仍由自动化负责。

<a id="tool-summary"></a>

## 工具调用摘要

连续的工具调用在会话详情、复制／导出 Markdown 和新归档的 Markdown 中合成一行，按工具名累计次数；已有失败状态时显示失败数。真正的用户或助手正文是分组边界，不合并、不丢弃。已归档记录在查看时自动使用压缩展示，不批量重写历史文件。归档 JSON 保留原有结构化工具摘要，仍不保留工具结果正文；记忆提取输入不变。

## 数据和定时任务

默认使用 `~/.ksf/session-archive`。自定义目录时，将 `HERON_AI_SESSION_ARCHIVE_DIR` 设为绝对路径，并确认已登记任务的输出目录一致。沿用已有 `index.json` 和每个版本的 JSON、Markdown。源会话未变化时跳过写入。写入中的日志只读取完整记录，保留上一份完整快照并在后续重试。旧 DSH 会话和对应的 MAF 迁移记录共用一个归档键。原始会话始终只读。

命令行采集使用 `dotnet .work/SessionArchive/plugin/Heron.SessionArchive.dll run`。可传 `--output <绝对路径>`、`--trigger manual|pregel`。测试用的 `--home <独立目录>` 关闭个人来源和输出路径的环境变量继承。

外部调度可调用同一采集器。记忆提取另用 Python、HY 和兼容的 MAF 运行时，只提取符合条件的已完成会话。原生页手动采集不触发定时任务或发送通知。

<a id="memory-recall"></a>

## 按需混合召回

原生 `memory_search` 仅在 Agent 调用时运行，不会在每轮自动触发或注入。先按宿主提供的工作区与显式别名限定卡片，两路分别用已有 Chroma 向量和 BM25 搜索，再按名次融合（RRF）。原生插件复用记忆任务已准备好的 `.venv` 与 `settings.json`，不自动安装依赖、不重建索引、不调用 LLM；仅把用户查询发给配置的 Embedding 接口。接口、配置或索引不可用时保留 BM25，Python 环境不可用或子进程超出时限时降级到 .NET 关键词匹配。

结果只返回当前工作区的净化摘要（默认 5 条，最多 8 条），不返回原始证据或会话，不写入记忆或召回记录。可选 MCP 使用相同检索逻辑。

## 可选的本机记忆 MCP

组装脚本也生成独立的 `.work/SessionArchive/mcp/` 目录。保留整个目录，使用支持 `localWorkspaceOnly` 的 Heron.AI。在工作区之外的可信 MCP 配置文件中加入以下服务，将示例路径替换为实际绝对路径。宿主用 `HERON_MAF_MCP_CONFIG` 指向该文件。

```json
{
  "mcpServers": {
    "archive": {
      "command": "dotnet",
      "args": ["D:/path/to/Nest/SessionArchive/.work/SessionArchive/mcp/Heron.SessionArchive.MCP.dll"],
      "localWorkspaceOnly": true
    }
  }
}
```

本机交互式 MAF 会话通过工具发现使用 `memory_search`。工作区由宿主提供，模型只能检索本项目及显式别名范围内的闪卡摘要，默认 5 条，最多 8 条。来源冲突的卡片会被排除。工具只读，没有全文、原始证据和写入入口。安装桌面插件不会自动启用它。

组装后可从 `SessionArchive/` 目录运行 `node --test Tests/archive.test.mjs`，测试仅使用临时模拟数据。
