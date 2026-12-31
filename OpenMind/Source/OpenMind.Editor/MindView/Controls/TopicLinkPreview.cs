using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;

namespace OpenMind.MindView.Controls;

/// <summary>在一个可换行的 TextBlock 中显示链接，只有链接文字响应单击。</summary>
internal sealed class TopicLinkPreview : TextBlock
{
    private static readonly Cursor LinkCursor = new(StandardCursorType.Hand);
    private readonly List<(int Start, int End, Uri Address)> _ranges = [];
    private (IPointer Pointer, Uri Address, Point Start)? _press;
    private Uri? _hovered;
    public TopicLinkPreview() => Background = Brushes.Transparent;

    public event Action<Uri>? LinkClicked;

    public void SetSource(string source, IReadOnlyList<TopicLinks.Link> links)
    {
        _ranges.Clear();
        SetHovered(null);
        var runs = new InlineCollection();
        var sourceIndex = 0;
        var visibleIndex = 0;
        foreach (var link in links)
        {
            if (link.SourceStart < sourceIndex) continue;
            var plain = source[sourceIndex..link.SourceStart];
            if (plain.Length != 0) runs.Add(new Run(plain));
            visibleIndex += plain.Length;
            runs.Add(new Run(link.Label) { TextDecorations = Avalonia.Media.TextDecorations.Underline });
            _ranges.Add((visibleIndex, visibleIndex + link.Label.Length, link.Address));
            visibleIndex += link.Label.Length;
            sourceIndex = link.SourceStart + link.SourceLength;
        }
        if (links.Count > 0 && sourceIndex < source.Length) runs.Add(new Run(source[sourceIndex..]));
        Inlines = runs;
    }

    internal void SetInlines(InlineCollection runs, IEnumerable<(int Start, int End, Uri Address)> ranges)
    {
        _ranges.Clear();
        _ranges.AddRange(ranges);
        SetHovered(null);
        Inlines = runs;
    }

    internal static bool IsLinkPress(PointerPressedEventArgs e) =>
        e.Source is TopicLinkPreview preview && e.ClickCount == 1 && e.KeyModifiers == KeyModifiers.None
            && e.GetCurrentPoint(preview).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed
            && preview.LinkAt(e.GetPosition(preview)) != null;

    internal Uri? LinkAt(Point position)
    {
        if (!new Rect(Bounds.Size).Contains(position)) return null;
        var hit = TextLayout.HitTestPoint(position - new Vector(Padding.Left, Padding.Top));
        if (!hit.IsInside) return null;
        var index = hit.CharacterHit.FirstCharacterIndex;
        foreach (var range in _ranges)
            if (index >= range.Start && index < range.End) return range.Address;
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled || !IsLinkPress(e) || LinkAt(e.GetPosition(this)) is not { } address) return;
        _press = (e.Pointer, address, e.GetPosition(TopLevel.GetTopLevel(this)));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SetHovered(LinkAt(e.GetPosition(this)));
        if (_press is { } press && press.Pointer == e.Pointer && MovedAway(e, press.Start)) _press = null;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _press = null;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer.Captured != this || e.InitialPressMouseButton != MouseButton.Left) return;
        var press = _press;
        _press = null;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (press is { } click && click.Pointer == e.Pointer && !MovedAway(e, click.Start)
            && click.Address == LinkAt(e.GetPosition(this)))
            LinkClicked?.Invoke(click.Address);
    }

    private bool MovedAway(PointerEventArgs e, Point start)
    {
        var delta = e.GetPosition(TopLevel.GetTopLevel(this)) - start;
        return delta.X * delta.X + delta.Y * delta.Y >= 36;
    }

    private void SetHovered(Uri? address)
    {
        if (address == _hovered) return;
        _hovered = address;
        Cursor = address == null ? null : LinkCursor;
        ToolTip.SetTip(this, address?.AbsoluteUri);
    }

    internal static async Task OpenAsync(Control anchor, Uri address, Action<string>? showMessage)
    {
        if (address.Scheme is not ("http" or "https")) return;
        try
        {
            if (TopLevel.GetTopLevel(anchor)?.Launcher is { } launcher && await launcher.LaunchUriAsync(address)) return;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Some environments have no default browser configured.
        }
        showMessage?.Invoke(Tr("topic.openLinkFailed"));
    }
}
