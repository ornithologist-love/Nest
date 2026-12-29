using System.Globalization;

namespace HeronUAssetDiff;

/// <summary>在发起进程内解析路径和 P4V 连接参数，避免沿用已打开窗口的环境。</summary>
public static class DiffArguments
{
    private static readonly char[] ChangeSeparators = [' ', '\t', '\r', '\n', ',', '，', ';', '；', '、'];

    public static bool TryPrepareInteractive(string[] args, out string[] request)
    {
        request = [];
        if (args.Length == 0) return true;
        if (args is ["--p4v-cl" or "--p4v-files", var root, .. var selected])
        {
            // P4V supplies these for the active connection. Forward them explicitly:
            // an already-open Diff window may have started from another workspace/server.
            var port = Environment.GetEnvironmentVariable("P4PORT");
            var user = Environment.GetEnvironmentVariable("P4USER");
            var client = Environment.GetEnvironmentVariable("P4CLIENT");
            var charset = Environment.GetEnvironmentVariable("P4CHARSET") ?? "";
            if (string.IsNullOrWhiteSpace(port) || string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(client)) return false;
            var workspaceRoot = Path.IsPathFullyQualified(root) && Directory.Exists(root) ? root : AppContext.BaseDirectory;
            if (args[0] == "--p4v-files")
            {
                request = [args[0], workspaceRoot, port, user, client, charset, .. selected];
                return true;
            }
            if (!TryParseP4VChanges(selected, out var ids)) return false;
            request = [args[0], workspaceRoot, port, user, client, charset, .. ids.Select(id => id.ToString(CultureInfo.InvariantCulture))];
            return true;
        }
        var single = args switch { [var file] => file, ["--view", var file] => file, _ => null };
        if (single != null && File.Exists(single))
        {
            request = ["--view", Path.GetFullPath(single)];
            return true;
        }
        if (TryReadFilePair(args, out var left, out var right))
        {
            try
            {
                request = ["--diff", NormalizeSide(left), NormalizeSide(right)];
                return true;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
                Console.Error.WriteLine(error.Message);
                return false;
            }
        }
        if (!TryReadChangelists(args, out var changes, out var workspace, out var depotFiles))
        {
            Console.Error.WriteLine("图形对比请使用 --cl <CL 编号>，或传入一个文件查看、两个文件对比。");
            return false;
        }
        try
        {
            var numbers = string.Join(",", changes.Select(change => change.ToString(CultureInfo.InvariantCulture)));
            var normalized = new List<string> { "--cl", numbers };
            if (workspace != null)
            {
                normalized.Add("--workspace");
                normalized.Add(Path.GetFullPath(workspace));
            }
            foreach (var file in depotFiles)
            {
                normalized.Add("--file");
                normalized.Add(file);
            }
            request = normalized.ToArray();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            Console.Error.WriteLine(error.Message);
            return false;
        }
    }

    private static string NormalizeSide(string path) =>
        IsAbsent(path) ? "" : Path.GetFullPath(path);

    private static bool IsAbsent(string path) => string.IsNullOrWhiteSpace(path)
        || string.Equals(path, "NUL", StringComparison.OrdinalIgnoreCase)
        || path is "/dev/null" or @"\\.\NUL";

    internal static bool TryReadFilePair(string[] args, out string leftPath, out string rightPath)
    {
        leftPath = "";
        rightPath = "";
        if (args is ["--diff", _, _]) args = args[1..];
        if (args is [var first, var second] && !(IsAbsent(first) && IsAbsent(second)) &&
            !first.StartsWith("--", StringComparison.Ordinal) &&
            !second.StartsWith("--", StringComparison.Ordinal))
        {
            leftPath = IsAbsent(first) ? "" : first;
            rightPath = IsAbsent(second) ? "" : second;
            return true;
        }
        return false;
    }

    internal static bool TryReadChangelists(string[] args, out int[] changes, out string? workspace, out string[] depotFiles)
    {
        changes = [];
        workspace = null;
        depotFiles = [];
        if (args is not ["--cl", _, ..]) return false;

        var start = Array.FindIndex(args, 1, argument => argument.StartsWith("--", StringComparison.Ordinal));
        if (start < 0) start = args.Length;
        if (!TryParseChanges(string.Join(" ", args, 1, start - 1), out changes)) return false;
        var files = new List<string>();
        for (var index = start; index < args.Length; index += 2)
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1])) return false;
            var value = args[index + 1];
            switch (args[index])
            {
                case "--workspace" when workspace == null:
                    workspace = value;
                    break;
                case "--file" when value.StartsWith("//", StringComparison.Ordinal):
                    files.Add(value);
                    break;
                default:
                    return false;
            }
        }
        depotFiles = files.Distinct(StringComparer.Ordinal).ToArray();
        return true;
    }

    internal static bool TryParseChanges(string? value, out int[] changes)
    {
        changes = [];
        if (string.IsNullOrWhiteSpace(value)) return false;
        var ids = new HashSet<int>();
        var ordered = new List<int>();
        foreach (var token in value.Split(ChangeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(token.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var change) || change <= 0)
                return false;
            if (ids.Add(change)) ordered.Add(change);
        }
        changes = ordered.ToArray();
        return changes.Length > 0;
    }

    internal static bool TryParseP4VChanges(IReadOnlyList<string> selected, out int[] changes)
    {
        var ids = new List<int>();
        changes = [];
        foreach (var item in selected)
        {
            if (item is "default" or "0") ids.Add(0);
            else if (TryParseChanges(item, out var pendingOrSubmitted)) ids.AddRange(pendingOrSubmitted);
            else return false;
        }
        changes = ids.Distinct().ToArray();
        return changes.Length > 0;
    }
}
