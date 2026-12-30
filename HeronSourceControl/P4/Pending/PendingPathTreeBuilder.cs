using System.ComponentModel;
using Avalonia.Media.Imaging;

namespace HeronUAssetDiff;

internal enum PendingViewMode
{
    Tree,
    List,
}

internal enum PendingNodeKind
{
    Changelist,
    Folder,
    Shelf,
    File,
    More,
}

internal sealed class PendingTreeNode : INotifyPropertyChanged
{
    internal const int PageSize = 200;
    private IReadOnlyList<Func<PendingTreeNode>>? childFactories;
    private readonly List<PendingTreeNode> children = [];
    internal int PageLimit { get; set; } = PageSize;
    private PendingTreeNode? moreRow;
    private bool isExpanded;
    internal Func<IReadOnlyList<Func<PendingTreeNode>>>? LoadChildren { private get; set; }
    internal string? FirstDepotPath { private get; set; }
    internal PendingTreeNode? PageOwner { get; init; }
    internal PendingTreeNode? Parent { get; set; }
    // Keep the entire filtered scope, including collapsed folders and unmaterialized pages.
    internal IReadOnlyList<PendingFileItem> MatchedFiles { get; init; } = [];
    internal int MatchedShelfCount { get; set; }
    internal int Depth { get; set; }
    public string AccessibleName => IsMore ? Title : string.Join(Tr("common.comma"),
        new[] { Title, Subtitle, BadgeText, SecondaryBadgeText }.Where(x => !string.IsNullOrWhiteSpace(x)));
    public override string ToString() => AccessibleName;
    public Avalonia.Thickness Indent => new(Depth * 16, 0, 0, 0);
    public bool CanExpand => LoadChildren != null || Kind == PendingNodeKind.Shelf && Changelist is { ShelfFiles: null };
    public bool IsMore => Kind == PendingNodeKind.More;
    public string ExpandLabel => IsExpanded ? Tr("pending.collapse") : Tr("pending.expand");
    public string Chevron => IsExpanded ? "\u25BE" : "\u25B8";

    public PendingTreeNode(
        PendingNodeKind kind,
        int changeNumber,
        string title,
        string subtitle,
        string badgeText,
        string secondaryBadgeText,
        string fullPath,
        string tooltip,
        Bitmap? icon,
        PendingChangelistItem? changelist = null,
        PendingFileItem? file = null,
        bool isAdded = false,
        bool isRemoved = false,
        bool isExpanded = true)
    {
        Kind = kind;
        ChangeNumber = changeNumber;
        Title = title;
        Subtitle = subtitle;
        BadgeText = file?.IsShelved == true ? Tr("pending.shelfBadge", badgeText) : badgeText;
        SecondaryBadgeText = secondaryBadgeText;
        FullPath = fullPath;
        Tooltip = tooltip;
        Icon = icon;
        Changelist = changelist;
        File = file;
        IsAdded = isAdded;
        IsRemoved = isRemoved;
        IsExpanded = isExpanded;
    }

    public PendingNodeKind Kind { get; }
    public int ChangeNumber { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string BadgeText { get; private set; }
    public string SecondaryBadgeText { get; }
    public string FullPath { get; }
    public string Tooltip { get; }
    public Bitmap? Icon { get; }
    public PendingChangelistItem? Changelist { get; private set; }
    public PendingFileItem? File { get; }
    public bool IsAdded { get; }
    public bool IsRemoved { get; }
    public bool NeedsAttention => File is { Unresolved: true } or { Behind: true } or { OtherLock.Length: > 0 };
    public bool HasSubmitLock => File?.OurLock == true;

    public bool IsChangelist => Kind == PendingNodeKind.Changelist;
    public bool IsShelfOnly => IsChangelist && Changelist is { HasShelf: true, Files.Count: 0 };
    public bool IsFolder => Kind is PendingNodeKind.Folder or PendingNodeKind.Shelf;
    public bool IsDirectory => Kind == PendingNodeKind.Folder;
    public bool IsShelf => Kind == PendingNodeKind.Shelf;
    public bool ShowShelfBadge => IsShelf || File?.IsShelved == true;
    public bool IsFile => Kind == PendingNodeKind.File;
    public string StatusLetter => File?.Action switch
    {
        "add" or "branch" => "A",
        "delete" => "D",
        "move/add" or "move/delete" => "R",
        "edit" or "integrate" => "M",
        null => "",
        _ => "?"
    };
    public bool IsRename => StatusLetter == "R";
    public bool ShowMetadata => !IsFile && HasSecondaryBadge;
    public bool ShowPill => !IsFile && HasBadge;
    public string StatusHint => $"{BadgeText}  {SecondaryBadgeText}".Trim();
    public bool HasIcon => Icon != null;
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);
    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool HasSecondaryBadge => !string.IsNullOrWhiteSpace(SecondaryBadgeText);

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsExpanded
    {
        get => isExpanded;
        set
        {
            if (isExpanded == value) return;
            isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new(nameof(Chevron)));
            PropertyChanged?.Invoke(this, new(nameof(ExpandLabel)));
        }
    }

    internal bool InShelf => Kind == PendingNodeKind.Shelf || File?.IsShelved == true || Parent?.InShelf == true;

    internal IEnumerable<PendingFileItem> OpenedFiles()
    {
        if (InShelf || IsMore) return [];
        if (File != null) return [File];
        if (IsChangelist) return MatchedFiles;
        var root = Parent;
        while (root != null && !root.IsChangelist) root = root.Parent;
        var prefix = "//" + FullPath.Trim('/') + "/";
        return root?.MatchedFiles.Where(f => f.DepotPath.StartsWith(prefix, StringComparison.Ordinal)) ?? [];
    }

    internal void CompleteShelfLoad(PendingChangelistItem updated, IReadOnlyList<PendingFileItem> files,
        Func<IReadOnlyList<Func<PendingTreeNode>>>? loadChildren)
    {
        Changelist = updated;
        if (Parent is { Kind: PendingNodeKind.Changelist } parent)
        {
            parent.Changelist = updated;
            parent.MatchedShelfCount = files.Count;
        }
        BadgeText = files.Count == 0 ? Tr("pending.empty") : Tr("pending.fileBadge", files.Count);
        FirstDepotPath = files.FirstOrDefault()?.DepotPath;
        LoadChildren = loadChildren;
        IsExpanded = files.Count > 0;
        PropertyChanged?.Invoke(this, new(nameof(BadgeText)));
        PropertyChanged?.Invoke(this, new(nameof(CanExpand)));
        PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
    }

    internal string? FindFirstDepotPath() => File?.DepotPath ?? FirstDepotPath;

    internal PendingTreeNode? LoadNextPage()
    {
        var firstNewIndex = children.Count;
        PageLimit += PageSize;
        moreRow = null;
        _ = GetVisibleChildren();
        return children.Count > firstNewIndex ? children[firstNewIndex] : null;
    }

    internal IEnumerable<PendingTreeNode> GetVisibleChildren()
    {
        if (LoadChildren == null) return [];
        childFactories ??= LoadChildren();
        var limit = Math.Min(PageLimit, childFactories.Count);
        for (var i = children.Count; i < limit; i++) children.Add(childFactories[i]());
        if (limit >= childFactories.Count) return children;

        return children.Append(moreRow ??= new PendingTreeNode(PendingNodeKind.More, ChangeNumber,
            Tr("pending.showMoreItems", Math.Min(PageSize, childFactories.Count - limit), childFactories.Count - limit),
            "", "", "", "", "", null, isExpanded: false) { PageOwner = this });
    }

    // Follow just the matching directory chain. Shelves can contain the same path.
    // For files beyond a loaded page, the caller narrows the query instead of
    // creating every preceding file in a large changelist.
    internal PendingTreeNode? RevealOpenedFile(string depot)
    {
        if (!IsChangelist || !MatchedFiles.Any(f => f.DepotPath == depot)) return null;
        var parent = this;
        while (true)
        {
            parent.IsExpanded = true;
            var next = parent.GetVisibleChildren().FirstOrDefault(n =>
                n.IsFile && n.FullPath == depot ||
                n.IsDirectory && depot.StartsWith(n.FullPath + "/", StringComparison.Ordinal));
            if (next == null || next.IsFile) return next;
            parent = next;
        }
    }

    internal void SetExpandedRecursive(bool expanded)
    {
        if (!CanExpand) return;
        // Shelves fetch their children on the first explicit expand.
        if (expanded && IsShelf && Changelist?.ShelfFiles == null) return;
        IsExpanded = expanded;
        // Collapsing never realizes more nodes.
        var descendants = expanded ? GetVisibleChildren() : children;
        foreach (var child in descendants) child.SetExpandedRecursive(expanded);
    }
}

/// <summary>
/// Builds PendingList display trees in either Smart Compact Tree mode (collapsing common path prefixes
/// and single-child directory chains) or flat List mode.
/// </summary>
internal static class PendingPathTreeBuilder
{
    public static IReadOnlyList<PendingTreeNode> Build(
        IReadOnlyList<PendingChangelistItem> changelists,
        PendingViewMode mode,
        string? filterQuery, IReadOnlySet<string>? openedPaths = null)
    {
        var query = string.IsNullOrWhiteSpace(filterQuery) ? null : filterQuery.Trim();
        var roots = new List<PendingTreeNode>(changelists.Count);

        foreach (var cl in changelists)
        {
            var visibleFiles = FilterFiles(cl, cl.Files, query, out var clMatchesQuery);
            if (openedPaths != null)
            {
                visibleFiles = visibleFiles.Where(f => openedPaths.Contains(f.DepotPath)).ToArray();
                if (visibleFiles.Count == 0) continue;
            }
            var visibleShelved = cl.ShelfFiles == null || openedPaths != null ? null : VisibleShelfFiles(cl, query);
            var showShelf = openedPaths == null && cl.HasShelf && (cl.ShelfFiles == null || clMatchesQuery || visibleShelved?.Count > 0);

            if (query != null && !clMatchesQuery && visibleFiles.Count == 0 && !showShelf) continue;

            var clTitle = cl.IsDefault ? "default" : $"CL {cl.Number}";
            var clSubtitle = cl.IsDefault
                ? (visibleFiles.Count == 0 ? Tr("pending.defaultPendingEmpty") : Tr("pending.defaultPendingList"))
                : (string.IsNullOrWhiteSpace(cl.SingleLineDescription) ? Tr("pending.noDescription") : cl.SingleLineDescription);
            var clBadge = visibleFiles.Count == 0 ? (cl.HasShelf ? Tr("pending.hasShelf") : Tr("pending.empty")) :
                cl.HasShelf ? Tr("pending.fileBadgeShelf", visibleFiles.Count) : Tr("pending.fileBadge", visibleFiles.Count);
            var clUserBadge = string.IsNullOrWhiteSpace(cl.User) ? "" : $"@{cl.User}";
            var clTooltip = cl.IsDefault
                ? Tr("pending.defaultFileCount", visibleFiles.Count)
                : $"CL {cl.Number} @{cl.User}\n{cl.Description}";

            var expandFolders = visibleFiles.Count <= PendingTreeNode.PageSize;
            var expandCl = showShelf && (cl.Files.Count > 0 || query != null) ||
                visibleFiles.Count > 0 && (expandFolders || query != null);
            var clNode = new PendingTreeNode(
                PendingNodeKind.Changelist,
                cl.Number,
                clTitle,
                clSubtitle,
                clBadge,
                clUserBadge,
                cl.DisplayNumber,
                clTooltip,
                cl.HasShelf && cl.Files.Count == 0 ? null : P4VIcons.PendingChangelistIcon,
                changelist: cl,
                isExpanded: expandCl)
            {
                MatchedFiles = visibleFiles,
                MatchedShelfCount = visibleShelved?.Count ?? 0,
                FirstDepotPath = visibleFiles.FirstOrDefault()?.DepotPath,
                LoadChildren = visibleFiles.Count == 0 && !showShelf ? null
                    : () => BuildClChildren(cl, mode, visibleFiles, showShelf, visibleShelved, expandFolders, query != null),
            };

            roots.Add(clNode);
        }

        return roots;
    }

    private static IReadOnlyList<Func<PendingTreeNode>> BuildClChildren(PendingChangelistItem cl, PendingViewMode mode,
        IReadOnlyList<PendingFileItem> opened, bool showShelf, IReadOnlyList<PendingFileItem>? shelved, bool expandFolders,
        bool filtering)
    {
        var files = FileChildren(opened, expandFolders);
        if (!showShelf) return files;
        Func<PendingTreeNode> shelf = () => new(PendingNodeKind.Shelf, cl.Number, Tr("pending.shelvedFiles"), "",
            shelved == null ? Tr("pending.expandToView") : shelved.Count == 0 ? Tr("pending.empty") : Tr("pending.fileBadge", shelved.Count), "", "", $"CL {cl.Number} · Shelved Files",
            P4VIcons.ShelfIcon, changelist: cl, isExpanded: filtering && shelved is { Count: > 0 })
        {
            FirstDepotPath = shelved?.FirstOrDefault()?.DepotPath,
            LoadChildren = shelved is { Count: > 0 } ? () => FileChildren(shelved, shelved.Count <= PendingTreeNode.PageSize) : null,
        };
        return [shelf, .. files];

        IReadOnlyList<Func<PendingTreeNode>> FileChildren(IReadOnlyList<PendingFileItem> entries, bool expand) =>
            mode == PendingViewMode.List ? FileFactories(entries, CreateListFileNode)
                : BuildCompactTreeChildren(cl.Number, entries, expand);
    }

    internal static void CompleteShelfLoad(PendingTreeNode node, PendingChangelistItem change, PendingViewMode mode, string? filter)
    {
        var query = filter?.Trim();
        var files = VisibleShelfFiles(change, query);
        node.CompleteShelfLoad(change, files, files.Count == 0 ? null : () => mode == PendingViewMode.List
            ? FileFactories(files, CreateListFileNode)
            : BuildCompactTreeChildren(change.Number, files, files.Count <= PendingTreeNode.PageSize));
    }

    internal static IReadOnlyList<PendingFileItem> VisibleShelfFiles(PendingChangelistItem change, string? query)
    {
        return FilterFiles(change, change.ShelfFiles ?? [], query?.Trim(), out _);
    }

    private static IReadOnlyList<PendingFileItem> FilterFiles(PendingChangelistItem change,
        IReadOnlyList<PendingFileItem> files, string? query, out bool matchesChange)
    {
        // A pasted Depot path must never select a similarly named file, or an
        // entire changelist whose description happens to mention that path.
        if (query != null && query.StartsWith("//", StringComparison.Ordinal))
        {
            matchesChange = false;
            var path = query.EndsWith("/...", StringComparison.Ordinal) ? query[..^4] : query.TrimEnd('/');
            var prefix = path + "/";
            return files.Where(f => f.DepotPath == path ||
                f.DepotPath.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        }
        matchesChange = string.IsNullOrEmpty(query) || change.DisplayNumber.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            change.Description.Contains(query, StringComparison.OrdinalIgnoreCase) || change.User.Contains(query, StringComparison.OrdinalIgnoreCase);
        if (matchesChange || query == null) return files;
        return files.Where(file => P4ChangelistSource.MatchesPath(file.DepotPath, query) ||
            file.ActionLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            file.OtherLock.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static PendingTreeNode CreateListFileNode(PendingFileItem file)
    {
        var icon = P4VIcons.ForAction(file.Action, file.IsAdded, file.IsRemoved);
        var revAndType = string.Join(" ", new[] { file.RevisionText, file.TypeBadge }.Where(s => s.Length > 0));
        return new PendingTreeNode(
            PendingNodeKind.File,
            file.ChangeNumber,
            P4ChangelistSource.DisplayPath(file.DepotPath),
            "",
            file.ActionLabel,
            revAndType,
            file.DepotPath,
            $"{file.DepotPath} {revAndType} ({file.ActionLabel}) {file.OtherLock}".Trim(),
            icon,
            file: file,
            isAdded: file.IsAdded,
            isRemoved: file.IsRemoved,
            isExpanded: false);
    }

    private static PendingTreeNode CreateTreeFileNode(PendingFileItem file)
    {
        var icon = P4VIcons.ForAction(file.Action, file.IsAdded, file.IsRemoved);
        var revAndType = string.Join(" ", new[] { file.RevisionText, file.TypeBadge }.Where(s => s.Length > 0));
        return new PendingTreeNode(
            PendingNodeKind.File,
            file.ChangeNumber,
            file.FileName,
            "",
            file.ActionLabel,
            revAndType,
            file.DepotPath,
            $"{file.DepotPath} {revAndType} ({file.ActionLabel}) {file.OtherLock}".Trim(),
            icon,
            file: file,
            isAdded: file.IsAdded,
            isRemoved: file.IsRemoved,
            isExpanded: false);
    }

    /// <summary>
    /// Builds a trie of depot directory segments and compacts every chain where a directory has
    /// zero direct files and exactly one child directory into a single "a/b/c" node.
    /// </summary>
    private static IReadOnlyList<Func<PendingTreeNode>> BuildCompactTreeChildren(
        int changeNumber, IReadOnlyList<PendingFileItem> files, bool expandFolders)
    {
        var root = new FolderBucket("", "");
        foreach (var file in files)
        {
            var current = root;
            current.AddDescendant(file.DepotPath);
            foreach (var segment in SplitDepotDirectory(file.DepotDirectory))
            {
                if (!current.Folders.TryGetValue(segment, out var next))
                {
                    var full = current.FullPath.Length == 0 ? segment : $"{current.FullPath}/{segment}";
                    next = new FolderBucket(segment, full);
                    current.Folders.Add(segment, next);
                }
                current = next;
                current.AddDescendant(file.DepotPath);
            }
            current.Files.Add(file);
        }
        return ChildFactories(changeNumber, root, expandFolders, expandSingleFolder: true);
    }

    private static IReadOnlyList<Func<PendingTreeNode>> FileFactories(
        IEnumerable<PendingFileItem> files, Func<PendingFileItem, PendingTreeNode> create) =>
        files.Select<PendingFileItem, Func<PendingTreeNode>>(file => () => create(file)).ToArray();

    private static IReadOnlyList<Func<PendingTreeNode>> ChildFactories(
        int changeNumber, FolderBucket folder, bool expandFolders, bool expandSingleFolder = false) =>
        folder.Folders.Values.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .Select<FolderBucket, Func<PendingTreeNode>>(child => () => BuildCompactedFolderNode(changeNumber, child, expandFolders,
                expandSingleFolder && folder.Folders.Count == 1 && folder.Files.Count == 0))
            .Concat(FileFactories(folder.Files.OrderBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.FileName, StringComparer.Ordinal), CreateTreeFileNode)).ToArray();

    private static PendingTreeNode BuildCompactedFolderNode(int changeNumber, FolderBucket bucket, bool expandFolders, bool expandThisFolder)
    {
        var label = bucket.Name;
        var current = bucket;
        while (current.Files.Count == 0 && current.Folders.Count == 1)
        {
            current = current.Folders.Values.First();
            label = $"{label}/{current.Name}";
        }

        return new PendingTreeNode(PendingNodeKind.Folder, changeNumber, P4ChangelistSource.DisplayPath(label), "", $"{current.TotalFiles}", "",
            current.FullPath, Tr("pending.pathFileCount", current.FullPath, current.TotalFiles), P4VIcons.DepotFolderIcon, isExpanded: expandFolders || expandThisFolder)
        {
            FirstDepotPath = current.FirstDepotPath,
            LoadChildren = () => ChildFactories(changeNumber, current, expandFolders),
        };
    }

    internal static IReadOnlyList<PendingTreeNode> FlattenVisible(IReadOnlyList<PendingTreeNode> roots)
    {
        var visible = new List<PendingTreeNode>();
        void Append(PendingTreeNode node, PendingTreeNode? parent, int depth)
        {
            node.Parent = parent;
            node.Depth = depth;
            visible.Add(node);
            if (!node.IsExpanded) return;
            foreach (var child in node.GetVisibleChildren()) Append(child, node, depth + 1);
        }
        foreach (var root in roots) Append(root, null, 0);
        return visible;
    }

    internal static string[] SplitDepotDirectory(string depotDirectory)
    {
        if (string.IsNullOrWhiteSpace(depotDirectory)) return [];
        var trimmed = depotDirectory.TrimEnd('/');
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            var rest = trimmed[2..];
            var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return [];
            parts[0] = "//" + parts[0];
            return parts;
        }
        return trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class FolderBucket(string name, string fullPath)
    {
        public string Name { get; } = name;
        public string FullPath { get; } = fullPath;
        public Dictionary<string, FolderBucket> Folders { get; } = new(StringComparer.Ordinal);
        public List<PendingFileItem> Files { get; } = [];

        public int TotalFiles { get; private set; }
        public string? FirstDepotPath { get; private set; }

        public void AddDescendant(string depotPath)
        {
            TotalFiles++;
            FirstDepotPath ??= depotPath;
        }
    }
}
