[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Transport,
    [Parameter(Position = 1)]
    [string]$TransportValue,
    [switch]$SelfTest,
    [switch]$FailureCanary,
    [string]$FailureCanaryRoot
)

# PowerShell treats the spec's literal `--transport stdio` as two positional values.
if ($Transport -eq '--transport') { $Transport = $TransportValue }
elseif ($Transport -like '--transport=*') { $Transport = $Transport.Substring('--transport='.Length) }
elseif (-not [string]::IsNullOrEmpty($TransportValue)) { throw 'Unexpected positional argument.' }
if ($FailureCanary) {
    if ($SelfTest -or -not [string]::IsNullOrEmpty($Transport) -or [string]::IsNullOrEmpty($FailureCanaryRoot)) {
        throw 'Failure canary requires only -FailureCanary and -FailureCanaryRoot.'
    }
    $Transport = 'failure-canary'
}
elseif (-not [string]::IsNullOrEmpty($FailureCanaryRoot)) { throw 'FailureCanaryRoot requires -FailureCanary.' }
elseif ($SelfTest) {
    if (-not [string]::IsNullOrEmpty($Transport)) { throw 'Do not combine -SelfTest with --transport.' }
    $Transport = 'selftest'
}
elseif ($Transport -notin @('stdio', 'http')) { throw 'Specify --transport stdio or --transport http, or use -SelfTest.' }

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$settingsPath = Join-Path $repoRoot 'data/settings.json'
$serverProject = Join-Path $repoRoot 'CreatorFlow.McpTestServer/CreatorFlow.McpTestServer.csproj'
$coreProject = Join-Path $repoRoot 'CreatorFlow.Core/CreatorFlow.Core.csproj'
$tempRoot = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Temp/opencode'))
$tokenPrefix = $SelfTest ? 'canary' : 'm53'
$token = '{0}-{1}-{2}-{3}' -f $tokenPrefix, $Transport, [DateTime]::UtcNow.ToString('yyyyMMddHHmmss'), [Guid]::NewGuid().ToString('N').Substring(0, 12)
$runRoot = $FailureCanary ? [IO.Path]::GetFullPath($FailureCanaryRoot) : [IO.Path]::GetFullPath((Join-Path $tempRoot "m53-real-$token"))
$evidenceDir = ($SelfTest -or $FailureCanary) ? (Join-Path $runRoot 'outer-canary/evidence') : (Join-Path $PSScriptRoot "evidence/$Transport")
$serverOutput = Join-Path $runRoot 'server'
$harnessDir = Join-Path $runRoot 'harness'
$workspaceDir = Join-Path $runRoot 'workspace'
$buildLog = Join-Path $runRoot 'build.log'
$harnessLog = Join-Path $runRoot 'harness.log'
$succeeded = $false
$secrets = @()
$secretVariants = @()

# These are deliberately non-production sentinels. Their values must never reach evidence/logs.
$dummySecrets = @(
    'CF-M53-STDIO-DUMMY-9e810cb4d0a344f1',
    'CF-M53-HTTP-DUMMY-6f2815a2b4c94d7e',
    'CF-M53-PARENT-DUMMY-1a2b3c4d5e6f7089'
)
$failureCanarySecret = 'CF-M53-FAILURE-CANARY-"-nested-\-9ab4c6d8e0f2'

function Write-Utf8File {
    param([string]$Path, [string]$Content)
    [IO.File]::WriteAllText($Path, $Content, [Text.UTF8Encoding]::new($false))
}

function Get-ConfiguredSecrets {
    param([string]$Path)

    $values = [Collections.Generic.List[string]]::new()
    $settings = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
    $apiKeyProperty = $settings.PSObject.Properties['llmApiKey']
    if ($null -ne $apiKeyProperty -and -not [string]::IsNullOrEmpty([string]$apiKeyProperty.Value)) {
        $values.Add([string]$apiKeyProperty.Value)
    }
    $serversProperty = $settings.PSObject.Properties['mcpServers']
    if ($null -eq $serversProperty -or $null -eq $serversProperty.Value) { return $values.ToArray() }
    foreach ($server in @($serversProperty.Value)) {
        if ($null -eq $server) { continue }
        $environmentProperty = $server.PSObject.Properties['environment']
        if ($null -ne $environmentProperty -and $null -ne $environmentProperty.Value) {
            foreach ($property in $environmentProperty.Value.PSObject.Properties) {
                if (-not [string]::IsNullOrEmpty([string]$property.Value)) {
                    $values.Add([string]$property.Value)
                }
            }
        }
        $headersProperty = $server.PSObject.Properties['headers']
        if ($null -ne $headersProperty -and $null -ne $headersProperty.Value) {
            foreach ($property in $headersProperty.Value.PSObject.Properties) {
                if (-not [string]::IsNullOrEmpty([string]$property.Value)) {
                    $values.Add([string]$property.Value)
                }
            }
        }
    }
    return $values.ToArray()
}

$script:EscapedSecretDepth = 5

function Set-JsonHexCase {
    param([string]$Text, [bool]$Uppercase)
    return [regex]::Replace($Text, '\\u[0-9a-fA-F]{4}', {
        param($match)
        return $Uppercase ? $match.Value.ToUpperInvariant() : $match.Value.ToLowerInvariant()
    })
}

function Get-SecretVariants {
    param([string[]]$Secrets)

    $variants = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($secret in $Secrets) {
        if ([string]::IsNullOrEmpty($secret)) { continue }
        [void]$variants.Add($secret)
        foreach ($encoder in @('ConvertToJson', 'SystemTextJson')) {
            $current = $secret
            for ($depth = 1; $depth -le $script:EscapedSecretDepth; $depth++) {
                if ($encoder -eq 'ConvertToJson') {
                    $current = ConvertTo-Json -InputObject $current -Compress
                }
                else {
                    $current = [System.Text.Json.JsonSerializer]::Serialize($current, $current.GetType())
                }
                $forms = @($current)
                if ($current.Length -ge 2) { $forms += $current.Substring(1, $current.Length - 2) }
                foreach ($form in $forms) {
                    [void]$variants.Add($form)
                    [void]$variants.Add((Set-JsonHexCase -Text $form -Uppercase $true))
                    [void]$variants.Add((Set-JsonHexCase -Text $form -Uppercase $false))
                }
            }
        }
    }
    return @($variants | Where-Object { -not [string]::IsNullOrEmpty($_) } | Sort-Object Length -Descending)
}

function Protect-Text {
    param([AllowEmptyString()][string]$Text, [string[]]$Variants)
    $result = $Text
    foreach ($variant in $Variants) {
        if (-not [string]::IsNullOrEmpty($variant)) {
            $result = $result.Replace($variant, '[REDACTED]', [StringComparison]::OrdinalIgnoreCase)
        }
    }
    return $result
}

function Test-SecretVariant {
    param([AllowEmptyString()][string]$Text, [string[]]$Variants)
    foreach ($variant in $Variants) {
        if (-not [string]::IsNullOrEmpty($variant) -and
            $Text.IndexOf($variant, [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
    }
    return $false
}

function Invoke-OuterCanarySelfTest {
    param([string]$Root)

    $canarySecrets = @(
        'CF-CANARY-QUOTE-"-BACKSLASH-\-CONTROL-' + "`r`n`t" + '-UNICODE-đ-雪-😀',
        'CF-CANARY-NESTED-{"text":"quoted \\" and slash \\\\ and newline:\\n","unicode":"µ-😀"}'
    )
    $variants = @(Get-SecretVariants -Secrets $canarySecrets)
    $rawOnlyMissCount = 0
    $detectedVariantCount = 0
    $redactedVariantCount = 0
    $filesRedacted = 0
    foreach ($context in @('evidence', 'temp-log')) {
        $directory = Join-Path $Root $context
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        $path = Join-Path $directory ($context -eq 'evidence' ? 'canary.json' : 'canary.log')
        $lines = [Collections.Generic.List[string]]::new()
        foreach ($variant in $variants) {
            $line = "context=$context payload=$variant"
            if (-not (Test-SecretVariant -Text $line -Variants $variants)) {
                throw "Outer canary escaped variant was not detected in $context."
            }
            $detectedVariantCount++
            if (-not (Test-SecretVariant -Text $line -Variants $canarySecrets)) { $rawOnlyMissCount++ }
            $redacted = Protect-Text -Text $line -Variants $variants
            if (Test-SecretVariant -Text $redacted -Variants $variants) {
                throw "Outer canary escaped variant survived redaction in $context."
            }
            $redactedVariantCount++
            $lines.Add($line)
        }
        $payload = [string]::Join([Environment]::NewLine, $lines)
        Write-Utf8File -Path $path -Content $payload
        if (-not (Test-SecretVariant -Text ([IO.File]::ReadAllText($path)) -Variants $variants)) {
            throw "Outer canary file scan missed $context."
        }
        Write-Utf8File -Path $path -Content (Protect-Text -Text $payload -Variants $variants)
        if (Test-SecretVariant -Text ([IO.File]::ReadAllText($path)) -Variants $variants) {
            throw "Outer canary redacted file still contains a variant in $context."
        }
        $filesRedacted++
    }
    if ($rawOnlyMissCount -eq 0) { throw 'Outer canary did not prove a raw-only miss.' }
    $hexCaseVariantCount = @($variants | Where-Object { $_ -match '\\u[0-9a-fA-F]{4}' }).Count
    if ($hexCaseVariantCount -lt 2) { throw 'Outer canary did not exercise upper/lowercase JSON hex variants.' }
    return [pscustomobject]@{
        Status = 'PASS'
        RawOnlyMissCount = $rawOnlyMissCount
        DetectedVariantCount = $detectedVariantCount
        RedactedVariantCount = $redactedVariantCount
        VariantCountPerContext = $variants.Count
        HexCaseVariantCount = $hexCaseVariantCount
        EvidenceAndTempLogFilesRedacted = $filesRedacted
        EscapeDepth = $script:EscapedSecretDepth
        CaseInsensitive = $true
        RealSecretsUsed = $false
    }
}

function Assert-NoSecrets {
    param(
        [string]$Root,
        [IO.FileInfo[]]$Files,
        [string[]]$Secrets,
        [string]$Scope
    )

    $variants = @(Get-SecretVariants -Secrets $Secrets)
    $matches = [Collections.Generic.List[string]]::new()
    foreach ($file in $Files) {
        if ($null -eq $file -or -not $file.Exists) { continue }
        $content = [IO.File]::ReadAllText($file.FullName)
        if (Test-SecretVariant -Text $content -Variants $variants) {
            $matches.Add([IO.Path]::GetRelativePath($Root, $file.FullName))
        }
    }
    if ($matches.Count -gt 0) {
        $relativeFiles = ($matches | Sort-Object -Unique) -join ', '
        throw "Secret scan failed for $Scope in file(s): $relativeFiles"
    }
}

try {
    if (-not $SelfTest -and -not $FailureCanary -and -not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) {
        throw "LLM settings were not found at $settingsPath"
    }
    if (-not $SelfTest -and -not $FailureCanary -and -not (Test-Path -LiteralPath $serverProject -PathType Leaf)) {
        throw "MCP test server project was not found."
    }
    if (-not (Test-Path -LiteralPath $coreProject -PathType Leaf)) {
        throw "CreatorFlow.Core project was not found."
    }
    if (-not $runRoot.StartsWith($tempRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The acceptance run directory escaped the approved temporary root.'
    }

    [IO.Directory]::CreateDirectory($tempRoot) | Out-Null
    [IO.Directory]::CreateDirectory($serverOutput) | Out-Null
    [IO.Directory]::CreateDirectory($harnessDir) | Out-Null
    [IO.Directory]::CreateDirectory($workspaceDir) | Out-Null
    [IO.Directory]::CreateDirectory($evidenceDir) | Out-Null
    $outerCanary = Invoke-OuterCanarySelfTest -Root (Join-Path $runRoot 'outer-canary')

    $secrets = @($dummySecrets)
    if ($FailureCanary) { $secrets += $failureCanarySecret }
    elseif (-not $SelfTest) { $secrets += @(Get-ConfiguredSecrets -Path $settingsPath) }
    $secrets = @($secrets | Where-Object { -not [string]::IsNullOrEmpty($_) } | Sort-Object -Unique)
    $secretVariants = @(Get-SecretVariants -Secrets $secrets)

    if ($FailureCanary) {
        $nestedFailureSecret = ConvertTo-Json -InputObject (ConvertTo-Json -InputObject $failureCanarySecret -Compress) -Compress
        $rawFailurePayload = "raw=$failureCanarySecret`nnested=$nestedFailureSecret"
        Write-Utf8File -Path $buildLog -Content $rawFailurePayload
        Write-Utf8File -Path $harnessLog -Content $rawFailurePayload
        Write-Utf8File -Path (Join-Path $runRoot 'http-server.stdout.log') -Content $rawFailurePayload
        Write-Utf8File -Path (Join-Path $evidenceDir 'failure.json') -Content $rawFailurePayload
        throw 'Intentional failure-path retention canary.'
    }

    if (-not $SelfTest) {
        $buildLines = & dotnet build $serverProject --configuration Debug --output $serverOutput --nologo --verbosity minimal 2>&1
        $buildExitCode = $LASTEXITCODE
        $buildLines | ForEach-Object { Protect-Text -Text $_.ToString() -Variants $secretVariants } | Set-Content -LiteralPath $buildLog -Encoding utf8
        if ($buildExitCode -ne 0) {
            throw "MCP test server build failed with exit code $buildExitCode. See temporary build log."
        }
    }

    $serverDll = Join-Path $serverOutput 'CreatorFlow.McpTestServer.dll'
    if (-not $SelfTest -and -not $FailureCanary -and -not (Test-Path -LiteralPath $serverDll -PathType Leaf)) {
        throw 'MCP test server DLL was not produced.'
    }

    $escapedCoreProject = [Security.SecurityElement]::Escape($coreProject)
    $harnessProject = Join-Path $harnessDir 'RealAcceptance.csproj'
    Write-Utf8File -Path $harnessProject -Content @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$escapedCoreProject" />
  </ItemGroup>
</Project>
"@

    $harnessSource = Join-Path $harnessDir 'Program.cs'
    Write-Utf8File -Path $harnessSource -Content @'
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CreatorFlow.Core.Agents;
using CreatorFlow.Core.Mcp;
using CreatorFlow.Core.Workspace;
using Microsoft.Extensions.AI;

const string StdioDummySecret = "CF-M53-STDIO-DUMMY-9e810cb4d0a344f1";
const string HttpDummySecret = "CF-M53-HTTP-DUMMY-6f2815a2b4c94d7e";
const string ParentDummySecret = "CF-M53-PARENT-DUMMY-1a2b3c4d5e6f7089";
const string ExpectedToolId = "mcp__acceptance__echo";

string RequiredArgument(string name)
{
    for (var index = 0; index < args.Length - 1; index++)
    {
        if (args[index] == name) return args[index + 1];
    }
    throw new ArgumentException($"Missing required argument {name}.");
}

if (args.Contains("--self-test", StringComparer.Ordinal))
{
    var summary = HarnessCanarySelfTest.Run(Path.GetFullPath(RequiredArgument("--run-root")));
    Console.WriteLine(JsonSerializer.Serialize(summary));
    return;
}

var transport = RequiredArgument("--transport");
var settingsPath = Path.GetFullPath(RequiredArgument("--settings"));
var serverDll = Path.GetFullPath(RequiredArgument("--server-dll"));
var runRoot = Path.GetFullPath(RequiredArgument("--run-root"));
var workspace = Path.GetFullPath(RequiredArgument("--workspace"));
var evidence = Path.GetFullPath(RequiredArgument("--evidence"));
var token = RequiredArgument("--token");
if (transport is not ("stdio" or "http")) throw new ArgumentException("Unknown acceptance transport.");
if (!File.Exists(settingsPath)) throw new FileNotFoundException("LLM settings were not found.", settingsPath);
if (!File.Exists(serverDll)) throw new FileNotFoundException("MCP test server DLL was not found.", serverDll);
Directory.CreateDirectory(workspace);
Directory.CreateDirectory(evidence);

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
};
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
var acceptanceLogPath = Path.Combine(evidence, "acceptance.log");
File.WriteAllText(acceptanceLogPath, "", utf8);

// Load the real LLM settings without printing or copying them into the harness directory.
var llmSettings = AppSettings.Load(settingsPath);
var secrets = new List<string> { StdioDummySecret, HttpDummySecret, ParentDummySecret };
if (!string.IsNullOrEmpty(llmSettings.LlmApiKey)) secrets.Add(llmSettings.LlmApiKey);
foreach (var configured in llmSettings.McpServers ?? [])
{
    if (configured.Environment is not null) secrets.AddRange(configured.Environment.Values.Where(value => !string.IsNullOrEmpty(value)));
    if (configured.Headers is not null) secrets.AddRange(configured.Headers.Values.Where(value => !string.IsNullOrEmpty(value)));
}
var orderedSecrets = secrets.Where(value => !string.IsNullOrEmpty(value))
    .Distinct(StringComparer.Ordinal)
    .OrderByDescending(value => value.Length)
    .ThenBy(value => value, StringComparer.Ordinal)
    .ToArray();
var secretVariants = SecretProtection.BuildVariants(orderedSecrets);

string Safe(string? text) => SecretProtection.Redact(text, secretVariants);

void Log(string message)
{
    var line = $"{DateTime.UtcNow:O} {Safe(message)}";
    File.AppendAllText(acceptanceLogPath, line + Environment.NewLine, utf8);
    Console.WriteLine(line);
}

async Task WriteJsonAsync<T>(string path, T value)
{
    var json = SecretProtection.SerializeRedacted(value, jsonOptions, secretVariants);
    await File.WriteAllTextAsync(path, json, utf8).ConfigureAwait(false);
}

var harnessCanary = HarnessCanarySelfTest.Run(Path.Combine(runRoot, "harness-canary"));
var message = $"real-mcp-echo:{token}";
var harnessPid = Environment.ProcessId;
var baselinePids = transport == "stdio"
    ? ProcessTree.CaptureDescendants(harnessPid).Select(process => process.Pid).ToHashSet()
    : [];
var observedStdio = new Dictionary<int, ProcessObservation>();
var stdioRootPid = 0;
var stdioProcessesExited = transport != "stdio";
var managerDisposed = false;
var httpServerPid = 0;
var httpServerExited = transport != "http";
McpConnectionManager? manager = null;
IChatClient? chatClient = null;
Process? httpProcess = null;
Task httpStdout = Task.CompletedTask;
Task httpStderr = Task.CompletedTask;
McpServerDefinition? server = null;
McpDiscoveryResult? discovery = null;
AgentSession? session = null;
McpCallAudit? audit = null;
string response = "";
int auditCount = 0;
int doneAuditCount = 0;
int deniedOrFailureCallCount = 0;
int snapshotToolCount = 0;
bool sessionContainsToken = false;
bool responseContainsToken = false;
bool auditArgumentsContainToken = false;
bool auditResultContainToken = false;
Exception? failure = null;

void CaptureStdioProcesses()
{
    if (transport != "stdio") return;
    var current = ProcessTree.CaptureDescendants(harnessPid)
        .Where(process => !baselinePids.Contains(process.Pid))
        .ToArray();
    foreach (var process in current) observedStdio[process.Pid] = process;
    var roots = current.Where(process => process.ParentPid == harnessPid).ToArray();
    if (stdioRootPid == 0 && roots.Length == 1) stdioRootPid = roots[0].Pid;
    if (roots.Length > 1 || (stdioRootPid != 0 && roots.Any(root => root.Pid != stdioRootPid)))
        throw new InvalidDataException("Could not uniquely identify the stdio root process owned by the acceptance harness.");
}

async Task<bool> WaitForStdioCleanupAsync()
{
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    while (true)
    {
        CaptureStdioProcesses();
        var remaining = ProcessTree.CaptureDescendants(harnessPid)
            .Where(process => !baselinePids.Contains(process.Pid))
            .ToArray();
        foreach (var process in remaining) observedStdio[process.Pid] = process;
        if (remaining.Length == 0 && observedStdio.Values.All(ProcessTree.HasExited)) return true;
        if (DateTime.UtcNow >= deadline) return false;
        await Task.Delay(100).ConfigureAwait(false);
    }
}

try
{
    Log($"Starting {transport} real-model acceptance; token={token}.");
    server = new McpServerDefinition
    {
        Id = "acceptance",
        Name = "M5.3 real acceptance",
        Enabled = true,
        Transport = transport == "stdio" ? McpTransportType.Stdio : McpTransportType.StreamableHttp,
        EnabledTools = [ExpectedToolId],
        ConnectTimeoutSeconds = 20,
        CallTimeoutSeconds = 90,
    };

    if (transport == "stdio")
    {
        server.Command = "dotnet";
        server.Arguments = [serverDll, "--transport", "stdio"];
        server.WorkingDirectory = Path.GetDirectoryName(serverDll);
        server.Environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CREATORFLOW_ACCEPTANCE_MCP_CREDENTIAL"] = StdioDummySecret,
        };
        Environment.SetEnvironmentVariable("CREATORFLOW_ACCEPTANCE_PARENT_ONLY", ParentDummySecret);
    }
    else
    {
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(serverDll)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(serverDll);
        startInfo.ArgumentList.Add("--transport");
        startInfo.ArgumentList.Add("http");
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:0");
        httpProcess = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the real HTTP MCP server.");
        httpServerPid = httpProcess.Id;
        httpStdout = PumpServerOutputAsync(httpProcess.StandardOutput, Path.Combine(runRoot, "http-server.stdout.log"), ready, Safe, expectReady: true);
        httpStderr = PumpServerOutputAsync(httpProcess.StandardError, Path.Combine(runRoot, "http-server.stderr.log"), ready, Safe, expectReady: false);
        server.Url = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        server.Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {HttpDummySecret}",
        };
        Log($"Real Streamable HTTP server ready on loopback; PID={httpServerPid}.");
    }

    // MCP mutations use an isolated in-memory settings instance; data/settings.json is never rewritten.
    var store = new McpConfigurationStore(new AppSettings { McpServers = [] });
    store.Save(server);
    server = store.GetRequired("acceptance");
    manager = new McpConnectionManager(store);
    var files = new WorkspaceFiles(workspace);
    var sessions = new AgentSessionStore(files);
    session = await sessions.CreateAsync($"M5.3 {transport} acceptance {token}").ConfigureAwait(false);

    using (var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
    {
        discovery = await manager.DiscoverAsync("acceptance", connectTimeout.Token).ConfigureAwait(false);
    }
    if (discovery.Error is not null) throw new InvalidOperationException($"MCP discovery failed: {Safe(discovery.Error)}");
    if (discovery.Tools.Count(tool => tool.OriginalName == "echo") != 1)
        throw new InvalidDataException("Discovery did not contain exactly one original echo tool.");
    if (discovery.Tools.Count(tool => tool.Enabled) != 1 || !discovery.Tools.Single(tool => tool.Enabled).ExposedId.Equals(ExpectedToolId, StringComparison.Ordinal))
        throw new InvalidDataException("Discovery policy did not leave exactly mcp__acceptance__echo enabled.");

    var gateway = new McpToolGateway(store, manager);
    var snapshot = await gateway.CreateInteractiveSnapshotAsync(files, session.Id, CancellationToken.None).ConfigureAwait(false);
    snapshotToolCount = snapshot.Tools.Count;
    if (snapshot.Failures.Count != 0 || snapshotToolCount != 1 || snapshot.Tools[0].Name != ExpectedToolId)
        throw new InvalidDataException("The interactive snapshot did not expose exactly the expected policy-wrapped echo tool.");
    CaptureStdioProcesses();
    if (transport == "stdio" && stdioRootPid == 0)
        throw new InvalidDataException("The real stdio root process was not observable before model invocation.");
    Log($"Discovered {discovery.Tools.Count} tools; snapshot exposes only {ExpectedToolId}.");

    chatClient = LlmClientFactory.Create(llmSettings);
    var runtime = new AgentRuntime(chatClient, sessions);
    var prompt = $"Call the tool named {ExpectedToolId} exactly once with its text argument exactly '{message}'. " +
                 "Do not call any other tool and do not call echo more than once. " +
                 "After receiving the tool result, reply with exactly the returned text and nothing else.";
    var streamed = new StringBuilder();
    using (var modelTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
    {
        await foreach (var chunk in runtime.SendAsync(session, prompt, snapshot.Tools.ToList(), systemInstructions: null, ct: modelTimeout.Token).ConfigureAwait(false))
            streamed.Append(chunk);
    }
    response = streamed.ToString();
    responseContainsToken = response.Contains(token, StringComparison.Ordinal);
    Log("Real model response completed.");

    session = await sessions.LoadAsync(session.Id).ConfigureAwait(false);
    sessionContainsToken = session.Messages.Any(item => item.Content.Contains(token, StringComparison.Ordinal));
    var audits = await new McpCallAuditStore(files).ListBySessionAsync(session.Id).ConfigureAwait(false);
    auditCount = audits.Count;
    doneAuditCount = audits.Count(item => item.Status == McpCallAuditStatus.Done);
    deniedOrFailureCallCount = audits.Count(item => item.Status is McpCallAuditStatus.Denied or McpCallAuditStatus.Error);
    if (auditCount != 1 || doneAuditCount != 1 || deniedOrFailureCallCount != 0)
        throw new InvalidDataException($"Expected exactly one Done audit and no denied/failure calls; got total={auditCount}, done={doneAuditCount}, deniedOrFailure={deniedOrFailureCallCount}.");
    audit = audits[0];
    if (audit.OriginalName != "echo" || audit.ExposedId != ExpectedToolId || audit.ServerId != "acceptance")
        throw new InvalidDataException("The audit did not preserve the expected server, original protocol name, and exposed identity.");
    auditArgumentsContainToken = audit.ArgumentsPreview.Contains(token, StringComparison.Ordinal);
    auditResultContainToken = audit.ResultPreview.Contains(token, StringComparison.Ordinal);
    if (!sessionContainsToken || !responseContainsToken || !auditArgumentsContainToken || !auditResultContainToken)
        throw new InvalidDataException("The unique token was not preserved across session, response, audit arguments, and audit result.");
    if (stdioRootPid != 0) Log($"Real stdio root PID={stdioRootPid}; observed process count={observedStdio.Count}.");
}
catch (Exception error)
{
    failure = error;
}
finally
{
    try
    {
        if (transport == "stdio") CaptureStdioProcesses();
    }
    catch (Exception error)
    {
        failure ??= error;
    }

    try
    {
        if (manager is not null)
        {
            await manager.DisposeAsync().ConfigureAwait(false);
            managerDisposed = true;
            Log("MCP connection manager disposed.");
        }
    }
    catch (Exception error)
    {
        failure ??= error;
    }

    if (transport == "stdio")
    {
        try
        {
            stdioProcessesExited = managerDisposed && await WaitForStdioCleanupAsync().ConfigureAwait(false);
            if (!stdioProcessesExited) failure ??= new InvalidOperationException("The stdio root/child processes did not all exit after manager disposal.");
            else Log($"Stdio root/child cleanup verified for {observedStdio.Count} observed process(es).");
        }
        catch (Exception error)
        {
            failure ??= error;
        }
        Environment.SetEnvironmentVariable("CREATORFLOW_ACCEPTANCE_PARENT_ONLY", null);
    }

    if (httpProcess is not null)
    {
        try
        {
            if (!httpProcess.HasExited) httpProcess.Kill(entireProcessTree: true);
            await httpProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            httpServerExited = httpProcess.HasExited;
            await Task.WhenAll(httpStdout, httpStderr).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (!httpServerExited) failure ??= new InvalidOperationException("The owned HTTP test server did not exit during fixture cleanup.");
            else Log($"HTTP test server PID={httpServerPid} cleanup verified.");
        }
        catch (Exception error)
        {
            failure ??= error;
        }
        finally
        {
            httpProcess.Dispose();
        }
    }

    if (chatClient is IDisposable disposable) disposable.Dispose();
}

var sanitizedServer = server is null ? null : new
{
    server.Id,
    server.Name,
    server.Enabled,
    server.Transport,
    Command = transport == "stdio" ? server.Command : null,
    Arguments = transport == "stdio"
        ? server.Arguments?.Select(argument => argument == serverDll ? "<test-server-output>/CreatorFlow.McpTestServer.dll" : argument).ToArray()
        : null,
    WorkingDirectory = transport == "stdio" ? "<test-server-output>" : null,
    Environment = transport == "stdio"
        ? server.Environment?.ToDictionary(pair => pair.Key, _ => "[REDACTED]", StringComparer.Ordinal)
        : null,
    Url = transport == "http" ? server.Url : null,
    Headers = transport == "http"
        ? server.Headers?.ToDictionary(pair => pair.Key, _ => "[REDACTED]", StringComparer.OrdinalIgnoreCase)
        : null,
    server.EnabledTools,
    server.ConnectTimeoutSeconds,
    server.CallTimeoutSeconds,
};

if (sanitizedServer is not null) await WriteJsonAsync(Path.Combine(evidence, "server.json"), sanitizedServer).ConfigureAwait(false);
if (discovery is not null) await WriteJsonAsync(Path.Combine(evidence, "discovered-tools.json"), discovery).ConfigureAwait(false);
if (session is not null) await WriteJsonAsync(Path.Combine(evidence, "agent-session.json"), session).ConfigureAwait(false);
if (audit is not null) await WriteJsonAsync(Path.Combine(evidence, "mcp-call.json"), audit).ConfigureAwait(false);

var scanFlags = SecretScanGate.Run(
    failure is not null,
    evidence,
    Directory.EnumerateFiles(evidence, "*", SearchOption.AllDirectories),
    runRoot,
    Directory.EnumerateFiles(runRoot, "*.log", SearchOption.AllDirectories),
    secretVariants);
var evidenceSecretScanPassed = scanFlags.EvidenceSecretScanPassed;
var harnessOwnedTemporaryLogSecretScanPassed = scanFlags.TemporaryLogSecretScanPassed;

var verification = new
{
    SchemaVersion = 1,
    Transport = transport,
    Status = failure is null ? "PASS" : "FAIL",
    Token = token,
    SessionId = session?.Id,
    RealModelInvocationCompleted = responseContainsToken,
    ExpectedToolId,
    SnapshotToolCount = snapshotToolCount,
    AuditCount = auditCount,
    DoneAuditCount = doneAuditCount,
    DeniedOrFailureCallCount = deniedOrFailureCallCount,
    OriginalProtocolName = audit?.OriginalName,
    OriginalProtocolNamePreserved = audit?.OriginalName == "echo",
    SessionContainsToken = sessionContainsToken,
    ResponseContainsToken = responseContainsToken,
    AuditArgumentsContainToken = auditArgumentsContainToken,
    AuditResultContainsToken = auditResultContainToken,
    ManagerDisposed = managerDisposed,
    StdioRootProcessId = transport == "stdio" ? (int?)stdioRootPid : null,
    StdioObservedProcessIds = transport == "stdio" ? observedStdio.Keys.Order().ToArray() : null,
    StdioRootAndChildrenExited = transport == "stdio" ? (bool?)stdioProcessesExited : null,
    HttpServerProcessId = transport == "http" ? (int?)httpServerPid : null,
    HttpServerProcessExited = transport == "http" ? (bool?)httpServerExited : null,
    EvidenceSecretScanPassed = evidenceSecretScanPassed,
    HarnessOwnedTemporaryLogSecretScanPassed = harnessOwnedTemporaryLogSecretScanPassed,
    EscapedVariantScanDepth = SecretProtection.EscapeDepth,
    EscapedVariantScanCaseInsensitive = true,
    HarnessCanarySelfTest = harnessCanary,
    Error = failure is null ? null : Safe($"{failure.GetType().Name}: {failure.Message}"),
};

await WriteJsonAsync(Path.Combine(evidence, "verification.json"), verification).ConfigureAwait(false);
SecretScanGate.AssertNoSecrets(
    evidence,
    Directory.EnumerateFiles(evidence, "*", SearchOption.AllDirectories),
    secretVariants,
    "final source evidence");

if (failure is not null)
{
    Log($"FAIL {failure.GetType().Name}: {failure.Message}");
    Environment.ExitCode = 1;
    return;
}

Log($"PASS {transport}: one real {ExpectedToolId} call, one Done audit, original name echo, cleanup verified.");
Console.WriteLine(JsonSerializer.Serialize(new { transport, status = "PASS", verification = Path.Combine(evidence, "verification.json") }));

static async Task PumpServerOutputAsync(
    StreamReader reader,
    string path,
    TaskCompletionSource<string> ready,
    Func<string?, string> safe,
    bool expectReady)
{
    try
    {
        await using var writer = new StreamWriter(path, append: true, Encoding.UTF8);
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (expectReady && line.StartsWith("READY http://", StringComparison.Ordinal))
            {
                ready.TrySetResult(line["READY ".Length..]);
                continue;
            }
            await writer.WriteLineAsync(safe(line)).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }
        if (expectReady && !ready.Task.IsCompleted)
            ready.TrySetException(new InvalidOperationException("The HTTP MCP server exited before reporting READY."));
    }
    catch (Exception error)
    {
        if (expectReady) ready.TrySetException(error);
    }
    finally
    {
        reader.Dispose();
    }
}

internal sealed record SecretScanFlags(
    bool EvidenceSecretScanPassed,
    bool TemporaryLogSecretScanPassed);

internal static class SecretScanGate
{
    public static SecretScanFlags Run(
        bool operationFailed,
        string evidenceRoot,
        IEnumerable<string> evidenceFiles,
        string temporaryLogRoot,
        IEnumerable<string> temporaryLogFiles,
        IEnumerable<string> variants)
    {
        if (operationFailed) return new SecretScanFlags(false, false);
        AssertNoSecrets(evidenceRoot, evidenceFiles, variants, "source evidence before verification");
        var evidenceSecretScanPassed = true;
        AssertNoSecrets(temporaryLogRoot, temporaryLogFiles, variants, "harness-owned temporary logs");
        return new SecretScanFlags(evidenceSecretScanPassed, TemporaryLogSecretScanPassed: true);
    }

    public static void AssertNoSecrets(
        string root,
        IEnumerable<string> files,
        IEnumerable<string> variants,
        string scope)
    {
        var matches = new List<string>();
        foreach (var file in files.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var content = File.ReadAllText(file);
            if (SecretProtection.ContainsSecret(content, variants))
                matches.Add(Path.GetRelativePath(root, file));
        }
        if (matches.Count > 0)
            throw new InvalidDataException($"Secret scan failed for {scope}: {string.Join(", ", matches.Order(StringComparer.Ordinal))}");
    }
}

internal sealed record CanarySummary(
    string Status,
    int RawOnlyMissCount,
    int DetectedVariantCount,
    int RedactedVariantCount,
    int VariantCountPerContext,
    int HexCaseVariantCount,
    int EvidenceAndTempLogFilesRedacted,
    int EscapeDepth,
    bool CaseInsensitive,
    bool RealSecretsUsed);

internal static class SecretProtection
{
    public const int EscapeDepth = 5;
    private static readonly Regex JsonHex = new(
        "\\\\u[0-9a-fA-F]{4}",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    public static string[] BuildVariants(IEnumerable<string> secrets)
    {
        var variants = new HashSet<string>(StringComparer.Ordinal);
        foreach (var secret in secrets.Where(value => !string.IsNullOrEmpty(value)))
        {
            AddWithHexCases(secret);
            var current = secret;
            for (var depth = 1; depth <= EscapeDepth; depth++)
            {
                current = JsonSerializer.Serialize(current);
                AddWithHexCases(current);
                if (current.Length >= 2) AddWithHexCases(current[1..^1]);
            }
        }

        return variants.Where(value => !string.IsNullOrEmpty(value))
            .OrderByDescending(value => value.Length)
            .ThenBy(value => value, StringComparer.Ordinal)
            .ToArray();

        void AddWithHexCases(string value)
        {
            variants.Add(value);
            variants.Add(JsonHex.Replace(value, match => match.Value.ToUpperInvariant()));
            variants.Add(JsonHex.Replace(value, match => match.Value.ToLowerInvariant()));
        }
    }

    public static string Redact(string? text, IEnumerable<string> variants)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var result = text;
        foreach (var variant in variants.Where(value => !string.IsNullOrEmpty(value)))
            result = result.Replace(variant, "[REDACTED]", StringComparison.OrdinalIgnoreCase);
        return result;
    }

    public static bool ContainsSecret(string? text, IEnumerable<string> variants)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return variants.Any(variant => !string.IsNullOrEmpty(variant) &&
            text.Contains(variant, StringComparison.OrdinalIgnoreCase));
    }

    public static string SerializeRedacted<T>(
        T value,
        JsonSerializerOptions options,
        IEnumerable<string> variants)
    {
        var node = JsonSerializer.SerializeToNode(value, options);
        RedactNode(node, variants);
        return Redact(node?.ToJsonString(options) ?? "null", variants);
    }

    private static void RedactNode(JsonNode? node, IEnumerable<string> variants)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToArray())
            {
                if (property.Value is JsonValue value && value.TryGetValue<string>(out var text))
                    obj[property.Key] = JsonValue.Create(Redact(text, variants));
                else
                    RedactNode(property.Value, variants);
            }
        }
        else if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                if (array[index] is JsonValue value && value.TryGetValue<string>(out var text))
                    array[index] = JsonValue.Create(Redact(text, variants));
                else
                    RedactNode(array[index], variants);
            }
        }
    }
}

internal static class HarnessCanarySelfTest
{
    public static CanarySummary Run(string root)
    {
        string[] canarySecrets =
        [
            "CF-CANARY-QUOTE-\"-BACKSLASH-\\-CONTROL-\r\n\t-UNICODE-đ-雪-😀",
            "CF-CANARY-NESTED-{\"text\":\"quoted \\\" and slash \\\\ and newline:\\n\",\"unicode\":\"µ-😀\"}",
        ];
        var variants = SecretProtection.BuildVariants(canarySecrets);
        var rawOnlyMissCount = 0;
        var detectedVariantCount = 0;
        var redactedVariantCount = 0;
        var filesRedacted = 0;
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        foreach (var context in new[] { "evidence", "temp-log" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, context)).FullName;
            var path = Path.Combine(directory, context == "evidence" ? "canary.json" : "canary.log");
            var lines = new List<string>();
            foreach (var variant in variants)
            {
                var line = $"context={context} payload={variant}";
                if (!SecretProtection.ContainsSecret(line, variants))
                    throw new InvalidDataException($"Harness canary escaped variant was not detected in {context}.");
                detectedVariantCount++;
                if (!SecretProtection.ContainsSecret(line, canarySecrets)) rawOnlyMissCount++;
                var redacted = SecretProtection.Redact(line, variants);
                if (SecretProtection.ContainsSecret(redacted, variants))
                    throw new InvalidDataException($"Harness canary escaped variant survived redaction in {context}.");
                redactedVariantCount++;
                lines.Add(line);
            }

            var payload = string.Join(Environment.NewLine, lines);
            File.WriteAllText(path, payload, utf8);
            if (!SecretProtection.ContainsSecret(File.ReadAllText(path), variants))
                throw new InvalidDataException($"Harness canary file scan missed {context}.");
            File.WriteAllText(path, SecretProtection.Redact(payload, variants), utf8);
            if (SecretProtection.ContainsSecret(File.ReadAllText(path), variants))
                throw new InvalidDataException($"Harness canary redacted file still contains a variant in {context}.");
            filesRedacted++;
        }

        if (rawOnlyMissCount == 0) throw new InvalidDataException("Harness canary did not prove a raw-only miss.");
        var hexCaseVariantCount = variants.Count(variant => Regex.IsMatch(variant, "\\\\u[0-9a-fA-F]{4}"));
        if (hexCaseVariantCount < 2)
            throw new InvalidDataException("Harness canary did not exercise upper/lowercase JSON hex variants.");

        var gateDirectory = Directory.CreateDirectory(Path.Combine(root, "scan-gate")).FullName;
        var gateEvidence = Path.Combine(gateDirectory, "evidence.json");
        var gateLog = Path.Combine(gateDirectory, "harness.log");
        var gatePayload = $"raw={canarySecrets[0]}; nested={variants[0]}";
        File.WriteAllText(gateEvidence, gatePayload, utf8);
        File.WriteAllText(gateLog, gatePayload, utf8);
        var skippedFlags = SecretScanGate.Run(
            operationFailed: true,
            gateDirectory,
            [gateEvidence],
            gateDirectory,
            [gateLog],
            variants);
        if (skippedFlags.EvidenceSecretScanPassed || skippedFlags.TemporaryLogSecretScanPassed)
            throw new InvalidDataException("Failure-path scan flags were set without scans.");
        var rawScanRejected = false;
        try
        {
            _ = SecretScanGate.Run(false, gateDirectory, [gateEvidence], gateDirectory, [gateLog], variants);
        }
        catch (InvalidDataException)
        {
            rawScanRejected = true;
        }
        if (!rawScanRejected) throw new InvalidDataException("Raw canary data did not fail the scan gate.");
        File.WriteAllText(gateEvidence, SecretProtection.Redact(gatePayload, variants), utf8);
        File.WriteAllText(gateLog, SecretProtection.Redact(gatePayload, variants), utf8);
        var completedFlags = SecretScanGate.Run(false, gateDirectory, [gateEvidence], gateDirectory, [gateLog], variants);
        if (!completedFlags.EvidenceSecretScanPassed || !completedFlags.TemporaryLogSecretScanPassed)
            throw new InvalidDataException("Completed scans did not set both pass flags.");

        return new CanarySummary(
            "PASS",
            rawOnlyMissCount,
            detectedVariantCount,
            redactedVariantCount,
            variants.Length,
            hexCaseVariantCount,
            filesRedacted,
            SecretProtection.EscapeDepth,
            CaseInsensitive: true,
            RealSecretsUsed: false);
    }
}

internal sealed record ProcessObservation(int Pid, int ParentPid, DateTime StartTimeUtc);

internal static class ProcessTree
{
    private const uint Th32CsSnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    public static IReadOnlyList<ProcessObservation> CaptureDescendants(int rootPid)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Stdio PID acceptance currently requires the Windows process snapshot API.");
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == InvalidHandleValue) throw new InvalidOperationException("Could not snapshot processes for stdio cleanup verification.");
        var parentByPid = new Dictionary<int, int>();
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snapshot, ref entry)) return [];
            do
            {
                parentByPid[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
            } while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        var descendants = new List<ProcessObservation>();
        var frontier = new Queue<int>();
        frontier.Enqueue(rootPid);
        var visited = new HashSet<int> { rootPid };
        while (frontier.Count > 0)
        {
            var parent = frontier.Dequeue();
            foreach (var pair in parentByPid.Where(pair => pair.Value == parent).OrderBy(pair => pair.Key))
            {
                if (!visited.Add(pair.Key)) continue;
                try
                {
                    using var process = Process.GetProcessById(pair.Key);
                    descendants.Add(new ProcessObservation(pair.Key, pair.Value, process.StartTime.ToUniversalTime()));
                    frontier.Enqueue(pair.Key);
                }
                catch (ArgumentException)
                {
                    // The process exited between snapshot and inspection.
                }
            }
        }
        return descendants;
    }

    public static bool HasExited(ProcessObservation observation)
    {
        try
        {
            using var process = Process.GetProcessById(observation.Pid);
            if (process.StartTime.ToUniversalTime() != observation.StartTimeUtc) return true;
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
'@

    if ($SelfTest) {
        $harnessArguments = @(
            'run', '--project', $harnessProject, '--configuration', 'Debug', '--',
            '--self-test', '--run-root', (Join-Path $runRoot 'harness-canary')
        )
    }
    else {
        $harnessArguments = @(
            'run', '--project', $harnessProject, '--configuration', 'Debug', '--',
            '--transport', $Transport,
            '--settings', $settingsPath,
            '--server-dll', $serverDll,
            '--run-root', $runRoot,
            '--workspace', $workspaceDir,
            '--evidence', $evidenceDir,
            '--token', $token
        )
    }
    $harnessLines = & dotnet @harnessArguments 2>&1
    $harnessExitCode = $LASTEXITCODE
    $harnessLines | ForEach-Object { Protect-Text -Text $_.ToString() -Variants $secretVariants } | Set-Content -LiteralPath $harnessLog -Encoding utf8

    if ($SelfTest) {
        if ($harnessExitCode -ne 0) { throw "Harness canary self-test failed with exit code $harnessExitCode." }
        $lastOutputLine = ($harnessLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_.ToString()) } | Select-Object -Last 1).ToString()
        $harnessCanary = $lastOutputLine | ConvertFrom-Json
        if ($outerCanary.Status -ne 'PASS' -or $harnessCanary.Status -ne 'PASS') { throw 'Canary self-test did not pass both layers.' }

        $failureRoot = Join-Path $runRoot 'retained-failure'
        $failureOutput = & pwsh -NoProfile -File $PSCommandPath -FailureCanary -FailureCanaryRoot $failureRoot 2>&1
        $failureExitCode = $LASTEXITCODE
        if ($failureExitCode -eq 0) { throw 'Failure-path canary unexpectedly succeeded.' }
        $retainedFailureFiles = @(Get-ChildItem -LiteralPath $failureRoot -Recurse -File)
        if ($retainedFailureFiles.Count -lt 4) { throw 'Failure-path canary did not retain its expected artifacts.' }
        Assert-NoSecrets -Root $failureRoot -Files $retainedFailureFiles -Secrets @($failureCanarySecret) -Scope 'failure-retention canary'
        foreach ($verificationFile in @($retainedFailureFiles | Where-Object { $_.Name -eq 'verification.json' })) {
            $failedVerification = [IO.File]::ReadAllText($verificationFile.FullName) | ConvertFrom-Json
            if ($failedVerification.evidenceSecretScanPassed -or $failedVerification.harnessOwnedTemporaryLogSecretScanPassed -or
                $failedVerification.sourceEvidenceSecretScanPassed -or $failedVerification.temporaryLogSecretScanPassed) {
                throw 'A failure artifact marked a secret scan as passed without a completed scan.'
            }
        }

        $succeeded = $true
        [pscustomobject]@{
            status = 'PASS'
            rawOnlyMissCount = $outerCanary.RawOnlyMissCount + $harnessCanary.RawOnlyMissCount
            powerShell = $outerCanary
            harness = $harnessCanary
            failureRetention = [pscustomobject]@{
                status = 'PASS'
                retainedFileCount = $retainedFailureFiles.Count
                rawSecretRetained = $false
                scanPassFlagsPrecededScans = $false
            }
        } | ConvertTo-Json -Depth 10 -Compress
        return
    }

    $evidenceFiles = @(Get-ChildItem -LiteralPath $evidenceDir -Recurse -File)
    $temporaryLogs = @(Get-ChildItem -LiteralPath $runRoot -Recurse -File | Where-Object { $_.Extension -eq '.log' })
    Assert-NoSecrets -Root $evidenceDir -Files $evidenceFiles -Secrets $secrets -Scope 'source evidence'
    Assert-NoSecrets -Root $runRoot -Files $temporaryLogs -Secrets $secrets -Scope 'temporary logs'

    $verificationPath = Join-Path $evidenceDir 'verification.json'
    if (-not (Test-Path -LiteralPath $verificationPath -PathType Leaf)) {
        throw 'The harness did not produce verification.json.'
    }
    $verification = [IO.File]::ReadAllText($verificationPath) | ConvertFrom-Json
    $verification | Add-Member -Force -NotePropertyName sourceEvidenceSecretScanPassed -NotePropertyValue $true
    $verification | Add-Member -Force -NotePropertyName temporaryLogSecretScanPassed -NotePropertyValue $true
    $verification | Add-Member -Force -NotePropertyName scannedEvidenceFileCount -NotePropertyValue $evidenceFiles.Count
    $verification | Add-Member -Force -NotePropertyName scannedTemporaryLogFileCount -NotePropertyValue $temporaryLogs.Count
    $verification | Add-Member -Force -NotePropertyName outerEscapedVariantScanDepth -NotePropertyValue $script:EscapedSecretDepth
    $verification | Add-Member -Force -NotePropertyName outerEscapedVariantScanCaseInsensitive -NotePropertyValue $true
    $verification | Add-Member -Force -NotePropertyName outerCanarySelfTest -NotePropertyValue $outerCanary
    $verificationJson = $verification | ConvertTo-Json -Depth 20
    Write-Utf8File -Path $verificationPath -Content (Protect-Text -Text $verificationJson -Variants $secretVariants)
    Assert-NoSecrets -Root $evidenceDir -Files @(Get-ChildItem -LiteralPath $evidenceDir -Recurse -File) -Secrets $secrets -Scope 'final source evidence'

    if ($harnessExitCode -ne 0 -or $verification.status -ne 'PASS') {
        throw "$Transport real acceptance failed with harness exit code $harnessExitCode. See acceptance.log and verification.json."
    }

    $succeeded = $true
    [pscustomobject]@{
        transport = $Transport
        status = 'PASS'
        verification = $verificationPath
        stdioRootPid = $verification.stdioRootProcessId
        stdioProcessesExited = $verification.stdioRootAndChildrenExited
        httpServerPid = $verification.httpServerProcessId
        httpServerExited = $verification.httpServerProcessExited
    } | ConvertTo-Json -Compress
}
finally
{
    if (-not $succeeded -and $secretVariants.Count -gt 0) {
        $retentionRoots = [Collections.Generic.List[string]]::new()
        $retentionRoots.Add($runRoot)
        if (-not $evidenceDir.StartsWith($runRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            $retentionRoots.Add($evidenceDir)
        }
        foreach ($retentionRoot in $retentionRoots) {
            if (-not (Test-Path -LiteralPath $retentionRoot -PathType Container)) { continue }
            $retainedTextFiles = @(Get-ChildItem -LiteralPath $retentionRoot -Recurse -File |
                Where-Object { $_.Extension -in @('.log', '.json', '.txt') })
            foreach ($file in $retainedTextFiles) {
                $content = [IO.File]::ReadAllText($file.FullName)
                $protectedContent = Protect-Text -Text $content -Variants $secretVariants
                if (-not [string]::Equals($content, $protectedContent, [StringComparison]::Ordinal)) {
                    Write-Utf8File -Path $file.FullName -Content $protectedContent
                }
            }
        }
    }
    if ($succeeded -and (Test-Path -LiteralPath $runRoot)) {
        Remove-Item -LiteralPath $runRoot -Recurse -Force
    }
}
