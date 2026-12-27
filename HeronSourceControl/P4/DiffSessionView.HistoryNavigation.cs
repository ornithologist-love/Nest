using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class DiffSessionView
{
    private ComboBox? pinnedHistorySide;
    private bool aligningHistoryPair;

    private void OnHistoryExtra(object? sender, RoutedEventArgs e)
    {
        HistoryExtraActions.IsVisible = !HistoryExtraActions.IsVisible;
        HistoryExtraToggle.Content = HistoryExtraActions.IsVisible ? "收起 ▴" : "更多 ▾";
    }

    private void AlignHistoryPair()
    {
        if (!HistoryAddressCurrent || HistoryLeft.ItemsSource is not IEnumerable<HistoryChoice> choices ||
            HistoryRows.SelectedItems?.Count is not (1 or 2)) return;
        var rows = SelectedRevisions();
        var one = rows[0];
        var first = choices.FirstOrDefault(c => c.Row?.Version == one.Version);
        if (first == null) return;

        bool MatchesSelected(HistoryChoice choice) => choice.Row?.Version == one.Version ||
            choice.ExactVersion == one.Version || choice.Head && one.IsHead || choice.Have && one.IsHave;
        HistoryChoice? second;
        if (rows.Length == 2)
        {
            second = choices.FirstOrDefault(c => c.Row?.Version == rows[1].Version);
            pinnedHistorySide = null;
        }
        else if (pinnedHistorySide == HistoryLeft && HistoryLeft.SelectedItem is HistoryChoice left && !MatchesSelected(left))
            (first, second) = (left, first);
        else if (pinnedHistorySide == HistoryRight && HistoryRight.SelectedItem is HistoryChoice right && !MatchesSelected(right))
            second = right;
        else
        {
            second = choices.FirstOrDefault(c => c.Head && c.Depot == historyPath);
            if (one.IsHead)
            {
                var previous = one.Version with { Revision = one.Version.Revision - 1 };
                first = choices.FirstOrDefault(c => c.Row?.Version == previous)
                    ?? choices.FirstOrDefault(c => c.Empty);
            }
        }
        if (first == null || second == null) return;
        aligningHistoryPair = true;
        try
        {
            HistoryLeft.SelectedItem = first;
            HistoryRight.SelectedItem = second;
        }
        finally { aligningHistoryPair = false; }
    }

    private bool HistoryAddressCurrent => historyPath != null &&
        StringComparer.Ordinal.Equals(historyPath, HistoryDepotInput.Text?.Trim());

    internal static bool TryHistoryNumber(string? text, out int revision)
    {
        var number = text?.Trim();
        if (number?.StartsWith('#') == true) number = number[1..];
        return int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out revision) && revision > 0;
    }

    private void OnHistoryAddressChanged(object? sender, TextChangedEventArgs e)
    {
        if (disposed || historySource == null || historyRequest != null || historyPath == null) return;
        var wasCurrent = HistoryRows.IsEnabled;
        UpdateHistoryControls();
        if (!HistoryAddressCurrent)
            HistoryStatus.Text = "地址已改动。按 Enter 查询，按 Esc 回到原文件。";
        else if (!wasCurrent) HistoryStatus.Text = $"正在查看 {P4ChangelistSource.DisplayPath(historyPath)}";
    }

    private sealed record RevisionJump(int Number, bool Fetch);

    private async void OnJumpHistory(object? sender, RoutedEventArgs e)
    {
        if (disposed || historyRequest != null || !HistoryAddressCurrent || historyPath is not { } path ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        var number = new TextBox { Name = "HistoryRevisionInput", PlaceholderText = "输入版本号，如 12 或 #12" };
        var cancel = P4FileReview.Button("取消");
        var locate = P4FileReview.Button("定位版本", primary: true);
        var get = P4FileReview.Button("获取到本地…");
        get.IsVisible = GetRevision != null;
        locate.IsEnabled = get.IsEnabled = false;
        var head = historyHead is int latest ? $"最新 #{latest}" : "未读取最新版";
        var have = historyHave is int synced ? $"已同步 #{synced}" : "未查到已同步版本";
        var body = new StackPanel { Margin = new(18), Spacing = 10, Children =
        {
            new TextBlock { Text = P4ChangelistSource.DisplayPath(path), TextTrimming = Avalonia.Media.TextTrimming.PrefixCharacterEllipsis },
            P4FileReview.Note($"{have}  ·  {head}。按 Enter 只定位，不修改文件。"),
            number, P4FileReview.Line(cancel, get, locate)
        } };
        var dialog = P4FileReview.Dialog("指定文件版本", body, 520, 255);
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) number.Focus(); }, DispatcherPriority.Loaded);
        void Confirm(bool fetch)
        {
            if (TryHistoryNumber(number.Text, out var revision)) dialog.Close(new RevisionJump(revision, fetch));
        }
        number.TextChanged += (_, _) => locate.IsEnabled = get.IsEnabled = TryHistoryNumber(number.Text, out _);
        number.KeyDown += (_, key) =>
        {
            if (key.Key != Key.Enter || key.KeyModifiers != KeyModifiers.None) return;
            key.Handled = true;
            Confirm(false);
        };
        locate.Click += (_, _) => Confirm(false);
        get.Click += (_, _) => Confirm(true);
        try
        {
            var choice = await P4FileReview.ShowAsync<RevisionJump>(owner, dialog, cancel, lifetime.Token);
            if (choice == null || disposed || path != historyPath || !HistoryAddressCurrent) return;
            var version = new P4AssetRevision(path, choice.Number);
            await JumpToHistoryVersionAsync(version);
            if (!choice.Fetch || disposed || !HistoryAddressCurrent ||
                SelectedRevisions() is not [var row] || row.Version != version) return;
            if (row.IsAbsent || row.IsPurged)
            {
                HistoryStatus.Text = $"#{choice.Number} 已删除或清理，没有可获取的文件内容。";
                return;
            }
            await FetchHistoryWithProtectionAsync(version);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { if (!disposed) HistoryStatus.Text = error.GetBaseException().Message; }
    }

    private async void OnHistoryLatest(object? sender, RoutedEventArgs e)
    {
        if (GetLatest == null || disposed || historyRequest != null || !HistoryAddressCurrent ||
            HistoryRows.SelectedItem is not P4HistoryRevision row || row.Version.DepotPath != historyPath) return;
        string? result;
        using var request = BeginHistoryRequest("正在检查此文件的最新版本…");
        try { result = await GetLatest(row.Version); }
        catch (Exception error)
        {
            if (!disposed) HistoryStatus.Text = error.GetBaseException().Message;
            return;
        }
        finally { FinishHistoryRequest(); }
        if (disposed || result == null || row.Version.DepotPath != historyPath) return;
        // Keep the inspected revision selected while refreshing the live Head/Have marks.
        await ReadHistoryPathAsync(refresh: true, refreshResult: result);
    }

    private async void OnCompareToHave(object? sender, RoutedEventArgs e)
    {
        if (CompareToHave.IsEnabled && HistoryRows.SelectedItem is P4HistoryRevision row && historyPath is { } path)
            await ShowHistoryComparisonAsync(RowChoice(row, path), new("Have", Have: true, Depot: path));
    }

    private async void OnCompareToNext(object? sender, RoutedEventArgs e)
    {
        if (CompareToNext.IsEnabled && HistoryRows.SelectedItem is P4HistoryRevision row && historyPath is { } path)
            await ShowHistoryComparisonAsync(RowChoice(row, path), null, compareNext: true);
    }

    private async void OnCompareHistoryEnds(object? sender, RoutedEventArgs e)
    {
        if (!CompareHistoryEnds.IsEnabled || historyPath is not { } path || SelectedRevisions() is not [var first, _, .., var last]) return;
        await ShowHistoryComparisonAsync(RowChoice(first, path), RowChoice(last, path));
    }
}
