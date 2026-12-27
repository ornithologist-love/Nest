using AvaloniaEdit.Document;

namespace GitDeck.Desktop;

internal sealed partial class DiffView
{
    internal WorkingFile? Working { get; private set; }
    internal bool Dirty { get; private set; }
    internal bool Saving { get; private set; }
    internal string SavedText => current;
    internal event Action? EditStateChanged;
    internal event Action? Saved;
    internal event Action? Recalculated;
    Button? save;
    readonly bool restoreBlock;
    readonly Button? restoreCurrent;
    bool CanRestoreBlock => restoreBlock && !disposed && !Saving && !recalculating && spaces.SelectedIndex == 0;
    bool recalculating, compactActions;
    int lineCountBefore, changedLine;

    async Task RestoreBlockAsync(int position)
    {
        if (!CanRestoreBlock || Working == null || (uint)position >= (uint)blocks.Length ||
            TopLevel.GetTopLevel(this) is not Window owner) return;
        var block = blocks[position].Change;
        var snapshot = next.Text;
        var version = computation;
        var hadDraft = Dirty;
        var range = block.Count == 0 ? T($"恢复被删的 {block.BaseCount} 行", $"Restore {block.BaseCount} deleted lines") :
            block.Count == 1 ? T($"还原右侧第 {block.Start + 1} 行", $"Revert line {block.Start + 1} on the right") :
            T($"还原右侧第 {block.Start + 1} 至 {block.Start + block.Count} 行",
                $"Revert lines {block.Start + 1}–{block.Start + block.Count} on the right");
        var effect = !hadDraft ? T("仅此段将写回磁盘。其他差异和签出状态保留。",
            "Only this change will be written to disk. Other edits and the checkout are preserved.") :
            T("右栏有未保存编辑。仅调整草稿，请按 Ctrl+S 保存。",
                "You have unsaved edits. This changes the draft only. Press Ctrl+S to save.");
        if (!await Forms.Confirm(owner, range, Working.Path + "\n\n" + effect, T("还原这段", "Revert change")) ||
            !CanRestoreBlock || version != computation || snapshot != next.Text || hadDraft != Dirty) return;

        var (offset, length, replacement) = RestoreRange(original, snapshot, block);
        next.Editor.Document.Replace(offset, length, replacement);
        if (!hadDraft) await SaveEdits();
    }

    internal static void SaveSummaryEdit(HeronUAssetDiff.P4SummaryEdit edit)
    {
        var file = WorkingFile.Open(edit.Path, edit.After.Encoding)
            ?? throw new IOException(T("工作区文件已删除或不可写。", "The working file is missing or read-only."));
        var block = edit.Block;
        var text = edit.After.Content;
        var (offset, length, replacement) = RestoreRange(edit.Before, text,
            new(default, (uint)block.NewStart, (uint)block.NewCount, (uint)block.OldStart, (uint)block.OldCount));
        file.Save(text, text.Remove(offset, length).Insert(offset, replacement));
    }

    // Rust indexes lines by '\n' and ignores CRLF differences. Splice the raw
    // ranges so unrelated lines (including their individual endings) survive.
    internal static (int Offset, int Length, string Replacement) RestoreRange(string before, string after, LineChange block)
    {
        static int Start(string text, uint line)
        {
            var offset = 0;
            for (uint i = 0; i < line; i++)
            {
                var end = text.IndexOf('\n', offset);
                if (end < 0) return text.Length;
                offset = end + 1;
            }
            return offset;
        }
        var offset = Start(after, block.Start);
        var end = Start(after, block.Start + block.Count);
        var replacement = before[Start(before, block.BaseStart)..Start(before, block.BaseStart + block.BaseCount)];
        var newline = after.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (replacement.Length > 0 && offset > 0 && after[offset - 1] != '\n') replacement = newline + replacement;
        if (replacement.Length > 0 && end < after.Length && !replacement.EndsWith('\n')) replacement += newline;
        // Adding a new last line can also have inserted a separator after
        // what used to be a final line with no trailing newline.
        if (end == after.Length && replacement.Length == 0 && block.BaseCount == 0 && before.Length != 0 &&
            !before.EndsWith('\n') && offset > 0 && after[offset - 1] == '\n')
            offset -= offset > 1 && after[offset - 2] == '\r' ? 2 : 1;
        return (offset, end - offset, replacement);
    }

    void AttachEditor(WorkingFile file, StackPanel tools)
    {
        Working = file;
        save = Tip(Flat("", async () =>
        {
            if (Dirty) await SaveEdits();
            else next.Editor.TextArea.Focus();
        }), file.Path + "\nCtrl+S");
        tools.Children.Add(save);
        UpdateSave();
        var doc = next.Editor.Document;
        doc.Changing += BeforeEdit;
        doc.Changed += AfterEdit;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Handled || e.Key != Key.S || e.KeyModifiers !=
                (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) return;
            e.Handled = true;
            _ = Guard(SaveEdits, TopLevel.GetTopLevel(this) as Window);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        next.Editor.TextChanged += (_, _) =>
        {
            if (disposed) return;
            recalculating = true;
            SetDirty(true);
            _ = Guard(() => Compute(CancellationToken.None, editing: true));
        };
    }

    void SetDirty(bool value)
    {
        if (Dirty == value) return;
        Dirty = value;
        UpdateSave();
        UpdateFragment();
        EditStateChanged?.Invoke();
    }

    void UpdateSave()
    {
        if (save == null) return;
        save.IsVisible = !Unified || Dirty;
        save.IsEnabled = !Saving;
        var edit = T("编辑右栏", "Edit right pane");
        var action = Dirty ? T("保存", "Save") : edit;
        ToolTip.SetTip(save, action + (Dirty ? "  Ctrl+S" : "") + "\n" + Working!.Path);
        if (Saving) save.Content = T("保存中…", "Saving…");
        else if (Dirty) save.Content = compactActions ? action : "● " + action + "  Ctrl+S";
        else
        {
            var pencil = Icons.Create(IconId.Edit, 15);
            save.Content = compactActions ? pencil : Line(5, pencil, Label(edit, Ink, 12));
        }
        save.Foreground = Dirty ? Jade : Dim;
    }

    internal async Task<bool> SaveEdits()
    {
        if (Working == null || !Dirty) return true;
        if (Saving || disposed) return false;
        Saving = true;
        UpdateSave();
        var snapshot = next.Text;
        try
        {
            if (snapshot != current) await Task.Run(() => Working.Save(current, snapshot));
            current = snapshot;
            if (disposed) return false;
            SetDirty(next.Text != snapshot);
            Saved?.Invoke();
            return !Dirty;
        }
        finally
        {
            Saving = false;
            UpdateSave();
        }
    }

    internal Task<bool> CanClose(Window owner)
    {
        if (Saving) return Task.FromResult(false);
        return Working != null && Dirty ? Forms.ConfirmSave(owner, Working.Path, SaveEdits) : Task.FromResult(true);
    }

    // CollapsedLineSection tracks document lines, while our labels and paired
    // folds use indices. Rebase those indices before the next layout pass.
    void BeforeEdit(object? sender, DocumentChangeEventArgs e)
    {
        lineCountBefore = 0;
        if (folds.Length == 0) return;
        var doc = next.Editor.Document;
        changedLine = doc.GetLineByOffset(e.Offset).LineNumber - 1;
        int end = doc.GetLineByOffset(e.Offset + e.RemovalLength).LineNumber - 1;
        bool reflow = changedLine != end || e.InsertedText.Text.AsSpan().ContainsAny('\n', '\r');
        foreach (var range in folds)
            if (range.New <= end && range.New + range.Count > changedLine && expanded.Add(range.Old)) reflow = true;
        if (!reflow) return;
        lineCountBefore = doc.LineCount;
        next.ClearFoldings();
    }

    void AfterEdit(object? sender, DocumentChangeEventArgs e)
    {
        if (lineCountBefore == 0) return;
        var delta = next.Editor.Document.LineCount - lineCountBefore;
        for (int i = 0; i < folds.Length; i++)
            if (folds[i].New > changedLine) folds[i] = folds[i] with { New = folds[i].New + delta };
        ApplyFolds();
    }

    void RefreshEditedLines(ContextFold[] previous, string snapshot)
    {
        if (!Saving) SetDirty(snapshot != current);
        var top = FirstLine;
        int caret = next.CurrentLine;
        if (foldContext)
        {
            // A change can split an expanded section or join two sections on undo.
            var visible = previous.Where(f => expanded.Contains(f.Old)).ToArray();
            expanded.Clear();
            foreach (var range in folds)
                if (range.New <= caret && caret < range.New + range.Count ||
                    visible.Any(f => f.Old < range.Old + range.Count && range.Old < f.Old + f.Count))
                    expanded.Add(range.Old);
        }
        index = blocks.Length == 0 ? -1 : Math.Max(0, BlockAtOrBefore(caret, false, false));
        if (Unified && unified.Text != model.Text) unified.Text = model.Text;
        ApplyFolds();
        Decorate();
        if (IsLoaded) (Unified ? unified : next).ScrollLine(top);
        Recalculated?.Invoke();
    }
}
