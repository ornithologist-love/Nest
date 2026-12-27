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
        _ = RunAsync("正在核对删除范围…", async (ws, token) =>
        {
            const string detail = "勾选的文件会立即从本地移除。提交前可用「还原」找回，提交后才会从仓库最新版移除。";
            var warning = selected.Any(f => IsUnrealPackage(f.Path)) ? " 删除 UE 资源前，请在编辑器里检查引用。" : "";
            var review = await ChooseAsync(Owner, "标记删除", $"标记删除到 {Label(change)} · {selected.Length} 个文件",
                detail + warning, selected, f => $"{Relative(ws, f.Path)}  #{f.Have}  {f.Others}", token);
            if (review == null) return null;
            EnsureSaved(review.Files.Select(f => f.Path));
            SetMessage("正在核对未签出的本地修改…");
            await MarkDeleteAsync(ws, review.Files, change, token);
            return $"已标记删除 {review.Files.Length} 个文件 · {Label(change)}。提交前可用 Ctrl+R 还原。";
        });
    }

    internal Task<string?> RenameAsync(P4LocalFile? local, PendingFileItem? pending = null)
    {
        string? movedTo = null;
        var target = TargetNumber;
        return RunAsync("正在检查改名或移动…", async (ws, token) =>
        {
            var file = local ?? (await PendingSelectionAsync(ws, [pending!], token)).Single();
            if (!file.CanRename) throw new IOException("请先拉新并处理本地修改、独占或待解决项。");
            var change = file.Open ? file.Change : target;
            var destination = await ChooseDestinationAsync(Owner, ws, file, change, token);
            if (destination == null) return null;
            EnsureSaved([file.Path, destination]);
            SetMessage("正在核对原文件和目标路径…");
            await RenameLocalAsync(ws, file, destination, change, token);
            movedTo = destination;
            return $"已移到 {Relative(ws, destination)} · {Label(change)}。原名和新名会一起提交。";
        }, () => movedTo);
    }

    static Task<string?> ChooseDestinationAsync(Window owner, P4WorkspaceRecord ws, P4LocalFile file,
        int change, CancellationToken token)
    {
        var name = new TextBox { Name = "MoveName", Text = Path.GetFileName(file.Path) };
        var directory = new TextBox { Name = "MoveDirectory", Text = Relative(ws, Path.GetDirectoryName(file.Path)!) };
        var browse = Button("选择目录…");
        var location = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Children = { directory, browse } };
        Grid.SetColumn(browse, 1);
        var note = Note("");
        var apply = Button("确认移动", true);
        var cancel = Button("取消");
        var buttons = Line(cancel, apply);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var hint = IsUnrealPackage(file.Path) ?
            "移动文件不会更新 UE 引用和关联文件。需要更新引用时，请在 Unreal 编辑器内移动资源。" :
            "保留文件内容，原名与新名一起登记到待提交列表。还原整次移动时，本地编辑也会被丢弃。";
        var fields = new StackPanel
        {
            Spacing = 8, Children =
            {
                new TextBlock { Text = $"重命名 / 移动   ·   {Label(change)}", FontSize = 16, FontWeight = FontWeight.SemiBold },
                Note($"原文件   {Relative(ws, file.Path)}"), Note("新文件名"), name, Note("目标目录（相对工作区根目录或完整路径）"),
                location, Note(hint), note,
            }
        };
        var content = new Grid { RowDefinitions = new("*,Auto"), RowSpacing = 10, Margin = new Thickness(18) };
        content.Children.Add(new ScrollViewer { Content = fields });
        Grid.SetRow(buttons, 1);
        content.Children.Add(buttons);
        var dialog = Dialog("重命名 / 移动", content, 668, 404);
        string? Validate()
        {
            try
            {
                var value = name.Text ?? "";
                if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || Path.GetFileName(value) != value)
                    throw new ArgumentException("请输入文件名，移动目录请修改下方的目标目录。");
                var dir = directory.Text?.Trim().Trim('"') ?? "";
                if (dir.Length == 0) throw new ArgumentException("请输入目标目录。根目录可填 .");
                var target = MoveTarget(ws, file, Path.Combine(Path.GetFullPath(dir, ws.Root), value));
                note.Text = $"将移到   {Relative(ws, target)}";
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
                    Title = "选择工作区内的目标目录", SuggestedStartLocation = start, AllowMultiple = false,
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
