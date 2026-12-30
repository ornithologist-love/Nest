using HeronUAssetDiff;
using HeronSourceControl;


namespace GitDeck.Desktop;

public static class P4WorkspaceView
{
    public static AssetWorkspace CreatePending()
    {
        SourceControlHost.EnsureInitialized();
        var page = new AssetWorkspace
        {
            CreateTextEditor = static () => new WorkspaceTextComparison(),
            SaveSummaryEdit = DiffView.SaveSummaryEdit,
        };
        page.EmbedPending();
        page.Pending.ReviewRequested = (_, snapshot, number, file) => P4ChangeReview.Show(page, snapshot, number, file);
        AttachTools(page);
        return page;
    }

    internal static void AttachTools(AssetWorkspace page)
    {
        page.Pending.PreferenceStore = workspace =>
        {
            var key = System.Text.Encoding.UTF8.GetBytes(P4Changes.Key(workspace));
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(key));
            return new SessionMemory<PendingPreferences>(Path.Combine(AppInfo.DataDirectory, $"pending-{id}.json"),
                SessionJsonContext.Default.PendingPreferences);
        };
        var tools = new FileTreeTools(page.Pending.ToggleFileLayout, page.Pending.SetAllExpanded);
        page.Pending.AttachTreeTools(tools.Panel, tools.Update);
    }
}
