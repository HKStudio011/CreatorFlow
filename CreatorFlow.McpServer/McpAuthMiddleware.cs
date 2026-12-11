using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CreatorFlow.Core.ExternalMcp;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.McpServer;

/// <summary>Enforces selected-host, client-network, and bearer-token rules for every non-health request.</summary>
public sealed class McpAuthMiddleware
{
    /// <summary>HttpContext item key for the lowercase SHA-256 token principal.</summary>
    public const string ClientIdHashKey = "ClientIdHash";

    /// <summary>HttpContext item key for the connected client IP string.</summary>
    public const string ClientIpKey = "ClientIp";

    private readonly RequestDelegate _next;
    private readonly McpServerSettingsStore _settingsStore;

    /// <summary>Creates authentication middleware backed by live settings, so token rotation is immediate.</summary>
    public McpAuthMiddleware(RequestDelegate next, McpServerSettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(settingsStore);
        _next = next;
        _settingsStore = settingsStore;
    }

    /// <summary>Rejects disallowed network peers and invalid credentials before MCP handling.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = _settingsStore.Get();
        if (!IsHostAllowed(context.Request, settings))
        {
            await McpErrorHandler.WriteAsync(
                context, StatusCodes.Status403Forbidden, "host_not_allowed", cancellationToken: context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        var clientIp = context.Connection.RemoteIpAddress;
        if (!IsClientAllowed(clientIp, settings))
        {
            await McpErrorHandler.WriteAsync(
                context, StatusCodes.Status403Forbidden, "client_not_allowed", cancellationToken: context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        if (string.Equals(context.Request.Path.Value, "/health", StringComparison.OrdinalIgnoreCase))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var authorization = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authorization))
        {
            await Unauthorized(context, "missing_token").ConfigureAwait(false);
            return;
        }

        if (!AuthenticationHeaderValue.TryParse(authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(header.Parameter) ||
            !_settingsStore.TokenMatches(header.Parameter))
        {
            await Unauthorized(context, "invalid_token").ConfigureAwait(false);
            return;
        }

        context.Items[ClientIdHashKey] = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(header.Parameter))).ToLowerInvariant();
        context.Items[ClientIpKey] = clientIp!.ToString();
        await _next(context).ConfigureAwait(false);
    }

    private static Task Unauthorized(HttpContext context, string reason) =>
        McpErrorHandler.WriteAsync(
            context, StatusCodes.Status401Unauthorized, reason, cancellationToken: context.RequestAborted);

    private static bool IsHostAllowed(HttpRequest request, McpServerSettings settings)
    {
        string host;
        try
        {
            if (!request.Host.HasValue) return false;
            host = request.Host.Host;
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryNormalizeHost(host, out var normalizedHost)) return false;
        var allowedHosts = settings.AllowPrivateNetwork ? settings.AllowedHosts : [settings.BindAddress];
        return allowedHosts.Any(allowed =>
            TryNormalizeHost(allowed, out var normalizedAllowed) &&
            string.Equals(normalizedHost, normalizedAllowed, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryNormalizeHost(string? value, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        value = value.Trim();
        var opening = value.StartsWith('[');
        var closing = value.EndsWith(']');
        if (opening != closing) return false;
        if (opening) value = value[1..^1];
        if (IPAddress.TryParse(value, out var address))
        {
            if (address.IsIPv4MappedToIPv6) return false;
            normalized = address.ToString();
            return true;
        }

        if (opening || Uri.CheckHostName(value) != UriHostNameType.Dns) return false;
        normalized = value;
        return true;
    }

    private static bool IsClientAllowed(IPAddress? clientIp, McpServerSettings settings)
    {
        if (clientIp is null || clientIp.IsIPv4MappedToIPv6) return false;
        if (!settings.AllowPrivateNetwork)
            return IPAddress.Loopback.Equals(clientIp) || IPAddress.IPv6Loopback.Equals(clientIp);

        var address = clientIp.GetAddressBytes();
        foreach (var cidr in settings.AllowedClientCidrs)
        {
            var separator = cidr.LastIndexOf('/');
            if (separator <= 0 || !IPAddress.TryParse(cidr[..separator], out var network) ||
                !int.TryParse(cidr[(separator + 1)..], out var prefixLength)) continue;
            var networkBytes = network.GetAddressBytes();
            if (networkBytes.Length != address.Length || prefixLength < 0 ||
                prefixLength > address.Length * 8) continue;
            if (IsWithinRange(address, networkBytes, prefixLength)) return true;
        }

        return false;
    }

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
}
