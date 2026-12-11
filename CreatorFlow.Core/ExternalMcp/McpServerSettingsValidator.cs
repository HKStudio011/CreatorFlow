using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Validates and normalizes external MCP network, token, tool, and project settings.</summary>
public static class McpServerSettingsValidator
{
    private static readonly char[] InvalidProjectNameChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];
    private static readonly NetworkRange[] PrivateRanges =
    [
        Range("10.0.0.0", 8),
        Range("172.16.0.0", 12),
        Range("192.168.0.0", 16),
        Range("100.64.0.0", 10),
        Range("169.254.0.0", 16),
        Range("fd00::", 8),
        Range("fe80::", 10),
    ];
    private static readonly NetworkRange[] ApprovedClientRanges =
    [
        Range("127.0.0.0", 8),
        Range("::1", 128),
        .. PrivateRanges,
    ];

    /// <summary>
    /// Trims and canonicalizes settings, rejecting wildcard/public networking and invalid permissions.
    /// Port zero is rejected unless <paramref name="allowEphemeralPort"/> is explicitly enabled by a test host.
    /// </summary>
    /// <returns>The same normalized <paramref name="settings"/> instance.</returns>
    /// <exception cref="ArgumentException">The settings are invalid. Messages never include token or TLS password values.</exception>
    public static McpServerSettings ValidateAndNormalize(
        McpServerSettings settings,
        bool allowEphemeralPort = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.BindAddress = settings.BindAddress?.Trim() ?? "";
        if (!TryParseAddress(settings.BindAddress, out var bindAddress))
            throw new ArgumentException("MCP bind address must be one unscoped IP interface address.", nameof(settings));

        settings.BindAddress = bindAddress.ToString();
        var isLoopback = IsExplicitLoopback(bindAddress);
        if (settings.AllowPrivateNetwork)
        {
            if (!isLoopback && !IsApprovedPrivateAddress(bindAddress))
                throw new ArgumentException("Private-network MCP binding requires an approved private interface address.", nameof(settings));
        }
        else if (!isLoopback)
        {
            throw new ArgumentException("Loopback-only MCP binding requires exactly 127.0.0.1 or ::1.", nameof(settings));
        }

        var minimumPort = allowEphemeralPort ? 0 : 1;
        if (settings.Port < minimumPort || settings.Port > 65535)
            throw new ArgumentException("MCP port must be between 1 and 65535 (or zero only for an explicit test host).", nameof(settings));
        if (settings.AllowPrivateNetwork && settings.Port != 8443 &&
            !(allowEphemeralPort && settings.Port == 0))
            throw new ArgumentException("Private-network MCP HTTPS requires port 8443.", nameof(settings));

        settings.Token = settings.Token?.Trim() ?? "";
        if ((settings.Enabled || settings.Token.Length > 0) &&
            !TryDecodeToken(settings.Token, out _))
            throw new ArgumentException("MCP bearer token must be a 32-byte base64url value.", nameof(settings));

        settings.AllowedHosts = NormalizeAllowedHosts(settings.AllowedHosts);
        settings.AllowedClientCidrs = NormalizeClientCidrs(settings.AllowedClientCidrs);
        settings.EnabledTools = NormalizeEnabledTools(settings.EnabledTools);
        NormalizeProjects(settings);

        settings.TlsCertificatePath = settings.TlsCertificatePath?.Trim();
        if (settings.AllowPrivateNetwork)
        {
            if (settings.AllowedHosts.Count == 0)
                throw new ArgumentException("Private-network MCP hosting requires at least one allowed host.", nameof(settings));
            if (settings.AllowedClientCidrs.Count == 0)
                throw new ArgumentException("Private-network MCP hosting requires at least one allowed client CIDR.", nameof(settings));
            if (string.IsNullOrWhiteSpace(settings.TlsCertificatePath))
                throw new ArgumentException("Private-network MCP hosting requires a TLS certificate path.", nameof(settings));
            if (string.IsNullOrWhiteSpace(settings.TlsCertificatePassword))
                throw new ArgumentException("Private-network MCP hosting requires a TLS certificate password.", nameof(settings));
        }

        return settings;
    }

    internal static bool TryDecodeToken(string? token, out byte[] bytes)
    {
        bytes = [];
        if (token is null || token.Length != 43 ||
            token.Any(character =>
                character is not (>= 'a' and <= 'z') &&
                character is not (>= 'A' and <= 'Z') &&
                character is not (>= '0' and <= '9') &&
                character != '-' && character != '_'))
            return false;

        try
        {
            var base64 = token.Replace('-', '+').Replace('_', '/') + "=";
            var decoded = Convert.FromBase64String(base64);
            if (decoded.Length != 32) return false;
            var canonical = Convert.ToBase64String(decoded).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (!string.Equals(canonical, token, StringComparison.Ordinal)) return false;
            bytes = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static List<string> NormalizeAllowedHosts(List<string>? hosts)
    {
        var normalized = new List<string>();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts ?? [])
        {
            var value = host?.Trim() ?? "";
            var hasOpeningBracket = value.StartsWith('[');
            var hasClosingBracket = value.EndsWith(']');
            if (hasOpeningBracket != hasClosingBracket)
                throw new ArgumentException("MCP allowed hosts contain unmatched IP address brackets.", nameof(hosts));

            var addressValue = hasOpeningBracket && value.Length >= 2 ? value[1..^1] : value;
            string normalizedHost;
            if (TryParseAddress(addressValue, out var address))
            {
                normalizedHost = address.ToString();
            }
            else
            {
                if (hasOpeningBracket || value.Length is 0 or > 253 || value.Contains('*') ||
                    Uri.CheckHostName(value) != UriHostNameType.Dns)
                    throw new ArgumentException("MCP allowed hosts must be valid host names or IP addresses without wildcards.", nameof(hosts));
                normalizedHost = value.ToLowerInvariant();
            }

            if (!unique.Add(normalizedHost))
                throw new ArgumentException("MCP allowed hosts cannot contain duplicates.", nameof(hosts));
            normalized.Add(normalizedHost);
        }

        return normalized;
    }

    private static List<string> NormalizeClientCidrs(List<string>? cidrs)
    {
        var normalized = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cidr in cidrs ?? [])
        {
            var value = cidr?.Trim() ?? "";
            var separator = value.IndexOf('/');
            if (separator <= 0 || separator != value.LastIndexOf('/') ||
                !TryParseAddress(value[..separator], out var address) ||
                !int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var prefixLength))
                throw new ArgumentException("MCP client networks must use valid CIDR notation.", nameof(cidrs));

            var bitLength = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            if (prefixLength < 0 || prefixLength > bitLength)
                throw new ArgumentException("MCP client CIDR prefix length is invalid.", nameof(cidrs));

            var networkBytes = address.GetAddressBytes();
            ClearHostBits(networkBytes, prefixLength);
            if (!IsApprovedClientNetwork(networkBytes, prefixLength))
                throw new ArgumentException("MCP client CIDRs must be wholly within loopback or approved private ranges.", nameof(cidrs));

            var normalizedCidr = $"{new IPAddress(networkBytes)}/{prefixLength.ToString(CultureInfo.InvariantCulture)}";
            if (!unique.Add(normalizedCidr))
                throw new ArgumentException("MCP client CIDRs cannot contain duplicates.", nameof(cidrs));
            normalized.Add(normalizedCidr);
        }

        return normalized;
    }

    private static List<string> NormalizeEnabledTools(List<string>? tools)
    {
        var normalized = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in tools ?? [])
        {
            var value = tool?.Trim() ?? "";
            if (value.Length is 0 or > 128 || value.Any(character =>
                    character is not (>= 'a' and <= 'z') &&
                    character is not (>= '0' and <= '9') && character != '_'))
                throw new ArgumentException("Enabled external MCP tool ids must contain only lowercase letters, digits, and underscores.", nameof(tools));
            if (!unique.Add(value))
                throw new ArgumentException("Enabled external MCP tool ids cannot contain duplicates.", nameof(tools));
            normalized.Add(value);
        }

        return normalized;
    }

    private static void NormalizeProjects(McpServerSettings settings)
    {
        var projects = settings.Projects ?? [];
        var projectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects)
        {
            if (project is null)
                throw new ArgumentException("MCP project permission entries cannot be null.", nameof(settings));

            project.ProjectName = project.ProjectName?.Trim() ?? "";
            if (project.ProjectName.Length == 0 || project.ProjectName is "." or ".." ||
                project.ProjectName.EndsWith('.') || project.ProjectName.IndexOfAny(InvalidProjectNameChars) >= 0)
                throw new ArgumentException("MCP project permission names must be valid direct child project names.", nameof(settings));
            if (!projectNames.Add(project.ProjectName))
                throw new ArgumentException("MCP project permission names cannot contain duplicates.", nameof(settings));

            ValidatePermissionPrerequisites(project, settings);
            project.EnabledSkillIds = NormalizeSkillIds(project.EnabledSkillIds);
        }

        settings.Projects = projects;
    }

    private static void ValidatePermissionPrerequisites(McpProjectPermission project, McpServerSettings settings)
    {
        if (project.Write && !project.Read)
            throw new ArgumentException("MCP project write permission requires read permission.", nameof(settings));
        if (project.Agent && (!project.Read || !project.Write))
            throw new ArgumentException("MCP project agent permission requires read and write permissions.", nameof(settings));
        if (project.Delegation && !project.Agent)
            throw new ArgumentException("MCP project delegation permission requires agent permission.", nameof(settings));
        if (project.Media && (!project.Read || !project.Write))
            throw new ArgumentException("MCP project media permission requires read and write permissions.", nameof(settings));
        if (project.Timeline && (!project.Read || !project.Write))
            throw new ArgumentException("MCP project timeline permission requires read and write permissions.", nameof(settings));
        if (project.ExternalMcp && !project.Read)
            throw new ArgumentException("MCP project external MCP permission requires read permission.", nameof(settings));
    }

    private static List<string> NormalizeSkillIds(List<string>? skillIds)
    {
        var normalized = new List<string>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var skillId in skillIds ?? [])
        {
            var value = skillId?.Trim() ?? "";
            if (value.Length == 0 || value.Any(character =>
                    character is not (>= 'a' and <= 'z') &&
                    character is not (>= '0' and <= '9') && character != '-'))
                throw new ArgumentException("Enabled skill ids must contain only lowercase letters, digits, and hyphens.", nameof(skillIds));
            if (!unique.Add(value))
                throw new ArgumentException("Enabled skill ids cannot contain duplicates.", nameof(skillIds));
            normalized.Add(value);
        }

        return normalized;
    }

    private static bool TryParseAddress(string value, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(value, out var parsed) || parsed.IsIPv4MappedToIPv6 ||
            (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.ScopeId != 0))
            return false;
        address = parsed;
        return true;
    }

    private static bool IsExplicitLoopback(IPAddress address) =>
        IPAddress.Loopback.Equals(address) || IPAddress.IPv6Loopback.Equals(address);

    private static bool IsApprovedPrivateAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return PrivateRanges.Any(range => bytes.Length == range.Network.Length &&
            IsWithinRange(bytes, range.Network, range.PrefixLength));
    }

    private static bool IsApprovedClientNetwork(byte[] network, int prefixLength) =>
        ApprovedClientRanges.Any(range => network.Length == range.Network.Length &&
            prefixLength >= range.PrefixLength &&
            IsWithinRange(network, range.Network, range.PrefixLength));

    private static bool IsWithinRange(byte[] address, byte[] network, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        for (var index = 0; index < fullBytes; index++)
        {
            if (address[index] != network[index]) return false;
        }

        var remainingBits = prefixLength % 8;
        if (remainingBits == 0) return true;
        var mask = 0xff << (8 - remainingBits) & 0xff;
        return (address[fullBytes] & mask) == (network[fullBytes] & mask);
    }

    private static void ClearHostBits(byte[] address, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;
        if (remainingBits != 0)
        {
            var mask = 0xff << (8 - remainingBits) & 0xff;
            address[fullBytes] = (byte)(address[fullBytes] & mask);
            fullBytes++;
        }

        Array.Clear(address, fullBytes, address.Length - fullBytes);
    }

    private static NetworkRange Range(string address, int prefixLength) =>
        new(IPAddress.Parse(address).GetAddressBytes(), prefixLength);

    private readonly record struct NetworkRange(byte[] Network, int PrefixLength);
}
