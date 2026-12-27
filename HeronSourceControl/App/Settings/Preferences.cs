namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    public static bool StagingEnabled => Settings.GetBool("git.staging", true);
    public static string StagingLabel => T("启用 Git 暂存区", "Enable Git staging area");

    public void SetStaging(bool enabled)
    {
        if (enabled == StagingEnabled) return;
        Settings.Set("git.staging", enabled);
        foreach (var page in tabs) page.ApplyStaging(enabled);
        foreach (var root in tabs.SelectMany(p => p.Roots)) ReviewChanged(root);
    }

    public void SetTheme(string value)
    {
        Settings.Set("theme", value);
        ((App)Application.Current!).ApplyTheme();
        RebuildHeader();
    }
    Task Preferences() => OpenSettings(0);
    public Task PreferencesEditor() => OpenSettings(1);
    public Task PreferencesAI() => OpenSettings(3);

    async Task OpenSettings(int initial)
    {
        var themes = new[] { "dark", "light", "system" };
        var language = Combo(new[] { Tr("settings.language.system"), "简体中文", "English" },
            LanguageSetting == ChineseSimplified ? 1 : LanguageSetting == English ? 2 : 0);
        var theme = Combo(new[] { T("墨玉 · 深色", "Dark jade"), T("暖玉 · 浅色", "Light jade"), T("跟随系统", "System") },
            Math.Max(0, Array.IndexOf(themes, Settings.GetString("theme") ?? "dark")));
        var family = Combo(new[] { T("默认 · Google Sans / Noto Sans SC", "Default · Google Sans / Noto Sans SC") }.Concat(FontCatalog.Families),
            Array.IndexOf(FontCatalog.Families, Settings.GetString("ui.font")) + 1);
        var size = Combo(Enumerable.Range(10, 9), (int)Settings.GetDouble("ui.size", 13) - 10);
        var bottom = Check(T("在底部工具窗口显示 Git 日志", "Show the Git log in the bottom tool window"), Settings.GetBool("log.bottom"));
        var watch = Check(T("自动刷新工作区", "Watch for file changes"), Settings.GetBool("watch", true));
        var sync = Check(Tr("workspace.sync"), Settings.GetBool("sync", false));
        var general = Stack(12, Forms.Field(Tr("settings.theme"), theme),
            Forms.Field(Tr("settings.language"), language), Wrap(Tr("settings.language.hint"), Dim),
            Forms.Field(Tr("settings.uiFont"), Columns("*,90", family, size)), bottom, watch, sync);
        var font = Combo(new[] { Tr("settings.editor.systemFont", CodeFonts.DefaultName) }.Concat(FontCatalog.Families),
            Array.IndexOf(FontCatalog.Families, EditorSettings.FontFamily) + 1);
        var fontSize = Combo(Enumerable.Range(8, 33), (int)EditorSettings.FontSize - 8);
        var spacing = Combo(EditorSettings.LineSpacingOptions, Array.IndexOf(EditorSettings.LineSpacingOptions, EditorSettings.LineSpacing));
        var inline = Check(Tr("settings.editor.inlineBlame"), EditorSettings.InlineBlame);
        var mini = Check(Tr("editor.minimap"), Settings.GetBool("minimap", true));
        var overview = Check(Tr("editor.minimap.overview"), Settings.GetBool("overview", true));
        var preview = Label("public string Name { get; set; }\n// HeronSourceControl    0O  1l  { }  =>  中文", Jade);
        void Sample()
        {
            preview.FontSize = (int)(fontSize.SelectedItem ?? 13);
            preview.FontFamily = EditorSettings.ResolveFont(font.SelectedIndex > 0 ? (string?)font.SelectedItem : null);
            preview.LineHeight = preview.FontSize * 1.35 * (double)(spacing.SelectedItem ?? 1.0);
        }
        font.SelectionChanged += (_, _) => Sample();
        fontSize.SelectionChanged += (_, _) => Sample();
        spacing.SelectionChanged += (_, _) => Sample();
        Sample();
        var editor = Stack(14, Forms.Field(Tr("settings.editor.font"), font),
            Columns("*,*", Forms.Field(Tr("settings.editor.size"), fontSize), Forms.Field(Tr("settings.editor.lineSpacing"), spacing)),
            Pad(preview, 14, 16, Base), inline, mini, overview);

        var staging = Check(StagingLabel, StagingEnabled);
        var stagingHint = Wrap(T("使用 + 暂存、− 取消暂存。提交时只包含已暂存的内容。关闭后用复选框选择提交内容。",
            "Use + to stage and − to unstage. Only staged changes are committed. Turn off to select changes with checkboxes."), Dim);
        var gitPath = Input(Tr("settings.git.autoDetect"), GitSettings.ExecutablePath);
        var gitStatus = Wrap("", Jade);
        var test = Btn(Tr("settings.git.test"), async () =>
        {
            var path = Empty(gitPath.Text);
            gitStatus.Text = Tr("settings.git.testing");
            var git = await Task.Run(() => path == null ? CoreApi.GitInfo() : CoreApi.GitInfoAt(path));
            gitStatus.Text = git.Version + "   ·   " + git.Path;
        });
        var detect = Btn(T("查找 Git", "Detect Git"), async () =>
        {
            var found = await Task.Run(CoreApi.GitCandidates);
            if (Active is { } owner && await Forms.Pick(owner, "Git", found, g => g.Path + "    " + g.Version) is { } g)
                gitPath.Text = g.Path;
        });
        var method = Combo(new[] { "Merge", "Rebase" }, GitSettings.UpdateMethod == UpdateMethod.Merge ? 0 : 1);
        var show = Check(Tr("settings.git.showUpdateDialog"), GitSettings.ShowUpdateDialog);
        var git = Stack(14, Stack(4, staging, stagingHint), Forms.Field(Tr("settings.git.path"), Forms.PathField(gitPath, false)), Line(7, detect, test),
            gitStatus, Wrap(Tr("settings.git.path.hint"), Dim), Forms.Field(Tr("settings.git.updateMethod"), method), show);
        var ai = new AIOptions();
        var sections = new[] { Tr("settings.general"), Tr("settings.editor"), Tr("settings.git"), Tr("ai.settings.title") };
        var list = List<string>(s => Pad(Label(s, Ink, 13, true), 10, 9));
        list.ItemsSource = sections;
        Control[] pages = [general, editor, git, ai.View];
        var area = Scroll(pages[initial]);
        area.Margin = new(15, 8);
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex is < 0 or > 3) return;
            area.Content = pages[list.SelectedIndex];
            area.Offset = default;
        };
        list.SelectedIndex = initial;
        string? Validate()
        {
            if (Empty(gitPath.Text) is { } path && !File.Exists(path)) return T("请选择有效的 Git 可执行文件。", "Select a valid Git executable.");
            return ai.Validate();
        }
        if (!await Forms.Show(this, Tr("settings.title"), Columns("165,*", list, area), T("保存", "Save"), 816, 675, Validate)) return;
        if (Empty(gitPath.Text) is { } executable) await Task.Run(() => CoreApi.GitInfoAt(executable));
        ai.Save();
        SetStaging(staging.IsChecked == true);
        GitSettings.ExecutablePath = Empty(gitPath.Text);
        GitSettings.ShowUpdateDialog = show.IsChecked == true;
        GitSettings.UpdateMethod = method.SelectedIndex == 0 ? UpdateMethod.Merge : UpdateMethod.Rebase;
        Settings.Set("watch", watch.IsChecked == true);
        Settings.Set("sync", sync.IsChecked == true);
        Settings.Set("ui.font", family.SelectedIndex > 0 ? (string?)family.SelectedItem : null);
        Settings.Set("ui.size", (int)(size.SelectedItem ?? 13));
        Settings.Set("minimap", mini.IsChecked == true);
        Settings.Set("overview", overview.IsChecked == true);
        UI.ApplyTypography();
        if (current == null && !InPerforce && !InReview) main.Child = Welcome();
        SetTheme(themes[theme.SelectedIndex]);
        EditorSettings.FontFamily = font.SelectedIndex > 0 ? (string?)font.SelectedItem : null;
        EditorSettings.FontSize = (int)(fontSize.SelectedItem ?? 13);
        EditorSettings.LineSpacing = (double)(spacing.SelectedItem ?? 1.0);
        EditorSettings.InlineBlame = inline.IsChecked == true;
        foreach (var page in tabs) page.ApplyOptions(bottom.IsChecked == true);
        Settings.Set("log.bottom", bottom.IsChecked == true);
        var lang = language.SelectedIndex switch { 1 => ChineseSimplified, 2 => English, _ => "system" };
        if (lang != LanguageSetting)
        {
            LanguageSetting = lang;
            if (await Forms.Confirm(this, Tr("settings.language.restart.title"), Tr("settings.language.restart.message"),
                Tr("settings.language.restart.now"))) await Restart();
        }
    }

    async Task Restart()
    {
        if (opening || tabs.Any(t => t.Busy) || Environment.ProcessPath is not { } exe) return;
        foreach (var page in tabs) if (!await page.CanClose()) return;
        if (!await ConfirmReviewEdits()) return;
        if (perforce != null && !await perforce.CanCloseTextAsync(this)) return;
        var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(App).Assembly.Location);
        foreach (var page in tabs) start.ArgumentList.Add(page.Primary.Folder);
        if (InPerforce && tabs.Count == 0) start.ArgumentList.Add("--p4");
        App.RestartRequest = start;
        closing = true;
        Close();
    }
}

internal sealed partial class WorkspaceView
{
    public void ApplyOptions(bool below)
    {
        SetLogLocation(below);
        foreach (var r in Roots)
        {
            r.StopWatching();
            r.Watch(force => _ = Guard(() => Refresh(force), host));
        }
        foreach (var doc in openDocs.Where(d => d.File != null)) _ = Guard(() => LoadBaseline(doc), host);
    }
}
