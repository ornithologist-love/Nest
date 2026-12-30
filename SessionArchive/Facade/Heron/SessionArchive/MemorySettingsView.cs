using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Buttons;
using Heron.ClientControls.Localization;

namespace Heron.Plugins.SessionArchive;

internal sealed class MemorySettingsView : UserControl
{
    private readonly TextBox _url = Input("https://embedding.example/v1"), _embedding = Input(), _dims = Input(),
        _keyFile = Input("embedder.key"), _provider = Input(), _llm = Input(), _effort = Input(Tr("settings.effort.placeholder")), _backfill = Input();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Classes = { "textSecondary" } };
    private readonly IconButton _save = new() { Text = Tr("settings.save"), CornerRadius = new CornerRadius(0), Classes = { "primary" } };
    private readonly CheckBox _routing = new() { Content = Tr("settings.routing") };
    private readonly CheckBox _edits = new() { Content = Tr("settings.edits") };
    private MemorySettings? _original;

    public MemorySettingsView(MemorySettingsFile file)
    {
        var memoryDirectory = Path.GetDirectoryName(file.FilePath)!;
        var language = new ComboBox
        {
            ItemsSource = new[] { Tr("language.system"), Tr("language.zhHans"), Tr("language.en") },
            SelectedIndex = UiLanguage.Read(memoryDirectory) switch
            {
                TextCatalog.ChineseSimplified => 1,
                TextCatalog.English => 2,
                _ => 0
            },
            MinHeight = 28, MinWidth = 160, CornerRadius = new CornerRadius(0)
        };
        AutomationProperties.SetName(language, Tr("language.label"));
        var languageHint = Hint(Tr("language.restart"));
        languageHint.IsVisible = false;
        language.SelectionChanged += (_, _) =>
        {
            var value = language.SelectedIndex switch
            {
                1 => TextCatalog.ChineseSimplified,
                2 => TextCatalog.English,
                _ => TextCatalog.SystemLanguage
            };
            if (value == UiLanguage.Read(memoryDirectory)) { languageHint.IsVisible = false; return; }
            UiLanguage.Write(memoryDirectory, value);
            languageHint.IsVisible = true;
        };
        var fields = new StackPanel { Spacing = 6, MaxWidth = 840, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(16, 12, 16, 12), Children =
            {
                new TextBlock { Text = Tr("settings.title"), Classes = { "textPageTitle" } },
                Hint(Tr("settings.hint.scope")),
                PathLine(Tr("settings.path.config"), file.FilePath), PathLine(Tr("settings.path.vector"), file.VectorDirectory),
                Row(Tr("language.label"), language), languageHint,
                Heading(Tr("settings.heading.embedding")), Row(Tr("settings.field.url"), _url), Row(Tr("settings.field.model"), _embedding), Row(Tr("settings.field.dims"), _dims),
                Row(Tr("settings.field.keyFile"), _keyFile), Hint(Tr("settings.hint.keyFile")),
                Heading(Tr("settings.heading.llm")), Row(Tr("settings.field.provider"), _provider), Row(Tr("settings.field.llm"), _llm), Row(Tr("settings.field.effort"), _effort),
                Hint(Tr("settings.hint.llm")),
                Heading(Tr("settings.heading.native")), _routing,
                Hint(Tr("settings.hint.routing")), _edits,
                Hint(Tr("settings.hint.edits")),
                Heading(Tr("settings.heading.backfill")), Row(Tr("settings.field.backfill"), _backfill), Hint(Tr("settings.hint.backfill")),
            } };
        var reload = new IconButton { Text = Tr("settings.reload"), CornerRadius = new CornerRadius(0), Classes = { "flat" } };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _save, reload } };
        var bottom = new StackPanel { Spacing = 5, Margin = new Thickness(16, 7), Children = { footer, _status } };
        var layout = new DockPanel();
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        layout.Children.Add(new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = layout;
        reload.Click += (_, _) => Read();
        _save.Click += (_, _) => Save();
        Read();

        void Read()
        {
            _original = null;
            _save.IsEnabled = false;
            try
            {
                var (settings, importing) = file.Load();
                (_url.Text, _embedding.Text, _dims.Text, _keyFile.Text) = (settings.EmbedderUrl, settings.EmbedderModel,
                    settings.EmbeddingDims.ToString(CultureInfo.InvariantCulture), settings.EmbedderKeyFile);
                (_provider.Text, _llm.Text, _effort.Text, _backfill.Text) = (settings.LlmProvider, settings.LlmModel,
                    settings.ReasoningEffort, settings.BackfillDays.ToString(CultureInfo.InvariantCulture));
                _routing.IsChecked = settings.NativeSceneRouting;
                _edits.IsChecked = settings.CaptureEditHistory;
                _embedding.IsReadOnly = _dims.IsReadOnly = file.HasVectorIndex;
                var message = importing ? Tr("settings.imported") : "";
                _status.Text = (message + (file.HasVectorIndex ? " " + Tr("settings.vectorLocked") : "")).Trim();
                _original = settings;
                _save.IsEnabled = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                _status.Text = Tr("settings.read.failed");
            }
        }

        void Save()
        {
            if (_original is not { } original) return;
            if (!int.TryParse(_dims.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dims)
                || !double.TryParse(_backfill.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var days))
            {
                _status.Text = Tr("settings.invalid.numbers");
                return;
            }
            var settings = new MemorySettings(Value(_url), Value(_embedding), dims, Value(_keyFile),
                Value(_provider), Value(_llm), Value(_effort), days, _routing.IsChecked == true, _edits.IsChecked == true);
            try
            {
                file.Save(settings, original);
                Read();
                _status.Text = Tr("settings.saved");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                _status.Text = error.Message;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                _status.Text = Tr("settings.save.failed");
            }
        }
    }

    private static string Value(TextBox field) => field.Text?.Trim() ?? "";
    private static TextBox Input(string? placeholder = null) => new()
        { PlaceholderText = placeholder, MinHeight = 28, MinWidth = 0, CornerRadius = new CornerRadius(0) };
    private static TextBlock Heading(string label) => new()
        { Text = label, Margin = new Thickness(0, 6, 0, 0), Classes = { "textSectionTitle" } };
    private static TextBlock Hint(string text) => new()
        { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "textSecondary" } };
    private static Control Row(string label, Control input)
    {
        AutomationProperties.SetName(input, label);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*") };
        var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Classes = { "textFieldLabel" } };
        Grid.SetColumn(input, 1);
        grid.Children.Add(title);
        grid.Children.Add(input);
        return grid;
    }
    private static Control PathLine(string label, string path) => new SelectableTextBlock
        { Text = Tr("settings.path.line", label, path), TextWrapping = TextWrapping.Wrap, Classes = { "textMeta" } };
}
