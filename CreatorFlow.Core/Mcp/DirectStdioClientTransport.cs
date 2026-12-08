using System.Diagnostics;
using System.Text;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Core.Mcp;

/// <summary>Launches an MCP stdio process without a shell and connects its protocol streams.</summary>
internal sealed class DirectStdioClientTransport : IClientTransport, IAsyncDisposable
{
    private readonly StdioClientTransportOptions _options;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Action<Process>? _processStarted;
    private Process? _process;
    private Task _stderrPump = Task.CompletedTask;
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
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        Process? process = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_process is not null)
                throw new InvalidOperationException("A direct stdio transport can only connect once.");

            cancellationToken.ThrowIfCancellationRequested();
            process = new Process { StartInfo = CreateStartInfo(_options) };
            if (!process.Start()) throw new IOException("Failed to start the MCP server process.");
            _processStarted?.Invoke(process);
            _process = process;
            _stderrPump = PumpStandardErrorAsync(process);

            var streams = new StreamClientTransport(
                process.StandardInput.BaseStream,
                process.StandardOutput.BaseStream);
            return await streams.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (process is not null)
            {
                using var deadline = new CancellationTokenSource(_options.ShutdownTimeout);
                await ShutdownProcessAsync(process, deadline.Token).ConfigureAwait(false);
            }
            _process = null;
            throw;
        }
        finally
        {
            _lifecycle.Release();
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        using var deadline = new CancellationTokenSource(_options.ShutdownTimeout);
        await DisposeCoreAsync(deadline.Token).ConfigureAwait(false);
    }

    internal async ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await DisposeCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    internal void Abort()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifecycle.Wait();
        Process? process = null;
        try
        {
            process = Interlocked.Exchange(ref _process, null);
            if (process is not null)
            {
                Kill(process);
                try
                {
                    if (!process.WaitForExit(1_000))
                    {
                        Kill(process);
                        process.WaitForExit(1_000);
                    }
                }
                catch (InvalidOperationException)
                {
                    // The process exited or was disposed by the graceful cleanup race.
                }
            }
        }
        finally
        {
            process?.Dispose();
            _lifecycle.Release();
            Disposed?.Invoke(this);
        }
    }

    private async Task DisposeCoreAsync(CancellationToken cancellationToken)
    {
        var lockTaken = false;
        try
        {
            try
            {
                await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockTaken = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Even with no time remaining, process cleanup must continue without waiting for the lock.
            }

            var process = _process;
            _process = null;
            if (process is not null) await ShutdownProcessAsync(process, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (lockTaken)
            {
                _lifecycle.Release();
                _lifecycle.Dispose();
            }
            Disposed?.Invoke(this);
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
                if (IsRunning(process))
                {
                    Kill(process);
                    try
                    {
                        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // The shared deadline has expired; the kill has already been signalled.
                    }
                }
            }
            finally
            {
                try
                {
                    await _stderrPump.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Stderr draining may only use time remaining on the shared deadline.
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
