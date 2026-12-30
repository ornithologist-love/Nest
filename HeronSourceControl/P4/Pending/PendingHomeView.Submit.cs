using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace HeronUAssetDiff;

public sealed partial class PendingHomeView
{
    P4SubmitCheck? submitCheck;
    P4SubmitStatus? submitStatus;
    CancellationTokenSource? checkingSubmit;
    HashSet<string>? onlySubmittedPaths;
    bool releaseHintAdded;

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (releaseHintAdded || WorkspaceToolbar.Child is not Grid toolbar) return;
        releaseHintAdded = true;
        // The review already labels the opt-in as a pre-P4V action. Warn before entering it,
        // including when the user starts the review via Ctrl+S or a context menu.
        var hint = new TextBlock
        {
            Text = Tr("pending.submitHintRelease"),
            TextWrapping = TextWrapping.Wrap,
            Classes = { "textMeta" },
        };
        hint.Bind(IsVisibleProperty, new MultiBinding
        {
            Converter = BoolConverters.And,
            Bindings =
            {
                new Binding(nameof(WorkspacePicker.SelectedItem)) { Source = WorkspacePicker, Converter = ObjectConverters.IsNotNull },
                new Binding("!IsVisible") { Source = Submitted },
            }
        });
        Grid.SetRow(hint, toolbar.RowDefinitions.Count);
        Grid.SetColumnSpan(hint, toolbar.ColumnDefinitions.Count);
        toolbar.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        toolbar.Children.Add(hint);
    }

    internal void TrackSubmit(P4SubmitCheck check)
    {
        if (disposed || check.Workspace != SelectedWorkspace) return;
        ClearSubmitNotice();
        submitCheck = check;
        SubmitNotice.IsVisible = true;
        ViewResult.IsVisible = FindRemaining.IsVisible = false;
        SubmitResult.Text = Tr("pending.openingP4V", check.Requested.DisplayNumber, check.Requested.Files.Count);
    }

    void ClearSubmitNotice()
    {
        checkingSubmit?.Cancel();
        checkingSubmit = null;
        submitCheck = null;
        submitStatus = null;
        SubmitNotice.IsVisible = false;
        CheckResult.IsEnabled = true;
        if (onlySubmittedPaths == null) return;
        onlySubmittedPaths = null;
        if (!disposed && currentSnapshot?.Workspace == SelectedWorkspace) RebuildTree(retain: false);
    }

    void OnDismissSubmitResult(object? sender, RoutedEventArgs e) => ClearSubmitNotice();

    void OnViewResult(object? sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is { } ws && submitCheck?.Workspace == ws && submitStatus?.SubmittedNumber is { } number)
            ShowSubmitted(ws.Root, number);
    }

    void OnFindRemaining(object? sender, RoutedEventArgs e)
    {
        if (submitCheck?.Workspace != SelectedWorkspace || submitStatus == null || LocalFiles.Busy || openingSubmit) return;
        if (onlySubmittedPaths != null)
        {
            onlySubmittedPaths = null;
            RebuildTree(retain: false);
            UpdateSubmitLinks();
            return;
        }
        ClosePreview();
        Submitted.Reset();
        page = Page.Pending;
        onlySubmittedPaths = submitStatus.OpenFiles.Select(f => f.DepotPath).ToHashSet(StringComparer.Ordinal);
        FilterInput.Clear();
        UpdateMode();
        UpdateSubmitLinks();
        RebuildTree(retain: false);
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed || page != Page.Pending || onlySubmittedPaths == null) return;
            PendingTree.SelectedItem = visibleRows.FirstOrDefault(n => n.IsFile) ?? visibleRows.FirstOrDefault();
            P4ListMenu.FocusSelection(PendingTree);
        }, DispatcherPriority.Loaded);
        _ = RefreshPendingAsync();
    }

    void UpdateSubmitLinks()
    {
        ViewResult.IsVisible = submitStatus?.SubmittedNumber != null;
        ViewResult.Content = submitStatus?.Outcome == P4SubmitOutcome.Related ? Tr("pending.verifyRelatedSubmit") : Tr("pending.viewSubmitted");
        var open = submitStatus?.OpenFiles.Length ?? 0;
        FindRemaining.IsVisible = open > 0 || onlySubmittedPaths != null;
        FindRemaining.Content = onlySubmittedPaths != null ? Tr("pending.showAllPending") :
            submitStatus?.PendingNumber is > 0 and var number ? Tr("pending.locatePendingCl", number) : Tr("pending.locateWorkspaceCheckouts", open);
    }

    void OnCheckSubmitResult(object? sender, RoutedEventArgs e) => _ = CheckSubmitResultAsync();

    async Task CheckSubmitResultAsync()
    {
        if (disposed || submitCheck == null || checkingSubmit != null || LocalFiles.Busy || openingSubmit) return;
        await RefreshPendingAsync();
    }

    async Task UpdateSubmitResultAsync()
    {
        if (disposed || submitCheck is not { } check || SelectedWorkspace != check.Workspace) return;
        checkingSubmit?.Cancel();
        using var request = checkingSubmit = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        CheckResult.IsEnabled = false;
        SubmitResult.Text = Tr("pending.checkingSubmitRecords");
        submitStatus = null;
        UpdateSubmitLinks();
        try
        {
            if (currentSnapshot is not { } snapshot || snapshot.Workspace != check.Workspace)
                throw new IOException(Tr("pending.pendingListUpdateFailed"));
            var result = await P4ChangelistSource.ReadSubmitStatusAsync(check, snapshot, request.Token);
            if (disposed || request != checkingSubmit || currentSnapshot != snapshot) return;
            submitStatus = result;
            SubmitResult.Text = result.Message;
            if (onlySubmittedPaths != null && result.OpenFiles.Length == 0)
            {
                onlySubmittedPaths = null;
                RebuildTree(retain: false);
            }
            UpdateSubmitLinks();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (request == checkingSubmit) SubmitResult.Text = Tr("pending.submitStatusUnconfirmed", error.GetBaseException().Message);
        }
        finally
        {
            if (checkingSubmit == request)
            {
                checkingSubmit = null;
                CheckResult.IsEnabled = true;
            }
        }
    }
}
