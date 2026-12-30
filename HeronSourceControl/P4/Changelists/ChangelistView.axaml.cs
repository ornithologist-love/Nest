using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

public sealed partial class ChangelistView : UserControl, IDisposable
{
    private readonly SemaphoreSlim querySlot = new(1);
    private P4ChangelistSource? source;
    private P4DefaultWorkspace? defaultWorkspace;
    private CancellationTokenSource? activeQuery;
    private string? resultWorkspace;
    private bool resultComplete;
    private bool defaultWorkspaceResolved;
    private bool disposed;

    public ChangelistView()
    {
        InitializeComponent();
        ResultsPopup.PlacementTarget = ChangeInput;
        ResultsPopup.OverlayInputPassThroughElement = ChangeInput;
        ChangeInput.AddHandler(KeyDownEvent, OnLookupKeyDown, RoutingStrategies.Tunnel);
        SearchResults.AddHandler(KeyDownEvent, OnResultsKeyDown, RoutingStrategies.Tunnel);
        ResultsContent.AddHandler(KeyDownEvent, OnPopupKeyDown, RoutingStrategies.Tunnel);
    }

    internal void AttachSource(P4ChangelistSource source) => this.source = source;
    internal Func<P4WorkspaceRecord?>? CurrentWorkspace { get; set; }

    internal void FocusLookup()
    {
        ChangeInput.Focus();
        ChangeInput.SelectAll();
    }

    internal event Action<IReadOnlyList<P4SubmittedChangelist>, string, bool, bool>? ChangesLoaded;
    internal event Action<P4ConnectionException, string, P4WorkspaceConnection?>? ConnectionFailed;

    internal void PrepareRetry(int change)
    {
        if (string.IsNullOrWhiteSpace(ChangeInput.Text))
            ChangeInput.Text = change.ToString(CultureInfo.InvariantCulture);
    }

    internal async Task OpenChangesAsync(IReadOnlyList<int> changes, IReadOnlyList<string>? depotFiles = null,
        string? workspaceDirectory = null, P4WorkspaceConnection? connection = null)
    {
        if (disposed || changes.Count == 0) return;
        await querySlot.WaitAsync();
        try
        {
            await QueryAsync(changes, depotFiles, workspaceDirectory, openImmediately: true, explicitConnection: connection);
        }
        finally
        {
            querySlot.Release();
        }
    }

    private async void OnLookupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DismissResults())
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Down && resultWorkspace != null)
        {
            e.Handled = true;
            ResultsPopup.IsOpen = true;
            FocusResults();
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (disposed || source == null || !querySlot.Wait(0)) return;
        try
        {
            if (DiffArguments.TryParseChanges(ChangeInput.Text, out var changes))
            {
                var ws = CurrentWorkspace?.Invoke();
                await QueryAsync(changes, workspaceDirectory: ws?.Root, explicitConnection: ws?.ToConnection());
                return;
            }
            ClearResults();
            SetStatus(Tr("changelists.invalidNumbers"), isError: true);
            ResultsPopup.IsOpen = true;
        }
        finally
        {
            querySlot.Release();
        }
    }

    private async Task QueryAsync(IReadOnlyList<int> changes, IReadOnlyList<string>? depotFiles = null,
        string? workspaceDirectory = null, bool openImmediately = false, P4WorkspaceConnection? explicitConnection = null)
    {
        if (source is not { } changelists || disposed) return;
        ClearResults();
        using var request = new CancellationTokenSource();
        activeQuery = request;
        UpdateControls();

        var loaded = new List<P4SubmittedChangelist>();
        var alerts = new List<string>();
        var failed = 0;
        string? workspace = null;
        P4WorkspaceConnection? connection = null;
        try
        {
            SetStatus(Tr("changelists.preparingQuery"));
            ResultsPopup.IsOpen = true;
            var explicitWorkspace = string.IsNullOrWhiteSpace(workspaceDirectory) ? null : workspaceDirectory.Trim();
            var detected = explicitWorkspace == null ? await FindDefaultWorkspaceAsync(changelists, request.Token) : null;
            connection = explicitConnection ?? detected?.Connection;
            request.Token.ThrowIfCancellationRequested();
            workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitWorkspace ?? detected?.Root
                ?? Directory.GetCurrentDirectory()));
            foreach (var change in changes)
            {
                if (request.IsCancellationRequested) break;
                SetStatus(Tr("changelists.queryingCl", change, loaded.Count + failed + 1, changes.Count));
                try
                {
                    var submitted = await changelists.ReadAsync(change, workspace, request.Token, connection);
                    request.Token.ThrowIfCancellationRequested();
                    loaded.Add(submitted);
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception error) when (error is not P4ConnectionException)
                {
                    failed++;
                    alerts.Add(Tr("changelists.queryFailed", change, error.GetBaseException().Message));
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (P4ConnectionException error)
        {
            if (!disposed && !request.IsCancellationRequested)
            {
                defaultWorkspaceResolved = false;
                defaultWorkspace = null;
                if (openImmediately && string.IsNullOrWhiteSpace(ChangeInput.Text))
                    ChangeInput.Text = string.Join(", ", changes);
                CloseResults();
                ConnectionFailed?.Invoke(error, workspace ?? Directory.GetCurrentDirectory(), connection);
            }
            return;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            alerts.Add(error.Message);
        }
        finally
        {
            activeQuery = null;
            if (!disposed) UpdateControls();
        }

        if (disposed) return;
        if (depotFiles is { Count: > 0 } && !request.IsCancellationRequested)
        {
            var wanted = depotFiles.ToHashSet(StringComparer.Ordinal);
            var matches = loaded.Select(change => change with
            {
                Assets = change.Assets.Where(asset => wanted.Contains(asset.DepotPath)).ToArray(),
            }).ToList();
            var missing = wanted.Except(matches.SelectMany(change => change.Assets).Select(asset => asset.DepotPath));
            alerts.AddRange(missing.Select(path => Tr("changelists.missingInSelected", path)));
            if (alerts.Count == 0) loaded = matches;
            else loaded.Clear();
        }

        if (request.IsCancellationRequested)
        {
            CloseResults();
            return;
        }

        SetStatus(loaded.Count > 0
            ? Tr("changelists.foundSummary", loaded.Count, changes.Count, loaded.Sum(change => change.Assets.Count))
            : Tr("changelists.noneToOpen"), isError: loaded.Count == 0);
        LookupWarning.Text = string.Join('\n', alerts);
        LookupAlerts.IsVisible = alerts.Count > 0;
        if (workspace == null || loaded.Count == 0)
        {
            ResultsPopup.IsOpen = true;
            return;
        }
        var complete = alerts.Count == 0;
        if (openImmediately || loaded.Count == 1)
        {
            OpenChanges(loaded, workspace, depotFiles is { Count: > 0 }, complete);
            return;
        }
        resultWorkspace = workspace;
        resultComplete = complete;
        SearchResults.ItemsSource = loaded.Select(change => new ChangelistSearchResult(change)).ToArray();
        SearchResults.IsVisible = OpenButton.IsVisible = true;
        SearchResults.Selection.SelectAll();
        UpdateResultAction();
        if (ResultsPopup.IsOpen) FocusResults();
    }

    private async Task<P4DefaultWorkspace?> FindDefaultWorkspaceAsync(P4ChangelistSource changelists, CancellationToken token)
    {
        if (defaultWorkspaceResolved) return defaultWorkspace;
        try
        {
            defaultWorkspace = await changelists.ReadDefaultWorkspaceAsync(token);
            token.ThrowIfCancellationRequested();
            defaultWorkspaceResolved = true;
            return defaultWorkspace;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private void OnSearchInputChanged(object? sender, TextChangedEventArgs e)
    {
        if (activeQuery == null) CloseResults();
    }

    private void ClearResults()
    {
        resultWorkspace = null;
        SearchResults.IsVisible = OpenButton.IsVisible = false;
        SearchResults.ItemsSource = null;
        LookupAlerts.IsVisible = false;
        LookupWarning.Text = null;
    }

    private void CloseResults()
    {
        ResultsPopup.IsOpen = false;
        ClearResults();
    }

    private void FocusResults() => Dispatcher.UIThread.Post(() =>
    {
        if (ResultsPopup.IsOpen && SearchResults.IsVisible) SearchResults.Focus();
    }, DispatcherPriority.Input);

    private bool DismissResults()
    {
        if (!ResultsPopup.IsOpen) return false;
        ResultsPopup.IsOpen = false;
        return true;
    }

    private void OnPopupKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !DismissResults()) return;
        e.Handled = true;
        ChangeInput.Focus();
    }

    private void OnResultSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateResultAction();

    private void UpdateResultAction() => OpenButton.IsEnabled = SearchResults.SelectedItems is { Count: > 0 };

    private void OnOpenResults(object? sender, RoutedEventArgs e) => OpenResults();

    private void OnResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (resultWorkspace is not { } workspace || e.Source is not Visual hit ||
            hit.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not ChangelistSearchResult result) return;
        e.Handled = true;
        OpenChanges([result.Change], workspace, filtered: false, resultComplete);
    }

    private void OnResultsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenResults();
    }

    private void OpenResults()
    {
        if (resultWorkspace is not { } workspace || SearchResults.SelectedItems is not { Count: > 0 } selected) return;
        var selectedResults = selected.OfType<ChangelistSearchResult>().Select(item => item.Change.Number).ToHashSet();
        var changes = SearchResults.Items.OfType<ChangelistSearchResult>().Where(item => selectedResults.Contains(item.Change.Number))
            .Select(item => item.Change).ToArray();
        OpenChanges(changes, workspace, filtered: false, resultComplete);
    }

    private void OpenChanges(IReadOnlyList<P4SubmittedChangelist> changes, string workspace, bool filtered, bool complete)
    {
        if (complete) CloseResults();
        else
        {
            resultWorkspace = null;
            SearchResults.IsVisible = OpenButton.IsVisible = false;
            SearchResults.ItemsSource = null;
            ResultsPopup.IsOpen = true;
        }
        ChangesLoaded?.Invoke(changes, workspace, filtered, complete);
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (activeQuery == null) return;
        activeQuery.Cancel();
        CancelButton.IsEnabled = false;
        SetStatus(Tr("changelists.cancellingQuery"));
    }

    private void UpdateControls()
    {
        var busy = activeQuery != null;
        ChangeInput.IsEnabled = !busy;
        CancelButton.IsEnabled = CancelButton.IsVisible = LookupProgress.IsVisible = busy;
    }

    private void SetStatus(string status, bool isError = false)
    {
        LookupStatus.Text = status;
        LookupStatus.Classes.Set("error", isError);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeQuery?.Cancel();
        ResultsPopup.IsOpen = false;
        ChangesLoaded = null;
        ConnectionFailed = null;
    }
}

internal sealed record ChangelistSearchResult(P4SubmittedChangelist Change)
{
    public Bitmap Icon => Change.IsPending ? P4VIcons.PendingChangelistIcon : P4VIcons.SubmittedChangelistIcon;
    public string Title => $"CL {Change.Number}";
    public string FileCount => Tr("common.fileCount", Change.Assets.Count);
    public string Description => Change.Description;
}
