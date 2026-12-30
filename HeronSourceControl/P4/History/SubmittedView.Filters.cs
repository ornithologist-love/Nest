using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView
{
    // Keep one search while inspecting individual CLs. No need to fetch
    // hundreds of previously scanned descriptions again when returning.
    sealed record SearchResults(string Directory, string Author, string Client, string Words, string FileName, P4SubmissionRange? Range,
        P4Submission[] Rows, int Depth, int? Before, HashSet<int> Changes, string Filter, P4HistoryRevision[] Files,
        bool FocusFiles, bool ShowVersions, bool Updates);
    SearchResults? returnTo;
    P4SubmissionRange? range;
    bool direct;

    async Task CompareSubmittedAsync(P4HistoryRevision file, bool withLocal)
    {
        if (request != null || workspace is not { } ws || file.IsPurged || file.Change != detail?.Header.Change ||
            TopLevel.GetTopLevel(this) is not Window owner) return;

        await P4RevisionPreview.ShowAsync(owner, ws, file, withLocal);
    }

    void SaveResults()
    {
        if (direct) return;
        direct = true;
        if (previousWorkspace == workspace && directory.Length > 0)
            returnTo = new(directory, user, client, words, fileName, range, items.ToArray(), loadedChanges, before,
                SelectedChanges().Select(c => c.Change).ToHashSet(), FileFilter.Text ?? "", SelectedFiles(),
                ChangedFiles.IsKeyboardFocusWithin || FileFilter.IsKeyboardFocusWithin, showVersions, OnlyUpdates);
        range = null;
        UpdateFilters();
    }

    void UpdateFilters()
    {
        Scope.Text = directory;
        AllFolders.IsEnabled = workspace != null && !P4ChangelistSource.LocalPaths.Equals(Path.TrimEndingDirectorySeparator(workspace.Root), directory);
        ScopeLabel.IsVisible = returnTo == null;
        ReturnResults.IsVisible = returnTo != null;
        RangeText.Text = range?.Label ?? Tr("history.dateOrClRange");
        ToolTip.SetTip(RangeButton, range?.Label ?? Tr("history.rangeTooltip"));
    }

    void OnShowWholeChange(object? sender, RoutedEventArgs e)
    {
        if (!DetailReady || detail is not { WholeFileCount: not null } current) return;
        var depot = SelectedFiles() is [var file] ? file.Version.DepotPath : null;
        _ = OpenWholeChangeAsync(current.Header.Change, depot);
    }

    Task OpenWholeChangeAsync(int number, string? depot, P4SubmissionDetails? resolved = null)
    {
        SaveResults();
        FileFilter.Clear();
        ChangeNumber.Text = number.ToString(CultureInfo.InvariantCulture);
        return ReadNumberAsync(number, depot, resolved: resolved);
    }

    void OnReturn(object? sender, RoutedEventArgs e)
    {
        if (returnTo is not { } saved || workspace == null) return;
        _ = RunAsync(Tr("history.returningResults"), async (ws, token) =>
        {
            direct = false;
            returnTo = null;
            ClearDetail();
            directory = saved.Directory;
            Author.Text = user = saved.Author;
            ClientFilter.Text = client = saved.Client;
            Description.Text = words = saved.Words;
            SearchFileName.Text = fileName = saved.FileName;
            ChangeNumber.Text = "";
            FileFilter.Text = saved.Filter;
            range = saved.Range;
            showVersions = saved.ShowVersions;
            UpdatesOnly.IsChecked = saved.Updates;
            UpdateFilters();
            before = saved.Before;
            loadedChanges = saved.Depth;
            items.Clear();
            items.AddRange(saved.Rows);
            SetList(saved.Changes);
            var canFocus = CaptureResultFocus();
            if (SelectedChanges() is [var row])
                await LoadChangeAsync(ws, row.Change, token, saved.Files);
            token.ThrowIfCancellationRequested();
            if (canFocus()) FocusList(saved.FocusFiles);
            Result.Text = Tr("history.returnedResults", items.Count);
        });
    }

    async void OnRange(object? sender, RoutedEventArgs e)
    {
        if (workspace is not { } ws || TopLevel.GetTopLevel(this) is not Window owner) return;
        var kind = new ComboBox { Name = "RangeKind", ItemsSource = new[] { Tr("history.submitDate"), Tr("history.clNumber") },
            SelectedIndex = range is { ByDate: false } ? 1 : 0, MinWidth = 128 };
        var first = new TextBox { Name = "RangeFrom", Text = range?.First, MinWidth = 145 };
        var last = new TextBox { Name = "RangeThrough", Text = range?.Last, MinWidth = 145 };
        var controls = Line(kind, first, new TextBlock { Text = Tr("history.to"), VerticalAlignment = VerticalAlignment.Center }, last);
        var hint = Note("");
        var presets = Line();
        foreach (var (title, start, end) in new[] { (Tr("history.today"), 0, 0), (Tr("history.yesterday"), -1, -1), (Tr("history.last7Days"), -6, 0), (Tr("history.last30Days"), -29, 0) })
        {
            var button = Button(title);
            button.Click += (_, _) =>
            {
                var today = DateOnly.FromDateTime(DateTime.Today);
                first.Text = today.AddDays(start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                last.Text = today.AddDays(end).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            };
            presets.Children.Add(button);
        }

        var cancel = Button(Tr("common.cancel"));
        var clear = Button(Tr("history.noRange"));
        var apply = Button(Tr("history.searchRange"), true);
        var actions = Line(cancel, clear, apply);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(18), Children = { controls, presets, hint } };
        var panel = new Grid { RowDefinitions = new("*,Auto"), Children = { stack, actions } };
        actions.Margin = new Thickness(18, 4, 18, 16);
        Grid.SetRow(actions, 1);
        var dialog = Dialog(Tr("history.filterSubmitted"), panel, 560, 256);
        dialog.MinHeight = 256;
        dialog.MinWidth = 536;

        P4SubmissionRange? candidate = null;
        void Validate()
        {
            var date = kind.SelectedIndex == 0;
            var a = first.Text?.Trim() ?? "";
            var b = string.IsNullOrWhiteSpace(last.Text) ? a : last.Text.Trim();
            candidate = null;
            presets.IsVisible = date;
            first.PlaceholderText = date ? "yyyy-MM-dd" : Tr("history.startCl");
            last.PlaceholderText = Tr("history.emptyForOne");
            hint.Text = date ? Tr("history.dateHint") : Tr("history.clRangeHint");
            try
            {
                if (a.Length == 0) return;
                if (date)
                {
                    if (!DateOnly.TryParseExact(a, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lo) ||
                        !DateOnly.TryParseExact(b, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var hi))
                        throw new ArgumentException(Tr("history.dateFormat"));
                    candidate = new(lo, hi);
                }
                else
                {
                    if (!P4Submission.TryNumber(a, out var lo) || !P4Submission.TryNumber(b, out var hi))
                        throw new ArgumentException(Tr("history.positiveCl"));
                    candidate = new(lo, hi);
                }
            }
            catch (ArgumentException error) { hint.Text = error.Message; }
            finally { apply.IsEnabled = candidate != null; }
        }
        kind.SelectionChanged += (_, _) => { first.Clear(); last.Clear(); Validate(); first.Focus(); };
        first.TextChanged += (_, _) => Validate();
        last.TextChanged += (_, _) => Validate();
        Validate();
        dialog.Opened += (_, _) => { first.Focus(); first.SelectAll(); };
        dialog.KeyDown += (_, key) =>
        {
            if (key.Key == Key.Enter && key.Source is TextBox && apply.IsEnabled) dialog.Close(true);
        };
        clear.Click += (_, _) => { candidate = null; dialog.Close(true); };
        apply.Click += (_, _) => dialog.Close(true);
        if (await ShowAsync<bool>(owner, dialog, cancel, CancellationToken.None) != true || workspace != ws) return;
        range = candidate;
        await SearchAsync(false);
    }
}
