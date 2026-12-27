using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Threading;
using Heron.ClientFramework.Infrastructure;

namespace HeronUAssetDiff;

/// <summary>Windows 桌面启动转发。每个产品独占自己的实例、参数管道和会话目录。</summary>
public static class DesktopInstance
{
    private static readonly ConcurrentQueue<string[]> Forwarded = new();
    private static Action? notifyReceiver;

    public static int Run(string name, string title, string[] request, Func<string, int> start)
    {
        var executable = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, name + ".exe");
        var dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name);
#if DEBUG
        const bool isolateDebug = true;
#else
        const bool isolateDebug = false;
#endif
        var options = SingleInstanceOptions.Create(name, executable, dataRoot, isolateDebug,
            pidFileName: "instance.pid", mainWindowTitle: title);
        SingleInstanceGuard? guard = null;
        LaunchArgumentChannel channel;
        try
        {
            if (!SingleInstanceGuard.TryAcquire(options, out guard))
            {
                if (request.Length == 0) return 0;
                try
                {
                    LaunchArgumentChannel.Forward(options, request);
                    return 0;
                }
                catch (TimeoutException) when (SingleInstanceGuard.TryAcquire(options, out guard))
                {
                    // The previous owner exited before accepting this launch.
                }
            }
            guard!.SetActivationCallback(() => QueueRequest([]));
            channel = LaunchArgumentChannel.Start(options, QueueRequest);
        }
        catch (Exception error) when (error is TimeoutException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException)
        {
            guard?.Dispose();
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        using (guard)
        using (channel)
        {
            return start(Path.GetDirectoryName(options.PidFilePath!)!);
        }
    }

    public static void AttachReceiver(Window owner, Action<string[]> receive)
    {
        void Drain()
        {
            if (Volatile.Read(ref notifyReceiver) == null) return;
            while (Forwarded.TryDequeue(out var request))
            {
                SingleInstanceGuard.BringWindowToFront(owner);
                if (request.Length > 0) receive(request);
            }
        }

        Volatile.Write(ref notifyReceiver, () => Dispatcher.UIThread.Post(Drain));
        Drain();
    }

    public static void DetachReceiver() => Volatile.Write(ref notifyReceiver, null);

    private static void QueueRequest(string[] request)
    {
        Forwarded.Enqueue(request);
        Volatile.Read(ref notifyReceiver)?.Invoke();
    }
}
