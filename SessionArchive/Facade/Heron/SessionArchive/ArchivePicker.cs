using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Heron.ClientFramework.Abstractions;

namespace Heron.Plugins.SessionArchive;

internal sealed class ArchivePicker(ArchiveLibrary library) : IClientConversationAttachmentPicker
{
    public Task<ClientConversationAttachment?> PickAsync(Window owner)
    {
        var dialog = new Window
        {
            Title = Tr("archive.picker.title"), Width = 940, Height = 650, MinWidth = 530, MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        dialog.Content = new ArchivePage(library, file => dialog.Close(file), () => dialog.Close());
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            dialog.Close();
        }, RoutingStrategies.Tunnel);
        return dialog.ShowDialog<ClientConversationAttachment?>(owner);
    }
}
