using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace OpenMind.MindView.Controls;

/// <summary>链接预览和原文编辑共用一个位置；只有当前显示的内容参与测量。</summary>
internal sealed class TopicText : Panel
{
    private readonly MindMapTextBox _editor;
    private readonly TopicLinkPreview _preview;

    public TopicText(MindMapTextBox editor, Action<string> showMessage)
    {
        _editor = editor;
        Margin = editor.Margin;
        MinWidth = editor.MinWidth;
        MinHeight = editor.MinHeight;
        MaxWidth = editor.MaxWidth;
        MaxHeight = editor.MaxHeight;
        editor.Margin = default;
        _preview = new TopicLinkPreview
        {
            Padding = editor.Padding,
            VerticalAlignment = editor.VerticalContentAlignment
        };
        _preview.LinkClicked += async address => await TopicLinkPreview.OpenAsync(_preview, address, showMessage);
        _preview.Bind(TextBlock.FontFamilyProperty, editor.GetObservable(TextBox.FontFamilyProperty));
        _preview.Bind(TextBlock.FontSizeProperty, editor.GetObservable(TextBox.FontSizeProperty));
        _preview.Bind(TextBlock.FontWeightProperty, editor.GetObservable(TextBox.FontWeightProperty));
        _preview.Bind(TextBlock.FontStyleProperty, editor.GetObservable(TextBox.FontStyleProperty));
        _preview.Bind(TextBlock.ForegroundProperty, editor.GetObservable(TextBox.ForegroundProperty));
        _preview.Bind(TextBlock.TextAlignmentProperty, editor.GetObservable(TextBox.TextAlignmentProperty));
        _preview.Bind(TextBlock.TextWrappingProperty, editor.GetObservable(TextBox.TextWrappingProperty));
        _preview.Bind(TextBlock.LineHeightProperty, editor.GetObservable(TextBox.LineHeightProperty));
        _preview.Bind(TextBlock.LetterSpacingProperty, editor.GetObservable(TextBox.LetterSpacingProperty));
        Children.Add(editor);
        Children.Add(_preview);
        editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty || e.Property == InputElement.IsFocusedProperty) Refresh();
        };
        Refresh();
    }

    private void Refresh()
    {
        var source = _editor.Text ?? string.Empty;
        var links = _editor.IsFocused ? [] : TopicLinks.Parse(source);
        _preview.SetSource(source, links);
        _preview.IsVisible = links.Count > 0;
        // Keep the editor focusable so F2 and existing focus routing work as usual.
        _editor.Opacity = _preview.IsVisible ? 0 : 1;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var current = _preview.IsVisible ? (Control)_preview : _editor;
        current.Measure(availableSize);
        return current.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var current = _preview.IsVisible ? (Control)_preview : _editor;
        current.Arrange(new Rect(finalSize));
        return finalSize;
    }
}
