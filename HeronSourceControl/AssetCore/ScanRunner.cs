using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace HeronUAssetDiff.Core;

public static class ScanRunner
{
    private static bool IncludesClass(ActorRow actor, string classPath, string scope, string layer)
    {
        if (classPath.Length == 0 || !actor.Class.Equals(classPath, StringComparison.Ordinal)) return false;
        var platform = actor.File.StartsWith("__ExternalActors__/__HD__/", StringComparison.OrdinalIgnoreCase) ? "hd"
            : actor.File.StartsWith("__ExternalActors__/__Mobile__/", StringComparison.OrdinalIgnoreCase) ? "mobile" : "shared";
        return (scope == "all" || scope == platform) && (layer.Length == 0 || actor.Layers.Contains(AssetInspector.Canonical(layer), StringComparer.OrdinalIgnoreCase));
    }

    public static void Worker(string requestFile)
    {
        var request = Formats.Read(requestFile, Formats.Indented.WorkerRequest);
        var allow = request.Layers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var matches = new StreamWriter(Path.Combine(request.Directory, "matches.jsonl"), false, new UTF8Encoding(false));
        using var issues = new StreamWriter(Path.Combine(request.Directory, "issues.jsonl"), false, new UTF8Encoding(false));
        var processed = 0; var actors = 0; var matched = 0; var unknown = 0; var failed = 0;
        var watch = Stopwatch.StartNew(); var last = -1d;
        foreach (var file in request.Files)
        {
            try
            {
                var read = AssetInspector.ReadActors(file, request.Content, allow);
                actors += read.Actors.Length; unknown += read.Issues.Count(i => i.Actor.Length > 0);
                if (read.Actors.Length == 0) failed++;
                foreach (var row in read.Actors.Where(a => a.MatchedLayers.Length > 0 || IncludesClass(a, request.IncludeClass, request.IncludeClassScope, request.IncludeClassLayer)))
                { matches.WriteLine(JsonSerializer.Serialize(row, Formats.Compact.ActorRow)); matched++; }
                foreach (var issue in read.Issues) issues.WriteLine(JsonSerializer.Serialize(issue, Formats.Compact.ScanIssue));
            }
            catch (Exception ex)
            {
                failed++;
                issues.WriteLine(JsonSerializer.Serialize(new ScanIssue(Path.GetRelativePath(request.Content, file).Replace('\\', '/'), "", "parse_failed", ex.GetBaseException().Message), Formats.Compact.ScanIssue));
            }
            processed++;
            if (watch.Elapsed.TotalSeconds - last >= 1 || processed == request.Files.Length)
            {
                Console.WriteLine(JsonSerializer.Serialize(new WorkerProgress(processed, request.Files.Length, matched), Formats.Compact.WorkerProgress));
                last = watch.Elapsed.TotalSeconds;
            }
        }
        Formats.Write(Path.Combine(request.Directory, "stats.json"), new WorkerStats(processed, actors, matched, unknown, failed), Formats.Indented.WorkerStats);
    }

    public static async Task<ScanResult> Run(ScanRequest request, string executable, Action<string> log,
        Action<int, int, int> progress, CancellationToken token)
    {
        if (request.Workers is < 1 or > 8) throw new ArgumentException("worker 数必须为 1 到 8。");
        if (request.IncludeClassScope is not ("all" or "hd" or "mobile" or "shared"))
            throw new ArgumentException("追加类型的目录范围必须为 all、hd、mobile 或 shared。");
        if (request.IncludeClass.Length == 0 && (request.IncludeClassScope != "all" || request.IncludeClassLayer.Length > 0))
            throw new ArgumentException("追加类型的目录或层条件需要同时指定 --include-class。");
        if (request.IncludeClass.Length > 0 && (!request.IncludeClass.StartsWith("/Script/", StringComparison.Ordinal) || !request.IncludeClass.Contains('.')))
            throw new ArgumentException("追加类型必须是完整类路径，例如 /Script/Landscape.LandscapeStreamingProxy。");
        if (request.IncludeClassLayer.Length > 0 && (!request.IncludeClassLayer.StartsWith("/Game/", StringComparison.Ordinal) || !request.IncludeClassLayer.Contains('.')))
            throw new ArgumentException("追加类型的层条件必须是完整 /Game/ 对象路径。");
        var watch = Stopwatch.StartNew();
        var scope = ScopeResolver.Resolve(request);
        var output = Path.GetFullPath(request.Output);
        if (output.Equals(scope.Content, StringComparison.OrdinalIgnoreCase) || output.StartsWith(scope.Content + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("输出目录不能放在项目 Content 内。");
        // Each run owns its directory; never mix a previous success with a failed or cancelled run.
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any()) throw new IOException("输出目录非空，请选择新的空目录: " + output);
        log("项目: " + scope.Project);
        foreach (var root in scope.ActorRoots) log((Directory.Exists(root) ? "扫描目录: " : "目录不存在，跳过: ") + root);
        if (request.IncludeClass.Length > 0) log($"额外包含类型: {request.IncludeClass}；目录范围: {request.IncludeClassScope}；直接归属层: {request.IncludeClassLayer}（与 DataLayer 命中取并集）。");
        var layers = AssetInspector.SelectLayers(scope, request.IncludeChildren, log, token);
        Directory.CreateDirectory(output);
        var work = Path.Combine(output, ".work");
        Directory.CreateDirectory(work);
        Formats.Write(Path.Combine(output, "request.json"), request, Formats.Indented.ScanRequest);
        try
        {
            Formats.Write(Path.Combine(output, "layers.json"), layers, Formats.Indented.LayerSelection);
            log($"目标树包含 {layers.Assets.Length:N0} 个 DataLayer 路径。枚举 Actor 文件…");
            var files = ScopeResolver.AssetFiles(scope.ActorRoots);
            if (files.Length == 0) throw new IOException("扫描范围内没有 .uasset 文件。");
            token.ThrowIfCancellationRequested();
            var workers = Math.Min(request.Workers, files.Length);
            log($"开始读取 {files.Length:N0} 个文件，使用 {workers} 个独立解析进程。");
            var counts = new int[workers]; var hits = new int[workers]; var sync = new object();
            var tasks = new List<Task>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            for (var i = 0; i < workers; i++)
            {
                var part = i;
                var directory = Path.Combine(work, part.ToString());
                Directory.CreateDirectory(directory);
                var batch = files.Where((_, index) => index % workers == part).ToArray();
                var spec = Path.Combine(directory, "request.json");
                Formats.Write(spec, new WorkerRequest(batch, scope.Content, layers.Assets, directory, request.IncludeClass, request.IncludeClassScope, request.IncludeClassLayer), Formats.Indented.WorkerRequest);
                tasks.Add(RunProcess());
                async Task RunProcess()
                {
                    try
                    {
                        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
                            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                              StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 } };
                        process.StartInfo.ArgumentList.Add("--worker"); process.StartInfo.ArgumentList.Add(spec);
                        if (!process.Start()) throw new IOException("无法启动解析进程。");
                        using var registration = stop.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
                        var stderr = process.StandardError.ReadToEndAsync();
                        while (await process.StandardOutput.ReadLineAsync() is { } line)
                        {
                            var status = JsonSerializer.Deserialize(line, Formats.Compact.WorkerProgress) ?? throw new IOException("无效的进度信息。");
                            lock (sync)
                            {
                                counts[part] = status.Files; hits[part] = status.Matched;
                                progress(counts.Sum(), files.Length, hits.Sum());
                            }
                        }
                        await process.WaitForExitAsync(CancellationToken.None);
                        stop.Token.ThrowIfCancellationRequested();
                        var error = await stderr;
                        if (process.ExitCode != 0) throw new IOException($"解析进程退出码 {process.ExitCode}: {error}");
                    }
                    catch { stop.Cancel(); throw; }
                }
            }
            await Task.WhenAll(tasks);
            token.ThrowIfCancellationRequested();
            var stats = Enumerable.Range(0, workers).Select(i => Formats.Read(Path.Combine(work, i.ToString(), "stats.json"), Formats.Indented.WorkerStats)).ToArray();
            var preview = new List<ActorRow>();
            var matchedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matchedCount = 0;
            var matchedLayerCount = 0; var includedClassCount = 0;
            using (var matches = new StreamWriter(Path.Combine(output, "actors.jsonl"), false, new UTF8Encoding(false)))
            using (var csv = new StreamWriter(Path.Combine(output, "actors.csv"), false, new UTF8Encoding(true)))
            using (var issues = new StreamWriter(Path.Combine(output, "issues.jsonl"), false, new UTF8Encoding(false)))
            {
                csv.WriteLine("file,export_index,actor_name,label,class,matched_datalayers,all_saved_datalayers");
                for (var i = 0; i < workers; i++)
                {
                    foreach (var line in File.ReadLines(Path.Combine(work, i.ToString(), "matches.jsonl")))
                    {
                        token.ThrowIfCancellationRequested();
                        var row = JsonSerializer.Deserialize(line, Formats.Compact.ActorRow) ?? throw new IOException("无效 Actor 记录。");
                        matches.WriteLine(line);
                        csv.WriteLine(string.Join(',', new[] { row.File, row.ExportIndex.ToString(), row.Name, row.Label, row.Class,
                            string.Join(" | ", row.MatchedLayers), string.Join(" | ", row.Layers) }.Select(Csv)));
                        matchedCount++; matchedFiles.Add(row.File);
                        if (row.MatchedLayers.Length > 0) matchedLayerCount++;
                        if (IncludesClass(row, request.IncludeClass, request.IncludeClassScope, request.IncludeClassLayer)) includedClassCount++;
                        if (preview.Count < 2000) preview.Add(row);
                    }
                    foreach (var line in File.ReadLines(Path.Combine(work, i.ToString(), "issues.jsonl"))) issues.WriteLine(line);
                }
            }
            if (stats.Sum(s => s.Matched) != matchedCount || stats.Sum(s => s.Files) != files.Length)
                throw new IOException("解析进程统计与最终输出不一致。");
            var summary = new ScanSummary(ToolInfo.Version, System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                scope.Project, scope.Map, layers.Root, request.IncludeChildren, layers.Assets.Length, files.Length, stats.Sum(s => s.Actors),
                matchedCount, matchedFiles.Count, stats.Sum(s => s.Unknown), stats.Sum(s => s.FailedFiles), watch.Elapsed.TotalSeconds,
                stats.All(s => s.Unknown == 0 && s.FailedFiles == 0), output, matchedLayerCount, includedClassCount);
            Formats.Write(Path.Combine(output, "summary.json"), summary, Formats.Indented.ScanSummary);
            // Work holds only this run's generated manifests and part outputs, never assets.
            var resolvedWork = Path.GetFullPath(work);
            if (resolvedWork != Path.Combine(Path.GetFullPath(output), ".work")) throw new IOException("工作目录超出本次输出范围。");
            Directory.Delete(resolvedWork, true);
            log($"扫描完成。已确认命中 {summary.MatchedActors:N0} 个 Actor / {summary.MatchedFiles:N0} 个文件；归属未确定 {summary.UnknownActors:N0}，失败或未识别文件 {summary.FailedFiles:N0}。耗时 {summary.Seconds:F2} 秒。");
            if (request.IncludeClass.Length > 0) log($"DataLayer 命中 {matchedLayerCount:N0}；追加类型命中 {includedClassCount:N0}；并集已按 Actor 去重。");
            log("完整清单: " + Path.Combine(output, "actors.csv"));
            return new(summary, preview.ToArray());
        }
        catch (Exception ex)
        {
            Formats.Write(Path.Combine(output, "incomplete.json"), new IncompleteScanReport(token.IsCancellationRequested ? "cancelled" : "failed", ex.Message), Formats.Indented.IncompleteScanReport);
            throw;
        }
    }

    private static string Csv(string value)
    {
        // Prevent spreadsheet formulas when opening labels or paths in Excel.
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
