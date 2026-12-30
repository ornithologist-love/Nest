using UAssetAPI;

namespace HeronUAssetDiff.Core;

public enum AttachmentNodeKind { Actor, Component, Blueprint, Folder, External, Unresolved }
public enum AttachmentTargetKind { NotApplicable, Unknown, None, Root, Local, External, Unresolved }
public enum AttachmentChangeKind { Added, Removed, Reparented, SocketChanged, FolderChanged, RootChanged }

public sealed record AttachmentTarget(AttachmentTargetKind Kind, string? NodeId = null, string? ObjectPath = null);

public sealed record AttachmentNode(string Id, string Name, string ClassPath, AttachmentNodeKind Kind,
    string? ObjectPath, string? OwnerId, AttachmentTarget Parent, string? Socket, string? FolderPath)
{
    public string? FolderRoot { get; init; }
    public string? FolderObjectPath { get; init; }
    public Guid? FolderGuid { get; init; }
    public AttachmentTarget? RootComponent { get; init; }
    public string? RootComponentId => RootComponent?.NodeId;
}

public sealed record AttachmentSnapshot(IReadOnlyList<AttachmentNode> Nodes);

public sealed record AttachmentTreeNode(string Id, string Name, string ClassPath, AttachmentNodeKind Kind,
    string? ObjectPath, string? ParentName, string? Socket, string? ActorScopeId, IReadOnlyList<AttachmentTreeNode> Children);

public sealed record AttachmentChange(string NodeId, AttachmentChangeKind Kind, string Text,
    string? Left, string? Right, string? LeftObjectPath, string? RightObjectPath)
{
    public string Id => $"{Kind}:{NodeId}";
}

public sealed record AttachmentComparison(IReadOnlyList<AttachmentTreeNode> Left, IReadOnlyList<AttachmentTreeNode> Right,
    IReadOnlyList<AttachmentChange> Changes);

public static class AttachmentHierarchy
{
    private static readonly StringComparer Identity = StringComparer.OrdinalIgnoreCase;

    internal static AttachmentSnapshot Read(UAsset asset, IReadOnlyDictionary<int, string> exportIds,
        IReadOnlyList<SnapshotActorContext> actors, string? packagePath) =>
        new AttachmentSnapshotReader(asset, exportIds, actors, packagePath).Read();

    public static AttachmentComparison Compare(AttachmentSnapshot? left, AttachmentSnapshot? right)
    {
        var before = (left?.Nodes ?? []).ToDictionary(node => node.Id, Identity);
        var after = (right?.Nodes ?? []).ToDictionary(node => node.Id, Identity);
        var changes = new List<AttachmentChange>();
        if (left != null && right != null)
        {
            foreach (var id in before.Keys.Union(after.Keys, Identity).Order(Identity))
            {
                before.TryGetValue(id, out var oldNode);
                after.TryGetValue(id, out var newNode);
                CompareNode(oldNode, newNode, before, after, changes);
            }
        }
        return new(Tree(before), Tree(after), changes);
    }

    private static void CompareNode(AttachmentNode? before, AttachmentNode? after,
        IReadOnlyDictionary<string, AttachmentNode> left, IReadOnlyDictionary<string, AttachmentNode> right,
        ICollection<AttachmentChange> changes)
    {
        if (before == null || after == null)
        {
            var node = after ?? before!;
            var added = before == null;
            changes.Add(new(node.Id, added ? AttachmentChangeKind.Added : AttachmentChangeKind.Removed,
                $"{(added ? AssetText.Tr("assetcore.added", "新增") : AssetText.Tr("assetcore.removed", "移除"))} {node.Name}",
                before is null ? null : TreePlacement(before, left), after is null ? null : TreePlacement(after, right),
                before?.ObjectPath, after?.ObjectPath));
            return;
        }

        var wasAttached = IsAttachment(before.Parent);
        var isAttached = IsAttachment(after.Parent);
        var parentChanged = (wasAttached || isAttached) && !SameTarget(before.Parent, after.Parent);
        if (parentChanged)
        {
            var oldValue = WithSocket(TargetName(before.Parent, before, left), before.Socket);
            var newValue = WithSocket(TargetName(after.Parent, after, right), after.Socket);
            var change = (wasAttached, isAttached) switch
            {
                (false, true) => AttachmentChangeKind.Added,
                (true, false) => AttachmentChangeKind.Removed,
                _ => AttachmentChangeKind.Reparented,
            };
            var operation = change switch
            {
                AttachmentChangeKind.Added => before.Parent.Kind == AttachmentTargetKind.Unknown ? AssetText.Tr("assetcore.attachmentRecordAdded", "新增挂接记录") : AssetText.Tr("assetcore.attachmentAdded", "新增挂接"),
                AttachmentChangeKind.Removed => after.Parent.Kind == AttachmentTargetKind.Unknown ? AssetText.Tr("assetcore.attachmentRecordRemoved", "移除挂接记录") : AssetText.Tr("assetcore.attachmentRemoved", "解除挂接"),
                _ => AssetText.Tr("assetcore.reattached", "重新挂接"),
            };
            changes.Add(new(after.Id, change, $"{after.Name} · {operation} {oldValue} → {newValue}", oldValue, newValue,
                before.Parent.ObjectPath, after.Parent.ObjectPath));
        }

        if (!parentChanged && !SameOptionalName(before.Socket, after.Socket))
        {
            var oldSocket = SocketName(before.Socket);
            var newSocket = SocketName(after.Socket);
            changes.Add(new(after.Id, AttachmentChangeKind.SocketChanged, $"{after.Name} · Socket {oldSocket} → {newSocket}",
                oldSocket, newSocket, before.Parent.ObjectPath, after.Parent.ObjectPath));
        }

        var sameUnresolvedFolder = before.FolderGuid is { } folderId && folderId != Guid.Empty && folderId == after.FolderGuid &&
            (IsUnresolvedFolder(before) || IsUnresolvedFolder(after));
        var folderGuidChanged = before.FolderGuid.HasValue && after.FolderGuid.HasValue && before.FolderGuid != after.FolderGuid;
        if (!sameUnresolvedFolder && (folderGuidChanged || !SameOptionalName(before.FolderPath, after.FolderPath)))
        {
            var oldFolder = NameOrEmpty(before.FolderPath, AssetText.Tr("assetcore.noFolder", "无文件夹"));
            var newFolder = NameOrEmpty(after.FolderPath, AssetText.Tr("assetcore.noFolder", "无文件夹"));
            changes.Add(new(after.Id, AttachmentChangeKind.FolderChanged, AssetText.Tr("assetcore.folderChange", "{0} · Outliner 文件夹 {1} → {2}", after.Name, oldFolder, newFolder),
                oldFolder, newFolder, before.FolderObjectPath ?? before.FolderPath, after.FolderObjectPath ?? after.FolderPath));
        }

        if (before.RootComponent is { } oldRoot && after.RootComponent is { } newRoot && !SameTarget(oldRoot, newRoot))
        {
            var oldName = TargetName(oldRoot, before, left);
            var newName = TargetName(newRoot, after, right);
            changes.Add(new(after.Id, AttachmentChangeKind.RootChanged, AssetText.Tr("assetcore.rootChange", "{0} · 根组件 {1} → {2}", after.Name, oldName, newName),
                oldName, newName, oldRoot.ObjectPath, newRoot.ObjectPath));
        }
    }

    private static bool SameOptionalName(string? left, string? right) => Identity.Equals(left ?? "", right ?? "");

    private static bool IsUnresolvedFolder(AttachmentNode node) => node.FolderObjectPath?.StartsWith("FolderGuid:", StringComparison.Ordinal) == true;

    private static bool IsAttachment(AttachmentTarget target) =>
        target.Kind is AttachmentTargetKind.Local or AttachmentTargetKind.External or AttachmentTargetKind.Unresolved;

    private static bool SameTarget(AttachmentTarget left, AttachmentTarget right)
    {
        if (left.Kind != right.Kind)
        {
            if (IsAttachment(left) && IsAttachment(right) && (left.NodeId == null || right.NodeId == null))
                return Identity.Equals(left.ObjectPath, right.ObjectPath);
            return (left.Kind is AttachmentTargetKind.None or AttachmentTargetKind.Unknown) &&
                (right.Kind is AttachmentTargetKind.None or AttachmentTargetKind.Unknown);
        }
        if (left.NodeId != null || right.NodeId != null) return Identity.Equals(left.NodeId, right.NodeId);
        return Identity.Equals(left.ObjectPath, right.ObjectPath);
    }

    private static string TargetName(AttachmentTarget target, AttachmentNode source, IReadOnlyDictionary<string, AttachmentNode> nodes) => target.Kind switch
    {
        AttachmentTargetKind.None => AssetText.Tr("assetcore.none", "无"),
        AttachmentTargetKind.Unknown => AssetText.Tr("assetcore.unserialized", "未序列化"),
        AttachmentTargetKind.NotApplicable => "—",
        AttachmentTargetKind.Root => AssetText.Tr("assetcore.rootNode", "根节点"),
        _ => target.NodeId is { } id && nodes.TryGetValue(id, out var node) ? LocalName(source, node, nodes) : ExternalName(target.ObjectPath),
    };

    private static string LocalName(AttachmentNode source, AttachmentNode target, IReadOnlyDictionary<string, AttachmentNode> nodes) =>
        target.OwnerId is { } owner && !Identity.Equals(owner, source.OwnerId ?? source.Id) && nodes.TryGetValue(owner, out var actor)
            ? $"{actor.Name} / {target.Name}" : target.Name;

    private static string WithSocket(string parent, string? socket) => string.IsNullOrEmpty(socket) ? parent : $"{parent}@{socket}";
    private static string SocketName(string? value) => NameOrEmpty(value is { Length: > 0 } ? "@" + value : value, AssetText.Tr("assetcore.noSocket", "无 Socket"));
    private static string NameOrEmpty(string? value, string empty) => value == null ? AssetText.Tr("assetcore.unserialized", "未序列化") : value.Length == 0 ? empty : value;

    private static string ExternalName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return AssetText.Tr("assetcore.targetUnresolved", "目标待解析");
        const string level = ".PersistentLevel.";
        var levelStart = path.IndexOf(level, StringComparison.OrdinalIgnoreCase);
        if (levelStart >= 0)
        {
            var target = path[(levelStart + level.Length)..];
            var separator = target.IndexOf('.');
            return separator < 0 ? target : $"{target[..separator]} / {target[(separator + 1)..]}";
        }
        var parts = path[(path.LastIndexOf('/') + 1)..].Split('.', ':');
        return parts.Length > 2 ? string.Join(" / ", parts[^2..]) : parts[^1];
    }
    private static string TreePlacement(AttachmentNode node, IReadOnlyDictionary<string, AttachmentNode> nodes) =>
        node.Kind == AttachmentNodeKind.Actor && !string.IsNullOrEmpty(node.FolderPath) && !IsAttachment(node.Parent)
            ? node.FolderPath : WithSocket(TargetName(node.Parent, node, nodes), node.Socket);

    private static IReadOnlyList<AttachmentTreeNode> Tree(IReadOnlyDictionary<string, AttachmentNode> nodes)
    {
        var branches = nodes.Values.ToDictionary(node => node.Id, node => new Branch(node.Id, node.Name, node.ClassPath,
            node.Kind, node.ObjectPath, TargetName(node.Parent, node, nodes), node.Socket,
            node.Kind is AttachmentNodeKind.Actor or AttachmentNodeKind.Blueprint ? node.Id : node.OwnerId), Identity);
        foreach (var node in nodes.Values.OrderBy(node => node.Id, Identity))
        {
            var branch = branches[node.Id];
            var parent = ParentBranch(node);
            if (parent != null && !WouldCycle(branch, parent))
            {
                branch.Parent = parent;
                parent.Children.Add(branch);
            }
        }
        return Sort(branches.Values.Where(branch => branch.Parent == null)).Select(Build).ToArray();

        Branch? ParentBranch(AttachmentNode node)
        {
            if (node.Parent.NodeId is { } targetId && branches.TryGetValue(targetId, out var target)) return target;
            if (node.Parent.Kind == AttachmentTargetKind.External && node.Parent.ObjectPath is { } external)
                return Virtual("external:" + external, ExternalName(external), AttachmentNodeKind.External, external, null);
            if (node.Parent.Kind == AttachmentTargetKind.Unresolved && node.Parent.ObjectPath is { } unresolved)
                return Virtual("unresolved:" + unresolved, ExternalName(unresolved), AttachmentNodeKind.Unresolved, unresolved, null);
            if (node.OwnerId is { } owner && branches.TryGetValue(owner, out var container)) return container;
            if (node.Kind != AttachmentNodeKind.Actor || string.IsNullOrEmpty(node.FolderPath)) return null;

            Branch? folder = null;
            var path = "";
            foreach (var name in node.FolderPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                path = path.Length == 0 ? name : path + "/" + name;
                folder = Virtual($"folder:{node.FolderRoot}:{path}", name, AttachmentNodeKind.Folder, path, folder);
            }
            return folder;
        }

        Branch Virtual(string id, string name, AttachmentNodeKind kind, string? path, Branch? parent)
        {
            if (branches.TryGetValue(id, out var branch)) return branch;
            branch = new(id, name, "", kind, path, parent?.Name, null, null) { Parent = parent };
            branches.Add(id, branch);
            parent?.Children.Add(branch);
            return branch;
        }
    }

    private static bool WouldCycle(Branch child, Branch? parent)
    {
        for (var branch = parent; branch != null; branch = branch.Parent)
            if (ReferenceEquals(branch, child)) return true;
        return false;
    }

    private static IOrderedEnumerable<Branch> Sort(IEnumerable<Branch> branches) =>
        branches.OrderBy(branch => branch.Kind == AttachmentNodeKind.Folder ? 0 : 1)
            .ThenBy(branch => branch.Name, Identity).ThenBy(branch => branch.Id, Identity);

    private static AttachmentTreeNode Build(Branch branch) => new(branch.Id, branch.Name, branch.ClassPath,
        branch.Kind, branch.ObjectPath, branch.ParentName, branch.Socket, branch.ActorScopeId,
        Sort(branch.Children).Select(Build).ToArray());

    private sealed class Branch(string id, string name, string classPath, AttachmentNodeKind kind,
        string? objectPath, string? parentName, string? socket, string? actorScopeId)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string ClassPath { get; } = classPath;
        public AttachmentNodeKind Kind { get; } = kind;
        public string? ObjectPath { get; } = objectPath;
        public string? ParentName { get; } = parentName;
        public string? Socket { get; } = socket;
        public string? ActorScopeId { get; } = actorScopeId;
        public Branch? Parent { get; set; }
        public List<Branch> Children { get; } = [];
    }
}
