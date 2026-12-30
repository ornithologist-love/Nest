using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView
{
    internal event Action<P4AssetRevision, P4AssetRevision>? CompareRequested;

    sealed record RevisionPair(P4AssetRevision Older, P4AssetRevision Newer)
    {
        public string Label => $"{DisplayPath(Older.DepotPath)}   #{Older.Revision} → #{Newer.Revision}";
    }

    static bool MatchesFile(P4HistoryRevision file, string query) =>
        query.Length == 0 || MatchesPath(file.Version.Spec, query) ||
        file.Action.Contains(query, StringComparison.OrdinalIgnoreCase) || file.ActionLabel.Contains(query, StringComparison.OrdinalIgnoreCase);

    void CompareChanges(P4Submission[] changes)
    {
        if (request != null || CompareRequested == null || changes.Length != 2) return;
        var first = Math.Min(changes[0].Change, changes[1].Change);
        var last = Math.Max(changes[0].Change, changes[1].Change);
        var query = FileQuery;
        bool Current() => SelectedChanges() is [var a, var b] && Math.Min(a.Change, b.Change) == first &&
            Math.Max(a.Change, b.Change) == last && query == FileQuery;
        if (first == last || !Current()) return;

        _ = RunAsync(Tr("history.findingSharedFile", first, last), async (ws, token) =>
        {
            var older = await ReadSubmissionInScopeAsync(ws, first, directory, fileName, token);
            token.ThrowIfCancellationRequested();
            var newer = await ReadSubmissionInScopeAsync(ws, last, directory, fileName, token);
            token.ThrowIfCancellationRequested();
            if (older.Header.Change != first || newer.Header.Change != last)
                throw new IOException(Tr("history.changeNumberChanged"));

            // Compare the exact versions from each describe. Display names, the local
            // mapping, and the latest revision cannot establish a file's identity.
            var common = older.Files.Join(newer.Files, a => a.Version.DepotPath, b => b.Version.DepotPath,
                (a, b) => (Older: a, Newer: b), StringComparer.Ordinal).ToArray();
            if (common.Length == 0)
            {
                Result.Text = Tr("history.noSharedPath", first, last);
                return;
            }
            var matches = common.Where(p => MatchesFile(p.Older, query) && MatchesFile(p.Newer, query)).ToArray();
            var pairs = matches.Where(p => p.Older.Version.Revision < p.Newer.Version.Revision &&
                    !p.Older.IsAbsent && !p.Newer.IsAbsent && CanDiffSubmitted(p.Older) && CanDiffSubmitted(p.Newer))
                .Select(p => new RevisionPair(p.Older.Version, p.Newer.Version))
                .OrderBy(p => p.Older.DepotPath, StringComparer.Ordinal).ToArray();
            if (pairs.Length == 0)
            {
                Result.Text = matches.Length == 0 ? Tr("history.sharedFiltered") :
                    Tr("history.noComparableShared");
                return;
            }
            var pair = pairs.Length == 1 ? pairs[0] :
                await ChoosePairAsync(first, last, pairs, token);
            token.ThrowIfCancellationRequested();
            if (!Current() || ws != workspace) return;
            if (pair == null) { Result.Text = Tr("history.compareCancelled"); return; }
            Result.Text = $"CL {first} → CL {last} · {pair.Label}";
            CompareRequested?.Invoke(pair.Older, pair.Newer);
        });
    }

    async Task<RevisionPair?> ChoosePairAsync(int first, int last, RevisionPair[] pairs, CancellationToken token)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return null;
        var query = new TextBox { Name = "PairSearch", PlaceholderText = Tr("history.searchShared") };
        var list = new ListBox
        {
            Name = "PairFiles", Focusable = true,
            ItemTemplate = new FuncDataTemplate<RevisionPair>((row, _) =>
            {
                if (row == null) return null;
                var label = new TextBlock { Text = row.Label, TextTrimming = TextTrimming.PrefixCharacterEllipsis };
                ToolTip.SetTip(label, row.Label);
                return label;
            }),
        };
        AutomationProperties.SetName(list, Tr("history.sharedFiles"));
        var count = P4FileReview.Note("");
        var cancel = P4FileReview.Button(Tr("common.cancel"));
        var compare = P4FileReview.Button(Tr("common.compare"), true);
        var buttons = P4FileReview.Line(cancel, compare);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new Grid
        {
            Margin = new Thickness(16), RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 8,
            Children = { query, list, count, buttons },
        };
        for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
        var dialog = P4FileReview.Dialog(Tr("history.compareTwoChanges", first, last), panel, 660, 420);
        void Filter()
        {
            var text = query.Text?.Trim() ?? "";
            var selected = list.SelectedItem as RevisionPair;
            var matches = text.Length == 0 ? pairs : pairs.Where(p => MatchesPath(p.Older.DepotPath, text)).ToArray();
            list.ItemsSource = matches;
            list.SelectedItem = selected != null && matches.Contains(selected) ? selected : matches.FirstOrDefault();
            if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
            compare.IsEnabled = list.SelectedItem != null;
            count.Text = list.ItemCount == 0 ? Tr("history.noMatchingFiles") : Tr("history.comparableCount", list.ItemCount, pairs.Length);
        }
        void Accept()
        {
            if (list.SelectedItem is RevisionPair pair) dialog.Close(pair);
        }
        query.TextChanged += (_, _) => Filter();
        list.DoubleTapped += (_, e) => { if (P4ListMenu.IsRow(e)) Accept(); };
        compare.Click += (_, _) => Accept();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (query.IsKeyboardFocusWithin || list.IsKeyboardFocusWithin))
            {
                e.Handled = true;
                Accept();
            }
            if (e.Key == Key.Down && query.IsKeyboardFocusWithin && list.SelectedIndex >= 0)
            {
                e.Handled = true;
                P4ListMenu.FocusSelection(list);
            }
        };
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) query.Focus(); });
        Filter();
        return await P4FileReview.ShowAsync<RevisionPair>(owner, dialog, cancel, token);
    }
}
