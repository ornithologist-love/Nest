using Avalonia.VisualTree;
using System.Globalization;
using System.Text;
using Avalonia.Controls;

namespace HeronUAssetDiff;

public sealed partial class DiffSessionView
{
    internal Task OpenPendingFileAsync(P4ChangelistAsset asset, P4StagedAssetPair files, PendingFileItem file,
        bool shelfLocal, CancellationToken token)
    {
        var rightLabel = asset.Right?.Spec ?? (asset.UsesLocalRight ? file.DepotPath + DiffInteraction.LocalSuffix : null);
        return OpenFilesAsync(files.LeftPath, files.RightPath, asset.Left?.Spec, rightLabel,
            title: file.FileName, compareMissingSide: true, isText: asset.IsText, cancellationToken: token,
            workingRight: asset.UsesLocalRight && !shelfLocal, image: asset.IsImage);
    }

    private bool textMode;
    private bool textRevisions;
    private bool workingRight;
    private bool textLoaded;
    private bool textChanged;
    private bool textUnifiedLayout;
    private bool disposed;
    private TextDiffStatistics? textStatistics;

    internal TextComparisonDocument? TextDocument { get; private set; }
    internal event Action<TextDiffStatistics?>? TextStatisticsAvailable;
    internal bool HideUnchangedText => !inspectingRevision && TextChangesOnly.IsChecked == true;
    private TextComparisonView? SharedTextEditor => this.FindAncestorOfType<AssetWorkspace>()?.GetTextEditor(this);

    internal void MountTextEditor(TextComparisonView? editor) => TextDiffSlot.Child = editor;

    internal void ApplyTextUnifiedLayout(bool unified)
    {
        if (disposed || !textMode || textUnifiedLayout == unified) return;
        textUnifiedLayout = unified;
        SyncRevisionHeaderWidths();
    }

    internal void ApplyTextDiffFont(string name)
    {
        if (!fixedRevisions || !textRevisions) return;
        TextFontChoice.ItemsSource ??= TextDiffView.TextFontNames;
        TextFontChoice.SelectedItem = TextDiffView.NormalizeTextFontName(name);
    }

    private void OnTextFontChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ready && TextFontChoice.SelectedItem is string name && this.FindAncestorOfType<AssetWorkspace>() is { } window &&
            !string.Equals(window.TextDiffFontName, name, StringComparison.Ordinal))
            window.SetTextDiffFont(name);
    }

    private static bool IsUnrealInput(string? path)
    {
        if (path == null) return false;
        var extension = Path.GetExtension(path);
        if (Identity.Equals(extension, ".uasset") || Identity.Equals(extension, ".umap")) return true;

        // P4V and other external callers can pass temporary files without the original extension.
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[sizeof(uint)];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
                && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(header) is 0x9E2A83C1 or 0xC1832A9E;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task LoadTextAsync(string? before, string? after, bool mixedWithUnreal, CancellationToken cancellationToken)
    {
        if (disposed) return;

        textMode = true;
        textLoaded = textChanged = false;
        textStatistics = null;
        TextDocument = null;
        left = right = null;
        result = null;
        selected = null;
        ClearVisualPreview();
        SummaryBar.IsVisible = true;
        Headline.Text = "";
        ObjectDetailsHeader.IsVisible = OpenDiagnostics.IsVisible = false;
        NavigationPane.IsVisible = NavigationRail.IsVisible = NavigationSplitterColumn.IsVisible = CompactNavigationBar.IsVisible = false;
        UpdateDetailsMargin();
        NavigationStateChanged?.Invoke();
        VisualPreviewCard.IsVisible = ComparisonTable.IsVisible = RevisionHeader.IsVisible = false;
        ChangesOnly.IsVisible = Exact.IsVisible = Search.IsVisible = false;
                TextChangesOnly.IsVisible = RightPathPane.IsVisible = !inspectingRevision;
        LeftPathPane.IsVisible = true;
        TextFontPicker.IsVisible = fixedRevisions && textRevisions;
        if (TextFontPicker.IsVisible)
            ApplyTextDiffFont(this.FindAncestorOfType<AssetWorkspace>()?.TextDiffFontName ?? TextDiffView.DefaultTextFontName);
        TextDiffSlot.IsVisible = false;
        this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        EmptyDetails.IsVisible = true;
        UpdateSessionTitle();
        AssetTitle.Text = SessionTitle;
        AssetBadges.Children.Clear();
        AssetBadges.Children.Add(CreateBadge(Tr("common.text")));
        SummaryEntries.Children.Clear();
        SyncRevisionHeaderWidths();

        if ((before == null && leftVersion?.Missing != true) || (after == null && rightVersion?.Missing != true))
        {
            EmptyDetails.Text = Tr("diff.openTwoText");
            Status.Text = Tr("diff.pickLeftRightFiles");
            UpdateControls();
            return;
        }

        busy = true;
        EmptyDetails.Text = Tr("diff.readingText");
        Status.Text = EmptyDetails.Text;
        UpdateControls();
        try
        {
            if (mixedWithUnreal)
                throw new InvalidDataException(Tr("diff.pickTextOrAssets"));

            var inputs = inspectingRevision
                ? await ReadSingleTextFileAsync(before, textRevisions, cancellationToken)
                : await Task.WhenAll(ReadTextFileAsync(before, textRevisions, cancellationToken),
                    ReadTextFileAsync(after, textRevisions, cancellationToken));
            if (disposed || cancellationToken.IsCancellationRequested) return;

            var key = fixedRevisions ? string.Concat(before, "\0", after) : Guid.NewGuid().ToString("N");
            var leftText = inputs[0]?.Content;
            var rightText = inputs[1]?.Content;
            var sameText = string.Equals(leftText, rightText, StringComparison.Ordinal);
            // P4V may pass downloaded revisions as writable temporary files.
            // Only a mapped working file or a non-temporary external right side can be edited.
            var local = !inspectingRevision && after != null && (workingRight || !fixedRevisions &&
                !after.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            TextDocument = new(key,
                leftText, sameText ? leftText : rightText, TextFileName(before, leftVersion), TextFileName(after, rightVersion),
                inputs[0]?.HasBom, inputs[1]?.HasBom, local ? after : null, inputs[1]?.Encoding);
            textLoaded = true;
            textChanged = !sameText || TextDocument.LeftHasBom != TextDocument.RightHasBom;
            EmptyDetails.Text = Tr("diff.openingTextDiff");
            TextDiffSlot.IsVisible = true;
            Headline.Text = TextSummary();
            Status.Text = "";
            this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (disposed || cancellationToken.IsCancellationRequested) return;
            EmptyDetails.Text = error.Message;
            Status.Text = Tr("diff.cannotCompareFiles");
        }
        finally
        {
            busy = false;
            ReleasePendingFiles();
            if (!disposed && !cancellationToken.IsCancellationRequested) UpdateControls();
        }
    }

    internal void ApplyTextStatistics(TextDiffStatistics statistics)
    {
        if (disposed || !textMode) return;
        textStatistics = statistics;
        if (!textLoaded) return;
        Headline.Text = TextSummary();
        UpdateControls();
        TextStatisticsAvailable?.Invoke(statistics);
    }

    internal void SetTextEditorPresentation(bool shown, string? error = null)
    {
        if (TextDocument == null) return;
        if (!shown) EmptyDetails.Text = error ?? Tr("diff.openingTextDiff");
        EmptyDetails.IsVisible = !shown;
        if (error != null) TextStatisticsAvailable?.Invoke(null);
    }

    private string TextSummary() => inspectingRevision ? Tr("diff.viewingRevision", leftVersion?.Display) : textStatistics switch
    {
        { Changes: > 0 } stats => Tr("diff.textDiffStats", stats.Changes, stats.AddedLines, stats.RemovedLines),
        { Changes: 0 } when textChanged => Tr("diff.textSameFormatDiff"),
        _ => textChanged ? Tr("diff.textChanged") : Tr("diff.textSame"),
    };

    private static string? TextFileName(string? path, SessionVersion? version) =>
        Path.GetFileName(SourcePath(path, version));

    private static string? SourcePath(string? path, SessionVersion? version)
    {
        if (version?.Missing == true) return null;
        if (version?.Display is not { } spec) return path;
        // The P4 header may append a localized display label; it is not part of the filename.
        if (DiffInteraction.IsLocalDisplay(spec))
            spec = spec[..^DiffInteraction.LocalSuffix.Length];
        var separator = spec.LastIndexOf('#');
        if (separator < 0) separator = spec.LastIndexOf("@=", StringComparison.Ordinal);
        return separator < 0 ? spec : spec[..separator];
    }

    private static async Task<DecodedText?[]> ReadSingleTextFileAsync(string? path, bool perforceText, CancellationToken token)
    {
        var value = await ReadTextFileAsync(path, perforceText, token);
        return [value, value];
    }

    /// <summary>后台统计改动量用：只解码文本内容，不建立对比视图。</summary>
    internal static async Task<string?> ReadTextContentAsync(string? path, CancellationToken token) =>
        (await ReadTextFileAsync(path, perforceText: true, token).ConfigureAwait(false))?.Content;

    internal static async Task<DecodedText?> ReadTextFileAsync(string? path, bool perforceText, CancellationToken cancellationToken)
    {
        if (path == null) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length > sizeof(uint) * (long)TextDiffModel.MaxCharacters + sizeof(uint))
            throw new InvalidDataException(Tr("diff.textTooLarge", Path.GetFileName(path)));
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var value = DecodeText(bytes, perforceText, out var encoding);
        if (value == null || value.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n' or '\f' or '\u0085')))
            throw new InvalidDataException(Tr("diff.notSupportedText", Path.GetFileName(path)));
        return new(value, encoding);
    }

    private static string? DecodeText(ReadOnlySpan<byte> bytes, bool perforceText, out Encoding encoding)
    {
        encoding = DetectTextEncoding(bytes, out var preambleLength);
        try
        {
            return encoding.GetString(bytes[preambleLength..]);
        }
        catch (DecoderFallbackException) when (preambleLength == 0 && perforceText)
        {
            var legacy = CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            if (legacy == null) return null;
            encoding = legacy;
            try { return legacy.GetString(bytes); }
            catch (DecoderFallbackException) { return null; }
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    internal sealed record DecodedText(string Content, Encoding Encoding)
    {
        public bool HasBom => !Encoding.Preamble.IsEmpty;
    }

    private static Encoding DetectTextEncoding(ReadOnlySpan<byte> bytes, out int preambleLength)
    {
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }))
        {
            preambleLength = 4;
            return new UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
        }
        if (bytes.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
        {
            preambleLength = 4;
            return new UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
        }
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE }) || bytes.StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            preambleLength = 2;
            return new UnicodeEncoding(bigEndian: bytes[0] == 0xFE, byteOrderMark: true, throwOnInvalidBytes: true);
        }
        preambleLength = bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: preambleLength > 0, throwOnInvalidBytes: true);
    }

    private void LeaveTextMode()
    {
        if (!textMode) return;
        textMode = textLoaded = textChanged = false;
        textStatistics = null;
        TextDocument = null;
        TextDiffSlot.IsVisible = false;
        this.FindAncestorOfType<AssetWorkspace>()?.UpdateTextEditor();
        SummaryBar.IsVisible = ObjectDetailsHeader.IsVisible = true;
        NavigationSplitterColumn.IsVisible = !externalNavigation;
        ChangesOnly.IsVisible = Exact.IsVisible = Search.IsVisible = true;
        TextChangesOnly.IsVisible = TextFontPicker.IsVisible = false;
        RevisionHeader.IsVisible = fixedRevisions;
    }

    private void ReleasePendingFiles()
    {
        filesToRelease?.Dispose();
        filesToRelease = null;
        if (disposed)
        {
            historyFiles?.Dispose();
            historyFiles = null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        HistorySummary.Reset();
        ClearGraph();
        ClearHistoryImages();
        MountTextEditor(null);
        ClearVisualPreview();
        TextDocument = null;
        left = right = null;
        result = null;
        selected = null;
        differenceOrder = [];
        businessRoots = compactRoots = diagnosticRoots = [];
        businessNav.Clear();
        diagnosticNav.Clear();
        businessItems.Clear();
        diagnosticItems.Clear();
        Objects.ItemsSource = DiagnosticObjects.ItemsSource = ComparisonTable.ItemsSource = null;
        if (!busy) ReleasePendingFiles();
    }
}

internal enum ComparisonLayout { Auto, Single, Double }

internal sealed record DiffSessionSettings(bool OnlyChanges, bool Exact, bool HideUnchangedText, string? Search);
internal sealed record TextComparisonDocument(string Key, string? LeftText, string? RightText, string? LeftName,
    string? RightName, bool? LeftHasBom = null, bool? RightHasBom = null,
    string? WorkingPath = null, Encoding? RightEncoding = null)
{
    // The workspace remounts the shared editor when a user returns to this tab.
    public string? RightText { get; set; } = RightText;
}
