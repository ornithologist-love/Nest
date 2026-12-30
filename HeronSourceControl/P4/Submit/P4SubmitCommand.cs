using System.Diagnostics;
using System.Globalization;

namespace HeronUAssetDiff;

public enum P4SubmitTarget { Dialog, Pending, Requested }

/// <summary>只打开 P4V 窗口。由 P4V 加载 Submit HTML Actions、选文件和确认提交。</summary>
public sealed class P4SubmitCommand
{
    static readonly SemaphoreSlim Launching = new(1, 1);
    readonly P4WorkspaceRecord workspace;
    readonly P4WorkspaceConnection connection;
    readonly int number;
    readonly string log;

    P4SubmitCommand(P4WorkspaceRecord workspace, int number, string directory)
    {
        this.workspace = workspace;
        this.number = number;
        connection = P4PendingService.ToConnection(workspace);
        log = Path.Combine(directory, "p4v-launch.log");
    }

    public static ProcessStartInfo Build(P4WorkspaceRecord workspace, int changeNumber)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(changeNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace.Name);
        var start = P4ChangelistSource.P4VCommand(workspace.Root, P4PendingService.ToConnection(workspace), component: true);
        start.ArgumentList.Add("submit");
        if (changeNumber > 0)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(changeNumber.ToString(CultureInfo.InvariantCulture));
        }
        return start;
    }

    public static async Task<P4SubmitTarget> OpenAsync(P4WorkspaceRecord workspace, int changeNumber,
        string directory, CancellationToken token = default)
    {
        var command = new P4SubmitCommand(workspace, changeNumber, directory);
        if (!await Launching.WaitAsync(0, token)) throw new InvalidOperationException(Tr("submit.p4vOpening"));
        try
        {
            return await Task.Run(() => command.LaunchAsync(token), token);
        }
        catch (Exception error)
        {
            command.Trace($"failed {error.GetType().Name} 0x{error.HResult:X8}");
            throw;
        }
        finally { Launching.Release(); }
    }

    async Task<P4SubmitTarget> LaunchAsync(CancellationToken token)
    {
        var submit = Build(workspace, number);
        if (!OperatingSystem.IsWindows())
        {
            using var launcher = Start(submit, "submit", token);
            return P4SubmitTarget.Requested;
        }

        // P4V #143039 (fixed in 2026.4): a Submit HTML action could crash
        // without an active window in the P4VC process. A Pending tab in a
        // different P4V process doesn't count. Reuse the standalone window.
        var windows = P4VWindows.Find(connection, number);
        if (windows.Submit != 0) Trace("reuse submit dialog");
        else if (windows.Pending != 0) Trace("reuse pending");
        if (windows.Submit == 0 && windows.Pending == 0)
        {
            var pending = P4ChangelistSource.P4VCommand(workspace.Root, connection, component: true);
            pending.ArgumentList.Add("pendingchanges");
            windows = await WaitForWindowAsync(pending, P4SubmitTarget.Pending, token);
        }
        if (windows.Submit == 0 && windows.Pending != 0)
        {
            // Restore a minimized Pending before P4VC creates its web view.
            // ShowWindowAsync can return before the window is ready.
            P4VWindows.Activate(windows.Pending);
            for (var i = 0; i < 20 && !P4VWindows.HasActiveWindow(windows.Pending); i++)
                await Task.Delay(50, token);
            windows = P4VWindows.Find(connection, number);
            if (windows.Submit == 0 && P4VWindows.HasActiveWindow(windows.Pending))
                windows = await WaitForWindowAsync(submit, P4SubmitTarget.Dialog, token);
            else if (windows.Submit == 0)
                Trace("pending not ready");
        }
        if (windows.Submit != 0)
        {
            P4VWindows.Activate(windows.Submit);
            Trace("submit dialog visible");
            return P4SubmitTarget.Dialog;
        }

        // Never resend the submit request. Keep the manual P4V workflow available.
        if (windows.Pending != 0) P4VWindows.Activate(windows.Pending);
        else
        {
            var main = P4ChangelistSource.P4VCommand(workspace.Root, connection, component: true);
            main.ArgumentList.Add("workspacewindow");
            main.ArgumentList.Add("-t");
            main.ArgumentList.Add("pending");
            using var launcher = Start(main, "workspacewindow", token);
            await launcher.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(8), token);
            if (launcher.ExitCode != 0) throw new IOException(Tr("submit.p4vPendingFailed", launcher.ExitCode));
        }
        Trace("manual pending");
        return P4SubmitTarget.Pending;
    }

    async Task<P4VWindows> WaitForWindowAsync(ProcessStartInfo info, P4SubmitTarget target, CancellationToken token)
    {
        var action = target == P4SubmitTarget.Dialog ? "submit" : "pendingchanges";
        using var launcher = Start(info, action, token);
        var timer = Stopwatch.StartNew();
        bool exited = false;
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(150, token);
            var windows = P4VWindows.Find(connection, number);
            if (!exited && launcher.HasExited)
            {
                exited = true;
                Trace($"{action} exit 0x{launcher.ExitCode:X8}");
                if (launcher.ExitCode != 0) return windows;
            }
            if (windows.Submit != 0)
            {
                // A native window can briefly appear before the HTML action
                // starts. A launcher exit code alone cannot confirm success.
                await Task.Delay(750, token);
                windows = P4VWindows.Find(connection, number);
                if (windows.Submit == 0) Trace("submit dialog disappeared during startup");
                return windows;
            }
            if (target == P4SubmitTarget.Pending && windows.Pending != 0)
            {
                Trace("pending visible");
                return windows;
            }
            if (target == P4SubmitTarget.Dialog && windows.Pending == 0)
            {
                Trace("pending window closed while opening submit dialog");
                return windows;
            }
        }
        Trace($"{action} timeout");
        return P4VWindows.Find(connection, number);
    }

    Process Start(ProcessStartInfo info, string action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var process = Process.Start(info) ?? throw new IOException(Tr("submit.cannotStartP4V"));
        Trace($"{action} pid={process.Id}");
        return process;
    }

    void Trace(string message)
    {
        // No arguments, server names, file paths or changelist descriptions in this log.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            using var stream = new StreamWriter(log, append: new FileInfo(log) is { Exists: true, Length: < 131072 });
            stream.WriteLine($"{DateTimeOffset.Now:O} {message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(e.GetType().Name);
        }
    }
}
