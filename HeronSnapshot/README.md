# HeronSnapshot

Windows x64 的截图、标注、文字识别和录屏工具。可从宿主的 `heron.snapshot` 页面启动，也可完整解压[便携包](../README.md#windows-桌面工具)后运行 `HeronSnapshot.exe`。

## 运行方式

首次打开可调整快捷键和开机启动选项。默认用 `Shift+Alt+A` 截图，`Shift+Alt+R` 开始或结束录屏。若快捷键已被占用，请在设置中更换。图片和视频分别保存在系统“图片”和“视频”下的 `HeronSnapshot` 目录，偏好设置保存在 `%LOCALAPPDATA%\HeronSnapshot`。

`--background` 只启动托盘，`--capture` 发起截图，`--record` 切换录制，`--self-test` 运行自检。录屏控件放在选区外，空间不足时隐藏。托盘仅在持续空闲、内存读数超过预算且冷却结束时主动回收内存。

## 离线识别

中英文 OCR 模型和运行库随包提供，首次识别无需下载。移动到其他电脑时请保留完整应用目录。
