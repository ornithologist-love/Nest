using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heron.ClientControls.Text;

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

    internal static IImage? LoadMedia(string root, string url)
    {
        try
        {
            var path = Resolve(root, url, allowSvg: true);
            if (path is null) return null;
            if (!Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase)) return Load(root, url);
            SkillStore.CheckPath(path);
            using var stream = File.OpenRead(path);
            return stream.Length <= 256 * 1024 ? MarkdownSvg.Load(stream) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        { return null; }
    }

    internal static string? Resolve(string root, string url, bool allowSvg = false)
    {
        if (url.Length > 2048) return null;
        var relative = Uri.UnescapeDataString(url.Split('#', '?')[0]);
        var extension = Path.GetExtension(relative).ToLowerInvariant();
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.IndexOf('\0') >= 0 ||
            (extension is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp") && !(allowSvg && extension == ".svg"))) return null;
        var path = Path.GetFullPath(relative, root);
        var fromRoot = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(fromRoot) || fromRoot == ".." || fromRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return path;
    }
}
