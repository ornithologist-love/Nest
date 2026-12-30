namespace OpenMind;

/// <summary>Recognizes preset badges saved in either language.</summary>
internal static class DefaultTitles
{
    private static readonly (string Chinese, string English)[] Badges =
    [
        ("待办", "To-do"), ("进行中", "Doing"), ("已完成", "Done"), ("重点", "Key"),
        ("紧急", "Urgent"), ("待确认", "Pending"), ("搁置", "Parked"),
    ];

    internal static bool BadgeEquals(string? stored, string chinese, string english) =>
        stored?.Trim() is { Length: > 0 } text
        && (string.Equals(text, chinese, StringComparison.Ordinal) || string.Equals(text, english, StringComparison.OrdinalIgnoreCase));

    internal static bool SameBadge(string? stored, string? displayed) =>
        string.Equals(stored, displayed, StringComparison.Ordinal)
        || Badges.Any(b => BadgeEquals(stored, b.Chinese, b.English) && BadgeEquals(displayed, b.Chinese, b.English));
}
