using Avalonia;

namespace HeronUAssetDiff;

internal sealed class GraphBox(GraphCard card, Rect bounds, GraphPort[] inputs, GraphPort[] outputs)
{
    public const double Row = 25;
    public const double FirstPort = 70;
    public GraphCard Card { get; } = card;
    public Rect Bounds { get; } = bounds;
    public GraphPort[] Inputs { get; } = inputs;
    public GraphPort[] Outputs { get; } = outputs;

    public Point Anchor(string? key, bool output)
    {
        // An object reference on a Blueprint node belongs to the node, never to an execution pin.
        if (key == null && Inputs.Length + Outputs.Length > 0)
            return new(output ? Bounds.Right : Bounds.Left, Bounds.Top + 27);
        var index = key == null ? -1 : Array.FindIndex(output ? Outputs : Inputs, p => p.Key == key);
        return new(output ? Bounds.Right : Bounds.Left, index < 0 ? Bounds.Center.Y : Bounds.Top + FirstPort + index * Row);
    }

    public static Dictionary<string, GraphBox> Arrange(GraphPage page)
    {
        // Keep the saved editor layout where present. Compact and missing layouts
        // need independent placement so nodes with identical coordinates still work.
        bool saved = page.Mode == GraphMode.Blueprint && page.Cards.All(c => c.Position.HasValue)
            && page.Cards.Select(c => c.Position).Distinct().Skip(1).Any();
        var boxes = new Dictionary<string, GraphBox>();
        var columns = saved ? null : Levels(page);
        var bottoms = new Dictionary<int, double>();
        var occupied = new Dictionary<int, List<Rect>>();
        foreach (var card in page.Cards.OrderByDescending(c => saved && c.CommentSize.HasValue)
                     .ThenBy(c => saved ? c.Position?.Y : columns![c.Id].Order))
        {
            var ports = card.Ports.Where(p => !p.Hidden).ToArray();
            var inputs = ports.Where(p => !p.Output).ToArray();
            var outputs = ports.Where(p => p.Output).ToArray();
            double width = ports.Length > 0 ? 284 : 262;
            int rows = Math.Max(inputs.Length, outputs.Length);
            double height = (rows == 0 ? 60 : 68 + rows * Row) + (string.IsNullOrEmpty(card.Note) ? 0 : 26);
            Rect bounds;
            if (saved && card.Position is { } origin && card.CommentSize is { } region)
            {
                bounds = new(origin, new Size(Math.Max(140, region.Width), Math.Max(54, region.Height)));
            }
            else if (saved && card.Position is { } pos)
            {
                bounds = new(pos.X, pos.Y, width, height);
                // Limit collision checks to horizontal buckets intersecting this node.
                int from = (int)Math.Floor((bounds.X - 22) / 320), to = (int)Math.Floor((bounds.Right + 22) / 320);
                for (int i = from; i <= to; i++)
                {
                    if (!occupied.TryGetValue(i, out var list)) occupied.Add(i, list = []);
                    for (int j = list.Count - 1; j >= 0; --j)
                    {
                        var other = list[j];
                        if (other.Bottom + 18 <= bounds.Y) break;
                        if (other.Inflate(18).Intersects(bounds)) bounds = new(pos.X, other.Bottom + 22, width, height);
                    }
                }
                for (int i = from; i <= to; ++i)
                {
                    var list = occupied[i];
                    int insert = list.Count;
                    while (insert > 0 && list[insert - 1].Bottom > bounds.Bottom) --insert;
                    list.Insert(insert, bounds);
                }
            }
            else
            {
                int column = columns![card.Id].Column;
                bounds = new(column * 428, bottoms.GetValueOrDefault(column), width, height);
                bottoms[column] = bounds.Bottom + 34;
            }
            boxes.Add(card.Id, new(card, bounds, inputs, outputs));
        }

        if (!saved)
        {
            double middle = bottoms.Values.DefaultIfEmpty(0).Max() / 2;
            foreach (var box in boxes.Values.ToArray())
            {
                double offset = middle - bottoms[columns![box.Card.Id].Column] / 2;
                boxes[box.Card.Id] = new(box.Card, box.Bounds.Translate(new Vector(0, offset)), box.Inputs, box.Outputs);
            }
        }
        return boxes;
    }

    // Place children in their parents' traversal order to avoid crossing sibling branches.
    private static Dictionary<string, (int Column, int Order)> Levels(GraphPage page)
    {
        var result = new Dictionary<string, (int Column, int Order)>();
        var outgoing = page.Wires.ToLookup(w => w.Route.From, w => w.Route.To);
        var incoming = page.Wires.Select(w => w.Route.To).ToHashSet();
        var queue = new Queue<string>();
        var isolated = new List<string>();
        foreach (var card in page.Cards)
        {
            if (incoming.Contains(card.Id)) continue;
            if (outgoing.Contains(card.Id)) queue.Enqueue(card.Id);
            else isolated.Add(card.Id);
        }
        foreach (string root in queue) result[root] = (0, result.Count);
        Traverse();
        foreach (var card in page.Cards)
        {
            if (!outgoing.Contains(card.Id) || !result.TryAdd(card.Id, (0, result.Count))) continue;
            queue.Enqueue(card.Id);
            Traverse();
        }
        void Traverse()
        {
            while (queue.TryDequeue(out var current))
                foreach (string next in outgoing[current])
                    if (result.TryAdd(next, (result[current].Column + 1, result.Count))) queue.Enqueue(next);
        }
        int across = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(isolated.Count * 0.5)));
        for (int i = 0; i < isolated.Count; ++i) result[isolated[i]] = (i % across, result.Count);
        return result;
    }
}
