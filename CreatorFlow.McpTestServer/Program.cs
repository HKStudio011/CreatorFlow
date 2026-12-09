using System.Text.Json;
using CreatorFlow.McpTestServer;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

if (args.Length == 1 && args[0] == "--child")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

if (args.Length >= 1 && args[0] == "--report-args")
{
    Console.WriteLine(JsonSerializer.Serialize(args.Skip(1)));
    return;
}

if (args.Length == 2 && args[0] == "--transport" &&
    args[1] is "stdio" or "stdio-unresponsive" or "stdio-initialize-unresponsive")
{
    var unresponsive = args[1] is "stdio-unresponsive" or "stdio-initialize-unresponsive";
    var nonCooperativeInitialization = args[1] == "stdio-initialize-unresponsive";
    System.Diagnostics.Process? child = null;
    try
    {
        if (unresponsive)
        {
            var childStartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? "dotnet",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            childStartInfo.ArgumentList.Add(typeof(AcceptanceTools).Assembly.Location);
            childStartInfo.ArgumentList.Add("--child");
            child = System.Diagnostics.Process.Start(childStartInfo)
                ?? throw new InvalidOperationException("Could not start the unresponsive child fixture.");
            Environment.SetEnvironmentVariable("CREATORFLOW_TEST_CHILD_PID", child.Id.ToString());
        }

        if (nonCooperativeInitialization)
        {
            var pidFile = Environment.GetEnvironmentVariable("CREATORFLOW_TEST_PID_FILE");
            if (!string.IsNullOrEmpty(pidFile))
                File.WriteAllLines(pidFile, [Environment.ProcessId.ToString(), child!.Id.ToString()]);
            await Task.Delay(Timeout.InfiniteTimeSpan);
            return;
        }

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<AcceptanceTools>();

        await builder.Build().RunAsync();
        if (unresponsive) await Task.Delay(Timeout.InfiniteTimeSpan);
    }
    finally
    {
        if (child is not null)
        {
            try
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // The child exited before fixture cleanup.
            }
            child.Dispose();
        }
    }
    return;
}

if (args.Length >= 2 && args[0] == "--transport" && args[1] == "http")
{
    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.Configure<HostFilteringOptions>(options =>
    {
        options.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"];
        options.AllowEmptyHosts = false;
    });
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddMcpServer()
        .WithHttpTransport(options => options.Stateless = true)
        .WithTools<AcceptanceTools>();

    var app = builder.Build();
    app.UseHostFiltering();
    app.MapMcp("/mcp");
    await app.StartAsync();

    var addresses = app.Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()?.Addresses;
    var address = addresses?.SingleOrDefault() ?? throw new InvalidOperationException("The HTTP test server has no address.");
    Console.WriteLine($"READY {address.TrimEnd('/')}/mcp");
    await Console.Out.FlushAsync();
    await app.WaitForShutdownAsync();
    return;
}

Console.Error.WriteLine("Usage: CreatorFlow.McpTestServer --transport stdio|http");
Environment.ExitCode = 2;
