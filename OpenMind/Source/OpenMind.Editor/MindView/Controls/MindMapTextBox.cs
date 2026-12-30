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
        // 未编辑时由节点处理选择（或根主题拖动），进入编辑后才由文本框处理指针。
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
        // 保留占位文字的测量宽度，避免居中标题在光标出现时跳动。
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

        // 中英混排按实际字形的水平位置换行。到首行或尾行才转交给节点导航。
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
            // 这些键已先经输入法处理，不能再触发节点操作或系统焦点导航。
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
