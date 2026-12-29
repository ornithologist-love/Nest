# Nest

Heron 生态公开插件与工具集合仓库。

## 仓库内容

| 模块 | 引入方式 | 说明 |
| :--- | :--- | :--- |
| **`BetterTaskManager`** | Git Submodule ([ornithologist-love/BetterTaskManager](https://github.com/ornithologist-love/BetterTaskManager)) | Windows 进程、性能监控、服务、磁盘与启动项管理插件 (`heron.btm`) |
| **[SkillsManager](SkillsManager/README.md)** | 源码直管 | 本地技能源编辑和同步，可独立安装 |
| **[OpenMind](OpenMind/README.md)** | 源码直管 | 本地脑图与画布，内置 XMind 解析器，支持 .omind 单文件存储 |
| **[SessionArchive](SessionArchive/README.md)** | 源码直管 | Heron 会话归档、检索、导出和记忆闪卡审核插件 (`heron.session-archive`) |
| **[HeronSnapshot](HeronSnapshot/README.md)** | 源码直管 | 截图、标注、离线 OCR 与录屏（`heron.snapshot`） |
| **[HeronSourceControl](HeronSourceControl/README.md)** | 源码直管 | Git、Perforce 和 Unreal 资产对比。提供独立应用、`HeronSourceControl.Perforce` 类库及 `heron.source-control` 插件 |

## 快速开始

克隆本仓库（包含子模块）：

```bash
git clone --recurse-submodules https://github.com/ornithologist-love/Nest.git
```

如果已克隆但未拉取子模块：

```bash
git submodule update --init --recursive
```

## 插件图标

应用图标（`.ico`、`.png`）和侧栏图标（`navigation.png`）随各插件源码存放在各自的 `Assets` 目录，构建和打包直接使用这些文件。更换图标时更新对应插件的资源即可。
