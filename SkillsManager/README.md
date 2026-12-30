# Skills 管理器

独立 Windows 桌面应用，遵循 Heron 视觉规范与控件体系（`ShellWindow`、`IconButton`、`FluentIcons.Avalonia`、`ToastHost`、暖玉 Light / 墨玉 Dark 双主题），不嵌入 Heron，不附带任何技能。

- **一个技能源**：默认 `%LOCALAPPDATA%\Nest\SkillsManager\Library`，可在「工作区设置」换成任意独立目录。覆盖路径只写当前用户的配置，不改变应用默认值或移动旧文件。可在源中新建、编辑、移除和导入技能。
- **原生 RenderAsEdit 与源码双视图**：复用 `Heron.ClientControls.Text.RenderAsEdit`，通过原生 AvaloniaEdit 渲染并编辑 `SKILL.md` 完整文档（不使用 WebView 或 Node），YAML Frontmatter 直接嵌入正文顶部可就地编辑并随正文滚动；随时可切换「渲染编辑 / 源码」共用同一份文档、光标与撤销历史，支持 `Ctrl+F` 文档内查找、撤销/重做与草稿保护。正文使用随包 Google Sans + Noto Sans SC，代码使用 Heron 等宽字体并带语法高亮，支持原生可编辑表格、分割线与本地技能目录内位图与受控静态 SVG 预览，并支持 Heron 内置图标和 Markdown 提示块。
- **单向下发与批量安全更新**：以技能源为唯一权威，按完整目录 SHA-256 与同步基线判定「与源一致 / 可更新 / 目标有本地修改 / 冲突 / 内容不同 · 新旧未知」。支持在安装位置行内一键安装/更新/对比/卸载，以及一键同步全部「可更新」副本；存在本地修改、冲突或新旧未知时，必须先查看文件与行级文本 Diff 再决定是否覆盖。
- **目录文件浏览与独立备份恢复**：内置「目录文件」标签页浏览 `references/`、`scripts/`、`assets/` 等附属文件。所有保存、覆盖与移除前的完整目录自动隔离备份于 `%LOCALAPPDATA%\Nest\SkillsManager\Backups`，可在「备份历史与恢复」弹窗中按技能筛选并一键恢复。
- **工具目录**：默认内置 7 个标准工具目录（Codex、Claude Code、CodeBuddy Code、Cursor、Heron、Antigravity (AGY)、`AGENTS`），也可在设置中自定义其他本地目录。不跟随符号链接，不自动拉取 Git，不运行技能内容。

```powershell
# 在 Nest 根目录，默认使用与 Nest 同级的 Ksf/Heron 子模块
dotnet run --project SkillsManager/SkillsManager.csproj
dotnet publish SkillsManager/SkillsManager.csproj -c Release -r win-x64 --self-contained true
dotnet run --project SkillsManager/Tests/SkillsManager.Smoke.csproj
```

若需要使用其他 Heron 源码目录，可传 `-p:HeronSourceRoot=<Heron 仓根>`，打包插件时可向 `Build-Plugin.ps1` 传 `-HeronRoot`。发布产物位于 `Binaries/SkillsManager/`。 可在启动进程前将 `HERON_SKILLS_MANAGER_DATA_DIR` 设为绝对路径，隔离工作台配置、默认技能源和备份。工具目录仍按配置解析；验收时应把要写入的工具目录也指向测试路径。界面语言可在「工作区设置」中选择跟随系统、简体中文或 English，更改后需重启应用。
