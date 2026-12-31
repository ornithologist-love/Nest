using global::Avalonia.Controls;
using global::Avalonia.Controls.Presenters;
using global::Avalonia.Controls.Primitives;
using global::Avalonia.Input;
using global::Avalonia.Media;
using OpenMind.Services;

namespace OpenMind.MindView.Controls;

/// <summary>大纲和画布共用的节点输入框。预编辑由系统输入法负责，提交只走 TextBox。</summary>
public sealed class MindMapTextBox : TextBox
{
    public MindMapTextBox()
    {
        // Let the node handle selection or root topic dragging until editing starts. Only then should the text box handle pointer events.
        IsHitTestVisible = false;
        IsTabStop = false;
        PastingFromClipboard += HandlePaste;
    }

    private TextPresenter? _presenter;
    private IBrush? _placeholderBrush;
    private bool _pasting;
    private int _focusVersion;
    internal Action<PictureAsset>? PastePicture { get; set; }
    internal Func<string, bool>? PasteTopicReference { get; set; }
    internal Action<string>? ReportPasteFailure { get; set; }

    private async void HandlePaste(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e.Handled || PastePicture is not { } paste || !IsFocused || IsReadOnly
            || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        e.Handled = true;
        if (_pasting || IsComposing) return;
        _pasting = true;
        var focusVersion = _focusVersion;
        var editState = (Text, SelectionStart, SelectionEnd);
        try
        {
            var (picture, text) = await TopicClipboard.ReadForEditorAsync(clipboard);
            if (!IsFocused || _focusVersion != focusVersion || IsReadOnly || IsComposing) return;
            if (picture is not null) paste(picture);
            else if (!string.IsNullOrEmpty(text) && editState == (Text, SelectionStart, SelectionEnd))
            {
                if (PasteTopicReference?.Invoke(text) == true) CaretIndex = Text?.Length ?? 0;
                else OnTextInput(new TextInputEventArgs { Text = text });
            }
        }
        catch (Exception ex)
        {
            if (IsFocused && _focusVersion == focusVersion) ReportPasteFailure?.Invoke(Tr("edit.pasteFailed", ex.Message));
        }
        finally
        {
            _pasting = false;
        }
    }

    internal readonly record struct EditFocus(MindMapNode Node, bool IsNote, int Start, int End, int Caret)
    {
        public static EditFocus? Capture(Control owner) => owner.IsKeyboardFocusWithin
            && TopLevel.GetTopLevel(owner)?.FocusManager?.GetFocusedElement() is MindMapTextBox { DataContext: MindMapNode node } editor
            ? new(node, editor.AcceptsReturn, editor.SelectionStart, editor.SelectionEnd, editor.CaretIndex) : null;

        public bool Restore(TextBox editor)
        {
            editor.ApplyTemplate();
            if (!editor.Focus()) return false;
            editor.CaretIndex = Caret;
            editor.SelectionStart = Start;
            editor.SelectionEnd = End;
            return true;
        }
    }

    protected override Type StyleKeyOverride => typeof(TextBox);
    public bool IsComposing => !string.IsNullOrEmpty(_presenter?.PreeditText);
    public event EventHandler<KeyEventArgs>? EditorKeyDown;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _presenter = e.NameScope.Find<TextPresenter>("PART_TextPresenter");
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        IsHitTestVisible = true;
        base.OnGotFocus(e);
        // Keep the measured width of the placeholder text so the centered title doesn't jump when the caret appears.
        _placeholderBrush = PlaceholderForeground;
        PlaceholderForeground = Brushes.Transparent;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        _focusVersion++;
        base.OnLostFocus(e);
        IsHitTestVisible = false;
        PlaceholderForeground = _placeholderBrush;
    }

    private bool MoveInWrappedTitle(KeyEventArgs e)
    {
        if (AcceptsReturn || e.KeyModifiers != KeyModifiers.None || SelectionStart != SelectionEnd
            || e.Key is not (Key.Up or Key.Down) || _presenter?.TextLayout is not { } layout)
            return false;

        var lines = layout.TextLines;
        if (lines.Count < 2) return false;
        var index = layout.GetLineIndexFromCharacterIndex(CaretIndex, false);
        var next = index + (e.Key == Key.Up ? -1 : 1);
        if (next < 0 || next >= lines.Count) return false;

        // Use actual horizontal glyph positions when moving between lines of mixed Chinese and English text. Switch to node navigation only at the first or last line.
        var x = lines[index].GetDistanceFromCharacterHit(new CharacterHit(CaretIndex, 0));
        var hit = lines[next].GetCharacterHitFromDistance(x);
        var target = hit.FirstCharacterIndex + hit.TrailingLength;
        if (next + 1 < lines.Count && target >= lines[next + 1].FirstTextSourceIndex)
            target = hit.FirstCharacterIndex;
        CaretIndex = target;
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (IsComposing)
        {
            // The input method has already handled these keys. Don't let them trigger node actions or system focus navigation.
            if (e.Key is Key.Enter or Key.Tab or Key.Back or Key.Delete
                or Key.Left or Key.Right or Key.Up or Key.Down or Key.Space or Key.Escape)
                e.Handled = true;
            return;
        }

        if (!e.Handled && MoveInWrappedTitle(e)) e.Handled = true;
        if (!e.Handled)
            EditorKeyDown?.Invoke(this, e);
        if (!e.Handled)
            base.OnKeyDown(e);
    }
}
