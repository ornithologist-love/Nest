namespace SkillsManager;

/// <summary>Stable internal status/diff ids stay Chinese; only display text is localized.</summary>
internal static class SkillLabels
{
    internal const string SourceName = "技能源";

    internal const string StatusNotInstalled = "未安装";
    internal const string StatusUnmanaged = "未纳管";
    internal const string StatusManaged = "已纳管";
    internal const string StatusInSync = "与源一致";
    internal const string StatusUpdatable = "可更新";
    internal const string StatusLocalChanges = "目标有本地修改";
    internal const string StatusConflictBoth = "冲突 · 两边都有改动";
    internal const string StatusUnknownAge = "内容不同 · 新旧未知";
    internal const string StatusNameConflict = "冲突 · 同名目录";
    internal const string StatusCurrentCopy = "当前副本";
    internal const string StatusSameContent = "内容一致";

    internal const string DiffAdded = "新增";
    internal const string DiffRemoved = "移除";
    internal const string DiffModified = "修改";

    internal static string Location(string name) =>
        name == SourceName ? Tr("location.source") : name;

    internal static string Status(string status) => status switch
    {
        StatusNotInstalled => Tr("status.notInstalled"),
        StatusUnmanaged => Tr("status.unmanaged"),
        StatusManaged => Tr("status.managed"),
        StatusInSync => Tr("status.inSync"),
        StatusUpdatable => Tr("status.updatable"),
        StatusLocalChanges => Tr("status.localChanges"),
        StatusConflictBoth => Tr("status.conflictBoth"),
        StatusUnknownAge => Tr("status.unknownAge"),
        StatusNameConflict => Tr("status.nameConflict"),
        StatusCurrentCopy => Tr("status.currentCopy"),
        StatusSameContent => Tr("status.sameContent"),
        _ => status
    };

    internal static string DiffState(string state) => state switch
    {
        DiffAdded => Tr("diff.added"),
        DiffRemoved => Tr("diff.removed"),
        DiffModified => Tr("diff.modified"),
        _ => state
    };

    internal static bool IsConflict(string status) => status.StartsWith("冲突", StringComparison.Ordinal);

    internal static bool IsReservedToolName(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return true;
        return label is "全部技能" or "已纳管" or "未纳管" or "需处理" or "技能源"
            or "All skills" or "Managed" or "Unmanaged" or "Needs attention" or "Skill source"
            || label.Equals(Tr("scope.allName"), StringComparison.OrdinalIgnoreCase)
            || label.Equals(Tr("status.managed"), StringComparison.OrdinalIgnoreCase)
            || label.Equals(Tr("status.unmanaged"), StringComparison.OrdinalIgnoreCase)
            || label.Equals(Tr("scope.attentionName"), StringComparison.OrdinalIgnoreCase)
            || label.Equals(Tr("location.source"), StringComparison.OrdinalIgnoreCase);
    }
}
