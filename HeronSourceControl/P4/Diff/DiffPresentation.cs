using Avalonia;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

internal enum NavigationKind { Overview, Object, References, Attachments, ReadIssues, Group }

/// <summary>字段权重：GUID、时间戳与重保存产生的元数据抖动归为噪音，其余算实质改动。</summary>
internal enum FieldWeight { Substantive, Noise }

internal sealed class NavigationNode(string id, string name, NavigationKind kind, ObjectComparison? source = null, bool diagnostic = false)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public NavigationKind Kind { get; } = kind;
    public ObjectComparison? Source { get; } = source;
    public bool Diagnostic { get; } = diagnostic;
    public NavigationNode? Parent { get; set; }
    public List<NavigationNode> Children { get; } = [];
    public IReadOnlyList<FieldComparison> Fields { get; set; } = [];
    public AttachmentView? AttachmentView { get; set; }
    public IReadOnlyList<ComparisonRow> OverviewRows { get; init; } = [];
    public int ChangeCount { get; set; }

    /// <summary>聚合节点与「基础属性」节点自带完整标题，不追加改动计数。</summary>
    public string? CustomLabel { get; init; }

    /// <summary>聚合节点的类型段（Heightmap / Weightmap），折叠行用它称呼这一批对象。</summary>
    public string? TypeName { get; init; }

    /// <summary>自身字段已经拆成「基础属性」子节点，F7 顺序里不再重复遍历。</summary>
    public bool OwnFieldsDelegated { get; set; }

    public string Label => CustomLabel ?? (ChangeCount == 0 ? Name : $"{Name}  ·  {ChangeCount}");
}

public enum ComparisonSideState { Present, Gap, Unavailable, NotApplicable }

public sealed record ComparisonValue(string Display, string? Original, string? Label, string? Fingerprint,
    IReadOnlyList<InlinePart> Parts, bool Added, ComparisonSideState State)
{
    public bool? BooleanValue { get; init; }
    public bool IsBoolean => BooleanValue.HasValue;
    public bool IsPresent => State == ComparisonSideState.Present;
    public bool IsGap => State == ComparisonSideState.Gap;
    public bool IsUnavailable => State == ComparisonSideState.Unavailable;
    public bool IsNotApplicable => State == ComparisonSideState.NotApplicable;
    public bool IsEmpty => IsPresent && Display.Length == 0 && Fingerprint == null;
    public bool HasLabel => !string.IsNullOrEmpty(Label);
    public string? CopyText => Fingerprint == null ? Original : $"{Original}\nSHA-256: {Fingerprint}".TrimStart();
    public string? Tooltip => CopyText ?? (IsPresent ? Display : null);
}

internal enum UnifiedValueRole { Shared, Before, After }

internal sealed record UnifiedValue(ComparisonValue Value, UnifiedValueRole Role)
{
    public bool HasCaption => Role != UnifiedValueRole.Shared;
    public bool IsBefore => Role == UnifiedValueRole.Before;
    public bool IsAfter => Role == UnifiedValueRole.After;
    public string? Caption => Role switch
    {
        UnifiedValueRole.Before => Tr("diff.oldRevision"),
        UnifiedValueRole.After => Tr("diff.newRevision"),
        _ => null,
    };
}

internal sealed record ComparisonRow(string Key, string Label, string? Path, string? Note, ComparisonValue Left,
    ComparisonValue Right, ComparisonKind? Kind, int Depth = 0, string? Group = null, bool Expanded = false,
    bool OpaqueChanged = false)
{
    public bool IsGroup => Kind == null;
    public bool IsUnchanged => Kind == ComparisonKind.Unchanged;
    public bool IsModified => Kind == ComparisonKind.Modified;
    public bool IsAdded => Kind == ComparisonKind.Added;
    public bool IsRemoved => Kind == ComparisonKind.Removed;
    public bool IsUnavailable => Kind == ComparisonKind.Unavailable;
    public bool HasChange => IsModified || IsAdded || IsRemoved || OpaqueChanged;
    public string StateLabel => DiffPresentation.KindLabel(Kind);
    public bool HasStateLabel => HasChange || IsUnavailable;
    public Thickness Indent => new(Math.Min(10, Depth) * 10, 0, 0, 0);
    public bool HasNote => !string.IsNullOrEmpty(Note) && Note != StateLabel;
    public bool CanExpand => Group != null;
    public string Disclosure => Expanded ? "▾" : "▸";

    public FieldWeight Weight { get; init; } = FieldWeight.Substantive;
    public bool IsNoise => Weight == FieldWeight.Noise;
    public OverviewTarget? Target { get; init; }

    /// <summary>底层数据变了但值没解析出来：单独一个图标，不和常规状态混在一起。</summary>
    public bool IsOpaqueOnly => OpaqueChanged && !IsAdded && !IsRemoved && !IsModified && !IsUnavailable;

    public IReadOnlyList<UnifiedValue> UnifiedValues
    {
        get
        {
            if (Target?.Section == DiffSection.Property && Target.FieldKey != null && (IsAdded || IsRemoved))
                return [new(Left, UnifiedValueRole.Before), new(Right, UnifiedValueRole.After)];
            if (IsAdded) return Right.IsNotApplicable ? [] : [new(Right, UnifiedValueRole.After)];
            if (IsRemoved) return Left.IsNotApplicable ? [] : [new(Left, UnifiedValueRole.Before)];

            var differentCoverage = IsUnavailable && (Left.State != Right.State || Left.Display != Right.Display ||
                Left.Original != Right.Original || Left.Fingerprint != Right.Fingerprint || Left.Label != Right.Label);
            if (!Left.IsNotApplicable && !Right.IsNotApplicable && (IsModified || OpaqueChanged || differentCoverage))
                return [new(Left, UnifiedValueRole.Before), new(Right, UnifiedValueRole.After)];

            var value = Right.IsNotApplicable || (Left.IsPresent && !Right.IsPresent) ? Left : Right;
            return value.IsNotApplicable ? [] : [new(value, UnifiedValueRole.Shared)];
        }
    }
}

internal sealed record AttachmentRowBranch(ComparisonRow Row, IReadOnlyList<AttachmentRowBranch> Children, bool IsChangeTarget);

internal sealed record AttachmentView(IReadOnlyList<AttachmentRowBranch> Roots,
    IReadOnlyDictionary<string, string> ChangeRows, IReadOnlyList<string> ChangedKeys);

internal static class DiffPresentation
{
    internal const string Overview = "view:changes";
    internal const string Attachments = "view:attachment-hierarchy";
    internal const string ReadIssues = "view:read-issues";
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;

    public static bool Changed(ComparisonKind kind) => kind is ComparisonKind.Added or ComparisonKind.Removed or ComparisonKind.Modified;
    public static bool Changed(FieldComparison field) => Changed(field.Kind) || field.OpaqueChanged;

    public static bool Matches(string query, params string?[] values) => query.Length == 0 || values.Any(value =>
        value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);

    public static (IReadOnlyList<NavigationNode> Roots, Dictionary<string, NavigationNode> Index) Navigation(
        AssetDiffResult? diff, bool diagnostic, bool onlyChanges, string query, IReadOnlyList<string> issues)
    {
        var result = new Dictionary<string, NavigationNode>(Identity);
        var special = new List<NavigationNode>();
        if (diagnostic && issues.Count > 0)
            AddSpecial(ReadIssues, Tr("diff.readIssues"), NavigationKind.ReadIssues, issues.Count);
        if (diff == null) return (special, result);

        var scope = diagnostic ? DiffImportance.Diagnostic : DiffImportance.Business;
        var objects = diff.Objects.ToDictionary(item => item.Id, Identity);
        var leftAttachments = diagnostic ? null : AttachmentIndex(diff.Attachments.Left);
        var rightAttachments = diagnostic ? null : AttachmentIndex(diff.Attachments.Right);
        foreach (var item in diff.Objects)
        {
            var fields = item.Fields.Where(field => field.Importance == scope).ToArray();
            if (item.Importance != scope && fields.Length == 0) continue;
            var objectMatch = Matches(query, ObjectLabel(item), item.Name, item.ClassPath, item.Id);
            var visible = fields.Where(field => (!onlyChanges || field.Kind != ComparisonKind.Unchanged || field.OpaqueChanged)
                && (objectMatch || Matches(query, field.Key, field.Group, GroupLabel(field.Group), field.Left, field.Right,
                    field.DisplayLeft, field.DisplayRight))).ToArray();
            var changedPresence = item.Importance == scope && item.Kind is ComparisonKind.Added or ComparisonKind.Removed;
            if (visible.Length == 0 && (!objectMatch || (onlyChanges && !changedPresence))) continue;

            var node = GetNode(item);
            node.Fields = visible;
            node.ChangeCount = visible.Count(Changed);
            if (changedPresence && node.ChangeCount == 0) node.ChangeCount = 1;

            var parents = new HashSet<string>(Identity) { item.Id };
            while (node.Parent == null && node.Source is { } source && ParentId(source) is { } parentId && parents.Add(parentId)
                   && objects.TryGetValue(parentId, out var parent))
            {
                var container = GetNode(parent);
                if (IsAncestor(node, container)) break;
                node.Parent = container;
                container.Children.Add(node);
                node = container;
            }
        }

        var matchingRefs = References(diff, onlyChanges, query);
        var refChanges = matchingRefs.Count(change => Changed(change.Kind));
        if ((!onlyChanges || refChanges > 0) && (query.Length == 0 || matchingRefs.Length > 0))
            AddSpecial(AssetSnapshotComparer.ExternalReferencesViewId, diagnostic ? Tr("diff.referencesAndRisk") : Tr("diff.externalReferencesOverview"),
                NavigationKind.References, refChanges);
        if (leftAttachments != null && rightAttachments != null && (leftAttachments.Count > 0 || rightAttachments.Count > 0))
        {
            var attachmentView = BuildAttachmentView(leftAttachments, rightAttachments, diff.Attachments.Changes, onlyChanges, query);
            if ((!onlyChanges || attachmentView.ChangedKeys.Count > 0) && (query.Length == 0 || attachmentView.Roots.Count > 0))
                AddSpecial(Attachments, Tr("diff.attachments"), NavigationKind.Attachments, attachmentView.ChangedKeys.Count)
                    .AttachmentView = attachmentView;
        }

        var roots = result.Values.Where(node => node.Parent == null && node.Kind == NavigationKind.Object).ToArray();
        foreach (var node in result.Values.Where(node => node.Kind == NavigationKind.Object && node.Children.Count > 0).ToArray())
            ApplyVirtualGroups(node, result);
        foreach (var root in roots) CountChildren(root);
        return (special.Concat(roots).ToArray(), result);

        NavigationNode GetNode(ObjectComparison item)
        {
            if (!result.TryGetValue(item.Id, out var node))
                result.Add(item.Id, node = new(item.Id, ObjectLabel(item), NavigationKind.Object, item, diagnostic));
            return node;
        }

        string? ParentId(ObjectComparison item)
        {
            var attachment = rightAttachments?.GetValueOrDefault(item.Id);
            if (attachment == null && item.Kind == ComparisonKind.Removed)
                attachment = leftAttachments?.GetValueOrDefault(item.Id);
            return attachment?.ParentId is { } parentId && objects.ContainsKey(parentId) ? parentId : item.ParentId;
        }

        NavigationNode AddSpecial(string id, string name, NavigationKind kind, int count)
        {
            var node = new NavigationNode(id, name, kind, diagnostic: diagnostic) { ChangeCount = count };
            result.Add(id, node);
            special.Add(node);
            return node;
        }
    }

    /// <summary>同名带序号的一批子对象（<c>Heightmap_0…31</c>）收成一个虚拟分组，默认折叠。</summary>
    private const int GroupThreshold = 3;

    private static readonly IComparer<string> NaturalOrder = Comparer<string>.Create(NaturalCompare);

    /// <summary>
    /// 几十个同型子对象直接挂在父节点下会把父节点自身的改动刷掉，所以按类型收一层虚拟分组，
    /// 并把父节点自身的字段拆成「基础属性」排在最前。
    /// </summary>
    private static void ApplyVirtualGroups(NavigationNode parent, Dictionary<string, NavigationNode> index)
    {
        var ordered = parent.Children.OrderBy(child => child.Name, NaturalOrder).ToList();
        var grouped = new HashSet<NavigationNode>();
        var groups = new List<NavigationNode>();
        foreach (var bucket in ordered.Where(child => TypeKey(child.Name) is not null)
                     .GroupBy(child => TypeKey(child.Name)!, StringComparer.OrdinalIgnoreCase)
                     .Where(bucket => bucket.Count() >= GroupThreshold))
        {
            var members = bucket.ToList();
            var changes = members.Sum(member => member.ChangeCount);
            var group = new NavigationNode($"{parent.Id}\u001fgroup:{bucket.Key}", bucket.Key + "s", NavigationKind.Group,
                diagnostic: parent.Diagnostic)
            {
                Parent = parent,
                TypeName = bucket.Key,
                CustomLabel = Tr("diff.groupBucket", bucket.Key, members.Count, changes),
            };
            foreach (var member in members)
            {
                member.Parent = group;
                group.Children.Add(member);
                grouped.Add(member);
            }

            index[group.Id] = group;
            groups.Add(group);
        }

        NavigationNode? own = null;
        var ownChanges = parent.Fields.Count(Changed);
        if (groups.Count > 0 && ownChanges > 0)
        {
            own = new NavigationNode($"{parent.Id}\u001fown", Tr("diff.baseProperties"), NavigationKind.Object, parent.Source, parent.Diagnostic)
            {
                Parent = parent,
                Fields = parent.Fields,
                ChangeCount = ownChanges,
                CustomLabel = Tr("diff.basePropertiesCount", ownChanges),
            };
            index[own.Id] = own;
            parent.OwnFieldsDelegated = true;
            parent.ChangeCount = Math.Max(0, parent.ChangeCount - ownChanges);
        }

        parent.Children.Clear();
        if (own != null) parent.Children.Add(own);
        parent.Children.AddRange(groups.OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase));
        parent.Children.AddRange(ordered.Where(child => !grouped.Contains(child)));
    }

    /// <summary>形如 <c>Heightmap_12</c> 的名字返回类型段；带数字前缀或无序号的名字不参与聚合。</summary>
    private static string? TypeKey(string name)
    {
        var underscore = name.LastIndexOf('_');
        if (underscore <= 0 || underscore == name.Length - 1) return null;
        for (var index = underscore + 1; index < name.Length; index++)
            if (!char.IsDigit(name[index])) return null;
        var type = name[..underscore];
        foreach (var character in type)
            if (char.IsDigit(character)) return null;
        return type;
    }

    /// <summary>数字段按数值比较：<c>Heightmap_2</c> 排在 <c>Heightmap_10</c> 前面。</summary>
    internal static int NaturalCompare(string? left, string? right)
    {
        if (left == null) return right == null ? 0 : -1;
        if (right == null) return 1;
        int i = 0, j = 0;
        while (i < left.Length && j < right.Length)
        {
            if (char.IsDigit(left[i]) && char.IsDigit(right[j]))
            {
                var startLeft = i;
                var startRight = j;
                while (i < left.Length && char.IsDigit(left[i])) i++;
                while (j < right.Length && char.IsDigit(right[j])) j++;
                var digitsLeft = left[startLeft..i].TrimStart('0');
                var digitsRight = right[startRight..j].TrimStart('0');
                if (digitsLeft.Length != digitsRight.Length) return digitsLeft.Length.CompareTo(digitsRight.Length);
                var digits = string.CompareOrdinal(digitsLeft, digitsRight);
                if (digits != 0) return digits;
            }
            else
            {
                var compared = char.ToUpperInvariant(left[i]).CompareTo(char.ToUpperInvariant(right[j]));
                if (compared != 0) return compared;
                i++;
                j++;
            }
        }

        return (left.Length - i).CompareTo(right.Length - j);
    }

    /// <summary>
    /// 聚合节点的汇总：按字段把组内改动合并成一行，回答「改的是不是同一个东西」。
    /// 组内取值完全一致的字段收成一条可展开的折叠行，避免逐个点开看重复信息。
    /// </summary>
    public static IReadOnlyList<ComparisonRow> GroupSummaryRows(NavigationNode group, bool hideNoise,
        ISet<(string Object, string Branch)> collapsedBranches, ISet<(string Object, string Branch)> expandedFolds)
    {
        var rows = new List<ComparisonRow>();
        var buckets = group.Children
            .SelectMany(child => child.Fields.Where(Changed).Select(field => (Child: child, Field: field)))
            .GroupBy(entry => entry.Field.Key, StringComparer.Ordinal)
            .Select(bucket => new
            {
                Key = bucket.Key,
                Entries = bucket.ToArray(),
                Sample = bucket.First().Field,
                Weight = WeightOf(bucket.First().Field),
            })
            .Where(bucket => !hideNoise || bucket.Weight != FieldWeight.Noise)
            .OrderBy(bucket => bucket.Weight == FieldWeight.Noise ? 1 : 0)
            .ThenByDescending(bucket => bucket.Entries.Length)
            .ThenBy(bucket => bucket.Key, StringComparer.Ordinal);

        foreach (var bucket in buckets)
        {
            var label = FieldLabel(bucket.Key);
            var count = bucket.Entries.Length;
            var uniform = bucket.Entries
                .Select(entry => $"{entry.Field.DisplayLeft ?? entry.Field.Left}\u001f{entry.Field.DisplayRight ?? entry.Field.Right}")
                .Distinct(StringComparer.Ordinal)
                .Count() == 1;
            var row = FieldRow(bucket.Sample, label, 0, null, false);

            if (!uniform || count <= 1)
            {
                rows.Add(row with
                {
                    Note = count == 1 ? null : Tr("diff.objectsDiffer", count),
                    Weight = bucket.Weight,
                });
                continue;
            }

            var foldId = $"fold:{bucket.Key}";
            // Collapse by default. One row is enough for similar changes. Expand to list individual objects.
            var expanded = expandedFolds.Contains((group.Id, foldId));
            rows.Add(row with
            {
                Key = foldId,
                Label = Tr("diff.sharedChange", count, group.TypeName ?? Tr("diff.object"), label),
                Group = foldId,
                Expanded = expanded,
                Note = Tr("diff.objectsSameChange", count),
                Weight = bucket.Weight,
            });
            if (!expanded) continue;
            foreach (var entry in bucket.Entries.OrderBy(entry => entry.Child.Name, NaturalOrder))
                rows.Add(row with
                {
                    Key = $"{foldId}\u001f{entry.Child.Id}",
                    Label = entry.Child.Name,
                    Depth = 1,
                    Note = null,
                    Weight = bucket.Weight,
                });
        }

        return rows;
    }

    /// <summary>GUID、时间戳、未解析的底层数据与导出元数据算噪音；尺寸、像素数据与设置算实质。</summary>
    internal static FieldWeight WeightOf(FieldComparison field)
    {
        if (field.OpaqueChanged) return FieldWeight.Noise;
        var key = field.Key;
        if (key.StartsWith("Export.", StringComparison.Ordinal)) return FieldWeight.Noise;
        if (key.EndsWith("Guid", StringComparison.OrdinalIgnoreCase)) return FieldWeight.Noise;
        if (key.EndsWith(".Id", StringComparison.OrdinalIgnoreCase)) return FieldWeight.Noise;
        if (key.Contains("Timestamp", StringComparison.OrdinalIgnoreCase)) return FieldWeight.Noise;
        return FieldWeight.Substantive;
    }

    private static bool IsAncestor(NavigationNode node, NavigationNode candidate)
    {
        for (var parent = candidate; parent != null; parent = parent.Parent)
            if (ReferenceEquals(parent, node)) return true;
        return false;
    }

    private static int CountChildren(NavigationNode node)
    {
        foreach (var child in node.Children)
            node.ChangeCount += CountChildren(child);
        return node.ChangeCount;
    }

    private static string ObjectLabel(ObjectComparison item)
    {
        var label = item.Fields.FirstOrDefault(field => field.Key == "Actor.Label");
        return label?.Right ?? label?.Left ?? DisplayObjectName(item.Name);
    }

    internal static string? GroupLabel(string? group) => group switch
    {
        null => null,
        "属性" => Tr("diff.group.properties"),
        "外部资产引用" => Tr("diff.group.externalReferences"),
        "组件挂接" => Tr("diff.group.attachments"),
        "对象标识" => Tr("diff.group.objectIdentity"),
        "解析覆盖" => Tr("diff.group.parseCoverage"),
        "包级引用" => Tr("diff.group.packageReferences"),
        "包信息" => Tr("diff.group.packageInfo"),
        "Export 元数据" => Tr("diff.group.exportMetadata"),
        "蓝图布局" => Tr("diff.group.blueprintLayout"),
        "组件挂接（序列化）" => Tr("diff.group.serializedAttachments"),
        "蓝图连线" => Tr("diff.group.blueprintLinks"),
        "蓝图引脚" => Tr("diff.group.blueprintPins"),
        "世界 Transform" => Tr("diff.group.worldTransform"),
        "相对 Transform" => Tr("diff.group.relativeTransform"),
        "对象信息" => Tr("diff.group.objectInfo"),
        "网格几何" => Tr("diff.group.meshGeometry"),
        "材质槽" => Tr("diff.group.materialSlots"),
        "碰撞" => Tr("diff.group.collision"),
        "流送" => Tr("diff.group.streaming"),
        "对象关系" => Tr("diff.group.objectRelations"),
        _ => group,
    };

    internal static string DisplayObjectName(string name) => GroupLabel(name) ?? name;

    private static bool IsMissingParentName(string? name) =>
        name is null or "—" || string.Equals(name, Tr("assetcore.unserialized"), StringComparison.Ordinal);

    public static AssetReferenceChange[] References(AssetDiffResult? diff, bool onlyChanges, string query) =>
        (diff?.ExternalReferences ?? []).Where(change => (!onlyChanges || Changed(change.Kind)) &&
            Matches(query, change.Left?.SourceLabel, change.Right?.SourceLabel, change.SummaryText,
                change.Left?.Target.ObjectPath, change.Right?.Target.ObjectPath, change.RiskLabel))
            .OrderByDescending(change => change.Risk).ThenBy(change => change.SourceLabel, Identity).ToArray();

    public static IEnumerable<FieldComparison> OrderFields(IEnumerable<FieldComparison> fields) => fields
        .OrderBy(field => field.Group switch
        {
            "世界 Transform" or "相对 Transform" => 0,
            "DataLayer" => 1,
            "外部资产引用" => 2,
            "组件挂接" or "对象关系" => 3,
            _ => 4,
        }).ThenBy(field => field.Group, StringComparer.Ordinal).ThenBy(field => field.Key, StringComparer.Ordinal);

    internal static string FieldLabel(string key) => PropertySegments(key).LastOrDefault() ?? key;

    public static NavigationNode? BuildOverview(IReadOnlyList<OverviewRow> entries, string query)
    {
        var rows = entries.Where(entry => query.Length == 0 || Matches(query,
            entry.Label, entry.Text, entry.Tooltip, entry.Target.ObjectId, entry.Target.FieldKey,
            entry.Row.Label, entry.Row.Note, entry.Row.Path, entry.Row.Left.Label, entry.Row.Right.Label,
            entry.Row.Left.Display, entry.Row.Right.Display))
            .Select(entry => entry.Row).ToArray();
        return rows.Length == 0 ? null : new(Overview, Tr("diff.overview"), NavigationKind.Overview)
        {
            OverviewRows = rows,
            ChangeCount = rows.Length,
        };
    }

    public static ComparisonRow OverviewField(ObjectComparison item, FieldComparison field, string label)
    {
        var row = FieldRow(field, label, 0, null, false);
        return row with
        {
            Note = row.HasNote ? $"{item.Name} · {row.Note}" : item.Name,
            Left = row.Left.IsGap ? row.Left with { Display = Tr("diff.notWritten") } : row.Left,
            Right = row.Right.IsGap ? row.Right with { Display = Tr("diff.notWritten") } : row.Right,
        };
    }

    public static ComparisonRow OverviewChange(string key, string label, string? note, string? path,
        string? before, string? after)
    {
        var kind = before == null ? ComparisonKind.Added : after == null ? ComparisonKind.Removed : ComparisonKind.Modified;
        var (left, right) = HighlightedValues(before, after, true);
        return new(key, label, path, note, Side(before, before, left, false), Side(after, after, right, true), kind);
    }

    public static IReadOnlyList<ComparisonRow> FieldRows(NavigationNode selected, string? reveal,
        ISet<(string Object, string Branch)> collapsed)
    {
        var rows = new List<ComparisonRow>();
        foreach (var group in OrderFields(selected.Fields).GroupBy(field => field.Group))
        {
            var root = new Branch(GroupLabel(group.Key) ?? Tr("diff.properties"), $"group:{group.Key}");
            foreach (var field in group)
            {
                var branch = root;
                foreach (var segment in PropertySegments(field.Key))
                {
                    if (!branch.Children.TryGetValue(segment, out var child))
                        branch.Children.Add(segment, child = new(segment, $"{branch.Id}\u001f{segment}"));
                    branch = child;
                }
                branch.Field = field;
            }
            Flatten(root, 0);
        }
        return rows;

        void Flatten(Branch branch, int depth)
        {
            var id = (selected.Id, branch.Id);
            if (reveal != null && branch.Contains(reveal)) collapsed.Remove(id);
            var expanded = !collapsed.Contains(id);
            var branchId = branch.Children.Count > 0 ? branch.Id : null;
            rows.Add(branch.Field is { } field ? FieldRow(field, branch.Label, depth, branchId, expanded)
                : new(branch.Id, branch.Label, null, null, NotApplicable, NotApplicable, null, depth, branchId, expanded));
            if (expanded)
                foreach (var child in branch.Children.Values) Flatten(child, depth + 1);
        }
    }

    private static IEnumerable<string> PropertySegments(string key)
    {
        if (MeshFieldLabel(key) is { } meshField)
        {
            yield return meshField;
            yield break;
        }

        if (key.Contains(" · ", StringComparison.Ordinal) || key.StartsWith("World.", StringComparison.Ordinal))
        {
            yield return key;
            yield break;
        }

        var start = 0;
        var nesting = 0;
        for (var index = 0; index < key.Length; index++)
        {
            if (key[index] == '\\' && index + 1 < key.Length)
            {
                index++;
                continue;
            }
            if (key[index] == '[' && nesting++ == 0 && index > start)
            {
                yield return key[start..index];
                start = index;
            }
            else if (key[index] == ']' && nesting > 0) nesting--;
            else if (key[index] == '.' && nesting == 0)
            {
                if (index > start) yield return key[start..index];
                start = index + 1;
            }
        }
        if (key.Length > start) yield return key[start..];
    }

    internal static string? MeshFieldLabel(string key) => key switch
    {
        "Mesh.Geometry.Triangles" or "Mesh.Nanite.Triangles" => Tr("diff.triangles"),
        "Mesh.Geometry.Vertices" or "Mesh.Nanite.Vertices" => Tr("diff.vertices"),
        "Mesh.Geometry.UVChannels" => Tr("diff.uvChannels"),
        "Mesh.Geometry.ApproxSize (cm)" => Tr("diff.sizeCm"),
        "Mesh.Geometry.HasHiResMesh" => Tr("diff.hiResMesh"),
        "Mesh.LOD.Count" => Tr("diff.lodCount"),
        "Mesh.LOD.Group" => Tr("diff.lodGroup"),
        "Mesh.LOD.Min" => Tr("diff.minLod"),
        "Mesh.LOD.Max" => Tr("diff.maxLod"),
        "Mesh.LOD.QualityLevelMin" => Tr("diff.qualityMinLod"),
        "Mesh.Nanite.Enabled" => Tr("diff.naniteEnabled"),
        "Mesh.Nanite.FallbackPercent" => Tr("diff.fallbackPercent"),
        "Mesh.Materials.SlotCount" => Tr("diff.materialSlotCount"),
        "Mesh.Collision.Profile" => Tr("diff.collisionProfile"),
        "Mesh.Collision.Complexity" => Tr("diff.collisionComplexity"),
        "Mesh.Collision.PrimitiveCount" => Tr("diff.collisionPrimitives"),
        "Mesh.Collision.SectionCount" => Tr("diff.collisionSections"),
        "Mesh.Streaming.NeverStream" => Tr("diff.neverStream"),
        _ => null,
    };

    private static ComparisonRow FieldRow(FieldComparison field, string label, int depth, string? branch, bool expanded)
    {
        var note = field.OpaqueChanged ? Tr("diff.opaqueChanged") : field.Delta is { } delta ? $"Δ {delta}" : ChangeNote(field.Kind);
        var left = field.DisplayLeft ?? field.Left;
        var right = field.DisplayRight ?? field.Right;
        var (before, after) = HighlightedValues(left, right, Changed(field));
        var unavailable = field.Kind == ComparisonKind.Unavailable;
        return new(field.Key, label, field.Key, note,
            Side(left, field.Left ?? left, before, false, ReferenceKindLabel(field.LeftReferenceKind), field.LeftOpaqueHash, unavailable, field.LeftBoolean),
            Side(right, field.Right ?? right, after, true, ReferenceKindLabel(field.RightReferenceKind), field.RightOpaqueHash, unavailable, field.RightBoolean),
            field.Kind, depth, branch, expanded, field.OpaqueChanged);
    }

    public static ComparisonRow ReferenceRow(AssetReferenceChange change)
    {
        var left = change.Left?.Target.ObjectPath;
        var right = change.Right?.Target.ObjectPath;
        var (before, after) = HighlightedValues(left, right, Changed(change.Kind));
        var label = change.Left is { } old && change.Right is { } current && old.SourceLabel != current.SourceLabel
            ? $"{old.SourceLabel} → {current.SourceLabel}" : change.SourceLabel;
        var note = change.RiskLabel ?? (change.Kind == ComparisonKind.Modified && !Identity.Equals(left, right)
            ? Tr("diff.replace") : ChangeNote(change.Kind));
        var sources = new[] { SourcePath(change.Left), SourcePath(change.Right) }.OfType<string>().Distinct(Identity).ToArray();
        return new(change.Id, label, sources.Length == 0 ? label : string.Join("\n", sources), note,
            Side(left, left, before, false, ReferenceLabel(change.Left)),
            Side(right, right, after, true, ReferenceLabel(change.Right)), change.Kind);

        static string? ReferenceLabel(AssetReferenceEdge? edge) => edge == null ? null : $"{edge.Target.ShortName}  [{edge.KindLabel}]";
        static string? SourcePath(AssetReferenceEdge? edge) => edge?.SourceObjectId is { } id ? $"{id}.{edge.PropertyPath}" : null;
    }

    private static Dictionary<string, AttachmentPlacement> AttachmentIndex(IReadOnlyList<AttachmentTreeNode> roots)
    {
        var placements = new Dictionary<string, AttachmentPlacement>(Identity);
        Index(roots, null);
        return placements;

        void Index(IReadOnlyList<AttachmentTreeNode> nodes, string? parentId)
        {
            foreach (var node in nodes)
            {
                placements.Add(node.Id, new(node, parentId));
                Index(node.Children, node.Id);
            }
        }
    }

    private static AttachmentView BuildAttachmentView(Dictionary<string, AttachmentPlacement> before,
        Dictionary<string, AttachmentPlacement> after, IReadOnlyList<AttachmentChange> changes, bool onlyChanges, string query)
    {
        // Reuse the destination structure for paired nodes. Only old-only nodes retain their old parent.
        var children = after.Keys.Union(before.Keys, Identity)
            .ToLookup(id => Placement(id).ParentId ?? "", Identity);
        var changesByNode = changes.ToLookup(change => change.NodeId, Identity);
        var changeRows = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = BuildChildren("", 0);
        return new(roots, changeRows, ChangeOrder(roots).ToArray());

        AttachmentPlacement Placement(string id) => after.GetValueOrDefault(id) ?? before[id];

        AttachmentRowBranch[] BuildChildren(string parent, int depth) => children[parent]
            .OrderBy(id => Placement(id).Node.Kind == AttachmentNodeKind.Folder ? 0 : 1)
            .ThenBy(id => Placement(id).Node.Name, Identity).ThenBy(id => id, Identity)
            .Select(id => Build(id, depth)).OfType<AttachmentRowBranch>().ToArray();

        AttachmentRowBranch? Build(string id, int depth)
        {
            var left = before.GetValueOrDefault(id);
            var right = after.GetValueOrDefault(id);
            var node = (right ?? left!).Node;
            var context = node.Kind is AttachmentNodeKind.Folder or AttachmentNodeKind.External or AttachmentNodeKind.Unresolved;
            var descendants = BuildChildren(id, depth + 1);
            if (context && descendants.Length == 0) return null;

            var events = changesByNode[id].ToArray();
            var renamed = left != null && right != null && !StringComparer.Ordinal.Equals(left.Node.Name, right.Node.Name);
            var sharedFolder = left?.ParentId is { } folderId && Identity.Equals(folderId, right?.ParentId)
                && before[folderId].Node.Kind == AttachmentNodeKind.Folder ? before[folderId].Node : null;
            var kind = AttachmentRowKind(left, right, context, events.Length > 0);
            var oldValue = AttachmentValue(left, before, events, renamed, sharedFolder != null, false);
            var newValue = AttachmentValue(right, after, events, renamed, sharedFolder != null, true);
            var matches = Matches(query, node.Name, node.ObjectPath, id, oldValue, newValue, sharedFolder?.ObjectPath,
                    left?.Node.ClassPath, right?.Node.ClassPath)
                || events.Any(change => Matches(query, change.Text, change.LeftObjectPath, change.RightObjectPath));
            if (descendants.Length == 0 && (!matches || onlyChanges && kind == ComparisonKind.Unchanged))
                return null;

            var rowKey = "attachment-node:" + id;
            var isTarget = matches && kind is { } valueKind && Changed(valueKind);
            if (isTarget)
                foreach (var change in events) changeRows[change.Id] = rowKey;

            var note = string.Join(" · ", events.Select(change => AttachmentChangeLabel(change.Kind, left != null && right != null))
                .OfType<string>().Distinct(StringComparer.Ordinal));
            var (leftParts, rightParts) = HighlightedValues(oldValue, newValue, kind is { } changedKind && Changed(changedKind));
            var row = new ComparisonRow(rowKey, node.Name, node.ObjectPath ?? id, note,
                AttachmentSide(left, oldValue, events, leftParts, false, context, kind == ComparisonKind.Unavailable),
                AttachmentSide(right, newValue, events, rightParts, true, context, kind == ComparisonKind.Unavailable),
                kind, depth, descendants.Length > 0 ? rowKey : null);
            return new(row, descendants, isTarget);
        }

        static IEnumerable<string> ChangeOrder(IReadOnlyList<AttachmentRowBranch> branches)
        {
            foreach (var branch in branches)
            {
                if (branch.IsChangeTarget) yield return branch.Row.Key;
                foreach (var child in ChangeOrder(branch.Children)) yield return child;
            }
        }
    }

    public static IReadOnlyList<ComparisonRow> AttachmentRows(AttachmentView? view, string? reveal,
        ISet<(string Object, string Branch)> collapsed)
    {
        if (view == null) return [];
        var rows = new List<ComparisonRow>();
        if (reveal != null)
        {
            foreach (var root in view.Roots)
                if (Reveal(root, reveal)) break;
        }
        foreach (var root in view.Roots) Flatten(root);
        return rows;

        bool Reveal(AttachmentRowBranch branch, string target)
        {
            if (branch.Row.Key == target) return true;
            if (!branch.Children.Any(child => Reveal(child, target))) return false;
            collapsed.Remove((Attachments, branch.Row.Key));
            return true;
        }

        void Flatten(AttachmentRowBranch branch)
        {
            var expanded = !collapsed.Contains((Attachments, branch.Row.Key));
            rows.Add(branch.Row with { Expanded = expanded });
            if (expanded)
                foreach (var child in branch.Children) Flatten(child);
        }
    }

    private static ComparisonKind? AttachmentRowKind(AttachmentPlacement? left, AttachmentPlacement? right,
        bool context, bool changed)
    {
        if (context) return null;
        if (left != null && right != null) return changed ? ComparisonKind.Modified : ComparisonKind.Unchanged;
        if (!changed) return ComparisonKind.Unavailable;
        return left == null ? ComparisonKind.Added : ComparisonKind.Removed;
    }

    private static string? AttachmentValue(AttachmentPlacement? placement, Dictionary<string, AttachmentPlacement> index,
        IReadOnlyList<AttachmentChange> changes, bool renamed, bool sharedFolder, bool right)
    {
        if (placement == null) return null;
        var node = placement.Node;
        if (node.Kind == AttachmentNodeKind.Folder) return node.ObjectPath ?? node.Name;
        if (node.Kind is AttachmentNodeKind.Unresolved or AttachmentNodeKind.External) return node.Name;

        var parent = placement.ParentId is { } parentId ? index.GetValueOrDefault(parentId)?.Node : null;
        var placementChange = changes.FirstOrDefault(change => change is
        {
            Left: not null, Right: not null,
            Kind: AttachmentChangeKind.Added or AttachmentChangeKind.Removed or AttachmentChangeKind.Reparented,
        });
        var socketChange = changes.FirstOrDefault(change => change.Kind == AttachmentChangeKind.SocketChanged);
        var folderChange = changes.FirstOrDefault(change => change.Kind == AttachmentChangeKind.FolderChanged);
        var rootChange = changes.FirstOrDefault(change => change.Kind == AttachmentChangeKind.RootChanged);
        var values = new List<string>();
        if (renamed) values.Add(Tr("diff.nameValue", node.Name));

        var parentName = node.ParentName;
        if (IsMissingParentName(parentName)) parentName = parent?.Name ?? parentName;
        if (ChangeValue(placementChange) is { } changedPlacement)
            values.Add(Tr("diff.locationValue", changedPlacement));
        else if (parent?.Kind != AttachmentNodeKind.Folder && !IsMissingParentName(parentName))
            values.Add(Tr("diff.parentValue", parentName));

        var folder = ChangeValue(folderChange) ?? (!sharedFolder && parent?.Kind == AttachmentNodeKind.Folder ? parent.ObjectPath : null);
        if (folder != null) values.Add(Tr("diff.outlinerFolderValue", folder));
        var socket = ChangeValue(socketChange) ?? (node.Socket is { Length: > 0 } name ? $"@{name}" : null);
        if (placementChange == null && socket != null) values.Add(Tr("diff.socketValue", socket));
        if (ChangeValue(rootChange) is { } root) values.Add(Tr("diff.rootComponentValue", root));
        return values.Count == 0 ? (sharedFolder ? Tr("diff.inFolder") : Tr("diff.topLevel")) : string.Join("\n", values);

        string? ChangeValue(AttachmentChange? change) => right ? change?.Right : change?.Left;
    }

    private static ComparisonValue AttachmentSide(AttachmentPlacement? placement, string? display,
        IReadOnlyList<AttachmentChange> changes, IReadOnlyList<InlinePart> parts, bool right, bool context, bool unavailable)
    {
        if (placement == null) return context ? NotApplicable : Side(null, null, [], right, unavailable: unavailable);
        var original = new[] { display, placement.Node.ObjectPath, placement.Node.ClassPath }
            .Concat(changes.Select(change => right ? change.RightObjectPath : change.LeftObjectPath))
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal);
        return Side(display, string.Join("\n", original), parts, right);
    }

    private static string? AttachmentChangeLabel(AttachmentChangeKind kind, bool paired) => kind switch
    {
        AttachmentChangeKind.Added when paired => Tr("diff.attachmentAdded"),
        AttachmentChangeKind.Removed when paired => Tr("diff.attachmentRemoved"),
        AttachmentChangeKind.Reparented => Tr("diff.reparented"),
        AttachmentChangeKind.SocketChanged => Tr("diff.socketChanged"),
        AttachmentChangeKind.FolderChanged => Tr("diff.folderChanged"),
        AttachmentChangeKind.RootChanged => Tr("diff.rootChanged"),
        _ => null,
    };

    private sealed record AttachmentPlacement(AttachmentTreeNode Node, string? ParentId);

    public static ComparisonRow IssueRow(string issue, int index) => new($"issue:{index}", Tr("diff.readIssues"), null, null,
        Side(issue, issue, [], false), NotApplicable, ComparisonKind.Unavailable);

    private static (IReadOnlyList<InlinePart> Left, IReadOnlyList<InlinePart> Right) HighlightedValues(
        string? left, string? right, bool changed) => changed ? DiffInteraction.Inline(left, right) : ([], []);

    private static ComparisonValue Side(string? display, string? original, IReadOnlyList<InlinePart> parts, bool added,
        string? label = null, string? fingerprint = null, bool unavailable = false, bool? booleanValue = null)
    {
        if (display != null || original != null || fingerprint != null)
            return new(display ?? original ?? Tr("diff.rawBytes"), original, label, fingerprint, parts, added, ComparisonSideState.Present)
                { BooleanValue = booleanValue };

        return unavailable
            ? new(Tr("diff.unavailable"), null, null, null, [], added, ComparisonSideState.Unavailable)
            : new("—", null, null, null, [], added, ComparisonSideState.Gap);
    }

    private static string? ReferenceKindLabel(AssetReferenceKind? kind) => kind switch
    {
        AssetReferenceKind.Hard => Tr("diff.hardRefTag"),
        AssetReferenceKind.Soft => Tr("diff.softRefTag"),
        _ => null,
    };

    private static string? ChangeNote(ComparisonKind kind) =>
        kind == ComparisonKind.Unchanged ? null : KindLabel(kind);

    internal static string KindLabel(ComparisonKind? kind) => kind switch
    {
        ComparisonKind.Added => Tr("diff.added"),
        ComparisonKind.Removed => Tr("common.deleted"),
        ComparisonKind.Modified => Tr("common.modified"),
        ComparisonKind.Unavailable => Tr("diff.unavailable"),
        ComparisonKind.Unchanged => Tr("diff.unchanged"),
        _ => Tr("diff.group"),
    };

    private static readonly ComparisonValue NotApplicable = new("", null, null, null, [], false, ComparisonSideState.NotApplicable);

    private sealed class Branch(string label, string id)
    {
        public string Label { get; } = label;
        public string Id { get; } = id;
        public FieldComparison? Field { get; set; }
        public Dictionary<string, Branch> Children { get; } = new(StringComparer.Ordinal);
        public bool Contains(string key) => Field?.Key == key || Children.Values.Any(child => child.Contains(key));
    }
}
