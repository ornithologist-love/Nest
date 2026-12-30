namespace GitDeck.Desktop;

internal sealed class AIOptions
{
    public Control View { get; }
    readonly ComboBox provider, language, effort, backend, cli;
    readonly CheckBox tools, write, before;
    readonly TextBox endpoint, model, key, tokens, patterns, cliPath, template;
    readonly TextBlock feedback = Wrap("", Jade);
    readonly Button clear;
    bool deleteKey;
    AISettings.Provider Selected => (AISettings.Provider)provider.SelectedItem!;
    static readonly string[] CLINames = ["claude", "codex", "grok", "pi", "gemini", "copilot", "omp", "agy", "hermes", "agent", "kiro-cli", "qwen"];
    public AIOptions()
    {
        provider = Combo(Enum.GetValues<AISettings.Provider>(), (int)AISettings.CurrentProvider, p => p.Title());
        backend = Combo(new[] { Tr("ai.settings.reviewBackend.http"), Tr("ai.settings.reviewBackend.cli") }, AISettings.ReviewUsesCLI ? 1 : 0);
        language = Combo(Enum.GetValues<AISettings.Language>(), (int)AISettings.ReviewLanguage, l => l.Title());
        effort = Combo(AISettings.Efforts, Array.IndexOf(AISettings.Efforts, AISettings.Effort));
        cli = Combo(CLINames, Math.Max(0, Array.IndexOf(CLINames, AISettings.CLIId)));
        cliPath = Input(Tr("ai.settings.cli.path.placeholder"), AISettings.CLIExecutable);
        write = Check(Tr("ai.settings.writePermission"), AISettings.CLIWritePermission);
        before = Check(Tr("commit.option.aiReview"), AISettings.ReviewBeforeCommit);
        var detect = Btn(Tr("ai.settings.cli.refresh"), Detect);
        var cliPanel = Stack(9, Forms.Field(Tr("ai.settings.cli"), Columns("*,Auto", cli, detect)),
            Forms.Field(Tr("ai.settings.cli.path"), Forms.PathField(cliPath, false)), write, Wrap(Tr("ai.settings.writePermission.hint"), Dim));
        cli.SelectionChanged += (_, _) => cliPath.Clear();
        cliPanel.IsVisible = backend.SelectedIndex == 1;
        backend.SelectionChanged += (_, _) => cliPanel.IsVisible = backend.SelectedIndex == 1;
        endpoint = Input();
        model = Input(Tr("ai.settings.model.placeholder"));
        tokens = Input();
        key = Input();
        key.PasswordChar = '●';
        clear = Btn(Tr("ai.settings.deleteKey"), () =>
        {
            deleteKey = true;
            key.Clear();
            key.PlaceholderText = Tr("ai.settings.key.placeholder");
            clear!.IsEnabled = false;
        });
        tools = Check(Tr("ai.settings.tools"), AISettings.SupportsTools);
        var effortField = Forms.Field(Tr("ai.settings.effort"), effort);
        void Load()
        {
            if (provider.SelectedItem == null) return;
            var p = Selected;
            endpoint.Text = AISettings.BaseUrl(p);
            model.Text = AISettings.Model(p);
            tokens.Text = AISettings.MaxTokens(p).ToString();
            key.Clear();
            deleteKey = false;
            bool saved = AISettings.APIKey(p) != null;
            key.PlaceholderText = Tr(saved ? "ai.settings.key.saved" : "ai.settings.key.placeholder");
            clear.IsEnabled = saved;
            effortField.IsVisible = p == AISettings.Provider.Anthropic;
            tools.IsVisible = p != AISettings.Provider.Anthropic;
            feedback.Text = "";
        }
        provider.SelectionChanged += (_, _) => Load();
        Load();
        patterns = Input(null, string.Join("\n", AISettings.SensitivePatterns), true);
        patterns.Height = 110;
        template = Input(null, Settings.GetString("ai.commitTemplate") ?? CoreApi.DefaultCommitMessagePrompt(), true);
        template.Height = 140;
        var query = Btn(Tr("ai.settings.queryModels"), Models);
        var test = Btn(Tr("ai.settings.test"), Test);
        View = Stack(10,
            Forms.Field(Tr("ai.settings.reviewBackend"), backend), cliPanel,
            Forms.Field(Tr("ai.settings.provider"), provider), Forms.Field(Tr("ai.settings.baseURL"), endpoint),
            Forms.Field(Tr("ai.settings.key"), Columns("*,Auto", key, clear)),
            Wrap(OperatingSystem.IsWindows() ? T("密钥保存在 Windows 凭据管理器。", "Keys use Windows Credential Manager.") :
                T("本次运行有效。", "Keys are held for this session."), Dim),
            Forms.Field(Tr("ai.settings.model"), Columns("*,Auto", model, query)),
            Forms.Field(Tr("ai.settings.maxTokens"), tokens), effortField, tools, test, feedback,
            Forms.Field(Tr("ai.settings.language"), language), before,
            Forms.Field(Tr("ai.settings.commitPrompt"), template), Wrap(Tr("ai.settings.commitPrompt.hint"), Dim),
            Btn(T("恢复默认提示词", "Reset prompt"), () => template.Text = CoreApi.DefaultCommitMessagePrompt()),
            Forms.Field(Tr("ai.settings.patterns"), patterns), Wrap(Tr("ai.settings.patterns.hint"), Dim),
            Btn(Tr("ai.settings.patterns.reset"), () => patterns.Text = string.Join("\n", CoreApi.DefaultSensitivePatterns())),
            Wrap(Tr("ai.settings.privacy.hint"), Dim));
    }

    async Task Detect()
    {
        feedback.Text = Tr("ai.settings.cli.detecting");
        var installed = await Task.Run(CoreApi.DetectAiClis);
        feedback.Text = installed.Length == 0 ? Tr("ai.settings.cli.none") : Tr("ai.settings.cli.found", installed.Length);
        if (installed.Length == 0 || TopLevel.GetTopLevel(View) is not Window win) return;
        if (await Forms.Pick(win, Tr("ai.settings.cli"), installed, c => c.DisplayName + "   " + c.Version + "   " + c.Path) is { } chosen)
        {
            cli.SelectedItem = chosen.Id;
            cliPath.Text = chosen.Path;
        }
    }
    string Token()
    {
        if (Empty(key.Text) is string entered) return entered;
        if (deleteKey || Empty(endpoint.Text) != AISettings.BaseUrl(Selected)) return "";
        return AISettings.APIKey(Selected) ?? "";
    }
    AiProviderConfig Config()
    {
        if (Validate() is string problem) throw new InvalidOperationException(problem);
        return new(Selected.Kind(), endpoint.Text!.Trim(), model.Text?.Trim() ?? "", uint.Parse(tokens.Text!),
            tools.IsChecked == true || Selected == AISettings.Provider.Anthropic, effort.IsVisible && Selected == AISettings.Provider.Anthropic ? effort.SelectedItem as string : null);
    }
    async Task Models()
    {
        var config = Config();
        string auth = Token();
        feedback.Text = Tr("ai.settings.queryModels.running");
        var models = await Task.Run(() => CoreApi.ListAiModels(config.Kind, config.BaseUrl, auth));
        feedback.Text = models.Length == 0 ? Tr("ai.settings.queryModels.empty") : Tr("ai.settings.queryModels.ok", models.Length);
        if (models.Length == 0 || TopLevel.GetTopLevel(View) is not Window win) return;
        if (await Forms.Pick(win, Tr("ai.settings.model"), models, m => m.Id + "   " + m.DisplayName) is not { } choice) return;
        model.Text = choice.Id;
        if (choice.MaxOutputTokens is uint suggested && CoreApi.ShouldAutofillAiMaxTokens(config.Kind, config.MaxTokens, suggested) > 0)
            tokens.Text = CoreApi.ShouldAutofillAiMaxTokens(config.Kind, config.MaxTokens, suggested).ToString();
    }
    async Task Test()
    {
        var config = Config();
        var auth = Token();
        feedback.Text = Tr("ai.settings.test.running");
        string response = await Task.Run(() => CoreApi.TestAiConnection(config, auth));
        feedback.Text = Tr("ai.settings.test.ok", response) + "   " + response;
    }
    public string? Validate()
    {
        if (!int.TryParse(tokens.Text, out var n) || n < 1) return Tr("ai.settings.maxTokens");
        if (!Uri.TryCreate(endpoint.Text?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            return Tr("ai.settings.baseURL");
        if (Empty(endpoint.Text) != AISettings.BaseUrl(Selected) && Empty(key.Text) == null && !deleteKey && AISettings.APIKey(Selected) != null)
            return T("地址已改变，请重新输入或删除关联密钥。", "URL changed. Re-enter or remove the saved key.");
        return null;
    }
    public void Save()
    {
        var p = Selected;
        if ((deleteKey || Empty(key.Text) != null) && !AISettings.SetAPIKey(p, Empty(key.Text)))
            throw new IOException(Tr("ai.settings.key.saveFailed"));
        AISettings.CurrentProvider = p;
        AISettings.SetBaseUrl(p, endpoint.Text!.Trim());
        AISettings.SetModel(p, model.Text ?? "");
        AISettings.SetMaxTokens(p, int.Parse(tokens.Text!));
        AISettings.Effort = (string)effort.SelectedItem!;
        AISettings.SupportsTools = tools.IsChecked == true;
        AISettings.ReviewUsesCLI = backend.SelectedIndex == 1;
        AISettings.CLIId = (string)cli.SelectedItem!;
        AISettings.CLIExecutable = cliPath.Text ?? "";
        AISettings.CLIWritePermission = write.IsChecked == true;
        AISettings.ReviewLanguage = (AISettings.Language)language.SelectedItem!;
        AISettings.ReviewBeforeCommit = before.IsChecked == true;
        AISettings.SensitivePatterns = (patterns.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        Settings.Set("ai.commitTemplate", Empty(template.Text));
    }
}
