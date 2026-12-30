using System.Globalization;

namespace HeronUAssetDiff;

public sealed partial class P4ChangelistSource
{
    public static (string[] Arguments, string Input) RevertCommand(int change, IReadOnlyList<PendingFileItem> files)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(change);
        if (files.Count == 0 || files.Any(file => file.IsShelved || file.ChangeNumber != change ||
                !IsDepotPath(file.DepotPath)))
            throw new ArgumentException(Tr("pending.revertSameClOpened"));
        if (files.Any(f => f.Action is "move/add" or "move/delete"))
            throw new InvalidOperationException(Tr("pending.revertMoveInP4V"));
        // Keep adds on disk. Explicit paths on stdin avoid command-line limits and
        // -c restricts the operation even if a file was reopened under a different CL.
        var cl = change == 0 ? "default" : change.ToString(CultureInfo.InvariantCulture);
        var paths = files.Select(f => f.DepotPath).Distinct(StringComparer.Ordinal);
        return (["-ztag", "-Mj", "-x", "-", "revert", "-c", cl], string.Join('\n', paths) + "\n");
    }

    public static async Task RevertFilesAsync(P4WorkspaceRecord workspace, int change,
        IReadOnlyList<PendingFileItem> files, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace.Name);
        var (args, input) = RevertCommand(change, files);
        var result = await RunAsync(workspace.Root, args, QueryTimeout, token, input,
            P4PendingService.ToConnection(workspace)).ConfigureAwait(false);
        var records = ReadTagged(result.Output);
        ThrowIfFailed(result, records);
        var warnings = records.Where(r => Value(r, "severity") == "2").Select(r => Value(r, "data"));
        if (string.Join('\n', warnings).Trim() is { Length: > 0 } warning) throw new IOException(warning);
    }
}
