using System.Text.Json;
using System.Text.RegularExpressions;
using CreatorFlow.Core.Mcp;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.ExternalMcp;

/// <summary>Security classification for an external MCP tool invocation.</summary>
public enum McpExternalExecutionKind
{
    ReadOnly,
    Destructive,
    ProcessExecution,
}

/// <summary>Signals a sanitized external MCP policy denial.</summary>
public sealed class ExternalMcpToolDeniedException : UnauthorizedAccessException
{
    /// <summary>Creates a denial with a stable secret-free reason.</summary>
    public ExternalMcpToolDeniedException(string reason = "tool_disabled")
        : base("The external MCP tool call is not allowed.") => Reason = reason;

    /// <summary>Stable public denial reason.</summary>
    public string Reason { get; }
}

/// <summary>Signals arguments that do not match the discovered input schema.</summary>
public sealed class ExternalMcpToolValidationException : ArgumentException
{
    /// <summary>Creates a validation failure without echoing caller arguments.</summary>
    public ExternalMcpToolValidationException()
        : base("The external MCP tool arguments do not match the discovered schema.")
    {
    }
}

/// <summary>Signals a sanitized downstream tool failure.</summary>
public sealed class ExternalMcpToolInvocationException : InvalidOperationException
{
    /// <summary>Creates a failure without a raw downstream exception or result.</summary>
    public ExternalMcpToolInvocationException()
        : base("The external MCP tool invocation failed.")
    {
    }
}

/// <summary>Classifies discovered tools and enforces external invocation policy.</summary>
public static class ExternalMcpToolPolicy
{
    private const int MaximumSchemaDepth = 32;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly HashSet<string> SupportedSchemaKeywords = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "title", "description", "default", "examples", "deprecated",
        "type", "properties", "required", "additionalProperties", "items", "enum", "const",
        "allOf", "anyOf", "oneOf", "minLength", "maxLength", "pattern", "minimum", "maximum",
        "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "minItems", "maxItems", "uniqueItems",
        "minProperties", "maxProperties", "format",
    };

    /// <summary>Classifies a discovered tool without trusting read-only metadata to permit process execution.</summary>
    public static McpExternalExecutionKind Classify(McpClientTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var protocol = tool.ProtocolTool;
        var identity = $"{protocol.Name}\n{protocol.Title}\n{protocol.Description}";
        if (ContainsToken(identity,
                "shell", "bash", "powershell", "pwsh", "terminal", "process", "processes", "subprocess",
                "exec", "execute", "executes", "execution", "eval", "evaluate", "evaluates", "code",
                "python", "script", "scripts", "command", "commands", "cmd", "spawn", "run", "runs",
                "compile", "interpreter"))
            return McpExternalExecutionKind.ProcessExecution;
        if (protocol.Annotations?.ReadOnlyHint == true && protocol.Annotations.DestructiveHint == true)
            return McpExternalExecutionKind.ProcessExecution;

        var destructiveIdentity = ContainsToken(identity,
            "write", "delete", "update", "create", "remove", "mutate", "upload", "send",
            "post", "put", "patch", "destroy", "drop", "truncate", "insert", "save",
            "modify", "edit", "rename");
        if (destructiveIdentity || protocol.Annotations?.ReadOnlyHint == false ||
            protocol.Annotations?.DestructiveHint == true)
            return McpExternalExecutionKind.Destructive;
        if (protocol.Annotations?.ReadOnlyHint == true)
            return McpExternalExecutionKind.ReadOnly;

        // Unknown or contradictory classifications are non-callable, even with destructive access ON.
        return McpExternalExecutionKind.ProcessExecution;
    }

    /// <summary>Checks the complete client, external, project, and destructive intersection.</summary>
    public static bool IsAllowed(
        McpServerDefinition server,
        string exposedId,
        McpExternalExecutionKind kind,
        McpProjectPermission? projectPermission)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(exposedId);
        if (projectPermission is null || !projectPermission.Read || !projectPermission.ExternalMcp ||
            !server.Enabled ||
            !(server.EnabledTools ?? []).Contains(exposedId, StringComparer.Ordinal) ||
            !(server.ExternalAllowedTools ?? []).Contains(exposedId, StringComparer.Ordinal) ||
            kind == McpExternalExecutionKind.ProcessExecution)
            return false;

        return kind == McpExternalExecutionKind.ReadOnly ||
            (kind == McpExternalExecutionKind.Destructive &&
             (server.DestructiveAllowedTools ?? []).Contains(exposedId, StringComparer.Ordinal));
    }

    /// <summary>Validates arguments against a supported JSON Schema subset and rejects unsupported schemas.</summary>
    public static void ValidateArguments(JsonElement schema, JsonElement arguments)
    {
        try
        {
            if (!Matches(schema, arguments, depth: 0)) throw new ExternalMcpToolValidationException();
        }
        catch (ExternalMcpToolValidationException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ExternalMcpToolValidationException();
        }
    }

    private static bool Matches(JsonElement schema, JsonElement value, int depth)
    {
        if (depth > MaximumSchemaDepth) throw new ExternalMcpToolValidationException();
        if (schema.ValueKind == JsonValueKind.True) return true;
        if (schema.ValueKind == JsonValueKind.False) return false;
        if (schema.ValueKind != JsonValueKind.Object) throw new ExternalMcpToolValidationException();

        foreach (var keyword in schema.EnumerateObject())
        {
            if (!SupportedSchemaKeywords.Contains(keyword.Name)) throw new ExternalMcpToolValidationException();
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(type, value)) return false;
        if (schema.TryGetProperty("const", out var constant) && !JsonEquals(constant, value)) return false;
        if (schema.TryGetProperty("enum", out var choices))
        {
            if (choices.ValueKind != JsonValueKind.Array || !choices.EnumerateArray().Any(choice => JsonEquals(choice, value)))
                return false;
        }

        if (schema.TryGetProperty("allOf", out var all))
        {
            if (all.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            foreach (var child in all.EnumerateArray())
                if (!Matches(child, value, depth + 1)) return false;
        }

        if (schema.TryGetProperty("anyOf", out var any))
        {
            if (any.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            if (!any.EnumerateArray().Any(child => Matches(child, value, depth + 1))) return false;
        }

        if (schema.TryGetProperty("oneOf", out var one))
        {
            if (one.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            if (one.EnumerateArray().Count(child => Matches(child, value, depth + 1)) != 1) return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object => MatchesObject(schema, value, depth),
            JsonValueKind.Array => MatchesArray(schema, value, depth),
            JsonValueKind.String => MatchesString(schema, value),
            JsonValueKind.Number => MatchesNumber(schema, value),
            _ => true,
        };
    }

    private static bool MatchesObject(JsonElement schema, JsonElement value, int depth)
    {
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (schema.TryGetProperty("properties", out var propertySchemas))
        {
            if (propertySchemas.ValueKind != JsonValueKind.Object) throw new ExternalMcpToolValidationException();
            foreach (var property in propertySchemas.EnumerateObject()) properties[property.Name] = property.Value;
        }

        if (schema.TryGetProperty("required", out var required))
        {
            if (required.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            foreach (var name in required.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String) throw new ExternalMcpToolValidationException();
                if (!value.TryGetProperty(name.GetString()!, out _)) return false;
            }
        }

        if (schema.TryGetProperty("minProperties", out var minimum) &&
            (!IsNonNegativeInteger(minimum, out var min) || value.EnumerateObject().Count() < min)) return false;
        if (schema.TryGetProperty("maxProperties", out var maximum) &&
            (!IsNonNegativeInteger(maximum, out var max) || value.EnumerateObject().Count() > max)) return false;

        foreach (var property in value.EnumerateObject())
        {
            if (properties.TryGetValue(property.Name, out var child))
            {
                if (!Matches(child, property.Value, depth + 1)) return false;
                continue;
            }

            if (schema.TryGetProperty("additionalProperties", out var additional))
            {
                if (additional.ValueKind == JsonValueKind.False) return false;
                if (additional.ValueKind != JsonValueKind.True && !Matches(additional, property.Value, depth + 1))
                    return false;
            }
        }

        return true;
    }

    private static bool MatchesArray(JsonElement schema, JsonElement value, int depth)
    {
        if (schema.TryGetProperty("minItems", out var minimum) &&
            (!IsNonNegativeInteger(minimum, out var min) || value.GetArrayLength() < min)) return false;
        if (schema.TryGetProperty("maxItems", out var maximum) &&
            (!IsNonNegativeInteger(maximum, out var max) || value.GetArrayLength() > max)) return false;
        if (schema.TryGetProperty("uniqueItems", out var unique) &&
            unique.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ExternalMcpToolValidationException();
        if (unique.ValueKind == JsonValueKind.True)
        {
            var items = value.EnumerateArray().Select(item => item.GetRawText()).ToArray();
            if (items.Distinct(StringComparer.Ordinal).Count() != items.Length) return false;
        }

        if (schema.TryGetProperty("items", out var itemsSchema))
            foreach (var item in value.EnumerateArray())
                if (!Matches(itemsSchema, item, depth + 1)) return false;
        return true;
    }

    private static bool MatchesString(JsonElement schema, JsonElement value)
    {
        var text = value.GetString() ?? "";
        if (schema.TryGetProperty("minLength", out var minimum) &&
            (!IsNonNegativeInteger(minimum, out var min) || text.EnumerateRunes().Count() < min)) return false;
        if (schema.TryGetProperty("maxLength", out var maximum) &&
            (!IsNonNegativeInteger(maximum, out var max) || text.EnumerateRunes().Count() > max)) return false;
        if (schema.TryGetProperty("pattern", out var pattern))
        {
            if (pattern.ValueKind != JsonValueKind.String) throw new ExternalMcpToolValidationException();
            if (!Regex.IsMatch(text, pattern.GetString()!, RegexOptions.CultureInvariant, RegexTimeout)) return false;
        }

        return true;
    }

    private static bool MatchesNumber(JsonElement schema, JsonElement value)
    {
        if (schema.TryGetProperty("type", out var type) && IsIntegerOnly(type) && !IsInteger(value)) return false;
        if (!value.TryGetDouble(out var number) || !double.IsFinite(number)) return false;
        if (schema.TryGetProperty("minimum", out var minimum) &&
            (!minimum.TryGetDouble(out var min) || number < min)) return false;
        if (schema.TryGetProperty("maximum", out var maximum) &&
            (!maximum.TryGetDouble(out var max) || number > max)) return false;
        if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum) &&
            (!exclusiveMinimum.TryGetDouble(out var minExclusive) || number <= minExclusive)) return false;
        if (schema.TryGetProperty("exclusiveMaximum", out var exclusiveMaximum) &&
            (!exclusiveMaximum.TryGetDouble(out var maxExclusive) || number >= maxExclusive)) return false;
        if (schema.TryGetProperty("multipleOf", out var multiple))
        {
            if (!multiple.TryGetDouble(out var divisor) || divisor <= 0) throw new ExternalMcpToolValidationException();
            var quotient = number / divisor;
            if (Math.Abs(quotient - Math.Round(quotient)) > 1e-9) return false;
        }

        return true;
    }

    private static bool MatchesType(JsonElement type, JsonElement value)
    {
        if (type.ValueKind == JsonValueKind.Array)
            return type.EnumerateArray().Any(candidate => MatchesType(candidate, value));
        if (type.ValueKind != JsonValueKind.String) throw new ExternalMcpToolValidationException();
        return type.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => throw new ExternalMcpToolValidationException(),
        };
    }

    private static bool IsIntegerOnly(JsonElement type) =>
        type.ValueKind == JsonValueKind.String && type.GetString() == "integer";

    private static bool IsInteger(JsonElement value) =>
        value.TryGetInt64(out _) ||
        (value.TryGetDouble(out var number) && double.IsFinite(number) && Math.Abs(number - Math.Truncate(number)) < 1e-9);

    private static bool IsNonNegativeInteger(JsonElement value, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result) && result >= 0;
    }

    private static bool JsonEquals(JsonElement left, JsonElement right) =>
        left.ValueKind == right.ValueKind && left.GetRawText() == right.GetRawText();

    private static bool ContainsToken(string text, params string[] tokens)
    {
        var characters = new List<char>(text.Length + 16);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsAsciiLetterUpper(character) && index > 0 &&
                (char.IsAsciiLetterLower(text[index - 1]) || char.IsAsciiDigit(text[index - 1]) ||
                 (index + 1 < text.Length && char.IsAsciiLetterLower(text[index + 1]))))
                characters.Add(' ');
            characters.Add(char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : ' ');
        }

        var words = new string(characters.ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Any(word => tokens.Contains(word, StringComparer.Ordinal));
    }
}
