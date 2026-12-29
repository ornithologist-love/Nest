# HeronSourceControl

Windows x64 的 Git 和 Perforce 桌面客户端，支持查看文件、对比两个版本和分析 Unreal 资产。可从宿主的 `heron.source-control` 页面进入，也可完整解压[插件包](#windows-x64-插件打包)后运行 `App/HeronSourceControl.exe`。

## 使用

- 打开本地仓库用 `--git <目录>`。请先安装 Git。
- 打开 Perforce 工作区用 `--p4`，查看变更列表用 `--cl <编号>`。请先安装 `p4.exe`，选择服务器、用户和工作区并登录。可以同步、签出、提交、还原、暂存、浏览历史并取回旧版本。P4V 右键菜单集成按需开启。
- 查看本地文件可直接传入文件路径。对比用 `--diff <左文件> <右文件>`，导出资产差异用 `--report <左文件> <右文件> <输出.json>`。

本机设置位于 `%LOCALAPPDATA%\HeronSourceControl`。插件包不携带工作区配置和登录状态。

## Windows x64 插件打包

在本产品目录运行以下命令。需要 PowerShell 7.2+、支持 .NET 8 和 C# 13 的 .NET SDK、MSVC C++ 桌面工具和 Windows SDK。Rust 需支持 2024 Edition。首次构建会安装 UniFFI 生成器，也可用 `-Bindgen` 指定已安装的 `uniffi-bindgen-cs`（v0.11.1+v0.31.0）。

```powershell
pwsh -File ./Build-Plugin.ps1 -HeronRoot ../../Heron
```

`-HeronRoot` 指向 Heron 框架源码。插件包输出到本产品的 `Binaries/`，可通过 `-OutputRoot` 更改。
