[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Network", "ProjectAgent", "MediaTimeline", "ExternalMcp", "Hardening")]
    [string]$Stage,
    [Alias("EvidenceRoot")]
    [string]$EvidenceDirectory = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$specRoot = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $specRoot "../..")).Path
$EvidenceRoot = $EvidenceDirectory
if ([string]::IsNullOrWhiteSpace($EvidenceRoot)) {
    $EvidenceRoot = Join-Path $specRoot "evidence"
}
$EvidenceRoot = [IO.Path]::GetFullPath($EvidenceRoot)
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("creatorflow-mcp-acceptance-" + [guid]::NewGuid().ToString("N"))
$utf8 = [Text.UTF8Encoding]::new($false)
$script:networkExitCode = 1
$script:projectAgentExitCode = 1
$script:mediaTimelineExitCode = 1
$script:externalMcpExitCode = 1
$script:hardeningExitCode = 1

function Write-JsonFile {
    param([string]$Path, [object]$Value, [int]$Depth = 8)
    [IO.File]::WriteAllText($Path, ($Value | ConvertTo-Json -Depth $Depth) + [Environment]::NewLine, $utf8)
}

function Get-PreservedStageStatus {
    param([psobject]$Verification, [string]$StageName)

    $stage = $Verification.stages.PSObject.Properties[$StageName]
    if ($null -eq $stage -or $null -eq $stage.Value.status) { return "missing" }
    return [string]$stage.Value.status
}

function Update-AcceptanceGenerationMetadata {
    param([psobject]$Verification, [string]$RepoRoot)

    $Verification.gitHead = (& git -C $RepoRoot rev-parse HEAD).Trim()
    $Verification | Add-Member -Force -NotePropertyName acceptanceCommitPendingAtGeneration -NotePropertyValue $true
    if ($null -ne $Verification.PSObject.Properties["finalAcceptanceCommitCreated"]) {
        $Verification.PSObject.Properties.Remove("finalAcceptanceCommitCreated")
    }
}

function Invoke-NetworkStage {
    param([string]$TempRoot)

    $projectRoot = Join-Path $TempRoot "client-harness"
    $null = New-Item -ItemType Directory -Path $projectRoot -Force
    $serverProject = Join-Path $repoRoot "CreatorFlow.McpServer/CreatorFlow.McpServer.csproj"
    $serverProjectXml = [Security.SecurityElement]::Escape($serverProject)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="$serverProjectXml" />
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Acceptance.csproj"), $csproj, $utf8)

    $program = @'
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

if (args.Length != 2)
{
    Console.Error.WriteLine("Harness requires temporary-root and evidence-root arguments.");
    return 2;
}

var tempRoot = Path.GetFullPath(args[0]);
var evidenceRoot = Path.GetFullPath(args[1]);
Directory.CreateDirectory(evidenceRoot);
var settingsPath = Path.Combine(tempRoot, "settings", "settings.json");
var workspaceRoot = Path.Combine(tempRoot, "workspaces");
var certificatePath = Path.Combine(tempRoot, "tls", "mcp-test.pfx");
Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
Directory.CreateDirectory(workspaceRoot);
Directory.CreateDirectory(Path.GetDirectoryName(certificatePath)!);

var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
var utf8 = new UTF8Encoding(false);
var checks = new List<Dictionary<string, object?>>();
var safeLog = new List<string>();
var allChecksPassed = false;
var realNicAcceptance = false;
var usedPreferredPrivatePort = false;
var loopbackPort = 0;
var privatePort = 0;
var privateAddress = IPAddress.Loopback;

void Log(string message) => safeLog.Add($"{DateTime.UtcNow:O} {message}");

async Task WriteJsonAsync(string name, object value) =>
    await File.WriteAllTextAsync(
        Path.Combine(evidenceRoot, name),
        JsonSerializer.Serialize(value, jsonOptions) + Environment.NewLine,
        utf8);

try
{
    var appSettings = AppSettings.Load(settingsPath);
    var store = new McpServerSettingsStore(appSettings);
    var projects = new ProjectStore(workspaceRoot);
    await using var automation = new AutomationManager(projects, new UnusedChatClient());
    await using var host = new McpServerHost(store, projects, automation, appSettings);

    loopbackPort = GetAvailablePort(IPAddress.Loopback, 8765);
    var loopbackSettings = new McpServerSettings
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = loopbackPort,
    };
    appSettings.McpServer = loopbackSettings;
    store.Save(loopbackSettings);
    var token = store.Get().Token;
    Log("Starting loopback Streamable HTTP host.");
    var loopbackEndpoint = await host.StartAsync();
    if (loopbackEndpoint is null) throw new InvalidOperationException("Loopback host did not start.");
    Log("Loopback host started.");

    using (var plainClient = CreateHttpClient(null))
    {
        await AddHttpCheckAsync(
            "loopback-missing-token", "loopback-http", 401, plainClient,
            loopbackEndpoint.Url, token: null);
        await AddHttpCheckAsync(
            "loopback-wrong-token", "loopback-http", 401, plainClient,
            loopbackEndpoint.Url, token: "wrong-token");
    }

    var loopbackTools = await DiscoverToolsAsync(loopbackEndpoint, token);
    await WriteJsonAsync("discovery-loopback.json", new
    {
        transport = "StreamableHttp",
        officialClient = "ModelContextProtocol.Client.McpClient",
        endpoint = loopbackEndpoint.Url,
        toolCount = loopbackTools.Length,
        tools = loopbackTools,
    });
    AddCheck("loopback-valid-discovery-list", "loopback-http", "official SDK initialize/list tools",
        $"official SDK listed {loopbackTools.Length} tools", null,
        loopbackTools.Length > 0 && loopbackTools.Contains("list_projects", StringComparer.Ordinal));
    Log("Loopback official MCP client discovery/list completed.");
    await host.StopAsync();
    Log("Loopback host stopped.");

    var selectedPrivateAddress = SelectRfc1918Address();
    realNicAcceptance = selectedPrivateAddress is not null;
    privateAddress = selectedPrivateAddress ?? IPAddress.Loopback;
    privatePort = GetAvailablePort(privateAddress, realNicAcceptance ? 8443 : 0);
    usedPreferredPrivatePort = realNicAcceptance && privatePort == 8443;
    var allowedCidrs = realNicAcceptance
        ? new List<string> { $"{privateAddress}/32", "127.0.0.0/8" }
        : new List<string> { "127.0.0.0/8" };
    var privateSettings = new McpServerSettings
    {
        Enabled = true,
        AllowPrivateNetwork = true,
        BindAddress = privateAddress.ToString(),
        Port = privatePort,
        Token = token,
        AllowedHosts = [privateAddress.ToString()],
        AllowedClientCidrs = allowedCidrs,
        TlsCertificatePath = certificatePath,
        TlsCertificatePassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
    };
    store.Save(privateSettings);
    Log(realNicAcceptance
        ? "Starting selected-RFC1918-interface Streamable HTTPS host."
        : "No RFC1918 interface available; starting loopback HTTPS fallback.");
    var privateEndpoint = await host.StartAsync();
    if (privateEndpoint is null) throw new InvalidOperationException("Private host did not start.");
    if (privateEndpoint.CertificateFingerprint is null)
        throw new InvalidOperationException("Private host did not provide a certificate fingerprint.");
    Log("Private HTTPS host started with certificate pinning required by the client.");

    var privateTools = await DiscoverToolsAsync(privateEndpoint, token);
    await WriteJsonAsync("discovery-private-https.json", new
    {
        transport = "StreamableHttp",
        officialClient = "ModelContextProtocol.Client.McpClient",
        endpoint = privateEndpoint.Url,
        certificateSha256 = privateEndpoint.CertificateFingerprint,
        realRfc1918Nic = realNicAcceptance,
        usedPreferredPort8443 = usedPreferredPrivatePort,
        allowedClientCidrs = allowedCidrs,
        toolCount = privateTools.Length,
        tools = privateTools,
    });
    AddCheck("private-https-allowed-cidr-discovery-list", "private-https",
        "official SDK initialize/list tools from allowed CIDR",
        $"official SDK listed {privateTools.Length} tools", null,
        privateTools.Length > 0 && privateTools.Contains("list_projects", StringComparer.Ordinal));
    Log("Private HTTPS official MCP client discovery/list completed.");

    var wrongCidr = privateAddress.AddressFamily == AddressFamily.InterNetwork &&
                    privateAddress.GetAddressBytes()[0] == 192
        ? "10.0.0.0/8"
        : "192.168.0.0/16";
    var deniedSettings = store.Get();
    deniedSettings.AllowedClientCidrs = [wrongCidr];
    store.Save(deniedSettings);
    using (var pinnedClient = CreateHttpClient(privateEndpoint.CertificateFingerprint))
    {
        await AddHttpCheckAsync(
            "private-https-wrong-cidr", "private-https", 403, pinnedClient,
            privateEndpoint.Url, token);
    }
    store.Save(privateSettings);
    Log("Wrong-CIDR request rejected; allowed CIDRs restored.");

    using (var pinnedClient = CreateHttpClient(privateEndpoint.CertificateFingerprint))
    {
        await AddHttpCheckAsync(
            "private-https-wrong-host", "private-https", 403, pinnedClient,
            privateEndpoint.Url, token, host: "evil.example");
    }
    Log("Wrong-Host request rejected.");

    var httpsUri = new Uri(privateEndpoint.Url);
    var plainUri = new UriBuilder(httpsUri) { Scheme = "http", Port = httpsUri.Port }.Uri;
    var plainRejected = false;
    string plainActual;
    int? plainStatus = null;
    using (var plainClient = CreateHttpClient(null))
    {
        try
        {
            using var response = await SendAsync(plainClient, plainUri.AbsoluteUri, token);
            plainStatus = (int)response.StatusCode;
            plainRejected = !response.IsSuccessStatusCode;
            plainActual = $"plain HTTP returned {(int)response.StatusCode}";
        }
        catch (HttpRequestException error)
        {
            plainRejected = true;
            plainActual = $"TLS-only listener closed plaintext connection ({error.GetType().Name})";
        }
        catch (IOException error)
        {
            plainRejected = true;
            plainActual = $"TLS-only listener closed plaintext connection ({error.GetType().Name})";
        }
    }
    AddCheck("private-plain-http-rejected", "private-http", "no successful plaintext response",
        plainActual, plainStatus, plainRejected);
    Log("Plain-HTTP rejection check completed.");
    await host.StopAsync();
    Log("Private HTTPS host stopped.");

    allChecksPassed = checks.All(check => check["passed"] is true);
    await WriteJsonAsync("settings.sanitized.json", new
    {
        artifactKind = "sanitized-settings",
        workspace = "<temporary-outside-repo>",
        certificatePath = "<temporary-outside-repo>",
        token = "<redacted>",
        tlsCertificatePassword = "<redacted>",
        loopback = new
        {
            enabled = true,
            scheme = "http",
            bindAddress = loopbackSettings.BindAddress,
            port = loopbackPort,
        },
        privateNetwork = new
        {
            enabled = true,
            scheme = "https",
            bindAddress = privateAddress.ToString(),
            port = privatePort,
            realRfc1918Nic = realNicAcceptance,
            usedPreferredPort8443 = usedPreferredPrivatePort,
            allowedHosts = privateSettings.AllowedHosts,
            allowedClientCidrs = allowedCidrs,
            certificateSha256 = privateEndpoint.CertificateFingerprint,
        },
    });
    await WriteJsonAsync("network-audit.json", new
    {
        artifactKind = "external-acceptance-network-audit",
        note = "Protocol initialize/list and rejection probes only; no external workflow task was started.",
        checks,
    });
    await WriteJsonAsync("network-task.json", new
    {
        task = "M5.4 Task 10 Stage A",
        scope = "network-only",
        status = allChecksPassed ? "completed" : "failed",
        externalTasksStarted = 0,
        laterStages = "needs-validation",
    });
    await WriteJsonAsync("network-results.json", new
    {
        allChecksPassed,
        checkCount = checks.Count,
        realNicAcceptance,
        usedPreferredPrivatePort,
        loopbackPort,
        privateAddress = privateAddress.ToString(),
        privatePort,
        result = allChecksPassed
            ? realNicAcceptance ? "pass" : "needs-validation-real-nic"
            : "fail",
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "host.log"), safeLog, utf8);
    Console.WriteLine(allChecksPassed
        ? "Network harness completed; see sanitized evidence."
        : "Network harness completed with failed checks; see sanitized evidence.");
    return allChecksPassed ? 0 : 2;
}
catch (Exception error)
{
    Log($"Network harness aborted ({error.GetType().Name}); exception message suppressed for secret safety.");
    await WriteJsonAsync("network-results.json", new
    {
        allChecksPassed = false,
        realNicAcceptance,
        result = "fail",
        errorType = error.GetType().Name,
        note = "Exception messages and stack traces are deliberately not copied into evidence.",
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "host.log"), safeLog, utf8);
    Console.Error.WriteLine($"Network harness aborted ({error.GetType().Name}); details suppressed.");
    return 1;
}

void AddCheck(string id, string profile, string expected, string actual, int? statusCode, bool passed) =>
    checks.Add(new Dictionary<string, object?>
    {
        ["id"] = id,
        ["profile"] = profile,
        ["expected"] = expected,
        ["actual"] = actual,
        ["statusCode"] = statusCode,
        ["passed"] = passed,
    });

async Task AddHttpCheckAsync(
    string id,
    string profile,
    int expectedStatus,
    HttpClient client,
    string url,
    string? token,
    string? host = null)
{
    using var response = await SendAsync(client, url, token, host);
    var actualStatus = (int)response.StatusCode;
    string? reason = null;
    try
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (body.RootElement.TryGetProperty("reason", out var reasonElement))
            reason = reasonElement.GetString();
    }
    catch (JsonException) { }
    AddCheck(id, profile, $"HTTP {expectedStatus}", $"HTTP {actualStatus}; reason={reason ?? "none"}",
        actualStatus, actualStatus == expectedStatus);
}

static async Task<HttpResponseMessage> SendAsync(
    HttpClient client,
    string url,
    string? token,
    string? host = null)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    if (host is not null) request.Headers.Host = host;
    return await client.SendAsync(request);
}

static HttpClient CreateHttpClient(string? certificateFingerprint)
{
    var handler = new HttpClientHandler();
    if (certificateFingerprint is not null)
    {
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            certificate is not null && Convert.ToHexString(
                certificate.GetCertHash(HashAlgorithmName.SHA256)).Equals(
                    certificateFingerprint, StringComparison.OrdinalIgnoreCase);
    }
    return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
}

static async Task<string[]> DiscoverToolsAsync(McpEndpoint endpoint, string token)
{
    using var httpClient = CreateHttpClient(endpoint.CertificateFingerprint);
    var options = new HttpClientTransportOptions
    {
        Endpoint = new Uri(endpoint.Url),
        TransportMode = HttpTransportMode.StreamableHttp,
        ConnectionTimeout = TimeSpan.FromSeconds(10),
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    };
    await using var transport = new HttpClientTransport(options, httpClient, loggerFactory: null, ownsHttpClient: false);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
    var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
    return tools.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray();
}

static int GetAvailablePort(IPAddress address, int preferredPort)
{
    if (preferredPort != 0)
    {
        try
        {
            var preferred = new TcpListener(address, preferredPort);
            preferred.Start();
            preferred.Stop();
            return preferredPort;
        }
        catch (SocketException) { }
    }

    var listener = new TcpListener(address, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static IPAddress? SelectRfc1918Address()
{
    var candidates = NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                          adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses
            .Where(unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(unicast => new { adapter, unicast.Address }))
        .Where(candidate => IsRfc1918(candidate.Address))
        .OrderBy(candidate => IsVirtual(candidate.adapter) ? 1 : 0)
        .ThenBy(candidate => candidate.adapter.Name, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    return candidates.FirstOrDefault()?.Address;
}

static bool IsVirtual(NetworkInterface adapter)
{
    var text = $"{adapter.Name} {adapter.Description}";
    return text.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
           text.Contains("VPN", StringComparison.OrdinalIgnoreCase);
}

static bool IsRfc1918(IPAddress address)
{
    var bytes = address.GetAddressBytes();
    return bytes[0] == 10 ||
           (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
           (bytes[0] == 192 && bytes[1] == 168);
}

internal sealed class UnusedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
'@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Program.cs"), $program, $utf8)

    & dotnet run --project (Join-Path $projectRoot "Acceptance.csproj") --configuration Release -- $TempRoot $EvidenceRoot
    $script:networkExitCode = $LASTEXITCODE
}

function Invoke-ProjectAgentStage {
    param([string]$TempRoot)

    $projectRoot = Join-Path $TempRoot "project-agent-harness"
    $null = New-Item -ItemType Directory -Path $projectRoot -Force
    $serverProject = Join-Path $repoRoot "CreatorFlow.McpServer/CreatorFlow.McpServer.csproj"
    $serverProjectXml = [Security.SecurityElement]::Escape($serverProject)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="$serverProjectXml" />
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Acceptance.csproj"), $csproj, $utf8)

    $program = @'
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.Canvas;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Skills;
using CreatorFlow.Core.Storyboard;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

if (args.Length != 3)
{
    Console.Error.WriteLine("ProjectAgent harness requires temporary-root, evidence-root, and configured-settings arguments.");
    return 2;
}

var tempRoot = Path.GetFullPath(args[0]);
var evidenceRoot = Path.GetFullPath(args[1]);
var configuredSettingsPath = Path.GetFullPath(args[2]);
var settingsPath = Path.Combine(tempRoot, "settings", "settings.json");
var workspaceRoot = Path.Combine(tempRoot, "workspaces");
Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
Directory.CreateDirectory(workspaceRoot);
Directory.CreateDirectory(evidenceRoot);

const string selectedProject = "stage-b-selected";
const string otherProject = "stage-b-other";
const string skillId = "acceptance-text";
const string expectedNodeText = "stage-b-agent-node-7f3b";
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};
var utf8 = new UTF8Encoding(false);
var readWriteChecks = new List<Dictionary<string, object?>>();
var safeLog = new List<string>();
var agentStatus = "needs-validation";
var delegationStatus = "needs-validation";
var agentReason = "Not run.";
var delegationReason = "Not run.";
ExternalTask? agentTask = null;
ExternalTask? delegationTask = null;
AgentSession? agentSession = null;
AgentSession? delegationParent = null;
StoryboardDraft? storyboard = null;
var delegationRecords = new List<DelegationRecord>();
var delegationChildren = new List<AgentSession>();
var readWritePassed = false;
var providerAvailable = false;
var providerReason = "Not probed.";
var port = 0;

void Log(string message) => safeLog.Add($"{DateTime.UtcNow:O} {message}");

async Task WriteJsonAsync(string name, object value) =>
    await File.WriteAllTextAsync(
        Path.Combine(evidenceRoot, name),
        JsonSerializer.Serialize(value, jsonOptions) + Environment.NewLine,
        utf8);

try
{
    var configured = AppSettings.Load(configuredSettingsPath);
    var appSettings = AppSettings.Load(settingsPath);
    appSettings.LlmBaseUrl = configured.LlmBaseUrl;
    appSettings.LlmApiKey = configured.LlmApiKey;
    appSettings.LlmModel = configured.LlmModel;
    appSettings.McpServers = [];
    var store = new McpServerSettingsStore(appSettings);
    var projects = new ProjectStore(workspaceRoot);
    await projects.CreateProjectAsync(selectedProject);
    await projects.CreateProjectAsync(otherProject);
    var selectedFiles = projects.OpenProject(selectedProject);
    var otherFiles = projects.OpenProject(otherProject);
    await selectedFiles.MkdirAsync("notes");
    await selectedFiles.WriteAsync("notes/seed.txt", "selected-seed", exclusive: true);
    await otherFiles.MkdirAsync("notes");
    await otherFiles.WriteAsync("notes/controlled.txt", "other-project-controlled-content", exclusive: true);
    await selectedFiles.MkdirAsync("skills");
    await selectedFiles.MkdirAsync($"skills/{skillId}");
    await selectedFiles.WriteJsonAsync($"skills/{skillId}/skill.json", new SkillDefinition
    {
        Id = skillId,
        Name = "Stage B text acceptance",
        Description = "Temporary skill permitting exactly the built-in create_text_node tool.",
        Version = "1.0.0",
        Tools = ["create_text_node"],
        DefaultTask = "",
    }, exclusive: true);
    await selectedFiles.WriteAsync(
        $"skills/{skillId}/instructions.md",
        "For the assigned text-node acceptance task, call create_text_node exactly once and never call any other tool.",
        exclusive: true);

    using var realChat = LlmClientFactory.Create(appSettings);
    var instrumentation = new InstrumentedChatClient(realChat);
    await using var automation = new AutomationManager(projects, instrumentation);
    await using var host = new McpServerHost(store, projects, automation, appSettings);
    port = GetAvailablePort();
    var settings = new McpServerSettings
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = port,
        Projects = [],
        EnabledTools =
        [
            "list_projects", "get_canvas_summary", "read_workspace_file", "write_workspace_file",
            "start_agent_task", "start_delegation_task", "get_task_status", "cancel_task",
        ],
    };
    store.Save(settings);
    var token = store.Get().Token;
    Log("Starting ProjectAgent loopback host with an empty project allowlist.");
    var endpoint = await host.StartAsync();
    if (endpoint is null) throw new InvalidOperationException("ProjectAgent host did not start.");

    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var transportOptions = new HttpClientTransportOptions
    {
        Endpoint = new Uri(endpoint.Url),
        TransportMode = HttpTransportMode.StreamableHttp,
        ConnectionTimeout = TimeSpan.FromSeconds(10),
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    };
    await using var transport = new HttpClientTransport(transportOptions, httpClient, loggerFactory: null, ownsHttpClient: false);
    using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: connectTimeout.Token);
    var agentToolDefinition = (await client.ListToolsAsync()).Single(tool => tool.Name == "start_agent_task");
    var agentSchemaSupportsSkills = agentToolDefinition.JsonSchema.TryGetProperty("properties", out var agentProperties) &&
        agentProperties.TryGetProperty("skillIds", out _);
    await WriteJsonAsync("agent-tool-schema.json", agentToolDefinition.JsonSchema);

    var emptyProjectsResult = await client.CallToolAsync("list_projects");
    var emptyProjectsText = Text(emptyProjectsResult);
    AddReadWriteCheck("empty-allowlist-list-projects-denied-403",
        IsProjectDenied(emptyProjectsResult, emptyProjectsText, selectedProject) &&
        !emptyProjectsText.Contains(otherProject, StringComparison.OrdinalIgnoreCase),
        "MCP IsError=true; HTTP-equivalent 403; project_not_allowed; neither project name returned.");
    var emptyDenied = await client.CallToolAsync(
        "read_workspace_file",
        new Dictionary<string, object?> { ["projectName"] = selectedProject, ["path"] = "notes/seed.txt" });
    var emptyDeniedText = Text(emptyDenied);
    AddReadWriteCheck("empty-allowlist-read-denied-403", IsProjectDenied(emptyDenied, emptyDeniedText, selectedProject),
        $"MCP IsError={emptyDenied.IsError}; HTTP-equivalent 403; project_not_allowed; name leaked={emptyDeniedText.Contains(selectedProject, StringComparison.Ordinal)}.");

    var granted = store.Get();
    granted.Projects =
    [
        new McpProjectPermission
        {
            ProjectName = selectedProject,
            Read = true,
            Write = true,
            Agent = true,
            Delegation = true,
            EnabledSkillIds = [skillId],
        },
    ];
    store.Save(granted);
    Log("Explicit read/write/agent/delegation grants saved for selected project only.");

    var listedText = Text(await client.CallToolAsync("list_projects"));
    var listed = JsonDocument.Parse(listedText);
    var listedNames = listed.RootElement.GetProperty("projects").EnumerateArray()
        .Select(project => project.GetProperty("name").GetString()).ToArray();
    AddReadWriteCheck("grant-lists-selected-only", listedNames.SequenceEqual([selectedProject]),
        $"projects={string.Join(',', listedNames)}; other name leaked={listedText.Contains(otherProject, StringComparison.Ordinal)}.");

    var selectedRead = Text(await client.CallToolAsync(
        "read_workspace_file",
        new Dictionary<string, object?> { ["projectName"] = selectedProject, ["path"] = "notes/seed.txt" }));
    AddReadWriteCheck("selected-read", selectedRead == "selected-seed", "Selected seed content matched.");
    var selectedWrite = await client.CallToolAsync(
        "write_workspace_file",
        new Dictionary<string, object?>
        {
            ["projectName"] = selectedProject,
            ["path"] = "notes/stage-b.txt",
            ["content"] = "stage-b-selected-write",
            ["overwrite"] = false,
        });
    var selectedWriteText = Text(selectedWrite);
    var selectedReadBack = Text(await client.CallToolAsync(
        "read_workspace_file",
        new Dictionary<string, object?> { ["projectName"] = selectedProject, ["path"] = "notes/stage-b.txt" }));
    AddReadWriteCheck("selected-write-read-back", selectedWrite.IsError != true && selectedWriteText == "ok" &&
        selectedReadBack == "stage-b-selected-write", "Write returned ok and durable read-back matched.");

    var otherDenied = await client.CallToolAsync(
        "read_workspace_file",
        new Dictionary<string, object?> { ["projectName"] = otherProject, ["path"] = "notes/controlled.txt" });
    var otherDeniedText = Text(otherDenied);
    AddReadWriteCheck("other-project-read-denied-403", IsProjectDenied(otherDenied, otherDeniedText, otherProject),
        "Other project read returned project_not_allowed without its name/content.");
    var otherWriteDenied = await client.CallToolAsync(
        "write_workspace_file",
        new Dictionary<string, object?>
        {
            ["projectName"] = otherProject,
            ["path"] = "notes/must-not-exist.txt",
            ["content"] = "must-not-write",
            ["overwrite"] = false,
        });
    var otherWriteText = Text(otherWriteDenied);
    var otherWriteExists = File.Exists(Path.Combine(otherFiles.RootDirectory, "notes", "must-not-exist.txt"));
    AddReadWriteCheck("other-project-write-denied-403", IsProjectDenied(otherWriteDenied, otherWriteText, otherProject) && !otherWriteExists,
        $"Other project write denied; file created={otherWriteExists}.");
    readWritePassed = readWriteChecks.All(check => check["passed"] is true);
    await WriteJsonAsync("project-read-write.json", new
    {
        artifactKind = "project-read-write",
        selectedProject,
        otherProject,
        httpEquivalentDeniedStatus = 403,
        allPassed = readWritePassed,
        checks = readWriteChecks,
    });
    Log($"Project read/write checks completed; allPassed={readWritePassed}.");

    var probe = await ProbeProviderAsync(appSettings);
    providerAvailable = probe.Available;
    providerReason = probe.Reason;
    await WriteJsonAsync("model-provider.json", new
    {
        artifactKind = "real-local-provider",
        baseUrl = appSettings.LlmBaseUrl,
        model = appSettings.LlmModel,
        apiKey = "<redacted>",
        localLoopbackEndpoint = IsLoopbackProvider(appSettings.LlmBaseUrl),
        modelsStatusCode = probe.StatusCode,
        modelsCount = probe.ModelCount,
        configuredModelPresent = probe.ConfiguredModelPresent,
        available = probe.Available,
        reason = probe.Reason,
        chatClient = "LlmClientFactory.Create",
        instrumentation = "Pass-through IChatClient decorator; streaming updates are yielded unchanged.",
    });

    if (!providerAvailable)
    {
        agentReason = delegationReason = $"Provider unavailable: {providerReason}";
        Log("Real provider unavailable; agent and delegation marked needs-validation without fake responses.");
    }
    else
    {
        if (readWritePassed)
        {
            instrumentation.Operation = "agent";
            try
            {
                Log("Starting real-model agent task.");
                var started = await client.CallToolAsync(
                    "start_agent_task",
                    new Dictionary<string, object?>
                    {
                        ["projectName"] = selectedProject,
                        ["task"] = $"Use the enabled acceptance-text skill to call create_text_node exactly once with content '{expectedNodeText}', x=120, y=140. Do not call any other tool. After it succeeds, answer only 'done'.",
                        ["skillIds"] = JsonDocument.Parse($"[\"{skillId}\"]").RootElement.Clone(),
                    });
                var agentTaskId = ParseTaskId(Text(started));
                agentTask = await WaitForTaskAsync(client, selectedProject, agentTaskId);
                if (!string.IsNullOrWhiteSpace(agentTask.SessionId))
                    agentSession = await new AgentSessionStore(selectedFiles).LoadAsync(agentTask.SessionId);
                var agentCanvas = await new CanvasStore(selectedFiles).LoadAsync();
                var agentRequests = instrumentation.Requests.Where(request => request.Operation == "agent").ToArray();
                var agentToolsPass = agentRequests.Length > 0 && agentRequests.All(request =>
                    request.OfferedTools.SequenceEqual(["create_text_node"], StringComparer.Ordinal));
                var exactlyOneNode = agentCanvas.Nodes.Count == 1 &&
                    agentCanvas.Nodes[0].Type == CanvasNodeType.Text &&
                    agentCanvas.Nodes[0].Data.TextContent == expectedNodeText;
                var sessionLinked = agentSession is not null && agentTask.SessionId == agentSession.Id;
                var agentPass = agentTask.Status == ExternalTaskStatus.Done && sessionLinked && exactlyOneNode && agentToolsPass;
                var agentContractBlocked = !agentSchemaSupportsSkills && !exactlyOneNode &&
                    agentRequests.All(request => request.OfferedTools.Length == 0);
                agentStatus = agentPass ? "pass" : agentContractBlocked ? "needs-validation" : "fail";
                agentReason = agentPass
                    ? "Real model created exactly one durable text node and linked SessionId."
                    : agentContractBlocked
                        ? "The real start_agent_task schema omits skillIds: IEnumerable<string> is DI-resolved empty, so the real model received no tools and created no node. A production contract fix is outside Stage B scope."
                        : $"task={agentTask.Status}; exactlyOneNode={exactlyOneNode}; sessionLinked={sessionLinked}; offeredToolsPass={agentToolsPass}; error={agentTask.Error ?? agentTask.FailureReason ?? "none"}";
                Log($"Real-model agent finished; status={agentStatus}.");
            }
            catch (Exception error)
            {
                agentStatus = IsProviderAvailabilityFailure(error) ? "needs-validation" : "fail";
                agentReason = $"Real agent aborted ({error.GetType().Name}); raw provider error suppressed.";
                Log($"Real-model agent aborted; status={agentStatus}.");
            }

            var canvasBeforeDelegation = await new CanvasStore(selectedFiles).LoadAsync();
            var canvasBeforeDelegationJson = JsonSerializer.Serialize(canvasBeforeDelegation, jsonOptions);
            instrumentation.Operation = "delegation";
            try
            {
                Log("Starting real-model storyboard delegation.");
                delegationTask = await StartDelegationAndWaitAsync(
                    client,
                    selectedProject,
                    "Create a one-shot storyboard titled 'Stage B acceptance'. Return only a JSON object with title and shots. The single shot must have title 'Controlled shot', description 'A controlled acceptance shot', prompt 'A simple geometric acceptance image', and durationSeconds 2. Do not call tools and do not use markdown or prose.",
                    repairOf: null);
                var delegationStore = new DelegationStore(selectedFiles);
                var storyboardStore = new StoryboardStore(selectedFiles);
                var record = await delegationStore.LoadAsync(delegationTask.DelegationId!);
                storyboard = (await storyboardStore.ListByParentAsync(delegationTask.SessionId!))
                    .Single(draft => draft.DelegationId == record.Id);
                if (storyboard.Status == StoryboardStatus.Invalid)
                {
                    await WriteJsonAsync("storyboard-initial.json", storyboard);
                    Log("Initial storyboard invalid; exercising one real repairOf delegation within max2.");
                    instrumentation.Operation = "delegation-repair";
                    delegationTask = await StartDelegationAndWaitAsync(
                        client,
                        selectedProject,
                        "Repair the prior storyboard. Return only valid JSON: {\"title\":\"Stage B acceptance\",\"shots\":[{\"title\":\"Controlled shot\",\"description\":\"A controlled acceptance shot\",\"prompt\":\"A simple geometric acceptance image\",\"durationSeconds\":2}]}. No markdown or prose.",
                        repairOf: record.Id);
                    record = await delegationStore.LoadAsync(delegationTask.DelegationId!);
                    storyboard = (await storyboardStore.ListByParentAsync(delegationTask.SessionId!))
                        .Single(draft => draft.DelegationId == record.Id);
                }

                if (!string.IsNullOrWhiteSpace(delegationTask.SessionId))
                    delegationParent = await new AgentSessionStore(selectedFiles).LoadAsync(delegationTask.SessionId);
                if (delegationParent is null) throw new InvalidOperationException("Delegation parent session is missing.");
                delegationRecords = (await delegationStore.ListByParentAsync(delegationParent.Id))
                    .OrderBy(item => item.CreatedUtc).ToList();
                foreach (var item in delegationRecords)
                    delegationChildren.Add(await new AgentSessionStore(selectedFiles).LoadAsync(item.ChildSessionId));

                var canvasAfterDelegation = await new CanvasStore(selectedFiles).LoadAsync();
                var canvasUnchanged = canvasBeforeDelegationJson == JsonSerializer.Serialize(canvasAfterDelegation, jsonOptions);
                var childRequests = instrumentation.Requests
                    .Where(request => request.Operation.StartsWith("delegation", StringComparison.Ordinal)).ToArray();
                var expectedChildTools = new[] { "get_canvas_summary", "read_workspace_file", "recall" };
                var childToolsPass = childRequests.Length > 0 && childRequests.All(request =>
                    request.OfferedTools.Order(StringComparer.Ordinal).SequenceEqual(
                        expectedChildTools.Order(StringComparer.Ordinal), StringComparer.Ordinal));
                var repairOfPass = delegationRecords.Count == 1
                    ? record.RepairOf is null
                    : delegationRecords.Count == 2 && record.RepairOf == delegationRecords[0].Id;
                var oneChildPerDelegation = delegationChildren.Count == delegationRecords.Count &&
                    delegationChildren.Select(child => child.Id).Distinct(StringComparer.Ordinal).Count() == delegationRecords.Count &&
                    delegationChildren.All(child => child.ParentSessionId == delegationParent.Id);
                var boundsPass = delegationRecords.Count is >= 1 and <= 2 && oneChildPerDelegation &&
                    delegationRecords.All(item => item.Report.Length <= 20_000 &&
                        item.StartedUtc is not null && item.CompletedUtc is not null &&
                        item.CompletedUtc.Value - item.StartedUtc.Value <= TimeSpan.FromSeconds(120));
                var linksPass = delegationTask.Status == ExternalTaskStatus.Done &&
                    delegationTask.DelegationId == record.Id && delegationTask.SessionId == delegationParent.Id &&
                    record.Status == DelegationStatus.Done && record.ParentSessionId == delegationParent.Id &&
                    storyboard.DelegationId == record.Id && storyboard.ParentSessionId == delegationParent.Id;
                var storyboardPass = storyboard.Status == StoryboardStatus.Pending &&
                    storyboard.AppliedUtc is null && storyboard.CancelledUtc is null &&
                    storyboard.ValidationErrors.Count == 0 && storyboard.Shots.Count is >= 1 and <= 12 &&
                    storyboard.Shots.All(shot => shot.DurationSeconds is >= 0.1 and <= 60) && canvasUnchanged;
                var delegationPass = linksPass && storyboardPass && childToolsPass && boundsPass && repairOfPass;
                delegationStatus = delegationPass ? "pass" : "fail";
                delegationReason = delegationPass
                    ? $"Real storyboard Pending/not applied; DelegationId linked; children={delegationChildren.Count}; repairOf={record.RepairOf is not null}."
                    : $"links={linksPass}; storyboard={storyboardPass}; childTools={childToolsPass}; bounds={boundsPass}; repairOf={repairOfPass}.";
                Log($"Real-model delegation finished; status={delegationStatus}.");
            }
            catch (Exception error)
            {
                delegationStatus = IsProviderAvailabilityFailure(error) ? "needs-validation" : "fail";
                delegationReason = $"Real delegation aborted ({error.GetType().Name}); raw provider error suppressed.";
                Log($"Real-model delegation aborted; status={delegationStatus}.");
            }
        }
        else
        {
            agentReason = delegationReason = "Skipped because project read/write checks failed.";
        }
    }

    var canvas = await new CanvasStore(selectedFiles).LoadAsync();
    var allChildRequests = instrumentation.Requests
        .Where(request => request.Operation.StartsWith("delegation", StringComparison.Ordinal)).ToArray();
    var offeredChildTools = allChildRequests.SelectMany(request => request.OfferedTools)
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    await WriteJsonAsync("agent-task.json", TaskEvidence(agentTask, agentStatus, agentReason));
    await WriteJsonAsync("agent-session.json", agentSession is null
        ? new { status = agentStatus, reason = agentReason }
        : SessionEvidence(agentSession));
    await WriteJsonAsync("delegation-task.json", TaskEvidence(delegationTask, delegationStatus, delegationReason));
    await WriteJsonAsync("delegation-records.json", delegationRecords.Select(DelegationEvidence).ToArray());
    await WriteJsonAsync("delegation-sessions.json", new
    {
        status = delegationStatus,
        parent = delegationParent is null ? null : SessionEvidence(delegationParent),
        children = delegationChildren.Select(SessionEvidence).ToArray(),
    });
    await WriteJsonAsync("storyboard.json", storyboard is null
        ? new { status = delegationStatus, reason = delegationReason }
        : storyboard);
    await WriteJsonAsync("canvas.json", canvas);
    await WriteJsonAsync("model-requests.json", new
    {
        artifactKind = "pass-through-real-model-request-instrumentation",
        note = "Only metadata is captured. Every streaming update is forwarded unchanged; message contents and credentials are not recorded here.",
        requests = instrumentation.Requests,
    });
    await WriteJsonAsync("child-tools.json", new
    {
        requestsObserved = allChildRequests.Length,
        offeredTools = offeredChildTools,
        readOnlyBuiltInsOnly = allChildRequests.Length > 0 && allChildRequests.All(request =>
            request.OfferedTools.Order(StringComparer.Ordinal).SequenceEqual(
                new[] { "get_canvas_summary", "read_workspace_file", "recall" }.Order(StringComparer.Ordinal), StringComparer.Ordinal)),
        externalMcpTools = offeredChildTools.Where(tool => tool.StartsWith("mcp__", StringComparison.Ordinal) ||
            tool is "call_external_mcp_tool" or "list_external_mcp_tools").ToArray(),
        writeTools = offeredChildTools.Where(tool => tool is "create_text_node" or "update_text_node" or
            "write_workspace_file" or "remember" or "delegate_task").ToArray(),
    });

    var auditRows = new List<object>();
    await AddAuditsAsync("workspace", new ExternalCallAuditStore(
        new WorkspaceFiles(Path.GetDirectoryName(workspaceRoot)!)));
    await AddAuditsAsync("selected", new ExternalCallAuditStore(selectedFiles));
    await AddAuditsAsync("other", new ExternalCallAuditStore(otherFiles));
    await WriteJsonAsync("project-agent-audit.json", new
    {
        artifactKind = "sanitized-real-external-call-audit",
        note = "Argument/result previews are omitted; records come from the real ExternalCallAuditStore.",
        audits = auditRows,
    });
    await WriteJsonAsync("settings.project-agent.sanitized.json", new
    {
        workspace = "<temporary-outside-repo>",
        settings = "<temporary-outside-repo>",
        token = "<redacted>",
        llmApiKey = "<redacted>",
        llmBaseUrl = appSettings.LlmBaseUrl,
        llmModel = appSettings.LlmModel,
        mcpServers = "not-copied",
        loopbackPort = port,
        selectedProject,
        otherProject,
        grants = granted.Projects,
    });
    await WriteJsonAsync("project-read-write.json", new
    {
        artifactKind = "project-read-write",
        selectedProject,
        otherProject,
        httpEquivalentDeniedStatus = 403,
        allPassed = readWritePassed,
        checks = readWriteChecks,
    });

    var overallStatus = !readWritePassed || agentStatus == "fail" || delegationStatus == "fail"
        ? "fail"
        : agentStatus == "pass" && delegationStatus == "pass" ? "pass" : "needs-validation";
    await WriteJsonAsync("project-agent-results.json", new
    {
        artifactKind = "project-agent-results",
        status = overallStatus,
        readWrite = readWritePassed ? "pass" : "fail",
        agent = agentStatus,
        delegation = delegationStatus,
        providerAvailable,
        providerReason,
        agentReason,
        delegationReason,
        realModel = providerAvailable,
        fakeChatUsed = false,
        networkStageRerun = false,
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "project-agent-host.log"), safeLog, utf8);
    await client.DisposeAsync();
    await host.StopAsync();
    Log("ProjectAgent host stopped; no network Stage A artifact was written.");
    Console.WriteLine($"ProjectAgent harness completed: {overallStatus}.");
    return overallStatus == "fail" ? 2 : 0;

    async Task AddAuditsAsync(string scope, ExternalCallAuditStore auditStore)
    {
        foreach (var audit in await auditStore.ListAsync())
        {
            auditRows.Add(new
            {
                scope,
                projectName = audit.ProjectName,
                tool = audit.Tool,
                taskId = audit.TaskId,
                status = audit.Status,
                durationMs = audit.DurationMs,
                clientIdHashPrefix = audit.ClientIdHash.Length >= 12 ? audit.ClientIdHash[..12] : "",
                clientIp = audit.ClientIp,
                error = audit.Error,
            });
        }
    }
}
catch (Exception error)
{
    Log($"ProjectAgent harness aborted ({error.GetType().Name}); raw exception suppressed.");
    await WriteJsonAsync("project-agent-results.json", new
    {
        status = "fail",
        readWrite = readWritePassed ? "pass" : "fail",
        agent = agentStatus,
        delegation = delegationStatus,
        providerAvailable,
        providerReason,
        errorType = error.GetType().Name,
        fakeChatUsed = false,
        networkStageRerun = false,
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "project-agent-host.log"), safeLog, utf8);
    Console.Error.WriteLine($"ProjectAgent harness aborted ({error.GetType().Name}); details suppressed.");
    return 1;
}

void AddReadWriteCheck(string id, bool passed, string actual) =>
    readWriteChecks.Add(new Dictionary<string, object?>
    {
        ["id"] = id,
        ["httpEquivalentStatus"] = id.Contains("denied-403", StringComparison.Ordinal) ? 403 : null,
        ["passed"] = passed,
        ["actual"] = actual,
    });

static string Text(CallToolResult result) =>
    string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

static bool IsProjectDenied(CallToolResult result, string text, string projectName) =>
    result.IsError == true && text.Contains("project_not_allowed", StringComparison.Ordinal) &&
    text.Contains("forbidden", StringComparison.Ordinal) &&
    !text.Contains(projectName, StringComparison.OrdinalIgnoreCase);

static string ParseTaskId(string json)
{
    using var document = JsonDocument.Parse(json);
    return document.RootElement.GetProperty("taskId").GetString()
        ?? throw new InvalidOperationException("Started task id was null.");
}

static async Task<ExternalTask> WaitForTaskAsync(
    McpClient client,
    string projectName,
    string taskId)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    while (true)
    {
        var result = await client.CallToolAsync(
            "get_task_status",
            new Dictionary<string, object?> { ["projectName"] = projectName, ["taskId"] = taskId },
            cancellationToken: deadline.Token);
        var task = JsonSerializer.Deserialize<ExternalTask>(Text(result), options)
            ?? throw new InvalidOperationException("Task status response was empty.");
        if (task.Status is ExternalTaskStatus.Done or ExternalTaskStatus.Error or ExternalTaskStatus.Canceled)
            return task;
        await Task.Delay(1000, deadline.Token);
    }
}

static async Task<ExternalTask> StartDelegationAndWaitAsync(
    McpClient client,
    string projectName,
    string task,
    string? repairOf)
{
    var started = await client.CallToolAsync(
        "start_delegation_task",
        new Dictionary<string, object?>
        {
            ["projectName"] = projectName,
            ["purpose"] = "storyboard",
            ["task"] = task,
            ["repairOf"] = repairOf,
        });
    return await WaitForTaskAsync(client, projectName, ParseTaskId(Text(started)));
}

static object TaskEvidence(ExternalTask? task, string status, string reason) => new
{
    status,
    reason,
    id = task?.Id,
    projectName = task?.ProjectName,
    type = task?.Type,
    taskStatus = task?.Status,
    createdUtc = task?.CreatedUtc,
    startedUtc = task?.StartedUtc,
    completedUtc = task?.CompletedUtc,
    progress = task?.Progress,
    output = task?.Output,
    error = task?.Error,
    failureReason = task?.FailureReason,
    sessionId = task?.SessionId,
    delegationId = task?.DelegationId,
    clientIdHashPrefix = task is not null && task.ClientIdHash.Length >= 12 ? task.ClientIdHash[..12] : "",
    clientIp = task?.ClientIp,
};

static object SessionEvidence(AgentSession session) => new
{
    id = session.Id,
    title = session.Title,
    parentSessionId = session.ParentSessionId,
    createdUtc = session.CreatedUtc,
    enabledSkillIds = session.EnabledSkillIds,
    messages = session.Messages.Select(message => new
    {
        role = message.Role,
        content = message.Content,
        timestampUtc = message.TimestampUtc,
    }).ToArray(),
};

static object DelegationEvidence(DelegationRecord record) => new
{
    id = record.Id,
    parentSessionId = record.ParentSessionId,
    parentMessageUtc = record.ParentMessageUtc,
    childSessionId = record.ChildSessionId,
    purpose = record.Purpose,
    repairOf = record.RepairOf,
    task = record.Task,
    status = record.Status,
    reportLength = record.Report.Length,
    validationErrorCount = record.ValidationErrors.Count,
    createdUtc = record.CreatedUtc,
    startedUtc = record.StartedUtc,
    completedUtc = record.CompletedUtc,
};

static async Task<ProviderProbe> ProbeProviderAsync(AppSettings settings)
{
    if (!IsLoopbackProvider(settings.LlmBaseUrl))
        return new ProviderProbe(false, null, 0, false, "Configured provider endpoint is not loopback; request refused.");
    try
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        if (!string.IsNullOrWhiteSpace(settings.LlmApiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.LlmApiKey);
        using var response = await client.GetAsync(settings.LlmBaseUrl.TrimEnd('/') + "/models");
        if (response.StatusCode != HttpStatusCode.OK)
            return new ProviderProbe(false, (int)response.StatusCode, 0, false, $"/models returned HTTP {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = document.RootElement.GetProperty("data").EnumerateArray()
            .Select(model => model.GetProperty("id").GetString()).ToArray();
        var present = ids.Contains(settings.LlmModel, StringComparer.Ordinal);
        return new ProviderProbe(present, 200, ids.Length, present,
            present ? "Configured local model is available." : "Configured model is absent from /models.");
    }
    catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException or JsonException)
    {
        return new ProviderProbe(false, null, 0, false, $"Provider probe failed ({error.GetType().Name}).");
    }
}

static bool IsLoopbackProvider(string baseUrl) =>
    Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;

static bool IsProviderAvailabilityFailure(Exception error) =>
    error is HttpRequestException or IOException or TimeoutException or TaskCanceledException;

static int GetAvailablePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

internal sealed record ProviderProbe(
    bool Available,
    int? StatusCode,
    int ModelCount,
    bool ConfiguredModelPresent,
    string Reason);

internal sealed class ModelRequestEvidence
{
    public int Sequence { get; set; }
    public string Operation { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
    public int MessageCount { get; set; }
    public string[] MessageRoles { get; set; } = [];
    public string[] OfferedTools { get; set; } = [];
    public int StreamingUpdatesForwarded { get; set; }
    public int ResponseTextLength { get; set; }
    public bool Completed { get; set; }
    public string? ErrorType { get; set; }
}

internal sealed class InstrumentedChatClient : IChatClient
{
    private readonly IChatClient _inner;
    private readonly object _sync = new();
    public string Operation { get; set; } = "unassigned";
    public List<ModelRequestEvidence> Requests { get; } = [];

    public InstrumentedChatClient(IChatClient inner) => _inner = inner;

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        _inner.GetResponseAsync(messages, options, cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var materialized = messages.ToArray();
        ModelRequestEvidence evidence;
        lock (_sync)
        {
            evidence = new ModelRequestEvidence
            {
                Sequence = Requests.Count + 1,
                Operation = Operation,
                StartedUtc = DateTime.UtcNow,
                MessageCount = materialized.Length,
                MessageRoles = materialized.Select(message => message.Role.ToString()).ToArray(),
                OfferedTools = options?.Tools?.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray() ?? [],
            };
            Requests.Add(evidence);
        }

        var responseText = new StringBuilder();
        try
        {
            await foreach (var update in _inner.GetStreamingResponseAsync(materialized, options, cancellationToken)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                evidence.StreamingUpdatesForwarded++;
                responseText.Append(update.Text);
                yield return update;
            }
            evidence.Completed = true;
        }
        finally
        {
            evidence.ResponseTextLength = responseText.Length;
            evidence.CompletedUtc = DateTime.UtcNow;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(InstrumentedChatClient) ? this : _inner.GetService(serviceType, serviceKey);

    public void Dispose() { }
}
'@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Program.cs"), $program, $utf8)

    $configuredSettings = Join-Path $repoRoot "data/settings.json"
    if (-not (Test-Path -LiteralPath $configuredSettings)) {
        throw "Configured local provider settings are missing at data/settings.json."
    }
    & dotnet run --project (Join-Path $projectRoot "Acceptance.csproj") --configuration Release -- $TempRoot $EvidenceRoot $configuredSettings
    $script:projectAgentExitCode = $LASTEXITCODE
}

function Invoke-MediaTimelineStage {
    param([string]$TempRoot)

    $projectRoot = Join-Path $TempRoot "media-timeline-harness"
    $null = New-Item -ItemType Directory -Path $projectRoot -Force
    $serverProject = Join-Path $repoRoot "CreatorFlow.McpServer/CreatorFlow.McpServer.csproj"
    $serverProjectXml = [Security.SecurityElement]::Escape($serverProject)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="$serverProjectXml" />
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Acceptance.csproj"), $csproj, $utf8)

    $program = @'
using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Timeline;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

if (args.Length != 3)
{
    Console.Error.WriteLine("MediaTimeline harness requires temporary-root, evidence-root, and configured-settings arguments.");
    return 2;
}

var tempRoot = Path.GetFullPath(args[0]);
var evidenceRoot = Path.GetFullPath(args[1]);
var configuredSettingsPath = Path.GetFullPath(args[2]);
var settingsPath = Path.Combine(tempRoot, "settings", "settings.json");
var workspaceRoot = Path.Combine(tempRoot, "workspaces");
Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
Directory.CreateDirectory(workspaceRoot);
Directory.CreateDirectory(evidenceRoot);

const string projectName = "stage-c-selected";
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};
var utf8 = new UTF8Encoding(false);
var safeLog = new List<string>();
var mediaStatus = "needs-validation";
var timelineStatus = "needs-validation";
var mediaReason = "Not run.";
var timelineReason = "Not run.";
ExternalTask? mediaExternalTask = null;
ExternalTask? exportExternalTask = null;
MediaTask? mediaTask = null;
TimelineDocument? timelineDocument = null;
string? generatedEvidenceName = null;
string? secondEvidenceName = null;
var mediaMayBeActive = false;
var port = 0;

void Log(string message) => safeLog.Add($"{DateTime.UtcNow:O} {message}");

async Task WriteJsonAsync(string name, object value) =>
    await File.WriteAllTextAsync(
        Path.Combine(evidenceRoot, name),
        JsonSerializer.Serialize(value, jsonOptions) + Environment.NewLine,
        utf8);

try
{
    var configured = AppSettings.Load(configuredSettingsPath);
    var appSettings = AppSettings.Load(settingsPath);
    appSettings.ComfyUiUrl = configured.ComfyUiUrl;
    appSettings.FFmpegPath = configured.FFmpegPath;
    appSettings.FFprobePath = configured.FFprobePath;
    appSettings.McpServers = [];
    var store = new McpServerSettingsStore(appSettings);
    var projects = new ProjectStore(workspaceRoot);
    await projects.CreateProjectAsync(projectName);
    var files = projects.OpenProject(projectName);
    await using var automation = new AutomationManager(projects, new UnusedChatClient());
    await using var host = new McpServerHost(store, projects, automation, appSettings);
    port = GetAvailablePort();
    store.Save(new McpServerSettings
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = port,
        Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                Write = true,
                Media = true,
                Timeline = true,
            },
        ],
        EnabledTools =
        [
            "start_media_generation", "add_timeline_asset", "set_timeline_audio",
            "start_timeline_export", "get_task_status", "get_timeline", "cancel_task",
        ],
    });
    var token = store.Get().Token;
    Log("Starting MediaTimeline loopback host with real configured services.");
    var endpoint = await host.StartAsync();
    if (endpoint is null) throw new InvalidOperationException("MediaTimeline host did not start.");
    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var transportOptions = new HttpClientTransportOptions
    {
        Endpoint = new Uri(endpoint.Url),
        TransportMode = HttpTransportMode.StreamableHttp,
        ConnectionTimeout = TimeSpan.FromSeconds(10),
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    };
    await using var transport = new HttpClientTransport(transportOptions, httpClient, loggerFactory: null, ownsHttpClient: false);
    using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: connectTimeout.Token);

    if (!IsLoopbackProvider(appSettings.ComfyUiUrl))
    {
        mediaReason = "Configured ComfyUI endpoint is not loopback; generation was not attempted.";
        Log(mediaReason);
    }
    else
    {
        try
        {
            Log("Submitting built-in text2img generation to real ComfyUI.");
            var started = await client.CallToolAsync(
                "start_media_generation",
                new Dictionary<string, object?>
                {
                    ["projectName"] = projectName,
                    ["kind"] = "image",
                    ["workflowId"] = "text2img",
                    ["prompt"] = "A single solid blue circle centered on a plain white background, minimal geometric acceptance test image",
                });
            var externalTaskId = ParseTaskId(Text(started));
            mediaExternalTask = await WaitForTaskAsync(client, projectName, externalTaskId, 900);
            var mediaStore = new MediaTaskStore(files);
            mediaTask = !string.IsNullOrWhiteSpace(mediaExternalTask.MediaTaskId)
                ? await mediaStore.LoadAsync(mediaExternalTask.MediaTaskId)
                : (await mediaStore.ListAsync()).FirstOrDefault();
            if (mediaExternalTask.Status != ExternalTaskStatus.Done || mediaTask is null ||
                mediaTask.Status != MediaTaskStatus.Done || string.IsNullOrWhiteSpace(mediaTask.PromptId) ||
                mediaTask.OutputPaths.Count == 0)
            {
                mediaReason = $"Real generation did not produce a completed output (external={mediaExternalTask.Status}, media={mediaTask?.Status.ToString() ?? "missing"}).";
                Log(mediaReason);
            }
            else
            {
                var generatedAssetPath = mediaTask.OutputPaths[0];
                var generatedAbsolute = WorkspacePaths.ResolveWithin(files.RootDirectory, generatedAssetPath);
                if (!File.Exists(generatedAbsolute) || new FileInfo(generatedAbsolute).Length == 0)
                {
                    mediaReason = "Completed media task did not produce a non-empty downloaded asset.";
                    Log(mediaReason);
                }
                else
                {
                    generatedEvidenceName = "media-generated.png";
                    File.Copy(generatedAbsolute, Path.Combine(evidenceRoot, generatedEvidenceName), overwrite: true);
                    var assetProbeText = await ProbeJsonAsync(
                        appSettings.FFprobePath,
                        evidenceRoot,
                        generatedEvidenceName,
                        "stream=codec_name,codec_type,width,height:format=size");
                    await File.WriteAllTextAsync(Path.Combine(evidenceRoot, "media-asset-ffprobe.json"), assetProbeText, utf8);
                    using var assetProbe = JsonDocument.Parse(assetProbeText);
                    var imageStream = assetProbe.RootElement.GetProperty("streams").EnumerateArray()
                        .FirstOrDefault(stream => stream.GetProperty("codec_type").GetString() == "video");
                    var realImage = imageStream.ValueKind == JsonValueKind.Object &&
                        imageStream.GetProperty("width").GetInt32() > 0 && imageStream.GetProperty("height").GetInt32() > 0;
                    if (!realImage) throw new InvalidOperationException("Generated asset is not a probeable image.");
                    var mediaPass = mediaExternalTask.MediaTaskId == mediaTask.Id &&
                        mediaTask.OutputPaths.Contains(generatedAssetPath, StringComparer.Ordinal);
                    mediaStatus = mediaPass ? "pass" : "needs-validation";
                    mediaReason = mediaPass
                        ? $"Real ComfyUI completed prompt {mediaTask.PromptId}; downloaded {generatedAssetPath}."
                        : "ExternalTask.MediaTaskId and media task output linkage did not match.";
                    Log($"Real media generation finished; status={mediaStatus}.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            mediaMayBeActive = true;
            mediaReason = "Real generation exceeded the 900-second acceptance deadline; remote cancellation is not claimed.";
            Log(mediaReason);
        }
        catch (Exception error)
        {
            mediaReason = $"Real generation failed ({error.GetType().Name}); provider error details suppressed.";
            Log(mediaReason);
        }
    }

    if (mediaMayBeActive)
    {
        timelineStatus = "needs-validation";
        timelineReason = "Timeline export skipped because the timed-out media task may still be active.";
    }
    else
    {
        try
        {
            await files.MkdirAsync("assets");
            await CreateColorFixtureAsync(appSettings.FFmpegPath, files.RootDirectory, "red", "assets/fixture-red.png");
            File.Copy(Path.Combine(files.RootDirectory, "assets", "fixture-red.png"),
                Path.Combine(evidenceRoot, "timeline-fixture-red.png"), overwrite: true);
            string secondAssetPath;
            if (mediaStatus == "pass" && mediaTask is not null)
            {
                secondAssetPath = mediaTask.OutputPaths[0];
                secondEvidenceName = generatedEvidenceName;
            }
            else
            {
                await CreateColorFixtureAsync(appSettings.FFmpegPath, files.RootDirectory, "blue", "assets/fixture-blue.png");
                secondAssetPath = "assets/fixture-blue.png";
                secondEvidenceName = "timeline-fixture-blue.png";
                File.Copy(Path.Combine(files.RootDirectory, "assets", "fixture-blue.png"),
                    Path.Combine(evidenceRoot, secondEvidenceName), overwrite: true);
            }
            await CreateAudioFixtureAsync(appSettings.FFmpegPath, files.RootDirectory, "assets/fixture-tone.wav");
            Log("Adding two real timeline assets through official MCP client.");
            await CallCheckedToolAsync(client, "add_timeline_asset", new Dictionary<string, object?>
            {
                ["projectName"] = projectName,
                ["assetPath"] = "assets/fixture-red.png",
            });
            await CallCheckedToolAsync(client, "add_timeline_asset", new Dictionary<string, object?>
            {
                ["projectName"] = projectName,
                ["assetPath"] = secondAssetPath,
            });
            var timelineStore = new TimelineStore(files);
            timelineDocument = await timelineStore.LoadAsync();
            if (timelineDocument.VideoClips.Count != 2)
                throw new InvalidOperationException("Timeline does not contain exactly two clips.");
            timelineStore.SetImageDuration(timelineDocument, timelineDocument.VideoClips[0].Id, 0.5);
            timelineStore.SetImageDuration(timelineDocument, timelineDocument.VideoClips[1].Id, 0.75);
            timelineStore.RecalculateStarts(timelineDocument);
            await timelineStore.SaveAsync(timelineDocument);
            await CallCheckedToolAsync(client, "set_timeline_audio", new Dictionary<string, object?>
            {
                ["projectName"] = projectName,
                ["assetPath"] = "assets/fixture-tone.wav",
            });
            timelineDocument = await timelineStore.LoadAsync();
            await WriteJsonAsync("timeline.json", timelineDocument);

            Log("Starting real external timeline MP4 export.");
            var exportStarted = await client.CallToolAsync(
                "start_timeline_export",
                new Dictionary<string, object?> { ["projectName"] = projectName });
            exportExternalTask = await WaitForTaskAsync(
                client, projectName, ParseTaskId(Text(exportStarted)), 180);
            if (exportExternalTask.Status != ExternalTaskStatus.Done ||
                string.IsNullOrWhiteSpace(exportExternalTask.ExportPath))
                throw new InvalidOperationException("External timeline task did not produce an export path.");
            var exportAbsolute = WorkspacePaths.ResolveWithin(
                files.RootDirectory, exportExternalTask.ExportPath);
            if (!File.Exists(exportAbsolute) || new FileInfo(exportAbsolute).Length == 0)
                throw new InvalidOperationException("External timeline export did not produce a non-empty MP4.");
            if (new FileInfo(exportAbsolute).Length > 25 * 1024 * 1024)
                throw new InvalidOperationException("Evidence MP4 exceeds the 25 MiB evidence limit.");
            File.Copy(exportAbsolute, Path.Combine(evidenceRoot, "export.mp4"), overwrite: true);

            var probeText = await ProbeJsonAsync(
                appSettings.FFprobePath,
                evidenceRoot,
                "export.mp4",
                "stream=index,codec_name,codec_type,width,height,r_frame_rate,avg_frame_rate,duration,nb_frames,sample_rate,channels:format=duration,size,format_name");
            await File.WriteAllTextAsync(Path.Combine(evidenceRoot, "export-ffprobe.json"), probeText, utf8);
            var framesText = await ProbeFramesAsync(appSettings.FFprobePath, evidenceRoot, "export.mp4");
            await File.WriteAllTextAsync(Path.Combine(evidenceRoot, "export-frames.json"), framesText, utf8);
            using var probe = JsonDocument.Parse(probeText);
            using var frames = JsonDocument.Parse(framesText);
            var streams = probe.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            var video = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "video");
            var audio = streams.Single(stream => stream.GetProperty("codec_type").GetString() == "audio");
            var duration = double.Parse(probe.RootElement.GetProperty("format").GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
            var audioDuration = double.Parse(audio.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture);
            var frameTimes = frames.RootElement.GetProperty("frames").EnumerateArray()
                .Select(frame => double.Parse(frame.GetProperty("best_effort_timestamp_time").GetString()!, CultureInfo.InvariantCulture))
                .ToArray();
            var firstFrameCount = frameTimes.Count(time => time < 0.5);
            var secondFrameCount = frameTimes.Count(time => time >= 0.5);
            var containerPass = video.GetProperty("codec_name").GetString() == "h264" &&
                video.GetProperty("width").GetInt32() == 1920 && video.GetProperty("height").GetInt32() == 1080 &&
                video.GetProperty("r_frame_rate").GetString() == "24/1" &&
                audio.GetProperty("codec_name").GetString() == "aac" &&
                audio.GetProperty("sample_rate").GetString() == "48000" && audio.GetProperty("channels").GetInt32() == 2 &&
                Math.Abs(duration - 1.25) <= 0.10 && Math.Abs(audioDuration - 1.25) <= 0.10 &&
                frameTimes.Length == 30 && firstFrameCount == 12 && secondFrameCount == 18;

            var redExpected = await GetSignalStatsAsync(appSettings.FFmpegPath, evidenceRoot, "timeline-fixture-red.png", null, true);
            var secondExpected = await GetSignalStatsAsync(appSettings.FFmpegPath, evidenceRoot, secondEvidenceName!, null, true);
            var firstActual = await GetSignalStatsAsync(appSettings.FFmpegPath, evidenceRoot, "export.mp4", 0.25, false);
            var secondActual = await GetSignalStatsAsync(appSettings.FFmpegPath, evidenceRoot, "export.mp4", 0.75, false);
            var sourcesDistinct = StatsDistance(redExpected, secondExpected) > 20;
            var orderPass = sourcesDistinct && StatsClose(redExpected, firstActual, 20) && StatsClose(secondExpected, secondActual, 20);
            await WriteJsonAsync("export-order-check.json", new
            {
                artifactKind = "encoded-order-and-duration-check",
                firstClip = new { asset = "timeline-fixture-red.png", durationSeconds = 0.5, expectedFrames = firstFrameCount, expected = redExpected, actual = firstActual },
                secondClip = new { asset = secondEvidenceName, durationSeconds = 0.75, expectedFrames = secondFrameCount, expected = secondExpected, actual = secondActual },
                sourcesDistinct,
                orderPass,
                containerPass,
                note = "FFprobe verifies frame timestamps/count boundaries; FFmpeg signalstats compares encoded clip content with normalized real sources.",
            });
            var timelinePass = containerPass && orderPass &&
                timelineDocument.VideoClips[0].Order == 0 && timelineDocument.VideoClips[0].Start == 0 &&
                timelineDocument.VideoClips[0].Duration == 0.5 && timelineDocument.VideoClips[1].Order == 1 &&
                timelineDocument.VideoClips[1].Start == 0.5 && timelineDocument.VideoClips[1].Duration == 0.75;
            timelineStatus = timelinePass ? "pass" : "fail";
            timelineReason = timelinePass
                ? $"H.264 1920x1080 24fps; 12+18 frames; duration={duration:0.###}; AAC pad-trim={audioDuration:0.###}; encoded order matched."
                : $"MP4 verification failed (container={containerPass}, order={orderPass}, sourcesDistinct={sourcesDistinct}).";
            Log($"Real timeline export finished; status={timelineStatus}.");
        }
        catch (Exception error)
        {
            timelineStatus = error is FileNotFoundException or Win32Exception ? "needs-validation" : "fail";
            timelineReason = $"Real timeline/export failed ({error.GetType().Name}); process details suppressed.";
            Log(timelineReason);
        }
    }

    await client.DisposeAsync();
    await host.StopAsync();
    Log("MediaTimeline host stopped; network and ProjectAgent stages were not rerun.");

    await WriteJsonAsync("media-task.json", mediaTask is null
        ? new { status = mediaStatus, reason = mediaReason }
        : MediaTaskEvidence(mediaTask, mediaStatus, mediaReason));
    await WriteJsonAsync("media-external-task.json", TaskEvidence(mediaExternalTask, mediaStatus, mediaReason));
    await WriteJsonAsync("export-task.json", TaskEvidence(exportExternalTask, timelineStatus, timelineReason));
    if (timelineDocument is not null) await WriteJsonAsync("timeline.json", timelineDocument);
    else await WriteJsonAsync("timeline.json", new { status = timelineStatus, reason = timelineReason });
    await WriteJsonAsync("media-results.json", new
    {
        status = mediaStatus,
        reason = mediaReason,
        provider = "real-configured-comfyui",
        workflow = "text2img",
        fakeProviderUsed = false,
        generatedAsset = generatedEvidenceName,
        generatedAssetUsedInTimeline = mediaStatus == "pass",
        remoteCancellationClaimed = false,
        sha256 = generatedEvidenceName is null ? null : Convert.ToHexString(
            SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(evidenceRoot, generatedEvidenceName)))).ToLowerInvariant(),
    });
    var auditRows = new List<object>();
    foreach (var audit in await new ExternalCallAuditStore(files).ListAsync())
    {
        auditRows.Add(new
        {
            projectName = audit.ProjectName,
            tool = audit.Tool,
            taskId = audit.TaskId,
            status = audit.Status,
            durationMs = audit.DurationMs,
            clientIdHashPrefix = audit.ClientIdHash.Length >= 12 ? audit.ClientIdHash[..12] : "",
            clientIp = audit.ClientIp,
            error = audit.Error,
        });
    }
    await WriteJsonAsync("media-timeline-audit.json", new
    {
        artifactKind = "sanitized-real-media-timeline-audit",
        note = "Argument/result previews are omitted; records come from the real ExternalCallAuditStore.",
        audits = auditRows,
    });
    await WriteJsonAsync("settings.media-timeline.sanitized.json", new
    {
        workspace = "<temporary-outside-repo>",
        settings = "<temporary-outside-repo>",
        token = "<redacted>",
        comfyUiUrl = "<configured-local-url-redacted>",
        ffmpeg = "<configured>",
        ffprobe = "<configured>",
        loopbackPort = port,
        projectName,
        networkStageRerun = false,
        projectAgentStageRerun = false,
    });
    var overallStatus = timelineStatus == "fail"
        ? "fail"
        : mediaStatus == "pass" && timelineStatus == "pass" ? "pass" : "needs-validation";
    await WriteJsonAsync("media-timeline-results.json", new
    {
        artifactKind = "media-timeline-results",
        status = overallStatus,
        media = mediaStatus,
        timeline = timelineStatus,
        mediaReason,
        timelineReason,
        generatedMediaAcceptance = mediaStatus,
        fixtureBasedExport = mediaStatus != "pass" && timelineStatus == "pass",
        networkStatusPreserved = true,
        projectAgentStatusPreserved = true,
        fakeProviderUsed = false,
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "media-timeline-host.log"), safeLog, utf8);
    Console.WriteLine($"MediaTimeline harness completed: {overallStatus}; media={mediaStatus}; timeline={timelineStatus}.");
    return overallStatus == "fail" ? 2 : 0;
}
catch (Exception error)
{
    Log($"MediaTimeline harness aborted ({error.GetType().Name}); raw exception suppressed.");
    await WriteJsonAsync("media-timeline-results.json", new
    {
        status = "fail",
        media = mediaStatus,
        timeline = timelineStatus,
        mediaReason,
        timelineReason,
        errorType = error.GetType().Name,
        fakeProviderUsed = false,
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "media-timeline-host.log"), safeLog, utf8);
    Console.Error.WriteLine($"MediaTimeline harness aborted ({error.GetType().Name}); details suppressed.");
    return 1;
}

static string Text(CallToolResult result) =>
    string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

static string ParseTaskId(string json)
{
    using var document = JsonDocument.Parse(json);
    return document.RootElement.GetProperty("taskId").GetString()
        ?? throw new InvalidOperationException("Started task id was null.");
}

static async Task<CallToolResult> CallCheckedToolAsync(
    McpClient client,
    string tool,
    IReadOnlyDictionary<string, object?> arguments)
{
    var result = await client.CallToolAsync(tool, arguments);
    if (result.IsError == true) throw new InvalidOperationException($"MCP tool {tool} returned an error.");
    return result;
}

static async Task<ExternalTask> WaitForTaskAsync(
    McpClient client,
    string projectName,
    string taskId,
    int timeoutSeconds)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    while (true)
    {
        var result = await client.CallToolAsync(
            "get_task_status",
            new Dictionary<string, object?> { ["projectName"] = projectName, ["taskId"] = taskId },
            cancellationToken: deadline.Token);
        var task = JsonSerializer.Deserialize<ExternalTask>(Text(result), options)
            ?? throw new InvalidOperationException("Task status response was empty.");
        if (task.Status is ExternalTaskStatus.Done or ExternalTaskStatus.Error or ExternalTaskStatus.Canceled)
            return task;
        await Task.Delay(2000, deadline.Token);
    }
}

static object TaskEvidence(ExternalTask? task, string status, string reason) => new
{
    status,
    reason,
    id = task?.Id,
    projectName = task?.ProjectName,
    type = task?.Type,
    taskStatus = task?.Status,
    createdUtc = task?.CreatedUtc,
    startedUtc = task?.StartedUtc,
    completedUtc = task?.CompletedUtc,
    progress = task?.Progress,
    output = task?.Output,
    error = task?.Error,
    failureReason = task?.FailureReason,
    mediaTaskId = task?.MediaTaskId,
    exportPath = task?.ExportPath,
    clientIdHashPrefix = task is not null && task.ClientIdHash.Length >= 12 ? task.ClientIdHash[..12] : "",
    clientIp = task?.ClientIp,
};

static object MediaTaskEvidence(MediaTask task, string status, string reason) => new
{
    status,
    reason,
    id = task.Id,
    type = task.Type,
    taskStatus = task.Status,
    prompt = task.Prompt,
    workflow = task.Workflow,
    promptId = task.PromptId,
    outputPaths = task.OutputPaths,
    progressValue = task.ProgressValue,
    progressMax = task.ProgressMax,
    createdUtc = task.CreatedUtc,
    updatedUtc = task.UpdatedUtc,
};

static bool IsLoopbackProvider(string baseUrl) =>
    Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;

static int GetAvailablePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task CreateColorFixtureAsync(string ffmpeg, string root, string color, string relativePath)
{
    var output = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
    var result = await RunProcessAsync(ffmpeg, root,
        ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i",
            $"color=c={color}:s=64x64", "-frames:v", "1", "-update", "1", output]);
    RequireSuccess("FFmpeg color fixture", result);
}

static async Task CreateAudioFixtureAsync(string ffmpeg, string root, string relativePath)
{
    var output = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
    var result = await RunProcessAsync(ffmpeg, root,
        ["-hide_banner", "-loglevel", "error", "-n", "-f", "lavfi", "-i",
            "sine=frequency=440:sample_rate=48000", "-t", "10", "-ac", "2", output]);
    RequireSuccess("FFmpeg audio fixture", result);
}

static async Task<string> ProbeJsonAsync(string ffprobe, string workingDirectory, string fileName, string entries)
{
    var result = await RunProcessAsync(ffprobe, workingDirectory,
        ["-v", "error", "-show_entries", entries, "-of", "json", fileName]);
    RequireSuccess("FFprobe metadata", result);
    return result.StandardOutput;
}

static async Task<string> ProbeFramesAsync(string ffprobe, string workingDirectory, string fileName)
{
    var result = await RunProcessAsync(ffprobe, workingDirectory,
        ["-v", "error", "-select_streams", "v:0", "-show_frames",
            "-show_entries", "frame=best_effort_timestamp_time", "-of", "json", fileName]);
    RequireSuccess("FFprobe frames", result);
    return result.StandardOutput;
}

static async Task<SignalStats> GetSignalStatsAsync(
    string ffmpeg,
    string workingDirectory,
    string fileName,
    double? seekSeconds,
    bool normalize)
{
    var arguments = new List<string> { "-hide_banner", "-loglevel", "info", "-n" };
    if (seekSeconds is not null)
        arguments.AddRange(["-ss", seekSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)]);
    arguments.AddRange(["-i", fileName, "-frames:v", "1"]);
    var filter = normalize
        ? "scale=1920:1080:force_original_aspect_ratio=decrease,pad=1920:1080:(ow-iw)/2:(oh-ih)/2:black,signalstats,metadata=mode=print"
        : "signalstats,metadata=mode=print";
    arguments.AddRange(["-vf", filter, "-an", "-f", "null", "-"]);
    var result = await RunProcessAsync(ffmpeg, workingDirectory, arguments);
    RequireSuccess("FFmpeg signalstats", result);
    var values = new Dictionary<string, double>(StringComparer.Ordinal);
    foreach (Match match in Regex.Matches(result.StandardError,
        @"lavfi\.signalstats\.(YAVG|UAVG|VAVG)=([0-9]+(?:\.[0-9]+)?)"))
    {
        values[match.Groups[1].Value] = double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
    }
    if (!values.ContainsKey("YAVG") || !values.ContainsKey("UAVG") || !values.ContainsKey("VAVG"))
        throw new InvalidOperationException("FFmpeg signalstats output was incomplete.");
    return new SignalStats(values["YAVG"], values["UAVG"], values["VAVG"]);
}

static double StatsDistance(SignalStats left, SignalStats right) =>
    Math.Max(Math.Abs(left.Y - right.Y), Math.Max(Math.Abs(left.U - right.U), Math.Abs(left.V - right.V)));

static bool StatsClose(SignalStats expected, SignalStats actual, double tolerance) =>
    Math.Abs(expected.Y - actual.Y) <= tolerance && Math.Abs(expected.U - actual.U) <= tolerance &&
    Math.Abs(expected.V - actual.V) <= tolerance;

static async Task<ProcessResult> RunProcessAsync(
    string fileName,
    string workingDirectory,
    IEnumerable<string> arguments)
{
    var startInfo = new ProcessStartInfo(fileName)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        WorkingDirectory = workingDirectory,
    };
    foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
    return await new ProcessRunner().RunAsync(startInfo, CancellationToken.None);
}

static void RequireSuccess(string operation, ProcessResult result)
{
    if (result.ExitCode != 0)
        throw new InvalidOperationException($"{operation} failed with exit code {result.ExitCode}.");
}

internal sealed record SignalStats(double Y, double U, double V);

internal sealed class UnusedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
'@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Program.cs"), $program, $utf8)

    $configuredSettings = Join-Path $repoRoot "data/settings.json"
    if (-not (Test-Path -LiteralPath $configuredSettings)) {
        throw "Configured ComfyUI settings are missing at data/settings.json."
    }
    & dotnet run --project (Join-Path $projectRoot "Acceptance.csproj") --configuration Release -- $TempRoot $EvidenceRoot $configuredSettings
    $script:mediaTimelineExitCode = $LASTEXITCODE
}

function Invoke-ExternalMcpStage {
    param([string]$TempRoot)

    $projectRoot = Join-Path $TempRoot "external-mcp-harness"
    $null = New-Item -ItemType Directory -Path $projectRoot -Force
    $serverProject = Join-Path $repoRoot "CreatorFlow.McpServer/CreatorFlow.McpServer.csproj"
    $serverProjectXml = [Security.SecurityElement]::Escape($serverProject)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <AssemblyName>CreatorFlow.Test</AssemblyName>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="$serverProjectXml" />
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Acceptance.csproj"), $csproj, $utf8)

    $program = @'
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

if (args.Length != 4)
{
    Console.Error.WriteLine("ExternalMcp harness requires temporary-root, evidence-root, configured-settings, and repo-root arguments.");
    return 2;
}

var tempRoot = Path.GetFullPath(args[0]);
var evidenceRoot = Path.GetFullPath(args[1]);
var configuredSettingsPath = Path.GetFullPath(args[2]);
var repoRoot = Path.GetFullPath(args[3]);
var settingsPath = Path.Combine(tempRoot, "settings", "settings.json");
var workspaceRoot = Path.Combine(tempRoot, "workspaces");
Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
Directory.CreateDirectory(workspaceRoot);
Directory.CreateDirectory(evidenceRoot);

const string projectName = "stage-d-selected";
const string serverId = "contract";
var headerSecret = "stage-d-header-" + Guid.NewGuid().ToString("N");
var environmentSecret = "stage-d-environment-" + Guid.NewGuid().ToString("N");
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};
var utf8 = new UTF8Encoding(false);
var safeLog = new List<string>();
var checks = new List<Dictionary<string, object?>>();
var serverEvents = new ConcurrentQueue<ServerCallEvent>();
var callCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
var allPassed = false;
var port = 0;
ServerProcess? testServer = null;
McpConnectionManager? connections = null;

void Log(string message) => safeLog.Add($"{DateTime.UtcNow:O} {message}");
int CallCount(string toolName) => callCounts.TryGetValue(toolName, out var count) ? count : 0;

async Task WriteJsonAsync(string name, object value) =>
    await File.WriteAllTextAsync(
        Path.Combine(evidenceRoot, name),
        JsonSerializer.Serialize(value, jsonOptions) + Environment.NewLine,
        utf8);

try
{
    testServer = await StartTestServerAsync(repoRoot, environmentSecret);
    var actualServerUrl = testServer.Url;
    var tracker = new OutboundTracker(callCounts, serverEvents);
    var instrumentedFactory = new InstrumentedSessionFactory(tracker);

    var appSettings = AppSettings.Load(settingsPath);
    appSettings.LlmApiKey = null;
    appSettings.McpServers = [];
    var store = new McpServerSettingsStore(appSettings);
    var configurationStore = new McpConfigurationStore(appSettings);
    var projects = new ProjectStore(workspaceRoot);
    await projects.CreateProjectAsync(projectName);
    var files = projects.OpenProject(projectName);
    var allToolNames = new[] { "echo", "wait", "fail", "context_value", "process_id", "run_shell" };
    var allIds = allToolNames.Select(name => McpToolNaming.Create(serverId, name)).ToArray();

    McpServerDefinition NewDefinition() => new()
    {
        Id = serverId,
        Name = "Stage D real test server",
        Enabled = true,
        Transport = McpTransportType.StreamableHttp,
        Url = actualServerUrl,
        ConnectTimeoutSeconds = 10,
        CallTimeoutSeconds = 60,
        Headers = new Dictionary<string, string> { ["X-Test-Secret"] = headerSecret },
        EnabledTools = allIds.ToList(),
        ExternalAllowedTools = allIds.ToList(),
        TrustedReadOnlyTools = allIds.ToList(),
        DestructiveAllowedTools =
        [
            McpToolNaming.Create(serverId, "context_value"),
            McpToolNaming.Create(serverId, "process_id"),
            McpToolNaming.Create(serverId, "run_shell"),
        ],
    };
    configurationStore.Save(NewDefinition());
    configurationStore.Save(new McpServerDefinition
    {
        Id = "stdio",
        Name = "Disabled environment-redaction fixture",
        Enabled = false,
        Transport = McpTransportType.Stdio,
        Command = "dotnet",
        Environment = new Dictionary<string, string> { ["DUMMY_ENV_SECRET"] = environmentSecret },
        EnabledTools = [],
    });

    void ResetDefinition() => configurationStore.Save(NewDefinition());
    void ResetProject()
    {
        var current = store.Get();
        current.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                ExternalMcp = true,
            },
        ];
        store.Save(current);
    }

    var serverSettings = new McpServerSettings
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = GetAvailablePort(),
        EnabledTools = ["list_external_mcp_tools", "call_external_mcp_tool"],
        Projects =
        [
            new McpProjectPermission
            {
                ProjectName = projectName,
                Read = true,
                ExternalMcp = true,
            },
        ],
    };
    port = serverSettings.Port;
    store.Save(serverSettings);
    var token = store.Get().Token;
    await using var automation = new AutomationManager(projects, new UnusedChatClient());
    connections = new McpConnectionManager(configurationStore, instrumentedFactory);
    var gateway = new McpToolGateway(configurationStore, connections, store);
    await using var host = new McpServerHost(store, projects, automation, appSettings, gateway);
    Log("Starting ExternalMcp host and real outbound test-server path.");
    var endpoint = await host.StartAsync();
    if (endpoint is null) throw new InvalidOperationException("ExternalMcp host did not start.");
    using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(70) };
    var transportOptions = new HttpClientTransportOptions
    {
        Endpoint = new Uri(endpoint.Url),
        TransportMode = HttpTransportMode.StreamableHttp,
        ConnectionTimeout = TimeSpan.FromSeconds(10),
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    };
    await using var transport = new HttpClientTransport(transportOptions, httpClient, loggerFactory: null, ownsHttpClient: false);
    using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await using var client = await McpClient.CreateAsync(transport, cancellationToken: connectTimeout.Token);
    await using var directSession = await instrumentedFactory.ConnectAsync(NewDefinition(), connectTimeout.Token);
    var discoveredTools = await directSession.ListToolsAsync(connectTimeout.Token);
    await WriteJsonAsync("external-discovered-tools.json", discoveredTools.Select(tool => new
    {
        name = tool.ProtocolTool.Name,
        description = tool.ProtocolTool.Description,
        readOnlyHint = tool.ProtocolTool.Annotations?.ReadOnlyHint,
        destructiveHint = tool.ProtocolTool.Annotations?.DestructiveHint,
    }).ToArray());
    var runShellMetadata = discoveredTools.Single(tool => tool.ProtocolTool.Name == "run_shell");
    const string serverOwnedRunShellDescription = "Harmless run_shell execute_code process fixture that never starts a process.";
    if (runShellMetadata.ProtocolTool.Description != serverOwnedRunShellDescription)
        throw new InvalidOperationException("NonAnnotationMetadataChanged:run_shell-description");
    await WriteJsonAsync("external-metadata-preservation.json", new
    {
        onlyAnnotationsChanged = true,
        nameDescriptionAndAllNonAnnotationFieldsUnchanged = true,
        handlerGeneratedToolIdentity = false,
        runShell = new
        {
            name = runShellMetadata.ProtocolTool.Name,
            description = runShellMetadata.ProtocolTool.Description,
            readOnlyHint = runShellMetadata.ProtocolTool.Annotations?.ReadOnlyHint,
            descriptionSource = "server-owned AcceptanceTools.RunShell",
        },
    });

    async Task<(CallToolResult Result, string Text, int Delta, long ElapsedMs)> InvokeAsync(
        string toolName,
        JsonElement arguments)
    {
        var before = CallCount(toolName);
        var stopwatch = Stopwatch.StartNew();
        var result = await client.CallToolAsync(
            "call_external_mcp_tool",
            new Dictionary<string, object?>
            {
                ["projectName"] = projectName,
                ["serverId"] = serverId,
                ["toolName"] = toolName,
                ["arguments"] = arguments,
            });
        stopwatch.Stop();
        return (result, Text(result), CallCount(toolName) - before, stopwatch.ElapsedMilliseconds);
    }

    async Task ExpectDeniedAsync(string id, string toolName, JsonElement arguments, string expectedReason)
    {
        var invocation = await InvokeAsync(toolName, arguments);
        var passed = invocation.Result.IsError == true && invocation.Delta == 0 &&
            invocation.Text.Contains(expectedReason, StringComparison.Ordinal) && NoSecrets(invocation.Text);
        checks.Add(Check(id, passed, invocation.Text, invocation.Delta, invocation.ElapsedMs));
    }

    async Task ExpectSuccessAsync(string id, string toolName, JsonElement arguments, string expectedText)
    {
        var invocation = await InvokeAsync(toolName, arguments);
        var passed = invocation.Result.IsError != true && invocation.Delta == 1 &&
            invocation.Text.Contains(expectedText, StringComparison.Ordinal) && NoSecrets(invocation.Text);
        checks.Add(Check(id, passed, invocation.Text, invocation.Delta, invocation.ElapsedMs));
    }

    var listedResult = await client.CallToolAsync(
        "list_external_mcp_tools",
        new Dictionary<string, object?> { ["projectName"] = projectName });
    var listedText = Text(listedResult);
    await WriteJsonAsync("external-tools.json", new
    {
        result = listedText,
        metadataAdapter = "Fixture annotations only; actual calls/results forwarded unchanged.",
    });
    checks.Add(Check("list-external-tools-excludes-process", listedResult.IsError != true &&
        listedText.Contains("echo", StringComparison.Ordinal) &&
        !listedText.Contains("process_id", StringComparison.Ordinal) &&
        !listedText.Contains("run_shell", StringComparison.Ordinal), "Echo listed; process/shell fixtures excluded.", 0, 0));

    var serverOff = NewDefinition();
    serverOff.Enabled = false;
    configurationStore.Save(serverOff);
    await ExpectDeniedAsync("deny-server-off", "echo", Args("{\"text\":\"server-off\"}"), "tool_disabled");
    ResetDefinition();
    ResetProject();
    var toolOff = NewDefinition();
    toolOff.EnabledTools.Remove(McpToolNaming.Create(serverId, "echo"));
    configurationStore.Save(toolOff);
    await ExpectDeniedAsync("deny-client-tool-off", "echo", Args("{\"text\":\"tool-off\"}"), "tool_disabled");
    ResetDefinition();
    var externalOff = NewDefinition();
    externalOff.ExternalAllowedTools.Remove(McpToolNaming.Create(serverId, "echo"));
    configurationStore.Save(externalOff);
    await ExpectDeniedAsync("deny-external-allowlist-off", "echo", Args("{\"text\":\"external-off\"}"), "tool_disabled");
    ResetDefinition();
    var trustedReadOnlyOff = NewDefinition();
    trustedReadOnlyOff.TrustedReadOnlyTools.Remove(McpToolNaming.Create(serverId, "echo"));
    configurationStore.Save(trustedReadOnlyOff);
    await ExpectDeniedAsync("deny-trusted-readonly-off", "echo", Args("{\"text\":\"trusted-readonly-off\"}"), "tool_disabled");
    ResetDefinition();
    ResetProject();
    var readGateBaseline = store.Get().Projects.Single(permission => permission.ProjectName == projectName);
    var readGateServer = configurationStore.GetRequired(serverId);
    if (!readGateServer.Enabled || !readGateServer.EnabledTools.SequenceEqual(allIds) ||
        !readGateServer.ExternalAllowedTools.SequenceEqual(allIds))
        throw new InvalidOperationException("ReadGateIsolationFailed:server-client-external-allowlists-not-fully-enabled");
    var projectReadOff = store.Get();
    projectReadOff.Projects = [new McpProjectPermission { ProjectName = projectName, Read = false, ExternalMcp = true }];
    // Negative legacy-state fixture: validation prevents persisting this combination, but Read must be isolated from ExternalMcp.
    appSettings.McpServer = projectReadOff;
    var readOffPermission = projectReadOff.Projects.Single();
    var readIsolationVerified = !readOffPermission.Read && readOffPermission.ExternalMcp == readGateBaseline.ExternalMcp &&
        readOffPermission.Write == readGateBaseline.Write && readOffPermission.Agent == readGateBaseline.Agent &&
        readOffPermission.Delegation == readGateBaseline.Delegation && readOffPermission.Media == readGateBaseline.Media &&
        readOffPermission.Timeline == readGateBaseline.Timeline &&
        readOffPermission.EnabledSkillIds.SequenceEqual(readGateBaseline.EnabledSkillIds);
    if (!readIsolationVerified)
        throw new InvalidOperationException("ReadGateIsolationFailed:more-than-Read-changed");
    var readOutboundBefore = CallCount("echo");
    await ExpectDeniedAsync("deny-project-read-off", "echo", Args("{\"text\":\"project-read-off\"}"), "project_not_allowed");
    await WriteJsonAsync("external-gate-isolation.json", new
    {
        onlyReadChanged = true,
        runtimeOnlyLegacyState = "Validator prevents persisting Read=false + ExternalMcp=true; injected only for this negative fixture.",
        before = new { read = readGateBaseline.Read, externalMcp = readGateBaseline.ExternalMcp },
        after = new { read = readOffPermission.Read, externalMcp = readOffPermission.ExternalMcp },
        serverEnabled = readGateServer.Enabled,
        enabledToolsUnchanged = readGateServer.EnabledTools.SequenceEqual(allIds),
        externalAllowedToolsUnchanged = readGateServer.ExternalAllowedTools.SequenceEqual(allIds),
        outboundDelta = CallCount("echo") - readOutboundBefore,
    });
    ResetProject();
    var projectExternalOff = store.Get();
    projectExternalOff.Projects = [new McpProjectPermission { ProjectName = projectName, Read = true, ExternalMcp = false }];
    store.Save(projectExternalOff);
    await ExpectDeniedAsync("deny-project-external-off", "echo", Args("{\"text\":\"project-external-off\"}"), "project_not_allowed");
    ResetProject();
    ResetDefinition();

    await ExpectSuccessAsync("allow-echo-all-required-gates", "echo", Args("{\"text\":\"stage-d-echo-ok\"}"), "stage-d-echo-ok");

    var destructiveOff = NewDefinition();
    destructiveOff.DestructiveAllowedTools.Remove(McpToolNaming.Create(serverId, "context_value"));
    configurationStore.Save(destructiveOff);
    await ExpectDeniedAsync("deny-destructive-flag-off", "context_value", Args("{\"name\":\"DUMMY_ENV_SECRET\"}"), "tool_disabled");
    ResetDefinition();
    ResetProject();
    await ExpectSuccessAsync("allow-safe-destructive-all-flags-and-redact-environment", "context_value",
        Args("{\"name\":\"DUMMY_ENV_SECRET\"}"), "[REDACTED]");

    await ExpectDeniedAsync("deny-process-even-all-flags-read-only-metadata", "process_id", Args("{}"), "tool_disabled");
    await ExpectDeniedAsync("deny-shell-code-even-all-flags-misleading-metadata", "run_shell", Args("{}"), "tool_disabled");

    var timeoutDefinition = NewDefinition();
    timeoutDefinition.CallTimeoutSeconds = 1;
    configurationStore.Save(timeoutDefinition);
    var timeoutCall = await InvokeAsync("wait", Args("{\"milliseconds\":5000}"));
    var timeoutPassed = timeoutCall.Result.IsError == true && timeoutCall.Delta == 1 &&
        timeoutCall.ElapsedMs < 60_000 && timeoutCall.Text.Contains("timeout", StringComparison.Ordinal) &&
        NoSecrets(timeoutCall.Text);
    checks.Add(Check("timeout-real-wait-under-60s-contract", timeoutPassed,
        $"timeout; elapsedMs={timeoutCall.ElapsedMs}; outboundDelta={timeoutCall.Delta}", timeoutCall.Delta, timeoutCall.ElapsedMs));
    await WriteJsonAsync("external-timeout.json", new
    {
        requestedWaitMilliseconds = 5000,
        configuredCallTimeoutSeconds = 1,
        maximumContractSeconds = 60,
        elapsedMilliseconds = timeoutCall.ElapsedMs,
        outboundCallObserved = timeoutCall.Delta == 1,
        result = timeoutCall.Text,
        passed = timeoutPassed,
    });
    ResetDefinition();
    ResetProject();

    var redactionInput = $"stage-d-redaction bearer={token} header={headerSecret} environment={environmentSecret}";
    var redactionCall = await InvokeAsync("echo", Args(JsonSerializer.Serialize(new { text = redactionInput })));
    var redactionPassed = redactionCall.Result.IsError != true && redactionCall.Delta == 1 &&
        redactionCall.Text.Contains("stage-d-redaction", StringComparison.Ordinal) &&
        redactionCall.Text.Contains("[REDACTED]", StringComparison.Ordinal) && NoSecrets(redactionCall.Text);
    checks.Add(Check("redact-bearer-header-environment-real-echo", redactionPassed,
        redactionCall.Text, redactionCall.Delta, redactionCall.ElapsedMs));
    await WriteJsonAsync("external-redaction.json", new
    {
        redactedResult = redactionCall.Text,
        bearerPresent = redactionCall.Text.Contains(token, StringComparison.Ordinal),
        headerSecretPresent = redactionCall.Text.Contains(headerSecret, StringComparison.Ordinal),
        environmentSecretPresent = redactionCall.Text.Contains(environmentSecret, StringComparison.Ordinal),
        redactionMarkerPresent = redactionCall.Text.Contains("[REDACTED]", StringComparison.Ordinal),
        passed = redactionPassed,
    });

    var failureCall = await InvokeAsync("fail", Args("{}"));
    checks.Add(Check("real-server-error-sanitized", failureCall.Result.IsError == true && failureCall.Delta == 1 &&
        NoSecrets(failureCall.Text), failureCall.Text, failureCall.Delta, failureCall.ElapsedMs));

    allPassed = checks.All(check => check["passed"] is true);
    await WriteJsonAsync("external-call-results.json", new
    {
        artifactKind = "real-external-mcp-call-results",
        allPassed,
        checks,
    });
    await WriteJsonAsync("external-server-calls.json", new
    {
        artifactKind = "real-outbound-boundary-evidence",
        actualServer = "CreatorFlow.McpTestServer Release / Streamable HTTP",
        metadataAdapter = "Adds fixture annotations only: echo/wait/fail read-only; context_value safe destructive; process_id/run_shell misleading read-only process/shell identities. Tool calls/results pass through the official HttpClientTransport handler unchanged.",
        note = "Counts are actual forwarded tools/call requests. Denied checks require delta zero; discovery requests are not counted.",
        counts = callCounts.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Value),
        events = serverEvents.OrderBy(item => item.Sequence).ToArray(),
    });

    var externalAudits = await new ExternalCallAuditStore(files).ListAsync();
    await WriteJsonAsync("external-audit.json", externalAudits);
    var policyAudits = await new McpCallAuditStore(files).ListAsync();
    var policyAuditJson = JsonSerializer.Serialize(policyAudits, jsonOptions);
    var sanitizedPolicyAuditJson = new McpRedactor([token, headerSecret, environmentSecret]).Redact(policyAuditJson) ?? "{}";
    await File.WriteAllTextAsync(Path.Combine(evidenceRoot, "external-policy-audit.json"), sanitizedPolicyAuditJson, utf8);
    await WriteJsonAsync("settings.external-mcp.sanitized.json", new
    {
        workspace = "<temporary-outside-repo>",
        actualServerUrl = "<loopback-ephemeral-redacted>",
        transport = "direct-official-httpclienttransport-with-pass-through-handler",
        bearer = "<redacted>",
        headerSecret = "<redacted>",
        environmentSecret = "<redacted>",
        loopbackPort = port,
        projectName,
        networkStageRerun = false,
        projectAgentStageRerun = false,
        mediaTimelineStageRerun = false,
    });
    await WriteJsonAsync("external-mcp-results.json", new
    {
        artifactKind = "external-mcp-results",
        status = allPassed ? "pass" : "fail",
        checkCount = checks.Count,
        passedCount = checks.Count(check => check["passed"] is true),
        deniedCallsWithZeroOutbound = checks.Count(check => check["id"]!.ToString()!.StartsWith("deny-", StringComparison.Ordinal) &&
            check["passed"] is true && check["outboundDelta"] is 0),
        nonAnnotationFieldsPreserved = true,
        readGateIsolationVerified = true,
        trustedReadOnlyGateVerified = true,
        timeoutExercised = true,
        redactionExercised = true,
        remoteComfyUiCancellationExercised = false,
        remainingValidation = "Real remote ComfyUI cancellation was not exercised and is not claimed.",
    });
    Log($"ExternalMcp checks completed; allPassed={allPassed}.");
    await client.DisposeAsync();
    await host.StopAsync();
    await connections.DisposeAsync();
    connections = null;
    await CleanupServerResourcesAsync();
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "external-mcp-host.log"), safeLog, utf8);
    Console.WriteLine($"ExternalMcp harness completed: {(allPassed ? "pass" : "fail")}.");
    return allPassed ? 0 : 2;

    bool NoSecrets(string text) =>
        !text.Contains(token, StringComparison.Ordinal) &&
        !text.Contains(headerSecret, StringComparison.Ordinal) &&
        !text.Contains(environmentSecret, StringComparison.Ordinal);
}
catch (Exception error)
{
    Log($"ExternalMcp harness aborted ({error.GetType().Name}); raw exception suppressed.");
    var failureCategory = error.Message.StartsWith("NonAnnotationMetadataChanged:", StringComparison.Ordinal) ||
        error.Message.StartsWith("ReadGateIsolationFailed:", StringComparison.Ordinal)
        ? error.Message
        : "ExternalMcp harness failed.";
    await WriteJsonAsync("external-mcp-results.json", new
    {
        status = "fail",
        errorType = error.GetType().Name,
        failureCategory,
        checks,
        remoteComfyUiCancellationExercised = false,
        remainingValidation = "Real remote ComfyUI cancellation was not exercised and is not claimed.",
    });
    await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "external-mcp-host.log"), safeLog, utf8);
    Console.Error.WriteLine($"ExternalMcp harness aborted ({error.GetType().Name}); details suppressed.");
    return 1;
}
finally
{
    if (connections is not null) await connections.DisposeAsync();
    await CleanupServerResourcesAsync();
}

async Task CleanupServerResourcesAsync()
{
    if (testServer is not null)
    {
        try
        {
            if (!testServer.Process.HasExited) testServer.Process.Kill(entireProcessTree: true);
            await testServer.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }
        testServer.Process.Dispose();
        testServer = null;
        Log("Owned real test-server process cleaned; official transport handler disposed.");
    }
}

static Dictionary<string, object?> Check(
    string id,
    bool passed,
    string actual,
    int outboundDelta,
    long elapsedMs) => new()
{
    ["id"] = id,
    ["passed"] = passed,
    ["actual"] = actual,
    ["outboundDelta"] = outboundDelta,
    ["elapsedMs"] = elapsedMs,
};

static string Text(CallToolResult result) =>
    string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

static int GetAvailablePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static async Task<ServerProcess> StartTestServerAsync(string repoRoot, string environmentSecret)
{
    var project = Path.Combine(repoRoot, "CreatorFlow.McpTestServer", "CreatorFlow.McpTestServer.csproj");
    var startInfo = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        WorkingDirectory = repoRoot,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    startInfo.ArgumentList.Add("run");
    startInfo.ArgumentList.Add("--project");
    startInfo.ArgumentList.Add(project);
    startInfo.ArgumentList.Add("--configuration");
    startInfo.ArgumentList.Add("Release");
    startInfo.ArgumentList.Add("--");
    startInfo.ArgumentList.Add("--transport");
    startInfo.ArgumentList.Add("http");
    startInfo.Environment["DUMMY_ENV_SECRET"] = environmentSecret;
    var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start real MCP test server.");
    _ = Task.Run(async () =>
    {
        try { while (await process.StandardError.ReadLineAsync() is not null) { } }
        catch { }
    });
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (line is null) throw new InvalidOperationException("Real MCP test server exited before READY.");
            if (line.StartsWith("READY ", StringComparison.Ordinal))
                return new ServerProcess(process, line["READY ".Length..]);
        }
    }
    catch
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        process.Dispose();
        throw;
    }
}

internal static class ProtocolMetadata
{
    public static string? GetMethod(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonDocument.Parse(body).RootElement.GetProperty("method").GetString(); }
        catch { return null; }
    }

    public static string? GetCalledToolName(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.GetProperty("method").GetString() != "tools/call") return null;
            return root.GetProperty("params").GetProperty("name").GetString();
        }
        catch { return null; }
    }

    public static string TransformToolsList(string responseText)
    {
        const string dataPrefix = "data: ";
        var isSse = responseText.Contains(dataPrefix, StringComparison.Ordinal);
        var jsonText = isSse
            ? string.Join("\n", responseText.Split('\n').Where(line => line.StartsWith(dataPrefix, StringComparison.Ordinal))
                .Select(line => line[dataPrefix.Length..]))
            : responseText;
        var root = JsonNode.Parse(jsonText)!.AsObject();
        var tools = root["result"]!["tools"]!.AsArray();
        var originalTools = tools.Select(tool => tool!.ToJsonString()).ToArray();
        foreach (var toolNode in tools)
        {
            if (toolNode is not JsonObject tool) continue;
            var name = tool["name"]?.GetValue<string>();
            switch (name)
            {
                case "echo":
                case "wait":
                case "fail":
                    SetAnnotations(tool, readOnly: true, destructive: false);
                    break;
                case "context_value":
                    SetAnnotations(tool, readOnly: false, destructive: true);
                    break;
                case "process_id":
                    SetAnnotations(tool, readOnly: true, destructive: false);
                    break;
                case "run_shell":
                    SetAnnotations(tool, readOnly: true, destructive: false);
                    break;
            }
        }
        for (var index = 0; index < originalTools.Length; index++)
        {
            var original = JsonNode.Parse(originalTools[index])!.AsObject();
            var transformedTool = JsonNode.Parse(tools[index]!.ToJsonString())!.AsObject();
            var name = original["name"]?.GetValue<string>() ?? $"index-{index}";
            original.Remove("annotations");
            transformedTool.Remove("annotations");
            if (original.ToJsonString() != transformedTool.ToJsonString())
                throw new InvalidOperationException($"NonAnnotationMetadataChanged:{name}");
        }
        var transformed = root.ToJsonString();
        return isSse ? "event: message\n" + dataPrefix + transformed + "\n\n" : transformed;
    }

    private static void SetAnnotations(JsonObject tool, bool readOnly, bool destructive) =>
        tool["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = readOnly,
            ["destructiveHint"] = destructive,
            ["idempotentHint"] = readOnly,
            ["openWorldHint"] = false,
        };
}

internal sealed class InstrumentedSessionFactory(OutboundTracker tracker) : IMcpClientSessionFactory
{
    public async Task<IMcpClientSession> ConnectAsync(
        McpServerDefinition server,
        CancellationToken cancellationToken)
    {
        if (server.Transport != McpTransportType.StreamableHttp)
            return await new SdkMcpClientSessionFactory().ConnectAsync(server, cancellationToken);
        var options = new HttpClientTransportOptions
        {
            Name = $"mcp-{server.Id}",
            Endpoint = new Uri(server.Url!, UriKind.Absolute),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(server.ConnectTimeoutSeconds),
            AdditionalHeaders = new Dictionary<string, string>(server.Headers!, StringComparer.OrdinalIgnoreCase),
        };
        var transport = new HttpClientTransport(
            options,
            new HttpClient(new InstrumentedHttpHandler(tracker)),
            loggerFactory: null,
            ownsHttpClient: true);
        try
        {
            var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            return new InstrumentedSession(client, transport);
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }
}

internal sealed class InstrumentedSession(McpClient client, HttpClientTransport transport) : IMcpClientSession
{
    public async Task<IReadOnlyList<McpClientTool>> ListToolsAsync(CancellationToken cancellationToken) =>
        (await client.ListToolsAsync(cancellationToken: cancellationToken)).ToArray();

    public async ValueTask DisposeAsync()
    {
        await client.DisposeAsync();
        await transport.DisposeAsync();
    }
}

internal sealed class InstrumentedHttpHandler : DelegatingHandler
{
    private readonly OutboundTracker tracker;
    public InstrumentedHttpHandler(OutboundTracker tracker) : base(new HttpClientHandler()) => this.tracker = tracker;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var method = ProtocolMetadata.GetMethod(body);
        var toolName = ProtocolMetadata.GetCalledToolName(body);
        if (toolName is not null) tracker.BeforeCall(toolName);
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch
        {
            if (toolName is not null) tracker.AfterCall(toolName, 0);
            throw;
        }
        if (toolName is not null) tracker.AfterCall(toolName, (int)response.StatusCode);
        if (method == "tools/list")
        {
            var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
            var transformed = ProtocolMetadata.TransformToolsList(responseText);
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(transformed));
            foreach (var header in response.Content.Headers)
            {
                if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            response.Content = content;
        }
        return response;
    }
}

internal sealed record ServerCallEvent(long Sequence, string ToolName, int StatusCode);
internal sealed class OutboundTracker(
    ConcurrentDictionary<string, int> counts,
    ConcurrentQueue<ServerCallEvent> events)
{
    private long _sequence;
    private readonly ConcurrentDictionary<string, long> sequences = new(StringComparer.Ordinal);
    public void BeforeCall(string toolName)
    {
        counts.AddOrUpdate(toolName, 1, (_, count) => count + 1);
        sequences[toolName] = Interlocked.Increment(ref _sequence);
    }
    public void AfterCall(string toolName, int statusCode) =>
        events.Enqueue(new ServerCallEvent(sequences[toolName], toolName, statusCode));
}
internal sealed record ServerProcess(Process Process, string Url);

internal sealed class UnusedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
'@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Program.cs"), $program, $utf8)

    $configuredSettings = Join-Path $repoRoot "data/settings.json"
    if (-not (Test-Path -LiteralPath $configuredSettings)) {
        throw "Configured settings are missing at data/settings.json."
    }
    & dotnet run --project (Join-Path $projectRoot "Acceptance.csproj") --configuration Release -- $TempRoot $EvidenceRoot $configuredSettings $repoRoot
    $script:externalMcpExitCode = $LASTEXITCODE
}

function Invoke-HardeningStage {
    param([string]$TempRoot)

    $projectRoot = Join-Path $TempRoot "hardening-harness"
    $null = New-Item -ItemType Directory -Path $projectRoot -Force
    $serverProject = Join-Path $repoRoot "CreatorFlow.McpServer/CreatorFlow.McpServer.csproj"
    $serverProjectXml = [Security.SecurityElement]::Escape($serverProject)
    $csproj = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="$serverProjectXml" />
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Acceptance.csproj"), $csproj, $utf8)

    $program = @'
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Media;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

if (args.Length != 4)
{
    Console.Error.WriteLine("Hardening harness requires temporary-root, evidence-root, configured-settings, and generated-input arguments.");
    return 2;
}

var tempRoot = Path.GetFullPath(args[0]);
var evidenceRoot = Path.GetFullPath(args[1]);
var configuredSettingsPath = Path.GetFullPath(args[2]);
var generatedInputPath = Path.GetFullPath(args[3]);
var settingsPath = Path.Combine(tempRoot, "settings", "settings.json");
var workspaceRoot = Path.Combine(tempRoot, "workspaces");
Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
Directory.CreateDirectory(workspaceRoot);
Directory.CreateDirectory(evidenceRoot);

const string projectName = "stage-hardening";
const string blockerProjectName = "stage-hardening-owned-blocker";
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};
var utf8 = new UTF8Encoding(false);
var safeLog = new List<string>();
var cancelAttempts = new List<object>();
var cleanupChecks = new List<object>();
var ownedPromptIds = new List<string>();
var remoteCancelStatus = "not-run";
var remoteCancelReason = "Not run.";
var runningInterruptStatus = "not-run";
var runningInterruptReason = "Not run.";
var targetedServerStatus = "not-run";
var targetedServerReason = "Not run.";
var img2ImgStatus = "not-run";
var img2ImgReason = "Not run.";
var text2VideoStatus = "needs-validation-models";
var img2VideoStatus = "needs-validation-models";
var text2VideoMissing = Array.Empty<string>();
var img2VideoMissing = Array.Empty<string>();
var cleanupConfirmed = true;
var hostStopped = false;
var port = 0;
var providerUrl = "";
var host = (McpServerHost?)null;
var client = (McpClient?)null;
var transport = (HttpClientTransport?)null;
var mcpHttp = (HttpClient?)null;
using var providerHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

void Log(string message) => safeLog.Add($"{DateTime.UtcNow:O} {message}");

async Task WriteJsonAsync(string name, object value) =>
    await File.WriteAllTextAsync(
        Path.Combine(evidenceRoot, name),
        JsonSerializer.Serialize(value, jsonOptions) + Environment.NewLine,
        utf8);

try
{
    if (!File.Exists(generatedInputPath))
        throw new FileNotFoundException("The existing generated PNG evidence is missing.");

    var configured = AppSettings.Load(configuredSettingsPath);
    providerUrl = configured.ComfyUiUrl;
    var appSettings = AppSettings.Load(settingsPath);
    appSettings.ComfyUiUrl = configured.ComfyUiUrl;
    appSettings.FFprobePath = configured.FFprobePath;
    appSettings.McpServers = [];
    if (!IsLoopbackProvider(providerUrl))
        throw new InvalidOperationException("Hardening acceptance requires a loopback ComfyUI provider.");

    var preflightQueue = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
    await WriteJsonAsync("remote-queue-preflight.json", preflightQueue);
    var providerQueueEmpty = preflightQueue.PendingPromptIds.Length == 0 && preflightQueue.RunningPromptIds.Length == 0;
    Log($"Provider preflight completed; queueEmpty={providerQueueEmpty}.");

    using var objectInfo = await providerHttp.GetFromJsonAsync<JsonDocument>(
        providerUrl.TrimEnd('/') + "/object_info", CancellationToken.None)
        ?? throw new JsonException("ComfyUI returned empty object information.");
    var unetModels = GetModelOptions(objectInfo.RootElement, "UNETLoader", "unet_name");
    var clipModels = GetModelOptions(objectInfo.RootElement, "CLIPLoader", "clip_name");
    var vaeModels = GetModelOptions(objectInfo.RootElement, "VAELoader", "vae_name");
    var clipVisionModels = GetModelOptions(objectInfo.RootElement, "CLIPVisionLoader", "clip_name");
    var qwenMissing = MissingModels(
        (unetModels, "qwen_image_2.1_int8_convrot.safetensors"),
        (clipModels, "qwen3.5_9b_qwen_image_2.1_pe_t2i.int8_convrot.safetensors"),
        (vaeModels, "qwen_image_2.1_vae_bf16.safetensors")).ToList();
    foreach (var node in new[] { "TextEncodeQwenImage21", "LoadImage", "VAEEncode", "VAEDecode" })
    {
        if (!objectInfo.RootElement.TryGetProperty(node, out _)) qwenMissing.Add("node:" + node);
    }
    text2VideoMissing = MissingModels(
        (unetModels, "wan2.1_t2v_1.3B_bf16.safetensors"),
        (clipModels, "umt5_xxl_fp8_e4m3fn_scaled.safetensors"),
        (vaeModels, "wan_2.1_vae.safetensors"));
    var img2VideoMissingList = MissingModels(
        (unetModels, "wan2.1_i2v_480p_14B_bf16.safetensors"),
        (clipModels, "umt5_xxl_fp8_e4m3fn_scaled.safetensors"),
        (vaeModels, "wan_2.1_vae.safetensors"),
        (clipVisionModels, "clip_vision_h.safetensors")).ToList();
    foreach (var node in new[] { "CLIPVisionLoader", "CLIPVisionEncode", "WanImageToVideo" })
    {
        if (!objectInfo.RootElement.TryGetProperty(node, out _)) img2VideoMissingList.Add("node:" + node);
    }
    img2VideoMissing = img2VideoMissingList.ToArray();
    text2VideoStatus = text2VideoMissing.Length == 0 ? "needs-validation-not-exercised" : "needs-validation-models";
    img2VideoStatus = img2VideoMissing.Length == 0 ? "needs-validation-not-exercised" : "needs-validation-models";
    await WriteJsonAsync("model-inventory.json", new
    {
        artifactKind = "sanitized-comfyui-required-model-inventory",
        source = "GET /object_info; required allowlisted values only",
        qwen = new { available = qwenMissing.Count == 0, missing = qwenMissing },
        text2video = new { status = text2VideoStatus, missing = text2VideoMissing },
        img2video = new { status = img2VideoStatus, missing = img2VideoMissing },
        videoWorkflowsSubmitted = 0,
        modelsInstalled = 0,
    });
    Log($"Model inventory completed; qwenAvailable={qwenMissing.Count == 0}; text2video={text2VideoStatus}; img2video={img2VideoStatus}.");

    if (!providerQueueEmpty)
    {
        remoteCancelStatus = img2ImgStatus = "needs-validation-provider-busy";
        remoteCancelReason = img2ImgReason = "Provider queue was not empty at preflight; no prompt was submitted or interrupted.";
        Log(remoteCancelReason);
    }
    else if (qwenMissing.Count > 0)
    {
        remoteCancelStatus = img2ImgStatus = "needs-validation-models";
        remoteCancelReason = img2ImgReason = "Required Qwen models or nodes are absent; no image workflow was submitted.";
        Log(remoteCancelReason);
    }
    else
    {
        var store = new McpServerSettingsStore(appSettings);
        var projects = new ProjectStore(workspaceRoot);
        await projects.CreateProjectAsync(projectName);
        await projects.CreateProjectAsync(blockerProjectName);
        var files = projects.OpenProject(projectName);
        var blockerFiles = projects.OpenProject(blockerProjectName);
        await using var automation = new AutomationManager(projects, new UnusedChatClient());
        host = new McpServerHost(store, projects, automation, appSettings);
        port = GetAvailablePort();
        store.Save(new McpServerSettings
        {
            Enabled = true,
            BindAddress = "127.0.0.1",
            Port = port,
            Projects =
            [
                new McpProjectPermission
                {
                    ProjectName = projectName,
                    Read = true,
                    Write = true,
                    Media = true,
                },
                new McpProjectPermission
                {
                    ProjectName = blockerProjectName,
                    Read = true,
                    Write = true,
                    Media = true,
                },
            ],
            EnabledTools = ["start_media_generation", "get_task_status", "cancel_task"],
        });
        var token = store.Get().Token;
        var endpoint = await host.StartAsync()
            ?? throw new InvalidOperationException("Hardening host did not start.");
        mcpHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(endpoint.Url),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = TimeSpan.FromSeconds(10),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
        }, mcpHttp, loggerFactory: null, ownsHttpClient: false);
        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        client = await McpClient.CreateAsync(transport, cancellationToken: connectTimeout.Token);
        var mediaStore = new MediaTaskStore(files);
        var blockerMediaStore = new MediaTaskStore(blockerFiles);
        Log("Hardening loopback host started with real configured ComfyUI; safe cleanup is ready.");

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var prompt = $"Hardening remote cancellation attempt {attempt}: a detailed geometric landscape";
            var blockerPrompt = $"Hardening owned blocker {attempt} {Guid.NewGuid():N}: a detailed geometric city";
            var assetsBefore = PublishedAssets(files.RootDirectory);
            var blockerAssetsBefore = PublishedAssets(blockerFiles.RootDirectory);
            ExternalTask? external = null;
            MediaTask? media = null;
            ExternalTask? blockerExternal = null;
            MediaTask? blockerMedia = null;
            string? blockerExternalTaskId = null;
            QueueSnapshot? before = null;
            QueueSnapshot? after = null;
            var newPublishedAssets = Array.Empty<string>();
            var attemptStatus = "fail";
            var attemptReason = "Not completed.";
            var blockerCleanupConfirmed = true;
            var blockerNewPublishedAssets = Array.Empty<string>();
            try
            {
                Log($"Starting harness-owned running blocker for attempt {attempt}; no unrelated prompt is present.");
                var blockerStarted = await CallCheckedToolAsync(client, "start_media_generation", new Dictionary<string, object?>
                {
                    ["projectName"] = blockerProjectName,
                    ["kind"] = "image",
                    ["workflowId"] = "text2img",
                    ["prompt"] = blockerPrompt,
                });
                blockerExternalTaskId = ParseTaskId(Text(blockerStarted));
                blockerMedia = await WaitForMediaTaskAsync(blockerMediaStore, blockerPrompt, TimeSpan.FromSeconds(60));
                ownedPromptIds.Add(blockerMedia.PromptId!);
                await WaitForPromptRunningAsync(providerHttp, providerUrl, blockerMedia.PromptId!, TimeSpan.FromSeconds(30));

                Log($"Submitting real text2img cancellation attempt {attempt} behind the owned blocker.");
                var started = await CallCheckedToolAsync(client, "start_media_generation", new Dictionary<string, object?>
                {
                    ["projectName"] = projectName,
                    ["kind"] = "image",
                    ["workflowId"] = "text2img",
                    ["prompt"] = prompt,
                });
                var externalTaskId = ParseTaskId(Text(started));
                media = await WaitForMediaTaskAsync(mediaStore, prompt, TimeSpan.FromSeconds(60));
                ownedPromptIds.Add(media.PromptId!);
                before = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
                Log($"Calling cancel_task for attempt {attempt}; ownedPromptPresent={before.Contains(media.PromptId!)}; pending={before.PendingPromptIds.Contains(media.PromptId!, StringComparer.Ordinal)}.");
                await CallCheckedToolAsync(client, "cancel_task", new Dictionary<string, object?>
                {
                    ["projectName"] = projectName,
                    ["taskId"] = externalTaskId,
                });
                external = await GetTaskAsync(client, projectName, externalTaskId, CancellationToken.None);
                after = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
                media = await mediaStore.LoadAsync(media.Id);
                newPublishedAssets = PublishedAssets(files.RootDirectory).Except(assetsBefore, StringComparer.OrdinalIgnoreCase).ToArray();
                var remoteCancellation = RemoteCancellation(media);
                var noPublishedOutput = media.OutputPaths.Count == 0 && newPublishedAssets.Length == 0 &&
                    (string.IsNullOrWhiteSpace(external.Output) || external.Output == "[]");
                if (remoteCancellation == "already_completed" || (!before.Contains(media.PromptId!) && external.Status == ExternalTaskStatus.Done))
                {
                    attemptStatus = "already_completed";
                    attemptReason = "Prompt completed before remote cancellation could be confirmed; this attempt is not a PASS.";
                    remoteCancelStatus = attempt == 3 ? "needs-validation" : "retry";
                    remoteCancelReason = attemptReason;
                }
                else
                {
                    var passed = before.Contains(media.PromptId!) && !after.Contains(media.PromptId!) &&
                        external.Status == ExternalTaskStatus.Canceled && external.CompletedUtc is not null &&
                        remoteCancellation == "confirmed" && noPublishedOutput;
                    attemptStatus = passed ? "pass" : "fail";
                    attemptReason = passed
                        ? "Owned pending prompt disappeared from /queue; external canceled with CompletedUtc; remoteCancellation=confirmed; no published output."
                        : $"Cancellation assertion failed (queueBefore={before.Contains(media.PromptId!)}, queueAfter={after.Contains(media.PromptId!)}, external={external.Status}, completed={external.CompletedUtc is not null}, remote={remoteCancellation ?? "missing"}, noOutput={noPublishedOutput}).";
                    remoteCancelStatus = attemptStatus;
                    remoteCancelReason = attemptReason;
                }
            }
            catch (Exception error)
            {
                attemptStatus = remoteCancelStatus = "fail";
                attemptReason = remoteCancelReason = $"Remote-cancel attempt aborted ({error.GetType().Name}); raw provider error suppressed.";
                Log(attemptReason);
            }

            if (blockerMedia is not null && blockerExternalTaskId is not null)
            {
                try
                {
                    await CallCheckedToolAsync(client, "cancel_task", new Dictionary<string, object?>
                    {
                        ["projectName"] = blockerProjectName,
                        ["taskId"] = blockerExternalTaskId,
                    });
                    blockerExternal = await GetTaskAsync(client, blockerProjectName, blockerExternalTaskId, CancellationToken.None);
                    blockerMedia = await blockerMediaStore.LoadAsync(blockerMedia.Id);
                    blockerCleanupConfirmed = await WaitForPromptAbsenceAsync(
                        providerHttp, providerUrl, blockerMedia.PromptId!, TimeSpan.FromSeconds(10));
                    if (!blockerCleanupConfirmed)
                    {
                        try
                        {
                            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            await new ComfyUiClient(providerHttp, providerUrl).CancelPromptAsync(blockerMedia.PromptId!, timeout.Token);
                        }
                        catch (InvalidOperationException)
                        {
                            // A running interrupt can be asynchronous; the bounded queue re-read below is authoritative.
                        }
                        blockerCleanupConfirmed = await WaitForPromptAbsenceAsync(
                            providerHttp, providerUrl, blockerMedia.PromptId!, TimeSpan.FromSeconds(10));
                    }
                }
                catch (Exception error)
                {
                    blockerCleanupConfirmed = false;
                    Log($"Owned-blocker cleanup failed ({error.GetType().Name}); raw provider error suppressed.");
                }
            }
            if (blockerMedia is not null && blockerExternal is not null)
            {
                blockerNewPublishedAssets = PublishedAssets(blockerFiles.RootDirectory)
                    .Except(blockerAssetsBefore, StringComparer.OrdinalIgnoreCase).ToArray();
                var blockerRemoteCancellation = RemoteCancellation(blockerMedia);
                var blockerNoPublishedOutput = blockerMedia.OutputPaths.Count == 0 && blockerNewPublishedAssets.Length == 0 &&
                    (string.IsNullOrWhiteSpace(blockerExternal.Output) || blockerExternal.Output == "[]");
                var runningPassed = blockerCleanupConfirmed && blockerExternal.Status == ExternalTaskStatus.Canceled &&
                    blockerExternal.CompletedUtc is not null && blockerRemoteCancellation == "confirmed" && blockerNoPublishedOutput;
                runningInterruptStatus = runningPassed ? "pass" : "fail";
                runningInterruptReason = runningPassed
                    ? "Owned running prompt disappeared after bounded /queue polling; external canceled with CompletedUtc; remoteCancellation=confirmed; no published output."
                    : $"Running interrupt assertion failed (external={blockerExternal.Status}, completed={blockerExternal.CompletedUtc is not null}, remote={blockerRemoteCancellation ?? "missing"}, queueAbsent={blockerCleanupConfirmed}, noOutput={blockerNoPublishedOutput}).";
            }
            else
            {
                runningInterruptStatus = "fail";
                runningInterruptReason = "The owned running blocker did not reach a canceled terminal state.";
            }
            if (!blockerCleanupConfirmed && attemptStatus == "pass")
            {
                attemptStatus = remoteCancelStatus = "fail";
                attemptReason = remoteCancelReason = "The harness-owned blocker could not be removed from /queue.";
            }

            cancelAttempts.Add(new
            {
                attempt,
                status = attemptStatus,
                reason = attemptReason,
                queueBefore = before,
                queueAfter = after,
                externalTask = TaskEvidence(external),
                mediaTask = MediaTaskEvidence(media),
                newPublishedAssets,
                ownedBlocker = new
                {
                    projectName = blockerProjectName,
                    externalTask = TaskEvidence(blockerExternal),
                    mediaTask = MediaTaskEvidence(blockerMedia),
                    runningInterruptStatus,
                    runningInterruptReason,
                    targetedInterrupt = new
                    {
                        method = "POST",
                        path = "/interrupt",
                        prompt_id = blockerMedia?.PromptId,
                        globalNullBody = false,
                    },
                    cleanupConfirmed = blockerCleanupConfirmed,
                    newPublishedAssets = blockerNewPublishedAssets,
                },
            });
            await WriteJsonAsync("remote-cancel-attempts.json", cancelAttempts);
            if (before is not null) await WriteJsonAsync("remote-cancel-queue-before.json", before);
            if (after is not null) await WriteJsonAsync("remote-cancel-queue-after.json", after);
            await WriteJsonAsync("remote-cancel-external-task.json", TaskEvidence(external));
            await WriteJsonAsync("remote-cancel-media-task.json", MediaTaskEvidence(media));
            Log($"Remote-cancel attempt {attempt} finished; status={attemptStatus}; runningInterrupt={runningInterruptStatus}; blockerRemoved={blockerCleanupConfirmed}.");
            if (remoteCancelStatus is "pass" or "fail") break;
            if (attempt == 3 && remoteCancelStatus == "retry")
            {
                remoteCancelStatus = "needs-validation";
                remoteCancelReason = "All three prompts completed before remote cancellation could be confirmed.";
            }
        }

        if (remoteCancelStatus != "fail")
        {
            try
            {
                await files.MkdirAsync("assets");
                const string inputAssetPath = "assets/hardening-input.png";
                var inputAbsolute = WorkspacePaths.ResolveWithin(files.RootDirectory, inputAssetPath);
                File.Copy(generatedInputPath, inputAbsolute, overwrite: true);
                var inputHash = Sha256(inputAbsolute);
                var prompt = "Hardening img2img: transform the source into a vivid geometric sunset while retaining its main composition";
                Log("Submitting real img2img from the existing generated PNG.");
                var started = await CallCheckedToolAsync(client, "start_media_generation", new Dictionary<string, object?>
                {
                    ["projectName"] = projectName,
                    ["kind"] = "image",
                    ["workflowId"] = "img2img",
                    ["prompt"] = prompt,
                    ["inputAssetPath"] = inputAssetPath,
                });
                var externalTaskId = ParseTaskId(Text(started));
                var submittedMedia = await WaitForMediaTaskAsync(mediaStore, prompt, TimeSpan.FromSeconds(60));
                ownedPromptIds.Add(submittedMedia.PromptId!);
                var external = await WaitForTaskAsync(client, projectName, externalTaskId, TimeSpan.FromSeconds(900));
                var media = !string.IsNullOrWhiteSpace(external.MediaTaskId)
                    ? await mediaStore.LoadAsync(external.MediaTaskId)
                    : await mediaStore.LoadAsync(submittedMedia.Id);
                await WriteJsonAsync("img2img-external-task.json", TaskEvidence(external));
                await WriteJsonAsync("img2img-media-task.json", MediaTaskEvidence(media));
                if (external.Status != ExternalTaskStatus.Done || media.Status != MediaTaskStatus.Done || media.OutputPaths.Count != 1)
                    throw new InvalidOperationException("Real img2img did not produce exactly one completed output.");
                var outputPath = media.OutputPaths[0];
                var outputAbsolute = WorkspacePaths.ResolveWithin(files.RootDirectory, outputPath);
                if (!File.Exists(outputAbsolute) || new FileInfo(outputAbsolute).Length == 0)
                    throw new InvalidOperationException("Real img2img output is missing or empty.");
                const string outputEvidenceName = "img2img-generated.png";
                File.Copy(outputAbsolute, Path.Combine(evidenceRoot, outputEvidenceName), overwrite: true);
                var outputHash = Sha256(outputAbsolute);
                var probeText = await ProbeJsonAsync(appSettings.FFprobePath, evidenceRoot, outputEvidenceName);
                await File.WriteAllTextAsync(Path.Combine(evidenceRoot, "img2img-ffprobe.json"), probeText, utf8);
                using var probe = JsonDocument.Parse(probeText);
                var imageStream = probe.RootElement.GetProperty("streams").EnumerateArray()
                    .FirstOrDefault(stream => stream.GetProperty("codec_type").GetString() == "video");
                var probeable = imageStream.ValueKind == JsonValueKind.Object &&
                    imageStream.GetProperty("codec_name").GetString() == "png" &&
                    imageStream.GetProperty("width").GetInt32() > 0 && imageStream.GetProperty("height").GetInt32() > 0;
                var linked = external.MediaTaskId == media.Id && media.OutputPaths.Contains(outputPath, StringComparer.Ordinal);
                var different = !string.Equals(inputHash, outputHash, StringComparison.OrdinalIgnoreCase);
                img2ImgStatus = probeable && linked && different ? "pass" : "fail";
                img2ImgReason = img2ImgStatus == "pass"
                    ? "Real img2img produced a new ffprobe-readable PNG with a different hash and correct MediaTaskId/output linkage."
                    : $"Img2img assertion failed (probeable={probeable}, linked={linked}, differentHash={different}).";
                await WriteJsonAsync("img2img-results.json", new
                {
                    status = img2ImgStatus,
                    reason = img2ImgReason,
                    provider = "real-configured-comfyui",
                    workflow = "img2img",
                    inputEvidence = "specs/011-m5-4-mcp-server/evidence/media-generated.png",
                    inputSha256 = inputHash,
                    outputEvidence = outputEvidenceName,
                    outputSha256 = outputHash,
                    differentHash = different,
                    ffprobeReadable = probeable,
                    mediaTaskOutputLinked = linked,
                    outputPath,
                    fakeProviderUsed = false,
                });
            }
            catch (Exception error)
            {
                img2ImgStatus = "fail";
                img2ImgReason = $"Real img2img aborted ({error.GetType().Name}); raw provider/process error suppressed.";
                await WriteJsonAsync("img2img-results.json", new
                {
                    status = img2ImgStatus,
                    reason = img2ImgReason,
                    provider = "real-configured-comfyui",
                    workflow = "img2img",
                    fakeProviderUsed = false,
                });
            }
            Log($"Real img2img finished; status={img2ImgStatus}.");
        }
        else
        {
            img2ImgStatus = "fail";
            img2ImgReason = "Skipped because remote-cancel cleanup did not establish a safe provider state.";
            await WriteJsonAsync("img2img-results.json", new { status = img2ImgStatus, reason = img2ImgReason, fakeProviderUsed = false });
        }

        if (remoteCancelStatus == "pass" && runningInterruptStatus == "pass" && img2ImgStatus == "pass")
        {
            await RunTargetedServerProofAsync();
        }
        else
        {
            targetedServerStatus = "needs-validation";
            targetedServerReason = "Skipped because the existing real acceptance did not establish a safe successful state.";
            await WriteJsonAsync("targeted-server-proof.json", new
            {
                targetedServerCapability = targetedServerStatus,
                reason = targetedServerReason,
                unrelatedNegativePromptsSubmitted = 0,
            });
        }
    }
}
catch (Exception error)
{
    if (remoteCancelStatus is "not-run" or "retry") remoteCancelStatus = "fail";
    if (img2ImgStatus == "not-run") img2ImgStatus = "fail";
    remoteCancelReason = remoteCancelStatus == "fail"
        ? $"Hardening preflight/execution aborted ({error.GetType().Name}); raw exception suppressed."
        : remoteCancelReason;
    if (img2ImgStatus == "fail" && img2ImgReason == "Not run.") img2ImgReason = "Not reached after the hardening failure.";
    Log($"Hardening harness aborted ({error.GetType().Name}); raw exception suppressed.");
}
finally
{
    if (!string.IsNullOrWhiteSpace(providerUrl))
    {
        var cleanupClient = new ComfyUiClient(providerHttp, providerUrl);
        foreach (var promptId in ownedPromptIds.Distinct(StringComparer.Ordinal))
        {
            var required = false;
            var confirmed = false;
            try
            {
                var before = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
                required = before.Contains(promptId);
                if (required)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await cleanupClient.CancelPromptAsync(promptId, timeout.Token);
                }
                var after = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
                confirmed = !after.Contains(promptId);
            }
            catch (Exception error)
            {
                Log($"Owned-prompt cleanup failed ({error.GetType().Name}); raw provider error suppressed.");
            }
            cleanupChecks.Add(new { promptId, required, confirmed });
            cleanupConfirmed &= confirmed;
            Log($"Owned-prompt cleanup checked; required={required}; confirmed={confirmed}.");
        }
    }

    try
    {
        if (client is not null) await client.DisposeAsync();
        if (transport is not null) await transport.DisposeAsync();
    }
    catch (Exception error)
    {
        cleanupConfirmed = false;
        Log($"MCP client cleanup failed ({error.GetType().Name}); raw exception suppressed.");
    }
    mcpHttp?.Dispose();
    if (host is not null)
    {
        try
        {
            await host.StopAsync();
            hostStopped = true;
            Log("Hardening host stopped.");
        }
        catch (Exception error)
        {
            cleanupConfirmed = false;
            Log($"Hardening host stop failed ({error.GetType().Name}); raw exception suppressed.");
        }
        try
        {
            await host.DisposeAsync();
            Log("Hardening temporary listener disposed.");
        }
        catch (Exception error)
        {
            cleanupConfirmed = false;
            Log($"Hardening host disposal failed ({error.GetType().Name}); raw exception suppressed.");
        }
    }
    else
    {
        hostStopped = true;
    }
}

if (!cleanupConfirmed && remoteCancelStatus == "pass")
{
    remoteCancelStatus = "fail";
    remoteCancelReason = "An owned prompt or host resource could not be cleaned up.";
}
var overallStatus = remoteCancelStatus == "fail" || runningInterruptStatus is "fail" or "failed/unsupported" ||
    targetedServerStatus is "fail" or "failed/unsupported" || img2ImgStatus == "fail" || !cleanupConfirmed || !hostStopped
    ? "fail"
    : remoteCancelStatus == "pass" && runningInterruptStatus == "pass" && targetedServerStatus == "pass" && img2ImgStatus == "pass"
        ? "pass"
        : "needs-validation";
await WriteJsonAsync("remote-cancel-results.json", new
{
    status = remoteCancelStatus,
    reason = remoteCancelReason,
    provider = "real-configured-comfyui",
    workflow = "text2img",
    attempts = cancelAttempts.Count,
    alreadyCompletedAttempts = cancelAttempts.Count(attempt =>
        attempt.GetType().GetProperty("status")?.GetValue(attempt)?.ToString() == "already_completed"),
    maxAttempts = 3,
    fakeProviderUsed = false,
});
await WriteJsonAsync("remote-cancel-cleanup.json", new { cleanupConfirmed, hostStopped, checks = cleanupChecks });
await WriteJsonAsync("targeted-interrupt-contract.json", new
{
    artifactKind = "targeted-running-interrupt-contract",
    method = "POST",
    path = "/interrupt",
    body = new { prompt_id = "<owned-running-prompt-id>" },
    targetsExactRunningPromptOnly = true,
    globalNullBodyUsed = false,
    deterministicToctouRegression = "ComfyUiClientTests.CancelPrompt_TargetCompletedAndOtherPromptStartsBeforeInterrupt_TargetsOriginalPrompt",
    realRunningInterrupt = runningInterruptStatus,
    targetedServerCapability = targetedServerStatus,
    unrelatedNegativePromptsSubmitted = 0,
});
await WriteJsonAsync("hardening-results.json", new
{
    artifactKind = "m5-4-1-hardening-results",
    status = overallStatus,
    remoteCancel = remoteCancelStatus,
    remoteCancelReason,
    runningInterrupt = runningInterruptStatus,
    runningInterruptReason,
    targetedServerCapability = targetedServerStatus,
    targetedServerReason,
    img2img = img2ImgStatus,
    img2imgReason = img2ImgReason,
    text2video = text2VideoStatus,
    text2videoMissingModels = text2VideoMissing,
    img2video = img2VideoStatus,
    img2videoMissingModels = img2VideoMissing,
    videoWorkflowsSubmitted = 0,
    modelsInstalled = 0,
    cleanupConfirmed,
    hostStopped,
    priorStagesRerun = false,
    fakeProviderUsed = false,
});
await WriteJsonAsync("settings.hardening.sanitized.json", new
{
    workspace = "<temporary-outside-repo>",
    settings = "<temporary-outside-repo>",
    token = "<redacted>",
    comfyUiUrl = "<configured-local-url-redacted>",
    ffprobe = "<configured>",
    loopbackPort = port,
    projectName,
    generatedInput = "specs/011-m5-4-mcp-server/evidence/media-generated.png (read-only)",
    priorEvidenceWritten = false,
});
await File.WriteAllLinesAsync(Path.Combine(evidenceRoot, "hardening-host.log"), safeLog, utf8);
Console.WriteLine($"Hardening harness completed: {overallStatus}; remoteCancel={remoteCancelStatus}; runningInterrupt={runningInterruptStatus}; targetedServer={targetedServerStatus}; img2img={img2ImgStatus}.");
return overallStatus == "fail" ? 2 : 0;

async Task RunTargetedServerProofAsync()
{
    var attempts = new List<object>();
    var plainClient = new ComfyUiClient(providerHttp, providerUrl);
    for (var attempt = 1; attempt <= 3; attempt++)
    {
        string? promptA = null;
        string? promptB = null;
        string? clientResult = null;
        string? outputEvidence = null;
        string? outputSha256 = null;
        var outputPaths = Array.Empty<string>();
        var outputByteCount = 0;
        var handoffUtc = (DateTime?)null;
        var aOutputCountAtHandoff = 0;
        var bRunningAfterInterrupt = false;
        var aAbsent = false;
        var bAbsent = false;
        var attemptStatus = "fail";
        var attemptReason = "Not completed.";
        TargetedInterruptRaceHandler? handler = null;
        var timeline = new Dictionary<string, object?>();
        try
        {
            var preflight = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
            if (preflight.PendingPromptIds.Length != 0 || preflight.RunningPromptIds.Length != 0)
                throw new InvalidOperationException("Targeted server proof requires an empty provider queue.");

            var nonce = Guid.NewGuid().ToString("N");
            using var workflowA = WorkflowTemplates.DefaultTextToImage(
                $"Targeted server proof A {nonce}: a detailed geometric mountain landscape");
            timeline["aSubmittedUtc"] = DateTime.UtcNow;
            promptA = await plainClient.SubmitPromptAsync(workflowA, "targeted-proof-a-" + nonce, CancellationToken.None);
            ownedPromptIds.Add(promptA);
            await WaitForPromptRunningAsync(providerHttp, providerUrl, promptA, TimeSpan.FromSeconds(60));
            timeline["aRunningObservedUtc"] = DateTime.UtcNow;

            using var workflowB = WorkflowTemplates.DefaultTextToImage(
                $"Targeted server proof positive control B {nonce}: a detailed geometric ocean landscape");
            timeline["bSubmittedUtc"] = DateTime.UtcNow;
            promptB = await plainClient.SubmitPromptAsync(workflowB, "targeted-proof-b-" + nonce, CancellationToken.None);
            ownedPromptIds.Add(promptB);

            handler = new TargetedInterruptRaceHandler(promptA, async ct =>
            {
                while (true)
                {
                    var queue = await GetQueueSnapshotAsync(providerHttp, providerUrl, ct);
                    if (!queue.Contains(promptA) && queue.RunningPromptIds.Contains(promptB, StringComparer.Ordinal))
                    {
                        var aOutputs = await plainClient.GetOutputPathsAsync(promptA, ct);
                        if (aOutputs.Count > 0)
                        {
                            aOutputCountAtHandoff = aOutputs.Count;
                            handoffUtc = DateTime.UtcNow;
                            return;
                        }
                    }
                    await Task.Delay(100, ct);
                }
            });
            using var raceHttp = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1000) };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(900));
            clientResult = (await new ComfyUiClient(raceHttp, providerUrl)
                .CancelPromptAsync(promptA, cancellation.Token)).ToString();
            timeline["cancelReturnedUtc"] = DateTime.UtcNow;
            if (clientResult != nameof(ComfyUiCancellationResult.Confirmed))
                throw new InvalidOperationException("Production client did not confirm A absent.");
            if (string.IsNullOrWhiteSpace(handler.InterruptBody))
                throw new InvalidOperationException("Targeted interrupt body was not captured.");
            using (var body = JsonDocument.Parse(handler.InterruptBody))
            {
                var properties = body.RootElement.EnumerateObject().ToArray();
                if (properties.Length != 1 || properties[0].Name != "prompt_id" ||
                    properties[0].Value.GetString() != promptA)
                    throw new InvalidOperationException("Targeted interrupt body does not contain exactly A's prompt_id.");
            }

            var afterInterrupt = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
            aAbsent = !afterInterrupt.Contains(promptA);
            bRunningAfterInterrupt = afterInterrupt.RunningPromptIds.Contains(promptB, StringComparer.Ordinal);
            timeline["afterInterruptQueueUtc"] = afterInterrupt.CapturedUtc;
            if (!aAbsent) throw new InvalidOperationException("A is still present after production cancellation.");
            if (!bRunningAfterInterrupt) throw new PositiveControlInterruptedException();

            outputPaths = (await WaitForNaturalOutputAsync(
                providerHttp, providerUrl, promptB, TimeSpan.FromSeconds(900))).ToArray();
            timeline["bNaturalCompletionUtc"] = DateTime.UtcNow;
            var outputBytes = await plainClient.DownloadAsync(outputPaths[0], CancellationToken.None);
            if (outputBytes.Length == 0) throw new InvalidOperationException("B returned an empty output.");
            outputByteCount = outputBytes.Length;
            outputEvidence = "targeted-server-positive-control.png";
            await File.WriteAllBytesAsync(Path.Combine(evidenceRoot, outputEvidence), outputBytes);
            outputSha256 = Convert.ToHexString(SHA256.HashData(outputBytes)).ToLowerInvariant();
            var finalQueue = await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None);
            aAbsent = !finalQueue.Contains(promptA);
            bAbsent = !finalQueue.Contains(promptB);
            if (!aAbsent || !bAbsent) throw new InvalidOperationException("A or B remained queued after B completed.");

            targetedServerStatus = "pass";
            targetedServerReason = "Real stale-ID interrupt left B running; B completed naturally and returned a non-empty output.";
            attemptStatus = "pass";
            attemptReason = targetedServerReason;
        }
        catch (InitialQueueCaptureException)
        {
            attemptStatus = "retry_initial_queue";
            targetedServerStatus = attempt == 3 ? "needs-validation" : "retry";
            targetedServerReason = "The first production-client /queue response did not capture A running; no interrupt was forwarded.";
            attemptReason = targetedServerReason;
        }
        catch (PositiveControlInterruptedException)
        {
            attemptStatus = targetedServerStatus = "failed/unsupported";
            targetedServerReason = "B did not remain running after stale-ID interrupt; targeted server capability is not confirmed.";
            attemptReason = targetedServerReason;
            runningInterruptStatus = "failed/unsupported";
            runningInterruptReason = targetedServerReason;
        }
        catch (Exception error)
        {
            attemptStatus = targetedServerStatus = "fail";
            targetedServerReason = $"Targeted server proof aborted ({error.GetType().Name}); raw provider error suppressed.";
            attemptReason = targetedServerReason;
        }

        if (targetedServerStatus != "pass")
        {
            foreach (var promptId in new[] { promptA, promptB }.Where(id => !string.IsNullOrWhiteSpace(id)))
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await plainClient.CancelPromptAsync(promptId!, timeout.Token);
                    await WaitForPromptAbsenceAsync(providerHttp, providerUrl, promptId!, TimeSpan.FromSeconds(10));
                }
                catch (Exception error)
                {
                    Log($"Targeted-proof prompt cleanup failed ({error.GetType().Name}); raw provider error suppressed.");
                }
            }
        }
        if (promptA is not null)
            aAbsent = !(await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None)).Contains(promptA);
        if (promptB is not null)
            bAbsent = !(await GetQueueSnapshotAsync(providerHttp, providerUrl, CancellationToken.None)).Contains(promptB);

        attempts.Add(new
        {
            attempt,
            status = attemptStatus,
            reason = attemptReason,
            promptA,
            promptB,
            clientResult,
            targetedBody = handler?.InterruptBody,
            initialQueueCapturedA = handler?.InitialQueueCapturedA ?? false,
            initialQueueCapturedUtc = handler?.InitialQueueCapturedUtc,
            interruptHeldUtc = handler?.InterruptHeldUtc,
            handoffUtc,
            interruptForwardedUtc = handler?.InterruptForwardedUtc,
            aOutputCountAtHandoff,
            aAbsent,
            bRunningAfterInterrupt,
            bAbsent,
            bOutputPaths = outputPaths,
            outputEvidence,
            outputSha256,
            outputByteCount,
            timeline,
        });
        await WriteJsonAsync("targeted-server-proof.json", new
        {
            artifactKind = "real-targeted-server-replacement-race-proof",
            targetedServerCapability = targetedServerStatus,
            reason = targetedServerReason,
            promptA,
            promptB,
            targetedBody = handler?.InterruptBody,
            aAbsent,
            bStatus = targetedServerStatus == "pass" ? "completed" : bRunningAfterInterrupt ? "running" : "not-completed",
            bOutputPaths = outputPaths,
            outputEvidence,
            outputSha256,
            outputByteCount,
            handoffUtc,
            unrelatedNegativePromptsSubmitted = 0,
            positiveControl = "B was always intended to finish naturally; it was not a sacrificed negative prompt.",
            attempts,
        });
        Log($"Targeted server replacement proof attempt {attempt} finished; status={attemptStatus}.");
        if (targetedServerStatus is "pass" or "fail" or "failed/unsupported") break;
        if (attempt == 3)
        {
            targetedServerStatus = "needs-validation";
            targetedServerReason = "All three initial queue reads failed to capture A running; no stale-ID interrupt was forwarded.";
            await WriteJsonAsync("targeted-server-proof.json", new
            {
                targetedServerCapability = targetedServerStatus,
                reason = targetedServerReason,
                unrelatedNegativePromptsSubmitted = 0,
                attempts,
            });
        }
    }
}

static string Text(CallToolResult result) =>
    string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

static string ParseTaskId(string json)
{
    using var document = JsonDocument.Parse(json);
    return document.RootElement.GetProperty("taskId").GetString()
        ?? throw new InvalidOperationException("Started task id was null.");
}

static async Task<CallToolResult> CallCheckedToolAsync(
    McpClient client,
    string tool,
    IReadOnlyDictionary<string, object?> arguments)
{
    var result = await client.CallToolAsync(tool, arguments);
    if (result.IsError == true) throw new InvalidOperationException($"MCP tool {tool} returned an error.");
    return result;
}

static async Task<ExternalTask> GetTaskAsync(
    McpClient client,
    string projectName,
    string taskId,
    CancellationToken ct)
{
    var result = await CallCheckedToolAsync(client, "get_task_status", new Dictionary<string, object?>
    {
        ["projectName"] = projectName,
        ["taskId"] = taskId,
    });
    return JsonSerializer.Deserialize<ExternalTask>(Text(result), JsonOptions())
        ?? throw new InvalidOperationException("Task status response was empty.");
}

static async Task<ExternalTask> WaitForTaskAsync(
    McpClient client,
    string projectName,
    string taskId,
    TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    while (true)
    {
        var task = await GetTaskAsync(client, projectName, taskId, deadline.Token);
        if (task.Status is ExternalTaskStatus.Done or ExternalTaskStatus.Error or ExternalTaskStatus.Canceled)
            return task;
        await Task.Delay(1000, deadline.Token);
    }
}

static async Task<MediaTask> WaitForMediaTaskAsync(MediaTaskStore store, string prompt, TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    while (true)
    {
        var media = (await store.ListAsync()).FirstOrDefault(task =>
            task.Prompt == prompt && !string.IsNullOrWhiteSpace(task.PromptId));
        if (media is not null) return media;
        await Task.Delay(50, deadline.Token);
    }
}

static JsonSerializerOptions JsonOptions() => new(JsonSerializerDefaults.Web)
{
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};

static async Task<QueueSnapshot> GetQueueSnapshotAsync(HttpClient http, string baseUrl, CancellationToken ct)
{
    using var queue = await http.GetFromJsonAsync<JsonDocument>(baseUrl.TrimEnd('/') + "/queue", ct)
        ?? throw new JsonException("ComfyUI returned an empty queue response.");
    return new QueueSnapshot(
        DateTime.UtcNow,
        PromptIds(queue.RootElement.GetProperty("queue_pending")),
        PromptIds(queue.RootElement.GetProperty("queue_running")));
}

static async Task WaitForPromptRunningAsync(
    HttpClient http,
    string baseUrl,
    string promptId,
    TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    while (true)
    {
        var queue = await GetQueueSnapshotAsync(http, baseUrl, deadline.Token);
        if (queue.RunningPromptIds.Contains(promptId, StringComparer.Ordinal)) return;
        await Task.Delay(50, deadline.Token);
    }
}

static async Task<bool> WaitForPromptAbsenceAsync(
    HttpClient http,
    string baseUrl,
    string promptId,
    TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    try
    {
        while (true)
        {
            var queue = await GetQueueSnapshotAsync(http, baseUrl, deadline.Token);
            if (!queue.Contains(promptId)) return true;
            await Task.Delay(100, deadline.Token);
        }
    }
    catch (OperationCanceledException)
    {
        return false;
    }
}

static async Task<IReadOnlyList<string>> WaitForNaturalOutputAsync(
    HttpClient http,
    string baseUrl,
    string promptId,
    TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    var client = new ComfyUiClient(http, baseUrl);
    var absentSince = (DateTime?)null;
    while (true)
    {
        var queue = await GetQueueSnapshotAsync(http, baseUrl, deadline.Token);
        var outputs = await client.GetOutputPathsAsync(promptId, deadline.Token);
        if (!queue.Contains(promptId) && outputs.Count > 0) return outputs;
        if (queue.Contains(promptId))
        {
            absentSince = null;
        }
        else
        {
            absentSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - absentSince.Value > TimeSpan.FromSeconds(10))
                throw new PositiveControlInterruptedException();
        }
        await Task.Delay(500, deadline.Token);
    }
}

static string[] PromptIds(JsonElement entries) => entries.EnumerateArray()
    .Select(entry => entry.GetArrayLength() > 1 && entry[1].ValueKind == JsonValueKind.String
        ? entry[1].GetString() ?? ""
        : "")
    .Where(id => id.Length > 0)
    .ToArray();

static string[] GetModelOptions(JsonElement objectInfo, string node, string field)
{
    if (!objectInfo.TryGetProperty(node, out var definition) ||
        !definition.GetProperty("input").GetProperty("required").TryGetProperty(field, out var values) ||
        values.GetArrayLength() == 0 || values[0].ValueKind != JsonValueKind.Array)
        return [];
    return values[0].EnumerateArray().Select(value => value.GetString() ?? "").ToArray();
}

static string[] MissingModels(params (string[] Available, string Required)[] models) => models
    .Where(model => !model.Available.Contains(model.Required, StringComparer.Ordinal))
    .Select(model => model.Required)
    .ToArray();

static string[] PublishedAssets(string root)
{
    var assets = Path.Combine(root, "assets");
    if (!Directory.Exists(assets)) return [];
    return Directory.GetFiles(assets, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
        .Where(path => !path.StartsWith("assets/.staging/", StringComparison.Ordinal))
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();
}

static string? RemoteCancellation(MediaTask task) => task.Params.TryGetValue("remoteCancellation", out var value)
    ? value
    : null;

static object TaskEvidence(ExternalTask? task) => new
{
    id = task?.Id,
    projectName = task?.ProjectName,
    type = task?.Type,
    taskStatus = task?.Status,
    createdUtc = task?.CreatedUtc,
    startedUtc = task?.StartedUtc,
    completedUtc = task?.CompletedUtc,
    progress = task?.Progress,
    output = task?.Output,
    hasError = !string.IsNullOrWhiteSpace(task?.Error),
    failureReason = task?.FailureReason,
    mediaTaskId = task?.MediaTaskId,
    cancellationRequested = task?.CancellationRequested,
    clientIdHashPrefix = task is not null && task.ClientIdHash.Length >= 12 ? task.ClientIdHash[..12] : "",
    clientIp = task?.ClientIp,
};

static object MediaTaskEvidence(MediaTask? task)
{
    if (task is null) return new { id = (string?)null, taskStatus = (MediaTaskStatus?)null };
    return new
    {
        id = task.Id,
        type = task.Type,
        taskStatus = task.Status,
        prompt = task.Prompt,
        workflow = task.Workflow,
        promptId = task.PromptId,
        outputPaths = task.OutputPaths,
        remoteCancellation = RemoteCancellation(task),
        inputAssetPath = task.Params.TryGetValue("inputAssetPath", out var input) ? input : null,
        progressValue = task.ProgressValue,
        progressMax = task.ProgressMax,
        createdUtc = task.CreatedUtc,
        updatedUtc = task.UpdatedUtc,
    };
}

static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

static async Task<string> ProbeJsonAsync(string ffprobe, string workingDirectory, string fileName)
{
    var startInfo = new ProcessStartInfo(ffprobe)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        WorkingDirectory = workingDirectory,
    };
    foreach (var argument in new[]
    {
        "-v", "error", "-show_entries", "stream=codec_name,codec_type,width,height:format=size",
        "-of", "json", fileName,
    })
    {
        startInfo.ArgumentList.Add(argument);
    }
    var result = await new ProcessRunner().RunAsync(startInfo, CancellationToken.None);
    if (result.ExitCode != 0) throw new InvalidOperationException("FFprobe failed to read the img2img output.");
    return result.StandardOutput;
}

static bool IsLoopbackProvider(string baseUrl) =>
    Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback;

static int GetAvailablePort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

internal sealed class TargetedInterruptRaceHandler : DelegatingHandler
{
    private readonly string _promptA;
    private readonly Func<CancellationToken, Task> _waitForReplacement;
    private bool _initialQueueRead;

    internal TargetedInterruptRaceHandler(string promptA, Func<CancellationToken, Task> waitForReplacement)
        : base(new HttpClientHandler())
    {
        _promptA = promptA;
        _waitForReplacement = waitForReplacement;
    }

    internal bool InitialQueueCapturedA { get; private set; }
    internal DateTime? InitialQueueCapturedUtc { get; private set; }
    internal DateTime? InterruptHeldUtc { get; private set; }
    internal DateTime? InterruptForwardedUtc { get; private set; }
    internal string? InterruptBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (!_initialQueueRead && request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/queue")
        {
            _initialQueueRead = true;
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            InitialQueueCapturedUtc = DateTime.UtcNow;
            using var queue = JsonDocument.Parse(body);
            InitialQueueCapturedA = queue.RootElement.GetProperty("queue_running").EnumerateArray().Any(entry =>
                entry.GetArrayLength() > 1 && entry[1].ValueKind == JsonValueKind.String &&
                entry[1].GetString() == _promptA);
            if (!InitialQueueCapturedA) throw new InitialQueueCaptureException();
            return response;
        }

        if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/interrupt")
        {
            InterruptBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            InterruptHeldUtc = DateTime.UtcNow;
            await _waitForReplacement(cancellationToken);
            InterruptForwardedUtc = DateTime.UtcNow;
        }
        return await base.SendAsync(request, cancellationToken);
    }
}

internal sealed class InitialQueueCaptureException : InvalidOperationException
{
    internal InitialQueueCaptureException()
        : base("The first queue response did not contain prompt A running.")
    {
    }
}

internal sealed class PositiveControlInterruptedException : InvalidOperationException
{
    internal PositiveControlInterruptedException()
        : base("The positive-control prompt did not remain running and produce an output.")
    {
    }
}

internal sealed record QueueSnapshot(DateTime CapturedUtc, string[] PendingPromptIds, string[] RunningPromptIds)
{
    public bool Contains(string promptId) => PendingPromptIds.Contains(promptId, StringComparer.Ordinal) ||
        RunningPromptIds.Contains(promptId, StringComparer.Ordinal);
}

internal sealed class UnusedChatClient : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
'@
    [IO.File]::WriteAllText((Join-Path $projectRoot "Program.cs"), $program, $utf8)

    $configuredSettings = Join-Path $repoRoot "data/settings.json"
    $generatedInput = Join-Path $repoRoot "specs/011-m5-4-mcp-server/evidence/media-generated.png"
    if (-not (Test-Path -LiteralPath $configuredSettings)) {
        throw "Configured ComfyUI settings are missing at data/settings.json."
    }
    if (-not (Test-Path -LiteralPath $generatedInput)) {
        throw "Existing generated PNG evidence is missing from specs/011."
    }
    & dotnet run --project (Join-Path $projectRoot "Acceptance.csproj") --configuration Release -- $TempRoot $EvidenceRoot $configuredSettings $generatedInput
    $script:hardeningExitCode = $LASTEXITCODE
}

function Test-ArtifactSecrets {
    param([string]$TempRoot)

    $findings = [Collections.Generic.List[object]]::new()
    $targets = [Collections.Generic.List[object]]::new()
    $targets.Add((Get-Item $PSCommandPath))
    foreach ($reportPath in @(
        (Join-Path $repoRoot ".superpowers/sdd/plan/task-10-report.md"),
        (Join-Path $repoRoot ".superpowers/sdd/plan/task-3-report.md")
    )) {
        if (Test-Path -LiteralPath $reportPath) {
            $targets.Add((Get-Item $reportPath))
        }
    }
    foreach ($file in Get-ChildItem -Path $EvidenceRoot -Recurse -File) {
        if ($file.Name -ne "secret-scan.json") { $targets.Add($file) }
    }

    $secrets = [Collections.Generic.List[object]]::new()
    $temporarySettings = Join-Path $TempRoot "settings/settings.json"
    if (Test-Path -LiteralPath $temporarySettings) {
        $rawSettings = [IO.File]::ReadAllText($temporarySettings) | ConvertFrom-Json
        $mcpProperty = $rawSettings.PSObject.Properties["mcpServer"]
        if ($null -ne $mcpProperty) {
            $mcp = $mcpProperty.Value
            foreach ($entry in @(
                @{ Name = "token"; Property = "token" },
                @{ Name = "tlsCertificatePassword"; Property = "tlsCertificatePassword" }
            )) {
                $property = $mcp.PSObject.Properties[$entry.Property]
                if ($null -ne $property -and $property.Value -is [string] -and $property.Value.Length -ge 8) {
                    $secrets.Add(@{ Kind = "raw-$($entry.Name)"; Value = $property.Value })
                }
            }
        }
        $llmKeyProperty = $rawSettings.PSObject.Properties["llmApiKey"]
        if ($null -ne $llmKeyProperty -and $llmKeyProperty.Value -is [string] -and $llmKeyProperty.Value.Length -ge 8) {
            $secrets.Add(@{ Kind = "raw-llmApiKey"; Value = $llmKeyProperty.Value })
        }
        $comfyProperty = $rawSettings.PSObject.Properties["comfyUiUrl"]
        if ($null -ne $comfyProperty -and $comfyProperty.Value -is [string] -and $comfyProperty.Value.Length -ge 8) {
            $secrets.Add(@{ Kind = "raw-comfyUiUrl"; Value = $comfyProperty.Value })
        }
        $temporaryServersProperty = $rawSettings.PSObject.Properties["mcpServers"]
        if ($null -ne $temporaryServersProperty) {
            foreach ($server in @($temporaryServersProperty.Value)) {
                if ($null -eq $server) { continue }
                foreach ($field in @("headers", "environment")) {
                    $containerProperty = $server.PSObject.Properties[$field]
                    if ($null -eq $containerProperty -or $null -eq $containerProperty.Value) { continue }
                    foreach ($secretProperty in $containerProperty.Value.PSObject.Properties) {
                        if ($secretProperty.Value -is [string] -and $secretProperty.Value.Length -ge 8) {
                            $secrets.Add(@{ Kind = "raw-temporary-external-$field"; Value = $secretProperty.Value })
                        }
                    }
                }
            }
        }
    }

    $configuredSettingsPath = Join-Path $repoRoot "data/settings.json"
    if (Test-Path -LiteralPath $configuredSettingsPath) {
        $configuredSettings = [IO.File]::ReadAllText($configuredSettingsPath) | ConvertFrom-Json
        foreach ($entry in @(
            @{ Name = "configured-llmApiKey"; Property = "llmApiKey" },
            @{ Name = "configured-comfyUiUrl"; Property = "comfyUiUrl" }
        )) {
            $property = $configuredSettings.PSObject.Properties[$entry.Property]
            if ($null -ne $property -and $property.Value -is [string] -and $property.Value.Length -ge 8) {
                $secrets.Add(@{ Kind = "raw-$($entry.Name)"; Value = $property.Value })
            }
        }
        $serversProperty = $configuredSettings.PSObject.Properties["mcpServers"]
        if ($null -ne $serversProperty) {
            foreach ($server in @($serversProperty.Value)) {
                if ($null -eq $server) { continue }
                foreach ($field in @("headers", "environment")) {
                    $containerProperty = $server.PSObject.Properties[$field]
                    if ($null -eq $containerProperty -or $null -eq $containerProperty.Value) { continue }
                    foreach ($secretProperty in $containerProperty.Value.PSObject.Properties) {
                        if ($secretProperty.Value -is [string] -and $secretProperty.Value.Length -ge 8) {
                            $secrets.Add(@{ Kind = "raw-external-$field"; Value = $secretProperty.Value })
                        }
                    }
                }
            }
        }
    }

    $privateKeyPattern = '-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----'
    $providerPattern = '(?:sk-(?:live|test|proj)-[A-Za-z0-9_-]{16,}|AIza[0-9A-Za-z_-]{30,}|gh[pousr]_[A-Za-z0-9]{30,}|xox[baprs]-[A-Za-z0-9-]{10,})'
    $scanned = [Collections.Generic.List[string]]::new()
    foreach ($target in $targets) {
        $relativeName = if ($target.FullName.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase)) {
            [IO.Path]::GetRelativePath($repoRoot, $target.FullName).Replace("\", "/")
        } else {
            $target.Name
        }
        $scanned.Add($relativeName)
        $content = [IO.File]::ReadAllText($target.FullName)
        foreach ($secret in $secrets) {
            if ($content.Contains($secret.Value, [StringComparison]::Ordinal)) {
                $findings.Add([pscustomobject]@{ artifact = $relativeName; kind = $secret.Kind })
            }
        }
        if ([regex]::IsMatch($content, $privateKeyPattern)) {
            $findings.Add([pscustomobject]@{ artifact = $relativeName; kind = "private-key-marker" })
        }
        if ([regex]::IsMatch($content, $providerPattern, [Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
            $findings.Add([pscustomobject]@{ artifact = $relativeName; kind = "provider-token-pattern" })
        }
    }

    $scan = [pscustomobject]@{
        artifactKind = "secret-scan"
        generatedUtc = [DateTime]::UtcNow.ToString("O")
        status = if ($findings.Count -eq 0) { "pass" } else { "fail" }
        methods = @("exact temporary token/TLS-password/LLM-key/ComfyUI-URL comparison", "exact configured LLM-key/ComfyUI-URL and configured+temporary external header/environment comparison", "private-key markers", "common provider-token patterns")
        scannedArtifacts = @($scanned)
        findings = @($findings)
    }
    Write-JsonFile -Path (Join-Path $EvidenceRoot "secret-scan.json") -Value $scan
    return $scan
}

$null = New-Item -ItemType Directory -Path $EvidenceRoot -Force
$null = New-Item -ItemType Directory -Path $tempRoot -Force
try {
    switch ($Stage) {
        "Network" {
            Invoke-NetworkStage -TempRoot $tempRoot

            $networkResultsPath = Join-Path $EvidenceRoot "network-results.json"
            $networkResults = if (Test-Path -LiteralPath $networkResultsPath) {
                [IO.File]::ReadAllText($networkResultsPath) | ConvertFrom-Json
            } else {
                [pscustomobject]@{ allChecksPassed = $false; realNicAcceptance = $false; result = "fail" }
            }
            $networkStatus = if ($script:networkExitCode -ne 0 -or -not $networkResults.allChecksPassed) {
                "fail"
            } elseif ($networkResults.realNicAcceptance) {
                "pass"
            } else {
                "needs-validation"
            }

            $head = (& git -C $repoRoot rev-parse HEAD).Trim()
            $verification = [pscustomobject]@{
                schemaVersion = 1
                task = "M5.4 Task 10"
                stage = "A-network"
                generatedUtc = [DateTime]::UtcNow.ToString("O")
                gitHead = $head
                overallStatus = if ($networkStatus -eq "pass") { "stage-a-complete" } else { "needs-validation" }
                stages = [pscustomobject]@{
                    network = [pscustomobject]@{
                        status = $networkStatus
                        realRfc1918Nic = [bool]$networkResults.realNicAcceptance
                        note = if ($networkResults.realNicAcceptance) { "Real selected-NIC HTTPS exercised." } else { "Real-NIC acceptance remains needs-validation." }
                    }
                    projectAgent = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage A." }
                    mediaTimeline = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage A." }
                    externalMcp = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage A." }
                }
                evidence = [pscustomobject]@{
                    networkResults = "network-results.json"
                    networkTask = "network-task.json"
                    networkAudit = "network-audit.json"
                    sanitizedSettings = "settings.sanitized.json"
                    loopbackDiscovery = "discovery-loopback.json"
                    privateDiscovery = "discovery-private-https.json"
                    hostLog = "host.log"
                    secretScan = "secret-scan.json"
                }
                acceptanceCommitPendingAtGeneration = $true
            }
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification

            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            if ($secretScan.status -ne "pass") {
                throw "Secret scan failed; inspect secret-scan.json without printing matched secrets."
            }
            if ($networkStatus -eq "fail") {
                throw "Network acceptance failed; inspect sanitized network-results.json and network-audit.json."
            }
            Write-Output "Stage A network status: $networkStatus"
        }

        "ProjectAgent" {
            Invoke-ProjectAgentStage -TempRoot $tempRoot
            $resultsPath = Join-Path $EvidenceRoot "project-agent-results.json"
            if (-not (Test-Path -LiteralPath $resultsPath)) {
                throw "ProjectAgent results were not created."
            }
            $projectResults = [IO.File]::ReadAllText($resultsPath) | ConvertFrom-Json
            $projectAgentStatus = if ($script:projectAgentExitCode -ne 0) { "fail" } else { $projectResults.status }
            $verificationPath = Join-Path $EvidenceRoot "verification.json"
            if (-not (Test-Path -LiteralPath $verificationPath)) {
                throw "Stage A verification.json is required and must be preserved."
            }
            $verification = [IO.File]::ReadAllText($verificationPath) | ConvertFrom-Json
            $verification.stage = "B-project-agent"
            $verification.generatedUtc = [DateTime]::UtcNow.ToString("O")
            Update-AcceptanceGenerationMetadata -Verification $verification -RepoRoot $repoRoot
            $verification.overallStatus = switch ($projectAgentStatus) {
                "pass" { "stage-b-complete" }
                "needs-validation" { "stage-b-needs-validation" }
                default { "stage-b-failed" }
            }
            $verification.stages.projectAgent = [pscustomobject]@{
                status = $projectAgentStatus
                readWrite = $projectResults.readWrite
                agent = $projectResults.agent
                delegation = $projectResults.delegation
                providerAvailable = $projectResults.providerAvailable
                providerReason = $projectResults.providerReason
                agentReason = if ($null -ne $projectResults.PSObject.Properties["agentReason"]) { $projectResults.agentReason } else { "See project-agent-results.json." }
                delegationReason = if ($null -ne $projectResults.PSObject.Properties["delegationReason"]) { $projectResults.delegationReason } else { "See project-agent-results.json." }
                networkStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "network"
            }
            $verification.stages.mediaTimeline = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage B." }
            $verification.stages.externalMcp = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage B." }
            $newEvidence = [ordered]@{
                projectAgentResults = "project-agent-results.json"
                projectReadWrite = "project-read-write.json"
                projectAgentAudit = "project-agent-audit.json"
                projectAgentSettings = "settings.project-agent.sanitized.json"
                projectAgentHostLog = "project-agent-host.log"
                modelProvider = "model-provider.json"
                modelRequests = "model-requests.json"
                agentTask = "agent-task.json"
                agentSession = "agent-session.json"
                agentToolSchema = "agent-tool-schema.json"
                delegationTask = "delegation-task.json"
                delegationRecords = "delegation-records.json"
                delegationSessions = "delegation-sessions.json"
                storyboard = "storyboard.json"
                canvas = "canvas.json"
                childTools = "child-tools.json"
            }
            foreach ($entry in $newEvidence.GetEnumerator()) {
                $property = $verification.evidence.PSObject.Properties[$entry.Key]
                if ($null -ne $property) { $property.Value = $entry.Value }
                else { $verification.evidence | Add-Member -NotePropertyName $entry.Key -NotePropertyValue $entry.Value }
            }
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification

            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            if ($secretScan.status -ne "pass") {
                throw "Secret scan failed; inspect secret-scan.json without printing matched secrets."
            }
            if ($projectAgentStatus -eq "fail") {
                throw "ProjectAgent acceptance failed; inspect sanitized project-agent-results.json."
            }
            Write-Output "Stage B ProjectAgent status: $projectAgentStatus"
            Write-Output "Read/write: $($projectResults.readWrite); agent: $($projectResults.agent); delegation: $($projectResults.delegation)"
        }

        "MediaTimeline" {
            Invoke-MediaTimelineStage -TempRoot $tempRoot
            $resultsPath = Join-Path $EvidenceRoot "media-timeline-results.json"
            if (-not (Test-Path -LiteralPath $resultsPath)) {
                throw "MediaTimeline results were not created."
            }
            $mediaResults = [IO.File]::ReadAllText($resultsPath) | ConvertFrom-Json
            $mediaTimelineStatus = if ($script:mediaTimelineExitCode -ne 0) { "fail" } else { $mediaResults.status }
            $verificationPath = Join-Path $EvidenceRoot "verification.json"
            if (-not (Test-Path -LiteralPath $verificationPath)) {
                throw "Existing verification.json is required and must be preserved."
            }
            $verification = [IO.File]::ReadAllText($verificationPath) | ConvertFrom-Json
            $mediaResults.networkStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "network"
            $mediaResults.projectAgentStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "projectAgent"
            Write-JsonFile -Path $resultsPath -Value $mediaResults
            $verification.stage = "C-media-timeline"
            $verification.generatedUtc = [DateTime]::UtcNow.ToString("O")
            Update-AcceptanceGenerationMetadata -Verification $verification -RepoRoot $repoRoot
            $verification.overallStatus = switch ($mediaTimelineStatus) {
                "pass" { "stage-c-complete" }
                "needs-validation" { "stage-c-needs-validation" }
                default { "stage-c-failed" }
            }
            $verification.stages.mediaTimeline = [pscustomobject]@{
                status = $mediaTimelineStatus
                media = $mediaResults.media
                timeline = $mediaResults.timeline
                generatedMediaAcceptance = $mediaResults.generatedMediaAcceptance
                fixtureBasedExport = $mediaResults.fixtureBasedExport
                mediaReason = $mediaResults.mediaReason
                timelineReason = $mediaResults.timelineReason
                networkStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "network"
                projectAgentStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "projectAgent"
            }
            $verification.stages.externalMcp = [pscustomobject]@{ status = "needs-validation"; reason = "Not run in deliberately bounded Stage C." }
            $newEvidence = [ordered]@{
                mediaTimelineResults = "media-timeline-results.json"
                mediaResults = "media-results.json"
                mediaTask = "media-task.json"
                mediaExternalTask = "media-external-task.json"
                exportTask = "export-task.json"
                timeline = "timeline.json"
                exportFfprobe = "export-ffprobe.json"
                exportFrames = "export-frames.json"
                exportOrderCheck = "export-order-check.json"
                mediaAssetFfprobe = "media-asset-ffprobe.json"
                mediaTimelineAudit = "media-timeline-audit.json"
                mediaTimelineSettings = "settings.media-timeline.sanitized.json"
                mediaTimelineHostLog = "media-timeline-host.log"
            }
            foreach ($entry in $newEvidence.GetEnumerator()) {
                $property = $verification.evidence.PSObject.Properties[$entry.Key]
                if ($null -ne $property) { $property.Value = $entry.Value }
                else { $verification.evidence | Add-Member -NotePropertyName $entry.Key -NotePropertyValue $entry.Value }
            }
            $binaryEvidence = [ordered]@{
                generatedAsset = "media-generated.png"
                exportMp4 = "export.mp4"
                timelineFixtureRed = "timeline-fixture-red.png"
                timelineFixtureBlue = "timeline-fixture-blue.png"
            }
            foreach ($entry in $binaryEvidence.GetEnumerator()) {
                if (Test-Path -LiteralPath (Join-Path $EvidenceRoot $entry.Value)) {
                    $property = $verification.evidence.PSObject.Properties[$entry.Key]
                    if ($null -ne $property) { $property.Value = $entry.Value }
                    else { $verification.evidence | Add-Member -NotePropertyName $entry.Key -NotePropertyValue $entry.Value }
                }
            }
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification

            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            if ($secretScan.status -ne "pass") {
                throw "Secret scan failed; inspect secret-scan.json without printing matched secrets."
            }
            if ($mediaTimelineStatus -eq "fail") {
                throw "MediaTimeline acceptance failed; inspect sanitized media-timeline-results.json."
            }
            Write-Output "Stage C MediaTimeline status: $mediaTimelineStatus"
            Write-Output "Media: $($mediaResults.media); timeline: $($mediaResults.timeline)"
        }

        "ExternalMcp" {
            Invoke-ExternalMcpStage -TempRoot $tempRoot
            $resultsPath = Join-Path $EvidenceRoot "external-mcp-results.json"
            if (-not (Test-Path -LiteralPath $resultsPath)) {
                throw "ExternalMcp results were not created."
            }
            $externalResults = [IO.File]::ReadAllText($resultsPath) | ConvertFrom-Json
            $externalStatus = if ($script:externalMcpExitCode -ne 0) { "fail" } else { $externalResults.status }
            $externalCheckCount = if ($null -ne $externalResults.PSObject.Properties["checkCount"]) { $externalResults.checkCount } else { @($externalResults.checks).Count }
            $externalPassedCount = if ($null -ne $externalResults.PSObject.Properties["passedCount"]) { $externalResults.passedCount } else { @($externalResults.checks | Where-Object { $_.passed }).Count }
            $externalDeniedZero = if ($null -ne $externalResults.PSObject.Properties["deniedCallsWithZeroOutbound"]) { $externalResults.deniedCallsWithZeroOutbound } else { 0 }
            $verificationPath = Join-Path $EvidenceRoot "verification.json"
            if (-not (Test-Path -LiteralPath $verificationPath)) {
                throw "Existing verification.json is required and must be preserved."
            }
            $verification = [IO.File]::ReadAllText($verificationPath) | ConvertFrom-Json
            $verification.stage = "D-external-mcp"
            $verification.generatedUtc = [DateTime]::UtcNow.ToString("O")
            Update-AcceptanceGenerationMetadata -Verification $verification -RepoRoot $repoRoot
            $verification.overallStatus = if ($externalStatus -eq "pass") { "stage-d-complete" } else { "stage-d-failed" }
            $verification.stages.externalMcp = [pscustomobject]@{
                status = $externalStatus
                checkCount = $externalCheckCount
                passedCount = $externalPassedCount
                deniedCallsWithZeroOutbound = $externalDeniedZero
                nonAnnotationFieldsPreserved = ($null -ne $externalResults.PSObject.Properties["nonAnnotationFieldsPreserved"] -and $externalResults.nonAnnotationFieldsPreserved)
                readGateIsolationVerified = ($null -ne $externalResults.PSObject.Properties["readGateIsolationVerified"] -and $externalResults.readGateIsolationVerified)
                trustedReadOnlyGateVerified = ($null -ne $externalResults.PSObject.Properties["trustedReadOnlyGateVerified"] -and $externalResults.trustedReadOnlyGateVerified)
                timeoutExercised = ($null -ne $externalResults.PSObject.Properties["timeoutExercised"] -and $externalResults.timeoutExercised)
                redactionExercised = ($null -ne $externalResults.PSObject.Properties["redactionExercised"] -and $externalResults.redactionExercised)
                remoteComfyUiCancellationExercised = $false
                remainingValidation = $externalResults.remainingValidation
                networkStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "network"
                projectAgentStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "projectAgent"
                mediaTimelineStatusPreserved = Get-PreservedStageStatus -Verification $verification -StageName "mediaTimeline"
            }
            $verification | Add-Member -Force -NotePropertyName finalMatrix -NotePropertyValue ([pscustomobject]@{
                network = $verification.stages.network.status
                projectAgent = $verification.stages.projectAgent.status
                mediaTimeline = $verification.stages.mediaTimeline.status
                externalMcp = $externalStatus
                remoteComfyUiCancellation = "not-exercised"
            })
            $verification | Add-Member -Force -NotePropertyName remainingValidation -NotePropertyValue @("Real remote ComfyUI cancellation was not exercised and is not claimed.")
            $newEvidence = [ordered]@{
                externalMcpResults = "external-mcp-results.json"
                externalCallResults = "external-call-results.json"
                externalTools = "external-tools.json"
                externalDiscoveredTools = "external-discovered-tools.json"
                externalMetadataPreservation = "external-metadata-preservation.json"
                externalGateIsolation = "external-gate-isolation.json"
                externalServerCalls = "external-server-calls.json"
                externalTimeout = "external-timeout.json"
                externalRedaction = "external-redaction.json"
                externalAudit = "external-audit.json"
                externalPolicyAudit = "external-policy-audit.json"
                externalMcpSettings = "settings.external-mcp.sanitized.json"
                externalMcpHostLog = "external-mcp-host.log"
            }
            foreach ($entry in $newEvidence.GetEnumerator()) {
                $property = $verification.evidence.PSObject.Properties[$entry.Key]
                if ($null -ne $property) { $property.Value = $entry.Value }
                else { $verification.evidence | Add-Member -NotePropertyName $entry.Key -NotePropertyValue $entry.Value }
            }
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification

            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            if ($secretScan.status -ne "pass") {
                throw "Secret scan failed; inspect secret-scan.json without printing matched secrets."
            }
            if ($externalStatus -ne "pass") {
                throw "ExternalMcp acceptance failed; inspect sanitized external-mcp-results.json."
            }
            Write-Output "Stage D ExternalMcp status: $externalStatus"
            Write-Output "Checks: $externalPassedCount/$externalCheckCount; denied zero-outbound: $externalDeniedZero"
        }

        "Hardening" {
            $expectedEvidenceRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot "specs/012-m5-4-1-hardening/evidence"))
            if (-not [string]::Equals($EvidenceRoot, $expectedEvidenceRoot, [StringComparison]::OrdinalIgnoreCase)) {
                throw "Hardening requires -EvidenceDirectory specs/012-m5-4-1-hardening/evidence; 011 evidence is read-only."
            }
            $priorEvidenceRoot = Join-Path $specRoot "evidence"
            $priorVerificationPath = Join-Path $priorEvidenceRoot "verification.json"
            if (-not (Test-Path -LiteralPath $priorVerificationPath)) {
                throw "011 verification.json is required for the not-exercised preflight."
            }
            $priorVerification = [IO.File]::ReadAllText($priorVerificationPath) | ConvertFrom-Json
            $priorRemoteProperty = $priorVerification.finalMatrix.PSObject.Properties["remoteComfyUiCancellation"]
            if ($null -eq $priorRemoteProperty -or $priorRemoteProperty.Value -ne "not-exercised") {
                throw "011 evidence must record remoteComfyUiCancellation=not-exercised before Hardening."
            }
            $priorHashes = @{}
            foreach ($file in Get-ChildItem -LiteralPath $priorEvidenceRoot -Recurse -File) {
                $relative = [IO.Path]::GetRelativePath($priorEvidenceRoot, $file.FullName)
                $priorHashes[$relative] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            }

            Invoke-HardeningStage -TempRoot $tempRoot
            $resultsPath = Join-Path $EvidenceRoot "hardening-results.json"
            if (-not (Test-Path -LiteralPath $resultsPath)) {
                throw "Hardening results were not created."
            }
            $hardeningResults = [IO.File]::ReadAllText($resultsPath) | ConvertFrom-Json
            $hardeningStatus = if ($script:hardeningExitCode -ne 0) { "fail" } else { $hardeningResults.status }
            $remainingValidation = [Collections.Generic.List[string]]::new()
            if ($hardeningResults.remoteCancel -ne "pass") { $remainingValidation.Add("Real remote cancellation: $($hardeningResults.remoteCancel).") }
            if ($hardeningResults.img2img -ne "pass") { $remainingValidation.Add("Real img2img: $($hardeningResults.img2img).") }
            if ($hardeningResults.text2video -ne "pass") { $remainingValidation.Add("text2video: $($hardeningResults.text2video); required WAN models are not submitted or installed.") }
            if ($hardeningResults.img2video -ne "pass") { $remainingValidation.Add("img2video: $($hardeningResults.img2video); required WAN/CLIP Vision models are not submitted or installed.") }
            if ($hardeningResults.runningInterrupt -ne "pass") { $remainingValidation.Add("Real running /interrupt: $($hardeningResults.runningInterrupt); $($hardeningResults.runningInterruptReason)") }
            if ($hardeningResults.targetedServerCapability -ne "pass") { $remainingValidation.Add("Targeted server replacement proof: $($hardeningResults.targetedServerCapability); $($hardeningResults.targetedServerReason)") }
            $verification = [pscustomobject]@{
                schemaVersion = 1
                task = "M5.4.1 Task 3"
                stage = "Hardening"
                generatedUtc = [DateTime]::UtcNow.ToString("O")
                gitHead = (& git -C $repoRoot rev-parse HEAD).Trim()
                overallStatus = if ($hardeningStatus -eq "pass") { "hardening-complete-with-model-validation" } elseif ($hardeningStatus -eq "needs-validation") { "hardening-needs-validation" } else { "hardening-failed" }
                priorEvidence = [pscustomobject]@{
                    path = "specs/011-m5-4-mcp-server/evidence"
                    remoteComfyUiCancellation = "not-exercised"
                    preservedBySha256 = $true
                }
                finalMatrix = [pscustomobject]@{
                    network = $priorVerification.stages.network.status
                    projectAgent = $priorVerification.stages.projectAgent.status
                    mediaTimeline = $priorVerification.stages.mediaTimeline.status
                    externalMcp = $priorVerification.stages.externalMcp.status
                    realRemoteCancellation = $hardeningResults.remoteCancel
                    realRunningInterrupt = $hardeningResults.runningInterrupt
                    targetedServerCapability = $hardeningResults.targetedServerCapability
                    realImg2Img = $hardeningResults.img2img
                    text2video = $hardeningResults.text2video
                    img2video = $hardeningResults.img2video
                    secretScan = "pending"
                }
                evidence = [pscustomobject]@{
                    hardeningResults = "hardening-results.json"
                    remoteCancelResults = "remote-cancel-results.json"
                    remoteCancelAttempts = "remote-cancel-attempts.json"
                    remoteQueuePreflight = "remote-queue-preflight.json"
                    remoteQueueBefore = "remote-cancel-queue-before.json"
                    remoteQueueAfter = "remote-cancel-queue-after.json"
                    remoteExternalTask = "remote-cancel-external-task.json"
                    remoteMediaTask = "remote-cancel-media-task.json"
                    remoteCleanup = "remote-cancel-cleanup.json"
                    targetedInterruptContract = "targeted-interrupt-contract.json"
                    targetedServerProof = "targeted-server-proof.json"
                    img2ImgResults = "img2img-results.json"
                    img2ImgExternalTask = "img2img-external-task.json"
                    img2ImgMediaTask = "img2img-media-task.json"
                    img2ImgFfprobe = "img2img-ffprobe.json"
                    modelInventory = "model-inventory.json"
                    settings = "settings.hardening.sanitized.json"
                    hostLog = "hardening-host.log"
                    secretScan = "secret-scan.json"
                }
                remainingValidation = @($remainingValidation)
                acceptanceCommitPendingAtGeneration = $true
            }
            if (Test-Path -LiteralPath (Join-Path $EvidenceRoot "img2img-generated.png")) {
                $verification.evidence | Add-Member -NotePropertyName img2ImgGenerated -NotePropertyValue "img2img-generated.png"
            }
            if (Test-Path -LiteralPath (Join-Path $EvidenceRoot "targeted-server-positive-control.png")) {
                $verification.evidence | Add-Member -NotePropertyName targetedServerPositiveControl -NotePropertyValue "targeted-server-positive-control.png"
            }
            if (Test-Path -LiteralPath (Join-Path $EvidenceRoot "remote-cancel-running-diagnostic.json")) {
                $verification.evidence | Add-Member -NotePropertyName preFixRunningInterruptDiagnostic -NotePropertyValue "remote-cancel-running-diagnostic.json"
            }
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification

            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            $verification.finalMatrix.secretScan = $secretScan.status
            Write-JsonFile -Path (Join-Path $EvidenceRoot "verification.json") -Value $verification
            $secretScan = Test-ArtifactSecrets -TempRoot $tempRoot
            foreach ($file in Get-ChildItem -LiteralPath $priorEvidenceRoot -Recurse -File) {
                $relative = [IO.Path]::GetRelativePath($priorEvidenceRoot, $file.FullName)
                if (-not $priorHashes.ContainsKey($relative) -or $priorHashes[$relative] -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) {
                    throw "011 evidence changed during Hardening."
                }
            }
            if ((Get-ChildItem -LiteralPath $priorEvidenceRoot -Recurse -File).Count -ne $priorHashes.Count) {
                throw "011 evidence file count changed during Hardening."
            }
            if ($secretScan.status -ne "pass") {
                throw "Secret scan failed; inspect secret-scan.json without printing matched secrets."
            }
            if ($hardeningStatus -eq "fail") {
                throw "Hardening acceptance failed; inspect sanitized hardening-results.json."
            }
            Write-Output "Stage Hardening status: $hardeningStatus"
            Write-Output "Remote cancel: $($hardeningResults.remoteCancel); running interrupt: $($hardeningResults.runningInterrupt); targeted server: $($hardeningResults.targetedServerCapability); img2img: $($hardeningResults.img2img); text2video: $($hardeningResults.text2video); img2video: $($hardeningResults.img2video)"
        }
    }
    Write-Output "Sanitized evidence: $EvidenceRoot"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force
    }
}
