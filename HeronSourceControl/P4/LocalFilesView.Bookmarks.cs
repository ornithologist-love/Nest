using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    internal P4Bookmark[] Bookmarks { get; set; } = [];
    internal event Action? BookmarksChanged;

    IEnumerable<P4Bookmark> CurrentBookmarks(P4WorkspaceRecord ws) =>
        Bookmarks.Where(b => b is { RelativePath.Length: > 0, Label.Length: > 0, Slot: >= 0 and <= 9 } &&
            !Path.IsPathRooted(b.RelativePath) && b.Matches(ws));

    P4Bookmark? FindBookmark(P4WorkspaceRecord ws, string path) => CurrentBookmarks(ws).FirstOrDefault(b =>
        P4ChangelistSource.LocalPaths.Equals(b.RelativePath, Relative(ws, path)));

    void InitializeBookmarks()
    {
        var menu = BookmarkButton.ContextMenu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.Opening += (_, e) =>
        {
            menu.Items.Clear();
            if (Busy || workspace is not { } ws) { e.Cancel = true; return; }
            MenuItem Item(string header, Action action)
            {
                var item = new MenuItem { Header = header };
                item.Click += (_, _) => Dispatcher.UIThread.Post(() =>
                {
                    if (!disposed && !Busy && workspace == ws) action();
                });
                return item;
            }
            var edit = new MenuItem { Header = "编辑或移除书签" };
            foreach (var mark in CurrentBookmarks(ws).OrderBy(b => b.Slot == 0 ? 10 : b.Slot).ThenBy(b => b.Label))
            {
                var item = Item(mark.Label, () => JumpToBookmark(ws, mark));
                ToolTip.SetTip(item, mark.RelativePath);
                if (mark.Slot != 0) item.InputGesture = new KeyGesture(Key.D0 + mark.Slot, P4ListMenu.CtrlShift);
                menu.Items.Add(item);
                edit.Items.Add(Item(mark.Label, () => EditBookmark(ws, mark.RelativePath, mark)));
            }
            if (menu.Items.Count != 0) menu.Items.Add(new Separator());
            void Add(string path, string target)
            {
                var old = FindBookmark(ws, path);
                menu.Items.Add(Item(old == null ? $"为{target}添加书签…" : $"编辑{target}书签…",
                    () => EditBookmark(ws, Relative(ws, path), old)));
            }
            if (Selected() is [var one]) Add(one.Path, one.IsFolder ? "所选文件夹" : "所选文件");
            Add(folder, "当前目录");
            if (edit.Items.Count != 0) menu.Items.Add(edit);
        };
    }

    void OnBookmarks(object? sender, RoutedEventArgs e) => BookmarkButton.RaiseEvent(new ContextRequestedEventArgs());

    void AddBookmarkItem(P4ListMenu menu, string path)
    {
        if (workspace is not { } ws) return;
        var found = FindBookmark(ws, path);
        menu.Add(found == null ? "添加书签…" : "编辑书签…", () => EditBookmark(ws, Relative(ws, path), found));
    }

    bool BookmarkShortcut(KeyEventArgs e)
    {
        if (workspace is not { } ws) return false;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.B)
        {
            OnBookmarks(null, e);
            return true;
        }
        if (e.KeyModifiers != P4ListMenu.CtrlShift || e.Key is < Key.D1 or > Key.D9) return false;
        var mark = CurrentBookmarks(ws).FirstOrDefault(b => b.Slot == e.Key - Key.D0);
        if (mark == null) return false;
        JumpToBookmark(ws, mark);
        return true;
    }

    void JumpToBookmark(P4WorkspaceRecord ws, P4Bookmark mark)
    {
        Location.Focus();
        Location.Text = mark.RelativePath;
        _ = OpenAddressAsync(ws, mark.RelativePath);
    }

    async void EditBookmark(P4WorkspaceRecord ws, string relative, P4Bookmark? old)
    {
        if (workspace != ws || Busy) return;
        var others = CurrentBookmarks(ws).Where(b => b != old).ToArray();
        var slots = Enumerable.Range(0, 10).Where(i => i == 0 || others.All(b => b.Slot != i)).ToArray();
        var name = new TextBox { Name = "BookmarkName", MaxLength = 80, MinWidth = 282,
            Text = old?.Label ?? (relative == "." ? ws.Name : Path.GetFileName(relative)) };
        var shortcut = new ComboBox
        {
            Name = "BookmarkKey", MinWidth = 148,
            ItemsSource = slots.Select(i => i == 0 ? "无快捷键" : $"Ctrl+Shift+{i}").ToArray(),
            SelectedIndex = old != null ? Array.IndexOf(slots, old.Slot) : Math.Min(1, slots.Length - 1)
        };
        var save = Button("保存书签", true);
        var remove = Button("移除书签");
        remove.IsVisible = old != null;
        var cancel = Button("取消");
        var buttons = Line(remove, cancel, save);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var warning = Note("");
        var fields = new StackPanel { Spacing = 10, Children =
        {
            Note($"当前工作区   {ws.Name}"), Note(relative), Line(name, shortcut), warning,
        } };
        var panel = new Grid { RowDefinitions = new("*,Auto"), Margin = new Thickness(18) };
        panel.Children.Add(new ScrollViewer { Content = fields });
        Grid.SetRow(buttons, 1);
        panel.Children.Add(buttons);
        var dialog = Dialog(old == null ? "添加书签" : "编辑书签", panel, 552, 246);
        void Validate()
        {
            var text = name.Text?.Trim() ?? "";
            var duplicate = others.Any(b => string.Equals(text, b.Label, StringComparison.OrdinalIgnoreCase));
            save.IsEnabled = text.Length > 0 && !duplicate && shortcut.SelectedIndex >= 0;
            warning.Text = duplicate ? "当前工作区已有同名书签，请换个名字。" : "书签保存在本机。移除书签不会删除文件。";
        }
        name.TextChanged += (_, _) => Validate();
        shortcut.SelectionChanged += (_, _) => Validate();
        Validate();
        remove.Click += (_, _) => dialog.Close("remove");
        save.Click += (_, _) => dialog.Close("save");
        dialog.KeyDown += (_, key) =>
        {
            if (key.Key == Key.Enter && name.IsKeyboardFocusWithin && save.IsEnabled) dialog.Close("save");
        };
        dialog.Opened += (_, _) => { name.Focus(); name.SelectAll(); };
        var action = await ShowAsync<string>(Owner, dialog, cancel, CancellationToken.None);
        if (disposed || ws != workspace || action == null) return;
        var next = Bookmarks.Where(b => b != old).ToList();
        if (action == "save")
            next.Add(new(ws.P4Port, string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User,
                ws.Name, relative, name.Text!.Trim(), slots[shortcut.SelectedIndex]));
        Bookmarks = next.ToArray();
        BookmarksChanged?.Invoke();
        SetMessage(action == "save" ? $"已保存书签 · {name.Text!.Trim()}" : "已移除书签，文件未改变。");
    }
}
