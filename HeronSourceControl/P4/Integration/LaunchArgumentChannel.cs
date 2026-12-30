using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Heron.ClientFramework.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace HeronUAssetDiff;

internal sealed class LaunchArgumentChannel : IDisposable
{
    private const int Protocol = 0x3144464B;
    private const int HeaderSize = 8;
    private const int MaxPayload = 256 * 1024;
    private const int ErrorNoData = 232;
    private static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(2);
    private static readonly byte[] Accepted = [1];
    private static readonly byte[] Rejected = [2];

    private readonly NamedPipeServerStream receiver;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task receiveLoop;
    private bool disposed;

    private LaunchArgumentChannel(string pipeName, int sessionId, Action<string[]> onForwarded)
    {
        receiver = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        receiveLoop = Task.Run(() => ReceiveAsync(sessionId, onForwarded, stopping.Token));
    }

    public static LaunchArgumentChannel Start(SingleInstanceOptions options, Action<string[]> onForwarded)
    {
        ArgumentNullException.ThrowIfNull(onForwarded);
        var (pipeName, sessionId) = Endpoint(options);
        var startup = Stopwatch.StartNew();
        while (true)
        {
            try { return new LaunchArgumentChannel(pipeName, sessionId, onForwarded); }
            catch (Exception error) when ((error is IOException or UnauthorizedAccessException) &&
                startup.Elapsed < MessageTimeout)
            {
                // Windows may still be closing the preceding listener's pipe.
                Thread.Sleep(35);
            }
        }
    }

    public static void Forward(SingleInstanceOptions options, string[] args)
    {
        if (!ValidArguments(args)) throw new ArgumentException(Tr("integration.invalidLaunchArgs"), nameof(args));
        var (pipeName, _) = Endpoint(options);
        var frame = Encode(new(Guid.NewGuid(), args));
        using var deadline = new CancellationTokenSource(ForwardTimeout);
        do
        {
            if (ForwardAsync(pipeName, frame, deadline.Token).GetAwaiter().GetResult()) return;
            Thread.Sleep(35);
        }
        while (!deadline.IsCancellationRequested);
        throw new TimeoutException(Tr("integration.cannotForward"));
    }

    private static (string PipeName, int SessionId) Endpoint(SingleInstanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var sessionId = process.SessionId;
        var sid = identity.User?.Value ?? throw new InvalidOperationException(Tr("integration.noWindowsSid"));
        var scope = FormattableString.Invariant($"{options.MutexName}\n{sid}\n{sessionId}");
        return ("HeronSourceControl-Arguments-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope))), sessionId);
    }

    private static async Task<bool> ForwardAsync(string pipeName, byte[] frame, CancellationToken deadline)
    {
        using var sender = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await sender.ConnectAsync(250, deadline).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            timeout.CancelAfter(MessageTimeout);
            await sender.WriteAsync(frame, timeout.Token).ConfigureAwait(false);
            var response = new byte[1];
            await sender.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            if (response[0] == Rejected[0]) throw new InvalidOperationException(Tr("integration.launchRejected"));
            return response[0] == Accepted[0];
        }
        catch (IOException) { return false; }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) { return false; }
    }

    private async Task ReceiveAsync(int sessionId, Action<string[]> onForwarded, CancellationToken token)
    {
        var recent = new HashSet<Guid>();
        var order = new Queue<Guid>();
        while (!token.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                await receiver.WaitForConnectionAsync(token).ConfigureAwait(false);
                connected = true;
                if (!GetNamedPipeClientSessionId(receiver.SafePipeHandle, out var clientSession) || clientSession != sessionId)
                    continue;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(MessageTimeout);
                var request = await DecodeAsync(receiver, timeout.Token).ConfigureAwait(false);
                var response = Accepted;
                if (!recent.Contains(request.Id))
                {
                    try { onForwarded(request.Arguments); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        Trace.TraceError("HeronUAssetDiff could not dispatch launch request: {0}", error);
                        response = Rejected;
                    }
                    if (response == Accepted)
                    {
                        recent.Add(request.Id);
                        order.Enqueue(request.Id);
                        if (order.Count > 128) recent.Remove(order.Dequeue());
                    }
                }
                await receiver.WriteAsync(response, timeout.Token).ConfigureAwait(false);
                // Disconnect can discard queued output. Let the client read the result and close first.
                await receiver.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false);
            }
            catch (IOException error) when (!connected && (error.HResult & 0xffff) == ErrorNoData)
            {
                // A client can close after CreateNamedPipe and before WaitForConnection has accepted it.
                DisconnectNamedPipe(receiver.SafePipeHandle);
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
            catch (JsonException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { return; }
            finally
            {
                if (!token.IsCancellationRequested && connected)
                {
                    try { receiver.Disconnect(); }
                    catch (IOException) { }
                }
            }
        }
    }

    private static byte[] Encode(LaunchRequest request)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, AssetDiffJsonContext.Default.LaunchRequest);
        if (payload.Length > MaxPayload) throw new ArgumentException(Tr("integration.argsTooLong"));
        var frame = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, Protocol);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame, HeaderSize);
        return frame;
    }

    private static async Task<LaunchRequest> DecodeAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (BinaryPrimitives.ReadInt32LittleEndian(header) != Protocol || size is <= 0 or > MaxPayload)
            throw new InvalidDataException(Tr("integration.invalidRequest"));
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        var request = JsonSerializer.Deserialize(payload, AssetDiffJsonContext.Default.LaunchRequest);
        if (request == null || request.Id == Guid.Empty || !ValidArguments(request.Arguments))
            throw new InvalidDataException(Tr("integration.invalidLaunchArgs"));
        return request;
    }

    private static bool ValidArguments(string[]? args) => args is { Length: > 0 } &&
        args.All(argument => argument is { Length: <= 32767 } && !argument.Contains('\0'));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            stopping.Cancel();
            receiveLoop.GetAwaiter().GetResult();
        }
        finally
        {
            receiver.Dispose();
            stopping.Dispose();
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

}
