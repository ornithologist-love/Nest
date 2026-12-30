using System.Globalization;

namespace HeronUAssetDiff;

internal sealed record P4WorkspaceLocation(string Folder, string? File = null, P4AssetRevision? Version = null);

public sealed partial class P4ChangelistSource
{
    // A copied Depot path has P4 escapes and may end in #revision. A local
    // path is always literal, including '#' and '%' in a Windows file name.
    internal static async Task<P4WorkspaceLocation> ResolveWorkspaceLocationAsync(P4WorkspaceRecord ws, string input,
        CancellationToken token)
    {
        var text = input.Trim().Trim('"');
        if (text.Length == 0) return new(WorkspacePath(ws, ws.Root));
        var depot = text.StartsWith("//", StringComparison.Ordinal);
        var revision = 0;
        string spec;
        string? local = null;
        if (depot)
        {
            var separator = text.LastIndexOf('#');
            if (separator >= 0)
            {
                if (!int.TryParse(text.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out revision)
                    || revision <= 0)
                    throw new ArgumentException(Tr("workspace.revisionPositive"));
                text = text[..separator];
            }
            var folder = text.EndsWith("/...", StringComparison.Ordinal) || text.EndsWith('/');
            spec = text.EndsWith("/...", StringComparison.Ordinal) ? text[..^4] : text.TrimEnd('/');
            if (!IsDepotPath(spec + "/_") || spec[2..].Split('/').Any(p => p is "" or "." or "..") ||
                spec.Contains('?') || (folder && revision > 0))
                throw new ArgumentException(Tr("workspace.needDepotPath"));
        }
        else
        {
            local = WorkspacePath(ws, Path.GetFullPath(text, ws.Root));
            spec = LocalLiteral(ws, local, folder: true);
            EnsureNoReparsePoint(ws, local);
            if (Directory.Exists(local)) return new(local);
            if (File.Exists(local)) return new(Path.GetDirectoryName(local)!, local);
        }

        // fstat also finds files that are missing on disk or have never been downloaded.
        var files = await FileStatusAsync(ws, [spec], token).ConfigureAwait(false);
        if (files.Length > 1) throw new IOException(Tr("workspace.multipleFiles"));
        if (files is [var file])
        {
            EnsureNoReparsePoint(ws, file.Path);
            if (revision > file.Head) throw new IOException(Tr("workspace.noSuchRevision", revision, file.Head));
            if (revision == 0 && file.Deleted && !file.Exists && file.Have == 0 && !file.Open) revision = file.Head;
            return new(Path.GetDirectoryName(file.Path)!, file.Path, revision == 0 ? null : new(file.Depot, revision));
        }
        if (revision > 0) throw new IOException(Tr("workspace.revisionNotFound"));

        if (depot)
        {
            var mappings = await WorkspaceCommandAsync(ws, ["where"], [spec + "/..."], token, allowEmpty: true)
                .ConfigureAwait(false);
            var paths = mappings.Where(r => !r.ContainsKey("unmap")).Select(r => Value(r, "path"))
                .Where(p => Path.IsPathFullyQualified(p) && Path.GetFileName(p) == "...")
                .Select(p => WorkspacePath(ws, Path.GetDirectoryName(p)!)).Distinct(LocalPaths).ToArray();
            if (paths.Length != 1) throw new IOException(Tr("workspace.noUniqueMapping"));
            local = paths[0];
            EnsureNoReparsePoint(ws, local);
            if (Directory.Exists(local)) return new(local);
        }
        // 'where' reports potential mappings even for misspelled paths.
        var dirs = await WorkspaceCommandAsync(ws, ["dirs", "-C"], [spec], token, allowEmpty: true).ConfigureAwait(false);
        if (local != null && dirs.Any(r => IsDepotPath(Value(r, "dir")))) return new(local);
        throw new IOException(Tr("workspace.fileOrFolderNotFound"));
    }
}
