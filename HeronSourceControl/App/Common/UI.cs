using Avalonia.Automation;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace GitDeck.Common;

internal static class UI
{
    public static bool Dark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
    public static string RepoStateLabel(RepositoryState state) => state switch
    {
        RepositoryState.Merging => Tr("vcs.state.merging"),
        RepositoryState.Rebasing => Tr("vcs.state.rebasing"),
        RepositoryState.CherryPicking => Tr("vcs.state.cherryPicking"),
        RepositoryState.Reverting => Tr("vcs.state.reverting"),
        _ => "",
    };
    public static string SubmoduleStateLabel(SubmoduleState state) => state switch
    {
        SubmoduleState.Conflict => Tr("submodules.state.conflict"),
        SubmoduleState.Modified => Tr("submodules.state.modified"),
        SubmoduleState.Uninitialized => Tr("submodules.state.uninitialized"),
        _ => Tr("submodules.state.upToDate"),
    };
    // Controls built in C# keep their brushes. Update the color on theme changes in place.
    static readonly Dictionary<string, SolidColorBrush> ThemeBrushes = [];
    static Color ResolveColor(string key)
    {
        var app = Application.Current!;
        if (app.TryGetResource(key, app.ActualThemeVariant, out var resource) && resource is ISolidColorBrush brush)
            return brush.Color;
        throw new InvalidOperationException($"Missing Heron color resource: {key}");
    }
    public static SolidColorBrush Tone(string key)
    {
        if (!ThemeBrushes.TryGetValue(key, out var brush))
            ThemeBrushes.Add(key, brush = new(ResolveColor(key)));
        return brush;
    }
    public static void Recolor()
    {
        foreach (var (key, brush) in ThemeBrushes) brush.Color = ResolveColor(key);
    }

    public static IBrush TitleSurface => Tone("BgAppBrush");
    public static IBrush Ink => Tone("FgPrimaryBrush");
    public static IBrush Dim => Tone("FgSecondaryBrush");
    public static IBrush Base => Tone("BgSurfaceBrush");
    public static IBrush Chrome => Tone("BgSurfaceSubtleBrush");
    public static IBrush Hover => Tone("BgHoverBrush");
    public static IBrush SectionFill => Tone("BgContentBrush");
    public static IBrush Rule => Tone("BorderDefaultBrush");
    public static IBrush Selection => Tone("NavSelectedBgBrush");
    public static IBrush Jade => Tone("AccentBrush");
    public static IBrush Link => Tone("FgLinkBrush");
    public static IBrush Green => Tone("SuccessFgBrush");
    public static IBrush Red => Tone("DangerFgBrush");
    public static IBrush Yellow => Tone("WarningFgBrush");
    public static IBrush OnAccent => Tone("FgOnAccentBrush");
    public static IBrush FileColor(string key) => key switch
    {
        "StatusConflictBrush" or "StatusUntrackedBrush" => Red,
        "StatusAddedBrush" => Green, "StatusRenamedBrush" => Yellow,
        "StatusIgnoredBrush" or "StatusDeletedBrush" => Dim, _ => Jade,
    };
    public static string ShortId(string? hash) => hash is null ? "—" : hash[..Math.Min(8, hash.Length)];
    public static StringComparer Paths => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    public static Window? Active => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?
        .Windows.LastOrDefault(w => w.IsActive);

    public static void ApplyTypography()
    {
        var resources = Application.Current!.Resources;
        var size = Math.Clamp(Settings.GetDouble("ui.size", 13), 10, 18);
        resources["DeckFont"] = size;
        resources["DeckSmallFont"] = Math.Max(10, size - 1);
        resources["DeckCaptionFont"] = Math.Max(10, size - 2);
        var family = DesktopFonts.Interface(Settings.GetString("ui.font"));
        resources["HeronDesktopFontFamily"] = family;
        resources["SemiFontFamilyRegular"] = family;
        var theme = Application.Current.Styles.OfType<Semi.Avalonia.SemiTheme>().Single();
        theme.Resources["SemiFontFamilyRegular"] = family;
        theme.Resources["SemiFontWeightBold"] = FontWeight.Bold;
    }

    public static TextBlock Label(string text, IBrush? color = null, double size = 13, bool bold = false)
    {
        var label = new TextBlock
        {
            Text = text, Foreground = color ?? Ink,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = V.Center,
        };
        if (size is 11 or 12 or 13)
            label.Bind(TextBlock.FontSizeProperty, new DynamicResourceExtension(
                size == 13 ? "DeckFont" : size == 12 ? "DeckSmallFont" : "DeckCaptionFont"));
        else label.FontSize = size;
        return label;
    }

    public static TextBlock Wrap(string text, IBrush? color = null)
    {
        var block = Label(text, color);
        block.TextWrapping = TextWrapping.Wrap;
        block.TextTrimming = TextTrimming.None;
        return block;
    }

    public static TControl Tip<TControl>(TControl c, string text) where TControl : Control
    {
        ToolTip.SetTip(c, text);
        AutomationProperties.SetName(c, text);
        return c;
    }

    public static Grid Columns(string widths, params Control[] contents) => Arrange(widths, contents, false);
    public static Grid Rows(string heights, params Control[] contents) => Arrange(heights, contents, true);
    static Grid Arrange(string sizes, Control[] controls, bool vertical)
    {
        var g = new Grid();
        if (vertical) g.RowDefinitions = new(sizes);
        else g.ColumnDefinitions = new(sizes);
        for (int i = 0; i < controls.Length; i++)
        {
            if (vertical) Grid.SetRow(controls[i], i);
            else Grid.SetColumn(controls[i], i);
            g.Children.Add(controls[i]);
        }
        return g;
    }

    public static StackPanel Stack(double gap, params Control[] contents)
    {
        var p = new StackPanel { Spacing = gap };
        p.Children.AddRange(contents);
        return p;
    }
    public static StackPanel Line(double gap, params Control[] contents)
    {
        var p = Stack(gap, contents);
        p.Orientation = Orientation.Horizontal;
        p.VerticalAlignment = V.Center;
        return p;
    }
    public static Border Pad(Control content, double x = 8, double y = 5, IBrush? fill = null) =>
        new() { Child = content, Padding = new(x, y), Background = fill, ClipToBounds = true };
    public static Border Card(Control content) => Pad(content, 0, 0, Base);
    public static Border Bar(Control content) => new() { Child = content, Padding = new(7, 4),
        BorderThickness = new(0, 0, 0, 1), BorderBrush = Rule, ClipToBounds = true };
    public static ScrollViewer Scroll(Control content, bool horizontal = false) => new()
    {
        Content = content,
        HorizontalScrollBarVisibility = horizontal ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = horizontal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
    };
    public static GridSplitter Divider(bool vertical = true, double width = 5) => new()
    {
        ResizeDirection = vertical ? GridResizeDirection.Columns : GridResizeDirection.Rows,
        ResizeBehavior = GridResizeBehavior.PreviousAndNext, HorizontalAlignment = H.Stretch,
        VerticalAlignment = V.Stretch, Width = vertical ? width : double.NaN, Height = vertical ? double.NaN : width,
        Background = width <= 3 ? Rule : TitleSurface,
    };

    public static async Task Guard(Func<Task> action, Window? owner = null)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if ((Active ?? owner) is { IsVisible: true } target)
                await Forms.Alert(target, Tr("common.operationFailed"), L10n.Message(error));
            else System.Diagnostics.Debug.WriteLine(error);
        }
    }
    public static Func<Task> Sync(Action action) => () => { action(); return Task.CompletedTask; };
    public static Button Btn(string text, Action action, bool primary = false) => Btn(text, Sync(action), primary);
    public static Button Btn(string text, Func<Task> action, bool primary = false)
    {
        var b = new Button { Content = text, Classes = { "deck", "contentButton", "buttonSmall" } };
        b.Classes.Add(primary ? "buttonPrimary" : "buttonSecondary");
        b.Click += async (_, _) => await Guard(action, TopLevel.GetTopLevel(b) as Window);
        return b;
    }
    public static Button Flat(string text, Action action) => Flat(text, Sync(action));
    public static Button Flat(string text, Func<Task> action)
    {
        var b = Btn(text, action);
        b.Classes.Remove("buttonSecondary");
        b.Classes.Remove("contentButton");
        b.Classes.Add("flat");
        return b;
    }
    public static Button Tool(Icon icon, string hint, Action action, int size = 16) => Tool(icon, hint, Sync(action), size);
    public static Button Tool(Icon icon, string hint, Func<Task> action, int size = 16)
    {
        var b = Tip(Flat("", action), hint);
        b.Content = Icons.Create(icon, size);
        b.Width = b.Height = size + 11;
        b.Padding = new(0);
        return b;
    }
    public static Button Drop(Control face, string hint, Func<IEnumerable<Control>> items)
    {
        var b = Tip(Flat("", () => { }), hint);
        b.Content = Line(5, face, Icons.Create(Icon.ChevronDown, 12, Dim));
        b.Click += (_, _) => Popup(b, items());
        return b;
    }
    public static void Popup(Control anchor, IEnumerable<Control> items)
    {
        var menu = new ContextMenu { ItemsSource = items.ToArray(), Placement = PlacementMode.BottomEdgeAlignedLeft };
        menu.Open(anchor);
    }

    public static MenuItem Item(string name, Action action, bool enabled = true, string? shortcut = null) =>
        Item(name, Sync(action), enabled, shortcut);
    public static MenuItem Item(string name, Func<Task> action, bool enabled = true, string? shortcut = null)
    {
        var item = new MenuItem { Header = name, IsEnabled = enabled };
        if (shortcut is not null) item.InputGesture = KeyGesture.Parse(shortcut);
        item.Click += async (_, e) =>
        {
            e.Handled = true;
            await Guard(action);
        };
        return item;
    }
    public static MenuItem Sub(string name, params Control[] children) => new() { Header = name, ItemsSource = children };
    public static MenuItem Toggle(string name, bool value, Action<bool> action)
    {
        var item = Item(name, () => action(!value));
        item.ToggleType = MenuItemToggleType.CheckBox;
        item.IsChecked = value;
        return item;
    }
    public static void MenuFor(Control c, Func<IEnumerable<Control>> menu)
    {
        var context = new ContextMenu();
        context.Opening += (_, _) => context.ItemsSource = menu().ToArray();
        c.ContextMenu = context;
    }

    public static TextBox Input(string? placeholder = null, string? initial = null, bool multi = false) => new()
    {
        PlaceholderText = placeholder, Text = initial ?? "", AcceptsReturn = multi,
        TextWrapping = multi ? TextWrapping.Wrap : TextWrapping.NoWrap,
        MinHeight = multi ? 80 : 28, Padding = new(7, 4),
        VerticalContentAlignment = multi ? V.Top : V.Center, HorizontalAlignment = H.Stretch,
    };
    public static CheckBox Check(string text, bool value = false, Action<bool>? onChange = null)
    {
        var c = new CheckBox { Content = text, IsChecked = value };
        if (onChange != null) c.Click += (_, _) => onChange(c.IsChecked == true);
        return c;
    }
    public static ComboBox Combo<TItem>(IEnumerable<TItem> items, int index = 0, Func<TItem,string>? label = null)
    {
        var combo = new ComboBox { ItemsSource = items.ToArray(), SelectedIndex = index,
            HorizontalAlignment = H.Stretch, MinWidth = 80, MinHeight = 28, Padding = new(7, 3) };
        if (label != null) combo.ItemTemplate = new FuncDataTemplate(x => x is TItem, (v, _) => v is TItem item ? Label(label(item)) : null);
        return combo;
    }
    public static ListBox List<TItem>(Func<TItem, Control> row, bool multiple = false)
    {
        var list = new ListBox { Background = Base, Classes = { "deck" },
            // VirtualizingStackPanel clears a recycled container's DataContext before rebinding it.
            ItemTemplate = new FuncDataTemplate(x => x is TItem, (x, _) => x is TItem item ? row(item) : null),
            SelectionMode = multiple ? SelectionMode.Multiple : SelectionMode.Single };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(list).Properties.IsRightButtonPressed &&
                e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>(true) is { IsSelected: false } target)
                list.SelectedItem = target.DataContext;
        }, RoutingStrategies.Tunnel);
        return list;
    }
    public static void Activate<TItem>(ListBox list, Func<TItem,Task> action)
    {
        async Task Run()
        {
            if (list.SelectedItem is TItem v) await Guard(() => action(v), TopLevel.GetTopLevel(list) as Window);
        }
        list.DoubleTapped += async (_, e) => { if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(true) != null) await Run(); };
        list.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Run();
        };
    }
    public static Control FileRow(string path, IBrush color, string? detail = null)
    {
        var name = Path.GetFileName(path);
        var dir = Path.GetDirectoryName(path)?.Replace('\\','/');
        var row = Columns("22,Auto,*", FileIcon.For(path),
            Label(name, color, 12), Pad(Label(detail ?? dir ?? "", Dim, 11), 6, 0));
        row.Height = 25;
        return Tip(row, path);
    }
    public static Button CopyButton(string hint, Func<Task<string>> text, TextBlock? caption = null)
    {
        var copy = Icons.Create(Icon.Copy, 18);
        var icon = new Border { Child = copy };
        int version = 0;
        var button = Flat("", async () =>
        {
            if (TopLevel.GetTopLevel(icon)?.Clipboard is not { } clipboard) return;
            int request = ++version;
            var value = await text();
            if (request != version) return;
            await clipboard.SetTextAsync(value);
            icon.Child = Icons.Create(Icon.Check, 18, Jade);
            await Task.Delay(1200);
            if (request == version) icon.Child = copy;
        });
        button.Content = caption == null ? icon : Line(5, icon, caption);
        if (caption == null)
        {
            button.Width = button.Height = 26;
            button.Padding = new(0);
        }
        return Tip(button, hint);
    }

    public static async Task CopyText(Visual source, string value)
    {
        if (TopLevel.GetTopLevel(source)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(value);
    }
}
