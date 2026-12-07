using CreatorFlow.McpTestServer;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

if (args.Length == 2 && args[0] == "--transport" && args[1] == "stdio")
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddMcpServer()
        .WithStdioServerTransport()
        .WithTools<AcceptanceTools>();

    await builder.Build().RunAsync();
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
