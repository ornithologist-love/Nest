using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using GitDeck.Core;
using Heron.ClientControls.Localization;

namespace GitDeck.Common;

/// Prefer Windows-specific entries and fall back to the base key.
public static class L10n
{
    public const string English = TextCatalog.English;
    public const string ChineseSimplified = TextCatalog.ChineseSimplified;
    private const string LanguageKey = "language";

    private static TextCatalog? _catalog;
    public static TextCatalog Catalog => _catalog ?? Load(LanguageSetting);

    /// Saved preference: `system`, `en`, or `zh-Hans`. Changes take effect on restart, as on macOS.
    public static string LanguageSetting
    {
        get => Settings.GetString(LanguageKey) ?? TextCatalog.SystemLanguage;
        set => Settings.Set(LanguageKey, value);
    }

    /// Language selected for this run.
    public static string Language => Catalog.Language;

    public static void Initialize(string? overrideLanguage = null) => Load(overrideLanguage ?? LanguageSetting);

    private static TextCatalog Load(string setting)
    {
        var catalog = _catalog = TextCatalog.Load(typeof(L10n).Assembly, setting);
        HeronUAssetDiff.P4L10n.Initialize(catalog.Language);
        return catalog;
    }

    public static string Tr(string key, params object?[] args)
    {
        var catalog = Catalog;
        var format = catalog.Find(key + ".win") ?? catalog.Find(key);
        if (format is null) return key;
        return args.Length == 0 ? format : string.Format(catalog.FormatCulture, format, args);
    }

    /// Map core error types and arguments to user-facing messages, matching L10n.swift on macOS.
    public static string Message(Exception error) => error switch
    {
        CoreException.GitNotFound => Tr("error.gitNotFound"),
        CoreException.GitTooOld e => Tr("error.gitTooOld", e.found, e.required),
        CoreException.NotARepository e => Tr("error.notARepository", e.path),
        CoreException.CommandFailed e => CommandFailedMessage(e.stderr),
        CoreException.Parse e => Tr("error.parse", e.detail),
        CoreException.Io e => Tr("error.io", e.detail),
        CoreException.EmptyCommitMessage => Tr("error.emptyCommitMessage"),
        CoreException.NothingToCommit => Tr("error.nothingToCommit"),
        CoreException.InvalidBranchName e => Tr("ops.error.invalidName", e.name),
        CoreException.LocalChangesWouldBeOverwritten e => Tr("ops.error.overwritten", string.Join("\n", e.files)),
        CoreException.BranchNotFullyMerged e => Tr("ops.delete.notMerged.title", e.name),
        CoreException.NoUpstream e => Tr("ops.error.noUpstream", e.branch),
        CoreException.DetachedHead => Tr("ops.error.detachedHead"),
        CoreException.PushRejected e => Tr("ops.error.pushRejected", e.reason),
        CoreException.AuthenticationFailed e => Tr("ops.error.auth", e.detail),
        CoreException.InvalidTagName e => Tr("ops.error.invalidTagName", e.name),
        CoreException.RebaseWithMerges => Tr("ops.error.rebaseWithMerges"),
        CoreException.InvalidRebasePlan e => Tr("ops.error.invalidRebasePlan", e.detail),
        CoreException.AiNetwork e => Tr("ai.error.network", e.detail),
        CoreException.AiAuthenticationFailed e => Tr("ai.error.auth", e.message),
        CoreException.AiRequestFailed { status: 429 } e => Tr("ai.error.rateLimited", e.message),
        CoreException.AiRequestFailed { status: 529 or 503 } e => Tr("ai.error.overloaded", e.message),
        CoreException.AiRequestFailed e => Tr("ai.error.request", e.status.ToString(CultureInfo.InvariantCulture), e.message),
        CoreException.AiRefused e => Tr("ai.error.refused", e.category ?? "-"),
        CoreException.AiInvalidResponse e => Tr("ai.error.invalidResponse", e.detail),
        CoreException.AiCliNotFound e => Tr("ai.error.cliNotFound", e.name),
        CoreException.AiCliFailed e => Tr("ai.error.cliFailed", e.message),
        CoreException.AiCancelled => Tr("ai.error.cancelled"),
        _ => error.Message,
    };

    /// Describe Git command failures consistently with `commandFailedMessage` on macOS.
    internal static string CommandFailedMessage(string stderr)
    {
        var detail = GitErrorDetail(stderr);
        if (UnknownRevision(detail) is { Length: > 0 } revision)
            return Tr("error.unknownRevision", revision);
        if (LooksLikeUnknownRevision(detail))
            return Tr("error.unknownRevisionGeneric");
        return string.IsNullOrEmpty(detail) ? Tr("error.commandFailedGeneric") : detail;
    }

    /// Strip Git severity prefixes so the dialog does not look like an application crash.
    internal static string GitErrorDetail(string stderr)
    {
        var lines = new List<string>();
        foreach (var raw in stderr.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = StripGitSeverityPrefix(raw);
            if (line.Length > 0) lines.Add(line);
        }
        return string.Join("\n", lines);
    }

    private static readonly string[] GitSeverityPrefixes =
    [
        "fatal:", "error:", "warning:", "hint:",
        "致命错误：", "错误：", "警告：", "提示：",
    ];

    private static string StripGitSeverityPrefix(string line)
    {
        line = line.Trim();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var prefix in GitSeverityPrefixes)
            {
                var matches = prefix.All(c => c <= 127)
                    ? line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    : line.StartsWith(prefix, StringComparison.Ordinal);
                if (!matches) continue;
                line = line[prefix.Length..].Trim();
                changed = true;
                break;
            }
        }
        return line;
    }

    private static readonly Regex[] UnknownRevisionRegexes =
    [
        new(@"could not parse object '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"invalid object name '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"invalid object name ([0-9a-fA-F]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"bad revision '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"bad object '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"ambiguous argument '([^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"无法解析对象\s*['「『“]([^'」』”]+)['」』”]", RegexOptions.Compiled),
    ];

    private static string? UnknownRevision(string detail)
    {
        foreach (var regex in UnknownRevisionRegexes)
        {
            var match = regex.Match(detail);
            if (match.Success && match.Groups.Count > 1)
            {
                var revision = match.Groups[1].Value.Trim();
                if (revision.Length > 0) return revision;
            }
        }
        return null;
    }

    private static readonly Regex UnknownRevisionGenericRegex =
        new(@"needed a single revision|unknown revision", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool LooksLikeUnknownRevision(string detail) =>
        UnknownRevisionGenericRegex.IsMatch(detail);
}
