using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

internal sealed record P4ReviewResult<T>(T[] Files, bool Alternative);

internal static class P4FileReview
{
    internal static void EnsureSaved(IEnumerable<string> files, IEnumerable<string>? draftPaths)
    {
        var drafts = draftPaths?.ToHashSet(P4ChangelistSource.LocalPaths);
        if (drafts is { Count: > 0 } && files.FirstOrDefault(drafts.Contains) is { } path)
            throw new InvalidOperationException(Tr("files.review.saveDrafts", path));
    }

    internal sealed record RevertChoice(P4LocalFile[] Files, bool GetLatest, P4RevertReopen Reopen, bool KeepEdits);

    internal static async Task<RevertChoice?> ChooseRevertAsync(Window owner, P4WorkspaceRecord ws,
        P4LocalFile[] files, bool unchangedOnly, P4ChangelistSource? source, CancellationToken token)
    {
        if (unchangedOnly)
        {
            var eligible = files.Where(f => f.Action == "edit" && f.Exists && !f.Unresolved).ToArray();
            return eligible.Length == 0 ? null : new RevertChoice(eligible, GetLatest: false, Reopen: default, KeepEdits: false);
        }
        var unchanged = (await P4ChangelistSource.UnchangedEditsAsync(ws, files, token)).ToHashSet();
        bool KeepsContent(P4LocalFile file) => unchanged.Contains(file) || file.Action == "add";
        string Category(P4LocalFile file) => KeepsContent(file) ? Tr("files.revert.keepContent") : Tr("files.revert.discardContent");
        files = files.OrderByDescending(KeepsContent).ToArray();
        var title = Tr("files.revert.selectedTitle");
        var undoMove = P4ChangelistSource.CanUndoMove(files);
        var detail = undoMove ? Tr("files.revert.undoMoveDetail") :
            Tr("files.revert.haveDetail");
        var sync = new CheckBox { Content = Tr("files.revert.getLatestAfter") };
        ToolTip.SetTip(sync, Tr("files.revert.getLatestTip"));
        var reopen = new CheckBox { Content = Tr("files.revert.reopen"), Name = "RevertReopen" };
        var warning = Note(Tr("files.revert.exclusiveWarning"));
        warning.IsVisible = false;
        if (owner.TryFindResource("TextWarningBrush", owner.ActualThemeVariant, out var brush) && brush is IBrush color)
            warning.Foreground = color;
        var acknowledge = new CheckBox { Content = Tr("files.revert.acceptRisk"), Name = "AcknowledgeExclusiveLockRelease", IsVisible = false };
        var canReopen = files.Length > 0 && files.All(f => f.Action == "edit");
        var options = new StackPanel { Spacing = 4, Children = { warning } };
        if (canReopen) options.Children.AddRange([Line(sync, reopen), acknowledge]);
        var exclusiveSelection = new HashSet<string>(StringComparer.Ordinal);
        var confirmBaseEnabled = false;
        Button? confirm = null;
        void UpdateRisk()
        {
            var needsAcknowledgement = exclusiveSelection.Count > 0 && reopen.IsChecked == true;
            if (!needsAcknowledgement) acknowledge.IsChecked = false;
            acknowledge.IsVisible = needsAcknowledgement;
            warning.IsVisible = exclusiveSelection.Count > 0;
            if (confirm != null) confirm.IsEnabled = confirmBaseEnabled && (!needsAcknowledgement || acknowledge.IsChecked == true);
        }
        reopen.IsCheckedChanged += (_, _) => UpdateRisk();
        acknowledge.IsCheckedChanged += (_, _) => UpdateRisk();
        var summary = undoMove ? Tr("files.revert.undoMove") : Tr("files.revert.scope", files.Length);
        var review = await ChooseAsync(owner, title, summary,
            detail, files, f => $"{LocalFilesView.DescribeOpen(ws, f)}\n{RevertTarget(f, KeepsContent(f))}" +
                (f.Exclusive ? Tr("files.revert.exclusiveLock") : ""), token, canReopen || files.Any(f => f.Exclusive) ? options : null,
            alternative: undoMove ? Tr("files.revert.discardAndRevert") : null, group: Group, applyLabel: undoMove ? Tr("files.revert.keepNames") : null,
            reviewTools: source == null ? null : new(null, null,
                (dialog, rows, index, ct) => PreviewAsync(dialog, Tr("files.revert.previewDiff"), source, ws, rows, index, ct)),
            validate: () => exclusiveSelection.Count == 0 || reopen.IsChecked != true || acknowledge.IsChecked == true,
            category: Category, showCategorySections: true,
            selectedItemsChanged: files.Any(f => f.Exclusive) ? (selected, apply) =>
            {
                confirm = apply;
                confirmBaseEnabled = apply.IsEnabled;
                var locked = selected.Where(f => f.Exclusive).Select(f => f.Depot).ToHashSet(StringComparer.Ordinal);
                if (!exclusiveSelection.SetEquals(locked)) acknowledge.IsChecked = false;
                exclusiveSelection = locked;
                UpdateRisk();
            } : null);
        return review == null ? null : new(review.Files, sync.IsChecked == true,
            P4RevertReopen.FromReview(reopen.IsChecked == true, acknowledge.IsChecked == true, review.Files), undoMove && !review.Alternative);
    }

    private static string RevertTarget(P4LocalFile file, bool sameContent)
    {
        var have = file.Have > 0 ? Tr("files.revert.have", file.Have) : Tr("files.revert.noHave");
        return file.Action switch
        {
            "add" => Tr("files.revert.cancelAdd", have),
            "move/add" => Tr("files.revert.undoNewPath", have),
            "delete" or "move/delete" when file.Have > 0 => Tr("files.revert.restoreTo", have),
            _ when sameContent => Tr("files.revert.keep", have),
            _ when file.Have > 0 => Tr("files.revert.to", have),
            "branch" => Tr("files.revert.removeCopy", have),
            _ => Tr("files.revert.after", have),
        };
    }

    internal static Button Button(string title, bool primary = false)
    {
        var button = new Button { Content = title, MinWidth = 84 };
        button.Classes.AddRange(["contentButton", primary ? "buttonPrimary" : "buttonSecondary", "buttonMedium"]);
        return button;
    }

    internal static StackPanel Line(params Control[] items)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        line.Children.AddRange(items);
        return line;
    }

    internal static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    internal static Window Dialog(string title, Control content, double width, double height) => new()
    {
        Title = title, Content = content, Width = width, Height = height, MinWidth = Math.Min(520, width),
        MinHeight = Math.Min(360, height), WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
    };

    internal static async Task<T?> ShowAsync<T>(Window owner, Window dialog, Button cancel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => cancel.Focus();
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        using var close = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        var result = await dialog.ShowDialog<T?>(owner);
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static string Group(P4LocalFile file) => file.Move && file.Action == "move/delete" ? file.MovedFile : file.Depot;

    internal static Task PreviewAsync(Window owner, string title, P4ChangelistSource source, P4WorkspaceRecord ws,
        P4LocalFile[][] rows, int index, CancellationToken token) =>
        PreviewAsync(owner, title, rows.Length, index, (view, i) =>
        {
            var file = rows[i].FirstOrDefault(f => f.Action != "move/delete") ?? rows[i][0];
            view.ShowPending(source, ws, file.Pending, showPath: true);
        }, token);

    internal static async Task PreviewAsync(Window owner, string title, int length, int index,
        Action<P4DiffSummary, int> render, CancellationToken token)
    {
        var view = new P4DiffSummary();
        var previous = Button(Tr("files.review.prev"));
        var next = Button(Tr("files.review.next"));
        var count = Note("");
        count.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        var back = Button(Tr("files.review.back"), true);
        var controls = Line(previous, count, next, back);
        var content = new Grid { RowDefinitions = new("*,Auto"), Margin = new Thickness(14), RowSpacing = 8 };
        Grid.SetRow(controls, 1);
        content.Children.Add(view);
        content.Children.Add(controls);
        var dialog = Dialog(title, content, 850, 550);
        void Show(int i)
        {
            index = i;
            previous.IsEnabled = index > 0;
            next.IsEnabled = index < length - 1;
            count.Text = $"{index + 1} / {length}";
            render(view, index);
        }
        previous.Click += (_, _) => Show(index - 1);
        next.Click += (_, _) => Show(index + 1);
        dialog.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Left && index > 0) { Show(index - 1); e.Handled = true; }
            if (e.Key == Key.Right && index + 1 < length) { Show(index + 1); e.Handled = true; }
        };
        dialog.Opened += (_, _) => Show(index);
        await ShowAsync<bool>(owner, dialog, back, token);
    }

    internal sealed record ReviewTools<T>(
        Func<T[], CancellationToken, Task<T[]>>? FindUnchanged,
        Action<T[]>? UpdateExcluded,
        Func<Window, T[][], int, CancellationToken, Task> Preview,
        Func<T, string?>? ActionLabel = null,
        Func<Window, T, CancellationToken, Task<(T File, string Message)?>>? RunAction = null) where T : class;

    internal static async Task<P4ReviewResult<T>?> ChooseAsync<T>(Window owner, string title, string summary,
        string detail, IReadOnlyList<T> items, Func<T, string> describe, CancellationToken token, Control? options = null,
        string? alternative = null, Func<T, bool>? initial = null, Func<T, string>? group = null,
        string? applyLabel = null, Func<T, bool>? blocked = null,
        Action<int, int, Button, Button>? selectionChanged = null,
        ReviewTools<T>? reviewTools = null,
        (string Action, string Count)? uncheck = null, Func<bool>? validate = null,
        Func<T, string>? category = null, bool independentAlternative = false, Func<T, long>? byteSize = null,
        bool showCategorySections = false, Action<T[], Button>? selectedItemsChanged = null) where T : class
    {
        token.ThrowIfCancellationRequested();
        var panel = new Grid { RowDefinitions = new("Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        var dialog = Dialog(title, panel, 750, options == null ? 474 : 550);
        void Add(Control child, int index)
        {
            Grid.SetRow(child, index);
            panel.Children.Add(child);
        }
        Add(new TextBlock { Text = summary, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }, 0);
        var hint = Note(detail);
        hint.MaxHeight = 78;
        ToolTip.SetTip(hint, detail);
        Add(hint, 1);
        var entries = group == null ? items.Select(f => new Choice<T>([f])).ToArray()
            : items.GroupBy(group, StringComparer.Ordinal).Select(g => new Choice<T>(g.ToArray())).ToArray();
        if (initial != null)
            foreach (var entry in entries) entry.Checked = entry.Items.Any(initial);
        var all = Button(Tr("common.selectAll"));
        var none = Button(Tr("common.selectNone"));
        var search = new TextBox { PlaceholderText = Tr("files.review.filterPlaceholder") };
        ToolTip.SetTip(search, reviewTools == null ? Tr("files.review.filterTip") : Tr("files.review.filterTipDiff"));
        var top = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10 };
        var findUnchanged = reviewTools?.FindUnchanged;
        Choice<T>[] excluded = [];
        var exclude = Button(Tr("files.review.excludeUnchanged"));
        exclude.IsVisible = findUnchanged != null;
        ToolTip.SetTip(exclude, Tr("files.review.excludeUnchangedTip"));
        var skip = Button(uncheck?.Action ?? "");
        skip.IsVisible = uncheck != null && blocked != null && items.Any(blocked);
        ToolTip.SetTip(skip, Tr("files.review.skipTip"));
        top.Children.Add(Line(all, none, exclude, skip));
        var filter = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 6 };
        var types = new ComboBox { IsVisible = category != null, MinWidth = 168 };
        if (category != null)
        {
            types.Items.Add(new ComboBoxItem { Content = Tr("files.review.allCount", items.Count) });
            foreach (var g in items.GroupBy(category))
                types.Items.Add(new ComboBoxItem { Content = $"{g.Key}  {g.Count()}", Tag = g.Key });
            types.SelectedIndex = 0;
        }
        filter.Children.Add(types);
        Grid.SetColumn(search, 1);
        filter.Children.Add(search);
        Grid.SetColumn(filter, 1);
        top.Children.Add(filter);
        var hiddenNotice = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Foreground = owner.FindResource("TextWarningBrush") as IBrush,
        };
        var clearHidden = Button(Tr("files.review.uncheckHidden"));
        var warning = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8, IsVisible = false };
        Grid.SetColumn(clearHidden, 1);
        warning.Children.Add(hiddenNotice);
        warning.Children.Add(clearHidden);
        var tools = new StackPanel { Spacing = 4, IsVisible = entries.Length > 1 || findUnchanged != null, Children = { top, warning } };
        Add(tools, 2);
        var cancel = Button(items.Count == 0 ? Tr("common.close") : Tr("common.cancel"));
        var apply = Button(applyLabel ?? title, true);
        apply.IsVisible = items.Count != 0;
        var alternate = Button(alternative ?? "");
        alternate.IsVisible = alternative != null;
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var actions = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        var buttons = Line(cancel, alternate, apply);
        Grid.SetColumn(buttons, 1);
        actions.Children.Add(count);
        actions.Children.Add(buttons);
        Add(actions, 5);
        if (options != null) Add(options, 4);

        int selected = entries.Sum(row => row.Checked ? row.Items.Length : 0);
        long Size(Choice<T> row) => byteSize == null ? 0 : row.Items.Sum(byteSize);
        long SelectedSize() => byteSize == null ? 0 : entries.Where(e => e.Checked).Sum(Size);
        long bytes = SelectedSize();
        int Blocked(Choice<T> row) => blocked == null ? 0 : row.Items.Count(blocked);
        int issues = entries.Sum(row => row.Checked ? Blocked(row) : 0);
        var visible = entries;
        var headings = new Dictionary<Choice<T>, string>();
        void UpdateHeadings()
        {
            if (!showCategorySections || category == null) return;
            headings.Clear();
            string? previous = null;
            foreach (var row in visible)
            {
                var section = category(row.Items[0]);
                if (section != previous) headings.Add(row, section);
                previous = section;
            }
        }
        UpdateHeadings();
        void UpdateHidden()
        {
            var hidden = visible == entries ? 0 : selected - visible.Sum(e => e.Checked ? e.Items.Length : 0);
            warning.IsVisible = hidden > 0;
            hiddenNotice.Text = Tr("files.review.hiddenNotice", hidden);
        }
        string Label(Choice<T> row) => row.Items.Length == 1 ? describe(row.Items[0]) :
            string.Join("\n", row.Items.Select(describe));
        void Update()
        {
            count.Text = visible == entries ? Tr("files.review.checkedCount", selected, items.Count) : Tr("files.review.checkedFiltered", selected, items.Count, visible.Length);
            if (byteSize != null) count.Text += $"  ·  {LocalFilesView.FormatSize(bytes)}";
            skip.IsEnabled = issues > 0;
            if (skip.IsVisible) count.Text += Tr("files.review.issueCount", uncheck?.Count, issues);
            apply.IsEnabled = selected > 0;
            alternate.IsEnabled = selected > 0 || independentAlternative;
            if (excluded.Length != 0)
                reviewTools?.UpdateExcluded?.Invoke(excluded.Where(e => !e.Checked).SelectMany(e => e.Items).ToArray());
            selectionChanged?.Invoke(selected, issues, apply, alternate);
            selectedItemsChanged?.Invoke(entries.Where(e => e.Checked).SelectMany(e => e.Items).ToArray(), apply);
        }
        using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
        dialog.Closed += (_, _) => scan.Cancel();
        async Task Preview(Choice<T> row)
        {
            if (reviewTools == null || scan.IsCancellationRequested) return;
            var index = Array.IndexOf(visible, row);
            if (index < 0) return;
            try { await reviewTools.Preview(dialog, visible.Select(e => e.Items).ToArray(), index, scan.Token); }
            catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
            catch (Exception error) { hint.Text = error.GetBaseException().Message; }
        }
        // Keep selection on the data rows, not on recycled visual containers.
        var paths = new ListBox { ItemsSource = entries, Focusable = true };
        paths.ItemTemplate = new FuncDataTemplate<Choice<T>>((row, _) =>
        {
            // VirtualizingStackPanel clears the recycled container's content.
            if (row == null) return null;
            var label = Label(row);
            var text = Note(label);
            var check = new CheckBox { Content = text, Tag = row, IsChecked = row.Checked, HorizontalAlignment = HorizontalAlignment.Stretch };
            ToolTip.SetTip(check, label);
            check.IsCheckedChanged += (_, _) =>
            {
                if (row.Checked == (check.IsChecked == true)) return;
                hint.Text = detail;
                row.Checked = check.IsChecked == true;
                selected += row.Checked ? row.Items.Length : -row.Items.Length;
                bytes += row.Checked ? Size(row) : -Size(row);
                issues += row.Checked ? Blocked(row) : -Blocked(row);
                Update();
            };
            Control WithHeading(Control item) => headings.TryGetValue(row, out var section)
                ? new StackPanel { Spacing = 4, Children = { new TextBlock { Text = section, FontWeight = FontWeight.SemiBold }, item } }
                : item;
            if (reviewTools == null) return WithHeading(check);
            var inspect = Button(Tr("files.review.diff"));
            ToolTip.SetTip(inspect, Tr("files.review.diffTip"));
            inspect.Click += async (_, _) => await Preview(row);
            var line = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 6 };
            Grid.SetColumn(inspect, 2);
            line.Children.Add(check);
            line.Children.Add(inspect);
            if (row.Items.Length == 1 && reviewTools.ActionLabel?.Invoke(row.Items[0]) is { } action &&
                reviewTools.RunAction is { } run)
            {
                var fix = Button(action);
                fix.IsEnabled = row.Checked;
                check.IsCheckedChanged += (_, _) => fix.IsEnabled = check.IsChecked == true;
                Grid.SetColumn(fix, 1);
                line.Children.Add(fix);
                fix.Click += async (_, _) =>
                {
                    if (scan.IsCancellationRequested) return;
                    panel.IsEnabled = false;
                    try
                    {
                        var result = await run(dialog, row.Items[0], scan.Token);
                        if (result == null || scan.IsCancellationRequested) return;
                        row.Items[0] = result.Value.File;
                        text.Text = Label(row);
                        ToolTip.SetTip(check, text.Text);
                        fix.Content = reviewTools.ActionLabel(result.Value.File);
                        fix.IsVisible = fix.Content != null;
                        Recount();
                        Filter();
                        hint.Text = result.Value.Message;
                    }
                    catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
                    catch (Exception error) { hint.Text = error.GetBaseException().Message; }
                    finally { panel.IsEnabled = true; }
                };
            }
            return WithHeading(line);
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(paths, ScrollBarVisibility.Disabled);
        Add(paths, 3);
        void Recount()
        {
            hint.Text = detail;
            selected = entries.Sum(row => row.Checked ? row.Items.Length : 0);
            bytes = SelectedSize();
            issues = entries.Sum(row => row.Checked ? Blocked(row) : 0);
            // Refresh realized controls without resetting scroll or focus.
            foreach (var box in paths.GetVisualDescendants().OfType<CheckBox>())
                if (box.Tag is Choice<T> row) box.IsChecked = row.Checked;
            UpdateHidden();
            Update();
        }
        void SetVisible(bool value)
        {
            foreach (var entry in visible) entry.Checked = value;
            Recount();
        }
        exclude.Click += async (_, _) =>
        {
            if (findUnchanged == null || scan.IsCancellationRequested) return;
            tools.IsEnabled = paths.IsEnabled = apply.IsEnabled = alternate.IsEnabled = false;
            if (options != null) options.IsEnabled = false;
            hint.Text = Tr("files.review.checkingContent");
            try
            {
                var picked = entries.Where(e => e.Checked).SelectMany(e => e.Items).ToArray();
                var unchanged = (await findUnchanged(picked, scan.Token)).ToHashSet();
                if (scan.IsCancellationRequested) return;
                excluded = entries.Where(e => e.Checked && e.Items.All(unchanged.Contains)).ToArray();
                foreach (var entry in excluded) entry.Checked = false;
                reviewTools?.UpdateExcluded?.Invoke([]);
                Recount();
                hint.Text = Tr("files.review.excludedUnchanged", unchanged.Count);
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested) { }
            catch (Exception error) { hint.Text = error.GetBaseException().Message; }
            finally
            {
                tools.IsEnabled = paths.IsEnabled = true;
                if (options != null) options.IsEnabled = true;
                Update();
            }
        };
        all.Click += (_, _) => SetVisible(true);
        none.Click += (_, _) => SetVisible(false);
        skip.Click += (_, _) =>
        {
            foreach (var entry in entries)
                if (entry.Checked && Blocked(entry) > 0) entry.Checked = false;
            Recount();
        };
        clearHidden.Click += (_, _) =>
        {
            var keep = visible.ToHashSet();
            foreach (var entry in entries)
                if (!keep.Contains(entry)) entry.Checked = false;
            Recount();
        };
        void Filter()
        {
            var phrase = search.Text?.Trim() ?? "";
            var type = (types.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            var filtered = phrase.Length > 0 || type.Length > 0;
            visible = !filtered ? entries : entries.Where(e =>
                (type.Length == 0 || e.Items.Any(item => category!(item) == type)) &&
                (phrase.Length == 0 || Label(e).Contains(phrase, StringComparison.OrdinalIgnoreCase))).ToArray();
            UpdateHeadings();
            paths.ItemsSource = visible;
            all.Content = filtered ? Tr("files.review.selectFiltered") : Tr("common.selectAll");
            none.Content = filtered ? Tr("files.review.unselectFiltered") : Tr("common.selectNone");
            UpdateHidden();
            Update();
        }
        dialog.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
        {
            if (!panel.IsEffectivelyEnabled || scan.IsCancellationRequested) return;
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.F && search.IsEffectivelyVisible)
            {
                e.Handled = true;
                search.Focus();
                search.SelectAll();
                return;
            }
            if (search.IsKeyboardFocusWithin && e.KeyModifiers == KeyModifiers.None)
            {
                if (e.Key == Key.Escape && search.Text?.Length > 0)
                {
                    e.Handled = true;
                    search.Clear();
                }
                else if (e.Key is Key.Enter or Key.Down)
                {
                    e.Handled = true;
                    if (visible.Length == 0) return;
                    paths.SelectedIndex = 0;
                    P4ListMenu.FocusSelection(paths);
                }
                return;
            }
            if (!paths.IsEffectivelyEnabled || e.Source is not Control source) return;
            var container = source as ListBoxItem ?? source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
            var active = (container?.Content ?? paths.SelectedItem) as Choice<T>;
            if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D && reviewTools != null && visible.Length > 0)
            {
                // The confirmation dialog starts on Cancel. Preview never changes the checked set.
                e.Handled = true;
                await Preview(active ?? visible[0]);
            }
            else if (paths.IsKeyboardFocusWithin && active != null && e.KeyModifiers == KeyModifiers.None &&
                e.Key == Key.Space && source is ListBoxItem or ListBox)
            {
                e.Handled = true;
                active.Checked = !active.Checked;
                Recount();
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        search.TextChanged += (_, _) => Filter();
        types.SelectionChanged += (_, _) => Filter();
        void Accept(bool second)
        {
            var independent = second && independentAlternative;
            if (!independent && validate?.Invoke() == false) return;
            if (selected > 0 || independent)
                dialog.Close(new P4ReviewResult<T>(entries.Where(e => e.Checked).SelectMany(e => e.Items).ToArray(), second));
        }
        alternate.Click += (_, _) => Accept(true);
        apply.Click += (_, _) => Accept(false);
        Update();
        return await ShowAsync<P4ReviewResult<T>>(owner, dialog, cancel, token);
    }

    private sealed class Choice<T>(T[] items)
    {
        public T[] Items { get; } = items;
        public bool Checked { get; set; } = true;
    }
}
