using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CreatorFlow.Core.Mcp;

/// <summary>Redacts configured credentials and common secret-bearing fields from bounded audit previews.</summary>
public sealed class McpRedactor
{
    internal const int MaximumPreviewLength = 4_000;
    private const string Redacted = "[REDACTED]";
    private static readonly Regex SecretAssignment = new(
        "(?<prefix>[\\\"']?(?:authorization|api[_-]?key|apikey|token|secret|password)[\\\"']?\\s*[:=]\\s*)(?<value>\\\"(?:\\\\.|[^\\\"\\\\])*\\\"|'(?:\\\\.|[^'\\\\])*'|[^,;}\\]\\r\\n]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));
    private readonly string[] _configuredSecrets;

    /// <summary>Creates a redactor that also hides every non-empty configured secret value.</summary>
    public McpRedactor(IEnumerable<string>? configuredSecrets = null)
    {
        _configuredSecrets = (configuredSecrets ?? [])
            .Where(secret => !string.IsNullOrEmpty(secret))
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(secret => secret.Length)
            .ThenBy(secret => secret, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Redacts secret values and secret-looking assignments in arbitrary text.</summary>
    public string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var redacted = text;
        foreach (var secret in _configuredSecrets)
            redacted = redacted.Replace(secret, Redacted, StringComparison.Ordinal);

        return SecretAssignment.Replace(redacted, match =>
        {
            var value = match.Groups["value"].Value;
            var replacement = value.StartsWith('"') ? "\"[REDACTED]\"" :
                value.StartsWith('\'') ? "'[REDACTED]'" : Redacted;
            return match.Groups["prefix"].Value + replacement;
        });
    }

    internal string CreatePreview(object? value)
    {
        if (value is null) return "";
        if (value is string text) return RedactAndCap(text) ?? "";

        string serialized;
        try
        {
            var node = JsonSerializer.SerializeToNode(value, value.GetType());
            RedactNodes(node);
            serialized = node?.ToJsonString() ?? "";
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            serialized = value.ToString() ?? "";
        }

        return RedactAndCap(serialized) ?? "";
    }

    internal string? RedactAndCap(string? text)
    {
        var redacted = Redact(text);
        if (redacted is null || redacted.Length <= MaximumPreviewLength) return redacted;
        var length = MaximumPreviewLength;
        if (char.IsHighSurrogate(redacted[length - 1])) length--;
        return redacted[..length];
    }

    private static void RedactNodes(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array) RedactNodes(child);
            return;
        }

        if (node is not JsonObject obj) return;
        foreach (var property in obj.ToArray())
        {
            if (IsSecretKey(property.Key)) obj[property.Key] = Redacted;
            else RedactNodes(property.Value);
        }
    }

    private static bool IsSecretKey(string key)
    {
        var normalized = key.Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal);
        return normalized.Equals("authorization", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("apikey", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("token", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("secret", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("password", StringComparison.OrdinalIgnoreCase);
    }
}
