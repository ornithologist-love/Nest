using System.Globalization;

namespace HeronSourceControl.Perforce;

/// <summary>
/// Optional translation of the library's own messages. Without a resolver every message keeps its
/// original Simplified Chinese wording, so existing consumers are unaffected.
/// </summary>
public static class P4Text
{
    private static Func<string, string?>? _resolve;
    private static IFormatProvider? _culture;

    /// <summary>Installs a lookup from message key to a .NET composite format string. <c>null</c> restores the defaults.</summary>
    public static void Use(Func<string, string?>? resolve, IFormatProvider? culture = null)
    {
        _culture = culture;
        _resolve = resolve;
    }

    internal static string Tr(string key, string fallback) => _resolve?.Invoke(key) ?? fallback;

    internal static string Tr(string key, string fallback, params object?[] args) =>
        string.Format(_culture ?? CultureInfo.CurrentCulture, _resolve?.Invoke(key) ?? fallback, args);
}
