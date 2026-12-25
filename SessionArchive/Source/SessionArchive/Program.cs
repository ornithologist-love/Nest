using System.Text;
using System.Text.Json;
using Heron.Plugins.SessionArchive;

Console.OutputEncoding = new UTF8Encoding(false);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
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
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.GetType().Name);
    return 1;
}
