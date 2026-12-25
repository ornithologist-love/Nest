using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;

namespace SkillsManager;

internal sealed class MarkdownCodeBlock
{
    private readonly DocumentHighlighter highlighter;
    private readonly TextDocument document;
    internal int Start { get; }
    internal int End { get; }

    private MarkdownCodeBlock(string text, int start, int end, IHighlightingDefinition grammar)
    {
        Start = start;
        End = end;
        document = new TextDocument(text[start..end]);
        highlighter = new DocumentHighlighter(document, grammar);
    }

    internal static MarkdownCodeBlock? Create(string text, MarkdownLayout.Mark mark)
    {
        var language = mark.Language?.Trim().ToLowerInvariant();
        var extension = language switch
        {
            "csharp" or "cs" or "c#" => "cs", "c++" or "cpp" or "cxx" => "cpp",
            "javascript" or "js" or "jsx" or "node" => "js", "typescript" or "ts" or "tsx" => "ts",
            "shell" or "sh" or "bash" or "zsh" or "shellscript" => "sh", "powershell" or "ps" or "ps1" or "pwsh" => "ps1",
            "python" or "py" => "py", "yml" or "yaml" => "yaml", "jsonc" or "json5" => "json",
            "c" or "css" or "html" or "xml" or "json" or "ini" or "java" or "sql" or "go" or "rs" or "rust" => language,
            _ => null
        };
        if (extension is null || mark.End - mark.Start > 128 * 1024) return null;
        var grammar = SkillTextEditor.ResolveSyntax("snippet." + (extension == "rust" ? "rs" : extension));
        return grammar is null ? null : new(text, mark.Start, mark.End, grammar);
    }

    internal IEnumerable<(int Start, int End, string Brush)> OnLine(int beginning)
    {
        var local = beginning - Start;
        if (local < 0 || beginning >= End) yield break;
        var line = document.GetLineByOffset(local);
        foreach (var section in highlighter.HighlightLine(line.LineNumber).Sections)
        {
            var name = section.Color.Name ?? "";
            var role = name switch
            {
                _ when name.Contains("Comment", StringComparison.OrdinalIgnoreCase) => "Comment",
                "String" or "Character" or "Char" or "AttributeValue" or "CData" or "Regex" => "String",
                "Number" or "NumberLiteral" or "Digits" => "Number",
                "Preprocessor" or "DocType" or "XmlDeclaration" => "Directive",
                "FieldName" or "AttributeName" or "XmlTag" => "Field",
                "ControlFlow" or "LoopKeywords" or "JumpKeywords" or "ExceptionHandling" => "Flow",
                "Type" or "TypeKeywords" => "Type",
                "MethodName" => "Callable",
                "Bool" or "Null" or "BooleanConstants" or "TrueFalse" or "JavaScriptLiterals" or "Variable" => "Keyword",
                _ when name.Contains("Keyword", StringComparison.OrdinalIgnoreCase) => "Keyword",
                _ => null
            };
            if (role is not null) yield return (Start + section.Offset, Start + section.Offset + section.Length, "Syntax" + role + "Brush");
        }
    }

    internal void Dispose() => highlighter.Dispose();
}
