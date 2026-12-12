using System.Diagnostics;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace CreatorFlow.Core.Mcp;

/// <summary>Enforces current invocation policy, timeout, result bounds and redacted audit around one MCP tool.</summary>
public sealed class McpPolicyTool : DelegatingAIFunction
{
    private readonly string _serverId;
    private readonly string _originalName;
    private readonly string _exposedId;
    private readonly Func<bool> _isInvocationAllowed;
    private readonly TimeSpan _callTimeout;
    private readonly McpCallAuditStore _audits;
    private readonly McpCallAuditContext _context;
    private readonly bool _sanitizeErrorCategory;
    private readonly bool _useDedicatedPolicyException;
    private readonly Func<McpCallAuditStore>? _auditStoreFactory;

    /// <summary>Wraps an SDK tool without changing the original protocol identity used for invocation.</summary>
    public McpPolicyTool(
        McpClientTool inner,
        string exposedId,
        Func<bool> isInvocationAllowed,
        TimeSpan callTimeout,
        McpCallAuditStore auditStore,
        McpCallAuditContext context,
        bool sanitizeErrorCategory = false,
        bool useDedicatedPolicyException = false,
        Func<McpCallAuditStore>? auditStoreFactory = null)
        : base(Rename(inner, exposedId))
    {
        ArgumentNullException.ThrowIfNull(isInvocationAllowed);
        ArgumentNullException.ThrowIfNull(auditStore);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(context.SessionId);
        if (callTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(callTimeout));
        _serverId = McpToolNaming.TryGetServerId(exposedId)!;
        _originalName = inner.ProtocolTool.Name;
        _exposedId = exposedId;
        _isInvocationAllowed = isInvocationAllowed;
        _callTimeout = callTimeout;
        _audits = auditStore;
        _context = context;
        _sanitizeErrorCategory = sanitizeErrorCategory;
        _useDedicatedPolicyException = useDedicatedPolicyException;
        _auditStoreFactory = auditStoreFactory;
    }

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var audits = _auditStoreFactory?.Invoke() ?? _audits;
        var stopwatch = Stopwatch.StartNew();
        var audit = new McpCallAudit
        {
            ServerId = _serverId,
            OriginalName = _originalName,
            ExposedId = _exposedId,
            SessionId = _context.SessionId,
            AutomationRunId = _context.AutomationRunId,
            Status = McpCallAuditStatus.Done,
            StartedUtc = DateTime.UtcNow,
            ArgumentsPreview = audits.CreatePreview(arguments),
        };
        object? result = null;
        try
        {
            if (!_isInvocationAllowed())
            {
                audit.Status = McpCallAuditStatus.Denied;
                audit.ErrorCategory = "PolicyDenied";
                var message = $"MCP tool '{_exposedId}' is disabled or no longer available.";
                if (_useDedicatedPolicyException) throw new McpPolicyDeniedException(message);
                throw new InvalidOperationException(message);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_callTimeout);
            try
            {
                result = await base.InvokeCoreAsync(arguments, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (
                !cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"MCP tool '{_exposedId}' timed out after {_callTimeout.TotalSeconds:0.###} seconds.", error);
            }

            McpResultBudget.EnsureWithinBudget(result);
            if (McpResultBudget.IsErrorResult(result))
            {
                audit.Status = McpCallAuditStatus.Error;
                audit.ErrorCategory = "ToolError";
                audit.ErrorMessage = audits.CreatePreview(result);
            }

            return result;
        }
        catch (Exception error)
        {
            if (audit.Status != McpCallAuditStatus.Denied)
                audit.Status = McpCallAuditStatus.Error;
            audit.ErrorCategory ??= error switch
            {
                TimeoutException => "Timeout",
                NotSupportedException => "UnsupportedContent",
                InvalidDataException => "ResultTooLarge",
                OperationCanceledException => "Cancelled",
                _ => _sanitizeErrorCategory ? "InvocationError" : error.GetType().Name,
            };
            var safeMessage = audits.RedactMessage(error.Message) ?? "MCP tool invocation failed.";
            audit.ErrorMessage = safeMessage;
            throw CreateRedactedException(error, safeMessage, cancellationToken);
        }
        finally
        {
            stopwatch.Stop();
            audit.CompletedUtc = DateTime.UtcNow;
            audit.DurationMs = stopwatch.ElapsedMilliseconds;
            audit.ResultPreview = audits.CreatePreview(result);
            audit.ErrorMessage = audits.RedactMessage(audit.ErrorMessage);
            await audits.SaveAsync(audit, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static Exception CreateRedactedException(
        Exception error,
        string message,
        CancellationToken callerCancellation) => error switch
    {
        OperationCanceledException when callerCancellation.IsCancellationRequested =>
            new OperationCanceledException(message, callerCancellation),
        TimeoutException => new TimeoutException(message),
        NotSupportedException => new NotSupportedException(message),
        InvalidDataException => new InvalidDataException(message),
        McpPolicyDeniedException => new McpPolicyDeniedException(message),
        InvalidOperationException => new InvalidOperationException(message),
        OperationCanceledException => new OperationCanceledException(message),
        _ => new InvalidOperationException(message),
    };

    private static McpClientTool Rename(McpClientTool inner, string exposedId)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!McpToolNaming.IsValidExposedId(exposedId))
            throw new ArgumentException("The exposed MCP tool id is invalid.", nameof(exposedId));
        return inner.WithName(exposedId);
    }
}

internal sealed class McpPolicyDeniedException(string message) : InvalidOperationException(message)
{
}
