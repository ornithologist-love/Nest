using Avalonia.Interactivity;

namespace GitDeck.Common;

// A search starts expanded, without overwriting the user's normal folder state.
// Use the same matching rules for review, staging and keyboard navigation.
internal sealed class FileTreeFilter<TKey> where TKey : notnull
{
    readonly HashSet<TKey> normal = [], filtered = [];
    string[] terms = [];
    public bool Active => terms.Length > 0;
    public HashSet<TKey> Folds => Active ? filtered : normal;

    public bool Update(string? text)
    {
        var words = (text ?? "").Replace('\\', '/').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (terms.SequenceEqual(words, StringComparer.OrdinalIgnoreCase)) return false;
        terms = words;
        filtered.Clear();
        return true;
    }

    public bool Matches(string path)
    {
        foreach (var term in terms)
            if (!path.Contains(term, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public T[] Apply<T>(T[] files, Func<T, string> path) =>
        Active ? files.Where(file => Matches(path(file))).ToArray() : files;

    public void ClearFolds()
    {
        normal.Clear();
        filtered.Clear();
    }
}

// Keep the complete directory hierarchy in memory and virtualize the expanded rows.
// Building a TreeViewItem for every expanded file is very costly on large checkouts.
internal sealed record PathNode<T>(string Path, string Name, int Depth, T? File, T[] Members) where T : class
{
    public static IEnumerable<PathNode<T>> Rows(T[] items, Func<T, string> path, Func<string, bool> isClosed,
        bool tree = true, string prefix = "", int depth = 0)
    {
        if (!tree)
        {
            foreach (var file in items)
                yield return new(path(file), System.IO.Path.GetFileName(path(file)), 0, file, []);
            yield break;
        }

        var folders = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        var leaves = new List<T>();
        foreach (var item in items)
        {
            var relative = path(item);
            var slash = relative.IndexOf('/', prefix.Length);
            if (slash < 0) { leaves.Add(item); continue; }
            var key = relative[..slash];
            if (!folders.TryGetValue(key, out var children)) folders.Add(key, children = []);
            children.Add(item);
        }
        foreach (var (key, children) in folders.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var folder = key;
            // Compact a chain of folders only when there are no siblings or files in between.
            var first = path(children[0]);
            while (first.IndexOf('/', folder.Length + 1) is int slash && slash >= 0)
            {
                var next = first[..(slash + 1)];
                if (!children.All(child => path(child).StartsWith(next, StringComparison.Ordinal))) break;
                folder = first[..slash];
            }
            var members = children.ToArray();
            yield return new(folder, folder[prefix.Length..], depth, null, members);
            if (isClosed(folder)) continue;
            foreach (var row in Rows(members, path, isClosed, true, folder + "/", depth + 1)) yield return row;
        }
        foreach (var item in leaves.OrderBy(path, StringComparer.OrdinalIgnoreCase))
            yield return new(path(item), System.IO.Path.GetFileName(path(item)), depth, item, []);
    }
}

internal static class FileTree
{
    // Resolve the actual container hit by the pointer. SelectionChanged alone misses repeat clicks,
    // and Tapped may already have been handled by the item or a child of the item.
    public static void Connect<T>(ListBox list, Func<T, int> depth, Func<T, bool> folder, Func<T, bool> closed,
        Func<T, Task> open, Func<T, Task>? doubleClick = null, bool pinOnEnter = false) where T : class
    {
        T? pressed = null;
        Point start = default;
        int clicks = 0;
        T? Hit(object? source)
        {
            if (source is not Visual visual || visual.FindAncestorOfType<Button>(true) != null ||
                visual.FindAncestorOfType<CheckBox>(true) != null) return null;
            return visual.FindAncestorOfType<ListBoxItem>(true)?.Content as T;
        }
        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressed = null;
            if (!e.GetCurrentPoint(list).Properties.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None) return;
            start = e.GetPosition(list);
            pressed = Hit(e.Source);
            clicks = e.ClickCount;
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerReleasedEvent, async (_, e) =>
        {
            var row = pressed;
            pressed = null;
            var distance = e.GetPosition(list) - start;
            if (row == null || e.InitialPressMouseButton != MouseButton.Left ||
                Math.Abs(distance.X) > 6 || Math.Abs(distance.Y) > 6 || !list.Items.Contains(row)) return;
            if (clicks == 2 && folder(row)) return;
            await Guard(() => clicks == 2 && doubleClick != null ? doubleClick(row) : open(row), TopLevel.GetTopLevel(list) as Window);
        }, RoutingStrategies.Tunnel, true);

        list.AddHandler(InputElement.KeyDownEvent, async (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right or Key.Enter) ||
                list.SelectedItem is not T row) return;
            e.Handled = true;
            if (e.Key == Key.Enter || folder(row) && closed(row) == (e.Key == Key.Right))
            {
                await Guard(() => pinOnEnter && !folder(row) && doubleClick != null ? doubleClick(row) : open(row),
                    TopLevel.GetTopLevel(list) as Window);
                return;
            }
            int index = list.SelectedIndex;
            if (e.Key == Key.Left)
            {
                while (--index >= 0 && list.Items[index] is T parent && depth(parent) >= depth(row)) { }
            }
            else if (folder(row) && index + 1 < list.ItemCount && list.Items[index + 1] is T child && depth(child) > depth(row)) index++;
            if (index < 0 || index >= list.ItemCount) return;
            list.SelectedIndex = index;
            list.ScrollIntoView(index);
            list.ContainerFromIndex(index)?.Focus();
        }, RoutingStrategies.Tunnel, true);
    }

    public static Control Folder(string title, bool closed, int depth, string path)
    {
        var label = Label(title, Ink, 13);
        var line = Columns("16,21,*", FileIcon.Chevron(closed), FileIcon.Folder(closed), label);
        line.Margin = new(Indent(depth), 0, 0, 0);
        line.Height = 26;
        return Tip(line, path);
    }

    public static double Indent(int depth) => 3 + Math.Min(depth, 10) * 14;

    public static Control Leaf(string path, ChangeKind kind, int depth, bool module = false, bool conflict = false,
        string? detail = null)
    {
        var (letter, color) = conflict ? ("!", Red) : kind switch
        {
            ChangeKind.Untracked => ("U", Green),
            ChangeKind.Added => ("A", Green),
            ChangeKind.Deleted => ("D", Red),
            ChangeKind.Copied => ("C", Green),
            ChangeKind.Renamed => ("R", Jade),
            ChangeKind.TypeChanged => ("T", Yellow),
            _ => ("M", Yellow),
        };
        var name = Label(System.IO.Path.GetFileName(path), conflict ? Red : Ink, 13);
        if (kind == ChangeKind.Deleted) name.TextDecorations = TextDecorations.Strikethrough;
        var code = Label(letter, color, 11.5, true);
        code.HorizontalAlignment = H.Center;
        Control content = name;
        if (module) content = Columns("*,Auto", name, Pad(Label(T("子模块", "Submodule"), Jade, 11), 5, 1, Hover));
        else if (!string.IsNullOrWhiteSpace(detail)) content = Columns("Auto,*", name, Pad(Label(detail, Dim, 11), 6, 0));
        var line = Columns("21,*,23", FileIcon.For(path, module), content, code);
        line.Height = 26;
        line.Margin = new(Indent(depth) + 16, 0, 0, 0);
        return Tip(line, path);
    }
}
