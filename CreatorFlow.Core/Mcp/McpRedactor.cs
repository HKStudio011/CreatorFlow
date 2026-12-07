using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CreatorFlow.Core.Mcp;

/// <summary>Redacts configured credentials and common secret-bearing fields from bounded audit previews.</summary>
public sealed class McpRedactor
{
    internal const int MaximumPreviewLength = 4_000;
    private const string Redacted = "[REDACTED]";
    private const int MaximumNestedJsonDepth = 32;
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
    public string? Redact(string? text) => string.IsNullOrEmpty(text) ? text : RedactScalar(text, depth: 0);

    private string RedactScalar(string text, int depth)
    {
        var redacted = RedactPlainText(text);
        if (depth >= MaximumNestedJsonDepth) return redacted;
        var trimmed = redacted.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '[')) return redacted;

        try
        {
            var nested = JsonNode.Parse(redacted);
            if (nested is not (JsonObject or JsonArray)) return redacted;
            var serialized = RedactNode(nested, depth + 1)?.ToJsonString() ?? "";
            return RedactPlainText(serialized);
        }
        catch (JsonException)
        {
            return redacted;
        }
    }

    private string RedactPlainText(string text)
    {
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
            node = RedactNode(node, depth: 0);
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

    private JsonNode? RedactNode(JsonNode? node, int depth)
    {
        if (node is JsonArray array)
        {
            for (var index = 0; index < array.Count; index++)
            {
                var child = array[index];
                var redacted = RedactNode(child, depth);
                if (!ReferenceEquals(child, redacted)) array[index] = redacted;
            }
            return array;
        }

        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToArray())
            {
                if (IsSecretKey(property.Key))
                {
                    obj[property.Key] = Redacted;
                    continue;
                }

                var redacted = RedactNode(property.Value, depth);
                if (!ReferenceEquals(property.Value, redacted)) obj[property.Key] = redacted;
            }
            return obj;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return JsonValue.Create(RedactScalar(text, depth));
        return node;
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
