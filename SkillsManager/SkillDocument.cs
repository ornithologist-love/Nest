using Avalonia.Controls;
using Heron.ClientControls.Text;

namespace SkillsManager;

internal sealed record SkillMetadata(string? Name, string? Description, string RawFrontMatter, int BodyOffset);

internal static class SkillDocument
{
    internal static async Task<string> ReadAsync(Skill skill, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(skill.Folder, "SKILL.md");
        SkillStore.CheckPath(path);
        return await File.ReadAllTextAsync(path, cancellationToken);
    }

    internal static string ReadSummary(Skill skill)
    {
        try
        {
            var path = Path.Combine(skill.Folder, "SKILL.md");
            SkillStore.CheckPath(path);
            if (!File.Exists(path)) return "";
            using var reader = new StreamReader(path);
            var buffer = new char[4096];
            var count = reader.Read(buffer, 0, buffer.Length);
            var head = new string(buffer, 0, count);
            var meta = ParseMetadata(head);
            if (!string.IsNullOrWhiteSpace(meta.Description)) return meta.Description;
            foreach (var raw in head[meta.BodyOffset..].Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("```")) continue;
                return line.Length > 140 ? line[..140] + "…" : line;
            }
            return "";
        }
        catch { return ""; }
    }

    // Preserve the exact front matter, including its original line endings.
    internal static int BodyOffset(string text) => MarkdownLayout.FrontMatterEnd(text);

    internal static SkillMetadata ParseMetadata(string text)
    {
        var offset = BodyOffset(text);
        if (offset == 0) return new(null, null, "", 0);
        var raw = text[..offset];
        string? name = null;
        string? description = null;
        var lines = raw.Replace("\r\n", "\n").Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed is "---" or "...") break;
            if (lines[i].Length > 0 && char.IsWhiteSpace(lines[i][0])) continue;
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var key = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();
            if (value is "|" or ">" or "|-" or ">-")
            {
                var block = new List<string>();
                while (i + 1 < lines.Length)
                {
                    var next = lines[i + 1];
                    if (next.Trim() is "---" or "...") break;
                    if (next.Length > 0 && !char.IsWhiteSpace(next[0])) break;
                    block.Add(next.Trim());
                    i++;
                }
                value = string.Join(' ', block.Where(s => s.Length > 0));
            }
            else
            {
                value = Unquote(value);
            }
            if (key.Equals("name", StringComparison.OrdinalIgnoreCase)) name = value;
            else if (key.Equals("description", StringComparison.OrdinalIgnoreCase)) description = value;
        }
        return new(name, description, raw, offset);

        static string Unquote(string s)
        {
            if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
                return s[1..^1];
            return s;
        }
    }
}

internal sealed class SkillTextEditor : TextCanvas
{
    private static readonly Dictionary<string, AvaloniaEdit.Highlighting.IHighlightingDefinition?> Grammars = new(StringComparer.OrdinalIgnoreCase);

    internal static AvaloniaEdit.Highlighting.IHighlightingDefinition? ResolveSyntax(string fileName)
    {
        if (Grammars.TryGetValue(fileName, out var grammar)) return grammar;
        // TextCanvas owns the Heron grammar aliases; probing a lightweight editor does not attach a visual.
        var probe = new SkillTextEditor("", readOnly: true, markdown: false);
        probe.SetSyntax(fileName);
        return Grammars[fileName] = probe.SyntaxHighlighting;
    }

    internal void ApplySyntax(string fileName) => SetSyntax(fileName);

    internal SkillTextEditor(string text, bool readOnly, bool markdown = true)
    {
        Text = text;
        IsReadOnly = readOnly;
        WordWrap = true;
        ShowLineNumbers = true;
        if (markdown) SetSyntax("SKILL.md");
        if (readOnly) return;
        var menu = new ContextMenu();
        Add("撤销", () => Undo());
        Add("重做", () => Redo());
        Add("剪切", Cut);
        Add("复制", Copy);
        Add("粘贴", Paste);
        Add("全选", SelectAll);
        ContextMenu = menu;

        void Add(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }
}
