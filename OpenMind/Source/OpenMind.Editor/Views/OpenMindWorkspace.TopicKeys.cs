using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using OpenMind.ViewModels;

namespace OpenMind.Views;

public partial class OpenMindWorkspace
{
    private void FocusTopics(MainWindowViewModel vm, OutlineEditor? outline, bool reveal = true)
    {
        if (vm.SelectedNode is not { } topic) MindMap.Focus();
        else if (outline != null) outline.FocusRow(topic);
        else MindMap.FocusFrame(topic, reveal);
    }

    // The canvas has focus after a box selection. Always read the current selection and ignore the previously focused row.
    private async Task<bool> HandleTopicShortcutAsync(MainWindowViewModel vm, KeyEventArgs e)
    {
        if (vm.IsDocumentBusy || (e.Source as Visual)?.FindAncestorOfType<WorkspaceFilesView>() != null)
            return false;
        var outline = (e.Source as Visual)?.FindAncestorOfType<OutlineEditor>();
        const KeyModifiers ctrl = KeyModifiers.Control;
        const KeyModifiers shift = KeyModifiers.Shift;
        const KeyModifiers alt = KeyModifiers.Alt;
        var mods = e.KeyModifiers;
        var key = e.Key;
        if (vm.IsPreview && ((key, mods) is (Key.X or Key.V or Key.D or Key.OemQuestion or Key.Divide, ctrl)
                or (Key.Delete or Key.Insert or Key.Tab or Key.Enter or Key.F2, KeyModifiers.None or shift)
                or (Key.Left or Key.Right or Key.Up or Key.Down, alt))) return false;
        switch (key, mods)
        {
            case (Key.A, ctrl):
                vm.SelectAllTopics();
                break;
            case (Key.Escape, KeyModifiers.None):
            case (Key.A, ctrl | shift):
                if (MiniMapPopup.IsOpen) return false;
                vm.SelectNodes([]);
                break;
            case (Key.Delete, KeyModifiers.None):
                if (vm.CanDeleteSelectedNode) vm.DeleteSelected();
                break;
            case (Key.X, ctrl):
            case (Key.Delete, shift):
                e.Handled = true;
                await vm.CutSelectedAsync();
                break;
            case (Key.C, ctrl):
            case (Key.Insert, ctrl):
                e.Handled = true;
                await vm.CopySelectedAsync();
                return true;
            case (Key.V, ctrl):
            case (Key.Insert, shift):
                e.Handled = true;
                await vm.PasteTopicsAsync();
                break;
            case (Key.D, ctrl):
                vm.DuplicateSelected();
                break;
            case (Key.OemQuestion or Key.Divide, ctrl):
                vm.ToggleSelectedBranch();
                break;
            case (Key.Tab, shift):
            case (Key.Left, alt):
                vm.PromoteSelected();
                break;
            case (Key.Right, alt):
                vm.DemoteSelected();
                break;
            case (Key.Up, alt):
                vm.MoveSelectedUp();
                break;
            case (Key.Down, alt):
                vm.MoveSelectedDown();
                break;
            case (Key.Home or Key.End, KeyModifiers.None or ctrl or shift):
            case (Key.Up or Key.Down, shift):
            case (Key.Up or Key.Down or Key.Left or Key.Right, KeyModifiers.None) when !vm.HasSingleSelection:
            {
                var nodes = vm.VisibleTopics();
                var start = vm.SelectedNode is { } current ? nodes.IndexOf(current) : -1;
                var destination = key switch
                {
                    Key.Home or Key.Left => 0,
                    Key.End => nodes.Count - 1,
                    Key.Up => Math.Max(0, start - 1),
                    _ => Math.Min(nodes.Count - 1, start + 1)
                };
                if (mods == shift) vm.SelectRange(nodes[destination]);
                else vm.SelectNodes([nodes[destination]]);
                break;
            }
            case (Key.F2, shift):
                if (vm.HasSingleSelection && vm.SelectedNode is { } note)
                {
                    if (outline != null) outline.ShowNoteEditor(note);
                    else MindMap.ShowNoteEditor(note);
                }
                e.Handled = true;
                return true;
            case (Key.Tab or Key.Insert or Key.Enter or Key.F2, KeyModifiers.None):
                if (e.Source is Button) return false;
                if (vm.HasSingleSelection && vm.SelectedNode is { } selected)
                {
                    var edit = key switch
                    {
                        Key.F2 => selected,
                        Key.Enter => vm.HandleMapEnter(selected),
                        _ => vm.HandleMapTab(selected)
                    };
                    if (outline != null) outline.FocusNode(edit);
                    else MindMap.FocusNode(edit);
                }
                e.Handled = true;
                return true;
            default:
                return false;
        }

        e.Handled = true;
        if (DataContext == vm && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox)
            FocusTopics(vm, outline, reveal: key != Key.Delete && (key, mods) != (Key.X, ctrl));
        return true;
    }
}
