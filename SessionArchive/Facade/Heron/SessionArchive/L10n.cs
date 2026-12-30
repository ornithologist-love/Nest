global using static Heron.Plugins.SessionArchive.L10n;
using System.Globalization;
using Heron.ClientControls.Localization;

namespace Heron.Plugins.SessionArchive;

/// <summary>UI text for Session Archive. Language is chosen before views load.</summary>
public static class L10n
{
    private static TextCatalog? _catalog;

    public static TextCatalog Catalog => _catalog ?? Initialize(null);

    public static TextCatalog Initialize(string? memoryDirectory)
    {
        var setting = UiLanguage.Read(memoryDirectory);
        var catalog = _catalog = TextCatalog.Load(typeof(L10n).Assembly, setting);
        ArchiveText.Use((key, fallback) => catalog.Find(key) ?? fallback, catalog.FormatCulture);
        return catalog;
    }

    public static string Tr(string key) => Catalog[key];
    public static string Tr(string key, params object?[] args) => Catalog.Format(key, args);

    internal static string DisplaySource(string source) => source switch
    {
        "经验" => Tr("memory.category.lesson"),
        "复盘" => Tr("memory.category.regret"),
        "易错点" => Tr("memory.category.pitfall"),
        "偏好" => Tr("memory.category.preference"),
        "约束" => Tr("memory.category.constraint"),
        "事实" => Tr("memory.category.fact"),
        "个人偏好 / 对话事实" => Tr("memory.category.chat"),
        _ => source
    };

    internal static string DisplayWorkspace(string workspace) =>
        workspace == "未指定工作区" ? Tr("archive.workspace.unspecified") : workspace;

    internal static string DisplayCaption(Entry entry)
    {
        var source = DisplaySource(entry.Source);
        return string.Join("  ·  ", new[]
        {
            entry.Automation ? Tr("archive.caption.automation", source) : source,
            DisplayWorkspace(Path.GetFileName(entry.Workspace.TrimEnd('/', '\\'))),
            entry.Time == default ? "" : entry.Time.ToLocalTime().ToString("MM-dd", Catalog.FormatCulture)
        }.Where(s => s.Length > 0));
    }

    internal static string QueryError(Exception error) =>
        error is MemoryQueryException query && query.Key.Length > 0 ? Catalog.Find(query.Key) ?? query.Message
        : error.Message;
}
