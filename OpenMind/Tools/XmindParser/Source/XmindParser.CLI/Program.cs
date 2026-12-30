using System.CommandLine;
using OpenMind.Formats.XMind;

namespace XmindParser.CLI;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var fileArgument = new Argument<FileInfo>(
            name: "input",
            description: "Path to the XMind file to parse");

        var outputOption = new Option<DirectoryInfo>(
            aliases: ["-o", "--output"],
            description: "Output directory (default: current directory)")
        {
            IsRequired = false
        };

        var rootCommand = new RootCommand("Parse XMind files and extract clean JSON content");
        rootCommand.AddArgument(fileArgument);
        rootCommand.AddOption(outputOption);

        rootCommand.SetHandler(async (FileInfo input, DirectoryInfo? output) =>
        {
            if (!input.Exists)
            {
                await Console.Error.WriteLineAsync($"Error: File not found: {input.FullName}");
                Environment.ExitCode = 1;
                return;
            }

            try
            {
                var (result, outputFilePath) = await XmindDocumentParser.ParseToDirectoryAsync(input.FullName, output?.FullName);
                Console.WriteLine(result.CleanJson);
                Console.WriteLine($"Successfully saved to {outputFilePath}");
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, fileArgument, outputOption);

        return await rootCommand.InvokeAsync(args);
    }
}
