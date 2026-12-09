using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using CreatorFlow.Core.Mcp.Processes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Core.Mcp;

/// <summary>Launches an MCP stdio process without a shell and connects its protocol streams.</summary>
internal sealed class DirectStdioClientTransport : IClientTransport, IAsyncDisposable
{
    private readonly StdioClientTransportOptions _options;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _hardAbort = new();
    private readonly TaskCompletionSource _cleanupCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Func<StdioClientTransportOptions, IOwnedProcess> _createProcess;
    private readonly Action<IOwnedProcess>? _processStarted;
    private IOwnedProcess? _process;
    private Task _stderrPump = Task.CompletedTask;
    private bool _cleanupStarted;
    private int _disposed;

    public DirectStdioClientTransport(StdioClientTransportOptions options)
        : this(options, null, null) { }

    internal DirectStdioClientTransport(
        StdioClientTransportOptions options,
        Action<IOwnedProcess>? processStarted = null,
        Func<StdioClientTransportOptions, IOwnedProcess>? createProcess = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _processStarted = processStarted;
        _createProcess = createProcess ?? OwnedProcessFactory.Create;
    }

    public string Name => _options.Name ?? "stdio-direct";

    internal TimeSpan ShutdownTimeout => _options.ShutdownTimeout;

    internal event Action<DirectStdioClientTransport>? Disposed;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        IOwnedProcess? process = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (_process is not null)
                    throw new InvalidOperationException("A direct stdio transport can only connect once.");

                process = _createProcess(_options);
                try
                {
                    _processStarted?.Invoke(process);
                }
                catch
                {
                    // Publish ownership before releasing the start lock even when the callback fails.
                    _process = process;
                    throw;
                }
                _process = process;
                _stderrPump = PumpStandardErrorAsync(process);
            }

            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var streams = new StreamClientTransport(process.StandardInput, process.StandardOutput);
            return await streams.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (process is not null)
            {
                try
                {
                    await DisposeAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
                }
                catch
                {
                    // Observe cleanup without replacing the connection failure; shared cleanup remains faulted.
                }
            }
            ExceptionDispatchInfo.Capture(error).Throw();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(_options.ShutdownTimeout);
        await DisposeCoreAsync(deadline.Token).ConfigureAwait(false);
    }

    internal async ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        await DisposeCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    internal void Abort() => Abort(Timeout.InfiniteTimeSpan);

    internal void Abort(TimeSpan timeout)
    {
        Interlocked.Exchange(ref _disposed, 1);
        _hardAbort.Cancel();
        var stopwatch = Stopwatch.StartNew();
        if (!TryRequestCleanup(new CancellationToken(canceled: true), timeout, out var cleanup)) return;

        var remaining = timeout == Timeout.InfiniteTimeSpan ? timeout : timeout - stopwatch.Elapsed;
        if (timeout != Timeout.InfiniteTimeSpan && remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        _ = cleanup!.Wait(remaining);
    }

    private Task DisposeCoreAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _disposed, 1);
        return RequestCleanup(cancellationToken);
    }

    private Task RequestCleanup(CancellationToken cancellationToken)
    {
        _ = TryRequestCleanup(cancellationToken, Timeout.InfiniteTimeSpan, out var cleanup);
        return cleanup!;
    }

    private bool TryRequestCleanup(
        CancellationToken cancellationToken,
        TimeSpan timeout,
        out Task? cleanup)
    {
        IOwnedProcess? process = null;
        var startCleanup = false;
        if (!Monitor.TryEnter(_sync, timeout))
        {
            cleanup = null;
            return false;
        }

        try
        {
            if (!_cleanupStarted)
            {
                _cleanupStarted = true;
                process = _process;
                startCleanup = true;
            }
        }
        finally
        {
            Monitor.Exit(_sync);
        }

        // Do not run hard process waits inline before Abort applies its remaining-time watchdog.
        if (startCleanup) _ = Task.Run(() => CleanupOwnedProcessAsync(process, cancellationToken));
        cleanup = _cleanupCompletion.Task;
        return true;
    }

    private async Task CleanupOwnedProcessAsync(IOwnedProcess? process, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            if (process is not null)
            {
                using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _hardAbort.Token);
                await ShutdownProcessAsync(process, shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            if (failure is null)
            {
                lock (_sync) _process = null;
                try
                {
                    Disposed?.Invoke(this);
                }
                catch (Exception error)
                {
                    failure = error;
                }
            }

            if (failure is null) _cleanupCompletion.TrySetResult();
            else _cleanupCompletion.TrySetException(failure);
        }
    }

    private async Task ShutdownProcessAsync(IOwnedProcess process, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            CloseStandardInput(process);
            if (IsRunning(process))
            {
                try
                {
                    await WaitForExitAsync(process, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Hard escalation below owns the same cleanup completion.
                }
            }
        }
        catch (Exception error)
        {
            failure = error;
        }

        try
        {
            if (IsRunning(process)) process.KillTree();
            if (!process.WaitForExit(Timeout.InfiniteTimeSpan))
                throw new IOException("The owned process did not exit after KillTree.");
        }
        catch (Exception error)
        {
            failure ??= error;
        }

        try
        {
            await _stderrPump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
            // Process exit closes stderr; diagnostics cannot extend ownership indefinitely.
        }

        if (failure is null)
        {
            try
            {
                process.Dispose();
            }
            catch (Exception error)
            {
                failure = error;
            }
        }

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task WaitForExitAsync(IOwnedProcess process, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.WaitForExit(TimeSpan.Zero)) return;
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PumpStandardErrorAsync(IOwnedProcess process)
    {
        try
        {
            using var reader = new StreamReader(
                process.StandardError,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096,
                leaveOpen: true);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                try
                {
                    _options.StandardErrorLines?.Invoke(line);
                }
                catch
                {
                    // A diagnostics callback must not terminate protocol stderr draining.
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Process shutdown closes the redirected stream.
        }
    }

    private static void CloseStandardInput(IOwnedProcess process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // The server may already have exited or closed its input stream.
        }
    }

    private static bool IsRunning(IOwnedProcess process) => !process.HasExited;
}
