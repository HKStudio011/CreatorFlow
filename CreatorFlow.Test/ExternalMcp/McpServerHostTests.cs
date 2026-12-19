using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using CreatorFlow.Core.Automations;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;
using CreatorFlow.McpServer;
using ModelContextProtocol.Client;

namespace CreatorFlow.Test.ExternalMcp;

public sealed class McpServerHostTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Fact]
    public async Task StartAsync_Disabled_DoesNotOpenListener()
    {
        var port = GetUnusedPort();
        var settings = Loopback(port);
        settings.Enabled = false;
        await using var host = CreateHost(settings);

        var endpoint = await host.StartAsync();

        Assert.Null(endpoint);
        Assert.False(await CanConnectAsync(port));
    }

    [Fact]
    public async Task Loopback_DiscoveryRequiresBearerToken()
    {
        await using var host = CreateHost(Loopback());
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        Assert.Equal("http", new Uri(endpoint.Url).Scheme);
        Assert.False(endpoint.IsPrivateNetwork);
        Assert.Null(endpoint.CertificateFingerprint);

        using var client = CreateHttpClient();
        using (var missing = await SendAsync(client, endpoint.Url, token: null))
            Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        using (var wrong = await SendAsync(client, endpoint.Url, "wrong-token"))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        var tools = await DiscoverToolsAsync(endpoint, ValidToken);
        Assert.Equal(
            [
                "add_timeline_asset", "call_external_mcp_tool", "call_plugin_tool", "cancel_task", "create_text_node",
                "get_canvas_summary", "get_task_status", "get_timeline", "list_external_mcp_tools", "list_plugin_tools",
                "list_projects", "read_workspace_file", "recall", "set_timeline_audio", "start_agent_task",
                "start_delegation_task", "start_media_generation", "start_timeline_export", "update_text_node",
                "write_workspace_file",
            ],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Health_IsMinimalAndUnauthenticated_OtherRoutesStillRequireToken()
    {
        await using var host = CreateHost(Loopback());
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        using var client = CreateHttpClient();
        var healthUrl = new Uri(new Uri(endpoint.Url), "/health").AbsoluteUri;

        using (var health = await SendAsync(client, healthUrl, token: null))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            using var json = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
            Assert.Equal(2, json.RootElement.EnumerateObject().Count());
            Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(1, json.RootElement.GetProperty("version").GetInt32());
        }

        var missingUrl = new Uri(new Uri(endpoint.Url), "/missing").AbsoluteUri;
        using (var unauthenticated = await SendAsync(client, missingUrl, token: null))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        using (var missing = await SendAsync(client, missingUrl, ValidToken))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var json = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
            Assert.Equal("not_found", json.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task PrivateNetwork_UsesSelectedHttpsCertificateAndDiscovers()
    {
        using var directory = new TemporaryDirectory();
        await using var host = CreateHost(PrivateNetwork(directory.Path));
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        Assert.Equal("https", new Uri(endpoint.Url).Scheme);
        Assert.True(endpoint.IsPrivateNetwork);
        Assert.False(string.IsNullOrWhiteSpace(endpoint.CertificateFingerprint));

        var tools = await DiscoverToolsAsync(endpoint, ValidToken);
        Assert.Equal(
            [
                "add_timeline_asset", "call_external_mcp_tool", "call_plugin_tool", "cancel_task", "create_text_node",
                "get_canvas_summary", "get_task_status", "get_timeline", "list_external_mcp_tools", "list_plugin_tools",
                "list_projects", "read_workspace_file", "recall", "set_timeline_audio", "start_agent_task",
                "start_delegation_task", "start_media_generation", "start_timeline_export", "update_text_node",
                "write_workspace_file",
            ],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));

        var settings = PrivateNetwork(directory.Path);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            settings.TlsCertificatePath!, settings.TlsCertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
        Assert.True(certificate.HasPrivateKey);
        Assert.NotNull(certificate.GetRSAPublicKey());
        Assert.Equal(endpoint.CertificateFingerprint, Fingerprint(certificate));
        Assert.Contains(IPAddress.Loopback, SubjectAlternativeNames(certificate).EnumerateIPAddresses());
    }

    [Fact]
    public async Task PrivateNetwork_RejectsWrongHostOverRealHttps()
    {
        using var directory = new TemporaryDirectory();
        await using var host = CreateHost(PrivateNetwork(directory.Path));
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        using var client = CreateHttpClient(endpoint.CertificateFingerprint);
        var healthUrl = new Uri(new Uri(endpoint.Url), "/health").AbsoluteUri;

        using var response = await SendAsync(client, healthUrl, token: null, host: "evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("forbidden", json.RootElement.GetProperty("error").GetString());
        Assert.Equal("host_not_allowed", json.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PrivateNetwork_RejectsClientOutsideCidrOverRealHttps()
    {
        using var directory = new TemporaryDirectory();
        var settings = PrivateNetwork(directory.Path);
        settings.AllowedClientCidrs = ["10.0.0.0/8"];
        await using var host = CreateHost(settings);
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        using var client = CreateHttpClient(endpoint.CertificateFingerprint);
        var healthUrl = new Uri(new Uri(endpoint.Url), "/health").AbsoluteUri;

        using var response = await SendAsync(client, healthUrl, token: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("client_not_allowed", json.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PrivateNetwork_DoesNotServePlainHttp()
    {
        using var directory = new TemporaryDirectory();
        await using var host = CreateHost(PrivateNetwork(directory.Path));
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        var https = new Uri(endpoint.Url);
        var plainUrl = new UriBuilder(https) { Scheme = "http", Port = https.Port, Path = "/health" }.Uri;
        using var client = CreateHttpClient();

        HttpResponseMessage? response = null;
        try
        {
            response = await SendAsync(client, plainUrl.AbsoluteUri, ValidToken);
        }
        catch (HttpRequestException)
        {
            // Kestrel may close a plaintext connection on a TLS-only listener.
        }

        using (response)
            Assert.True(response is null || !response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task StartAsync_WildcardBinding_FailsBeforeOpeningPort()
    {
        var port = GetUnusedPort();
        var settings = Loopback(port);
        settings.BindAddress = "0.0.0.0";
        await using var host = CreateHost(settings);

        await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync());

        Assert.False(await CanConnectAsync(port));
    }

    [Fact]
    public async Task RotateToken_OldTokenFailsImmediately()
    {
        var appSettings = new AppSettings { McpServer = Loopback(GetUnusedPort()) };
        var store = new McpServerSettingsStore(appSettings);
        var projects = new ProjectStore(WorkspacePaths.GetDefaultRoot());
        var automation = new AutomationManager(projects, new ExternalMcpUnusedChatClient());
        await using var host = new McpServerHost(store, projects, automation);
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        using var client = CreateHttpClient();
        using (var before = await SendAsync(client, endpoint.Url, ValidToken))
            Assert.Equal(HttpStatusCode.NotFound, before.StatusCode);

        var newToken = store.RotateToken();
        Assert.NotEqual(ValidToken, newToken);

        using (var old = await SendAsync(client, endpoint.Url, ValidToken))
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        using (var current = await SendAsync(client, endpoint.Url, newToken))
            Assert.Equal(HttpStatusCode.NotFound, current.StatusCode);
    }

    [Fact]
    public async Task StopAsync_IsIdempotentAndClosesListener()
    {
        await using var host = CreateHost(Loopback());
        var endpoint = await host.StartAsync();
        Assert.NotNull(endpoint);
        var port = new Uri(endpoint.Url).Port;

        await host.StopAsync();
        await host.StopAsync();

        Assert.False(await CanConnectAsync(port));
    }

    [Fact]
    public void CertificateManager_ReusesValidCertificateAndRotatesWhenSanChanges()
    {
        using var directory = new TemporaryDirectory();
        var settings = PrivateNetwork(directory.Path);
        var manager = new McpCertificateManager();

        var first = manager.EnsureCertificate(settings);
        var second = manager.EnsureCertificate(settings);
        settings.BindAddress = "::1";
        settings.AllowedHosts = ["::1"];
        var rotated = manager.EnsureCertificate(settings);

        Assert.Equal(first, second);
        Assert.NotEqual(first, rotated);
        Assert.Equal(64, rotated.Length);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            settings.TlsCertificatePath!, settings.TlsCertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
        Assert.Contains(IPAddress.IPv6Loopback, SubjectAlternativeNames(certificate).EnumerateIPAddresses());
    }

    [Fact]
    public void CertificateManager_ReuseAndRotation_EnforceRestrictivePermissions()
    {
        using var directory = new TemporaryDirectory();
        var settings = PrivateNetwork(directory.Path);
        var manager = new McpCertificateManager();
        var first = manager.EnsureCertificate(settings);
        AssertCurrentUserOnlyPermissions(settings.TlsCertificatePath!);
        RelaxCertificatePermissions(settings.TlsCertificatePath!);

        var reused = manager.EnsureCertificate(settings);

        Assert.Equal(first, reused);
        AssertCurrentUserOnlyPermissions(settings.TlsCertificatePath!);

        settings.BindAddress = "::1";
        settings.AllowedHosts = ["::1"];
        var rotated = manager.EnsureCertificate(settings);

        Assert.NotEqual(first, rotated);
        AssertCurrentUserOnlyPermissions(settings.TlsCertificatePath!);
    }

    [Fact]
    public void CertificateManager_ExplicitRotation_ChangesKeyPairAndPreservesCurrentUserAcl()
    {
        using var directory = new TemporaryDirectory();
        var settings = PrivateNetwork(directory.Path);
        var manager = new McpCertificateManager();
        var first = manager.EnsureCertificate(settings);

        var rotated = manager.RotateCertificate(settings);

        Assert.NotEqual(first, rotated);
        AssertCurrentUserOnlyPermissions(settings.TlsCertificatePath!);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            settings.TlsCertificatePath!, settings.TlsCertificatePassword, X509KeyStorageFlags.EphemeralKeySet);
        Assert.True(certificate.HasPrivateKey);
        Assert.Equal(rotated, Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant());
    }

    [Fact]
    public async Task RotateCertificateAsync_RequiresSavedPrivateNetworkSettings()
    {
        await using var host = CreateHost(Loopback());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RotateCertificateAsync());

        Assert.Contains("private-network", error.Message, StringComparison.Ordinal);
        Assert.Equal(McpServerHostState.Stopped, host.ObservedState);
    }

    [Fact]
    public async Task RotateCertificateAsync_ConcurrentStop_DoesNotRestartListener()
    {
        var cancellationToken = Xunit.TestContext.Current.CancellationToken;
        using var directory = new TemporaryDirectory();
        var rebindStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRebind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = CreateHost(PrivateNetwork(directory.Path), async () =>
        {
            rebindStarted.SetResult();
            await allowRebind.Task.WaitAsync(cancellationToken);
        });
        var endpoint = await host.StartAsync(cancellationToken);
        Assert.NotNull(endpoint);
        Assert.True(endpoint.IsPrivateNetwork);
        Assert.Equal("https", new Uri(endpoint.Url).Scheme);
        var port = new Uri(endpoint.Url).Port;
        Assert.True(await CanConnectAsync(port));

        var rotation = host.RotateCertificateAsync(cancellationToken);
        var stop = Task.CompletedTask;
        try
        {
            await rebindStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            stop = host.StopAsync();
            // The old implementation lets Stop finish here; the fix leaves it queued behind rebind.
            if (host.ObservedState is McpServerHostState.Stopping or McpServerHostState.Stopped)
            {
                await stop.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                Assert.Equal(McpServerHostState.Stopped, host.ObservedState);
            }
        }
        finally
        {
            allowRebind.TrySetResult();
        }

        await Task.WhenAll(rotation, stop).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Assert.Equal(McpServerHostState.Stopped, host.ObservedState);
        Assert.Null(host.ObservedEndpoint);
        Assert.False(await CanConnectAsync(port));
    }

    private static McpServerHost CreateHost(McpServerSettings settings, Func<Task>? rebindBarrier = null)
    {
        var projects = new ProjectStore(WorkspacePaths.GetDefaultRoot());
        var automation = new AutomationManager(projects, new ExternalMcpUnusedChatClient());
        return new McpServerHost(
            new McpServerSettingsStore(new AppSettings { McpServer = settings }),
            projects,
            automation,
            new McpCertificateManager(),
            allowEphemeralPort: true,
            rebindBarrier: rebindBarrier);
    }

    private static McpServerSettings Loopback(int port = 0) => new()
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = port,
        Token = ValidToken,
    };

    private static McpServerSettings PrivateNetwork(string directory) => new()
    {
        Enabled = true,
        AllowPrivateNetwork = true,
        BindAddress = "127.0.0.1",
        Port = 0,
        Token = ValidToken,
        AllowedHosts = ["127.0.0.1"],
        AllowedClientCidrs = ["127.0.0.0/8"],
        TlsCertificatePath = Path.Combine(directory, "mcp-test.pfx"),
        TlsCertificatePassword = "test-only-certificate-password",
    };

    private static HttpClient CreateHttpClient(string? certificateFingerprint = null)
    {
        var handler = new HttpClientHandler();
        if (certificateFingerprint is not null)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate is not null && Fingerprint(certificate) == certificateFingerprint;
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string url, string? token, string? host = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (host is not null) request.Headers.Host = host;
        return await client.SendAsync(request);
    }

    private static async Task<IReadOnlyList<McpClientTool>> DiscoverToolsAsync(McpEndpoint endpoint, string token)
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
        return tools.ToArray();
    }

    private static X509SubjectAlternativeNameExtension SubjectAlternativeNames(X509Certificate2 certificate) =>
        Assert.IsType<X509SubjectAlternativeNameExtension>(certificate.Extensions["2.5.29.17"]);

    private static void RelaxCertificatePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl();
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            security.AddAccessRule(new FileSystemAccessRule(
                everyone, FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(security);

            var relaxedRules = security.GetAccessRules(
                includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToArray();
            var everyoneCanRead = false;
            foreach (var rule in relaxedRules)
                everyoneCanRead |= rule.IdentityReference.Equals(everyone);
            Assert.True(everyoneCanRead);
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    }

    private static void AssertCurrentUserOnlyPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl();
            var currentUser = WindowsIdentity.GetCurrent().User;
            Assert.NotNull(currentUser);
            Assert.True(security.AreAccessRulesProtected);
            Assert.Equal(currentUser, security.GetOwner(typeof(SecurityIdentifier)));
            var rules = security.GetAccessRules(
                includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().ToArray();
            Assert.NotEmpty(rules);
            foreach (var rule in rules)
                Assert.Equal(currentUser.Value, rule.IdentityReference.Value);
            return;
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)).ToLowerInvariant();

    private static int GetUnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(750));
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            return true;
        }
        catch (Exception error) when (error is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CreatorFlow.McpServerTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }
    }
}
