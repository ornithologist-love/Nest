using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Snap.Capture;
using Snap.Interop;
#if !CAPTURELAB_TRAY
using Heron.ClientControls.Localization;
#endif

namespace Snap;

internal sealed class CaptureTray : IDisposable
{
    private const string Identity = SnapshotPaths.TrayPipeName;
    private readonly NativeTray tray;
    private readonly CancellationTokenSource lifetime = new();
    private readonly SemaphoreSlim commands = new(1);
    private readonly CaptureHotkeys hotkeys;
    private readonly TrayMemoryBudget memoryBudget = new(Environment.TickCount64, TrayMemoryBudget.ReadPrivateCommit, TrayMemoryBudget.Collect);
    private Process? session;
    private bool quitting, shortcutsPaused;

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
#if !CAPTURELAB_TRAY
            if (args is ["--capture-session", var sessionCommand])
            {
                CaptureFeatures.Current = CaptureSettingsStore.Load();
                ControlText.Use(L10n.LanguageSetting);
                return App.RunCapture(sessionCommand);
            }
            if (args.Contains("--self-test")) return SelfTest.Run();
#endif
            if (args.Contains("--quit")) return RequestShutdown();

            string command = args.Contains(SnapshotPaths.StartupArgument) || args.Contains("--background") ? "background"
                : args.Contains("--record") ? "record" : args.Contains("--capture") ? "capture" : "settings";
#if !CAPTURELAB_TRAY
            string trayPath = Path.Combine(AppContext.BaseDirectory, SnapshotPaths.TrayExecutable);
            if (File.Exists(trayPath))
            {
                var launch = new ProcessStartInfo(trayPath);
                launch.ArgumentList.Add("--" + command);
                using var process = Process.Start(launch) ?? throw new InvalidOperationException(Tr("tray.startFailed"));
                return 0;
            }
#endif
            using var instance = new Mutex(true, "Local\\" + Identity, out bool first);
            if (!first)
            {
                if (command != "background") SendToTray(command);
                return 0;
            }

            try
            {
                using var host = new CaptureTray();
                var previous = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(host.tray);
                try
                {
                    _ = host.ListenAsync();
                    if (command != "background") host.Queue(command);
                    return host.tray.Run();
                }
                finally { SynchronizationContext.SetSynchronizationContext(previous); }
            }
            finally { instance.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            if (!args.Contains("--quit") && !args.Contains("--self-test"))
                NativeMethods.MessageBox(0, ex.Message, "HeronSnapshot", 0x30);
            return 1;
        }
    }

    private CaptureTray()
    {
        tray = new NativeTray(HandleMenu, HandleHotkey, CheckIdleMemory, RefreshMenuLanguage);
        hotkeys = new CaptureHotkeys(tray.Handle, Queue);
        ReloadSettings();
        memoryBudget.MarkActivity(Environment.TickCount64);
        if (!tray.StartIdleChecks(15_000)) Log("Could not start tray idle memory checks.");
    }

    private void CheckIdleMemory()
    {
        // Runs on the tray message thread, like command dispatch and session tracking.
        if (memoryBudget.Check(Environment.TickCount64, !quitting && session == null && commands.CurrentCount != 0) is { } result)
            Log($"Tray idle GC: private_commit_before_bytes={result.Before} private_commit_after_bytes={result.After?.ToString() ?? "unavailable"}");
    }

    private void BuildMenu()
    {
        tray.ClearItems();
        if (CaptureFeatures.Screenshots)
        {
            string? capture = HotkeyLabel(SnapshotHotkeyAction.Capture);
            tray.AddItem(10, capture == null ? Tr("tray.capture") : Tr("tray.captureHotkey", capture));
        }
        if (CaptureFeatures.Recording)
        {
            string? record = HotkeyLabel(SnapshotHotkeyAction.ToggleRecording);
            tray.AddItem(11, record == null ? Tr("tray.record") : Tr("tray.recordHotkey", record));
            tray.AddItem(16, Tr("tray.pauseResume"));
        }
        tray.AddItem(12, Tr("tray.stop"));
        tray.AddSeparator();
        if (CaptureFeatures.Screenshots) tray.AddItem(13, Tr("tray.openCaptureFolder"));
        tray.AddItem(15, Tr("tray.settings"));
        tray.AddItem(14, Tr("tray.quit"));
    }

    private string? HotkeyLabel(SnapshotHotkeyAction action)
    {
        var labels = hotkeys.RegistrationsFor(action);
        return labels.Length == 0 ? null : string.Join(" / ", labels);
    }

    private void RefreshMenuLanguage()
    {
        L10n.Reload();
        BuildMenu();
    }

    private string ReloadSettings()
    {
        L10n.Reload();
        CaptureFeatures.Current = CaptureSettingsStore.Load();
        return ApplySettingsHotkeys();
    }

    private string ApplySettingsHotkeys()
    {
        var unavailable = hotkeys.Apply(shortcutsPaused ? new Dictionary<string, List<string>>() : CaptureFeatures.Current.Hotkeys);
        BuildMenu();
        return unavailable.Length == 0 ? "ok" : Tr("tray.hotkeysUnavailable", string.Join(Tr("errors.listSeparator"), unavailable));
    }

    private void HandleMenu(int id)
    {
        memoryBudget.MarkActivity(Environment.TickCount64);
        switch (id)
        {
            case 10: Queue(CaptureFeatures.Screenshots ? "capture" : CaptureFeatures.Recording ? "record" : "settings"); break;
            case 11: Queue("record"); break;
            case 12: Queue("stop"); break;
            case 13:
                string directory = CaptureOutputPath.GetDirectory(video: false);
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
                break;
            case 14: Queue("quit"); break;
            case 15: Queue("settings"); break;
            case 16: Queue("pause-recording"); break;
        }
    }

    private void HandleHotkey(int id)
    {
        if (hotkeys.TryGetAction(id, out var action))
            Queue(SnapshotHotkeys.ActionCommand(action));
    }

    private async Task ListenAsync()
    {
        var cancellation = lifetime.Token;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Identity, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellation);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var command = await reader.ReadLineAsync(timeout.Token);
                if (command is "reload-settings" or "pause-hotkeys" or "resume-hotkeys")
                {
                    memoryBudget.MarkActivity(Environment.TickCount64);
                    string result;
                    try
                    {
                        shortcutsPaused = command == "pause-hotkeys";
                        result = ReloadSettings();
                    }
                    catch (Exception error) { result = error.Message.Replace('\r', ' ').Replace('\n', ' '); }
                    using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                    await writer.WriteLineAsync(result.AsMemory(), timeout.Token);
                }
                else if (command is "settings" or "capture" or "record" or "quit" or "window" or "desktop" or "toggleCapture" or "toggleRecording" or "stop" or "pause-recording")
                    Queue(command);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    private void Queue(string command)
    {
        memoryBudget.MarkActivity(Environment.TickCount64);
        tray.Post(_ => RunCommandAsync(command), null);
    }

    private async void RunCommandAsync(string command)
    {
        if (command == "background" || quitting) return;
        if ((command is "capture" or "window" or "desktop" or "toggleCapture") && !CaptureFeatures.Screenshots) return;
        if ((command is "record" or "toggleRecording") && !CaptureFeatures.Recording) return;
        await commands.WaitAsync();
        try
        {
            if (quitting) return;
            if (session is { HasExited: false } && await SendToSessionAsync(session, command))
            {
                if (command != "quit") return;
                quitting = true;
                await session.WaitForExitAsync();
            }
            if (command == "quit")
            {
                quitting = true;
                tray.Exit();
                return;
            }

            if (command is "stop" or "pause-recording") return;
            session?.Dispose();
#if CAPTURELAB_TRAY
            string executable = SnapshotPaths.Executable;
#else
            string executable = Environment.ProcessPath!;
#endif
            var start = new ProcessStartInfo(executable);
            start.ArgumentList.Add("--capture-session");
            start.ArgumentList.Add(command);
            var child = Process.Start(start) ?? throw new InvalidOperationException(Tr("tray.sessionStartFailed"));
            session = child;
            child.Exited += (_, _) => tray.Post(_ => ReleaseExitedSession(child), null);
            child.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            quitting = false;
            Log(ex.ToString());
            NativeMethods.MessageBox(0, ex.Message, "HeronSnapshot", 0x30);
        }
        finally
        {
            memoryBudget.MarkActivity(Environment.TickCount64);
            commands.Release();
        }
    }

    private async void ReleaseExitedSession(Process child)
    {
        await commands.WaitAsync();
        try
        {
            if (!ReferenceEquals(session, child)) return;
            session = null;
            memoryBudget.MarkActivity(Environment.TickCount64);
            child.Dispose();
            if (shortcutsPaused && !quitting)
            {
                shortcutsPaused = false;
                ApplySettingsHotkeys();
            }
        }
        finally { commands.Release(); }
    }

    internal static async Task<string?> SendSettingsCommandAsync(string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        using var pipe = new NamedPipeClientStream(".", Identity, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        await writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
        var result = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
        return result == "ok" ? null : result ?? Tr("tray.settingsUnconfirmed");
    }

    internal static string SessionPipe(int processId) => $"{Identity}.session.{processId}";
    private static async Task<bool> SendToSessionAsync(Process process, string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", SessionPipe(process.Id), PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2500);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            writer.WriteLine(command);
            if (await reader.ReadLineAsync(timeout.Token) == "ok") return true;
        }
        catch (IOException)
        {
            // The last window can close while a new command is connecting.
            if (process.WaitForExit(250)) return false;
            throw;
        }
        catch (TimeoutException) when (process.HasExited) { return false; }

        if (process.HasExited) return false;
        throw new IOException(Tr("tray.sessionNoResponse"));
    }

    private static void SendToTray(string command)
    {
        using var pipe = new NamedPipeClientStream(".", Identity, PipeDirection.Out);
        pipe.Connect(1500);
        using var writer = new StreamWriter(pipe);
        writer.WriteLine(command);
    }

    private static int RequestShutdown()
    {
        if (!Mutex.TryOpenExisting("Local\\" + Identity, out var instance)) return 0;
        using (instance)
        {
            SendToTray("quit");
            try { if (!instance.WaitOne(TimeSpan.FromSeconds(15))) return 2; }
            catch (AbandonedMutexException) { }
            instance.ReleaseMutex();
            return 0;
        }
    }

    internal static void Log(string text)
    {
        try { Directory.CreateDirectory(SnapshotPaths.DataDirectory); File.AppendAllText(Path.Combine(SnapshotPaths.DataDirectory, "Snap.log"), $"{DateTime.UtcNow:O} {text}\n"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        hotkeys.Dispose();
        tray.Dispose();
        session?.Dispose();
    }
}
