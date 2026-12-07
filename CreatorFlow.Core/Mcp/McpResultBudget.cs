using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace CreatorFlow.Core.Mcp;

/// <summary>Rejects unsupported or oversized MCP results before they reach the model.</summary>
public static class McpResultBudget
{
    /// <summary>Maximum UTF-8 payload size returned by one MCP tool call.</summary>
    public const int MaximumResultBytes = 65_536;

    /// <summary>Validates result content and enforces the 65,536-byte result budget.</summary>
    /// <exception cref="NotSupportedException">The SDK result contains content that cannot be passed through safely.</exception>
    /// <exception cref="InvalidDataException">The result exceeds <see cref="MaximumResultBytes"/> bytes.</exception>
    public static void EnsureWithinBudget(object? result)
    {
        if (Measure(result) > MaximumResultBytes)
            throw new InvalidDataException(
                $"MCP tool result exceeds the {MaximumResultBytes} UTF-8 byte budget.");
    }

    internal static bool IsErrorResult(object? result) =>
        result is JsonElement element &&
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("isError", out var isError) &&
        isError.ValueKind == JsonValueKind.True;

    private static long Measure(object? result)
    {
        switch (result)
        {
            case null:
                return 0;
            case string text:
                return Encoding.UTF8.GetByteCount(text);
            case TextContent text:
                ValidateRawRepresentation(text.RawRepresentation);
                return Encoding.UTF8.GetByteCount(text.Text);
            case DataContent data:
                ValidateRawRepresentation(data.RawRepresentation);
                return data.Base64Data.Length;
            case FunctionCallContent call:
                ValidateRawRepresentation(call.RawRepresentation);
                return JsonSize(call.Arguments) + Encoding.UTF8.GetByteCount(call.Name);
            case FunctionResultContent functionResult:
                ValidateRawRepresentation(functionResult.RawRepresentation);
                return Measure(functionResult.Result) +
                    (functionResult.Exception is null ? 0 : Encoding.UTF8.GetByteCount(functionResult.Exception.Message));
            case AIContent content:
                throw Unsupported(content.GetType().Name);
            case IEnumerable<AIContent> contents:
                return contents.Sum(content => Measure(content));
            case JsonElement element:
                ValidateResultElement(element);
                return Encoding.UTF8.GetByteCount(element.GetRawText());
            default:
                throw Unsupported(result.GetType().Name);
        }
    }

    private static long JsonSize(object? value) => value is null
        ? 0
        : JsonSerializer.SerializeToUtf8Bytes(value, value.GetType()).LongLength;

    private static void ValidateRawRepresentation(object? raw)
    {
        if (raw is not ContentBlock) return;
        var element = JsonSerializer.SerializeToElement(raw, raw.GetType());
        ValidateContentElement(element);
    }

    private static void ValidateResultElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("content", out var content)) return;
        if (content.ValueKind != JsonValueKind.Array)
            throw Unsupported("non-array content");

        foreach (var block in content.EnumerateArray()) ValidateContentElement(block);
    }

    private static void ValidateContentElement(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty("type", out var typeProperty) ||
            typeProperty.ValueKind != JsonValueKind.String)
            throw Unsupported("content without a type");

        var type = typeProperty.GetString() ?? "";
        if (type is not ("text" or "image" or "audio" or "resource" or "tool_use" or "tool_result"))
            throw Unsupported(type);

        if (type == "tool_result" &&
            block.TryGetProperty("content", out var nested) &&
            nested.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in nested.EnumerateArray()) ValidateContentElement(child);
        }
    }

    private static NotSupportedException Unsupported(string contentType) =>
        new($"MCP result content type '{contentType}' is not supported.");
}
