using System.Globalization;

namespace Heron.Plugins.SessionArchive;

/// <summary>
/// Optional UI text resolver. CLI, scheduled tasks and MCP leave this unset and keep the original wording.
/// Persist paths such as archive Markdown must not call <see cref="Resolve"/>.
/// </summary>
public static class ArchiveText
{
    private static Func<string, string, string>? _resolve;
    private static CultureInfo _formatCulture = CultureInfo.CurrentCulture;

    public static bool Enabled => _resolve != null;
    public static CultureInfo FormatCulture => _formatCulture;

    public static void Use(Func<string, string, string>? resolve, CultureInfo? formatCulture = null)
    {
        _resolve = resolve;
        _formatCulture = formatCulture ?? CultureInfo.CurrentCulture;
    }

    public static string Resolve(string key, string fallback)
    {
        var resolve = _resolve;
        if (resolve == null) return fallback;
        try
        {
            var text = resolve(key, fallback);
            return string.IsNullOrEmpty(text) ? fallback : text;
        }
        catch { return fallback; }
    }

    public static string Format(string key, string fallback, params object?[] args)
    {
        var culture = _resolve == null ? CultureInfo.CurrentCulture : _formatCulture;
        try { return string.Format(culture, Resolve(key, fallback), args); }
        catch { return string.Format(culture, fallback, args); }
    }
}
