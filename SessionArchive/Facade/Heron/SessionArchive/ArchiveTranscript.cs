using System.Text;

namespace Heron.Plugins.SessionArchive;

internal sealed record ArchiveTranscript(string Text, int[] SectionStarts, int MatchOffset)
{
    internal static ArchiveTranscript Build(List<Message> messages, string query, CancellationToken token)
    {
        var text = new StringBuilder();
        var sections = new List<int>();
        var match = -1;
        foreach (var message in ToolTranscript.CompactDisplay(messages, token))
        {
            token.ThrowIfCancellationRequested();
            if (text.Length != 0)
            {
                text.Append("\n\n");
                sections.Add(text.Length);
            }
            var role = message.Role switch { "user" or "assistant" or "tool" => ArchiveLibrary.DisplayLabel(message.Role), _ => Tr("archive.role.message") };
            if (message.Role == "tool") text.Append("> ");
            else text.Append("### ").Append(role).Append("\n\n");
            var at = match < 0 && query.Length > 0 ? message.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) : -1;
            if (at >= 0)
                match = text.Length + at;
            text.Append(message.Text);
        }
        return new(text.ToString(), sections.ToArray(), match);
    }
}
