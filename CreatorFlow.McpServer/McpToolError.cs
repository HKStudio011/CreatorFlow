using System.Text.Json;
using CreatorFlow.Core.ExternalMcp;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

namespace CreatorFlow.McpServer;

/// <summary>A sanitized tool failure with an HTTP-equivalent status and a stable public error envelope.</summary>
public sealed class McpToolError : McpException
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private McpToolError(int statusCode, string error, string reason)
        : base(CreateMessage(error, reason))
    {
        StatusCode = statusCode;
        Error = error;
        Reason = reason;
    }

    /// <summary>HTTP-equivalent status code for policy and transport adapters.</summary>
    public int StatusCode { get; }

    /// <summary>Stable public error category.</summary>
    public string Error { get; }

    /// <summary>Stable, secret-free failure reason.</summary>
    public string Reason { get; }

    /// <summary>Creates a 403 project permission failure without naming the requested project.</summary>
    public static McpToolError ProjectNotAllowed() =>
        new(StatusCodes.Status403Forbidden, "forbidden", "project_not_allowed");

    /// <summary>Creates a 403 disabled server/tool failure.</summary>
    public static McpToolError ToolDisabled() =>
        new(StatusCodes.Status403Forbidden, "forbidden", "tool_disabled");

    /// <summary>Creates a 404 failure with an optional stable reason.</summary>
    public static McpToolError NotFound(string reason = "not_found") =>
        new(StatusCodes.Status404NotFound, "not_found", reason);

    /// <summary>Creates a 422 failure with an optional stable reason.</summary>
    public static McpToolError Validation(string reason = "validation") =>
        new(StatusCodes.Status422UnprocessableEntity, "validation_error", reason);

    /// <summary>Creates a 409 failure with an optional stable reason.</summary>
    public static McpToolError Conflict(string reason = "conflict") =>
        new(StatusCodes.Status409Conflict, "conflict", reason);

    /// <summary>Creates a sanitized 500 timeout failure.</summary>
    public static McpToolError Timeout() =>
        new(StatusCodes.Status500InternalServerError, "internal_error", "timeout");

    /// <summary>Creates a 500 failure without exception details.</summary>
    public static McpToolError Internal() =>
        new(StatusCodes.Status500InternalServerError, "internal_error", "internal");

    /// <summary>Maps internal failures without carrying raw exception messages, stack traces, or inner exceptions.</summary>
    public static McpToolError FromException(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error switch
        {
            McpToolError toolError => toolError,
            ExternalMcpToolDeniedException denied when denied.Reason == "project_not_allowed" => ProjectNotAllowed(),
            ExternalMcpToolDeniedException => ToolDisabled(),
            ExternalMcpToolValidationException => Validation("invalid_tool_arguments"),
            TimeoutException => Timeout(),
            ExternalSkillNotAllowedException => ProjectNotAllowed(),
            ExternalTaskActiveException => Conflict("task_active"),
            FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException => NotFound(),
            ArgumentException or JsonException or InvalidDataException => Validation(),
            IOException => Conflict(),
            _ => Internal(),
        };
    }

    private static string CreateMessage(string error, string reason) =>
        JsonSerializer.Serialize(new { error, reason }, JsonOptions);
}
