# Nest 开发指南

Nest 维护可独立使用和交付的产品。先读[产品索引](README.md)、目标产品 README 和该目录下的 AGENTS.md（如有）。按项目引用与插件清单确认实际入口。先查分支和未提交改动，默认在主干工作，保留无关改动。

## 产品归属

| 需求 | 入口 |
| --- | --- |
| 截图、录屏、OCR、托盘、快捷键 | [HeronSnapshot](HeronSnapshot/README.md) |
| Git、Perforce、P4V 接入、Unreal 资产解析与对比、UAssetAPI 依赖 | [HeronSourceControl](HeronSourceControl/README.md) |
| 其他插件及独立子模块 | [产品索引](README.md)，子模块在其自身仓库维护 |

- 应用逻辑、资源、页面内容、命令、插件入口、清单、依赖和打包脚本归产品目录。各产品独立构建，禁止互相引用、跨产品链接业务源码、创建合集或要求同时发布。
- 可复用的控件、主题、插件契约、加载和通用打包机制归 Heron。先查框架现有实现，只有去掉产品策略仍有明确复用场景时才提取。公共框架不得依赖产品。
- Ksf 维护宿主、业务插件、版型、受管安装、签名和更新。禁止引用 Ksf 私有源码或引入其业务配置。Benchmark 采集 Worker 由 Benchmark 独立维护，不进入截图产品。
- `HeronSourceControl/AssetCore` 提供通用 Unreal 解析库。ProjectH 规则、流水线 CLI 与宿主分发适配归 Ksf。Perforce 传输、会话池和工作区查询归 `HeronSourceControl/P4/Core`。独立应用的 P4 业务和页面在 `P4/` 下按功能分组，直接引用 Core 项目。嵌入方只消费 `HeronSourceControl.Perforce` NuGet 包。禁止从应用向类库引入 UI、Git 运行时或产品规则。Heron 只提供通用进程、控件和插件机制。
- 区分独立插件包与宿主受管应用。按插件 ID、实际项目和发布脚本追踪调用方，不能按相近名称合并产品。

## 构建与验证

- HeronSnapshot 和 HeronSourceControl 的应用入口在各自的 `App/`，插件入口在 `Facade/Heron/`。在目标产品目录运行 `pwsh -File ./Build-Plugin.ps1 -HeronRoot <Heron 仓根>`。HeronSourceControl 的独立程序用 `Build-App.ps1`，Perforce 库用 `dotnet pack`。三个入口独立使用。其他产品按各自 README 构建。禁止写死本机路径。
- 检查新包的清单、宿主 API、入口、图标和私有依赖。插件根目录不复制宿主共享程序集，独立应用的依赖随应用交付。在 Heron 仓执行 `dotnet run --project Source/Client.Host -- --plugins <解包目录> --smoke`。涉及交互时在实际宿主复核，涉及 Ksf 接入时再验证相应消费路径。
- 迁移同步处理源码、构建、发布、引用与文档，删除已废弃的入口和目录。只测试稳定契约和核心机制，使用隔离的模拟数据。构建产物、凭据、私有配置和真实数据不入库。未经明确授权不推送、发布或部署。
