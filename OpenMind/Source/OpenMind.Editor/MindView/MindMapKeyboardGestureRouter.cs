using global::Avalonia.Input;

namespace OpenMind.MindView;

public static class MindMapKeyboardGestureRouter
{
    public static MindMapKeyboardAction ResolveTitleAction(Key key, KeyModifiers modifiers, bool isTitleEmpty) =>
        modifiers == KeyModifiers.None && key == Key.Delete && isTitleEmpty
            ? MindMapKeyboardAction.DeleteEmptyTitle : ResolveTopicAction(key, modifiers);

    public static MindMapKeyboardAction ResolveFrameAction(Key key, KeyModifiers modifiers) =>
        modifiers == KeyModifiers.None && key == Key.Delete
            ? MindMapKeyboardAction.DeleteSelected : ResolveTopicAction(key, modifiers);

    private static MindMapKeyboardAction ResolveTopicAction(Key key, KeyModifiers modifiers) => (key, modifiers) switch
    {
        (Key.Enter, KeyModifiers.None) => MindMapKeyboardAction.AddFromEnter,
        (Key.Tab, KeyModifiers.None) => MindMapKeyboardAction.AddChildFromTab,
        (Key.Tab, KeyModifiers.Shift) => MindMapKeyboardAction.Promote,
        (Key.Up, KeyModifiers.Alt) => MindMapKeyboardAction.MoveUp,
        (Key.Down, KeyModifiers.Alt) => MindMapKeyboardAction.MoveDown,
        _ => MindMapKeyboardAction.None
    };

    public static MindMapKeyboardAction ResolveNoteAction(Key key, bool isNoteEmpty)
    {
        return (key is Key.Delete or Key.Back) && isNoteEmpty
            ? MindMapKeyboardAction.DeleteEmptyNote
            : MindMapKeyboardAction.None;
    }
}
