using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using Heron.ClientControls.Buttons;

namespace Heron.Plugins.SessionArchive;

internal sealed class ArchiveAuditView : UserControl
{
    private readonly ComboBox _metric = new() { ItemsSource = new[] { "归档版本", "现存记忆" }, SelectedIndex = 0 };
    private readonly ComboBox _range = new() { ItemsSource = new[] { "近 7 天", "近 30 天", "近 90 天" }, SelectedIndex = 1 };
    private readonly TextBlock _status = new() { Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { Classes = { "textSectionTitle" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _definition = new() { Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _charts = new() { Spacing = 10 };
    private CancellationTokenSource? _load;

    public ArchiveAuditView(ArchiveLibrary library)
    {
        var reload = new IconButton { Text = "刷新统计", CornerRadius = new(0), Classes = { "flat" } };
        AutomationProperties.SetName(_metric, "审计指标");
        AutomationProperties.SetName(_range, "审计时间范围");
        _metric.CornerRadius = _range.CornerRadius = new(0);
        var toolbar = new WrapPanel { Children = { _metric, _range, reload } };
        foreach (var item in toolbar.Children) item.Margin = new(0, 0, 8, 3);
        var body = new StackPanel { Spacing = 6, Margin = new(16, 10), Children =
        {
            new TextBlock { Text = "归档与记忆审计", Classes = { "textPageTitle" } }, toolbar,
            _summary, _definition, _status, _charts
        } };
        Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        _metric.SelectionChanged += (_, _) => Load();
        _range.SelectionChanged += (_, _) => Load();
        reload.Click += (_, _) => Load();
        AttachedToVisualTree += (_, _) => Load();
        DetachedFromVisualTree += (_, _) => { _load?.Cancel(); _load = null; };

        async void Load()
        {
            _load?.Cancel();
            using var run = _load = new CancellationTokenSource();
            var metric = _metric.SelectedIndex == 1 ? AuditMetric.Memory : AuditMetric.Archive;
            int days = _range.SelectedIndex switch { 0 => 7, 2 => 90, _ => 30 };
            _charts.Children.Clear();
            _summary.Text = "";
            _definition.Text = metric == AuditMetric.Archive
                ? "按归档写入日统计 JSON / Markdown 成对保存的版本。同一个会话的不同版本分别计数，不含尚未归档的会话。"
                : "按创建日统计现存的经验与有效事实。已删除、失效或被合并的旧卡片不在此统计内，不代表历史产量。";
            _status.Text = "正在读取本地统计…";
            try
            {
                var data = await Task.Run(() => library.Audit(metric, days, DateTimeOffset.Now, TimeZoneInfo.Local, run.Token), run.Token);
                if (run.IsCancellationRequested) return;
                int total = data.Days.Sum(d => d.Total);
                _summary.Text = $"合计 {total:N0}   ·   有记录 {data.Days.Count(d => d.Total > 0)} / {days} 天   ·   单日峰值 {data.Days.Max(d => d.Total):N0}";
                _status.Text = (!data.HasSource ? "尚未找到数据源。" : total == 0 ? "这段时间没有记录。" : "")
                    + (data.Skipped > 0 ? $" 跳过 {data.Skipped:N0} 条无法读取或时间无效的记录。" : "")
                    + " 按本机日期分组，今天尚未结束。";
                AddChart("每日总量", AuditChartKind.Bars, []);
                AddChart(metric == AuditMetric.Archive ? "每日来源构成" : "每日类型构成", AuditChartKind.Stacked,
                    data.Series.Select(s => s.Label).ToArray());
                AddChart("时间趋势", AuditChartKind.Trend, ["每日总量", "7 日移动平均"]);

                void AddChart(string name, AuditChartKind kind, string[] legends)
                {
                    var title = new TextBlock { Text = name, Classes = { "textSectionTitle" } };
                    var legend = new WrapPanel();
                    for (int i = 0; i < legends.Length; i++)
                    {
                        var swatch = new Border { Width = 8, Height = 8, Background = AuditChart.BrushAt(i), VerticalAlignment = VerticalAlignment.Center };
                        legend.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new(0,0,14,0), Children =
                            { swatch, new TextBlock { Text = legends[i], Classes = { "textMeta" } } } });
                    }
                    var chart = new AuditChart(data, kind) { Height = 150 };
                    AutomationProperties.SetName(chart, name + "，方向键查看每日数值");
                    var detail = new TextBlock { Classes = { "textMeta" }, TextWrapping = TextWrapping.Wrap };
                    chart.DayChanged += i => detail.Text = chart.Describe(i);
                    detail.Text = chart.Describe(days - 1);
                    var panel = new Border { BorderThickness = new(0, 1, 0, 0), Padding = new(0, 6, 0, 1),
                        Child = new StackPanel { Spacing = 3, Children = { title, legend, chart, detail } } };
                    panel.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("BorderDefaultBrush"));
                    _charts.Children.Add(panel);
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                if (!run.IsCancellationRequested) _status.Text = "无法读取统计数据，请检查归档目录或记忆库后刷新。";
            }
            finally { if (ReferenceEquals(_load, run)) _load = null; }
        }
    }
}

internal enum AuditChartKind { Bars, Stacked, Trend }

internal sealed class AuditChart(AuditSnapshot data, AuditChartKind kind) : Control
{
    private const double Left = 40, Right = 10, Top = 10, Bottom = 24;
    private int _selected = data.Days.Length - 1;
    private static readonly IBrush[] Palette = [Solid("#238867"), Solid("#B37330"), Solid("#497CC5"), Solid("#9B5DA8")];
    private static IBrush Solid(string hex) => new SolidColorBrush(Color.Parse(hex));
    public static IBrush BrushAt(int i) => Palette[i];
    public event Action<int>? DayChanged;
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Focusable = true;
    }
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property.Name == nameof(ActualThemeVariant)) InvalidateVisual();
    }
    public string Describe(int i)
    {
        var day = data.Days[i];
        var value = $"{day.Date:yyyy-MM-dd}   总量 {day.Total:N0}";
        if (kind == AuditChartKind.Trend) return $"{value}   ·   7 日均值 {day.Mean:N1}";
        return kind != AuditChartKind.Stacked ? value : value + "   ·   "
            + string.Join("  /  ", data.Series.Select((s, n) => $"{s.Label} {day.Counts[n]:N0}"));
    }
    private void Select(int i)
    {
        if (i == _selected) return;
        _selected = i;
        DayChanged?.Invoke(i);
        InvalidateVisual();
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        double width = Bounds.Width - Left - Right;
        if (width > 0) Select(Math.Clamp((int)((e.GetPosition(this).X - Left) * data.Days.Length / width), 0, data.Days.Length - 1));
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e) { base.OnPointerPressed(e); Focus(); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is not (Key.Left or Key.Right or Key.Home or Key.End)) return;
        Select(e.Key switch { Key.Home => 0, Key.End => data.Days.Length - 1, Key.Left => Math.Max(0, _selected - 1), _ => Math.Min(data.Days.Length - 1, _selected + 1) });
        e.Handled = true;
    }
    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        double width = Bounds.Width - Left - Right, height = Bounds.Height - Top - Bottom;
        if (width <= 0 || height <= 0) return;
        ctx.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        var text = dark ? Solid("#BCC4C2") : Solid("#4D5955");
        var grid = new Pen(dark ? Solid("#364440") : Solid("#D0D8D3"));
        var guide = new Pen(dark ? Solid("#78958B") : Solid("#829B8E"), 1);
        var step = Math.Max(1, Math.Ceiling(data.Days.Max(d => Math.Max(d.Total, kind == AuditChartKind.Trend ? d.Mean : 0)) / 4d));
        double slot = width / data.Days.Length;
        double X(int i) => Left + (i + .5) * slot;
        double Y(double v) => Top + height - v / (step * 4) * height;
        void Label(string value, double x, double y, double align)
        {
            var label = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, text);
            ctx.DrawText(label, new(Math.Clamp(x - align * label.Width, 0, Math.Max(0, Bounds.Width - label.Width)), y));
        }
        for (int tick = 0; tick <= 4; tick++)
        {
            double y = Y(tick * step);
            ctx.DrawLine(grid, new(Left, y), new(Left + width, y));
            Label((tick * step).ToString("0"), Left - 6, y - 7, 1);
        }
        for (int i = 0, previous = -1; i < data.Days.Length; i++)
        {
            bool label = i == 0 || i == data.Days.Length - 1 || (i - previous) * slot >= 62 && (data.Days.Length - 1 - i) * slot >= 62;
            if (label) { Label(data.Days[i].Date.ToString("MM-dd"), X(i), Y(0) + 6, .5); previous = i; }
            if (kind == AuditChartKind.Trend) continue;
            double barWidth = Math.Clamp(slot * .72, 1, 38);
            int baseline = 0;
            var counts = kind == AuditChartKind.Bars ? new[] { data.Days[i].Total } : data.Days[i].Counts;
            for (int n = 0; n < counts.Length; n++)
            {
                if (counts[n] == 0) continue;
                ctx.DrawRectangle(BrushAt(n), null, new Rect(X(i) - barWidth / 2, Y(baseline + counts[n]), barWidth, Y(baseline) - Y(baseline + counts[n])));
                baseline += counts[n];
            }
        }
        ctx.DrawLine(guide, new(X(_selected), Y(0)), new(X(_selected), Top));
        if (kind != AuditChartKind.Trend) return;
        for (int n = 0; n < 2; n++)
        {
            var pen = new Pen(BrushAt(n), 2);
            Point At(int i) => new(X(i), Y(n == 0 ? data.Days[i].Total : data.Days[i].Mean));
            for (int i = 1; i < data.Days.Length; i++) ctx.DrawLine(pen, At(i - 1), At(i));
            ctx.DrawEllipse(BrushAt(n), null, At(_selected), 3, 3);
        }
    }
}
