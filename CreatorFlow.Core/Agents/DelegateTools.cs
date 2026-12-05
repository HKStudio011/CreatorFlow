using System.Text.Json;
using System.Text.Json.Serialization;

namespace CreatorFlow.Core.Agents;

/// <summary>Exposes bounded child-agent delegation to a parent agent's tool loop.</summary>
public sealed class DelegateTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly AgentDelegationService _service;
    private readonly AgentSession _parent;

    /// <summary>Binds the delegation tool to one service and parent session.</summary>
    public DelegateTools(AgentDelegationService service, AgentSession parent)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(parent);
        _service = service;
        _parent = parent;
    }

    /// <summary>Delegates a general or storyboard task and returns its audit record as JSON.</summary>
    public async Task<string> DelegateTask(string task, string purpose, string? repairOf = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var delegationPurpose = purpose switch
        {
            "general" => DelegationPurpose.General,
            "storyboard" => DelegationPurpose.Storyboard,
            _ => throw new ArgumentException("Purpose must be 'storyboard' or 'general'.", nameof(purpose)),
        };

        var record = await _service.DelegateAsync(
            _parent, task, delegationPurpose, repairOf, CancellationToken.None).ConfigureAwait(false);
        return JsonSerializer.Serialize(record, JsonOptions);
    }
}
