# HeronSourceControl

Windows x64 的 Git 和 Perforce 桌面客户端，支持查看文件、对比两个版本和分析 Unreal 资产。可从宿主的 `heron.source-control` 页面进入，也可完整解压[便携包](../README.md#windows-桌面工具)后运行 `HeronSourceControl.exe`。

## 使用

- 打开本地仓库用 `--git <目录>`。请先安装 Git。
- 打开 Perforce 工作区用 `--p4`，查看变更列表用 `--cl <编号>`。请先安装 `p4.exe`，选择服务器、用户和工作区并登录。可以同步、签出、提交、还原、暂存、浏览历史并取回旧版本。P4V 右键菜单集成按需开启。
- 查看本地文件可直接传入文件路径。对比用 `--diff <左文件> <右文件>`，导出资产差异用 `--report <左文件> <右文件> <输出.json>`。

本机设置位于 `%LOCALAPPDATA%\HeronSourceControl`。便携包不携带工作区配置和登录状态。
