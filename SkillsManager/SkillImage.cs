using Avalonia.Media.Imaging;

namespace SkillsManager;

// Do not fetch arbitrary image URLs or read paths outside the selected skill.
internal static class SkillImage
{
    private const int MaxBytes = 8 * 1024 * 1024;
    internal static Bitmap? Load(string root, string url)
    {
        try
        {
            var path = Resolve(root, url);
            if (path is null) return null;
            SkillStore.CheckPath(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes) return null;
            return Bitmap.DecodeToWidth(stream, 540);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return null; }
    }

    internal static string? Resolve(string root, string url)
    {
        if (url.Length > 2048) return null;
        var relative = Uri.UnescapeDataString(url.Split('#', '?')[0]);
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.IndexOf('\0') >= 0 ||
            Path.GetExtension(relative).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp")) return null;
        var path = Path.GetFullPath(relative, root);
        var fromRoot = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(fromRoot) || fromRoot == ".." || fromRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return path;
    }
}
