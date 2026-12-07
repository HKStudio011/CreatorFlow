using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CreatorFlow.Core.Mcp;

namespace CreatorFlow.Test.Mcp;

internal sealed class McpTransportFixture : IAsyncDisposable
{
    private readonly TaskCompletionSource<string> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _diagnostics = [];
    private readonly object _diagnosticsLock = new();
    private Process? _process;
    private Task _stdout = Task.CompletedTask;
    private Task _stderr = Task.CompletedTask;
    private int _disposed;

    public async Task<McpServerDefinition> StartAsync(
        string transport,
        bool enabled,
        CancellationToken cancellationToken,
        bool unresponsiveStdio = false,
        bool nonCooperativeStdioInitialization = false)
    {
        var dllPath = ResolveServerDllPath();
        var definition = new McpServerDefinition
        {
            Id = "contract",
            Name = "MCP contract",
            Enabled = enabled,
            ConnectTimeoutSeconds = 10,
            EnabledTools = ["mcp__contract__echo"],
        };

        switch (transport)
        {
            case "stdio":
                definition.Transport = McpTransportType.Stdio;
                definition.Command = "dotnet";
                var stdioMode = nonCooperativeStdioInitialization
                    ? "stdio-initialize-unresponsive"
                    : unresponsiveStdio ? "stdio-unresponsive" : "stdio";
                definition.Arguments = [dllPath, "--transport", stdioMode];
                definition.WorkingDirectory = Path.GetDirectoryName(dllPath);
                definition.Environment = new Dictionary<string, string>
                {
                    ["CREATORFLOW_CONTRACT"] = "configured-value",
                };
                break;

            case "http":
                definition.Transport = McpTransportType.StreamableHttp;
                definition.Url = await StartHttpAsync(dllPath, cancellationToken);
                definition.Headers = new Dictionary<string, string>
                {
                    ["X-Contract"] = "contract-header",
                };
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(transport), transport, "Unknown test transport.");
        }

        return definition;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var process = _process;
        if (process is null) return;

        try
        {
            Kill(process);
            await Task.WhenAll(_stdout, _stderr).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Cleanup continues in finally; diagnostics are only useful for startup failures.
        }
        finally
        {
            try
            {
                Kill(process);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (InvalidOperationException)
            {
                // The process already exited and released its handle.
            }
            finally
            {
                process.Dispose();
                _process = null;
            }
        }
    }

    private async Task<string> StartHttpAsync(string dllPath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(dllPath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(dllPath);
        startInfo.ArgumentList.Add("--transport");
        startInfo.ArgumentList.Add("http");
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:0");

        _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the HTTP MCP fixture.");
        _stdout = PumpOutputAsync(_process.StandardOutput, isReadyOutput: true);
        _stderr = PumpOutputAsync(_process.StandardError, isReadyOutput: false);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            return await _ready.Task.WaitAsync(timeout.Token);
        }
        catch (Exception error)
        {
            await DisposeAsync();
            throw new InvalidOperationException($"HTTP MCP fixture did not become ready. {GetDiagnostics()}", error);
        }
    }

    private async Task PumpOutputAsync(StreamReader reader, bool isReadyOutput)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (isReadyOutput && line.StartsWith("READY http://", StringComparison.Ordinal))
                {
                    _ready.TrySetResult(line["READY ".Length..]);
                    continue;
                }

                lock (_diagnosticsLock)
                {
                    if (_diagnostics.Count == 40) _diagnostics.RemoveAt(0);
                    _diagnostics.Add(line);
                }
            }

            if (isReadyOutput && !_ready.Task.IsCompleted)
                _ready.TrySetException(new InvalidOperationException("The HTTP MCP fixture exited before reporting READY."));
        }
        catch (Exception error)
        {
            if (isReadyOutput) _ready.TrySetException(error);
        }
        finally
        {
            reader.Dispose();
        }
    }

    private string GetDiagnostics()
    {
        lock (_diagnosticsLock) return string.Join(" | ", _diagnostics);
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

    private static string ResolveServerDllPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = directory.Parent?.Name ?? "Debug";
        for (var current = directory; current is not null; current = current.Parent)
        {
            if (!File.Exists(Path.Combine(current.FullName, "CreatorFlow.slnx"))) continue;
            var path = Path.Combine(
                current.FullName,
                "CreatorFlow.McpTestServer",
                "bin",
                configuration,
                "net10.0",
                "CreatorFlow.McpTestServer.dll");
            return File.Exists(path)
                ? path
                : throw new FileNotFoundException("The referenced MCP test server DLL was not built.", path);
        }

        throw new DirectoryNotFoundException("Could not locate the CreatorFlow repository root from the test output directory.");
    }
}

internal sealed class SseOnlyEndpoint : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly TaskCompletionSource<string> _requestLine = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _serve;

    public SseOnlyEndpoint()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/sse";
        _serve = ServeAsync();
    }

    public string Url { get; }

    public Task<string> RequestLineAsync(CancellationToken cancellationToken) =>
        _requestLine.Task.WaitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        try
        {
            await _serve.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // The listener is a test-only resource and has already been stopped.
        }
    }

    private async Task ServeAsync()
    {
        try
        {
            using var client = await _listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync() ?? string.Empty;
            _requestLine.TrySetResult(requestLine);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }

            const string response = "HTTP/1.1 405 Method Not Allowed\r\n" +
                                    "Allow: GET\r\n" +
                                    "Content-Length: 0\r\n" +
                                    "Connection: close\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(bytes);
            await stream.FlushAsync();
        }
        catch (Exception error)
        {
            _requestLine.TrySetException(error);
        }
    }
}
