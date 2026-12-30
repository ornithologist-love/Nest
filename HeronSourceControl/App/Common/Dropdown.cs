using Avalonia.Interactivity;

namespace GitDeck.Desktop;

internal sealed partial class MainWindow
{
    // No popup window or input-blocking backdrop. An outside press also reaches the next control.
    readonly Canvas dropdownLayer = new();
    Control? dropdownAnchor;
    Border? dropdown;

    Control WithDropdowns(Control content)
    {
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (dropdown == null || e.Source is not Visual v) return;
            if (v.GetSelfAndVisualAncestors().Any(x => x == dropdown || x == dropdownAnchor)) return;
            HideDropdown();
        }, RoutingStrategies.Tunnel, true);
        Deactivated += (_, _) => HideDropdown();
        SizeChanged += (_, _) => PositionDropdown();
        return new Grid { Children = { content, dropdownLayer } };
    }

    public void ShowDropdown(Control anchor, Control content, Control focus, double width)
    {
        bool toggle = anchor == dropdownAnchor;
        HideDropdown();
        if (toggle || TopLevel.GetTopLevel(anchor) != this) return;
        dropdownAnchor = anchor;
        var surface = dropdown = new Border
        {
            Background = Base, BorderBrush = Tone("BorderDefaultBrush"), BorderThickness = new(1),
            BoxShadow = BoxShadows.Parse("0 6 20 0 #48000000"),
            Child = content, Width = width, Padding = new(5), ClipToBounds = true,
        };
        anchor.DetachedFromVisualTree += AnchorDetached;
        surface.SizeChanged += (_, _) => PositionDropdown();
        dropdownLayer.Children.Add(surface);
        PositionDropdown();
        Dispatcher.UIThread.Post(() =>
        {
            if (dropdown != surface) return;
            focus.Focus();
            if (focus is TextBox input) input.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    void AnchorDetached(object? sender, VisualTreeAttachmentEventArgs e) => HideDropdown();

    void PositionDropdown()
    {
        if (dropdown is not { } surface || dropdownAnchor is not { } anchor ||
            anchor.TranslatePoint(default, dropdownLayer) is not { } at) return;
        const double gap = 5;
        double below = at.Y + anchor.Bounds.Height + gap;
        double remaining = ClientSize.Height - below - gap;
        double x = Math.Clamp(at.X, gap, Math.Max(gap, ClientSize.Width - surface.Width - gap));
        bool above = remaining < 355 && at.Y - gap > remaining;
        surface.MaxHeight = Math.Max(100, above ? at.Y - 2 * gap : remaining);
        Canvas.SetLeft(surface, Math.Round(x));
        Canvas.SetTop(surface, Math.Round(above ? Math.Max(gap, at.Y - gap - surface.Bounds.Height) : below));
    }

    public void HideDropdown(bool restoreFocus = false)
    {
        if (dropdownAnchor is not { } anchor) return;
        anchor.DetachedFromVisualTree -= AnchorDetached;
        dropdownLayer.Children.Clear();
        dropdown = null;
        dropdownAnchor = null;
        if (restoreFocus) anchor.Focus();
    }
}

internal sealed record Choice(string Text, Action Apply, string Detail = "", bool Current = false,
    IconId? Icon = null, Action? Expand = null, string? FilePath = null);

internal sealed class ChoicePanel : Decorator
{
    public TextBox Search { get; }
    readonly ListBox list;
    readonly TextBlock empty = Label("", Dim, 12);
    readonly MainWindow window;
    const int RowHeight = 29;
    public Action<string>? Changed { get; set; }

    public ChoicePanel(MainWindow window, string hint, string? value = null)
    {
        this.window = window;
        Search = Input(hint, value);
        var clear = Tool(IconId.Close, Tr("dropdown.clearText"), () =>
        {
            Search.Clear();
            Search.Focus();
        }, 13);
        clear.IsVisible = Search.Text?.Length > 0;
        var top = Columns("*,Auto", Search, clear);
        var filter = Pad(top, 3, 3);
        filter.Margin = new(0, 0, 0, 3);
        list = List<Choice>(ChoiceRow);
        list.Focusable = false;
        list.MaxHeight = RowHeight * 8;
        empty.HorizontalAlignment = H.Center;
        empty.Height = RowHeight;
        Child = Rows("Auto,Auto,Auto", filter, list, empty);
        Search.TextChanged += (_, _) =>
        {
            clear.IsVisible = Search.Text?.Length > 0;
            Changed?.Invoke(Search.Text?.Trim() ?? "");
        };
        Search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Down or Key.Up && list.ItemCount > 0)
            {
                int i = list.SelectedIndex;
                list.SelectedIndex = i < 0 ? e.Key == Key.Down ? 0 : list.ItemCount - 1 :
                    Math.Clamp(i + (e.Key == Key.Down ? 1 : -1), 0, list.ItemCount - 1);
                list.ScrollIntoView(list.SelectedIndex);
            }
            else if (e.Key == Key.Right && list.SelectedItem is Choice { Expand: { } expand } &&
                Search.CaretIndex == Search.Text?.Length) expand();
            else if (e.Key == Key.Enter)
            {
                if (list.SelectedItem is Choice choice) Choose(choice);
            }
            else return;
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    void Choose(Choice choice)
    {
        window.HideDropdown(true);
        choice.Apply();
    }

    Control ChoiceRow(Choice choice)
    {
        var mark = choice.Current ? Icons.Create(IconId.Check, 14, Jade)
            : choice.Icon == IconId.File ? FileIcon.For(choice.FilePath ?? choice.Text)
            : choice.Icon is { } icon ? Icons.Create(icon, 14, Dim) : null;
        var detail = Label(choice.Detail, Dim, 11);
        detail.MaxWidth = 145;
        var face = Columns("21,*,Auto", mark ?? (Control)new Border(),
            Label(choice.Text, choice.Current ? Jade : Ink, 12, choice.Current), detail);
        var button = Flat("", () => Choose(choice));
        button.Content = face;
        button.Height = RowHeight;
        button.HorizontalContentAlignment = H.Stretch;
        button.HorizontalAlignment = H.Stretch;
        button.Focusable = false;
        button.Padding = new(5, 0);
        Tip(button, choice.Text + (choice.Detail == "" ? "" : "    " + choice.Detail));
        if (choice.Expand == null) return button;
        return Columns("*,28", button, Tool(IconId.ChevronRight, Tr("dropdown.browseFolder"), choice.Expand, 13));
    }

    public void Show(IEnumerable<Choice> options, string? message = null)
    {
        var rows = options.ToArray();
        list.ItemsSource = rows;
        list.Height = Math.Min(8, rows.Length) * RowHeight;
        list.IsVisible = rows.Length > 0;
        empty.IsVisible = rows.Length == 0;
        empty.Text = message ?? Tr("dropdown.noResults");
        int index = Array.FindIndex(rows, c => c.Current);
        if (index < 0 && rows.Length > 0) index = 0;
        list.SelectedIndex = index;
        if (rows.Length > 0) list.ScrollIntoView(Math.Max(0, index));
    }
}
