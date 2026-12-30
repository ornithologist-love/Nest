namespace GitDeck.Common;

internal static class Forms
{
    internal static async Task<bool> ConfirmSave(Window host, string path, Func<Task<bool>> save)
    {
        var win = Dialog(Tr("editor.unsaved.title", Path.GetFileName(path)));
        var actions = Line(8, Btn(Tr("common.cancel"), () => win.Close(0)),
            Btn(Tr("editor.unsaved.discard"), () => win.Close(1)),
            Btn(Tr("editor.unsaved.save"), () => win.Close(2), true));
        actions.HorizontalAlignment = H.Right;
        win.Content = Pad(Stack(16, Wrap(path), actions), 15, 15);
        var result = await win.ShowDialog<int>(host);
        if (result != 2) return result == 1;
        var saved = false;
        await Guard(async () => { saved = await save(); }, host);
        return saved;
    }

    public static Window Dialog(string title, double width = 480, double height = 0)
    {
        var w = new Window
        {
            Title = title, Width = width, MinWidth = Math.Min(width, 370),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Background = Chrome, Foreground = Ink,
            CanResize = height > 0,
        };
        if (height > 0) { w.Height = height; w.MinHeight = Math.Min(height, 280); }
        else { w.SizeToContent = SizeToContent.Height; w.MaxHeight = 720; }
        w.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled) return;
            e.Handled = true;
            w.Close();
        };
        return w;
    }

    public static Control Field(string label, Control editor) => Stack(4, Label(label, Dim, 12), editor);

    public static async Task<bool> Show(Window owner, string title, Control body, string? accept = null,
        double width = 480, double height = 0, Func<string?>? validate = null, Control? focus = null, bool cancel = true)
    {
        var win = Dialog(title, width, height);
        var error = Wrap("", Red);
        error.IsVisible = false;
        var ok = Btn(accept ?? Tr("common.ok"), () =>
        {
            if (validate?.Invoke() is { Length: > 0 } reason)
            {
                error.Text = reason;
                error.IsVisible = true;
                return;
            }
            win.Close(true);
        }, true);
        ok.IsDefault = true;
        var back = Btn(Tr("common.cancel"), () => win.Close(false));
        back.IsVisible = cancel;
        var actions = Line(8, back, ok);
        actions.HorizontalAlignment = H.Right;
        var footer = Stack(8, error, actions);
        footer.Margin = new(0, 14, 0, 0);
        if (height <= 0) body = new ScrollViewer
        {
            MaxHeight = 585, Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        win.Content = Pad(Rows("*,Auto", body, footer), 16, 14);
        if (focus != null) win.Opened += (_, _) =>
        {
            focus.Focus();
            if (focus is TextBox text) text.SelectAll();
        };
        return await win.ShowDialog<bool>(owner);
    }

    public static Task Alert(Window owner, string title, string text) =>
        Show(owner, title, new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, cancel: false);
    public static Task<bool> Confirm(Window owner, string title, string message, string? action = null) =>
        Show(owner, title, Wrap(message), action ?? title);
    public static async Task<string?> Ask(Window owner, string title, string label, string? value = null,
        bool multi = false, string? action = null)
    {
        var field = Input(null, value, multi);
        if (multi) field.Height = 130;
        return await Show(owner, title, Field(label, field), action, focus: field,
            validate: () => Empty(field.Text) == null ? Tr("common.enterAValue") : null)
            ? Empty(field.Text) : null;
    }

    public static async Task<string?> Folder(Window owner, string? title = null)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = false });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<string?> OpenFile(Window owner, string? title = null)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new() { Title = title, AllowMultiple = false });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public static Control PathField(TextBox box, bool directory = true) => Columns("*,Auto", box,
        Tool(Icon.Folder, Tr("common.browse"), async () =>
        {
            var w = (Window)TopLevel.GetTopLevel(box)!;
            var path = directory ? await Folder(w) : await OpenFile(w);
            if (path != null) box.Text = path;
        }));

    public static async Task<TItem?> Pick<TItem>(Window owner, string title, IEnumerable<TItem> items,
        Func<TItem, string> name, Func<TItem,Control>? template = null) where TItem : class
    {
        var win = Dialog(title, 530, 475);
        var filter = Input(Tr("ai.tool.search"));
        var values = items.ToArray();
        var list = List(template ?? (x => Pad(Label(name(x)), 6, 5)));
        void Update()
        {
            list.ItemsSource = values.Where(v => name(v).Contains(filter.Text ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
            list.SelectedIndex = 0;
        }
        Update();
        filter.TextChanged += (_, _) => Update();
        filter.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Down or Key.Up)
            {
                list.SelectedIndex = Math.Clamp(list.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Math.Max(0, list.ItemCount - 1));
                list.ScrollIntoView(list.SelectedIndex);
                e.Handled = true;
            }
            if (e.Key == Key.Enter && list.SelectedItem is TItem selected) win.Close(selected);
        };
        list.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && list.SelectedItem is TItem selected &&
                e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(true) != null) win.Close(selected);
        };
        Activate<TItem>(list, selected => { win.Close(selected); return Task.CompletedTask; });
        win.Content = Pad(Rows("40,*", filter, list), 9, 8);
        win.Opened += (_, _) => filter.Focus();
        return await win.ShowDialog<TItem?>(owner);
    }
}
