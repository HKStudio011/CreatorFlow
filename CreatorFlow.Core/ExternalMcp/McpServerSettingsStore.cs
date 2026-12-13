using System.Security.Cryptography;
using System.Text;
using CreatorFlow.Core.Workspace;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Persists external MCP settings while isolating snapshots and protecting bearer-token operations.</summary>
public sealed class McpServerSettingsStore
{
    private readonly AppSettings _settings;
    private readonly object _sync = new();

    internal object SyncRoot => _sync;

    internal AppSettings Settings => _settings;

    /// <summary>Binds the store to application settings. Mutations save settings that have a path.</summary>
    public McpServerSettingsStore(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
    }

    /// <summary>Returns a deep-cloned snapshot, creating safe defaults and an in-memory token for legacy null settings.</summary>
    public McpServerSettings Get()
    {
        lock (_sync)
            return Clone(GetOrCreateCurrent());
    }

    /// <summary>Validates, deep-clones, and atomically publishes a complete settings snapshot.</summary>
    public void Save(McpServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
            Commit(PrepareCandidate(settings));
    }

    internal McpServerSettings PrepareCandidate(McpServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var candidate = Clone(settings);
        if (string.IsNullOrWhiteSpace(candidate.Token)) candidate.Token = GenerateToken();
        McpServerSettingsValidator.ValidateAndNormalize(candidate);
        return candidate;
    }

    /// <summary>Generates and persists a new 32-byte base64url token, immediately replacing the old token.</summary>
    /// <returns>The new raw token for explicit user display or copy. Callers must not log it.</returns>
    public string RotateToken()
    {
        lock (_sync)
        {
            var candidate = Clone(GetOrCreateCurrent());
            candidate.Token = GenerateToken();
            McpServerSettingsValidator.ValidateAndNormalize(candidate);
            Commit(candidate);
            return candidate.Token;
        }
    }

    /// <summary>Returns the lowercase SHA-256 principal id for the current token without exposing the token.</summary>
    public string GetPrincipalHash()
    {
        lock (_sync)
        {
            var token = GetOrCreateCurrent().Token;
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        }
    }

    /// <summary>Compares a presented bearer token using a fixed-time comparison when both values are valid.</summary>
    public bool TokenMatches(string? presentedToken)
    {
        lock (_sync)
        {
            if (!McpServerSettingsValidator.TryDecodeToken(GetOrCreateCurrent().Token, out var expected) ||
                !McpServerSettingsValidator.TryDecodeToken(presentedToken, out var presented))
                return false;
            return CryptographicOperations.FixedTimeEquals(expected, presented);
        }
    }

    private McpServerSettings GetOrCreateCurrent()
    {
        if (_settings.McpServer is null)
        {
            _settings.McpServer = new McpServerSettings { Token = GenerateToken() };
        }
        else if (string.IsNullOrWhiteSpace(_settings.McpServer.Token))
        {
            var withToken = Clone(_settings.McpServer);
            withToken.Token = GenerateToken();
            _settings.McpServer = withToken;
        }

        return _settings.McpServer;
    }

    private void Commit(McpServerSettings candidate)
    {
        var original = _settings.McpServer;
        _settings.McpServer = candidate;
        try
        {
            if (!string.IsNullOrEmpty(_settings.SettingsPath)) _settings.Save();
        }
        catch
        {
            _settings.McpServer = original;
            throw;
        }
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static McpServerSettings Clone(McpServerSettings source) => new()
    {
        Enabled = source.Enabled,
        AllowPrivateNetwork = source.AllowPrivateNetwork,
        BindAddress = source.BindAddress,
        Port = source.Port,
        Token = source.Token,
        AllowedHosts = source.AllowedHosts is null ? [] : [.. source.AllowedHosts],
        AllowedClientCidrs = source.AllowedClientCidrs is null ? [] : [.. source.AllowedClientCidrs],
        EnabledTools = source.EnabledTools is null ? [] : [.. source.EnabledTools],
        Projects = source.Projects is null
            ? []
            : source.Projects.Select(project => project is null ? null! : Clone(project)).ToList(),
        TlsCertificatePath = source.TlsCertificatePath,
        TlsCertificatePassword = source.TlsCertificatePassword,
    };

    private static McpProjectPermission Clone(McpProjectPermission source) => new()
    {
        ProjectName = source.ProjectName,
        Read = source.Read,
        Write = source.Write,
        Agent = source.Agent,
        Delegation = source.Delegation,
        Media = source.Media,
        Timeline = source.Timeline,
        ExternalMcp = source.ExternalMcp,
        EnabledSkillIds = source.EnabledSkillIds is null ? [] : [.. source.EnabledSkillIds],
    };
}
