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
    private readonly ComboBox _metric = new() { ItemsSource = new[] { Tr("audit.metric.archive"), Tr("audit.metric.memory") }, SelectedIndex = 0 };
    private readonly ComboBox _range = new() { ItemsSource = new[] { Tr("audit.range.7"), Tr("audit.range.30"), Tr("audit.range.90") }, SelectedIndex = 1 };
    private readonly TextBlock _status = new() { Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { Classes = { "textSectionTitle" }, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _definition = new() { Classes = { "textSecondary" }, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _charts = new() { Spacing = 10 };
    private CancellationTokenSource? _load;

    public ArchiveAuditView(ArchiveLibrary library)
    {
        var reload = new IconButton { Text = Tr("audit.reload"), CornerRadius = new(0), Classes = { "flat" } };
        AutomationProperties.SetName(_metric, Tr("audit.metric.name"));
        AutomationProperties.SetName(_range, Tr("audit.range.name"));
        _metric.CornerRadius = _range.CornerRadius = new(0);
        var toolbar = new WrapPanel { Children = { _metric, _range, reload } };
        foreach (var item in toolbar.Children) item.Margin = new(0, 0, 8, 3);
        var body = new StackPanel { Spacing = 6, Margin = new(16, 10), Children =
        {
            new TextBlock { Text = Tr("audit.title"), Classes = { "textPageTitle" } }, toolbar,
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
                ? Tr("audit.definition.archive")
                : Tr("audit.definition.memory");
            _status.Text = Tr("audit.loading");
            try
            {
                var data = await Task.Run(() => library.Audit(metric, days, DateTimeOffset.Now, TimeZoneInfo.Local, run.Token), run.Token);
                if (run.IsCancellationRequested) return;
                int total = data.Days.Sum(d => d.Total);
                _summary.Text = Tr("audit.summary", total, data.Days.Count(d => d.Total > 0), days, data.Days.Max(d => d.Total));
                _status.Text = Tr("audit.status",
                    !data.HasSource ? Tr("audit.noSource") : total == 0 ? Tr("audit.noRecords") : "",
                    data.Skipped > 0 ? Tr("audit.skipped", data.Skipped) : "",
                    Tr("audit.timezone"));
                AddChart(Tr("audit.chart.daily"), AuditChartKind.Bars, []);
                AddChart(metric == AuditMetric.Archive ? Tr("audit.chart.sources") : Tr("audit.chart.types"), AuditChartKind.Stacked,
                    data.Series.Select(DisplaySeries).ToArray());
                AddChart(Tr("audit.chart.trend"), AuditChartKind.Trend, [Tr("audit.chart.daily"), Tr("audit.chart.mean")]);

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
                    AutomationProperties.SetName(chart, Tr("audit.chart.name", name));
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
                if (!run.IsCancellationRequested) _status.Text = Tr("audit.read.failed");
            }
            finally { if (ReferenceEquals(_load, run)) _load = null; }
        }
    }

    internal static string DisplaySeries(AuditSeries series) => series.Key switch
    {
        "experience" => Tr("audit.series.experience"),
        "fact" => Tr("audit.series.fact"),
        _ => series.Label
    };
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
        var value = Tr("audit.describe.total", day.Date.ToDateTime(TimeOnly.MinValue), day.Total);
        if (kind == AuditChartKind.Trend) return Tr("audit.describe.mean", value, day.Mean);
        return kind != AuditChartKind.Stacked ? value : Tr("audit.describe.series", value,
            string.Join("  /  ", data.Series.Select((s, n) => $"{ArchiveAuditView.DisplaySeries(s)} {day.Counts[n].ToString("N0", Catalog.FormatCulture)}")));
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
            var label = new FormattedText(value, Catalog.FormatCulture, FlowDirection.LeftToRight, Typeface.Default, 11, text);
            ctx.DrawText(label, new(Math.Clamp(x - align * label.Width, 0, Math.Max(0, Bounds.Width - label.Width)), y));
        }
        for (int tick = 0; tick <= 4; tick++)
        {
            double y = Y(tick * step);
            ctx.DrawLine(grid, new(Left, y), new(Left + width, y));
            Label((tick * step).ToString("0", Catalog.FormatCulture), Left - 6, y - 7, 1);
        }
        for (int i = 0, previous = -1; i < data.Days.Length; i++)
        {
            bool label = i == 0 || i == data.Days.Length - 1 || (i - previous) * slot >= 62 && (data.Days.Length - 1 - i) * slot >= 62;
            if (label) { Label(data.Days[i].Date.ToString("MM-dd", Catalog.FormatCulture), X(i), Y(0) + 6, .5); previous = i; }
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
