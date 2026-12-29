# SessionArchive

[会话归档](Source/SessionArchive/README.md) 是 Heron 原生桌面插件，支持增量归档、全文检索、导出和原生 Hy-Memory 分场景召回。插件 ID 为 `heron.session-archive`。

按[构建与安装说明](Source/SessionArchive/README.md)设置客户端 SDK 路径并打包。桌面插件提供只读工具 `memory_search`。独立 MCP 服务可按需配置。

定时归档和记忆提取可由外部任务调度，HY 引擎位于 `Source/SessionMemory/`。
