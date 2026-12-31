using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HeronSourceControl.Perforce;

namespace HeronUAssetDiff;

/// <summary>
/// 工具内的 CL 编辑操作：新建、改描述、把文件在 CL 之间移动。
/// 表单走 P4Transport，移动文件和其他本地操作共用 UTF-8 文件列表。
/// </summary>
public static partial class P4ChangelistCommands
{
    public sealed record Result(bool Success, string Message, int ChangeNumber = 0);

    /// <summary>
    /// 新建 change。先建空 CL，随后由调用方 <see cref="MoveFilesAsync"/> 搬文件进去——
    /// 与 P4V 的两步做法一致，避免一次表单里既建 CL 又背上文件列表。
    /// </summary>
    public static async Task<Result> CreateAsync(
        P4WorkspaceRecord workspace, string description, CancellationToken token)
    {
        var form = BuildForm("new", description);
        var outcome = await Transport(workspace).WriteChangeSpec(Context(workspace), form, token).ConfigureAwait(false);
        if (!outcome.Success) return new(false, Tr("changelists.createFailed", outcome.Detail));
        var text = string.Join('\n', outcome.InfoLines);
        var match = ChangeCreatedPattern().Match(text);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var number))
            return new(false, Tr("changelists.createNoNumber", text));
        return new(true, Tr("changelists.created", number), number);
    }

    /// <summary>修改 CL 描述：读回原表单，只替换 Description，Files 原样保留。</summary>
    public static async Task<Result> UpdateDescriptionAsync(
        P4WorkspaceRecord workspace, int changeNumber, string description, CancellationToken token)
    {
        if (changeNumber <= 0) return new(false, Tr("changelists.needNumberedCl"));
        var transport = Transport(workspace);
        var context = Context(workspace);
        var read = await transport.ReadChangeSpec(context, changeNumber, token).ConfigureAwait(false);
        if (!read.Success) return new(false, Tr("changelists.readFailed", changeNumber, read.Detail));
        var updated = ReplaceDescription(read.Value, description);
        var write = await transport.WriteChangeSpec(context, updated, token).ConfigureAwait(false);
        if (!write.Success) return new(false, Tr("pending.updateDescriptionFailed", write.Detail));
        return new(true, Tr("changelists.descriptionUpdated", changeNumber), changeNumber);
    }

    /// <summary>
    /// 把若干 depot 文件挪到目标 CL。<c>reopen -c</c> 会把它们从原 CL 迁走，因此是“移动”不是“复制”。
    /// <paramref name="changeNumber"/> 为 0 表示移回 default。
    /// </summary>
    public static async Task<Result> MoveFilesAsync(
        P4WorkspaceRecord workspace, int changeNumber, IReadOnlyList<string> depotPaths, CancellationToken token)
    {
        if (changeNumber < 0) return new(false, Tr("changelists.invalidTarget"));
        if (depotPaths.Any(path => string.IsNullOrWhiteSpace(path) || !P4ChangelistSource.IsHistoryPath(path)))
            return new(false, Tr("changelists.moveExactFiles"));
        var distinct = depotPaths.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 0) return new(false, Tr("changelists.noFilesToMove"));

        try
        {
            await P4ChangelistSource.ReopenAsync(workspace, changeNumber, distinct, token).ConfigureAwait(false);
        }
        catch (IOException error)
        {
            return new(false, Tr("changelists.moveFailed", error.Message));
        }
        var target = changeNumber == 0 ? "default" : $"CL {changeNumber}";
        return new(true, Tr("changelists.movedCount", distinct.Length, target), changeNumber);
    }

    public static IP4Transport Transport(P4WorkspaceRecord workspace) => new P4CLITransport();

    public static P4CallContext Context(P4WorkspaceRecord workspace) => workspace.ToCallContext();

    /// <summary>
    /// 组装 change 表单。字段名与顺序按 p4 的 change spec：
    /// Description 每行必须缩进一个制表符，否则 p4 解析失败。
    /// </summary>
    private static string BuildForm(string change, string description)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Change:\t" + change);
        builder.AppendLine("Date:\t" + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", CultureInfo.InvariantCulture));
        builder.AppendLine("Description:");
        foreach (var line in description.ReplaceLineEndings("\n").Split('\n'))
            builder.AppendLine("\t" + line);
        builder.AppendLine("Files:");
        return builder.ToString();
    }

    /// <summary>把表单里 Description 段替换成新文本，其余字段原样保留。</summary>
    private static string ReplaceDescription(string form, string description)
    {
        var lines = form.ReplaceLineEndings("\n").Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimEnd().Equals("Description:", StringComparison.OrdinalIgnoreCase));
        if (start < 0) throw new IOException(Tr("changelists.formMissingDescription"));
        // The description ends at the next unindented "Field:". Description lines start with a tab, so they won't match.
        var end = start + 1;
        while (end < lines.Length && (lines[end].Length == 0 || char.IsWhiteSpace(lines[end][0]))) end++;

        var builder = new StringBuilder();
        for (var i = 0; i <= start; i++) builder.AppendLine(lines[i]);
        foreach (var line in description.ReplaceLineEndings("\n").Split('\n'))
            builder.AppendLine("\t" + line);
        builder.AppendLine();
        for (var i = end; i < lines.Length; i++) builder.AppendLine(lines[i]);
        return builder.ToString();
    }

    [GeneratedRegex(@"Change\s+(\d+)\s+created", RegexOptions.IgnoreCase)]
    private static partial Regex ChangeCreatedPattern();
}
