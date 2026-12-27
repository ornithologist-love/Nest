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
| **[HeronSourceControl](HeronSourceControl/README.md)** | 源码直管 | Git、Perforce 工作区和 Unreal 资产对比（`heron.source-control`） |

## 快速开始

克隆本仓库（包含子模块）：

```bash
git clone --recurse-submodules https://github.com/ornithologist-love/Nest.git
```

如果已克隆但未拉取子模块：

```bash
git submodule update --init --recursive
```

## Windows 桌面工具

在 Windows x64 上准备 PowerShell 7.2+、.NET 9 或更高版本的 SDK（需支持 .NET 8 目标框架和 C# 13）、带 Windows SDK 的 MSVC C++ 桌面工具和支持 2024 Edition 的 Rust。将 Heron 框架源码放在同级目录或用 `-HeronRoot` 指定。

```powershell
pwsh -File ./Build-DesktopTools.ps1 -HeronRoot ../Heron
```

默认在 `Binaries/DesktopTools` 生成两个可单独导入的插件包与双应用便携包 `NestTools-win-x64.zip`。只需要单个插件时加 `-Tool HeronSnapshot` 或 `-Tool HeronSourceControl`。版本管理首次编译会安装固定版本的 UniFFI 生成器，也可用 `-Bindgen` 指向已安装的 `uniffi-bindgen-cs`（v0.11.1+v0.31.0）。

## 插件图标

六个插件共用 [图标生成器](Icons/Generate)，各自保留独立的图形和配色。初始化子模块后，在仓库根目录运行 `dotnet run --project Icons/Generate`，生成 Windows 多尺寸 ICO、彩色 PNG 和常态、选中态侧栏蒙版。
