using Avalonia;
using HeronUAssetDiff.Core;

namespace HeronUAssetDiff;

internal enum GraphMode { Blueprint, Dependencies, Shadows }

internal static class AssetGraphWires
{
    internal const string SoftWire = "软引用";
    internal const string HardWire = "硬引用";
    internal const string MixedWire = "软 / 硬引用";

    internal static string WireType(AssetReferenceKind? kind) =>
        kind == AssetReferenceKind.Soft ? SoftWire : HardWire;

    internal static string WireLabel(string type) => type switch
    {
        SoftWire => Tr("diff.softReference"),
        HardWire => Tr("diff.hardReference"),
        MixedWire => Tr("diff.mixedReference"),
        _ => type,
    };
}

internal enum GraphSide { Both, Left, Right }
internal enum NodeStyle { Event, Call, Variable, Flow, Comment, Source, Asset, Shadow }

internal sealed record GraphPort(string Key, string Label, string Category, string Type, string Value, bool Output,
    ComparisonKind Kind, bool Hidden);
internal sealed record GraphDetail(string Name, string? Before, string? After, ComparisonKind Kind, OverviewTarget? Target);
internal sealed record GraphCard(string Id, string Title, string Subtitle, NodeStyle Style, ComparisonKind Kind,
    OverviewTarget? Target, IReadOnlyList<GraphDetail> Details)
{
    public IReadOnlyList<GraphPort> Ports { get; init; } = [];
    public Point? Position { get; init; }
    public Size? CommentSize { get; init; }
    public string? Note { get; init; }
    public string? Warning { get; init; }
    public string? Path { get; init; }
    public bool Matches(string query)
    {
        bool Hit(string? text) => text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
        return query.Length == 0 || Hit(Title) || Hit(Subtitle) || Hit(Note) || Hit(Path)
            || Ports.Any(p => Hit(p.Label) || Hit(p.Type) || Hit(p.Value))
            || Details.Any(d => Hit(d.Name) || Hit(d.Before) || Hit(d.After));
    }
}

internal readonly record struct GraphRoute(string From, string? Output, string To, string? Input);
internal sealed record GraphWire(GraphRoute Route, string Type, ComparisonKind Kind);
internal sealed record GraphPage(GraphMode Mode, string Id, string Name, IReadOnlyList<GraphCard> Cards,
    IReadOnlyList<GraphWire> Wires, string Description)
{
    public int Changes => Cards.Count(card => AssetGraphs.Changed(card.Kind));
    public override string ToString() => $"{Name}  ·  {Cards.Count}";
}

// Project the two snapshots onto a shared set of semantic node and pin identities.
// Building a graph never opens referenced packages or contacts the workspace.
internal sealed class AssetGraphs
{
    private readonly GraphSide side;
    private readonly Dictionary<string, SnapshotObject> before;
    private readonly Dictionary<string, SnapshotObject> after;
    private readonly Dictionary<string, string> aliases;
    private readonly Dictionary<string, ObjectComparison> objects;
    private readonly AssetDiffResult diff;
    private readonly CancellationToken token;
    private readonly Dictionary<string, GraphCard> nodes = new();
    private readonly List<GraphWire> wires = [];
    private readonly List<GraphPage> pages = [];

    private AssetGraphs(AssetSnapshot? left, AssetSnapshot? right, AssetDiffResult result, GraphSide side, CancellationToken token)
    {
        this.side = side;
        this.token = token;
        diff = result;
        objects = result.Objects.ToDictionary(o => o.Id, StringComparer.OrdinalIgnoreCase);
        aliases = result.Objects.Where(o => o.LeftSourceId != null)
            .ToDictionary(o => o.LeftSourceId!, o => o.Id, StringComparer.OrdinalIgnoreCase);
        before = left?.Objects.ToDictionary(o => Align(o.Id), StringComparer.OrdinalIgnoreCase) ?? [];
        after = right?.Objects.ToDictionary(o => o.Id, StringComparer.OrdinalIgnoreCase) ?? [];
    }

    public static IReadOnlyList<GraphPage> Build(AssetSnapshot? left, AssetSnapshot? right, AssetDiffResult result,
        GraphSide side, CancellationToken token)
    {
        var model = new AssetGraphs(left, right, result, side, token);
        model.AddBlueprints();
        model.AddReferences();
        model.AddLocalReferences(left, right);
        model.AddShadows();
        return model.pages;
    }

    public static bool Changed(ComparisonKind kind) => kind is ComparisonKind.Added or ComparisonKind.Removed or ComparisonKind.Modified;
    private string Align(string id) => aliases.GetValueOrDefault(id, id);
    private ComparisonKind Visible(ComparisonKind kind) => side == GraphSide.Both ? kind : ComparisonKind.Unchanged;
    private T? Display<T>(T? a, T? b) where T : class => side switch
    {
        GraphSide.Left => a, GraphSide.Right => b, _ => b ?? a,
    };

    private void AddBlueprints()
    {
        var groups = new Dictionary<string, List<GraphCard>>();
        foreach (var obj in diff.Objects)
        {
            token.ThrowIfCancellationRequested();
            var a = before.GetValueOrDefault(obj.Id);
            var b = after.GetValueOrDefault(obj.Id);
            if (Display(a, b) is not { Blueprint: { } node } current) continue;
            string graph = current.ParentId == null ? "" : ReferenceEquals(current, a) ? Align(current.ParentId) : current.ParentId;
            if (!groups.TryGetValue(graph, out var cards)) groups.Add(graph, cards = []);
            var details = Details(obj);
            var ports = Ports(a?.Blueprint, b?.Blueprint, details);
            var values = current.Fields.ToDictionary(f => f.Key, f => f.Value);
            string? Value(string key) => values.GetValueOrDefault(key);
            int Number(string key) => int.TryParse(Value(key), out int n) ? n : 0;
            string type = Leaf(current.ClassPath);
            var (style, title) = NodeTitle(type, Value);
            var kind = Visible(obj.Kind) switch
            {
                ComparisonKind.Modified when !details.Any(d => Changed(d.Kind)) => ComparisonKind.Unchanged,
                var other => other,
            };
            var card = new GraphCard(obj.Id, title, current.Name, style, kind, new(obj.Id, null), details)
            {
                Position = new(Number("NodePosX"), Number("NodePosY")),
                Ports = ports, Note = style == NodeStyle.Comment ? null : Value("NodeComment"),
                CommentSize = style == NodeStyle.Comment && Number("NodeWidth") > 0 && Number("NodeHeight") > 0
                    ? new Size(Number("NodeWidth"), Number("NodeHeight")) : null,
                Warning = !node.PinsReadable || (side == GraphSide.Both &&
                    (a?.Blueprint?.PinsReadable == false || b?.Blueprint?.PinsReadable == false))
                    ? Tr("diff.pinsUnresolved") : null,
            };
            nodes.Add(card.Id, card);
            cards.Add(card);
        }
        if (nodes.Count == 0) return;
        var oldRoutes = Routes(before, true);
        var newRoutes = Routes(after, false);
        foreach (var route in oldRoutes.Keys.Union(newRoutes.Keys))
        {
            string? oldType = oldRoutes.GetValueOrDefault(route), newType = newRoutes.GetValueOrDefault(route);
            if (Display(oldType, newType) is not { } type) continue;
            bool partial = nodes[route.From].Warning != null || nodes[route.To].Warning != null;
            wires.Add(new(route, type, partial ? ComparisonKind.Unavailable : Visible(Change(oldType, newType))));
        }
        var byGraph = groups.SelectMany(p => p.Value.Select(node => (node.Id, Graph: p.Key))).ToDictionary(p => p.Id, p => p.Graph);
        var connections = wires.Where(w => byGraph[w.Route.From] == byGraph[w.Route.To]).ToLookup(w => byGraph[w.Route.From]);
        foreach (var (id, cards) in groups)
        {
            string name = Display(before.GetValueOrDefault(id), after.GetValueOrDefault(id))?.Name ?? Tr("diff.ungroupedNode");
            var pageCards = cards.Select(card => nodes[card.Id]).OrderBy(c => c.Position?.X).ThenBy(c => c.Position?.Y).ToArray();
            int incomplete = pageCards.Count(c => c.Warning != null);
            pages.Add(new(GraphMode.Blueprint, id, name, pageCards, connections[id].ToArray(),
                incomplete > 0 ? Tr("diff.incompleteNodes", incomplete) : Tr("diff.wiresFromPins")));
        }
        pages.Sort((x, y) =>
        {
            if (x.Changes != y.Changes) return y.Changes.CompareTo(x.Changes);
            if ((x.Name == "EventGraph") != (y.Name == "EventGraph")) return x.Name == "EventGraph" ? -1 : 1;
            return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
        });
    }

    private Dictionary<GraphRoute, string> Routes(Dictionary<string, SnapshotObject> snapshot, bool left)
    {
        var routes = new Dictionary<GraphRoute, string>();
        if ((left && side == GraphSide.Right) || (!left && side == GraphSide.Left)) return routes;
        var pins = snapshot.Where(p => p.Value.Blueprint != null)
            .SelectMany(p => p.Value.Blueprint!.Pins.Select(pin => (p.Key, Pin: pin)))
            .ToDictionary(p => (p.Key, p.Pin.Id), p => p.Pin);
        foreach (var ((id, _), pin) in pins)
        {
            token.ThrowIfCancellationRequested();
            if (!nodes.TryGetValue(id, out var host)) continue;
            foreach (var link in pin.Links)
            {
                string other = left ? Align(link.ObjectId) : link.ObjectId;
                if (!nodes.ContainsKey(other) || !pins.TryGetValue((other, link.PinId), out var peer) || pin.IsOutput == peer.IsOutput)
                {
                    if (host.Warning == null) nodes[id] = host with { Warning = Tr("diff.unmatchedPins") };
                    continue;
                }
                var route = pin.IsOutput ? new GraphRoute(id, pin.Key, other, peer.Key) : new GraphRoute(other, peer.Key, id, pin.Key);
                routes[route] = pin.IsOutput ? pin.Category : peer.Category;
            }
        }
        return routes;
    }

    private GraphPort[] Ports(BlueprintNode? a, BlueprintNode? b, IReadOnlyList<GraphDetail> details)
    {
        var oldPins = a?.Pins.ToDictionary(p => p.Key) ?? [];
        var newPins = b?.Pins.ToDictionary(p => p.Key) ?? [];
        var changedPins = details.Where(d => Changed(d.Kind) && d.Name.StartsWith("Pins.", StringComparison.Ordinal))
            .Select(d => d.Name[..d.Name.LastIndexOf('.')]).ToHashSet();
        var result = new List<GraphPort>();
        foreach (string key in newPins.Keys.Union(oldPins.Keys))
        {
            var first = oldPins.GetValueOrDefault(key);
            var last = newPins.GetValueOrDefault(key);
            if (Display(first, last) is not { } pin) continue;
            // For whole-node additions/removals the card and wires carry the change.
            // Keep hidden engine pins out of the drawing and preserve the port types.
            var kind = Visible(a == null || b == null ? ComparisonKind.Unchanged :
                !a.PinsReadable || !b.PinsReadable ? ComparisonKind.Unavailable :
                first == null ? ComparisonKind.Added : last == null ? ComparisonKind.Removed :
                changedPins.Contains(key) ? ComparisonKind.Modified : ComparisonKind.Unchanged);
            bool connected = first?.Links.Count > 0 || last?.Links.Count > 0;
            result.Add(new(key, pin.Label, pin.Category, pin.Type, pin.Default, pin.IsOutput, kind,
                pin.Hidden && !connected && !Changed(kind) && !pin.Orphaned));
        }
        return result.ToArray();
    }

    private static (NodeStyle, string) NodeTitle(string type, Func<string, string?> value)
    {
        string shortName = type.Replace("K2Node_", "").Replace("AnimGraphNode_", "");
        string? member = value("FunctionReference.MemberName") ?? value("EventReference.MemberName")
            ?? value("VariableReference.MemberName") ?? value("DelegateReference.MemberName")
            ?? value("CustomFunctionName") ?? value("CustomGeneratedFunctionName") ?? value("DelegatePropertyName");
        string? macro = value("MacroGraphReference.MacroGraph");
        return shortName switch
        {
            "VariableSet" => (NodeStyle.Variable, "Set " + (member ?? "Variable")),
            "VariableGet" => (NodeStyle.Variable, "Get " + (member ?? "Variable")),
            "FunctionEntry" => (NodeStyle.Event, member ?? Tr("diff.functionEntry")),
            "FunctionResult" => (NodeStyle.Event, Tr("diff.returnNode")),
            "Event" or "CustomEvent" or "ComponentBoundEvent" => (NodeStyle.Event, member ?? shortName),
            "EdGraphNode_Comment" => (NodeStyle.Comment, value("NodeComment") ?? Tr("diff.comment")),
            "MacroInstance" when macro != null => (NodeStyle.Flow, Leaf(macro)),
            "IfThenElse" => (NodeStyle.Flow, "Branch"),
            "ExecutionSequence" => (NodeStyle.Flow, "Sequence"),
            "Knot" => (NodeStyle.Flow, "Reroute"),
            _ => (NodeStyle.Call, member ?? value("InputActionName") ?? value("InputAxisName")
                ?? value("NodeTitle") ?? shortName),
        };
    }

    private GraphDetail[] Details(ObjectComparison obj) => obj.Fields
        .Where(f => f.Importance == DiffImportance.Business && Display(f.Left, f.Right) != null)
        .OrderByDescending(f => Changed(f.Kind))
        .Select(f => new GraphDetail(f.Key, side == GraphSide.Right ? null : f.Left, side == GraphSide.Left ? null : f.Right,
            Visible(f.Kind), new(obj.Id, f.Key))).ToArray();

    private static string Leaf(string path) => path[(path.LastIndexOf('.') + 1)..];

    private static ComparisonKind Change(string? a, string? b) =>
        a == null ? ComparisonKind.Added : b == null ? ComparisonKind.Removed :
        a != b ? ComparisonKind.Modified : ComparisonKind.Unchanged;

    private void AddReferences()
    {
        var sources = new Dictionary<string, List<GraphDetail>>();
        var targets = new Dictionary<string, List<GraphDetail>>(StringComparer.OrdinalIgnoreCase);
        var connections = new Dictionary<GraphRoute, GraphWire>();
        foreach (var change in diff.ExternalReferences)
        {
            token.ThrowIfCancellationRequested();
            var a = change.Left;
            var b = change.Right;
            if (side != GraphSide.Right && a != null) Add(a, true);
            if (side != GraphSide.Left && b != null && (side == GraphSide.Right || a == null || Key(a, true) != Key(b, false))) Add(b, false);

            GraphRoute Key(AssetReferenceEdge edge, bool leftSide) =>
                new(edge.SourceObjectId is { } id ? (leftSide ? Align(id) : id) : "source:" + edge.SourceLabel,
                    null, edge.Target.ObjectPath, null);

            void Add(AssetReferenceEdge edge, bool leftSide)
            {
                var route = Key(edge, leftSide);
                bool same = a != null && b != null && Key(a, true) == Key(b, false);
                if (same && side == GraphSide.Both) edge = b!;
                if (!sources.TryGetValue(route.From, out var source)) sources.Add(route.From, source = []);
                if (!targets.TryGetValue(route.To, out var target)) targets.Add(route.To, target = []);
                var jump = new OverviewTarget(AssetSnapshotComparer.ExternalReferencesViewId, change.Id, DiffSection.ExternalReferences);
                var kind = Visible(same ? change.Kind : leftSide ? ComparisonKind.Removed : ComparisonKind.Added);
                string? Describe(AssetReferenceEdge? e) => e == null ? null : $"{e.KindLabel} · {e.Target.ObjectPath}";
                var item = new GraphDetail(edge.SourceLabel, side == GraphSide.Right ? null : Describe(a),
                    side == GraphSide.Left ? null : Describe(b), kind, jump);
                source.Add(item);
                target.Add(item);
                MergeRoute(connections, route, AssetGraphWires.WireType(edge.Kind), kind);
            }
        }
        if (connections.Count == 0) return;
        var cards = new List<GraphCard>();
        foreach (var (id, fields) in sources)
        {
            var obj = objects.GetValueOrDefault(id);
            string title = nodes.GetValueOrDefault(id)?.Title ?? obj?.Name ?? id.Replace("source:", "");
            cards.Add(new(id, title, obj == null ? Tr("diff.packageEvidence") : Leaf(obj.ClassPath), NodeStyle.Source, Aggregate(fields),
                fields[0].Target, fields));
        }
        foreach (var (path, fields) in targets)
        {
            string label = Leaf(path[(path.LastIndexOf('/') + 1)..]);
            cards.Add(new(path, label, path, NodeStyle.Asset, Aggregate(fields), fields[0].Target, fields) { Path = path });
        }
        pages.Add(new(GraphMode.Dependencies, "references", Tr("diff.externalAssets"), cards, connections.Values.ToArray(),
            Tr("diff.externalGraphHint")));
    }

    private void AddLocalReferences(AssetSnapshot? left, AssetSnapshot? right)
    {
        var oldPaths = left == null ? null : AssetSnapshotComparer.LocalPaths(left);
        var newPaths = right == null ? null : ReferenceEquals(left, right) ? oldPaths : AssetSnapshotComparer.LocalPaths(right);
        var details = new Dictionary<string, List<GraphDetail>>();
        var routes = new Dictionary<GraphRoute, GraphWire>();
        foreach (var obj in diff.Objects)
        {
            token.ThrowIfCancellationRequested();
            if (obj.Importance != DiffImportance.Business) continue;
            foreach (var field in obj.Fields)
            {
                if (field.Importance != DiffImportance.Business) continue;
                string? a = field.LeftReferenceKind != null && field.Left != null &&
                    oldPaths?.GetValueOrDefault(AssetInspector.Canonical(field.Left)) is { } old ? Align(old.Id) : null;
                string? b = field.RightReferenceKind != null && field.Right != null
                    ? newPaths?.GetValueOrDefault(AssetInspector.Canonical(field.Right))?.Id : null;
                if (a != null && side != GraphSide.Right)
                    Add(a, a == b ? field.Kind : ComparisonKind.Removed, a == b ? DisplayKind() : field.LeftReferenceKind);
                if (b != null && side != GraphSide.Left && (a != b || side == GraphSide.Right))
                    Add(b, ComparisonKind.Added, field.RightReferenceKind);

                AssetReferenceKind? DisplayKind() => side == GraphSide.Left ? field.LeftReferenceKind : field.RightReferenceKind;
                void Add(string to, ComparisonKind change, AssetReferenceKind? reference)
                {
                    if (obj.Id == to || !objects.ContainsKey(to)) return;
                    var route = new GraphRoute(obj.Id, null, to, null);
                    var kind = Visible(change);
                    var item = new GraphDetail($"{obj.Name}.{field.Key}", side == GraphSide.Right ? null : field.Left,
                        side == GraphSide.Left ? null : field.Right, kind, new(obj.Id, field.Key));
                    foreach (string id in new[] { obj.Id, to })
                    {
                        if (!details.TryGetValue(id, out var entries)) details.Add(id, entries = []);
                        entries.Add(item);
                    }
                    MergeRoute(routes, route, AssetGraphWires.WireType(reference), kind);
                }
            }
        }
        if (routes.Count == 0) return;
        var cards = details.Select(p =>
        {
            var obj = objects[p.Key];
            return new GraphCard(obj.Id, nodes.GetValueOrDefault(obj.Id)?.Title ?? obj.Name,
                Leaf(obj.ClassPath), NodeStyle.Source, Aggregate(p.Value), new(obj.Id, null), p.Value);
        }).ToArray();
        pages.Add(new(GraphMode.Dependencies, "local", Tr("diff.localObjects"), cards, routes.Values.ToArray(),
            Tr("diff.localGraphHint")));
    }

    private static void MergeRoute(Dictionary<GraphRoute, GraphWire> routes, GraphRoute route, string type, ComparisonKind kind)
    {
        if (routes.TryGetValue(route, out var previous))
        {
            if (previous.Kind != kind) kind = ComparisonKind.Modified;
            if (previous.Type != type) type = AssetGraphWires.MixedWire;
        }
        routes[route] = new(route, type, kind);
    }

    private static ComparisonKind Aggregate(IReadOnlyList<GraphDetail> fields) =>
        fields.All(f => f.Kind == fields[0].Kind) ? fields[0].Kind : ComparisonKind.Modified;

    private static readonly string[] ShadowTerms = ["Shadow", "VSM", "WorldPositionOffset", "World Position Offset", "WPO", "阴影"];
    private static bool Shadow(string? text) => text != null && ShadowTerms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));

    private void AddShadows()
    {
        var focus = new Dictionary<string, GraphCard>();
        foreach (var obj in diff.Objects)
        {
            token.ThrowIfCancellationRequested();
            if (obj.Importance != DiffImportance.Business || Display(before.GetValueOrDefault(obj.Id), after.GetValueOrDefault(obj.Id)) is not { } current) continue;
            var matches = obj.Fields.Where(f => f.Importance == DiffImportance.Business &&
                (Shadow(f.Key) || side != GraphSide.Right && Shadow(f.Left) || side != GraphSide.Left && Shadow(f.Right)))
                .Select(f => f.Key).ToHashSet();
            if (matches.Count == 0 && !Shadow(current.Name) && !Shadow(current.ClassPath)) continue;
            var fields = Details(obj).OrderByDescending(d => matches.Contains(d.Name)).ToArray();
            var first = fields.FirstOrDefault(d => matches.Contains(d.Name));
            var card = nodes.GetValueOrDefault(obj.Id) ?? new GraphCard(obj.Id, current.Name, Leaf(current.ClassPath),
                NodeStyle.Shadow, Visible(obj.Kind), new(obj.Id, null), fields);
            focus[obj.Id] = card with { Details = fields, Target = first?.Target ?? card.Target, Style = NodeStyle.Shadow,
                Note = first == null ? card.Note : ShadowLabel(first) };
        }
        var refs = pages.Where(p => p.Mode == GraphMode.Dependencies).ToArray();
        var byId = new Dictionary<string, GraphCard>();
        foreach (var card in refs.SelectMany(p => p.Cards))
        {
            byId.TryAdd(card.Id, card);
            if (Shadow(card.Title) || Shadow(card.Path)) focus.TryAdd(card.Id, card);
        }
        if (focus.Count == 0) return;
        var cards = new Dictionary<string, GraphCard>(focus);
        var related = wires.Concat(refs.SelectMany(p => p.Wires))
            .Where(w => focus.ContainsKey(w.Route.From) || focus.ContainsKey(w.Route.To)).ToArray();
        foreach (var wire in related)
            foreach (string id in new[] { wire.Route.From, wire.Route.To })
                cards.TryAdd(id, nodes.GetValueOrDefault(id) ?? byId[id]);
        pages.Add(new(GraphMode.Shadows, "shadows", Tr("diff.shadowsVsm"), cards.Values.ToArray(), related,
            Tr("diff.shadowMatches", focus.Count)));

        static string ShadowLabel(GraphDetail field)
        {
            if (field.Before is { } old && field.After is { } value && old != value)
            {
                int space = old.LastIndexOf(' ');
                if (space > 0 && value.StartsWith(old[..(space + 1)], StringComparison.Ordinal))
                    return old + " → " + value[(space + 1)..];
                return field.Name + "   " + old + " → " + value;
            }
            return field.Name.StartsWith("Pins.", StringComparison.Ordinal) ? (field.After ?? field.Before ?? field.Name)
                : field.Name + " = " + (field.After ?? field.Before);
        }
    }
}
