# 会话归档 · Heron 原生插件

0.3.15 需要支持 `RegisterTool`、并提供 `RenderAsEdit.SetReadOnlyDocument` 的 Windows x64 Heron 客户端。插件启动时注册只读工具 `memory_search`，本地交互主 Agent 可以通过 `tool_search` 发现它，只查询当前工作区的记忆摘要。无需配置 MCP。

构建前将环境变量 `KsfPluginSdkDir` 指向包含 `Heron.ClientFramework.Abstractions.dll` 和新版 `Heron.ClientControls.dll` 的客户端 SDK 目录。从 `Nest/SessionArchive/` 目录运行 `pwsh -NoProfile -File ./Facade/Heron/SessionArchive/Pack.ps1`，在客户端插件市场导入 `.work/SessionArchive/` 下的 ZIP 并重启。桌面页使用 Avalonia 和 .NET 11，随包提供 SQLite 和 Zstd。采集和查看会话无需 Node.js、Python 或模型凭据。

## 使用

工作台沿用效率优先的桌面风格：直角按钮和下划线标签、紧凑双栏、可拖动列表分隔线，窄窗切换列表与详情。来源图标、浅色和深色使用 Heron 共享资源。 「立即归档」固定在会话工具栏左端，执行中同位取消，结果在底栏显示；刷新索引是独立的次要操作。界面语言可在「设置」中选择跟随系统、简体中文或 English，更改后重启应用生效。

- 点「立即归档」扫描 Heron.AI 的 MAF 与历史 DSH 会话、Codex、Claude Code 和 Antigravity。可中途取消。查看各来源的读取状态和本次新增、未变化、失败数量。
- 用标题、会话 ID 或工作区查找，按需打开「搜索正文」和「含自动化」。会话列表也会读取尚未归档的 MAF 记录。可复制 Markdown，或导出 Markdown 和 JSON。仅保留可见消息及工具摘要，排除思考过程、工具返回正文和附件原件。
- 选中会话后，详情用单个只读 Markdown 编辑器展示整段会话。代码块和表格原生渲染，可跨消息选择并复制所选 Markdown；正文搜索会跳到首个匹配。各条消息分别解析，未闭合的代码围栏不会把后续消息吞进去。列表、记忆闪卡和审核队列保持轻量，整篇复制、导出和附加格式不变。
- 「HY 记忆」可选当前代码、任务进展、个人偏好、事实演化、编辑历史；工作区可筛选，命中可复制摘要或跳回来源会话。不会执行闪卡粗筛、合并或消融。

<a id="transfer"></a>

## 跨机器导入和导出

在「会话」页点「导出全部」，选择一个 `.ksfarchive` 文件。导出会临时采集本机可读取的会话，保留全部已归档版本、索引和采集报告，不受筛选条件影响，也不改写本机归档。尚未完整采集的条目会显示数量，可在源会话写入结束后重新导出。

文件还包含 HY 记忆闪卡、事实演化、已采集的编辑证据、向量和图索引、写入回执、召回统计、分析记录、工作区别名、记忆身份与处理进度。审计图表根据导入后的数据重新计算。文件经过压缩和完整性校验，未加密，可能包含会话正文与代码片段，请妥善保管并只导入可信设备生成的文件。

在目标机器点「导入归档」，选择文件并确认。会话按归档键和版本指纹合并，保留本机历史，重复导入不会重复添加版本。同一会话以更新时间较新的版本为准。原始聊天文件和任务配置保持不变。

**包含 HY 记忆库时，会整库替换目标机器的闪卡与分析数据。** 向量索引同步对应的 Embedding 模型名和维度。密钥、服务地址、Python 环境不随包迁移，查看会话与闪卡无需配置模型。若要在新机器上使用语义召回，请在目标机器配置匹配的服务与密钥。请在记忆写入任务空闲时迁移。

命令行可使用 `dotnet .work/SessionArchive/plugin/Heron.SessionArchive.dll export --file <绝对路径.ksfarchive>` 和 `dotnet .work/SessionArchive/plugin/Heron.SessionArchive.dll import --file <绝对路径.ksfarchive> --replace`。两者均支持 `--home <独立目录>`。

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

连续的工具调用在会话详情、复制／导出 Markdown 和新归档的 Markdown 中合成一行，按工具名累计次数；已有失败状态时显示失败数。真正的用户或助手正文是分组边界，不合并、不丢弃。已归档记录在查看时自动使用压缩展示，不批量重写历史文件。归档 JSON 保留工具名称等简短摘要，不保留工具返回正文。可选的局部编辑证据仅用于编辑历史，不进入 Markdown、普通导出或 HY 模型输入。

## 数据和定时任务

默认使用 `~/.ksf/session-archive`。自定义目录时，将 `HERON_AI_SESSION_ARCHIVE_DIR` 设为绝对路径，并确认已登记任务的输出目录一致。沿用已有 `index.json` 和每个版本的 JSON、Markdown。源会话未变化时跳过写入。写入中的日志只读取完整记录，保留上一份完整快照并在后续重试。旧 DSH 会话和对应的 MAF 迁移记录共用一个归档键。原始会话始终只读。

命令行采集使用 `dotnet .work/SessionArchive/plugin/Heron.SessionArchive.dll run`。可传 `--output <绝对路径>`、`--trigger manual|pregel`。测试用的 `--home <独立目录>` 关闭个人来源和输出路径的环境变量继承。

外部调度可调用同一采集器。记忆提取另用 Python、HY 和兼容的 MAF 运行时，只提取符合条件的已完成会话。原生页手动采集不触发定时任务或发送通知。

<a id="memory-recall"></a>

## 按需 HY 召回

`memory_search` 仅在 Agent 调用时运行，不会在每轮自动注入。不混排场景：`scene=coding`（默认，当前代码事实和经验）、`scene=working`（任务进展与通用做法）、`scene=chat`（个人偏好和对话事实）。生产力场景按 HY 原生顺序返回，当前事实在经验之前。Chat 不支持 HY 工作区过滤，宿主只允许与项目匹配的已归档会话，校验用户、会话、来源和当前派生层，不返回 L1 原文或跨项目合并的已知记录。桌面可以主动搜索全部工作区；Agent 工具不能指定工作区或切换分支。

- Coding / Working 用工作区真实 checkout 的具名分支约束查询；P4、非 Git、分离 HEAD 或读取失败时不将任意已知分支冒充当前分支。HY 仍能返回 `branch=NULL` 的旧记录，一律标「分支未知」。`source` 可选，只查指定来源。代码现状以 checkout 为准。
- `history=true` 仅附当前事实的 HY 演化摘要，不把被取代项当候选。跨会话改名不保证自动取代，也不会把不相关的会话改成相同 ID。
- `edits=true` 额外读取原生 `HyCodeMem` 对已确认局部差异的版本展示，按用户、项目、分支、来源和文件精确隔离。这些是历史证据，不是当前代码。设置中的 `capture_edit_history` 默认关闭；开启后只采集带分支的、未截断的 MAF 成功编辑，跳过超长、敏感、无法确认及不支持的编辑，不重建历史 diff。现有归档仅有工具摘要时不会补造差异。
- 桌面会话详情显示最近一次原生写入回执：无新增、失败待重试、结果未确认，或已写入。用「查这场会话的记忆」核对本次结果是否包含最近一次已写入的 ID，也会区分场景不符。检索忙、超时或不可用单独提示；不从结果数量推断是否写入。

设置中的 `native_scene_routing` 可让 HY 在后续增量处理中原生选择三个场景；关闭时维持 Coding 优先，无工具时 SDK 仍可回退 Chat。设置不重放旧会话。

`hy-identity.json` 固定主 `user_id`，并可显式列出同一用户历史上误用的 `legacy_user_ids`；`workspace-aliases.json` 的规范根和显式别名用于跨 checkout 位置识别项目。迁移时一起保留这两个文件，不依赖 Git。旧库保留原 ID；多个历史命名空间分别调用 HY，用返回顺序合并。默认只返回净化和截断的摘要；不会返回来源原文、完整工具参数或全量会话。检索不调用 LLM，Embedding 沿用已有配置。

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

本机交互式 MAF 会话通过工具发现使用 `memory_search`。工作区由宿主提供，模型只能检索本项目及显式别名范围内的闪卡摘要，默认 5 条，最多 8 条。来源冲突的卡片会被排除。工具只读，没有全文、原始工具返回和写入入口；历史字段必须显式请求。安装桌面插件不会自动启用它。

组装后可从 `SessionArchive/` 目录运行 `node --test Tests/archive.test.mjs`，测试仅使用临时模拟数据。
