using System.Buffers.Binary;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Bloop.Client.Desktop;

// One running copy of an app per user, across all of that user's sessions on the
// machine, as the pipe a later launch hands its arguments to is. A later launch finds
// the copy that is running, hands it its arguments over a pipe only the same user can
// open, and ends.
public sealed partial class SingleInstance : IActivationSource, IDisposable
{
    private const int MaxArguments = 32;
    private const int MaxArgumentBytes = 8 * 1024;
    private const PipeOptions Options = PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous;

    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly List<IReadOnlyList<string>> _waiting = [];
    private Task _accepting = Task.CompletedTask;
    private Action<IReadOnlyList<string>>? _received;

    private SingleInstance(Mutex mutex, string pipeName, bool isFirst)
    {
        _mutex = mutex;
        _pipeName = pipeName;

        if (isFirst)
            StartAccepting();
    }

    public bool IsFirst { get; private set; }

    public static SingleInstance Claim(string name)
    {
        var scope = new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false };
        var mutex = new Mutex(initiallyOwned: true, name, scope, out var isFirst);
        return new SingleInstance(mutex, PipeNameFor(name), isFirst);
    }

    // A running copy that does not answer may be closing. Once it lets go, this copy
    // takes its place and later launches reach this one. False when the running copy
    // still holds on after the wait. Call it on the thread that will dispose this.
    public bool TakeOver(TimeSpan wait)
    {
        if (IsFirst)
            return true;

        try
        {
            if (!_mutex.WaitOne(wait))
                return false;
        }
        catch (AbandonedMutexException)
        {
            // The running copy ended without letting go, which hands it over all the same.
        }

        StartAccepting();
        return true;
    }

    public void Listen(Action<IReadOnlyList<string>> received)
    {
        lock (_gate)
        {
            _received = received;
            foreach (var arguments in _waiting)
                received(arguments);
            _waiting.Clear();
        }
    }

    // False when the running copy could not be reached in time.
    public async Task<bool> ForwardAsync(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);

        try
        {
            await using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, Options);
            await pipe.ConnectAsync(deadline.Token);

            if (OperatingSystem.IsWindows())
                LetTheRunningCopyComeForward(pipe);

            await pipe.WriteAsync(Encode(arguments), deadline.Token);
            await pipe.FlushAsync(deadline.Token);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Once this returns, later launches no longer reach this copy.
    public void Dispose()
    {
        _stop.Cancel();

        try
        {
            _accepting.Wait(ReadTimeout);
        }
        catch (AggregateException)
        {
        }

        if (IsFirst)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Disposed on another thread than the one holding it: the hold ends with that thread.
            }
        }

        _mutex.Dispose();
    }

    internal static string PipeNameFor(string name) =>
        "bloop-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..24];

    // The next pipe is opened before a connected one is read and closed: on Unix, closing
    // the last open pipe of a name drops launches that are already queued to connect.
    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream? next = null;

        try
        {
            while (true)
            {
                try
                {
                    next ??= OpenPipe();
                    await next.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    next?.Dispose();
                    next = null;

                    try
                    {
                        await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    continue;
                }

                var connected = next;
                next = null;

                try
                {
                    next = OpenPipe();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                await ReceiveAsync(connected, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            next?.Dispose();
        }
    }

    // Windows only lets the app the user just launched take the foreground, so this
    // launch passes that on to the running copy, which brings its window forward.
    [SupportedOSPlatform("windows")]
    private static void LetTheRunningCopyComeForward(NamedPipeClientStream pipe)
    {
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId))
            AllowSetForegroundWindow(processId);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint processId);

    private void StartAccepting()
    {
        IsFirst = true;
        _accepting = AcceptAsync(_stop.Token);
    }

    private NamedPipeServerStream OpenPipe() => new(
        _pipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, Options);

    // A launch that sends something unreadable, or gives up half way, is ignored.
    private async Task ReceiveAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                reading.CancelAfter(ReadTimeout);

                if (await ReadAsync(pipe, reading.Token).ConfigureAwait(false) is { } arguments)
                    Deliver(arguments);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
            }
        }
    }

    private void Deliver(IReadOnlyList<string> arguments)
    {
        lock (_gate)
        {
            if (_received is { } received)
                received(arguments);
            else
                _waiting.Add(arguments);
        }
    }

    // A count, then each argument as a length and its UTF-8 bytes. Arguments past the
    // limits are left out rather than refused, as the receiving copy would refuse them.
    private static byte[] Encode(IReadOnlyList<string> arguments)
    {
        var encoded = arguments
            .Select(Encoding.UTF8.GetBytes)
            .Where(bytes => bytes.Length <= MaxArgumentBytes)
            .Take(MaxArguments)
            .ToList();

        using var message = new MemoryStream();
        Span<byte> number = stackalloc byte[sizeof(int)];

        BinaryPrimitives.WriteInt32LittleEndian(number, encoded.Count);
        message.Write(number);

        foreach (var bytes in encoded)
        {
            BinaryPrimitives.WriteInt32LittleEndian(number, bytes.Length);
            message.Write(number);
            message.Write(bytes);
        }

        return message.ToArray();
    }

    private static async Task<IReadOnlyList<string>?> ReadAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var count = await ReadNumberAsync(pipe, cancellationToken).ConfigureAwait(false);
        if (count is < 0 or > MaxArguments)
            return null;

        var arguments = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var length = await ReadNumberAsync(pipe, cancellationToken).ConfigureAwait(false);
            if (length is < 0 or > MaxArgumentBytes)
                return null;

            var bytes = new byte[length];
            await pipe.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            arguments.Add(Encoding.UTF8.GetString(bytes));
        }

        return arguments;
    }

    private static async Task<int> ReadNumberAsync(Stream pipe, CancellationToken cancellationToken)
    {
        var bytes = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }
}
