using System.Globalization;
using System.Numerics;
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

/// <summary>Pairs a discovered tool with the fail-closed external execution classification.</summary>
/// <param name="Tool">Stable descriptor exposed by the shared discovery pipeline.</param>
/// <param name="ExecutionKind">Classification derived from the original protocol tool.</param>
public sealed record McpExternalToolDescriptor(
    McpToolDescriptor Tool,
    McpExternalExecutionKind ExecutionKind);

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
    private const int MaximumArrayItems = 256;
    private const int MaximumNumberCharacters = 1_024;
    private const int MaximumNumberExponent = 1_024;
    private const int MaximumArithmeticPower = 2_048;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly string[] CompactProcessIdentities =
    [
        "runshell", "runcommand", "runprocess", "runscript", "spawnprocess", "startprocess",
        "invokeprocess", "executecommand", "executecode", "executeprocess", "executescript",
        "shellcommand", "shellexec", "processexec", "codeexec", "pythonexec", "evalcode",
    ];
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
                "compile", "interpreter") || ContainsCompactProcessIdentity(identity))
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

        return kind switch
        {
            McpExternalExecutionKind.ReadOnly =>
                (server.TrustedReadOnlyTools ?? []).Contains(exposedId, StringComparer.Ordinal),
            McpExternalExecutionKind.Destructive =>
                (server.DestructiveAllowedTools ?? []).Contains(exposedId, StringComparer.Ordinal),
            _ => false,
        };
    }

    /// <summary>Validates arguments against a supported JSON Schema subset and rejects unsupported schemas.</summary>
    public static void ValidateArguments(
        JsonElement schema,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (schema.ValueKind != JsonValueKind.Object || arguments.ValueKind != JsonValueKind.Object ||
                !schema.TryGetProperty("type", out var rootType) ||
                rootType.ValueKind != JsonValueKind.String || rootType.GetString() != "object")
                throw new ExternalMcpToolValidationException();
            PreflightSchema(schema, 0, cancellationToken);
            if (!Matches(schema, arguments, 0, cancellationToken)) throw new ExternalMcpToolValidationException();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

    private static void PreflightSchema(JsonElement schema, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaximumSchemaDepth) throw new ExternalMcpToolValidationException();
        if (schema.ValueKind is JsonValueKind.True or JsonValueKind.False) return;
        if (schema.ValueKind != JsonValueKind.Object) throw new ExternalMcpToolValidationException();
        foreach (var keyword in schema.EnumerateObject())
            if (!SupportedSchemaKeywords.Contains(keyword.Name)) throw new ExternalMcpToolValidationException();

        if (schema.TryGetProperty("properties", out var properties))
        {
            if (properties.ValueKind != JsonValueKind.Object) throw new ExternalMcpToolValidationException();
            foreach (var property in properties.EnumerateObject()) PreflightSchema(property.Value, depth + 1, cancellationToken);
        }

        if (schema.TryGetProperty("additionalProperties", out var additional) &&
            additional.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            PreflightSchema(additional, depth + 1, cancellationToken);
        if (schema.TryGetProperty("items", out var items)) PreflightSchema(items, depth + 1, cancellationToken);
        foreach (var keyword in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (!schema.TryGetProperty(keyword, out var branches)) continue;
            if (branches.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            foreach (var branch in branches.EnumerateArray()) PreflightSchema(branch, depth + 1, cancellationToken);
        }
    }

    private static bool Matches(JsonElement schema, JsonElement value, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaximumSchemaDepth) throw new ExternalMcpToolValidationException();
        if (schema.ValueKind == JsonValueKind.True) return true;
        if (schema.ValueKind == JsonValueKind.False) return false;
        if (schema.ValueKind != JsonValueKind.Object) throw new ExternalMcpToolValidationException();

        foreach (var keyword in schema.EnumerateObject())
        {
            if (!SupportedSchemaKeywords.Contains(keyword.Name)) throw new ExternalMcpToolValidationException();
        }

        if (schema.TryGetProperty("type", out var type) && !MatchesType(type, value)) return false;
        if (schema.TryGetProperty("const", out var constant) && !JsonEquals(constant, value, cancellationToken)) return false;
        if (schema.TryGetProperty("enum", out var choices))
        {
            if (choices.ValueKind != JsonValueKind.Array || !choices.EnumerateArray().Any(choice => JsonEquals(choice, value, cancellationToken)))
                return false;
        }

        if (schema.TryGetProperty("allOf", out var all))
        {
            if (all.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            foreach (var child in all.EnumerateArray())
                if (!Matches(child, value, depth + 1, cancellationToken)) return false;
        }

        if (schema.TryGetProperty("anyOf", out var any))
        {
            if (any.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            if (!any.EnumerateArray().Any(child => Matches(child, value, depth + 1, cancellationToken))) return false;
        }

        if (schema.TryGetProperty("oneOf", out var one))
        {
            if (one.ValueKind != JsonValueKind.Array) throw new ExternalMcpToolValidationException();
            if (one.EnumerateArray().Count(child => Matches(child, value, depth + 1, cancellationToken)) != 1) return false;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Object => MatchesObject(schema, value, depth, cancellationToken),
            JsonValueKind.Array => MatchesArray(schema, value, depth, cancellationToken),
            JsonValueKind.String => MatchesString(schema, value),
            JsonValueKind.Number => MatchesNumber(schema, value),
            _ => true,
        };
    }

    private static bool MatchesObject(
        JsonElement schema,
        JsonElement value,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
                if (!Matches(child, property.Value, depth + 1, cancellationToken)) return false;
                continue;
            }

            if (schema.TryGetProperty("additionalProperties", out var additional))
            {
                if (additional.ValueKind == JsonValueKind.False) return false;
                if (additional.ValueKind != JsonValueKind.True && !Matches(additional, property.Value, depth + 1, cancellationToken))
                    return false;
            }
        }

        return true;
    }

    private static bool MatchesArray(
        JsonElement schema,
        JsonElement value,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value.GetArrayLength() > MaximumArrayItems) throw new ExternalMcpToolValidationException();
        if (schema.TryGetProperty("minItems", out var minimum) &&
            (!IsNonNegativeInteger(minimum, out var min) || value.GetArrayLength() < min)) return false;
        if (schema.TryGetProperty("maxItems", out var maximum) &&
            (!IsNonNegativeInteger(maximum, out var max) || value.GetArrayLength() > max)) return false;
        if (schema.TryGetProperty("uniqueItems", out var unique) &&
            unique.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ExternalMcpToolValidationException();
        if (unique.ValueKind == JsonValueKind.True)
        {
            var items = value.EnumerateArray().ToArray();
            for (var left = 0; left < items.Length; left++)
                for (var right = left + 1; right < items.Length; right++)
                    if (JsonEquals(items[left], items[right], cancellationToken)) return false;
        }

        if (schema.TryGetProperty("items", out var itemsSchema))
            foreach (var item in value.EnumerateArray())
                if (!Matches(itemsSchema, item, depth + 1, cancellationToken)) return false;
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
        if (!TryGetJsonNumber(value, out var number)) return false;
        if (schema.TryGetProperty("minimum", out var minimum))
        {
            if (!TryGetJsonNumber(minimum, out var min)) throw new ExternalMcpToolValidationException();
            if (CompareNumbers(number, min) < 0) return false;
        }

        if (schema.TryGetProperty("maximum", out var maximum))
        {
            if (!TryGetJsonNumber(maximum, out var max)) throw new ExternalMcpToolValidationException();
            if (CompareNumbers(number, max) > 0) return false;
        }

        if (schema.TryGetProperty("exclusiveMinimum", out var exclusiveMinimum))
        {
            if (!TryGetJsonNumber(exclusiveMinimum, out var min)) throw new ExternalMcpToolValidationException();
            if (CompareNumbers(number, min) <= 0) return false;
        }

        if (schema.TryGetProperty("exclusiveMaximum", out var exclusiveMaximum))
        {
            if (!TryGetJsonNumber(exclusiveMaximum, out var max)) throw new ExternalMcpToolValidationException();
            if (CompareNumbers(number, max) >= 0) return false;
        }

        if (schema.TryGetProperty("multipleOf", out var multiple))
        {
            if (!TryGetJsonNumber(multiple, out var divisor) || CompareNumbers(divisor, default) <= 0)
                throw new ExternalMcpToolValidationException();
            if (!IsMultipleOf(number, divisor)) return false;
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

    private static bool IsInteger(JsonElement value) =>
        TryGetJsonNumber(value, out var number) && (number.Sign == 0 || number.Exponent >= 0);

    private static bool TryGetJsonNumber(JsonElement value, out JsonNumber number) =>
        JsonNumber.TryParse(value.GetRawText(), out number);

    private static bool IsNonNegativeInteger(JsonElement value, out int result)
    {
        result = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result) && result >= 0;
    }

    private static bool JsonEquals(JsonElement left, JsonElement right, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (left.ValueKind == JsonValueKind.Number || right.ValueKind == JsonValueKind.Number)
        {
            if (left.ValueKind != right.ValueKind) return false;
            if (!TryGetJsonNumber(left, out var leftNumber) || !TryGetJsonNumber(right, out var rightNumber))
                throw new ExternalMcpToolValidationException();
            return leftNumber.Equals(rightNumber);
        }

        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                var leftProperties = left.EnumerateObject().ToArray();
                var rightProperties = right.EnumerateObject().ToArray();
                if (leftProperties.Length != rightProperties.Length) return false;
                foreach (var property in leftProperties)
                {
                    if (!right.TryGetProperty(property.Name, out var rightValue) ||
                        !JsonEquals(property.Value, rightValue, cancellationToken)) return false;
                }

                return true;
            case JsonValueKind.Array:
                var leftItems = left.EnumerateArray().ToArray();
                var rightItems = right.EnumerateArray().ToArray();
                if (leftItems.Length != rightItems.Length) return false;
                for (var index = 0; index < leftItems.Length; index++)
                    if (!JsonEquals(leftItems[index], rightItems[index], cancellationToken)) return false;
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            default:
                return left.GetRawText() == right.GetRawText();
        }
    }

    private static int CompareNumbers(JsonNumber left, JsonNumber right)
    {
        if (left.Sign != right.Sign) return left.Sign.CompareTo(right.Sign);
        if (left.Sign == 0) return 0;
        var comparison = CompareAbsolute(left, right);
        return left.Sign > 0 ? comparison : -comparison;
    }

    private static int CompareAbsolute(JsonNumber left, JsonNumber right)
    {
        var leftOrder = left.Exponent + DecimalDigits(left.Coefficient);
        var rightOrder = right.Exponent + DecimalDigits(right.Coefficient);
        if (leftOrder != rightOrder) return leftOrder.CompareTo(rightOrder);
        var commonExponent = Math.Min(left.Exponent, right.Exponent);
        var leftCoefficient = left.Coefficient * PowerOfTen(left.Exponent - commonExponent);
        var rightCoefficient = right.Coefficient * PowerOfTen(right.Exponent - commonExponent);
        return leftCoefficient.CompareTo(rightCoefficient);
    }

    private static int DecimalDigits(BigInteger coefficient) =>
        coefficient.ToString(CultureInfo.InvariantCulture).Length;

    private static bool IsMultipleOf(JsonNumber number, JsonNumber divisor)
    {
        if (number.Sign == 0) return true;
        var exponentDifference = number.Exponent - divisor.Exponent;
        if (exponentDifference >= 0)
        {
            var numerator = number.Coefficient * PowerOfTen(exponentDifference);
            return numerator % divisor.Coefficient == 0;
        }

        var denominator = divisor.Coefficient * PowerOfTen(-exponentDifference);
        return number.Coefficient % denominator == 0;
    }

    private static BigInteger PowerOfTen(int exponent)
    {
        if (exponent < 0 || exponent > MaximumArithmeticPower)
            throw new ExternalMcpToolValidationException();
        return BigInteger.Pow(10, exponent);
    }

    private readonly record struct JsonNumber(int Sign, BigInteger Coefficient, int Exponent)
    {
        public static bool TryParse(string? text, out JsonNumber number)
        {
            number = default;
            if (string.IsNullOrEmpty(text) || text.Length > MaximumNumberCharacters) return false;
            var position = 0;
            var negative = false;
            if (text[position] == '-')
            {
                negative = true;
                position++;
            }

            if (position >= text.Length) return false;
            var integerStart = position;
            if (text[position] == '0')
            {
                position++;
                if (position < text.Length && char.IsAsciiDigit(text[position])) return false;
            }
            else if (text[position] is >= '1' and <= '9')
            {
                position++;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
            }
            else
            {
                return false;
            }

            var integer = text[integerStart..position];
            var fraction = "";
            if (position < text.Length && text[position] == '.')
            {
                position++;
                var fractionStart = position;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
                if (fractionStart == position) return false;
                fraction = text[fractionStart..position];
            }

            long explicitExponent = 0;
            if (position < text.Length && text[position] is 'e' or 'E')
            {
                position++;
                var exponentStart = position;
                if (position < text.Length && text[position] is '+' or '-') position++;
                var exponentDigits = position;
                while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
                if (exponentDigits == position || position != text.Length ||
                    !long.TryParse(
                        text[exponentStart..position],
                        NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture,
                        out explicitExponent) ||
                    explicitExponent < -MaximumNumberExponent || explicitExponent > MaximumNumberExponent)
                    return false;
            }

            if (position != text.Length) return false;
            var adjustedExponent = explicitExponent - fraction.Length;
            if (adjustedExponent < -MaximumNumberExponent || adjustedExponent > MaximumNumberExponent)
                return false;
            if (!BigInteger.TryParse(
                    integer + fraction,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var coefficient))
                return false;
            if (coefficient.IsZero)
            {
                number = new JsonNumber(0, BigInteger.Zero, 0);
                return true;
            }

            var exponent = (int)adjustedExponent;
            while (coefficient % 10 == 0)
            {
                coefficient /= 10;
                exponent++;
                if (exponent > MaximumNumberExponent) return false;
            }

            number = new JsonNumber(negative ? -1 : 1, coefficient, exponent);
            return true;
        }
    }

    private static bool ContainsCompactProcessIdentity(string text)
    {
        var compact = new string(text.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        return CompactProcessIdentities.Any(compact.Contains);
    }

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
