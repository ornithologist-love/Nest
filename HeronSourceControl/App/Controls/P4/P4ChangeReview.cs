using HeronSourceControl;
using HeronUAssetDiff;

namespace GitDeck.Desktop;

internal sealed class P4ChangeReview : Window
{
    readonly WorkingCopies review;
    readonly P4Changes changes;
    bool confirmed, checking;

    P4ChangeReview(P4WorkspaceRecord workspace)
    {
        Title = $"{Tr("p4.review.myChanges")} · {workspace.Name}";
        Width = 1400;
        Height = 860;
        MinWidth = 800;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SourceControlHost.AttachEmbeddedStyles(this);
        review = new WorkingCopies(this, RefreshChanges);
        changes = new(this, workspace, review.ReviewChanged, () => review.DirtyPaths);
        Content = review;
        Activated += (_, _) =>
        {
            review.ActiveReview?.CheckFile();
            _ = changes.OnActivated();
        };
        KeyDown += (_, e) =>
        {
            if (e.Handled) return;
            if (review.ActiveReview?.HandleKey(e, e.KeyModifiers) == true) e.Handled = true;
            else if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                _ = Guard(review.RefreshAll, this);
            }
        };
        Closing += async (_, e) =>
        {
            if (confirmed) return;
            e.Cancel = true;
            if (checking || changes.Reverting || review.Busy) return;
            checking = true;
            try
            {
                if (!await review.ConfirmReviewEdits()) return;
                confirmed = true;
                Dispatcher.UIThread.Post(Close);
            }
            finally { checking = false; }
        };
        Closed += (_, _) =>
        {
            changes.Dispose();
            review.Dispose();
        };
    }

    Task RefreshChanges() => changes.Refresh();

    internal static void Show(AssetWorkspace page, PendingSnapshot snapshot, int number, PendingFileItem? file)
    {
        if (GetTopLevel(page) is not Window owner) return;
        var key = P4Changes.Key(snapshot.Workspace);
        var window = owner.OwnedWindows.OfType<P4ChangeReview>().FirstOrDefault(w => w.changes.ID == key);
        if (window == null)
        {
            window = new P4ChangeReview(snapshot.Workspace);
            window.Show(owner);
        }
        window.pending = new(page);
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.changes.UseSnapshot(snapshot);
        window.review.OpenPendingReview(snapshot, number, file);
    }

    WeakReference<AssetWorkspace>? pending;

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (pending?.TryGetTarget(out var page) == true && page.IsLoaded)
            await page.RefreshPendingAsync();
    }
}
