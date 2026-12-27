using Avalonia.Controls;

namespace HeronUAssetDiff;

/// <summary>The workspace owns document loading and version selection. Its host supplies the text presentation.</summary>
internal abstract class TextComparisonView : UserControl, IDisposable
{
    internal Control? OwnerTab { get; set; }
    internal virtual Task<bool> CanCloseAsync(Window owner, Control? tab) => Task.FromResult(true);
    internal abstract event Action<TextDiffStatistics>? DiffCompleted;
    internal abstract event Action? ComparisonPresented;
    internal abstract event Action<string>? ComparisonLoadFailed;
    internal abstract double? SplitBoundary { get; }
    internal abstract string TextFontName { get; set; }
    internal abstract bool UnifiedLayout { get; set; }
    internal abstract bool HideUnchanged { get; set; }
    internal abstract void SetComparison(TextComparisonDocument document);
    internal abstract void ClearComparison();
    internal abstract void GoToDiff(bool next);
    internal abstract void Find();
    public abstract void Dispose();
}
