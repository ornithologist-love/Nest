namespace HeronUAssetDiff.Core;

public sealed record InspectRequest(string ProjectRoot, string[] Files);

public sealed record InspectFileResult(ActorRow[] Actors, ScanIssue[] Issues);

/// <summary>
/// Reads an explicit caller-provided file list. Never enumerates directories and never writes assets;
/// the only write is metadata.json in a caller-supplied empty output directory.
/// </summary>
public static class InspectRunner
{
    public static string Content(string projectRoot)
    {
        var root = Path.GetFullPath(projectRoot.Trim().Trim('"'));
        if (File.Exists(root) && Path.GetExtension(root).Equals(".uproject", StringComparison.OrdinalIgnoreCase))
            root = Path.GetDirectoryName(root)!;
        var content = Path.Combine(root, "Content");
        if (!Directory.Exists(content)) throw new IOException("找不到项目 Content 目录: " + content);
        return content;
    }

    public static string Output(string output, string content)
    {
        var full = Path.GetFullPath(output.Trim().Trim('"'));
        if (full.Equals(content, StringComparison.OrdinalIgnoreCase) || full.StartsWith(content + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("输出目录不能放在项目 Content 内。");
        if (File.Exists(full)) throw new IOException("输出路径是文件，需要新的空目录: " + full);
        // Each run owns its directory; never mix a previous run's metadata with a new one.
        if (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any()) throw new IOException("输出目录非空，请选择新的空目录: " + full);
        return full;
    }

    public static SortedDictionary<string, InspectFileResult> Read(InspectRequest request, string content)
    {
        var results = new SortedDictionary<string, InspectFileResult>(StringComparer.Ordinal);
        // No DataLayer filter is applied: every caller-selected file is read in isolation.
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in request.Files)
        {
            var file = Path.GetFullPath(raw.Trim().Trim('"'));
            try
            {
                if (!File.Exists(file)) throw new IOException("文件不存在: " + file);
                var read = AssetInspector.ReadActors(file, content, allowed, includeTransform: true);
                results[raw] = new(read.Actors, read.Issues);
            }
            catch (Exception ex)
            {
                var relative = Path.GetRelativePath(content, file).Replace('\\', '/');
                results[raw] = new([], [new ScanIssue(relative, "", "parse_failed", ex.GetBaseException().Message)]);
            }
        }
        return results;
    }
}
