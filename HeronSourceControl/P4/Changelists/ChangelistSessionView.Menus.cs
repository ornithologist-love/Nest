using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace HeronUAssetDiff;

internal sealed record P4ChangeFileActions(Func<P4AssetRevision, Task<string?>> Get,
    Func<P4AssetRevision, Task<string?>> GetLatest, Func<Task<string?>> GetBefore,
    Func<P4AssetRevision, bool, Task<string?>> Undo,
    Action<int, string> Review, Action<int, string> Locate,
    Action<string, HistoryStart, P4AssetRevision?> OpenHistory, Action<P4ListMenu, string> AddFileLocations);

public sealed partial class ChangelistSessionView
{
    internal Func<P4ChangelistAsset, P4ChangeFileActions?>? ActionsFor { get; set; }
    private HistoryStart? requestedHistory;

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control || e.Key != Key.F) return false;
        AssetFilter.Focus();
        AssetFilter.SelectAll();
        return true;
    }

    private void OnAssetFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) AssetFilter.Clear();
        Dispatcher.UIThread.Post(() =>
        {
            if (!disposed && attached) P4ListMenu.FocusSelection(AssetList);
        }, DispatcherPriority.Loaded);
    }

    private void ShowFileHistory(ChangelistFileRow row, HistoryStart start)
    {
        if (!ReferenceEquals(row, selected) || !ReferenceEquals(row, AssetList.SelectedItem) || disposed) return;
        var focus = start == HistoryStart.PreviousName ? null : row.Asset.SubmittedVersion;
        if (comparison != null) _ = comparison.LoadFileHistoryAsync(row.DepotPath, start, focus);
        else if (pending != null) requestedHistory = start;
        else if (row.Error != null && ActionsFor?.Invoke(row.Asset) is { } actions)
            actions.OpenHistory(row.DepotPath, start, focus);
        else SetRefreshMessage(Tr("changelists.cannotLoadDiff"));
    }

    private async Task ApplyRevisionAsync(ChangelistFileRow row, Func<Task<string?>> apply)
    {
        if (disposed || !ReferenceEquals(AssetList.SelectedItem, row)) return;
        try
        {
            var message = await apply();
            if (!disposed && message != null) SetRefreshMessage(message);
        }
        catch (Exception error) { if (!disposed) SetRefreshMessage(error.GetBaseException().Message); }
    }

    private void BuildFileMenu(P4ListMenu menu)
    {
        if (disposed) return;
        void Copy(string value) => _ = P4ListMenu.CopyAsync(this, value, _ => { });
        if (AssetList.SelectedItem is ChangelistDirRow directory)
        {
            menu.Add(directory.IsExpanded ? Tr("changelists.collapseFolder") : Tr("changelists.expandFolder"), () => ToggleDirectory(directory));
            return;
        }
        if (AssetList.SelectedItem is not ChangelistFileRow row) return;
        var asset = row.Asset;
        var version = asset.SubmittedVersion;
        var hasContent = version != null && asset.Right != null && asset.Action is not ("archive" or "purge");
        if (hasContent)
            menu.Add(Tr("common.viewSubmittedRevision", version!.Revision), () => ShowFileHistory(row, HistoryStart.Inspect),
                Key.Enter, KeyModifiers.None);
        menu.Add(Tr("changelists.viewChangeDiff"), () =>
        {
            requestedHistory = null;
            if (comparison != null) _ = comparison.ShowOriginalComparisonAsync();
            else OnRetry(null, new());
        }, Key.D);
        if (hasContent) menu.Add(Tr("common.diffWithLocal"), () => ShowFileHistory(row, HistoryStart.Local));
        menu.Add(Tr("pending.fileHistoryGetOld"), () => ShowFileHistory(row, HistoryStart.List), Key.T);
        menu.Submenu(Tr("common.moreHistory"), history =>
        {
            history.Add(Tr("common.chooseRevision"), () => ShowFileHistory(row, HistoryStart.Compare), Key.D, P4ListMenu.CtrlShift);
            if (hasContent)
            {
                history.Add(Tr("common.diffWithHave"), () => ShowFileHistory(row, HistoryStart.Have));
                history.Add(Tr("common.diffWithHead"), () => ShowFileHistory(row, HistoryStart.Head));
            }
            if (P4ChangelistSource.HasPictureHistory(asset.DepotPath))
                history.Add(Tr("common.findByImage"), () => ShowFileHistory(row, HistoryStart.Pictures));
            history.Add(P4ListMenu.TimelineLabel(asset.DepotPath), () => ShowFileHistory(row, HistoryStart.Timeline),
                Key.T, P4ListMenu.CtrlShift);
            history.Add(Tr("common.historyBeforeRename"), () => ShowFileHistory(row, HistoryStart.PreviousName), Key.R, P4ListMenu.CtrlShift);
        });
        var actions = ActionsFor?.Invoke(asset);
        if (actions != null)
        {
            menu.Group();
            if (version != null)
            {
                const KeyModifiers ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
                if (hasContent)
                    menu.Add(Tr("common.getRevisionNumber", version.Revision), () => _ = ApplyRevisionAsync(row, () => actions.Get(version)),
                        Key.G, ctrlAlt);
                if (asset.Left is { ShelvedChange: 0 } previous && previous.DepotPath == version.DepotPath)
                    menu.Add(Tr("changelists.getBeforeSubmit", previous.Revision), () => _ = ApplyRevisionAsync(row, () => actions.Get(previous)),
                        Key.B, ctrlAlt);
                else if (hasContent)
                    menu.Add(Tr("changelists.restorePathBefore"), () => _ = ApplyRevisionAsync(row, actions.GetBefore),
                        Key.B, ctrlAlt);
                menu.Add(Tr("common.syncToHead"), () => _ = ApplyRevisionAsync(row, () => actions.GetLatest(version)),
                    Key.G, P4ListMenu.CtrlShift);
                if (hasContent)
                    menu.Submenu(Tr("common.undoAndFix"), edits =>
                    {
                        edits.Add(Tr("common.undoChange"), () => _ = ApplyRevisionAsync(row, () => actions.Undo(version, false)),
                            enabled: asset.Action != "move/add");
                        edits.Add(Tr("common.fixWithRevision", version.Revision), () => _ = ApplyRevisionAsync(row, () => actions.Undo(version, true)));
                    });
                menu.Group();
                menu.Add(Tr("changelists.locateSubmitted", asset.Change), () => actions.Locate(asset.Change, row.DepotPath));
            }
        }
        menu.Submenu(Tr("common.locationAndCheckout"), locations =>
        {
            actions?.AddFileLocations(locations, row.DepotPath);
            if (asset.Connection is { } connection)
                locations.Add(Tr("common.viewLocks"), () => _ = P4CheckoutDialog.ShowAsync(this, asset.WorkspaceDirectory, connection, row.DepotPath));
        });
        menu.Submenu(Tr("common.copy"), copy =>
        {
            copy.Add(Tr("common.copyFileName"), () => Copy(row.FileName), Key.C);
            copy.Add(Tr("common.copyDepotPath"), () => Copy(row.DepotPath), Key.C, P4ListMenu.CtrlShift);
            if (version != null) copy.Add(Tr("common.copyRevisionPath"), () => Copy(version.Spec));
            if (asset.Change > 0) copy.Add(Tr("common.copyChangeNumber"), () => Copy(asset.Change.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
    }
}
