namespace GitDeck.Diff;

// One unchanged run has three coordinates but one expansion state. Offsets
// are zero-based document lines in the original, revised and unified editors.
internal readonly record struct ContextFold(int Old, int New, int Unified, int Count)
{
    const int ContextLines = 3;

    internal static ContextFold[] Build(UnifiedModel model)
    {
        if (model.BlockRows.Count == 0) return [];
        var ranges = new List<ContextFold>();
        var rows = model.Rows;
        for (int i = 0; i < rows.Count;)
        {
            if (rows[i].Kind != UnifiedModel.RowKind.Context) { i++; continue; }
            int start = i;
            while (i < rows.Count && rows[i].Kind == UnifiedModel.RowKind.Context) i++;
            if (start > 0) start += ContextLines;
            int end = i == rows.Count ? i : i - ContextLines;
            if (end - start >= 2 && rows[start] is { Old: { } before, New: { } after })
                ranges.Add(new(before, after, start, end - start));
        }
        return [.. ranges];
    }
}
