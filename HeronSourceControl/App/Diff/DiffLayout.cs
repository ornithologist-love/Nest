namespace GitDeck.Desktop;

internal sealed partial class DiffView
{
    readonly HashSet<int> expanded = [];
    ContextFold[] folds = [];
    bool? layout = Settings.Contains("diff.unified") ? Settings.GetBool("diff.unified") : null;
    bool foldContext = Settings.GetBool("diff.foldContext", true);
    bool Unified { get; set; }
    readonly Button autoButton, singleButton, doubleButton, foldButton;
    readonly Control singleHeading, splitHeading;

    Button LayoutButton(string text, bool? choice)
    {
        var button = Flat(text, () =>
        {
            layout = choice;
            if (choice is { } value) Settings.Set("diff.unified", value);
            else Settings.Remove("diff.unified");
            FitLayout();
        });
        button.Padding = new(8, 3);
        return button;
    }

    void FitLayout()
    {
        if (disposed) return;
        static void Set(Button button, bool selected)
        {
            button.Foreground = selected ? Jade : Ink;
            button.Background = selected ? SectionFill : Brushes.Transparent;
        }
        Set(autoButton, layout == null);
        Set(singleButton, layout == true);
        Set(doubleButton, layout == false);
        var single = layout ?? (Bounds.Width is > 0 and < 800);
        if (Unified == single) return;
        if (model != UnifiedModel.Empty && IsLoaded) restore ??= SavePosition();
        Unified = single;
        UpdateSave();
        singleHeading.IsVisible = Unified;
        splitHeading.IsVisible = !Unified;
        if (model != UnifiedModel.Empty) Display();
    }

    internal Position SavePosition() => new(FirstLine, index, [..expanded], Unified);

    internal void RestorePosition(Position position)
    {
        restore = position;
        expanded.UnionWith(position.Expanded);
    }

    double PositionForLayout(Position position)
    {
        if (position.Single == Unified) return position.Top;
        int line = (int)position.Top;
        int target;
        if (Unified) target = model.RowForNewLine(line);
        else if (line < model.Rows.Count && model.Rows[line].New is { } revised) target = revised;
        else target = MapLine(line < model.Rows.Count ? model.Rows[line].Old ?? 0 : model.MaxOld, true);
        return target + (position.Top - line);
    }

    internal void SetLayout(bool single)
    {
        layout = single;
        FitLayout();
    }

    internal void SetFoldContext(bool value)
    {
        if (foldContext == value && expanded.Count == 0) return;
        foldContext = value;
        expanded.Clear();
        if (model == UnifiedModel.Empty) return;
        int target = VisibleChange();
        ApplyFolds();
        if (target >= 0) Reveal(target);
    }

    // A scrollbar or minimap drag can leave the caret many screens away.
    // Fold around the change being read, keeping a visible selection if possible.
    int VisibleChange()
    {
        if (index < 0 || !Focused.IsLoaded || Focused.Viewport <= 0) return index;
        bool fromBase = Focused == old;
        int Start(int i) => Unified ? model.BlockRows[i] :
            (int)(fromBase ? blocks[i].Change.BaseStart : blocks[i].Change.Start);
        var change = blocks[index].Change;
        int count = (int)(Unified ? change.BaseCount + change.Count : fromBase ? change.BaseCount : change.Count);
        int start = Start(index);
        double top = Focused.Offset, bottom = top + Focused.Viewport;
        if (Focused.VisualTop(start) < bottom && Focused.VisualTop(start + Math.Max(1, count)) > top) return index;
        double center = (top + bottom) / 2;
        int prior = BlockAtOrBefore((int)Focused.DocumentLineAt(center), fromBase, Unified);
        if (prior < 0) return 0;
        if (prior + 1 >= blocks.Length) return prior;
        return center - Focused.VisualTop(Start(prior)) < Focused.VisualTop(Start(prior + 1)) - center
            ? prior : prior + 1;
    }

    internal void SetCodeFont(FontFamily font)
    {
        old.SetCodeFont(font);
        next.SetCodeFont(font);
        unified.SetCodeFont(font);
    }

    internal (int Changes, int Added, int Removed) Statistics =>
        (blocks.Length, blocks.Sum(b => (int)b.Change.Count), blocks.Sum(b => (int)b.Change.BaseCount));

    void ToggleContext()
    {
        SetFoldContext(!Folded);
        Settings.Set("diff.foldContext", foldContext);
    }

    void ExpandFold(int id)
    {
        if (!expanded.Add(id)) return;
        var range = Array.Find(folds, fold => fold.Old == id);
        var leftTop = old.FirstLine;
        var rightTop = next.FirstLine;
        var unifiedTop = unified.FirstLine;
        syncing = true;
        try
        {
            if (Unified) unified.Unfold(range.Unified);
            else { old.Unfold(range.Old); next.Unfold(range.New); }
        }
        finally { syncing = false; }
        UpdateFoldButton();
        connector.InvalidateVisual();
        Dispatcher.UIThread.Post(() =>
        {
            if (disposed) return;
            syncing = true;
            try
            {
                if (Unified) unified.ScrollLine(unifiedTop);
                else { old.ScrollLine(leftTop); next.ScrollLine(rightTop); }
            }
            finally { syncing = false; }
            connector.InvalidateVisual();
        }, DispatcherPriority.Loaded);
    }

    bool Folded => foldContext && expanded.Count < folds.Length;

    void UpdateFoldButton()
    {
        foldButton.IsVisible = folds.Length != 0;
        bool folded = Folded;
        foldButton.Content = Line(5, Icons.Create(folded ? IconId.ExpandAll : IconId.CollapseAll, 14),
            Label(folded ? T("展开全部", "Expand all") : T("折叠未改动", "Fold unchanged"), Ink, 12));
    }

    void ApplyFolds()
    {
        UpdateFoldButton();
        bool folded = Folded;
        IEnumerable<CodeView.Fold> Ranges(Func<ContextFold, int> start)
        {
            foreach (var range in folds)
                if (!expanded.Contains(range.Old)) yield return new(range.Old, start(range), range.Count);
        }

        syncing = true;
        try
        {
            if (!folded || !Unified) unified.ClearFoldings();
            if (!folded || Unified)
            {
                old.ClearFoldings();
                next.ClearFoldings();
            }
            if (folded && Unified) unified.SetFoldings(Ranges(r => r.Unified), ExpandFold);
            if (folded && !Unified)
            {
                old.SetFoldings(Ranges(r => r.Old), ExpandFold);
                next.SetFoldings(Ranges(r => r.New), ExpandFold);
            }
        }
        finally { syncing = false; }
        connector.InvalidateVisual();
    }
}
