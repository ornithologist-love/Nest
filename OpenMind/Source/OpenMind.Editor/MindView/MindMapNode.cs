using System.Collections.ObjectModel;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OpenMind.MindView;

/// <summary>
/// 脑图节点模型。控件、Markdown 编解码和小图都围绕这棵树工作。
/// </summary>
public class MindMapNode : INotifyPropertyChanged
{
    private string _title;
    private string _note = string.Empty;
    private string _accentColor = string.Empty;
    private TopicLayout _layout;
    // Derived from the layout and updated during measurement. Excluded from the document and undo history.
    internal BranchDirection Direction { get; set; }
    internal global::Avalonia.Size ArrangedSize { get; set; }
    private double _x;
    private double _y;

    public MindMapNode(string title, params MindMapNode[] children)
    {
        _title = title;
        Children = new ObservableCollection<MindMapNode>(children);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// 节点标题；根节点为空时由编辑器显示中心主题占位。
    /// </summary>
    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    /// <summary>
    /// 节点备注，会在大纲和脑图中同步显示。
    /// </summary>
    public string Note
    {
        get => _note;
        set => SetProperty(ref _note, value);
    }

    /// <summary>
    /// 保留外部格式的原始强调色，脑图的配色和单节点样式独立存储。
    /// </summary>
    public string AccentColor
    {
        get => _accentColor;
        set => SetProperty(ref _accentColor, value);
    }

    public TopicLayout Layout
    {
        get => _layout;
        set
        {
            var references = _layout.References;
            var floating = _layout.Floating;
            var collapsed = IsCollapsed;
            var appearance = Appearance;
            if (!SetProperty(ref _layout, value)) return;
            if (references != value.References)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(References)));
            if (collapsed != IsCollapsed)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCollapsed)));
            if (appearance != Appearance || floating != value.Floating)
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Appearance)));
        }
    }

    public ImmutableArray<TopicReference> References => Layout.References;

    public (MapPalette Palette, BranchLine Line, int BranchSlot, TopicStyle Style) Appearance =>
        (Layout.Palette, Layout.Line, Layout.BranchSlot, Layout.Style);

    private bool _expandedForFind;
    private bool? _previewCollapsed;
    public bool HasBranches => Children.Any(child => !child.Layout.Floating);
    public bool IsCollapsed => (_previewCollapsed ?? Layout.Collapsed) && !_expandedForFind && HasBranches;

    internal void TogglePreviewFold()
    {
        if (!HasBranches) return;
        _previewCollapsed = !(_previewCollapsed ?? Layout.Collapsed);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCollapsed)));
    }

    // Temporary expansion during search affects only visibility and leaves the document's collapsed state unchanged.
    internal void ExpandForFind(bool expanded)
    {
        var wasCollapsed = IsCollapsed;
        _expandedForFind = expanded;
        if (wasCollapsed != IsCollapsed)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCollapsed)));
    }

    // Export and undo traverse Children. Screen layout, navigation, and hit testing traverse only visible branches.
    public IReadOnlyList<MindMapNode> VisibleChildren => IsCollapsed ? Children.Where(c => c.Layout.Floating).ToArray() : Children;

    /// <summary>
    /// 节点在脑图画布中的 X 坐标。
    /// </summary>
    public double X
    {
        get => _x;
        set => SetProperty(ref _x, value);
    }

    /// <summary>
    /// 节点在脑图画布中的 Y 坐标。
    /// </summary>
    public double Y
    {
        get => _y;
        set => SetProperty(ref _y, value);
    }

    /// <summary>
    /// 子节点集合，集合变化会触发脑图重新绘制。
    /// </summary>
    public ObservableCollection<MindMapNode> Children { get; }

    private bool SetProperty<T>(ref T storage, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(storage, value))
        {
            return false;
        }

        storage = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

public readonly record struct TopicLayout(
    bool Collapsed = false,
    double OffsetX = 0,
    double OffsetY = 0,
    int BoundaryId = 0,
    int BranchSlot = 0,
    MapPalette Palette = default,
    BranchLine Line = default,
    TopicStyle Style = default,
    MapArrangement Arrangement = default,
    BranchAnchor? Anchor = null,
    bool Floating = false,
    string? BoundaryComment = null,
    ImmutableArray<TopicReference> References = default)
{
    public bool HasOffset => !Floating && (Anchor != null || OffsetX != 0 || OffsetY != 0);

    internal TopicLayout Automatic() => this with { OffsetX = 0, OffsetY = 0, Anchor = null, Floating = false };

    public bool IsValid => double.IsFinite(OffsetX) && double.IsFinite(OffsetY)
        && Math.Abs(OffsetX) <= 1_000_000 && Math.Abs(OffsetY) <= 1_000_000
        && BoundaryId >= 0 && BranchSlot >= 0 && Enum.IsDefined(Palette) && Enum.IsDefined(Line)
        && Enum.IsDefined(Arrangement) && Anchor is not { IsValid: false } && Style.IsValid
        && (References.IsDefault || (References.Length <= 32 && References.All(item => item is { IsValid: true })));
}
