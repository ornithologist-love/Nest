using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

// A mouse gesture within a single list. It never starts a platform file drag.
internal static class P4PairDrag
{
    private static readonly ConditionalWeakTable<ListBox, Action> active = new();

    internal static bool HandleKey(KeyEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBox>(includeSelf: true) is not { } list ||
            !active.TryGetValue(list, out var cancel)) return false;
        e.Handled = true;
        if (e.Key == Key.Escape) cancel();
        return true;
    }

    internal static void Attach<T>(ListBox list, Func<T, T, string?> describe, Action<T, T> compare) where T : class
    {
        IPointer? pointer = null;
        Window? owner = null;
        T? source = null, highlighted = null;
        Point origin = default, point = default;
        int sourceIndex = -1, direction = 0;
        bool started = false;
        var timer = new DispatcherTimer();
        ScrollViewer? scroll = null;
        ListBoxItem? marked = null;
        IDisposable? outline = null;
        var hint = new TextBlock { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right, Padding = new(7, 1), Background = Brushes.MidnightBlue };
        var marker = new Border { IsHitTestVisible = false, BorderBrush = Brushes.DodgerBlue,
            BorderThickness = new(2), Child = hint };

        bool Current() => source != null && list.IsEffectivelyEnabled && list.IsEffectivelyVisible &&
            sourceIndex >= 0 && sourceIndex < list.ItemCount && ReferenceEquals(list.Items[sourceIndex], source);

        void Cancel()
        {
            if (pointer == null) return;
            var previous = pointer;
            pointer = null;
            if (owner != null) owner.Deactivated -= OnDeactivate;
            if (scroll != null) scroll.ScrollChanged -= OnScroll;
            owner = null;
            scroll = null;
            timer.Stop();
            direction = 0;
            source = highlighted = null;
            marked = null;
            outline?.Dispose();
            outline = null;
            if (!started) return;
            started = false;
            active.Remove(list);
            if (previous.Captured == list) previous.Capture(null);
        }

        ListBoxItem? Target()
        {
            if (!new Rect(list.Bounds.Size).Contains(point)) return null;
            var row = (list.InputHitTest(point) as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            return row?.FindAncestorOfType<ListBox>() == list ? row : null;
        }

        // A picture tile is itself an item. Other lists use generated containers.
        T? Row(ListBoxItem? item) => item as T ?? item?.DataContext as T;

        void Highlight()
        {
            var item = Target();
            var label = source != null && Row(item) is T target && !ReferenceEquals(source, target)
                ? describe(source, target) : null;
            if (label == null) item = null;
            else hint.Text = Tr("controls.dropHint", label);
            highlighted = Row(item);
            if (item == marked) return;
            outline?.Dispose();
            marked = item;
            outline = item?.SetValue(AdornerLayer.AdornerProperty, marker, BindingPriority.Animation);
        }

        void OnDeactivate(object? sender, EventArgs e) => Cancel();
        void OnScroll(object? sender, ScrollChangedEventArgs e)
        {
            if (started) Highlight();
        }

        list.AddHandler(InputElement.KeyDownEvent, (_, e) => HandleKey(e), RoutingStrategies.Tunnel);
        list.DetachedFromVisualTree += (_, _) => Cancel();
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) => Cancel();
        list.PointerCaptureLost += (_, e) => { if (started && e.Pointer == pointer && e.Pointer.Captured != list) Cancel(); };
        list.PropertyChanged += (_, e) =>
        {
            if (pointer != null && (e.Property == ItemsControl.ItemsSourceProperty ||
                !list.IsEffectivelyEnabled || !list.IsEffectivelyVisible || started && !list.IsKeyboardFocusWithin)) Cancel();
        };

        list.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            Cancel();
            if (e.Handled || e.Pointer.Type != PointerType.Mouse || e.ClickCount != 1 ||
                e.KeyModifiers != KeyModifiers.None || e.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
                e.Source is not Visual hit || hit.FindAncestorOfType<Button>(includeSelf: true) != null ||
                hit.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not { } item || Row(item) is not T row ||
                item.FindAncestorOfType<ListBox>() != list) return;
            pointer = e.Pointer;
            source = row;
            sourceIndex = list.IndexFromContainer(item);
            origin = e.GetPosition(list);
            owner = TopLevel.GetTopLevel(list) as Window;
            if (owner != null) owner.Deactivated += OnDeactivate;
            // Let the native list handle selection and double-click until the pointer really moves.
        }, RoutingStrategies.Tunnel);

        list.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            if (!Current() || !e.Properties.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None) { Cancel(); return; }
            point = e.GetPosition(list);
            if (!started)
            {
                if (Math.Abs(point.X - origin.X) < 6 && Math.Abs(point.Y - origin.Y) < 6) return;
                list.Focus();
                e.Pointer.Capture(list);
                if (pointer != e.Pointer || e.Pointer.Captured != list) { Cancel(); return; }
                started = true;
                active.Add(list, Cancel);
                scroll = list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
                if (scroll != null) scroll.ScrollChanged += OnScroll;
            }
            e.Handled = true;
            Highlight();
            var size = list.Bounds.Size;
            var next = scroll == null || !new Rect(size).Contains(point) ? 0 :
                point.Y < 22 ? -1 : point.Y > size.Height - 22 ? 1 : 0;
            if (next == direction) return;
            direction = next;
            timer.Stop();
            if (direction == 0) return;
            timer.Interval = TimeSpan.FromMilliseconds(280);
            timer.Start();
        }, RoutingStrategies.Tunnel);

        timer.Tick += (_, _) =>
        {
            if (!started || scroll == null || !Current()) { Cancel(); return; }
            timer.Interval = TimeSpan.FromMilliseconds(70);
            var before = scroll.Offset;
            if (direction < 0) scroll.LineUp();
            else scroll.LineDown();
            if (before == scroll.Offset) timer.Stop();
        };

        list.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.Pointer != pointer) return;
            point = e.GetPosition(list);
            var from = source;
            // A scroll can recycle the target container before its next paint.
            var to = highlighted;
            var valid = started && e.InitialPressMouseButton == MouseButton.Left && e.KeyModifiers == KeyModifiers.None &&
                Current() && marked != null && Target() == marked && ReferenceEquals(Row(marked), to);
            if (started) e.Handled = true;
            Cancel();
            if (!valid || from == null || to == null || ReferenceEquals(from, to) || describe(from, to) == null) return;
            P4ListMenu.RestoreSelection<T>(list, row => ReferenceEquals(row, from) || ReferenceEquals(row, to));
            if (list.SelectedItems is { Count: 2 } selected &&
                selected.Cast<object>().All(row => ReferenceEquals(row, from) || ReferenceEquals(row, to)) &&
                describe(from, to) != null) compare(from, to);
        }, RoutingStrategies.Tunnel);
    }
}
