using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Heron.ClientControls.Notifications;
using OpenMind.Views;

namespace OpenMind.Services;

public sealed class ApplicationActions(OpenMindWorkspace owner, Action openNewWindow, Action close)
{
    public void OpenNewWindow() => openNewWindow();

    public void OpenFileLocation(string filePath) =>
        Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{filePath}\"" });

    internal IClipboard Clipboard => TopLevel.GetTopLevel(owner)?.Clipboard ?? throw new InvalidOperationException(Tr("error.clipboard"));

    public async Task SetClipboardTextAsync(string text)
    {
        await Clipboard.SetTextAsync(text);
    }

    public void ShowSuccessMessage(string message) => owner.Toasts.Show(new ToastOptions
    {
        Title = message, Message = string.Empty, Kind = ToastKind.Success, Duration = TimeSpan.FromSeconds(2)
    });

    public void ShowWarningMessage(string message) => owner.Toasts.Show(new ToastOptions
    {
        Title = message, Message = string.Empty, Kind = ToastKind.Warning, Duration = TimeSpan.FromSeconds(4)
    });

    public void CloseMainWindow() => close();
}
