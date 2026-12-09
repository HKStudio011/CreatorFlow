using System.Diagnostics;
using System.Text;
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
    private readonly Action<Process>? _processStarted;
    private Process? _process;
    private Task _stderrPump = Task.CompletedTask;
    private bool _cleanupStarted;
    private int _disposed;

    public DirectStdioClientTransport(StdioClientTransportOptions options)
        : this(options, null) { }

    internal DirectStdioClientTransport(StdioClientTransportOptions options, Action<Process>? processStarted)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _processStarted = processStarted;
    }

    public string Name => _options.Name ?? "stdio-direct";

    internal TimeSpan ShutdownTimeout => _options.ShutdownTimeout;

    internal event Action<DirectStdioClientTransport>? Disposed;

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        Process? process = null;
        var published = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                cancellationToken.ThrowIfCancellationRequested();
                if (_process is not null)
                    throw new InvalidOperationException("A direct stdio transport can only connect once.");

                process = new Process { StartInfo = CreateStartInfo(_options) };
                if (!process.Start()) throw new IOException("Failed to start the MCP server process.");
                _processStarted?.Invoke(process);
                _process = process;
                _stderrPump = PumpStandardErrorAsync(process);
                published = true;
            }

            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            var streams = new StreamClientTransport(
                process.StandardInput.BaseStream,
                process.StandardOutput.BaseStream);
            return await streams.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (process is not null)
            {
                if (!published)
                    await ShutdownProcessAsync(process, new CancellationToken(canceled: true)).ConfigureAwait(false);
                await DisposeAsync(new CancellationToken(canceled: true)).ConfigureAwait(false);
            }
            throw;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(StdioClientTransportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Command,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = options.WorkingDirectory ?? Environment.CurrentDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        foreach (var argument in options.Arguments ?? []) startInfo.ArgumentList.Add(argument);

        startInfo.Environment.Clear();
        if (options.EnvironmentVariables is not null)
        {
            foreach (var pair in options.EnvironmentVariables)
                startInfo.Environment[pair.Key] = pair.Value;
        }

        return startInfo;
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
        Process? process = null;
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
                _process = null;
                startCleanup = true;
            }
        }
        finally
        {
            Monitor.Exit(_sync);
        }

        if (startCleanup) _ = CleanupOwnedProcessAsync(process, cancellationToken);
        cleanup = _cleanupCompletion.Task;
        return true;
    }

    private async Task CleanupOwnedProcessAsync(Process? process, CancellationToken cancellationToken)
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
            try
            {
                Disposed?.Invoke(this);
            }
            catch (Exception error)
            {
                failure ??= error;
            }
            finally
            {
                if (failure is null) _cleanupCompletion.TrySetResult();
                else _cleanupCompletion.TrySetException(failure);
            }
        }
    }

    private async Task ShutdownProcessAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            CloseStandardInput(process);
            if (IsRunning(process))
            {
                try
                {
                    await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Kill(process);
                }
            }
        }
        finally
        {
            try
            {
                if (IsRunning(process)) Kill(process);
                try
                {
                    // Hard escalation is not complete until the owned root has actually exited.
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // The process was never started or its handle was already released.
                }
            }
            finally
            {
                try
                {
                    await _stderrPump.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch
                {
                    // Process exit closes stderr; diagnostics cannot extend ownership indefinitely.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    private async Task PumpStandardErrorAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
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

    private static void CloseStandardInput(Process process)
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

    private static bool IsRunning(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited between HasExited and Kill.
        }
    }
}
