using System.Collections.Concurrent;
using System.Diagnostics;

namespace HeronUAssetDiff.Core;

public sealed record CatalogLayer(string Path, string Name, string Parent, int Actors);
public sealed record CatalogMap(string Name, string Package, string ActorsDir, int Files, int Actors, int Unlayered, int Undetermined, CatalogLayer[] DataLayers);
public sealed record CatalogClass(string Class, int Actors);
public sealed record CatalogSummary(int Files, int Actors, int FailedFiles, double Seconds);
public sealed record Catalog(int SchemaVersion, string GeneratedAt, string ToolVersion, string WatchRoot, CatalogSummary Summary,
    CatalogMap[] Maps, CatalogClass[] ActorClasses);

/// <summary>
/// Whitelist catalog: every External Actor under Content/__ExternalActors__ is read once. Maps are the
/// two-level folders of __ExternalActors__/Maps/OpenWorld/&lt;Dir&gt;/&lt;Map&gt;; each map lists the DataLayers its
/// actors reference plus the layers its hierarchy declares. Actor classes form one table over all actors.
/// Paths are exactly what actors store, so the commit check can match them verbatim.
/// </summary>
public static class CatalogRunner
{
    private const string MapsRoot = "Maps/OpenWorld";
    private static readonly string[] Platforms = ["", "__HD__/", "__Mobile__/"];

    public static string[] ListMaps(string projectRoot)
    {
        var content = InspectRunner.Content(projectRoot);
        return FindMaps(content, Path.Combine(content, "__ExternalActors__")).Select(map => $"/Game/{MapsRoot}/{map}").ToArray();
    }

    private static string[] FindMaps(string content, string actorsRoot)
    {
        // Only shared folders with a corresponding .umap identify maps.
        var openWorld = Path.Combine(actorsRoot, MapsRoot.Replace('/', Path.DirectorySeparatorChar));
        return Directory.EnumerateDirectories(openWorld).SelectMany(Directory.EnumerateDirectories)
            .Select(d => Path.GetRelativePath(openWorld, d).Replace('\\', '/'))
            .Where(map => File.Exists(Path.Combine(content, (MapsRoot + "/" + map + ".umap").Replace('/', Path.DirectorySeparatorChar))))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static Catalog Run(string projectRoot, int workers, Action<string> log, Action<int, int> progress, CancellationToken token,
        string? mapPackage = null)
    {
        if (workers is < 1 or > 16) throw new ArgumentException("worker 数必须为 1 到 16。");
        var watch = Stopwatch.StartNew();
        var content = InspectRunner.Content(projectRoot);
        var actorsRoot = Path.Combine(content, "__ExternalActors__");
        if (!Directory.Exists(actorsRoot)) throw new IOException("找不到 External Actor 目录: " + actorsRoot);

        var maps = FindMaps(content, actorsRoot);
        if (mapPackage != null)
        {
            var selected = maps.SingleOrDefault(map => $"/Game/{MapsRoot}/{map}".Equals(mapPackage, StringComparison.OrdinalIgnoreCase));
            if (selected == null) throw new ArgumentException($"工作区找不到地图：{mapPackage}");
            maps = [selected];
        }
        log($"监控范围内共 {maps.Length} 张地图。");

        string[] roots = mapPackage == null ? [actorsRoot] : Platforms
            .Select(platform => Path.Combine(actorsRoot, (platform + MapsRoot + "/" + maps[0]).Replace('/', Path.DirectorySeparatorChar)))
            .Where(Directory.Exists).ToArray();
        var files = roots.SelectMany(root => Directory.EnumerateFiles(root, "*.uasset", SearchOption.AllDirectories)).ToArray();
        log($"开始读取 {files.Length:N0} 个 External Actor 文件，{workers} 个线程。");

        var classes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var stats = maps.ToDictionary(m => m, _ => new MapStats(), StringComparer.OrdinalIgnoreCase);
        int done = 0, actors = 0, failed = 0;
        var last = Stopwatch.StartNew();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token }, file =>
        {
            var map = mapPackage != null ? maps[0] : MapOf(Path.GetRelativePath(content, file).Replace('\\', '/'), maps);
            try
            {
                var read = AssetInspector.ReadActors(file, content, []);
                Interlocked.Add(ref actors, read.Actors.Length);
                foreach (var row in read.Actors) classes.AddOrUpdate(row.Class, 1, (_, n) => n + 1);
                if (map != null)
                {
                    var s = stats[map];
                    var unlayered = read.Issues.Count(i => i.Status == "no_layer_fields");
                    var undetermined = read.Issues.Count(i => i.Status != "no_layer_fields");
                    lock (s)
                    {
                        s.Files++; s.Actors += read.Actors.Length; s.Unlayered += unlayered; s.Undetermined += undetermined;
                        foreach (var layer in read.Actors.SelectMany(a => a.Layers)) s.Layers[layer] = s.Layers.GetValueOrDefault(layer) + 1;
                    }
                }
            }
            catch (Exception)
            {
                Interlocked.Increment(ref failed);
                if (map != null) { var s = stats[map]; lock (s) { s.Files++; s.Undetermined++; } }
            }
            var n = Interlocked.Increment(ref done);
            if (n == files.Length || last.ElapsedMilliseconds > 2000) { lock (last) { if (last.ElapsedMilliseconds > 2000 || n == files.Length) { last.Restart(); progress(n, files.Length); } } }
        });

        var catalogMaps = maps.Select(map => BuildMap(content, map, stats[map], log)).ToArray();
        var summary = new CatalogSummary(files.Length, actors, failed, Math.Round(watch.Elapsed.TotalSeconds, 1));
        return new(1, DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), ToolInfo.Version, "__ExternalActors__/", summary, catalogMaps,
            classes.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => new CatalogClass(p.Key, p.Value)).ToArray());
    }

    // __ExternalActors__/[__HD__/|__Mobile__/]Maps/OpenWorld/<Dir>/<Map>/... belongs to map <Dir>/<Map>.
    private static string? MapOf(string relative, string[] maps)
    {
        var rest = relative["__ExternalActors__/".Length..];
        foreach (var p in Platforms.Where(p => p.Length > 0)) if (rest.StartsWith(p, StringComparison.OrdinalIgnoreCase)) { rest = rest[p.Length..]; break; }
        if (!rest.StartsWith(MapsRoot + "/", StringComparison.OrdinalIgnoreCase)) return null;
        var parts = rest[(MapsRoot.Length + 1)..].Split('/');
        if (parts.Length < 3) return null;
        var key = parts[0] + "/" + parts[1];
        return maps.FirstOrDefault(m => m.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private static CatalogMap BuildMap(string content, string map, MapStats stats, Action<string> log)
    {
        var package = $"/Game/{MapsRoot}/{map}";
        // Hierarchy: external layer instances of this map plus legacy instances embedded in the .umap.
        var sources = Platforms.Select(p => Path.Combine(content, "__ExternalObjects__", (p + MapsRoot + "/" + map).Replace('/', Path.DirectorySeparatorChar)))
            .Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "*.uasset", SearchOption.AllDirectories)).ToList();
        var umap = Path.Combine(content, (MapsRoot + "/" + map + ".umap").Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(umap)) sources.Add(umap);
        var nodes = new Dictionary<string, LayerNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in sources)
        {
            try { foreach (var node in AssetInspector.ReadLayerNodes(file)) nodes.TryAdd(node.Path, node); }
            catch (Exception ex) { log($"读取层级失败（{map}）: {Path.GetFileName(file)}: {ex.GetBaseException().Message}"); }
        }
        // An actor references the asset when the instance has one, otherwise the instance itself.
        string Key(LayerNode node) => node.Asset.Length > 0 ? node.Asset : node.Path;
        var byKey = new Dictionary<string, LayerNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes.Values) byKey.TryAdd(Key(node), node);
        var keys = byKey.Keys.Concat(stats.Layers.Keys).Distinct(StringComparer.OrdinalIgnoreCase);
        var layers = keys.Select(key =>
        {
            byKey.TryGetValue(key, out var node);
            var parent = node != null && nodes.TryGetValue(node.Parent, out var p) ? Key(p) : "";
            var name = node?.DisplayName is { Length: > 0 } d ? d : AssetInspector.AssetName(key.Contains(".PersistentLevel.") ? key[(key.LastIndexOf('.') + 1)..] : key);
            return new CatalogLayer(key, name, parent, stats.Layers.GetValueOrDefault(key));
        }).OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        log($"{map}: {stats.Files:N0} 个文件，{stats.Actors:N0} 个 Actor，{layers.Length} 个 DataLayer（层级配置 {nodes.Count}）。");
        return new(map.Split('/')[1], package, $"{MapsRoot}/{map}/", stats.Files, stats.Actors, stats.Unlayered, stats.Undetermined, layers);
    }

    private sealed class MapStats
    {
        public int Files, Actors, Unlayered, Undetermined;
        public readonly Dictionary<string, int> Layers = new(StringComparer.OrdinalIgnoreCase);
    }
}
