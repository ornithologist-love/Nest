using System.Diagnostics;

namespace HeronUAssetDiff;

public sealed partial class ChangelistSessionView
{
    private const int StatsLookahead = 24;
    private const int StatsParallelism = 2;
    private static readonly TimeSpan StatsScrollDelay = TimeSpan.FromMilliseconds(150);
    private readonly HashSet<ChangelistFileRow> statsInFilter = [];
    private IReadOnlyList<ChangelistFileRow> statsWindow = [];
    private CancellationTokenSource? statsRequest;
    private CancellationTokenSource? statsSummaryRequest;
    private bool submittedStatsPending;
    private IReadOnlyList<ChangelistFileRow> statsBatch = [];
    private long statsWindowChanged;
    private bool statsPumping;
    private long statsAdded;
    private long statsRemoved;
    private int statsCounted;

    private void RequestVisibleStats()
    {
        if (disposed || !attached || source == null || stagingSlots == null) return;
        if (submittedStatsPending)
        {
            if (statsSummaryRequest == null)
                _ = ReadSubmittedStatsAsync();
            return;
        }

        var candidates = VisibleStatsWindow().ToArray();
        if (!statsWindow.SequenceEqual(candidates))
        {
            statsWindow = candidates;
            statsWindowChanged = Stopwatch.GetTimestamp();
            if (statsBatch.Any(row => !candidates.Contains(row))) statsRequest?.Cancel();
        }

        if (!statsPumping && pending == null && statsWindow.Any(NeedsStats))
            _ = PumpStatsAsync();
    }

    private IEnumerable<ChangelistFileRow> VisibleStatsWindow()
    {
        var realized = AssetList.GetRealizedContainers().Select(AssetList.IndexFromContainer)
            .Where(index => index >= 0 && index < displayItems.Count).Order().ToArray();
        foreach (var index in realized)
            if (displayItems[index] is ChangelistFileRow { Asset.IsText: true } row)
                yield return row;

        if (realized.Length == 0) yield break;
        var last = realized[^1];
        for (var index = last + 1; index < displayItems.Count && index <= last + StatsLookahead; index++)
            if (displayItems[index] is ChangelistFileRow { Asset.IsText: true } row)
                yield return row;
    }

    private bool NeedsStats(ChangelistFileRow row) =>
        row.StatsState == RowStatsState.None && !ReferenceEquals(row, selected);

    private async Task ReadSubmittedStatsAsync()
    {
        using var request = new CancellationTokenSource();
        statsSummaryRequest = request;
        var token = request.Token;
        try
        {
            var sample = allRows.FirstOrDefault(row => P4ChangelistSource.HasSubmittedSummary(row.Asset));
            if (sample == null) return;

            IReadOnlyDictionary<string, TextDiffStatistics> statistics;
            await stagingSlots!.WaitAsync(token);
            try { statistics = await source!.ReadSubmittedStatsAsync(sample.Asset, token); }
            finally { stagingSlots.Release(); }

            if (token.IsCancellationRequested) return;
            foreach (var row in allRows)
                if (P4ChangelistSource.HasSubmittedSummary(row.Asset) &&
                    statistics.TryGetValue(row.Asset.Right!.Spec, out var summary))
                    CompleteRowStats(row, summary, fromServer: true);
            UpdateStatsHeader();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
                Trace.TraceWarning("Changelist statistics summary failed: {0}", error.GetBaseException().Message);
        }
        finally
        {
            statsSummaryRequest = null;
            if (!token.IsCancellationRequested) submittedStatsPending = false;
            RequestVisibleStats();
        }
    }

    private async Task PumpStatsAsync()
    {
        statsPumping = true;
        try
        {
            while (!disposed && attached && pending == null && !submittedStatsPending &&
                   statsWindow.Any(NeedsStats))
            {
                var delay = StatsScrollDelay - Stopwatch.GetElapsedTime(statsWindowChanged);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay);
                    continue;
                }

                using var request = new CancellationTokenSource();
                statsRequest = request;
                statsBatch = statsWindow.Where(NeedsStats).Take(StatsParallelism).ToArray();
                try
                {
                    await Task.WhenAll(statsBatch.Select(row => ReadRowStatsAsync(row, request.Token)));
                }
                finally
                {
                    statsBatch = [];
                    statsRequest = null;
                }
            }
        }
        finally
        {
            statsPumping = false;
        }
    }

    private async Task ReadRowStatsAsync(ChangelistFileRow row, CancellationToken token)
    {
        try
        {
            string? left;
            string? right;
            await stagingSlots!.WaitAsync(token);
            try
            {
                using var files = await source!.StageAsync(row.Asset, token);
                left = await DiffSessionView.ReadTextContentAsync(files.LeftPath, token);
                right = await DiffSessionView.ReadTextContentAsync(files.RightPath, token);
            }
            finally
            {
                stagingSlots.Release();
            }

            var statistics = await Task.Run(() => TextDiffModel.CountChanges(left, right, token), token);
            if (!token.IsCancellationRequested) CompleteRowStats(row, statistics);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested) return;
            Trace.TraceWarning("Changelist statistics failed for {0}: {1}", row.DepotPath, error.GetBaseException().Message);
            CompleteRowStats(row, null);
        }
    }

    private void TrackComparisonStats(ChangelistFileRow row, DiffSessionView view)
    {
        if (view.TextDocument is not { Key: var originalKey })
        {
            CompleteRowStats(row, null);
            return;
        }

        view.TextStatisticsAvailable += statistics =>
        {
            if (ReferenceEquals(comparison, view) && view.TextDocument?.Key == originalKey)
                CompleteRowStats(row, statistics);
        };
    }

    private void CompleteRowStats(ChangelistFileRow row, TextDiffStatistics? statistics, bool fromServer = false)
    {
        if (row.StatsState == RowStatsState.ServerSummary) return;
        if (statistics == null && row.HasStats) return;
        var alreadyCounted = row.StatsState != RowStatsState.None;
        var previousAdded = row.AddedLines;
        var previousRemoved = row.RemovedLines;
        row.StatsState = fromServer ? RowStatsState.ServerSummary :
            statistics == null ? RowStatsState.Failed : RowStatsState.Done;
        if (statistics != null) row.SetStats(statistics.AddedLines, statistics.RemovedLines);

        if (!statsInFilter.Contains(row)) return;
        if (!alreadyCounted) statsCounted++;
        statsAdded += row.AddedLines - previousAdded;
        statsRemoved += row.RemovedLines - previousRemoved;
        if (!fromServer) UpdateStatsHeader();
    }

    private void ResetStatsHeader()
    {
        statsInFilter.Clear();
        statsAdded = statsRemoved = 0;
        statsCounted = 0;
        foreach (var row in visibleRows)
        {
            if (!row.Asset.IsText) continue;
            statsInFilter.Add(row);
            if (row.StatsState != RowStatsState.None) statsCounted++;
            statsAdded += row.AddedLines;
            statsRemoved += row.RemovedLines;
        }
        UpdateStatsHeader();
    }

    private void UpdateStatsHeader()
    {
        ChangeTotalStat.Text = statsAdded == 0 && statsRemoved == 0 ? "" : $"+{statsAdded}  −{statsRemoved}";
        ChangeStatProgress.Text = statsCounted < statsInFilter.Count ? Tr("changelists.statsProgress", statsCounted, statsInFilter.Count) : "";
        ChangeStatProgress.IsVisible = ChangeStatProgress.Text.Length > 0;
    }

    private void CancelStatsPrefetch()
    {
        statsWindow = [];
        statsRequest?.Cancel();
        statsSummaryRequest?.Cancel();
    }
}

internal enum RowStatsState { None, Done, Failed, ServerSummary }
