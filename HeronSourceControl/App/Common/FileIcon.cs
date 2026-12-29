using Heron.ClientControls.Files;

namespace GitDeck.Common;

internal static class FileIcon
{
    public static WorkspaceFileIcon Chevron(bool closed) => WorkspaceFileIcon.Chevron(closed);
    public static WorkspaceFileIcon Folder(bool closed) => WorkspaceFileIcon.Folder(closed);
    public static WorkspaceFileIcon For(string path, bool module = false) => WorkspaceFileIcon.For(path, module);
}
