using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using XmindParser.Client.ViewModels;
using XmindParser.Client.Views;

namespace Heron.Plugins.XmindParser;

public sealed class XmindParserModule : IClientPluginModule
{
    private IDisposable? _page;

    public void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<XmindParserViewModel>();
    }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _page = context.RegisterPage(new ClientPluginPage(
            Id: "xmindparser",
            Title: "XMind 解析器",
            Icon: "Branch",
            Order: 50,
            CreateView: () => new XmindParserView
            {
                DataContext = context.Services.GetRequiredService<XmindParserViewModel>()
            },
            KeepMounted: true));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _page?.Dispose();
        _page = null;
        return Task.CompletedTask;
    }
}
