using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

internal static class P4RevisionPreview
{
    // A separate window has no AssetWorkspace to host the shared text editor.
    // Own the read-only text view here and keep the workspace's editor untouched.
    internal static async Task ShowAsync(Window owner, P4WorkspaceRecord ws, P4HistoryRevision file,
        bool withLocal, CancellationToken cancellationToken = default, string? title = null)
    {
        var modes = new ComboBox { ItemsSource = new[] { "只看提交时版本", "与本地文件对比" }, SelectedIndex = withLocal ? 1 : 0 };
        Avalonia.Automation.AutomationProperties.SetName(modes, "只读查看版本");
        var close = Button("关闭");
        var header = Line(modes, close);
        var status = Note("");
        var body = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch };
        var panel = new Grid { RowDefinitions = new("Auto,Auto,*"), Margin = new(16), RowSpacing = 10,
            Children = { header, status, body } };
        Grid.SetRow(status, 1);
        Grid.SetRow(body, 2);
        var depot = file.Version.DepotPath;
        var leftTitle = $"提交时版本 #{file.Version.Revision}";
        var dialog = Dialog(title ?? $"CL {file.Change} · {Path.GetFileName(P4ChangelistSource.DisplayPath(depot))}（只读）", panel, 980, 650);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? loading = null;
        var image = P4ChangelistSource.IsImagePath(depot) && !file.FileType.StartsWith("symlink", StringComparison.Ordinal);
        var text = !image && P4ChangelistSource.IsHistoryText(file);
        const int binaryLimit = 64 * 1024 * 1024;
        var limit = text ? sizeof(uint) * TextDiffModel.MaxCharacters + sizeof(uint) : binaryLimit;
        byte[]? submittedBytes = null;
        TextDiffView? textView = null;
        Bitmap? leftImage = null, rightImage = null;

        void ClearBody()
        {
            body.Content = null;
            textView?.Dispose();
            textView = null;
            leftImage?.Dispose();
            rightImage?.Dispose();
            leftImage = rightImage = null;
        }

        async Task RenderAsync()
        {
            if (lifetime.IsCancellationRequested) return;
            loading?.Cancel();
            using var next = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            loading = next;
            var token = next.Token;
            var localMode = modes.SelectedIndex == 1;
            ClearBody();
            status.Text = "正在只读加载…";
            try
            {
                var local = localMode ? await P4ChangelistSource.ReadSubmittedLocalAsync(ws, depot, token) : null;
                token.ThrowIfCancellationRequested();
                var localPath = local is { Exists: true, Path: { } path } ? path : null;
                if (!file.IsAbsent && submittedBytes == null)
                    submittedBytes = await P4ChangelistSource.ReadSubmittedBytesAsync(ws, file.Version, limit, token);
                token.ThrowIfCancellationRequested();
                var left = submittedBytes;
                var rightTitle = local?.Have is { } have ? $"本机当前版本（已同步 #{have}）" : "本机当前版本";
                status.Text = leftTitle + (file.IsAbsent ? "（此版删除了文件）" : "") +
                    (local == null ? "" : $" · {local.Status}");
                byte[]? right = null;
                if (localPath != null)
                {
                    try { right = await ReadLocalAsync(localPath, limit, token); }
                    catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        local = local! with { Exists = false };
                        status.Text = leftTitle + (file.IsAbsent ? "（此版删除了文件）" : "") + $" · {local.Status}";
                    }
                }
                token.ThrowIfCancellationRequested();

                if (image && (left != null || right != null))
                {
                    leftImage = Decode(left);
                    rightImage = Decode(right);
                    var pair = new Grid { ColumnDefinitions = new(localMode ? "*,*" : "*"), ColumnSpacing = 12 };
                    pair.Children.Add(ImageSide(leftTitle, leftImage, "此版没有文件内容"));
                    if (localMode)
                    {
                        var side = ImageSide(rightTitle, rightImage, local!.Status);
                        Grid.SetColumn(side, 1);
                        pair.Children.Add(side);
                    }
                    body.Content = pair;
                }
                else if (text && right == null && left != null)
                {
                    var preview = new SelectableTextBlock { Text = DiffSessionView.DecodeSubmittedText(left)?.Content };
                    body.Content = new ScrollViewer { Content = preview,
                        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
                }
                else if (text && right != null)
                {
                    var submitted = DiffSessionView.DecodeSubmittedText(left);
                    var current = DiffSessionView.DecodeSubmittedText(right);
                    textView = new TextDiffView();
                    var summary = status.Text;
                    var active = textView;
                    textView.ComparisonLoadFailed += reason => status.Text = reason;
                    textView.DiffCompleted += stats =>
                    {
                        if (active != textView || token.IsCancellationRequested) return;
                        status.Text = $"{summary} · {stats.Changes} 处差异  +{stats.AddedLines} / −{stats.RemovedLines} 行";
                    };
                    body.Content = textView;
                    // No WorkingPath: the right side must never enter edit mode.
                    textView.SetComparison(new(file.Version.Spec, submitted?.Content, current?.Content,
                        leftTitle, rightTitle, submitted?.HasBom, current?.HasBom));
                }
                else
                {
                    body.Content = Note(left == null && right == null ? "没有可查看的文件内容。" :
                        left == null ? $"本机稿件：{right!.Length:N0} 字节（提交时无文件）。" :
                        right == null ? $"提交时文件：{left.Length:N0} 字节。此格式不支持在这里预览内容。" :
                        left.AsSpan().SequenceEqual(right) ? "两版文件内容完全相同。" : "两版文件内容不同（此格式仅核对内容是否一致）。");
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                ClearBody();
                status.Text = $"无法读取所选版本：{error.GetBaseException().Message}";
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally { if (loading == next) loading = null; }
        }

        modes.SelectionChanged += (_, _) => _ = RenderAsync();
        dialog.Opened += (_, _) => _ = RenderAsync();
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (textView == null) return;
            if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) textView.Find();
            else if (e.Key == Key.F7 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
                textView.GoToDiff(e.KeyModifiers == KeyModifiers.None);
            else return;
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        try { await P4FileReview.ShowAsync<bool>(owner, dialog, close, lifetime.Token); }
        finally
        {
            lifetime.Cancel();
            ClearBody();
        }

        static async Task<byte[]> ReadLocalAsync(string path, int limit, CancellationToken token)
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await P4ChangelistSource.ReadComparisonBytesAsync(stream, limit, token);
        }

        static Bitmap? Decode(byte[]? bytes)
        {
            if (bytes == null) return null;
            using var stream = new MemoryStream(bytes, writable: false);
            return Bitmap.DecodeToWidth(stream, 1280);
        }

        static Control ImageSide(string title, Bitmap? bitmap, string empty)
        {
            var caption = Note(title);
            Control content = bitmap == null ? Note(empty) : new Image { Source = bitmap, Stretch = Avalonia.Media.Stretch.Uniform };
            Grid.SetRow(content, 1);
            return new Grid { RowDefinitions = new("Auto,*"), RowSpacing = 6, Children = { caption, content } };
        }
    }
}
