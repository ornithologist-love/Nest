using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace OpenMind.MindView;

public enum TopicReferenceKind { MindMap, Markdown, Web }

public sealed record TopicReference(TopicReferenceKind Kind, string Target, string Label)
{
    internal static TopicReference? Create(string? value, string? label = null)
    {
        var target = value?.Trim();
        if (string.IsNullOrEmpty(target)) return null;
        try
        {
            if (WebAddress(target) is { } url)
                return Checked(new(TopicReferenceKind.Web, url.AbsoluteUri, LabelOr(label, url.Host)));
            if (!IsLocalPath(target) || !Path.IsPathFullyQualified(target) || FileKind(target) is not { } kind) return null;
            return Checked(new(kind, Path.GetFullPath(target), LabelOr(label, Path.GetFileNameWithoutExtension(target))));
        }
        catch (ArgumentException) { return null; }
    }

    [JsonIgnore]
    internal string Category => Kind switch
    {
        TopicReferenceKind.MindMap => Tr("refs.mindMap"), TopicReferenceKind.Markdown => "Markdown",
        _ => Tr("refs.web")
    };

    [JsonIgnore]
    internal bool IsValid => !string.IsNullOrWhiteSpace(Label) && Label.Length <= 120 && !Label.Any(char.IsControl)
        && !string.IsNullOrWhiteSpace(Target) && Target.Length <= 4096 && !Target.Any(char.IsControl)
        && (Kind == TopicReferenceKind.Web ? WebAddress(Target) != null : IsLocalPath(Target) && FileKind(Target) == Kind);

    private static bool IsLocalPath(string value) => !value.StartsWith("//", StringComparison.Ordinal)
        && !value.StartsWith(@"\\", StringComparison.Ordinal)
        && (!Path.IsPathRooted(value) || Path.IsPathFullyQualified(value))
        && (value.IndexOf(':') < 0 || (OperatingSystem.IsWindows() && value.IndexOf(':') == 1 && value.LastIndexOf(':') == 1));

    internal static Uri? WebAddress(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && !value.Contains('\\') ? uri : null;

    private static TopicReferenceKind? FileKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".omind" => TopicReferenceKind.MindMap, ".md" or ".markdown" => TopicReferenceKind.Markdown, _ => null
    };

    private static TopicReference? Checked(TopicReference item) => item.IsValid ? item : null;
    private static string LabelOr(string? label, string fallback) => string.IsNullOrWhiteSpace(label)
        ? fallback[..Math.Min(120, fallback.Length)] : label.Trim();

    internal static string? ResolveFile(TopicReference item, string? document)
    {
        if (item.Kind == TopicReferenceKind.Web || !item.IsValid) return null;
        try
        {
            if (Path.IsPathFullyQualified(item.Target)) return Path.GetFullPath(item.Target);
            return document == null ? null : Path.GetFullPath(item.Target, Path.GetDirectoryName(Path.GetFullPath(document))!);
        }
        catch (ArgumentException) { return null; }
    }

    internal static TopicLayout AtDocument(TopicLayout layout, string document, bool saving)
    {
        if (layout.References.IsDefaultOrEmpty) return layout;
        var directory = Path.GetDirectoryName(Path.GetFullPath(document))!;
        return layout with { References = layout.References.Select(item => Convert(item)).ToImmutableArray() };

        TopicReference Convert(TopicReference item)
        {
            var path = item == null ? null : ResolveFile(item, document);
            return path == null ? item! : item! with { Target = saving ? Path.GetRelativePath(directory, path) : path };
        }
    }
}
