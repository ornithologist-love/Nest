namespace HeronUAssetDiff;

internal static class P4NativeSubmit
{
    internal static async Task<string> OpenAsync(P4WorkspaceRecord workspace, P4PendingService service, int number,
        string directory, Func<IEnumerable<string>>? drafts, CancellationToken token, Action<P4SubmitCheck> track,
        IReadOnlyList<PendingFileItem>? exactFiles = null)
    {
        var snapshot = await service.LoadPendingAsync(workspace, token);
        var change = snapshot.Changelists.SingleOrDefault(cl => cl.Number == number && cl.Files.Count > 0)
            ?? throw new IOException(Tr("submit.pendingGone"));
        if (exactFiles != null && !change.Files.Select(f => (f.DepotPath, f.Action))
                .ToHashSet().SetEquals(exactFiles.Select(f => (f.DepotPath, f.Action))))
            throw new IOException(Tr("submit.selectFilesInP4V", change.DisplayNumber));

        // P4V owns file selection and submit checks. Do not write a CL or
        // change its membership just to open the native submit UI.
        var unsaved = drafts?.Invoke().ToArray();
        if (unsaved is { Length: > 0 })
        {
            var files = await P4ChangelistSource.PendingSelectionAsync(workspace, change.Files, token);
            P4FileReview.EnsureSaved(files.Select(f => f.Path), unsaved);
        }

        var check = await P4ChangelistSource.BeginSubmitCheckAsync(workspace, change, token);
        var target = await P4SubmitCommand.OpenAsync(workspace, number, directory, token);
        track(check);
        return target switch
        {
            P4SubmitTarget.Dialog => Tr("submit.openedDialog", change.DisplayNumber, change.Files.Count),
            P4SubmitTarget.Pending => Tr("submit.openPendingSubmit", change.DisplayNumber),
            _ => Tr("submit.requestedP4V", change.DisplayNumber)
        };
    }
}
