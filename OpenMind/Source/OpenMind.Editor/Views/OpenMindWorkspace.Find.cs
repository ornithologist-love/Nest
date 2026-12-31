using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenMind.MindView;

namespace OpenMind.Views;

public partial class OpenMindWorkspace
{
    private readonly List<MindMapNode> _findPath = [];
    private MindMapNode? _findResult;

    private bool HandleFindKey(KeyEventArgs e)
    {
        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            OpenFind();
        else if (e.Key == Key.F3 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
        {
            if (!FindBar.IsVisible) OpenFind();
            FindTopic(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
        }
        else if (FindBar.IsVisible && e.Key == Key.Escape)
            CloseFind(this, e);
        else if (FindBox.IsFocused)
        {
            if (e.Key == Key.Enter) FindTopic(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1);
            else return true; // Let the search box handle text editing and undo.
        }
        else return false;
        e.Handled = true;
        return true;
    }

    private void OpenFind()
    {
        TopicInspector.Close(animate: false);
        FindBar.IsVisible = true;
        FindBox.Focus();
        FindBox.SelectAll();
        FindTopic(0);
    }

    private void FindPrevious(object? sender, RoutedEventArgs e) => FindTopic(-1);
    private void FindNext(object? sender, RoutedEventArgs e) => FindTopic(1);

    private void FindTopic(int step)
    {
        if (!FindBar.IsVisible || _viewModel is not { } vm) return;
        var text = FindBox.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            FindCount.Text = "";
            RestoreFindPath();
            return;
        }

        var matches = vm.FlattenNodes().Where(node =>
            node.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
            || node.Note.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
        {
            FindCount.Text = "0/0";
            RestoreFindPath();
            return;
        }

        var current = _findResult == null ? -1 : matches.IndexOf(_findResult);
        var position = step == 0 || current < 0 ? 0 : (current + step + matches.Count) % matches.Count;
        FindCount.Text = $"{position + 1}/{matches.Count}";
        var match = matches[position];
        RestoreFindPath();
        _findResult = match;
        // Temporarily expand the deepest branches first to avoid repeatedly redrawing nested collapsed branches.
        bool Reveal(MindMapNode node)
        {
            if (node == match) return true;
            if (!node.Children.Any(Reveal)) return false;
            if (node.IsCollapsed)
            {
                _findPath.Add(node);
                node.ExpandForFind(true);
            }
            return true;
        }
        Reveal(vm.Root);
        vm.SelectNodes([match]);
        Dispatcher.UIThread.Post(() =>
        {
            if (_findResult == match && vm.SelectedNode == match) MindMap.CenterNode(match);
        }, DispatcherPriority.Loaded);
    }

    private void RestoreFindPath()
    {
        if (_findPath.Count > 0 && _viewModel is { } vm && vm.SelectedNode == _findResult)
            vm.SelectNodes([_findPath[^1]]);
        for (var i = _findPath.Count - 1; i >= 0; i--) _findPath[i].ExpandForFind(false);
        _findPath.Clear();
        _findResult = null;
    }

    private void EndFind()
    {
        RestoreFindPath();
        FindBar.IsVisible = false;
    }

    private void CloseFind(object? sender, RoutedEventArgs e)
    {
        EndFind();
        if (_viewModel is { } vm) FocusTopics(vm, null);
    }
}
