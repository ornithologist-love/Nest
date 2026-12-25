using System.Text.RegularExpressions;

namespace Heron.Plugins.SessionArchive;

internal sealed partial class ArchiveLibrary
{
    // Only the published summary is returned. Evidence, past queries and source messages stay in the local panel.
    public object[] Recall(string workspace, string query, int limit, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length is 0 or > 256) throw new ArgumentException("Expected a short nonempty query.");
        var words = Regex.Split(query, @"[\s,，。；;]+").Where(word => word.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray();
        int Score(Entry row)
        {
            int Weight(string value) => row.Title.Contains(value, StringComparison.OrdinalIgnoreCase) ? 4 :
                row.Memory!.Summary.Contains(value, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return Weight(query) * 20 + words.Sum(Weight);
        }
        static string Clip(string value, int length) => value.Length <= length ? value :
            value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)] + "…";
        return Cards(token, workspace).Select(row => (row, score: Score(row))).Where(hit => hit.score > 0)
            .OrderByDescending(hit => hit.score).ThenByDescending(hit => hit.row.Time)
            .ThenBy(hit => hit.row.Key, StringComparer.Ordinal).Take(Math.Clamp(limit, 1, 8))
            .Select(hit => (object)new { id = hit.row.Key, title = Clip(hit.row.Title, 120), category = hit.row.Source,
                summary = Clip(hit.row.Memory!.Summary, 640), updated = hit.row.Time }).ToArray();
    }
}
