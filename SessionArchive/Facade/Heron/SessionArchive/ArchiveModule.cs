using System.Text.Json;
using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.Plugins.SessionArchive;

public sealed class ArchiveModule : IClientPluginModule
{
    private IDisposable? _registration;
    public void ConfigureServices(IServiceCollection services) { }
    public Task StartAsync(IClientPluginContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        context.RegisterTool(new ClientAgentTool("memory_search",
            "Search saved session memories and flashcards in the current workspace. 搜索当前工作区的历史会话、记忆和闪卡。",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    query = new { type = "string", minLength = 1, maxLength = 256 },
                    limit = new { type = "integer", minimum = 1, maximum = 8 }
                },
                required = new[] { "query" },
                additionalProperties = false
            }),
            (workspace, args, ct) => Task.Run(() =>
            {
                var library = new ArchiveLibrary(Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE"));
                return JsonSerializer.SerializeToElement(library.Recall(workspace, args.GetProperty("query").GetString()!,
                    args.TryGetProperty("limit", out var limit) ? limit.GetInt32() : 5, ct));
            }, ct), ReadOnly: true));
        context.Export<IClientConversationAttachmentPicker>(new ArchivePicker(new ArchiveLibrary(Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE"))));
        _registration = context.RegisterPage(new ClientPluginPage("session-archive", "会话归档", "Archive", 65,
            () => new ArchivePage(new ArchiveLibrary(Environment.GetEnvironmentVariable("HERON_SESSION_ARCHIVE_PROFILE")))));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken token)
    {
        _registration?.Dispose();
        _registration = null;
        return Task.CompletedTask;
    }
}
