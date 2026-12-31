# OpenMind

OpenMind 是 Windows 本地脑图编辑器。大纲和画布同步选择、编辑和折叠分支。画布支持向右、向左、向下、向上、左右分布和上下分布六种排列。只有中心主题和独立主题可以自由移动。画布和大纲都支持拖拽换父级、调整同级顺序；普通节点仍按实际尺寸自动排布。还可以框选多个主题添加外框，并直接在外框顶部写注释。画布和大纲均可批量剪切、复制、粘贴、删除和撤销，支持查找标题和备注，主题可添加脑图、Markdown 和网页引用，也能点击其中的网页链接或粘贴 Markdown 标题与列表。可切换分支配色和线型，为主题设置形状、颜色、表情、图片和徽标。编辑会自动写入本地正式文件，保存时不会覆盖被其他窗口修改的版本。新建脑图默认保存为一个 `.omind` 文件，复制这一个文件即可带走节点、图片和样式。只有 `.omind` 可编辑和自动保存；Markdown、XMind、OPML 等可打开预览、导入为 `.omind` 或导出交换。支持 draw.io 导出。查看[使用说明](manual.md)。

## 工作台

打开文档后可同时查看左侧文件／大纲和右侧脑图。画布上方的浮动工具栏把操作分成「主题、历史、模板、版式、格式」；选中主题后可从「更多」插入表情、图片和徽标。它不随画布平移或缩放；下方状态栏显示保存状态、主题选择和缩放。按 `Ctrl+B` 隐藏侧栏，右下角可打开小图或一键适合画布。

在大纲切换到 Markdown 后，点击节点正文的「编辑」可直接在渲染结果里修改，并在同一个编辑器中切换源码；正文只写回当前节点，不重新解析整棵脑图。主题详情的备注也使用同一原生控件，外部文件预览仍是只读。窄栏中的宽表格可独立横向滚动。

## 文档标签

康师傅插件需要宿主接口 5.2。在 Dock 的 `+` 菜单中选择「脑图」会新建独立页签，空白页可以直接打开一张脑图。继续打开文件会创建新页签，重复打开同一路径会定位到原页签。每页独立编辑、保存和关闭，可以拖动分屏或浮动。普通打开或点击引用的 Markdown 文件会在独立页签中用 Heron 原生编辑器编辑原文，支持渲染、源码和 Ctrl+S 保存。选择「导入」仍会生成脑图。

独立版窗口标题栏中的文档标签与主菜单同排，不占用画布空间。新建、打开、导入或从模板创建的脑图可以并行编辑。打开文件时可多选；重复打开同一路径会切换到现有标签。每个标签独立保留编辑内容、撤销历史、选中主题、Markdown／大纲模式和画布视角。

点 `+` 或按 `Ctrl+N` 新建，`Ctrl+Tab` / `Ctrl+Shift+Tab` 切换，`Ctrl+W` 或中键关闭。右键标签可关闭其他标签、复制文件路径；标签过多时可横向滚动或打开列表。关闭标签或窗口时会逐个确认未保存的文档。

## 模板与格式

点画布浮层的「模板」预览九种内容模板，新建时同时带入示例结构、连线和配色。选中主题后点「格式」，分别调整形状、文字、分支和外框；单选还可以把格式应用到同级或直接子主题。格式编辑可撤销，保存为 `.omind` 会保留这些设置。

## 打开 XMind

通过 [内置 XMind 解析器](Source/OpenMind.Editor/Formats/XMind) 读取首张工作表。主题和节点上的配色、字体、形状、连线、排列、折叠、备注和内嵌位图会进入与原生文件相同的编辑树。缺少的字体使用系统回退字体，特殊结构会映射到现有排列方式，独立主题保留各自的坐标、外框和子树。支持同层对齐、分支外框、圆形、标签色点、任务进度和重要主题。手绘边框采用近似绘制。

原生文件和 XMind 包以图片内容的 SHA-256 命名资源。重复引用只写一份原图。PNG、JPEG、WebP、GIF 和 BMP 保留源文件字节，画布使用不超过 600 × 420 的共享预览。单张上限 32 MiB、5000 万像素。选中带图主题可在图片菜单中选择“原图另存为”。Markdown 只携带预览图。

打开 XMind 是只读预览；“转为 .omind 编辑”或直接“导入”会在本地文档目录建立可编辑副本，不改原文件。导出 XMind 会重建单张工作表，图片保存在 resources/ 中。其他工作表、关系线、概要等内容不会随之导出。

## 字体

界面和画布内置 Google Sans 与 Noto Sans SC，各含 400、500、600、700 四档字重。拉丁字符和数字优先使用 Google Sans，中文使用 Noto Sans SC，缺字由系统字体补足。分发时保留 [字体和授权文件](Assets/Fonts/)。

## 运行

从 Nest 根目录执行以下命令。需要 Windows x64、.NET 11 SDK 和 [Heron 源码](https://github.com/ornithologist-love/Heron)。默认使用与 Nest 同级的 `Ksf/Heron` 子模块。其他源码位置可通过 MSBuild 属性 `HeronSourceRoot` 指定，打包插件时可向 `Build-Plugin.ps1` 传 `-HeronRoot`。

```powershell
git -C ../Ksf submodule update --init Heron
dotnet publish OpenMind/OpenMind.csproj -c Release --self-contained true --configfile ../Ksf/Heron/nuget.config
./Binaries/OpenMind/OpenMind.exe
```

文档保存在选择的本地路径。主题、最近文件列表和日志保存在 `%LOCALAPPDATA%\OpenMind`，程序不接管文件关联。 康师傅插件支持进程启动前通过绝对路径 `HERON_OPENMIND_DATA_DIR` 隔离插件工作台状态及其本地文档；不影响独立版。界面语言可在帮助菜单中选择跟随系统、简体中文或 English，更改后需重启生效。

打包前在 [plugin.json](Facade/Heron/Client.Plugin.OpenMind/plugin.json) 的 `modules` 中选择入口。两个模块共用 `Heron.Plugin.OpenMind.dll`，均使用 `startup`。保留其中一项即可只注册该入口，同时列出两项则两边都注册。

| 入口 | `name` | `entry_type` |
| --- | --- | --- |
| Dock 标签 | `OpenMindTab` | `Heron.Plugins.OpenMind.OpenMindTabModule` |
| 侧栏 | `OpenMindSidebar` | `Heron.Plugins.OpenMind.OpenMindSidebarModule` |

在康师傅的「设置 → 插件市场」导入 `OpenMind/Build-Plugin.ps1` 生成的完整 ZIP。宿主与当前插件都支持热替换时，新版本立即生效，已打开的脑图窗口会关闭，请提前保存。旧版声明需要重启时，按插件市场提示重新启动一次。

## Windows 资源管理器缩略图

缩略图是独立的 Windows x64 Shell 组件，桌面端和康师傅插件共用。默认不修改文件打开方式；只给当前 Windows 用户注册 `.omind` 的缩略图处理器。预览为简化脑图，旧文件也可直接生成，不用重新保存。

在本目录的 x64 Visual Studio 开发者 PowerShell（需 C++ 工具链和 Windows SDK）运行：

```powershell
dotnet publish Tools/OpenMind.Thumbnail/OpenMind.Thumbnail.csproj -c Release -o ../Binaries/OpenMind-Thumbnail
./Tools/OpenMind.Thumbnail/Register-Thumbnail.ps1 -ProviderPath ../Binaries/OpenMind-Thumbnail/OpenMind.Thumbnail.dll
```

在资源管理器使用中、大或超大图标视图。要撤销注册，执行 `./Tools/OpenMind.Thumbnail/Register-Thumbnail.ps1 -Remove`。

## CLI：查找和修改节点

发布 OpenMind 本体时会把 `OpenMindCLI.exe` 一起放进同一目录（包括便携版）；CLI 不需要启动桌面程序。

```powershell
$cli = './Binaries/OpenMind/OpenMindCLI.exe'
& $cli tree './计划.omind'
$match = & $cli find './计划.omind' '里程碑' | ConvertFrom-Json
# 假设找到的目标路径是 0/2；先预览，再用同一个版本确认写入：
& $cli set './计划.omind' '0/2' --expect $match.version --note '已通过评审' --dry-run
& $cli set './计划.omind' '0/2' --expect $match.version --note '已通过评审'
```

`tree` 和 `find` 输出 JSON，包括版本号及节点路径（根为 `0`，子节点从 `1` 开始）。`set` 改标题或备注；`add` 在指定父节点下追加子节点。两者都必须提供 `--expect`，支持 `--dry-run`。修改后返回新版本；节点路径只对原版本有效。CLI 和桌面端共用 `.omind` 编解码与保存校验，保留未修改节点的样式、图片和布局。版本冲突不写入，退出码为 `3`，应重新读取并确认节点路径；参数错误为 `2`，其他读写失败为 `1`。

## 便携版

在上面的发布命令末尾追加 `-p:OpenMindPortable=true`。将 `Binaries/OpenMind-Portable` 整个目录放到可写位置，双击 `OpenMind.exe` 即可使用，无需安装 .NET。

便携版把主题、最近文件列表和日志写入程序旁的 `Data` 目录。文档仍保存在自己选择的位置。分享程序时请排除 `Data` 目录。

## 上游许可

编辑器改编自 [Zhijian](https://github.com/dotnet9/Zhijian/tree/566ab283b7e4498cb93f2005f72f1fd3889e6457)，脑图控件和格式转换改编自 [CodeWF.Avalonia.MindView](https://github.com/dotnet9/CodeWF.Avalonia/tree/2cd912fc1cf11df44e3f052437b1715b9fcf6f9c/src/MindView/CodeWF.Avalonia.MindView)。两者使用 MIT 许可，原文见 [Zhijian](Licenses/Zhijian.txt) 和 [MindView](Licenses/MindView.txt)。
