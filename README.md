# Nest

Heron 生态公开插件与工具集合仓库。

## 仓库内容

| 模块 | 引入方式 | 说明 |
| :--- | :--- | :--- |
| **`BetterTaskManager`** | Git Submodule ([ornithologist-love/BetterTaskManager](https://github.com/ornithologist-love/BetterTaskManager)) | Windows 进程、性能监控、服务、磁盘与启动项管理插件 (`heron.btm`) |
| **`XmindParser`** | 源码直管 (`XmindParser/`) | XMind 思维导图大纲浏览与结构化 JSON / Markdown 导出插件 (`heron.xmindparser`) |

## 快速开始

克隆本仓库（包含子模块）：

```bash
git clone --recurse-submodules https://github.com/ornithologist-love/Nest.git
```

如果已克隆但未拉取子模块：

```bash
git submodule update --init --recursive
```

### 构建 `XmindParser`

```bash
cd XmindParser
dotnet build Facade/Heron/Client.Plugin.XmindParser/Heron.Plugin.XmindParser.csproj -c Release
```
