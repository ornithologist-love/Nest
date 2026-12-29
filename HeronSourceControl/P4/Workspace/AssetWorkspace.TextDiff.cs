namespace HeronUAssetDiff;

public sealed partial class AssetWorkspace
{
    internal Func<TextComparisonView> CreateTextEditor { get; init; } = static () => new TextDiffView();
    private TextComparisonView? textEditor;
    private DiffSessionView? textSession;
    private string? requestedTextKey;
    private bool textPresented;
    private bool textEditorClosed;

    internal string TextDiffFontName { get; private set; } = TextDiffView.DefaultTextFontName;

    internal void SetTextDiffFont(string name)
    {
        name = TextDiffView.NormalizeTextFontName(name);
        if (TextDiffFontName == name) return;
        TextDiffFontName = name;
        if (textEditor != null) textEditor.TextFontName = name;
        ActiveComparison?.ApplyTextDiffFont(name);
        SaveWorkspace();
    }

    internal TextComparisonView? GetTextEditor(DiffSessionView session) =>
        textPresented && ReferenceEquals(textSession, session) && IsCurrentTextDocument ? textEditor : null;

    internal Task<bool> CanCloseTextAsync(Avalonia.Controls.Window owner, Avalonia.Controls.Control? tab = null) =>
        textEditor?.CanCloseAsync(owner, tab) ?? Task.FromResult(true);

    private bool IsCurrentTextDocument => requestedTextKey != null && ReferenceEquals(ActiveComparison, textSession)
        && textSession?.TextDocument?.Key == requestedTextKey;

    internal void UpdateTextEditor()
    {
        if (textEditorClosed) return;
        var session = ActiveComparison;
        if (session?.TextDocument is not { } document)
        {
            if (textSession != null) ClearTextEditorRequest();
            return;
        }

        session.ApplyTextDiffFont(TextDiffFontName);
        var effectiveLayout = session.ResolveUnifiedLayout();
        session.ApplyTextUnifiedLayout(effectiveLayout);
        if (ReferenceEquals(textSession, session) && requestedTextKey == document.Key)
        {
            textEditor!.UnifiedLayout = effectiveLayout;
            return;
        }

        if (textEditor == null)
        {
            textEditor = CreateTextEditor();
            textEditor.TextFontName = TextDiffFontName;
            textEditor.ComparisonPresented += () =>
            {
                if (!IsCurrentTextDocument) return;
                textPresented = true;
            };
            textEditor.ComparisonLoadFailed += message =>
            {
                if (!IsCurrentTextDocument) return;
                textPresented = false;
                textSession!.MountTextEditor(null);
                textSession.SetTextEditorPresentation(shown: false, error: message);
            };
            textEditor.DiffCompleted += statistics =>
            {
                if (IsCurrentTextDocument) textSession!.ApplyTextStatistics(statistics);
            };
        }

        ClearTextEditorRequest();
        textSession = session;
        requestedTextKey = document.Key;
        session.SetTextEditorPresentation(shown: true);
        session.MountTextEditor(textEditor);
        textEditor.UnifiedLayout = effectiveLayout;
        textEditor.HideUnchanged = session.HideUnchangedText;
        textEditor.OwnerTab = ActiveChangelistTab?.Content;
        textEditor.SetComparison(document);
    }

    private void ClearTextEditorRequest()
    {
        textSession?.MountTextEditor(null);
        textSession = null;
        requestedTextKey = null;
        textPresented = false;
        textEditor?.ClearComparison();
        if (textEditor != null) textEditor.OwnerTab = null;
    }

    private void DisposeTextEditor()
    {
        textEditorClosed = true;
        ClearTextEditorRequest();
        textEditor?.Dispose();
        textEditor = null;
    }
}
