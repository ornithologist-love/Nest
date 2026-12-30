using System.Text;
using System.Text.RegularExpressions;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

public readonly record struct InlinePart(string Text, bool Changed);

internal static partial class DiffInteraction
{
    private const int MaxAlignmentCells = 16_384;
    private const int MaxTokenizedLength = 65_536;
    private const int MaxSummaryFields = 50;
    private const int MaxSummaryValueLength = 240;

    public static string LocalSuffix => Tr("diff.localSuffix");

    public static bool IsLocalDisplay(string spec) =>
        spec.StartsWith("//", StringComparison.Ordinal) && spec.EndsWith(LocalSuffix, StringComparison.Ordinal);

    public static string? Revision(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;

        if (IsLocalDisplay(path)) return Tr("common.local");
        var name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var groups = RevisionPattern().Match(name).Groups;
        if (groups["shelf"].Success) return Tr("diff.shelvedCl", groups["shelf"].Value);
        return groups["revision"].Success ? "#" + groups["revision"].Value : null;
    }

    public static string? RevisionPair(string? before, string? after)
    {
        var left = Revision(before);
        var right = Revision(after);
        return left != null && right != null ? $"{left} → {right}" : left ?? right;
    }

    [GeneratedRegex(@"(?:@=(?<shelf>[1-9][0-9]*)|#(?<revision>[1-9][0-9]*)(?:\.(?:uasset|umap|uexp))?|-r(?<revision>[1-9][0-9]*)\.(?:uasset|umap|uexp))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RevisionPattern();

    public static (IReadOnlyList<InlinePart> Left, IReadOnlyList<InlinePart> Right) Inline(string? left, string? right)
    {
        left ??= "";
        right ??= "";
        var before = new InlineText();
        var after = new InlineText();

        if (left == right || left.Length > MaxTokenizedLength || right.Length > MaxTokenizedLength)
        {
            AppendReplacement(left, right, before, after);
        }
        else
        {
            var leftTokens = Tokenize(left);
            var rightTokens = Tokenize(right);
            var prefix = 0;
            while (prefix < leftTokens.Count && prefix < rightTokens.Count && leftTokens[prefix] == rightTokens[prefix])
                before.Append(leftTokens[prefix++]);
            after.Append(string.Concat(rightTokens.Take(prefix)));

            var leftEnd = leftTokens.Count;
            var rightEnd = rightTokens.Count;
            while (leftEnd > prefix && rightEnd > prefix && leftTokens[leftEnd - 1] == rightTokens[rightEnd - 1])
            {
                leftEnd--;
                rightEnd--;
            }

            AlignMiddle(leftTokens, rightTokens, prefix, leftEnd, rightEnd, before, after);
            before.Append(string.Concat(leftTokens.Skip(leftEnd)));
            after.Append(string.Concat(rightTokens.Skip(rightEnd)));
        }

        return (before.Finish(), after.Finish());
    }

    private static List<string> Tokenize(string value)
    {
        var tokens = new List<string>();
        for (var start = 0; start < value.Length;)
        {
            var end = start + 1;
            if (char.IsLetterOrDigit(value[start]))
            {
                while (end < value.Length && char.IsLetterOrDigit(value[end]))
                    end++;
            }
            else if (char.IsWhiteSpace(value[start]))
            {
                while (end < value.Length && char.IsWhiteSpace(value[end]))
                    end++;
            }
            else if (char.IsHighSurrogate(value[start]) && end < value.Length && char.IsLowSurrogate(value[end]))
            {
                end++;
            }
            tokens.Add(value[start..end]);
            start = end;
        }
        return tokens;
    }

    private static void AlignMiddle(List<string> left, List<string> right, int start, int leftEnd, int rightEnd,
        InlineText before, InlineText after)
    {
        var leftCount = leftEnd - start;
        var rightCount = rightEnd - start;
        if (leftCount == 0 || rightCount == 0 || (long)(leftCount + 1) * (rightCount + 1) > MaxAlignmentCells)
        {
            AppendReplacement(string.Concat(left.GetRange(start, leftCount)), string.Concat(right.GetRange(start, rightCount)), before, after);
            return;
        }

        var lengths = new int[leftCount + 1, rightCount + 1];
        for (var i = leftCount - 1; i >= 0; i--)
            for (var j = rightCount - 1; j >= 0; j--)
                lengths[i, j] = left[start + i] == right[start + j]
                    ? lengths[i + 1, j + 1] + 1
                    : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var leftIndex = 0;
        var rightIndex = 0;
        var leftGap = 0;
        var rightGap = 0;
        while (leftIndex < leftCount && rightIndex < rightCount)
        {
            var leftToken = left[start + leftIndex];
            if (leftToken == right[start + rightIndex])
            {
                FlushGap();
                before.Append(leftToken);
                after.Append(leftToken);
                leftGap = ++leftIndex;
                rightGap = ++rightIndex;
            }
            else if (lengths[leftIndex + 1, rightIndex] >= lengths[leftIndex, rightIndex + 1])
            {
                leftIndex++;
            }
            else
            {
                rightIndex++;
            }
        }

        leftIndex = leftCount;
        rightIndex = rightCount;
        FlushGap();

        void FlushGap()
        {
            var leftText = string.Concat(left.GetRange(start + leftGap, leftIndex - leftGap));
            var rightText = string.Concat(right.GetRange(start + rightGap, rightIndex - rightGap));
            AppendReplacement(leftText, rightText, before, after);
        }
    }

    private static void AppendReplacement(string left, string right, InlineText before, InlineText after)
    {
        var prefix = 0;
        while (prefix < left.Length && prefix < right.Length && left[prefix] == right[prefix])
            prefix++;
        if (prefix > 0 && char.IsHighSurrogate(left[prefix - 1]))
            prefix--;

        var leftEnd = left.Length;
        var rightEnd = right.Length;
        while (leftEnd > prefix && rightEnd > prefix && left[leftEnd - 1] == right[rightEnd - 1])
        {
            leftEnd--;
            rightEnd--;
        }
        if (leftEnd < left.Length && char.IsLowSurrogate(left[leftEnd]))
        {
            leftEnd++;
            rightEnd++;
        }

        before.Append(left.AsSpan(0, prefix));
        after.Append(right.AsSpan(0, prefix));
        before.Append(left.AsSpan(prefix, leftEnd - prefix), changed: true);
        after.Append(right.AsSpan(prefix, rightEnd - prefix), changed: true);
        before.Append(left.AsSpan(leftEnd));
        after.Append(right.AsSpan(rightEnd));
    }

    public static string Markdown(AssetSnapshot? left, AssetSnapshot? right, string? leftSource, string? rightSource, AssetDiffResult? diff)
    {
        var result = new StringBuilder(Tr("diff.markdownTitle"));
        AppendAsset(Tr("diff.left"), left, leftSource);
        AppendAsset(Tr("diff.right"), right, rightSource);
        if (diff == null)
            return result.AppendLine().AppendLine(Tr("diff.markdownHighlights")).AppendLine(Tr("diff.markdownPending")).ToString();

        var objects = diff.Objects;
        var summary = diff.Summary;
        if (summary.Items.Count > 0)
        {
            result.AppendLine().AppendLine(Tr("diff.markdownHighlights"));
            AppendSummary(Tr("diff.attachments"), DiffSection.Attachment);
            AppendSummary(DiffPresentation.GroupLabel("外部资产引用") ?? Tr("diff.group.externalReferences"), DiffSection.ExternalReferences);
            AppendSummary(Tr("diff.otherChanges"), DiffSection.Property);
        }

        var actorNames = (left?.Actors ?? []).Concat(right?.Actors ?? [])
            .GroupBy(actor => actor.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Label, StringComparer.OrdinalIgnoreCase);
        var business = objects.Select(item => (Object: item, Fields: item.Fields.Where(IsBusinessChange).ToArray()))
            .Where(entry => entry.Fields.Length > 0 || entry.Object.Importance == DiffImportance.Business &&
                entry.Object.Kind is ComparisonKind.Added or ComparisonKind.Removed).ToArray();
        result.AppendLine().AppendLine(Tr("diff.markdownBusiness"));
        if (business.Length == 0)
            result.AppendLine(Tr("diff.noOtherBusiness"));

        var remaining = MaxSummaryFields;
        foreach (var (item, fields) in business)
        {
            if (remaining == 0)
                break;

            var name = actorNames.GetValueOrDefault(item.Id, item.Name);
            result.AppendLine().Append("### ").Append(Code(name));
            var operation = item.Kind switch
            {
                ComparisonKind.Added => Tr("diff.addedObject"),
                ComparisonKind.Removed => Tr("diff.removedObject"),
                _ => "",
            };
            result.AppendLine(operation);
            if (fields.Length == 0)
                remaining--;

            foreach (var field in fields.Take(remaining))
            {
                result.Append("- ").Append(Code(field.Key)).Append("  ")
                    .Append(Code(field.DisplayLeft ?? field.Left)).Append(" → ")
                    .Append(Code(field.DisplayRight ?? field.Right));
                if (!string.IsNullOrWhiteSpace(field.Delta))
                    result.Append(" · ").Append(Code("Δ " + field.Delta));
                result.AppendLine();
                remaining--;
            }
        }
        var overflow = business.Sum(entry => Math.Max(1, entry.Fields.Length)) - MaxSummaryFields;
        if (overflow > 0)
            result.AppendLine().AppendLine(Tr("diff.moreInProperties", overflow));

        var opaque = objects.Sum(item => item.Fields.Count(field => field.OpaqueChanged));
        var unknown = objects.Sum(item => item.Fields.Count(field => field.Kind == ComparisonKind.Unavailable && !field.OpaqueChanged));
        result.AppendLine().AppendLine(Tr("diff.markdownDiagnostics"));
        result.AppendLine(Tr("diff.diagnosticChanges", summary.DiagnosticChanges));
        if (opaque > 0)
            result.AppendLine(Tr("diff.opaqueChanges", opaque));
        var leftIssues = left?.Issues.Count ?? 0;
        var rightIssues = right?.Issues.Count ?? 0;
        if (unknown > 0 || leftIssues > 0 || rightIssues > 0)
            result.AppendLine(Tr("diff.unknownFields", unknown, leftIssues, rightIssues));
        return result.ToString();

        void AppendSummary(string title, DiffSection section)
        {
            var items = summary.Items.Where(item => item.Section == section).ToArray();
            if (items.Length == 0) return;
            result.AppendLine().Append("### ").AppendLine(title);
            foreach (var item in items)
            {
                result.Append("- ");
                if (item.RiskLabel is { } risk && !item.Text.Contains(risk, StringComparison.Ordinal))
                    result.Append("**").Append(risk).Append("** ");
                result.AppendLine(Code(item.Text));
            }
        }

        void AppendAsset(string side, AssetSnapshot? asset, string? source)
        {
            result.AppendLine().Append("## ").Append(side).AppendLine(Tr("common.asset"));
            AppendValue(Tr("diff.source"), source ?? asset?.FilePath ?? Tr("diff.notSelected"));
            AppendValue("revision", Revision(source) ?? Revision(asset?.FilePath));
            AppendValue(Tr("diff.packagePath"), asset?.PackagePath);
            AppendValue(Tr("diff.type"), asset?.MainClassPath);
            if (asset == null) return;
            foreach (var actor in asset.Actors)
            {
                AppendValue("Actor", actor.Label);
                AppendValue(Tr("diff.map"), actor.MapPath);
                if (actor.DataLayers.Count > 0) AppendValue("DataLayer", string.Join(Tr("common.listSeparator"), actor.DataLayers));
            }
        }

        void AppendValue(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            result.Append("- ").Append(label).Append("  ").AppendLine(Code(value, int.MaxValue));
        }
    }

    private static bool IsBusinessChange(FieldComparison field) =>
        field.Importance == DiffImportance.Business &&
        field.Group is not ("组件挂接" or "外部资产引用") &&
        field.Kind is ComparisonKind.Added or ComparisonKind.Removed or ComparisonKind.Modified;

    private static string Code(string? value, int maxLength = MaxSummaryValueLength)
    {
        if (value == null)
            return "—";
        if (value.Length == 0)
            value = Tr("diff.emptyString");
        var length = Math.Min(value.Length, maxLength);
        if (char.IsHighSurrogate(value[length - 1]))
            length--;
        var text = new StringBuilder(value[..length].ReplaceLineEndings(" ↵ "));
        for (var index = 0; index < text.Length; index++)
            if (char.IsControl(text[index]))
                text[index] = ' ';
        if (length < value.Length)
            text.Append('…');

        var largestRun = 0;
        var run = 0;
        foreach (var character in text.ToString())
        {
            run = character == '`' ? run + 1 : 0;
            largestRun = Math.Max(run, largestRun);
        }
        var fence = new string('`', largestRun + 1);
        return fence + " " + text + " " + fence;
    }

    private sealed class InlineText
    {
        private readonly List<InlinePart> parts = [];
        private readonly StringBuilder buffer = new();
        private bool previousChanged;

        public void Append(ReadOnlySpan<char> text, bool changed = false)
        {
            if (text.IsEmpty)
                return;
            if (changed != previousChanged)
                Flush();
            previousChanged = changed;
            buffer.Append(text);
        }

        public IReadOnlyList<InlinePart> Finish()
        {
            Flush();
            return parts;
        }

        private void Flush()
        {
            if (buffer.Length == 0)
                return;
            parts.Add(new(buffer.ToString(), previousChanged));
            buffer.Clear();
        }
    }
}
