using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView
{
    P4Submission[] SelectedChanges() => Changes.SelectedItems?.OfType<P4Submission>().ToArray() ?? [];
    P4HistoryRevision[] SelectedFiles() => ChangedFiles.SelectedItems?.OfType<P4HistoryRevision>().ToArray() ?? [];

    internal bool HandleShortcut(KeyEventArgs e)
    {
        if (workspace == null) return false;
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left && returnTo != null)
        {
            OnReturn(null, e);
            return true;
        }
        if (e.KeyModifiers == P4ListMenu.CtrlShift && e.Key == Key.F)
        {
            SearchFileName.Focus();
            SearchFileName.SelectAll();
            return true;
        }
        if (e.KeyModifiers != KeyModifiers.Control) return false;
        TextBox? field = e.Key switch
        {
            Key.G => ChangeNumber,
            Key.F when ChangedFiles.IsKeyboardFocusWithin || FileFilter.IsKeyboardFocusWithin => FileFilter,
            Key.F => Description,
            _ => null
        };
        if (field == null) return false;
        field.Focus();
        field.SelectAll();
        return true;
    }

    void OnListNavigation(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None) return;
        if (sender == ChangedFiles && e.Key == Key.Left)
        {
            P4ListMenu.FocusSelection(Changes);
            e.Handled = true;
        }
        else if (sender == Changes && e.Key == Key.Right && DetailReady && ChangedFiles.ItemCount > 0)
        {
            FocusFileList();
            e.Handled = true;
        }
    }

    void FilterFiles(P4HistoryRevision[]? keep)
    {
        if (detail == null) return;
        var text = FileQuery;
        // While refreshing fstat, a filtered list stays empty. Never expose the whole
        // CL or restore a different file just because the sync stamps are in flight.
        selectionBeforeVersions = OnlyUpdates && !ShowingWorkspaceVersions ? keep : null;
        var visible = text.Length == 0 && !OnlyUpdates ? detail.Files :
            detail.Files.Where(f => (!OnlyUpdates || f.WorkspaceStamp?.NeedsUpdate == true) && MatchesFile(f, text)).ToArray();
        var retained = keep?.Where(f => f.Change == detail.Header.Change).Select(f => f.Version).ToHashSet();
        filteringFiles = true;
        try
        {
            appliedFileFilter = text;
            ChangedFiles.ItemsSource = visible;
            P4ListMenu.RestoreSelection<P4HistoryRevision>(ChangedFiles, row => retained?.Contains(row.Version) == true);
            // A fresh CL can show the first file. A filter, refresh or exact
            // lookup must not silently replace a hidden selection with it.
            if (keep == null && visible.Count > 0) ChangedFiles.SelectedIndex = 0;
            if (ChangedFiles.SelectedItem != null) ChangedFiles.ScrollIntoView(ChangedFiles.SelectedItem);
        }
        finally { filteringFiles = false; }
        UpdateButtons();
        FileSelectionChanged?.Invoke();
    }

    void OnFilterFiles(object? sender, TextChangedEventArgs e)
    {
        if (FileQuery == appliedFileFilter) return;
        var focusList = ChangedFiles.IsKeyboardFocusWithin;
        FilterFiles(SelectedFiles());
        if (focusList) FocusFileList();
    }

    void OnFileFilterKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled = true;
        if (e.Key == Key.Escape) FileFilter.Clear();
        if (SelectedChanges() is [_, _] pair)
        {
            P4ListMenu.FocusSelection(Changes);
            if (e.Key == Key.Enter) CompareChanges(pair);
            return;
        }
        if (FileQuery != appliedFileFilter) FilterFiles(SelectedFiles());
        if (e.Key == Key.Enter && ChangedFiles.SelectedIndex < 0 && ChangedFiles.ItemCount > 0) ChangedFiles.SelectedIndex = 0;
        FocusFileList();
    }

    void OnClientChanged(object? sender, TextChangedEventArgs e) =>
        ClearClient.IsVisible = !string.IsNullOrWhiteSpace(ClientFilter.Text);

    void OnClearClient(object? sender, RoutedEventArgs e)
    {
        ClientFilter.Clear();
        _ = SearchAsync(false);
    }

    void FilterChanges(string author = "", string clientName = "")
    {
        Author.Text = author;
        ClientFilter.Text = clientName;
        _ = SearchAsync(false);
    }

    void OnMine(object? sender, RoutedEventArgs e)
    {
        if (workspace is { } ws) FilterChanges(string.IsNullOrWhiteSpace(ws.P4User) ? ws.Owner : ws.P4User);
    }

    void OnClear(object? sender, RoutedEventArgs e)
    {
        range = null;
        Description.Clear();
        UpdatesOnly.IsChecked = false;
        SearchFileName.Clear();
        FileFilter.Clear();
        FilterChanges();
    }

    void Review(int change)
    {
        var depot = SelectedFiles() is [var file] && file.Change == change ? file.Version.DepotPath : null;
        ReviewRequested?.Invoke(change, depot);
    }

    void OnChangeDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (P4ListMenu.IsRow(e) && SelectedChanges() is [var row]) Review(row.Change);
    }

    void OnFileHistory(object? sender, RoutedEventArgs e)
    {
        if (DetailReady && SelectedFiles() is [var file]) PreviewRequested?.Invoke(file, HistoryStart.List);
    }

    void Copy(string text) => _ = P4ListMenu.CopyAsync(this, text, message => Result.Text = message);

    void BuildChangeMenu(P4ListMenu menu)
    {
        if (workspace == null) return;
        var changes = SelectedChanges();
        if (changes is [var row])
        {
            menu.Add($"对比整单 CL {row.Change}", () => Review(row.Change), Key.D);
            menu.Add("查看提交文件", FocusFileList, Key.Enter,
                KeyModifiers.None, detail?.Header.Change == row.Change && ChangedFiles.ItemCount > 0);
            if (ShowWholeChange.IsVisible)
                menu.Add("查看整单的全部文件", () => OnShowWholeChange(null, new()), enabled: ShowWholeChange.IsEnabled);
            AddWorkspaceMenu(menu, row.Change);
            menu.Group();
            // A pointer selection can start "describe" just before the popup opens.
            // Bind sync actions to the row itself, never the previous detail.
            var canGet = CanTakeChange;
            menu.Add($"仅取 CL {row.Change} 的改动…", () => _ = GetChangeAsync(row.Change, true), enabled: canGet);
            menu.Add($"取 CL {row.Change} 提交前的版本…", () => _ = GetChangeAsync(row.Change, true, beforeChange: true), enabled: canGet);
            menu.Add("目录回到此时…", () => _ = GetChangeAsync(row.Change, false), enabled: canGet);
            menu.Group();
            if (row.User.Length > 0) menu.Add($"只看 {row.User} 的提交", () => FilterChanges(row.User));
            if (row.Client.Length > 0) menu.Add("只看此工作区的提交", () => FilterChanges(clientName: row.Client));
        }
        else if (changes.Length == 2)
            menu.Add("对比两次提交中的文件…", () => CompareChanges(changes), Key.D,
                enabled: request == null && CompareRequested != null);
        if (changes.Length > 0)
        {
            menu.Group();
            menu.Add("复制 CL 编号", () => Copy(string.Join(", ", changes.Select(c => c.Change))), Key.C);
            menu.Add("复制提交说明", () => Copy(string.Join(Environment.NewLine, changes.Select(c => c.Description))));
            menu.Add("复制提交人", () => Copy(string.Join(Environment.NewLine, changes.Select(c => c.User).Distinct())));
            menu.Add("复制提交详情", () => Copy(string.Join(Environment.NewLine + Environment.NewLine,
                changes.Select(c => $"{c.Label}  ·  {c.Client}{Environment.NewLine}{c.Description}"))));
        }
        menu.Group();
        menu.Add("按姓名或账号选人…", () => OnChooseAuthor(null, new()));
        menu.Add("跨提交查文件名", () => { SearchFileName.Focus(); SearchFileName.SelectAll(); }, Key.F, P4ListMenu.CtrlShift);
        menu.Add("查找提交说明", () => { Description.Focus(); Description.SelectAll(); }, Key.F);
        menu.Add("转到 CL 编号", () => { ChangeNumber.Focus(); ChangeNumber.SelectAll(); }, Key.G);
        menu.Add("按日期或 CL 范围查找…", () => OnRange(null, new()));
        if (returnTo != null) menu.Add("返回查询结果", () => OnReturn(null, new()), Key.Left, KeyModifiers.Alt);
        menu.Add("刷新", Refresh, Key.F5, KeyModifiers.None);
    }

    void AddWorkspaceMenu(P4ListMenu menu, int number)
    {
        menu.Add(WorkspaceVersions.Content!.ToString()!, () => ToggleWorkspaceVersions(number),
            Key.V, P4ListMenu.CtrlShift, WorkspaceVersions.IsEnabled);
        if (UpdatesOnly.IsVisible)
            menu.Add(OnlyUpdates ? "取消待更新筛选" : $"只看待更新 ({updateCount})", () =>
            {
                if (!DetailReady || detail!.Header.Change != number) return;
                UpdatesOnly.IsChecked = !OnlyUpdates;
                OnUpdatesOnly(null, new());
            }, enabled: UpdatesOnly.IsEnabled);
    }

    void BuildFileMenu(P4ListMenu menu)
    {
        if (workspace is not { } ws || !DetailReady) return;
        var files = SelectedFiles();
        if (files is [var file])
        {
            void Show(HistoryStart start)
            {
                if (SameSelection(files)) PreviewRequested?.Invoke(file, start);
            }

            menu.Add($"只读查看提交时的 #{file.Version.Revision}", () => OnPreview(Preview, new()),
                Key.Enter, KeyModifiers.None, Preview.IsEnabled);
            menu.Add("与前一版对比", () => Show(HistoryStart.Previous), Key.D, enabled: Diff.IsEnabled);
            menu.Add("对照本机当前版本（只读）", () => OnPreview(CompareLocal, new()), enabled: CompareLocal.IsEnabled);
            menu.Add("文件历史", () => Show(HistoryStart.List), Key.T);
            if (LocateRename.IsVisible)
                menu.Add(LocateRename.Content!.ToString()!, () => _ = LocateRenameAsync(file));
            menu.Submenu("更多历史与对比", history =>
            {
                history.Add("选择版本对比…", () => Show(HistoryStart.Compare), Key.D, P4ListMenu.CtrlShift, Diff.IsEnabled);
                history.Add("与已同步版对比", () => Show(HistoryStart.Have), enabled: Diff.IsEnabled);
                history.Add("与最新版对比", () => Show(HistoryStart.Head), enabled: Diff.IsEnabled);
                var image = P4ChangelistSource.HasPictureHistory(file.Version.DepotPath);
                var timeline = Preview.IsEnabled && Diff.IsEnabled && (image || P4ChangelistSource.IsHistoryText(file));
                if (image) history.Add("按图找版本…", () => Show(HistoryStart.Pictures), enabled: timeline);
                history.Add(P4ListMenu.TimelineLabel(file.Version.DepotPath), () => Show(HistoryStart.Timeline), Key.T, P4ListMenu.CtrlShift, timeline);
                history.Add("查看改名前历史", () => Show(HistoryStart.PreviousName), Key.R, P4ListMenu.CtrlShift);
            });
            menu.Add("定位到整单对比中的此文件", () => Review(file.Change));
        }
        else if (files.Length > 1)
            menu.Add($"查看所选 {files.Length} 个文件的差异摘要", () => OnPreview(Diff, new()), Key.D, enabled: Diff.IsEnabled);

        if (files.Length > 0)
        {
            const KeyModifiers ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
            menu.Group();
            menu.Add(GetFile.Content!.ToString()!, () => _ = GetSelectedAsync(files, false), Key.G, ctrlAlt, GetFile.IsEnabled);
            menu.Add(GetBeforeFile.Content!.ToString()!, () => _ = GetSelectedAsync(files, false, beforeChange: true),
                Key.B, ctrlAlt, GetBeforeFile.IsEnabled);
            menu.Add("拉新所选文件…", () => _ = GetSelectedAsync(files, true), Key.G, P4ListMenu.CtrlShift, CanTakeFiles(files));
            if (files is [var single])
            {
                menu.Add($"另存 #{single.Version.Revision} 到工作区外…", () => SaveCopy(files), Key.S, enabled: Preview.IsEnabled);
                menu.Submenu("撤销与更正", undo =>
                {
                    undo.Add("撤销本次修改…", () => _ = UndoFileAsync(files, false), enabled: UndoFile.IsEnabled);
                    undo.Add($"用 #{single.Version.Revision} 生成待提交更正…", () => _ = UndoFileAsync(files, true),
                        enabled: UndoFile.IsEnabled);
                });
                menu.Group();
                menu.Submenu("文件位置与签出", locations =>
                {
                    AddFileLocations?.Invoke(locations, single.Version.DepotPath);
                    locations.Add("查看签出人和锁…", () => _ = P4CheckoutDialog.ShowAsync(this,
                        ws.Root, ws.ToConnection(), single.Version.DepotPath));
                });
            }
            menu.Submenu("复制", copy =>
            {
                copy.Add("复制文件名", () => Copy(string.Join(Environment.NewLine, files.Select(f =>
                    Path.GetFileName(P4ChangelistSource.DisplayPath(f.Version.DepotPath))))), Key.C);
                copy.Add("复制 Depot 路径", () => Copy(string.Join(Environment.NewLine, files.Select(f => f.Version.DepotPath))),
                    Key.C, P4ListMenu.CtrlShift);
                copy.Add("复制带版本的路径", () => Copy(string.Join(Environment.NewLine, files.Select(f => f.Version.Spec))));
                copy.Add("复制本地路径", () => CopyLocalPaths(files), Key.C, ctrlAlt);
                copy.Add("复制 CL 编号", () => Copy(files[0].Change.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            });
        }
        menu.Group();
        AddWorkspaceMenu(menu, detail!.Header.Change);
        menu.Add("全选当前显示的文件", () => P4ListMenu.RestoreSelection<P4HistoryRevision>(ChangedFiles, _ => true),
            Key.A, enabled: ChangedFiles.ItemCount > 0);
        menu.Add("筛选单内文件", () => { FileFilter.Focus(); FileFilter.SelectAll(); }, Key.F);
        if (FileQuery.Length > 0) menu.Add("清除文件筛选", () => FileFilter.Clear());
        menu.Add("返回提交列表", () => P4ListMenu.FocusSelection(Changes), Key.Left, KeyModifiers.None);
        menu.Add("刷新", Refresh, Key.F5, KeyModifiers.None);
    }

    void SaveCopy(P4HistoryRevision[] files)
    {
        if (!SameSelection(files) || files is not [var file] || !Preview.IsEnabled ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        _ = RunAsync("正在另存历史版本…", async (ws, token) =>
        {
            var message = await LocalFilesView.SaveHistoryCopyAsync(owner, ws.Root, ws.ToConnection(), file.Version, token);
            token.ThrowIfCancellationRequested();
            Result.Text = message ?? "已取消另存。";
        });
    }

    void CopyLocalPaths(P4HistoryRevision[] files)
    {
        if (!SameSelection(files)) return;
        _ = RunAsync("正在查找本地路径…", async (ws, token) =>
        {
            var service = new P4WorkspaceService();
            var paths = files.Select(f => f.Version.DepotPath).ToArray();
            var local = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var batch in paths.Chunk(64))
            {
                var result = await service.ResolvePathsAsync(ws, batch, token);
                token.ThrowIfCancellationRequested();
                if (!result.Success) throw new IOException(result.Detail);
                foreach (var mapping in result.Value.Where(m => !m.Unmapped))
                {
                    var path = P4ChangelistSource.WorkspacePath(ws, mapping.LocalPath);
                    if (!local.TryAdd(mapping.DepotFile, path) && !P4ChangelistSource.LocalPaths.Equals(local[mapping.DepotFile], path))
                        throw new IOException("所选文件含多个本地映射，请改用复制 Depot 路径。");
                }
            }
            if (!paths.All(local.ContainsKey)) throw new IOException("部分文件不在当前工作区，请改用复制 Depot 路径。");
            await P4ListMenu.CopyAsync(this, string.Join(Environment.NewLine, paths.Select(path => local[path])),
                message => { if (!token.IsCancellationRequested) Result.Text = message; });
        });
    }
}
