using System.Text;
using System.Text.Json;
using Heron.Plugins.SessionArchive;

Console.OutputEncoding = new UTF8Encoding(false);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    if (args is ["export" or "import", ..])
    {
        var import = args[0] == "import";
        var options = args[1..];
        if (import)
        {
            if (options is not [.., "--replace"]) throw new ArgumentException();
            options = options[..^1];
        }
        string? profile = null, file = null;
        if (options.Length % 2 != 0) throw new ArgumentException();
        for (var i = 0; i < options.Length; i += 2)
        {
            if (!Path.IsPathFullyQualified(options[i + 1])) throw new ArgumentException();
            switch (options[i])
            {
                case "--home" when profile == null: profile = Path.GetFullPath(options[i + 1]); break;
                case "--file" when file == null: file = Path.GetFullPath(options[i + 1]); break;
                default: throw new ArgumentException();
            }
        }
        if (file == null) throw new ArgumentException();
        var library = new ArchiveLibrary(profile);
        var transfer = import ? library.ImportBundle(file, stop.Token) : library.ExportBundle(file, stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(transfer, ArchiveCollector.Format));
        return 0;
    }
    if (args is ["audit", "--home", var auditHome, "--metric", "archive" or "memory", "--days", var count]
        && Path.IsPathFullyQualified(auditHome) && int.TryParse(count, out var days) && days is >= 1 and <= 90)
    {
        var snapshot = new ArchiveLibrary(auditHome).Audit(args[4] == "archive" ? AuditMetric.Archive : AuditMetric.Memory,
            days, DateTimeOffset.Now, TimeZoneInfo.Local, stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(snapshot, ArchiveCollector.Format));
        return 0;
    }
    string? home = null, output = null;
    var trigger = "manual";
    if (args.Length % 2 != 1 || args[0] != "run") throw new ArgumentException();
    for (var i = 1; i < args.Length; i += 2)
    {
        var value = args[i + 1];
        switch (args[i])
        {
            case "--home" when Path.IsPathFullyQualified(value): home = Path.GetFullPath(value); break;
            case "--output" when Path.IsPathFullyQualified(value): output = Path.GetFullPath(value); break;
            case "--trigger" when value is "manual" or "pregel": trigger = value; break;
            default: throw new ArgumentException();
        }
    }
    var result = new ArchiveCollector(home, output).Run(trigger, stop.Token);
    Console.WriteLine(JsonSerializer.Serialize(result, ArchiveCollector.Format));
    return result.Status is "completed" or "partial" && result.Failed == 0 ? 0 : 1;
}
catch (ArgumentException)
{
    Console.Error.WriteLine("run [--output <absolute directory>] [--trigger manual|pregel] [--home <isolated user profile>]");
    Console.Error.WriteLine("audit --home <absolute user profile> --metric archive|memory --days <1-90>");
    Console.Error.WriteLine("export --file <absolute file> [--home <isolated user profile>]");
    Console.Error.WriteLine("import --file <absolute file> [--home <isolated user profile>] --replace");
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.GetType().Name);
    return 1;
}
