# 会话归档 · Heron 原生插件

0.3.3 需要支持 `RegisterTool`、并提供 `RenderAsEdit.SetReadOnlyDocument` 的 Windows x64 Heron 客户端。插件启动时注册只读工具 `memory_search`，本地交互主 Agent 可以通过 `tool_search` 发现它，只查询当前工作区的记忆摘要。无需配置 MCP。

构建前将环境变量 `KsfPluginSdkDir` 指向包含 `Heron.ClientFramework.Abstractions.dll` 和新版 `Heron.ClientControls.dll` 的客户端 SDK 目录。从 `Nest/SessionArchive/` 目录运行 `pwsh -NoProfile -File ./Facade/Heron/SessionArchive/Pack.ps1`，在客户端插件市场导入 `.work/SessionArchive/` 下的 ZIP 并重启。桌面页使用 Avalonia 和 .NET 8，随包提供 SQLite 和 Zstd。采集和查看会话无需 Node.js、Python 或模型凭据。

## 使用

工作台沿用效率优先的桌面风格：直角按钮和下划线标签、紧凑双栏、可拖动列表分隔线，窄窗切换列表与详情。来源图标、浅色和深色使用 Heron 共享资源。 「立即归档」固定在会话工具栏左端，执行中同位取消，结果在底栏显示；刷新索引是独立的次要操作。

- 点「立即归档」扫描 Heron.AI 的 MAF 与历史 DSH 会话、Codex、Claude Code 和 Antigravity。可中途取消。查看各来源的读取状态和本次新增、未变化、失败数量。
- 用标题、会话 ID 或工作区查找，按需打开「搜索正文」和「含自动化」。会话列表也会读取尚未归档的 MAF 记录。可复制 Markdown，或导出 Markdown 和 JSON。仅保留可见消息及工具摘要，排除思考过程、工具返回正文和附件原件。
- 选中会话后，详情用单个只读 Markdown 编辑器展示整段会话。代码块和表格原生渲染，可跨消息选择并复制所选 Markdown；正文搜索会跳到首个匹配。各条消息分别解析，未闭合的代码围栏不会把后续消息吞进去。列表、记忆闪卡和审核队列保持轻量，整篇复制、导出和附加格式不变。
- 记忆闪卡从 `~/.ksf/session-memory` 读取，可筛选工作区、复制摘要并从证据跳回来源会话。审核队列支持保留闪卡、跳过合并。写入前获取任务锁并校验版本，仅更新 `review-queue.json`。HY 的向量和记忆库写入仍由记忆任务维护。

## 数据和定时任务

默认使用 `~/.ksf/session-archive`。自定义目录时，将 `HERON_AI_SESSION_ARCHIVE_DIR` 设为绝对路径，并确认已登记任务的输出目录一致。沿用已有 `index.json` 和每个版本的 JSON、Markdown。源会话未变化时跳过写入。写入中的日志只读取完整记录，保留上一份完整快照并在后续重试。旧 DSH 会话和对应的 MAF 迁移记录共用一个归档键。原始会话始终只读。

命令行采集使用 `dotnet .work/SessionArchive/plugin/Heron.SessionArchive.dll run`。可传 `--output <绝对路径>`、`--trigger manual|pregel`。测试用的 `--home <独立目录>` 关闭个人来源和输出路径的环境变量继承。

外部调度可调用同一采集器。记忆提取另用 Python、HY 和兼容的 MAF 运行时，只提取符合条件的已完成会话。原生页手动采集不触发定时任务或发送通知。

## 可选的本机记忆检索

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

本机交互式 MAF 会话通过工具发现使用 `memory_search`。工作区由宿主提供，模型只能按关键词检索本项目及显式别名范围内的闪卡摘要，默认 5 条，最多 8 条。来源冲突的卡片会被排除。工具只读，没有全文、原始证据和写入入口。安装桌面插件不会自动启用它。

组装后可从 `SessionArchive/` 目录运行 `node --test Tests/archive.test.mjs`，测试仅使用临时模拟数据。
