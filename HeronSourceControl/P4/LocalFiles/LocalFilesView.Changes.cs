using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using static HeronUAssetDiff.P4ChangelistSource;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    static bool IsUnrealPackage(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".uasset" or ".umap" or ".uexp" or ".ubulk" or ".uptnl";

    void MarkDelete(P4LocalFile[] selected)
    {
        var change = TargetNumber;
        _ = RunAsync(Tr("files.delete.checking"), async (ws, token) =>
        {
            var detail = Tr("files.delete.detail");
            var warning = selected.Any(f => IsUnrealPackage(f.Path)) ? Tr("files.delete.ueWarning") : "";
            var review = await ChooseAsync(Owner, Tr("files.delete.title"), Tr("files.delete.summary", Label(change), selected.Length),
                detail + warning, selected, f => $"{Relative(ws, f.Path)}  #{f.Have}  {f.Others}", token);
            if (review == null) return null;
            EnsureSaved(review.Files.Select(f => f.Path));
            SetMessage(Tr("files.delete.checkingLocal"));
            await MarkDeleteAsync(ws, review.Files, change, token);
            return Tr("files.delete.done", review.Files.Length, Label(change));
        });
    }

    internal Task<string?> RenameAsync(P4LocalFile? local, PendingFileItem? pending = null)
    {
        string? movedTo = null;
        var target = TargetNumber;
        return RunAsync(Tr("files.rename.checking"), async (ws, token) =>
        {
            var file = local ?? (await PendingSelectionAsync(ws, [pending!], token)).Single();
            if (!file.CanRename) throw new IOException(Tr("files.rename.needLatest"));
            var change = file.Open ? file.Change : target;
            var destination = await ChooseDestinationAsync(Owner, ws, file, change, token);
            if (destination == null) return null;
            EnsureSaved([file.Path, destination]);
            SetMessage(Tr("files.rename.checkingPaths"));
            await RenameLocalAsync(ws, file, destination, change, token);
            movedTo = destination;
            return Tr("files.rename.done", Relative(ws, destination), Label(change));
        }, () => movedTo);
    }

    static Task<string?> ChooseDestinationAsync(Window owner, P4WorkspaceRecord ws, P4LocalFile file,
        int change, CancellationToken token)
    {
        var name = new TextBox { Name = "MoveName", Text = Path.GetFileName(file.Path) };
        var directory = new TextBox { Name = "MoveDirectory", Text = Relative(ws, Path.GetDirectoryName(file.Path)!) };
        var browse = Button(Tr("files.rename.browse"));
        var location = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Children = { directory, browse } };
        Grid.SetColumn(browse, 1);
        var note = Note("");
        var apply = Button(Tr("files.rename.confirm"), true);
        var cancel = Button(Tr("common.cancel"));
        var buttons = Line(cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var hint = IsUnrealPackage(file.Path) ?
            Tr("files.rename.ueHint") :
            Tr("files.rename.keepHint");
        var fields = new StackPanel
        {
            Spacing = 8, Children =
            {
                new TextBlock { Text = Tr("files.rename.heading", Label(change)), FontSize = 16, FontWeight = FontWeight.SemiBold },
                Note(Tr("files.rename.source", Relative(ws, file.Path))), Note(Tr("files.rename.newName")), name, Note(Tr("files.rename.targetDir")),
                location, Note(hint), note,
            }
        };
        var content = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        content.Children.Add(new ScrollViewer { Content = fields });
        Grid.SetRow(buttons, 1);
        content.Children.Add(buttons);
        var dialog = Dialog(Tr("files.rename.title"), content, 668, 404);
        string? Validate()
        {
            try
            {
                var value = name.Text ?? "";
                if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || Path.GetFileName(value) != value)
                    throw new ArgumentException(Tr("files.rename.needName"));
                var dir = directory.Text?.Trim().Trim('"') ?? "";
                if (dir.Length == 0) throw new ArgumentException(Tr("files.rename.needDir"));
                var target = MoveTarget(ws, file, Path.Combine(Path.GetFullPath(dir, ws.Root), value));
                note.Text = Tr("files.rename.willMove", Relative(ws, target));
                if (dialog.FindResource("TextSuccessBrush") is IBrush green) note.Foreground = green;
                apply.IsEnabled = true;
                return target;
            }
            catch (Exception error)
            {
                apply.IsEnabled = false;
                note.Text = error.Message;
                if (dialog.FindResource("TextWarningBrush") is IBrush warning) note.Foreground = warning;
                return null;
            }
        }
        browse.Click += async (_, _) =>
        {
            try
            {
                var start = await dialog.StorageProvider.TryGetFolderFromPathAsync(new Uri(Path.GetDirectoryName(file.Path)!));
                var chosen = await dialog.StorageProvider.OpenFolderPickerAsync(new()
                {
                    Title = Tr("files.rename.pickDir"), SuggestedStartLocation = start, AllowMultiple = false,
                });
                if (chosen.FirstOrDefault()?.TryGetLocalPath() is { } path) directory.Text = Relative(ws, path);
            }
            catch (Exception ex) { note.Text = ex.GetBaseException().Message; }
        };
        name.TextChanged += (_, _) => Validate();
        directory.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!dialog.IsVisible) return;
            name.Focus();
            name.SelectionStart = 0;
            name.SelectionEnd = Path.GetFileNameWithoutExtension(file.Path).Length;
        }, DispatcherPriority.Loaded);
        apply.Click += (_, _) => { if (Validate() is { } path) dialog.Close(path); };
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (name.IsFocused || directory.IsFocused) && Validate() is { } path)
            {
                e.Handled = true;
                dialog.Close(path);
            }
        };
        Validate();
        return ShowAsync<string>(owner, dialog, cancel, token);
    }
}
