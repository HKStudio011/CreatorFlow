using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace CreatorFlow.McpServer;

/// <summary>Maps host failures to the public, secret-free MCP error envelope.</summary>
public sealed class McpErrorHandler
{
    private readonly RequestDelegate _next;

    /// <summary>Creates the exception-mapping middleware.</summary>
    public McpErrorHandler(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    /// <summary>Runs the next middleware and sanitizes an unhandled failure.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (BadHttpRequestException)
        {
            // Kestrel owns malformed-request and request-size responses.
            throw;
        }
        catch (Exception)
        {
            if (context.Response.HasStarted) throw;
            await WriteAsync(context, StatusCodes.Status500InternalServerError).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a sanitized <c>{ error, reason, details? }</c> response.</summary>
    public static async Task WriteAsync(
        HttpContext context,
        int statusCode,
        string? reason = null,
        string? details = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var error = statusCode switch
        {
            StatusCodes.Status401Unauthorized => "unauthorized",
            StatusCodes.Status403Forbidden => "forbidden",
            StatusCodes.Status404NotFound => "not_found",
            StatusCodes.Status409Conflict => "conflict",
            StatusCodes.Status422UnprocessableEntity => "validation_error",
            StatusCodes.Status500InternalServerError => "internal_error",
            _ => throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "Unsupported MCP error status."),
        };

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await using var writer = new Utf8JsonWriter(context.Response.Body);
        writer.WriteStartObject();
        writer.WriteString("error", error);
        writer.WriteString("reason", reason ?? error);
        if (details is not null) writer.WriteString("details", details);
        writer.WriteEndObject();
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
