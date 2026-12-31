# HeronSnapshot

Windows x64 的截图、标注、文字识别和录屏工具。可从宿主的 `heron.snapshot` 页面启动，也可完整解压[插件包](#windows-x64-插件打包)后运行 `App/HeronSnapshot.exe`。

## How to Run

首次打开可调整快捷键和开机启动选项。默认用 `Shift+Alt+A` 截图，`Shift+Alt+R` 开始或结束录屏。若快捷键已被占用，请在设置中更换。设置中可将界面语言设为跟随系统、简体中文或 English。图片和视频分别保存在系统“图片”和“视频”下的 `HeronSnapshot` 目录，偏好设置保存在 `%LOCALAPPDATA%\HeronSnapshot`。

`--background` 只启动托盘，`--capture` 发起截图，`--record` 切换录制，`--self-test` 运行自检。录屏控件放在选区外，空间不足时隐藏。托盘仅在持续空闲、内存读数超过预算且冷却结束时主动回收内存。

## Offline OCR

中英文 OCR 模型和运行库随包提供，首次识别无需下载。移动到其他电脑时请保留完整应用目录。

## Windows x64 插件打包

在本产品目录运行以下命令。需要 PowerShell 7.2+、.NET 11 SDK、MSVC C++ 桌面工具和 Windows SDK。

```powershell
pwsh -File ./Build-Plugin.ps1 -HeronRoot ../../Heron
```

`-HeronRoot` 指向 Heron 框架源码。插件包输出到本产品的 `Binaries/`，可通过 `-OutputRoot` 更改。
