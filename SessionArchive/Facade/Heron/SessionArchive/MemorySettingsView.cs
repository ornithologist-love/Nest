using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Buttons;

namespace Heron.Plugins.SessionArchive;

internal sealed class MemorySettingsView : UserControl
{
    private readonly TextBox _url = Input("https://embedding.example/v1"), _embedding = Input(), _dims = Input(),
        _keyFile = Input("embedder.key"), _provider = Input(), _llm = Input(), _effort = Input("留空使用模型默认值"), _backfill = Input();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Classes = { "textSecondary" } };
    private readonly IconButton _save = new() { Text = "保存设置", CornerRadius = new CornerRadius(0), Classes = { "primary" } };
    private readonly CheckBox _routing = new() { Content = "由 HY 原生选择 Chat、Working 或 Coding" };
    private readonly CheckBox _edits = new() { Content = "保留有分支证据的已成功编辑差异" };
    private MemorySettings? _original;

    public MemorySettingsView(MemorySettingsFile file)
    {
        var fields = new StackPanel { Spacing = 6, MaxWidth = 840, HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(16, 12, 16, 12), Children =
            {
                new TextBlock { Text = "记忆流水线设置", Classes = { "textPageTitle" } },
                Hint("会话记忆任务只读取此配置。保存不会启动任务。请在记忆任务未运行时修改设置。"),
                PathLine("配置文件", file.FilePath), PathLine("向量库（Chroma）", file.VectorDirectory),
                Heading("Embedding"), Row("接口地址", _url), Row("模型", _embedding), Row("向量维度", _dims),
                Row("密钥文件", _keyFile), Hint("只保存文件路径，不读取或显示密钥；留空使用记忆目录下的 embedder.key。"),
                Heading("抽取 / 整理 LLM"), Row("MAF 渠道 ID", _provider), Row("LLM 模型 ID", _llm), Row("推理强度", _effort),
                Hint("使用康师傅中已配置的 MAF 渠道，不跟随当前聊天模型。"),
                Heading("原生记忆"), _routing,
                Hint("打开后让 HY 对带真实工具轨迹的轮次原生分流；关闭则沿用 Coding 优先，无工具仍由 HY 回退 Chat。"), _edits,
                Hint("编辑证据只保留 MAF 已完成、未截断的局部差异，仅显式查询编辑历史时展示。默认关闭。"),
                Heading("首次处理"), Row("回补天数", _backfill), Hint("只影响第一次运行。0 表示仅处理启用之后的新对话。"),
            } };
        var reload = new IconButton { Text = "重新读取", CornerRadius = new CornerRadius(0), Classes = { "flat" } };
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
                var message = importing ? "已读取旧任务的参数；点击保存后迁移到 settings.json。" : "";
                _status.Text = (message + (file.HasVectorIndex ? " 已有向量库，模型和维度已锁定。" : "")).Trim();
                _original = settings;
                _save.IsEnabled = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                _status.Text = "无法读取设置。请检查配置文件格式和访问权限；原文件未改动。";
            }
        }

        void Save()
        {
            if (_original is not { } original) return;
            if (!int.TryParse(_dims.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dims)
                || !double.TryParse(_backfill.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var days))
            {
                _status.Text = "请检查向量维度和首次回补天数。";
                return;
            }
            var settings = new MemorySettings(Value(_url), Value(_embedding), dims, Value(_keyFile),
                Value(_provider), Value(_llm), Value(_effort), days, _routing.IsChecked == true, _edits.IsChecked == true);
            try
            {
                file.Save(settings, original);
                Read();
                _status.Text = "设置已保存，下次会话记忆任务运行时生效。";
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                _status.Text = error.Message;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                _status.Text = "无法保存设置。请检查配置文件格式和访问权限。";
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
    private static Control Row(string label, TextBox input)
    {
        AutomationProperties.SetName(input, label);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("115,*") };
        var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Classes = { "textFieldLabel" } };
        Grid.SetColumn(input, 1);
        grid.Children.Add(title);
        grid.Children.Add(input);
        return grid;
    }
    private static Control PathLine(string label, string path) => new SelectableTextBlock
        { Text = $"{label}：{path}", TextWrapping = TextWrapping.Wrap, Classes = { "textMeta" } };
}
