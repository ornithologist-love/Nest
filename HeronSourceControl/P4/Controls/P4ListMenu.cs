using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

// A gesture belongs to its list, never to the window or a text field next to it.
// Rebuild from the current selection for both keyboard and pointer invocation.
internal sealed class P4ListMenu
{
    internal const KeyModifiers CtrlShift = KeyModifiers.Control | KeyModifiers.Shift;
    readonly ItemsControl? menu;
    readonly KeyEventArgs? key;
    Action? matched;
    bool separator;

    P4ListMenu(ItemsControl menu) => this.menu = menu;
    P4ListMenu(KeyEventArgs key) => this.key = key;

    internal static void Attach(ListBox list, Action<P4ListMenu> build)
    {
        list.Focusable = true;
        var popup = list.ContextMenu = new ContextMenu();
        popup.Opening += (_, e) =>
        {
            popup.Items.Clear();
            build(new(popup));
            e.Cancel = popup.Items.Count == 0;
        };
        list.SelectionChanged += (_, _) =>
        {
            if (popup.IsOpen) popup.Close();
        };
        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(list).Properties.IsRightButtonPressed) return;
            var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            if (item == null || !item.IsSelected) list.SelectedIndex = item == null ? -1 : list.IndexFromContainer(item);
            item?.Focus();
        }, RoutingStrategies.Tunnel);
        list.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || popup.IsOpen) return;
            if ((e.KeyModifiers, e.Key) is (KeyModifiers.None, Key.Apps) or (KeyModifiers.Shift, Key.F10))
            {
                OpenSelection(list);
                e.Handled = true;
                return;
            }
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is not (Key.Enter or Key.Delete or Key.F2 or Key.F5)) return;
            var actions = new P4ListMenu(e);
            build(actions);
            if (actions.matched == null) return;
            e.Handled = true;
            actions.matched();
        }, RoutingStrategies.Tunnel);
    }

    internal static string TimelineLabel(string path) =>
        P4ChangelistSource.HasPictureHistory(path) ? Tr("common.imageTimeline") : Tr("controls.timelineAuthors");

    internal void Group() => separator = true;

    internal void Submenu(string label, Action<P4ListMenu> build)
    {
        // Keyboard lookup follows the same availability checks without creating a popup.
        if (key != null) { build(this); return; }
        var parent = new MenuItem { Header = label, MinHeight = 28, Padding = new Thickness(10, 4) };
        build(new(parent));
        if (parent.ItemCount > 0) Append(parent);
    }

    private void Append(MenuItem item)
    {
        if (separator && menu!.Items.Count > 0) menu.Items.Add(new Separator());
        separator = false;
        menu!.Items.Add(item);
    }

    // ContextMenu.Open() skips Opening. Request from the actual row so the
    // same current-selection checks and menu population run as on right-click.
    internal static void OpenSelection(ListBox list)
    {
        var target = list.SelectedIndex >= 0 ? list.ContainerFromIndex(list.SelectedIndex) ?? list : list;
        target.RaiseEvent(new ContextRequestedEventArgs());
    }

    internal void Add(string label, Action invoke, Key shortcut = Key.None, KeyModifiers modifiers = KeyModifiers.Control,
        bool enabled = true)
    {
        if (key != null)
        {
            if (enabled && shortcut != Key.None && key.Key == shortcut && key.KeyModifiers == modifiers) matched = invoke;
            return;
        }
        var item = new MenuItem { Header = label, IsEnabled = enabled, MinHeight = 28, Padding = new Thickness(10, 4) };
        if (shortcut != Key.None) item.InputGesture = new KeyGesture(shortcut, modifiers);
        item.Click += (_, _) => invoke();
        Append(item);
    }

    internal static bool IsRow(TappedEventArgs e) =>
        (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null;

    // Use indexes and one notification. Selecting each item by value performs a
    // linear search and recomputes action availability for every selected file.
    internal static void RestoreSelection<T>(ListBox list, Func<T, bool> keep) =>
        SelectRows(list, keep, 0, list.ItemCount - 1);

    internal static void SelectRows<T>(ListBox list, Func<T, bool> keep, int first, int last,
        bool additive = false, int? anchor = null)
    {
        var selection = list.Selection;
        selection.BeginBatchUpdate();
        try
        {
            if (!additive) selection.Clear();
            var start = -1;
            for (var i = first; i <= last; i++)
            {
                if (list.Items[i] is T item && keep(item))
                {
                    if (start < 0) start = i;
                }
                else if (start >= 0)
                {
                    selection.SelectRange(start, i - 1);
                    start = -1;
                }
            }
            if (start >= 0) selection.SelectRange(start, last);
            if (anchor.HasValue) selection.AnchorIndex = anchor.Value;
        }
        finally { selection.EndBatchUpdate(); }
    }

    internal static void FocusSelection(ListBox list)
    {
        if (list.SelectedItem is { } selected) list.ScrollIntoView(selected);
        list.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (list.IsEffectivelyVisible && list.IsKeyboardFocusWithin && list.SelectedIndex >= 0)
                list.ContainerFromIndex(list.SelectedIndex)?.Focus();
        }, DispatcherPriority.Loaded);
    }

    internal static async Task CopyAsync(Control owner, string value, Action<string> report)
    {
        try
        {
            if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard || string.IsNullOrEmpty(value)) return;
            await clipboard.SetTextAsync(value);
            report(Tr("controls.copied"));
        }
        catch (Exception error) { report(error.GetBaseException().Message); }
    }
}
