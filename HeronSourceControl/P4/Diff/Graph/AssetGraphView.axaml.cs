using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

public sealed partial class AssetGraphView : UserControl, IDisposable
{
    private GraphPage? page;
    private IReadOnlyList<GraphPage> pages = [];
    private readonly List<(GraphPage Page, GraphCard Card)> hits = [];
    private readonly CancellationTokenSource lifetime = new();
    private int hit = -1;
    private bool updating;
    private bool canReveal;
    private bool Filtering => Changes.IsChecked == true || !string.IsNullOrWhiteSpace(Query.Text);

    internal event Action<OverviewTarget?>? ReturnRequested;
    private bool? showDetails;

    public AssetGraphView()
    {
        InitializeComponent();
        Surface.Selected += Inspect;
        Surface.Activated += card => GoTo(card.Target);
        Surface.ZoomChanged += z => Scale.Content = z.ToString("P0");
        Scope.SelectionChanged += (_, _) =>
        {
            if (!updating && Scope.SelectedItem is GraphPage value) ShowPage(value);
        };
        Changes.IsCheckedChanged += (_, _) => Find(true);
        Query.TextChanged += (_, _) => Find(true);
        SizeChanged += (_, _) => UpdateLayoutMode();
    }

    private void UpdateLayoutMode()
    {
        bool compact = Bounds.Width < 760;
        Hints.IsVisible = Bounds.Width >= 940;
        Legend.IsVisible = Bounds.Width >= 680;
        Query.Width = Math.Clamp(Bounds.Width - 756, 116, 186);
        Query.PlaceholderText = Query.Width < 170 ? Tr("diff.searchNodesPins") : Tr("diff.searchGraph");
        Scope.Width = Bounds.Width < 980 ? 144 : 180;
        Grid.SetColumn(DetailsPane, compact ? 0 : 1);
        DetailsPane.Width = Math.Clamp(Bounds.Width * (compact ? .65 : .28), 230, 310);
        DetailsPane.IsVisible = Surface.IsVisible && (showDetails ?? !compact);
        ToggleDetails.IsChecked = DetailsPane.IsVisible;
    }

    private void OnToggleDetails(object? sender, RoutedEventArgs e)
    {
        showDetails = !DetailsPane.IsVisible;
        UpdateLayoutMode();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }

    internal AssetGraphView(AssetSnapshot? left, AssetSnapshot? right, AssetDiffResult? result, bool single)
        : this()
    {
        canReveal = result != null;
        var versions = new List<(GraphSide Side, string Name)> { (GraphSide.Both, Tr("diff.overlayDiff")) };
        if (left?.IsReadable == true) versions.Add((GraphSide.Left, Tr("diff.leftOnly")));
        if (right?.IsReadable == true) versions.Add((GraphSide.Right, Tr("diff.rightOnly")));
        Side.ItemsSource = versions.Select(choice => choice.Name).ToArray();
        Side.SelectedIndex = 0;
        Changes.IsVisible = Side.IsVisible = !single;
        var token = lifetime.Token;
        Side.SelectionChanged += async (_, _) => await Load();
        _ = Load();

        async Task Load()
        {
            var side = versions[Side.SelectedIndex].Side;
            Side.IsEnabled = false;
            Message.Text = Tr("diff.buildingGraph");
            Surface.IsVisible = DetailsPane.IsVisible = GraphFooter.IsVisible = SearchBar.IsVisible = false;
            Scope.IsVisible = false;
            try
            {
                var snapshot = right?.IsReadable == true ? right : left!;
                var graphs = await Task.Run(() =>
                {
                    var diff = result ?? AssetSnapshotComparer.Analyze(snapshot, snapshot, token: token);
                    return AssetGraphs.Build(result == null ? snapshot : left, result == null ? snapshot : right, diff, side, token);
                }, token);
                if (token.IsCancellationRequested) return;
                if (graphs.Count == 0)
                {
                    ShowMessage(Tr("diff.graphEmpty"));
                    return;
                }
                SetPages(graphs);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                ShowMessage(Tr("diff.graphFailed", error.GetBaseException().Message));
            }
            finally
            {
                Side.IsEnabled = true;
            }
        }
    }

    private void ShowMessage(string message)
    {
        Surface.IsVisible = GraphFooter.IsVisible = SearchBar.IsVisible = Scope.IsVisible = false;
        Message.Text = message;
        page = null;
        pages = [];
        hits.Clear();
        ConfigureModes();
        UpdateLayoutMode();
    }

    private void SetPages(IReadOnlyList<GraphPage> graphs)
    {
        Message.Text = "";
        Surface.IsVisible = GraphFooter.IsVisible = SearchBar.IsVisible = true;
        pages = graphs;
        var previous = pages.FirstOrDefault(p => page != null && p.Mode == page.Mode && p.Id == page.Id);
        var selectedId = Surface.Current?.Id;
        page = null;
        Changes.IsEnabled = ChangeKey.IsVisible = Side.IsVisible && Side.SelectedIndex <= 0;
        if (!Changes.IsEnabled) Changes.IsChecked = false;
        ShowPage(previous ?? pages[0]);
        if (selectedId != null && previous?.Cards.Any(c => c.Id == selectedId) == true)
            Surface.SelectCard(selectedId, false);
        UpdateLayoutMode();
    }

    private void ConfigureModes()
    {
        Configure(Blueprints, GraphMode.Blueprint);
        Configure(Dependencies, GraphMode.Dependencies);
        Configure(Shadows, GraphMode.Shadows);
        void Configure(Button button, GraphMode mode)
        {
            button.IsEnabled = pages.Any(p => p.Mode == mode);
            button.Classes.Set("active", page?.Mode == mode);
        }
    }

    private void OnMode(object? sender, RoutedEventArgs e)
    {
        var mode = sender == Blueprints ? GraphMode.Blueprint : sender == Dependencies ? GraphMode.Dependencies : GraphMode.Shadows;
        if (page?.Mode != mode && pages.FirstOrDefault(p => p.Mode == mode) is { } first) ShowPage(first);
    }

    private void ShowPage(GraphPage value)
    {
        updating = true;
        page = value;
        ConfigureModes();
        Scope.IsVisible = value.Mode != GraphMode.Shadows;
        if (Scope.IsVisible)
        {
            if (Scope.ItemsSource is not GraphPage[] list || !list.Contains(value))
                Scope.ItemsSource = pages.Where(p => p.Mode == value.Mode).ToArray();
            Scope.SelectedItem = page;
        }
        ExecKey.Text = value.Mode == GraphMode.Dependencies ? Tr("diff.legendHard") : Tr("diff.legendExec");
        DataKey.Text = value.Mode == GraphMode.Dependencies ? Tr("diff.legendSoft") : Tr("diff.legendData");
        ReferenceKey.IsVisible = value.Mode == GraphMode.Shadows && value.Wires.Any(w => w.Route.Input == null);
        Surface.ShowPage(value);
        ToolTip.SetTip(Summary, value.Description);
        updating = false;
        Find(false);
        Inspect(null);
    }

    private void Find(bool navigate)
    {
        if (updating || page == null) return;
        string query = Query.Text?.Trim() ?? "";
        hits.Clear();
        hit = -1;
        foreach (var p in pages.Where(p => p.Mode == page.Mode && (Filtering || p == page)))
            foreach (var card in p.Cards)
                if ((Changes.IsChecked != true || AssetGraphs.Changed(card.Kind)) && (card.Matches(query)
                    || p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))) hits.Add((p, card));
        Surface.SetMatches(Filtering ? hits.Where(h => h.Page == page).Select(h => h.Card.Id).ToHashSet() : null);
        Previous.IsEnabled = Next.IsEnabled = hits.Count != 0;
        if (!navigate) return;
        if (Filtering && hits.Count != 0) Step(1);
        else Surface.SelectCard(null, false);
    }

    private void UpdateCounter() => Counter.Text = hit >= 0 ? $"{hit + 1} / {hits.Count}" : Tr("common.itemCount", hits.Count);

    private void Step(int delta)
    {
        if (hits.Count == 0) return;
        int next = hit < 0 ? (delta < 0 ? hits.Count - 1 : 0) : (hit + delta + hits.Count) % hits.Count;
        var (graph, card) = hits[next];
        FocusCard(graph, card.Id);
    }

    private void Inspect(GraphCard? card)
    {
        InspectorScroll.Offset = default;
        Inspector.Children.Clear();
        Locate.IsVisible = canReveal && card?.Target != null;
        BackToList.IsVisible = card != null;
        if (page == null) return;
        Summary.Text = Tr("diff.graphStats", page.Cards.Count, page.Wires.Count);
        hit = hits.FindIndex(h => h.Page == page && h.Card == card);
        UpdateCounter();
        if (card == null)
        {
            InspectorTitle.Text = page.Name;
            InspectorMeta.Text = page.Description;
            if (page.Mode == GraphMode.Shadows) Line(Tr("diff.shadowMatchHint"));
            if (Filtering)
            {
                Heading(Tr("diff.matchedNodes", hits.Count));
                Append(hits, (section, item) => ActionButton(item.Page == page ? item.Card.Title :
                    item.Page.Name + " / " + item.Card.Title, () => FocusCard(item.Page, item.Card.Id), section, item.Card.Kind));
            }
            else
            {
                Heading(page.Changes > 0 ? Tr("diff.nodesChanged", page.Changes) : Tr("diff.nodesCount", page.Cards.Count));
                Append(page.Cards.OrderByDescending(c => AssetGraphs.Changed(c.Kind)), (section, c) =>
                    ActionButton(c.Title, () => Surface.SelectCard(c.Id, true), section, c.Kind));
            }
            return;
        }

        InspectorTitle.Text = card.Title;
        InspectorMeta.Text = KindLabel(card.Kind) + card.Subtitle;
        if (card.Warning != null) Line(card.Warning, "TextWarningBrush");
        if (card.Note is { Length: > 0 }) Line(card.Note);
        if (card.Path != null) ActionButton(Tr("diff.copyAssetPath"), async () =>
        {
            try
            {
                if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
                await clipboard.SetTextAsync(card.Path);
                Summary.Text = Tr("diff.copiedAssetPath");
            }
            catch (Exception ex) { Summary.Text = Tr("diff.copyPathFailed", ex.GetBaseException().Message); }
        });

        var changed = card.Details.Where(d => AssetGraphs.Changed(d.Kind)).ToArray();
        if (changed.Length > 0)
        {
            Heading(Tr("diff.changesCount", changed.Length));
            Append(changed, Detail);
        }
        var connections = page.Wires.Where(w => w.Route.From == card.Id || w.Route.To == card.Id).ToArray();
        if (connections.Length != 0)
        {
            Heading(Tr("diff.directLinks", connections.Length));
            var lookup = page.Cards.ToDictionary(c => c.Id);
            Append(connections, (section, wire) =>
            {
                var r = wire.Route;
                bool output = r.From == card.Id;
                var other = lookup[output ? r.To : r.From];
                string Label(GraphCard node, string? key) =>
                    node.Ports.FirstOrDefault(p => p.Key == key)?.Label ?? key?.Split('.').Last() ?? AssetGraphWires.WireLabel(wire.Type);
                string local = Label(card, output ? r.Output : r.Input);
                string remote = r.Output == null ? other.Title : other.Title + "." + Label(other, output ? r.Input : r.Output);
                string text = output ? $"{local} → {remote}" : $"{remote} → {local}";
                ActionButton(text, () => Surface.SelectCard(other.Id, true), section, wire.Kind);
            });
        }
        var related = pages.Where(p => p != page && p.Cards.Any(c => c.Id == card.Id)).ToArray();
        if (related.Length != 0)
        {
            Heading(Tr("diff.relatedGraphs"));
            foreach (var other in related)
                ActionButton(other.Mode == GraphMode.Blueprint ? Tr("diff.blueprintNamed", other.Name) : other.Name,
                    () => FocusCard(other, card.Id));
        }
        if (card.Ports.Count > 0)
        {
            Heading(Tr("diff.pinsCount", card.Ports.Count));
            Append(card.Ports, (section, p) =>
            {
                string value = p.Value.Length > 0 ? "\n" + p.Value : "";
                Line($"{(p.Output ? Tr("diff.output") : Tr("diff.input"))}   {p.Label}  ·  {p.Type}" + (p.Hidden ? Tr("diff.hiddenPin") : "") + value,
                    p.Hidden ? "TextSecondaryBrush" : "TextDefaultBrush", section);
            });
        }
        var otherFields = card.Details.Where(d => !AssetGraphs.Changed(d.Kind) &&
            d.Name is not ("Object.Class" or "Object.Name" or "Object.Owner") &&
            !d.Name.StartsWith("Pins.", StringComparison.Ordinal)).ToArray();
        if (otherFields.Length == 0) return;
        Heading(Tr("diff.propsAndRefs", otherFields.Length));
        Append(otherFields, Detail);
    }

    private void FocusCard(GraphPage graph, string id)
    {
        if (graph != page) ShowPage(graph);
        Surface.SelectCard(id, true);
    }

    private void Detail(Panel section, GraphDetail item)
    {
        string label = item.Name;
        if (item.Name.StartsWith("Pins.", StringComparison.Ordinal))
        {
            var key = item.Name[..item.Name.LastIndexOf('.')];
            var port = Surface.Current?.Ports.FirstOrDefault(p => p.Key == key);
            string property = item.Name[(key.Length + 1)..] switch
            {
                "Links" => Tr("diff.links"), "Default" or "DefaultText" => Tr("diff.defaultValue"),
                "DefaultObject" => Tr("diff.defaultObject"), "Type" => Tr("diff.type"), var other => other,
            };
            if (port != null) label = $"{port.Label} · {property}";
        }
        if (item.Target != null && canReveal)
            ActionButton(label, () => GoTo(item.Target), section, tooltip: Tr("diff.locateTo", item.Name));
        else Line(label, "TextPrimaryBrush", section);
        if (!AssetGraphs.Changed(item.Kind))
        {
            Line(item.After ?? item.Before ?? "", "TextSecondaryBrush", section);
            return;
        }
        Value(item.Before, Tr("diff.leftShort"), "Danger");
        Value(item.After, Tr("diff.rightShort"), "Success");

        void Value(string? text, string side, string role)
        {
            if (text == null) return;
            var row = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8 };
            var badge = new TextBlock { Text = side, FontSize = 11, FontWeight = FontWeight.SemiBold, Margin = new(0, 1, 0, 0) };
            badge.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(role + "FgBrush"));
            var value = new SelectableTextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            value.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextDefaultBrush"));
            Grid.SetColumn(value, 1);
            row.Children.Add(badge);
            row.Children.Add(value);
            var box = new Border { Child = row, Padding = new(7, 5), Margin = new(4, 0) };
            box.Bind(Border.BackgroundProperty, new DynamicResourceExtension(role + "BgBrush"));
            section.Children.Add(box);
        }
    }

    private void Append<T>(IEnumerable<T> entries, Action<Panel, T> render)
    {
        var items = entries.ToArray();
        int count = 0;
        var section = new StackPanel { Spacing = 2 };
        Inspector.Children.Add(section);
        var more = new Button { Classes = { "graphRow" } };
        more.Click += (_, _) => ShowMore();
        ShowMore();
        void ShowMore()
        {
            section.Children.Remove(more);
            int end = Math.Min(items.Length, count + 24);
            while (count < end) render(section, items[count++]);
            if (count < items.Length)
            {
                more.Content = Tr("diff.showMore", items.Length - count);
                section.Children.Add(more);
            }
        }
    }

    private static string KindLabel(ComparisonKind kind) => kind switch
    {
        ComparisonKind.Added => Tr("diff.addedPrefix"), ComparisonKind.Removed => Tr("diff.removedPrefix"), ComparisonKind.Modified => Tr("diff.modifiedPrefix"),
        ComparisonKind.Unavailable => Tr("diff.incompletePrefix"), _ => "",
    };

    private void Heading(string text)
    {
        if (Inspector.Children.Count != 0)
        {
            var line = new Border { Height = 1, Margin = new Thickness(4, 5, 4, 1) };
            line.Bind(Border.BackgroundProperty, new DynamicResourceExtension("DividerBrush"));
            Inspector.Children.Add(line);
        }
        Inspector.Children.Add(new TextBlock
        {
            Classes = { "textFieldLabel" }, Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(5, 3, 5, 2),
        });
    }

    private void Line(string text, string tone = "TextDefaultBrush", Panel? section = null)
    {
        var line = new SelectableTextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new(6, 2) };
        line.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(tone));
        (section ?? Inspector).Children.Add(line);
    }

    private void ActionButton(string text, Action action, Panel? section = null,
        ComparisonKind kind = ComparisonKind.Unchanged, string? tooltip = null)
    {
        var row = new Grid { ColumnDefinitions = new("Auto,*,Auto"), ColumnSpacing = 4 };
        var (symbol, tone) = kind switch
        {
            ComparisonKind.Added => ("＋", "TextSuccessBrush"),
            ComparisonKind.Removed => ("−", "TextDangerBrush"),
            ComparisonKind.Modified => ("Δ", "TextWarningBrush"),
            ComparisonKind.Unavailable => ("?", "TextWarningBrush"),
            _ => ("", "TextSecondaryBrush"),
        };
        if (symbol.Length != 0)
        {
            var sign = new TextBlock { Text = symbol, Width = 14, FontSize = 12, FontWeight = FontWeight.Bold, TextAlignment = TextAlignment.Center };
            sign.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension(tone));
            row.Children.Add(sign);
        }
        var label = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
        var arrow = new TextBlock { Text = "›", Classes = { "textMeta" }, FontSize = 13 };
        Grid.SetColumn(label, 1);
        Grid.SetColumn(arrow, 2);
        row.Children.Add(label);
        row.Children.Add(arrow);
        var button = new Button { Classes = { "graphRow" }, Content = row };
        ToolTip.SetTip(button, tooltip ?? KindLabel(kind) + text);
        button.Click += (_, _) => action();
        (section ?? Inspector).Children.Add(button);
    }

    private void OnBackToList(object? sender, RoutedEventArgs e) => Surface.SelectCard(null, false);
    private void OnActualSize(object? sender, RoutedEventArgs e) => Surface.ActualSize();

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (!Surface.IsVisible && e.Key != Key.Escape) return false;
        switch (e.Key)
        {
            case Key.Escape when !Scope.IsDropDownOpen && !Side.IsDropDownOpen: ReturnRequested?.Invoke(null); break;
            case Key.D0 when e.KeyModifiers == KeyModifiers.Control: Surface.Fit(); break;
            case Key.F when e.KeyModifiers == KeyModifiers.Control: Query.Focus(); Query.SelectAll(); break;
            case Key.Enter when Query.IsFocused:
            case Key.F3: Step(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1); break;
            case Key.F7 when e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift:
                if (Changes.IsEnabled && Changes.IsVisible && Changes.IsChecked != true) Changes.IsChecked = true;
                else Step(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                break;
            default: return false;
        }
        return true;
    }

    private void GoTo(OverviewTarget? target)
    {
        if (target != null && canReveal) ReturnRequested?.Invoke(target);
    }

    private void OnPrevious(object? sender, RoutedEventArgs e) => Step(-1);
    private void OnNext(object? sender, RoutedEventArgs e) => Step(1);
    private void OnZoomIn(object? sender, RoutedEventArgs e) => Surface.Zoom(1.25);
    private void OnZoomOut(object? sender, RoutedEventArgs e) => Surface.Zoom(.8);
    private void OnFit(object? sender, RoutedEventArgs e) => Surface.Fit();
    private void OnLocate(object? sender, RoutedEventArgs e) => GoTo(Surface.Current?.Target);
    private void OnClose(object? sender, RoutedEventArgs e) => ReturnRequested?.Invoke(null);
}
