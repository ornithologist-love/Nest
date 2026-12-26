using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenMind.MindView;
using OpenMind.Services;

namespace OpenMindCLI;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private const string Usage = """
        OpenMindCLI tree FILE.omind
        OpenMindCLI find FILE.omind QUERY
        OpenMindCLI set FILE.omind NODE --expect VERSION [--title TEXT] [--note TEXT] [--dry-run]
        OpenMindCLI add FILE.omind PARENT --expect VERSION --title TEXT [--note TEXT] [--dry-run]

        节点路径从 0（根）开始，子节点路径如 0/1/2，编号从 1 开始。
        tree/find 返回 JSON 和版本号；编辑时必须传入同一版本的节点路径和 --expect。
        """;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        return Run(args, Console.Out, Console.Error);
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args is [] or ["--help"] or ["-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            if (args.Length < 2 || !MindMapFileFormatRegistry.IsNativeDocument(args[1]))
                throw new ArgumentException("请指定 .omind 文件；其他格式请先在 OpenMind 导入");
            var command = args[0];
            if (command is not ("tree" or "find" or "set" or "add")) throw new ArgumentException("未知命令");
            var path = Path.GetFullPath(args[1]);
            if (command is "tree" or "find")
            {
                if (command == "tree" && args.Length != 2 || command == "find" && (args.Length != 3 || string.IsNullOrWhiteSpace(args[2])))
                    throw new ArgumentException("tree 不需要查询词；find 需要一个非空查询词");
                var (root, revision) = DocumentFileStore.Read(path, stream => MindMapDocumentCodec.FromPackage(stream, path));
                var nodes = Enumerate(root, "0").Select(item => Describe(item.Path, item.Node));
                if (command == "find")
                    nodes = nodes.Where(node => node.Title.Contains(args[2], StringComparison.OrdinalIgnoreCase)
                        || node.Note.Contains(args[2], StringComparison.OrdinalIgnoreCase));
                Write(output, new { version = revision, nodes });
                return 0;
            }

            if (args.Length < 3) throw new ArgumentException("请指定节点路径");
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
        if (parts[0] != "0") throw new ArgumentException("节点路径必须从 0 开始");
        var node = root;
        foreach (var part in parts.Skip(1))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index <= 0 || index > node.Children.Count || part != index.ToString(CultureInfo.InvariantCulture))
                throw new ArgumentException($"找不到节点：{path}");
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
                if (!seen.Add(option)) throw new ArgumentException($"参数重复：{option}");
                if (option == "--dry-run") { dryRun = true; continue; }
                if (option is not ("--expect" or "--title" or "--note") || i + 1 >= args.Length)
                    throw new ArgumentException($"未知参数或缺少参数值：{option}");
                var value = args[++i];
                if (option == "--expect") expect = value;
                else if (option == "--title") title = value;
                else note = value;
            }
            if (expect == null || expect.Length != 64 || !expect.All(Uri.IsHexDigit))
                throw new ArgumentException("--expect 必须是 tree/find 返回的 64 位十六进制版本号");
            if (title?.IndexOfAny(['\n', '\r']) >= 0) throw new ArgumentException("标题不能换行；多行内容请放入备注");
            if (command == "add" && string.IsNullOrWhiteSpace(title)) throw new ArgumentException("add 需要非空 --title");
            if (command == "set" && title == null && note == null) throw new ArgumentException("set 至少需要 --title 或 --note");
            return new(expect, title, note, dryRun);
        }
    }
}
