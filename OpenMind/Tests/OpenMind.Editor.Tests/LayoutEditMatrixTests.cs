using Avalonia;
using OpenMind.MindView;
using Xunit;

namespace OpenMind.Editor.Tests;

[Collection("Avalonia")]
public sealed class LayoutEditMatrixTests
{
    // Fixed seeds make an unusual tree and operation reproducible without using anyone's documents.
    public static IEnumerable<object[]> Cases() => from arrangement in Enum.GetValues<MapArrangement>()
        from seed in new[] { 17, 89, 271 }
        select new object[] { arrangement, seed };

    [Theory]
    [MemberData(nameof(Cases))]
    public Task EveryParentHasTheSameAxisAndClearanceAfterEditsAndReload(MapArrangement arrangement, int seed) =>
        EditorTestApplication.Session.Dispatch(() => Verify(arrangement, seed), CancellationToken.None);

    private static bool Verify(MapArrangement arrangement, int seed)
    {
        var random = new Random(seed);
        var id = 0;
        MindMapNode Topic() => new($"主题-{++id}");
        var root = Topic();
        root.Layout = root.Layout with { Arrangement = arrangement };
        for (var i = 0; i < 7; i++)
        {
            var branch = Topic();
            root.Children.Add(branch);
            for (var j = 0; j < random.Next(2, 6); j++)
            {
                var child = Topic();
                branch.Children.Add(child);
                for (var k = 0; k < random.Next(0, 4); k++) child.Children.Add(Topic());
            }
        }
        var original = Check(root);
        for (var cycle = 0; cycle < 8; cycle++)
        {
            var first = root.Children[random.Next(root.Children.Count)];
            var second = root.Children.First(n => n != first);
            var added = Topic();
            added.Children.Add(Topic());
            first.Children.Add(added);
            first.Note = "变化的多行备注\n" + new string('字', random.Next(70, 260));
            Check(root);
            first.Layout = first.Layout with { Collapsed = true };
            Check(root);
            first.Layout = first.Layout with { Collapsed = false };
            first.Children.Remove(added);
            second.Children.Insert(0, added);
            Check(root);
            second.Children.Move(0, second.Children.Count - 1);
            var edited = Check(root);
            using (var stream = new MemoryStream(MindMapDocumentCodec.ToPackage(root)))
                Assert.Equal(edited, Check(MindMapDocumentCodec.FromPackage(stream)));
            second.Children.Remove(added);
            first.Note = "";
            Assert.Equal(original, Check(root));
        }

        return true;

        (string Title, Rect Bounds, BranchDirection Direction)[] Check(MindMapNode tree)
        {
            var plan = MindMapTreeLayout.Plan(tree, node =>
            {
                var number = int.Parse(node.Title.AsSpan(3));
                return new Size(80 + number % 9 * 12 + node.Note.Length / 3, 24 + number % 7 * 7 + node.Note.Length / 4);
            });
            var nodes = plan.Keys.ToArray();
            for (var i = 0; i < nodes.Length; i++)
            {
                var parent = nodes[i];
                var bounds = plan[parent].Bounds;
                Assert.True(double.IsFinite(bounds.X) && double.IsFinite(bounds.Y));
                for (var j = i + 1; j < nodes.Length; j++)
                    Assert.False(bounds.Intersects(plan[nodes[j]].Bounds), $"{arrangement}/{seed}: {parent.Title} overlaps {nodes[j].Title}");
                foreach (var group in parent.VisibleChildren.Where(plan.ContainsKey).GroupBy(child => plan[child].Direction))
                {
                    var flow = group.Key;
                    double Cross(Point p) => flow.IsVertical() ? p.X : p.Y;
                    var ports = group.Select(child => Cross(flow.Opposite().Anchor(plan[child].Bounds))).ToArray();
                    for (var k = 1; k < ports.Length; k++) Assert.True(ports[k] > ports[k - 1]);
                    Assert.Equal(Cross(flow.Anchor(bounds)), (ports[(ports.Length - 1) / 2] + ports[ports.Length / 2]) / 2, 6);
                }
            }
            return plan.Select(pair => (pair.Key.Title, pair.Value.Bounds, pair.Value.Direction)).OrderBy(pair => pair.Title).ToArray();
        }
    }
}
