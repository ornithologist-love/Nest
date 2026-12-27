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
        else SetRefreshMessage("无法加载文件对比，请刷新后重试。");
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
            menu.Add(directory.IsExpanded ? "折叠目录" : "展开目录", () => ToggleDirectory(directory));
            return;
        }
        if (AssetList.SelectedItem is not ChangelistFileRow row) return;
        var asset = row.Asset;
        var version = asset.SubmittedVersion;
        var hasContent = version != null && asset.Right != null && asset.Action is not ("archive" or "purge");
        if (hasContent)
            menu.Add($"只读查看提交时的 #{version!.Revision}", () => ShowFileHistory(row, HistoryStart.Inspect),
                Key.Enter, KeyModifiers.None);
        menu.Add("查看本单差异", () =>
        {
            requestedHistory = null;
            if (comparison != null) _ = comparison.ShowOriginalComparisonAsync();
            else OnRetry(null, new());
        }, Key.D);
        if (hasContent) menu.Add("与本地文件对比", () => ShowFileHistory(row, HistoryStart.Local));
        menu.Add("文件历史 / 取旧版", () => ShowFileHistory(row, HistoryStart.List), Key.T);
        menu.Submenu("更多历史与对比", history =>
        {
            history.Add("选择版本对比…", () => ShowFileHistory(row, HistoryStart.Compare), Key.D, P4ListMenu.CtrlShift);
            if (hasContent)
            {
                history.Add("与已同步版对比", () => ShowFileHistory(row, HistoryStart.Have));
                history.Add("与最新版对比", () => ShowFileHistory(row, HistoryStart.Head));
            }
            if (P4ChangelistSource.HasPictureHistory(asset.DepotPath))
                history.Add("按图找版本…", () => ShowFileHistory(row, HistoryStart.Pictures));
            history.Add(P4ListMenu.TimelineLabel(asset.DepotPath), () => ShowFileHistory(row, HistoryStart.Timeline),
                Key.T, P4ListMenu.CtrlShift);
            history.Add("查看改名前历史", () => ShowFileHistory(row, HistoryStart.PreviousName), Key.R, P4ListMenu.CtrlShift);
        });
        var actions = ActionsFor?.Invoke(asset);
        if (actions != null)
        {
            menu.Group();
            if (version != null)
            {
                const KeyModifiers ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
                if (hasContent)
                    menu.Add($"获取 #{version.Revision} 到本地…", () => _ = ApplyRevisionAsync(row, () => actions.Get(version)),
                        Key.G, ctrlAlt);
                if (asset.Left is { ShelvedChange: 0 } previous && previous.DepotPath == version.DepotPath)
                    menu.Add($"获取提交前的 #{previous.Revision}…", () => _ = ApplyRevisionAsync(row, () => actions.Get(previous)),
                        Key.B, ctrlAlt);
                else if (hasContent)
                    menu.Add("仅让此路径回到提交前（本机移除）…", () => _ = ApplyRevisionAsync(row, actions.GetBefore),
                        Key.B, ctrlAlt);
                menu.Add("拉新到最新…", () => _ = ApplyRevisionAsync(row, () => actions.GetLatest(version)),
                    Key.G, P4ListMenu.CtrlShift);
                if (hasContent)
                    menu.Submenu("撤销与更正", edits =>
                    {
                        edits.Add("撤销本次修改…", () => _ = ApplyRevisionAsync(row, () => actions.Undo(version, false)),
                            enabled: asset.Action != "move/add");
                        edits.Add($"用 #{version.Revision} 生成待提交更正…", () => _ = ApplyRevisionAsync(row, () => actions.Undo(version, true)));
                    });
                menu.Group();
                menu.Add($"定位到已提交 CL {asset.Change}", () => actions.Locate(asset.Change, row.DepotPath));
            }
        }
        menu.Submenu("文件位置与签出", locations =>
        {
            actions?.AddFileLocations(locations, row.DepotPath);
            if (asset.Connection is { } connection)
                locations.Add("查看签出人和锁…", () => _ = P4CheckoutDialog.ShowAsync(this, asset.WorkspaceDirectory, connection, row.DepotPath));
        });
        menu.Submenu("复制", copy =>
        {
            copy.Add("复制文件名", () => Copy(row.FileName), Key.C);
            copy.Add("复制 Depot 路径", () => Copy(row.DepotPath), Key.C, P4ListMenu.CtrlShift);
            if (version != null) copy.Add("复制带版本的路径", () => Copy(version.Spec));
            if (asset.Change > 0) copy.Add("复制 CL 编号", () => Copy(asset.Change.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        });
    }
}
