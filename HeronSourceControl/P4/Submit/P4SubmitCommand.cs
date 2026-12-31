using System.Diagnostics;
using System.Globalization;

namespace HeronUAssetDiff;

public enum P4SubmitTarget { Dialog, Pending, Requested }

/// <summary>Opens P4V for Submit HTML Actions, file selection, and final confirmation.</summary>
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

        var windows = P4VWindows.Find(connection, number);
        if (windows.Submit != 0) return ShowDialog(windows.Submit);

        var version = ReadVersion(submit.FileName);
        Trace($"P4V version {version?.ToString() ?? "unknown"}");

        if (HasInactiveWindowFix(version))
        {
            Trace("submit directly");
            windows = await WaitForWindowAsync(submit, "submit", token);
            return windows.Submit != 0 ? ShowDialog(windows.Submit) : P4SubmitTarget.Requested;
        }

        // Ask P4VC itself to open or reuse the main window on its receiving
        // instance. A window opened independently may belong to another process.
        var main = P4ChangelistSource.P4VCommand(workspace.Root, connection, component: true);
        main.ArgumentList.Add("workspacewindow");
        main.ArgumentList.Add("-t");
        main.ArgumentList.Add("pending");
        windows = await WaitForWindowAsync(main, "workspacewindow", token, waitForWorkspace: true);
        if (windows.Submit != 0) return ShowDialog(windows.Submit);
        if (windows.Workspace == 0) throw new IOException(Tr("submit.p4vWindowMissing"));

        // #123693: older P4VC versions omit the HTML pre-page entirely.
        // Keep the native checks available through the main P4V UI instead.
        if (version != null && version < new Version(2024, 4, 2711678)) return P4SubmitTarget.Pending;

        // #143039: the receiving P4V must have an active window before opening
        // an HTTP(S) Submit HTML action. Never send submit if activation failed.
        if (!P4VWindows.HasActiveWindow(windows.Workspace))
        {
            Trace("workspace not active");
            return P4SubmitTarget.Pending;
        }
        windows = await WaitForWindowAsync(submit, "submit", token);
        if (windows.Submit != 0) return ShowDialog(windows.Submit);
        if (windows.Workspace != 0) return P4SubmitTarget.Pending;
        throw new IOException(Tr("submit.p4vWindowMissing"));
    }

    internal static bool HasInactiveWindowFix(Version? version) => version >= new Version(2026, 4, 3153021);

    static Version? ReadVersion(string executable)
    {
        if (!Path.IsPathFullyQualified(executable)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            // Perforce splits its build across two PE resource fields:
            // 2025.4.288.6649 represents 2025.4/2886649.
            return info.FileMajorPart is >= 2000 and <= 9999 && info.FileMinorPart > 0 &&
                info.FileBuildPart > 0 && info.FilePrivatePart < 10000
                ? new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart * 10000 + info.FilePrivatePart)
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    P4SubmitTarget ShowDialog(nint window)
    {
        P4VWindows.Activate(window);
        Trace("submit dialog visible");
        return P4SubmitTarget.Dialog;
    }

    async Task<P4VWindows> WaitForWindowAsync(ProcessStartInfo info, string action, CancellationToken token,
        bool waitForWorkspace = false)
    {
        using var launcher = Start(info, action, token);
        var timer = Stopwatch.StartNew();
        bool exited = false;
        nint activated = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            await Task.Delay(150, token);
            var windows = P4VWindows.Find(connection, number);
            if (!exited && launcher.HasExited)
            {
                exited = true;
                Trace($"{action} exit 0x{launcher.ExitCode:X8}");
                if (launcher.ExitCode != 0) throw new IOException(Tr("submit.p4vLaunchFailed", launcher.ExitCode));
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
            if (waitForWorkspace && exited && windows.Workspace != 0)
            {
                if (P4VWindows.HasActiveWindow(windows.Workspace))
                {
                    Trace("workspace active");
                    return windows;
                }
                if (activated != windows.Workspace)
                {
                    P4VWindows.Activate(windows.Workspace);
                    activated = windows.Workspace;
                }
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
