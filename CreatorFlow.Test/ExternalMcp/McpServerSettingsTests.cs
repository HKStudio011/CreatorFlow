using System.Security.Cryptography;
using System.Text;
using CreatorFlow.Core.ExternalMcp;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Test;

public class McpServerSettingsTests
{
    private const string ValidToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static McpServerSettings Loopback() => new()
    {
        Enabled = true,
        BindAddress = "127.0.0.1",
        Port = 8765,
        Token = ValidToken,
    };

    private static McpServerSettings Private(string bindAddress = "192.168.1.10") => new()
    {
        Enabled = true,
        AllowPrivateNetwork = true,
        BindAddress = bindAddress,
        Port = 8443,
        Token = ValidToken,
        AllowedHosts = [bindAddress],
        AllowedClientCidrs = ["192.168.0.0/16"],
        TlsCertificatePath = Path.Combine(Path.GetTempPath(), "creatorflow-test-cert.pfx"),
        TlsCertificatePassword = "test certificate password",
    };

    private static (AppSettings Settings, McpServerSettingsStore Store, string Path, string Root) CreateStore()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-mcp-server-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "settings.json");
        var settings = AppSettings.Load(path);
        return (settings, new McpServerSettingsStore(settings), path, root);
    }

    private static void Cleanup(string root)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Defaults_AreOffLoopbackAndDenyAllProjects()
    {
        var settings = new McpServerSettings();
        var appSettings = new AppSettings();

        Assert.False(settings.Enabled);
        Assert.False(settings.AllowPrivateNetwork);
        Assert.Equal("127.0.0.1", settings.BindAddress);
        Assert.Equal(8765, settings.Port);
        Assert.Empty(settings.AllowedHosts);
        Assert.Empty(settings.AllowedClientCidrs);
        Assert.Empty(settings.EnabledTools);
        Assert.Empty(settings.Projects);
        Assert.Null(settings.TlsCertificatePath);
        Assert.Null(settings.TlsCertificatePassword);
        Assert.Null(appSettings.McpServer);

        var permission = new McpProjectPermission();
        Assert.False(permission.Read);
        Assert.False(permission.Write);
        Assert.False(permission.Agent);
        Assert.False(permission.Delegation);
        Assert.False(permission.Media);
        Assert.False(permission.Timeline);
        Assert.False(permission.ExternalMcp);
        Assert.Empty(permission.EnabledSkillIds);
    }

    [Fact]
    public void Get_LegacyNullSettings_CreatesStableDefaultsAndToken()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var first = store.Get();
            var second = store.Get();

            Assert.False(first.Enabled);
            Assert.Empty(first.Projects);
            Assert.Equal(first.Token, second.Token);
            Assert.Equal(32, DecodeBase64Url(first.Token).Length);
            Assert.True(store.TokenMatches(first.Token));
            Assert.False(store.TokenMatches(ValidToken));
            Assert.False(store.TokenMatches(null));
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public void ValidateAndNormalize_Loopback_AllowsHttpWithoutPrivatePrerequisites(string bindAddress)
    {
        var settings = Loopback();
        settings.BindAddress = bindAddress;

        var result = McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Same(settings, result);
        Assert.Equal(bindAddress, settings.BindAddress);
        Assert.Empty(settings.AllowedHosts);
        Assert.Empty(settings.AllowedClientCidrs);
        Assert.Null(settings.TlsCertificatePath);
        Assert.Null(settings.TlsCertificatePassword);
    }

    [Theory]
    [InlineData("10.2.3.4", "10.0.0.0/8")]
    [InlineData("172.20.1.2", "172.16.0.0/12")]
    [InlineData("192.168.2.3", "192.168.0.0/16")]
    [InlineData("100.64.2.3", "100.64.0.0/10")]
    [InlineData("169.254.2.3", "169.254.0.0/16")]
    [InlineData("fd12::2", "fd00::/8")]
    [InlineData("fe80::2", "fe80::/10")]
    public void ValidateAndNormalize_PrivateNetwork_ApprovesPrivateInterfaceAndCidr(
        string bindAddress,
        string clientCidr)
    {
        var settings = Private(bindAddress);
        settings.AllowedClientCidrs = [clientCidr];

        McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Equal(bindAddress, settings.BindAddress);
        Assert.Equal(clientCidr, Assert.Single(settings.AllowedClientCidrs));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("8.8.8.8")]
    [InlineData("2001:4860::1")]
    [InlineData("192.0.2.1")]
    [InlineData("127.0.0.2")]
    public void ValidateAndNormalize_PrivateNetwork_RejectsWildcardPublicAndNonExplicitLoopbackBind(
        string bindAddress)
    {
        var settings = Private(bindAddress);

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("10.0.0.1")]
    [InlineData("fd12::1")]
    public void ValidateAndNormalize_LoopbackOnly_RejectsNonLoopbackBind(string bindAddress)
    {
        var settings = Loopback();
        settings.BindAddress = bindAddress;

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    [InlineData("8.8.8.0/24")]
    [InlineData("2001:4860::/32")]
    [InlineData("192.0.2.0/24")]
    [InlineData("10.0.0.0/7")]
    [InlineData("172.16.0.0/11")]
    [InlineData("100.64.0.0/9")]
    [InlineData("fd00::/7")]
    [InlineData("fe80::/9")]
    [InlineData("not-a-cidr")]
    [InlineData("192.168.1.0/33")]
    public void ValidateAndNormalize_RejectsWildcardPublicMalformedAndOverbroadCidrs(string cidr)
    {
        var settings = Private();
        settings.AllowedClientCidrs = [cidr];

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData("127.0.0.0/8")]
    [InlineData("::1/128")]
    public void ValidateAndNormalize_ApprovesLoopbackClientCidrs(string cidr)
    {
        var settings = Private();
        settings.AllowedClientCidrs = [cidr];

        McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Equal(cidr, Assert.Single(settings.AllowedClientCidrs));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://example.com")]
    [InlineData("example.com/path")]
    [InlineData("[::1")]
    [InlineData("::1]")]
    [InlineData("")]
    public void ValidateAndNormalize_RejectsMalformedAndWildcardAllowedHosts(string host)
    {
        var settings = Private();
        settings.AllowedHosts = [host];

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData("certificatePath")]
    [InlineData("certificatePassword")]
    [InlineData("allowedHosts")]
    [InlineData("allowedClientCidrs")]
    public void ValidateAndNormalize_PrivateNetwork_RequiresTlsHostsAndClientCidrs(string missingField)
    {
        var settings = Private();
        switch (missingField)
        {
            case "certificatePath": settings.TlsCertificatePath = null; break;
            case "certificatePassword": settings.TlsCertificatePassword = null; break;
            case "allowedHosts": settings.AllowedHosts = []; break;
            case "allowedClientCidrs": settings.AllowedClientCidrs = []; break;
        }

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Fact]
    public void ValidateAndNormalize_PrivateNetwork_AcceptsHttpsPort8443()
    {
        var settings = Private();
        settings.Port = 8443;

        McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Equal(8443, settings.Port);
    }

    [Theory]
    [InlineData(8765)]
    [InlineData(1)]
    [InlineData(65535)]
    public void ValidateAndNormalize_PrivateNetwork_RejectsNonHttpsProductionPorts(int port)
    {
        var settings = Private();
        settings.Port = port;

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65536)]
    public void ValidateAndNormalize_RejectsPortsOutsideProductionRange(int port)
    {
        var settings = Loopback();
        settings.Port = port;

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65535)]
    public void ValidateAndNormalize_AcceptsPortRangeBoundaries(int port)
    {
        var settings = Loopback();
        settings.Port = port;

        McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Equal(port, settings.Port);
    }

    [Fact]
    public void ValidateAndNormalize_PortZero_RequiresExplicitTestOptIn()
    {
        var settings = Loopback();
        settings.Port = 0;

        McpServerSettingsValidator.ValidateAndNormalize(settings, allowEphemeralPort: true);

        Assert.Equal(0, settings.Port);
    }

    [Fact]
    public void ValidateAndNormalize_EnabledServerRequires32ByteBase64UrlTokenWithoutLeakingIt()
    {
        const string rawSecret = "raw-secret-that-must-not-appear";
        var settings = Loopback();
        settings.Token = rawSecret;

        var error = Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));

        Assert.DoesNotContain(rawSecret, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TokenMatches_RejectsNonCanonicalBase64UrlEncoding()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
            var token = store.Get().Token;
            var lastIndex = alphabet.IndexOf(token[^1]);
            Assert.Equal(0, lastIndex % 4);
            var alternate = token[..^1] + alphabet[lastIndex + 1];

            Assert.False(store.TokenMatches(alternate));
        }
        finally { Cleanup(root); }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Agent")]
    [InlineData("Delegation")]
    [InlineData("Media")]
    [InlineData("Timeline")]
    [InlineData("ExternalMcp")]
    public void ValidateAndNormalize_EnforcesProjectPermissionPrerequisites(string permissionName)
    {
        var settings = Loopback();
        var permission = new McpProjectPermission { ProjectName = "demo" };
        typeof(McpProjectPermission).GetProperty(permissionName)!.SetValue(permission, true);
        settings.Projects = [permission];

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Fact]
    public void ValidateAndNormalize_AcceptsFullPermissionChainAndExternalReadOnlyPermission()
    {
        var settings = Loopback();
        settings.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = "full",
                Read = true,
                Write = true,
                Agent = true,
                Delegation = true,
                Media = true,
                Timeline = true,
                ExternalMcp = true,
                EnabledSkillIds = ["storyboard-helper"],
            },
            new McpProjectPermission
            {
                ProjectName = "external-only",
                Read = true,
                ExternalMcp = true,
            },
        ];

        McpServerSettingsValidator.ValidateAndNormalize(settings);

        Assert.Equal(2, settings.Projects.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("nested/project")]
    [InlineData("project.")]
    public void ValidateAndNormalize_RejectsInvalidProjectNames(string projectName)
    {
        var settings = Loopback();
        settings.Projects = [new McpProjectPermission { ProjectName = projectName }];

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(settings));
    }

    [Fact]
    public void ValidateAndNormalize_RejectsDuplicateProjectsAndSkillIds()
    {
        var duplicateProjects = Loopback();
        duplicateProjects.Projects =
        [
            new McpProjectPermission { ProjectName = "demo" },
            new McpProjectPermission { ProjectName = "DEMO" },
        ];
        var duplicateSkills = Loopback();
        duplicateSkills.Projects =
        [
            new McpProjectPermission
            {
                ProjectName = "demo",
                EnabledSkillIds = ["helper", "helper"],
            },
        ];

        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(duplicateProjects));
        Assert.Throws<ArgumentException>(() => McpServerSettingsValidator.ValidateAndNormalize(duplicateSkills));
    }

    [Fact]
    public void SaveThenLoad_RoundtripsServerAndProjectPermissionsAndPreservesLegacySettings()
    {
        var (appSettings, store, path, root) = CreateStore();
        try
        {
            appSettings.LlmModel = "legacy-model";
            var settings = Private();
            settings.EnabledTools = ["list_projects", "get_canvas_summary"];
            settings.Projects =
            [
                new McpProjectPermission
                {
                    ProjectName = "demo",
                    Read = true,
                    Write = true,
                    Media = true,
                    EnabledSkillIds = ["media-helper"],
                },
            ];

            store.Save(settings);
            var loaded = AppSettings.Load(path);

            Assert.Equal("legacy-model", loaded.LlmModel);
            Assert.NotNull(loaded.McpServers);
            var server = Assert.IsType<McpServerSettings>(loaded.McpServer);
            Assert.True(server.Enabled);
            Assert.True(server.AllowPrivateNetwork);
            Assert.Equal("192.168.1.10", server.BindAddress);
            Assert.Equal(8443, server.Port);
            Assert.Equal(ValidToken, server.Token);
            Assert.Equal(["list_projects", "get_canvas_summary"], server.EnabledTools);
            var permission = Assert.Single(server.Projects);
            Assert.Equal("demo", permission.ProjectName);
            Assert.True(permission.Read);
            Assert.True(permission.Write);
            Assert.True(permission.Media);
            Assert.Equal(["media-helper"], permission.EnabledSkillIds);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void RotateToken_PersistsReplacementAndInvalidatesOldTokenImmediately()
    {
        var (_, store, path, root) = CreateStore();
        try
        {
            store.Save(Loopback());
            var oldToken = store.Get().Token;
            var oldHash = store.GetPrincipalHash();

            var newToken = store.RotateToken();

            Assert.NotEqual(oldToken, newToken);
            Assert.Equal(32, DecodeBase64Url(newToken).Length);
            Assert.False(store.TokenMatches(oldToken));
            Assert.True(store.TokenMatches(newToken));
            Assert.Equal(newToken, store.Get().Token);
            Assert.Equal(newToken, AppSettings.Load(path).McpServer!.Token);
            Assert.NotEqual(oldHash, store.GetPrincipalHash());
            var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(newToken))).ToLowerInvariant();
            Assert.Equal(expectedHash, store.GetPrincipalHash());
            Assert.DoesNotContain(newToken, store.GetPrincipalHash(), StringComparison.Ordinal);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void SaveAndGet_DeepCloneAllNestedSettings()
    {
        var (_, store, _, root) = CreateStore();
        try
        {
            var input = Loopback();
            input.AllowedHosts = ["localhost"];
            input.AllowedClientCidrs = ["127.0.0.0/8"];
            input.EnabledTools = ["list_projects"];
            input.Projects =
            [
                new McpProjectPermission
                {
                    ProjectName = "demo",
                    Read = true,
                    EnabledSkillIds = ["helper"],
                },
            ];
            store.Save(input);

            input.AllowedHosts[0] = "changed.example";
            input.AllowedClientCidrs[0] = "10.0.0.0/8";
            input.EnabledTools[0] = "changed";
            input.Projects[0].ProjectName = "changed";
            input.Projects[0].EnabledSkillIds[0] = "changed";

            var snapshot = store.Get();
            Assert.Equal("localhost", snapshot.AllowedHosts[0]);
            Assert.Equal("127.0.0.0/8", snapshot.AllowedClientCidrs[0]);
            Assert.Equal("list_projects", snapshot.EnabledTools[0]);
            Assert.Equal("demo", snapshot.Projects[0].ProjectName);
            Assert.Equal("helper", snapshot.Projects[0].EnabledSkillIds[0]);

            snapshot.AllowedHosts.Add("other.example");
            snapshot.AllowedClientCidrs.Add("10.0.0.0/8");
            snapshot.EnabledTools.Add("other");
            snapshot.Projects[0].EnabledSkillIds.Add("other");
            snapshot.Projects.Add(new McpProjectPermission { ProjectName = "other" });

            var second = store.Get();
            Assert.Single(second.AllowedHosts);
            Assert.Single(second.AllowedClientCidrs);
            Assert.Single(second.EnabledTools);
            Assert.Single(second.Projects);
            Assert.Single(second.Projects[0].EnabledSkillIds);
        }
        finally { Cleanup(root); }
    }

    [Fact]
    public void Save_InvalidCandidate_LeavesPersistedSettingsUnchanged()
    {
        var (_, store, path, root) = CreateStore();
        try
        {
            store.Save(Loopback());
            var before = File.ReadAllText(path);
            var invalid = Loopback();
            invalid.BindAddress = "0.0.0.0";

            Assert.Throws<ArgumentException>(() => store.Save(invalid));

            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal("127.0.0.1", store.Get().BindAddress);
        }
        finally { Cleanup(root); }
    }

    private static byte[] DecodeBase64Url(string token)
    {
        var base64 = token.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + ((4 - base64.Length % 4) % 4), '='));
    }
}
