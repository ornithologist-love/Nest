# SessionArchive 仓开发约束

[会话归档](Source/SessionArchive/README.md) 是独立安装的 Heron 插件。采集、索引、导出和记忆查询在 `Source/SessionArchive/`，原生 Avalonia 界面在 `Facade/Heron/SessionArchive/`，可选的本机记忆工具在 `Source/SessionArchive.MCP/`。保持插件标识、归档键、已登记任务和用户数据稳定。

从 `SessionArchive/` 目录运行 `pwsh -NoProfile -File ./Facade/Heron/SessionArchive/Pack.ps1`。桌面 ZIP 不携带 MCP SDK。用 `node --test Tests/archive.test.mjs` 验证隔离目录、归档格式和工具边界。测试仅用独立模拟数据，禁止读取真实历史、改用户配置或发通知。

私人定时任务由使用方管理，不放入本项目。保留 `Source/SessionMemory/` 的 HY 引擎和老归档读取能力。
