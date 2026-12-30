using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenMind;
using OpenMind.MindView;
using OpenMind.Services;
using static OpenMind.L10n;

namespace OpenMindCLI;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private static string Usage => Tr("cli.usage");

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        L10n.Initialize(LanguageSettings.ResolveDataDirectory());
        return Run(args, Console.Out, Console.Error);
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        L10n.Initialize(L10n.DataDirectory ?? LanguageSettings.ResolveDataDirectory());
        if (args is [] or ["--help"] or ["-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            if (args.Length < 2 || !MindMapFileFormatRegistry.IsNativeDocument(args[1]))
                throw new ArgumentException(Tr("cli.needOmind"));
            var command = args[0];
            if (command is not ("tree" or "find" or "set" or "add")) throw new ArgumentException(Tr("cli.unknownCommand"));
            var path = Path.GetFullPath(args[1]);
            if (command is "tree" or "find")
            {
                if (command == "tree" && args.Length != 2 || command == "find" && (args.Length != 3 || string.IsNullOrWhiteSpace(args[2])))
                    throw new ArgumentException(Tr("cli.query"));
                var (root, revision) = DocumentFileStore.Read(path, stream => MindMapDocumentCodec.FromPackage(stream, path));
                var nodes = Enumerate(root, "0").Select(item => Describe(item.Path, item.Node));
                if (command == "find")
                    nodes = nodes.Where(node => node.Title.Contains(args[2], StringComparison.OrdinalIgnoreCase)
                        || node.Note.Contains(args[2], StringComparison.OrdinalIgnoreCase));
                Write(output, new { version = revision, nodes });
                return 0;
            }

            if (args.Length < 3) throw new ArgumentException(Tr("cli.needPath"));
            var options = EditOptions.Parse(args.AsSpan(3), command);
            var (document, version) = DocumentFileStore.Read(path, stream => MindMapDocumentCodec.FromPackage(stream, path));
            if (!string.Equals(version, options.Expect, StringComparison.OrdinalIgnoreCase))
                throw new DocumentVersionConflictException(path);
            var nodePath = args[2];
            var target = Resolve(document, nodePath);
            NodeView? before = null;
            NodeView after;
            if (command == "set")
            {
                before = Describe(nodePath, target);
                if (options.Title != null) target.Title = options.Title;
                if (options.Note != null) target.Note = options.Note;
                after = Describe(nodePath, target);
            }
            else
            {
                var node = new MindMapNode(options.Title!) { Note = options.Note ?? string.Empty };
                target.Children.Add(node);
                after = Describe($"{nodePath}/{target.Children.Count}", node);
            }
            var changed = before != after;
            if (changed && !options.DryRun)
                version = DocumentFileStore.Save(path, version, MindMapDocumentCodec.CapturePackageWriter(document, path));
            Write(output, new { version, dryRun = options.DryRun, changed, before, after });
            return 0;
        }
        catch (DocumentVersionConflictException ex) { error.WriteLine(ex.Message); return 3; }
        catch (ArgumentException ex) { error.WriteLine(ex.Message); error.WriteLine(Usage); return 2; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        { error.WriteLine(ex.Message); return 1; }
    }

    private static void Write(TextWriter output, object value) => output.WriteLine(JsonSerializer.Serialize(value, Json));

    private static MindMapNode Resolve(MindMapNode root, string path)
    {
        var parts = path.Split('/');
        if (parts[0] != "0") throw new ArgumentException(Tr("cli.pathRoot"));
        var node = root;
        foreach (var part in parts.Skip(1))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index <= 0 || index > node.Children.Count || part != index.ToString(CultureInfo.InvariantCulture))
                throw new ArgumentException(Tr("cli.missingNode", path));
            node = node.Children[index - 1];
        }
        return node;
    }

    private static IEnumerable<(string Path, MindMapNode Node)> Enumerate(MindMapNode node, string path)
    {
        yield return (path, node);
        for (var i = 0; i < node.Children.Count; i++)
            foreach (var child in Enumerate(node.Children[i], $"{path}/{i + 1}")) yield return child;
    }

    private sealed record NodeView(string Path, string Title, string Note, int ChildCount);
    private static NodeView Describe(string path, MindMapNode node) => new(path, node.Title, node.Note, node.Children.Count);

    private sealed record EditOptions(string Expect, string? Title, string? Note, bool DryRun)
    {
        internal static EditOptions Parse(ReadOnlySpan<string> args, string command)
        {
            string? expect = null, title = null, note = null;
            var dryRun = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (!seen.Add(option)) throw new ArgumentException(Tr("cli.dupOption", option));
                if (option == "--dry-run") { dryRun = true; continue; }
                if (option is not ("--expect" or "--title" or "--note") || i + 1 >= args.Length)
                    throw new ArgumentException(Tr("cli.badOption", option));
                var value = args[++i];
                if (option == "--expect") expect = value;
                else if (option == "--title") title = value;
                else note = value;
            }
            if (expect == null || expect.Length != 64 || !expect.All(Uri.IsHexDigit))
                throw new ArgumentException(Tr("cli.expect"));
            if (title?.IndexOfAny(['\n', '\r']) >= 0) throw new ArgumentException(Tr("cli.titleNewline"));
            if (command == "add" && string.IsNullOrWhiteSpace(title)) throw new ArgumentException(Tr("cli.addTitle"));
            if (command == "set" && title == null && note == null) throw new ArgumentException(Tr("cli.setFields"));
            return new(expect, title, note, dryRun);
        }
    }
}
