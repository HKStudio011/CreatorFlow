using System.Text.Json;
using System.Text.Json.Serialization;

namespace CreatorFlow.Core.Storyboard;

/// <summary>Parses and validates storyboard JSON returned by a delegated agent.</summary>
public static class StoryboardParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
            | JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>
    /// Parses plain or markdown-fenced JSON. Unknown fields are ignored and shot
    /// order is always assigned from the shot array, starting at zero.
    /// </summary>
    public static StoryboardDraft Parse(string delegationId, string parentSessionId, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(delegationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentNullException.ThrowIfNull(content);

        var draft = new StoryboardDraft
        {
            DelegationId = delegationId,
            ParentSessionId = parentSessionId,
        };

        StoryboardPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<StoryboardPayload>(StripMarkdownFence(content), JsonOptions);
        }
        catch (JsonException ex)
        {
            draft.ValidationErrors.Add($"Storyboard content is not valid JSON: {ex.Message}");
            draft.Status = StoryboardStatus.Invalid;
            return draft;
        }

        if (payload is null)
        {
            draft.ValidationErrors.Add("Storyboard JSON must be an object.");
            draft.Status = StoryboardStatus.Invalid;
            return draft;
        }

        draft.Title = payload.Title ?? "";
        if (string.IsNullOrWhiteSpace(payload.Title))
            draft.ValidationErrors.Add("Storyboard title is required.");

        var payloadShots = payload.Shots ?? [];
        if (payloadShots.Count is < 1 or > 12)
            draft.ValidationErrors.Add("Storyboard must contain between 1 and 12 shots.");

        for (var index = 0; index < payloadShots.Count; index++)
        {
            var shot = payloadShots[index] ?? new ShotPayload();
            draft.Shots.Add(new StoryboardShot
            {
                Title = shot.Title ?? "",
                Description = shot.Description ?? "",
                Prompt = shot.Prompt ?? "",
                DurationSeconds = shot.DurationSeconds ?? 0,
                ShotOrder = index,
            });

            ValidateShot(shot, index, draft.ValidationErrors);
        }

        draft.Status = draft.ValidationErrors.Count == 0
            ? StoryboardStatus.Pending
            : StoryboardStatus.Invalid;
        return draft;
    }

    private static void ValidateShot(ShotPayload shot, int index, List<string> errors)
    {
        var shotNumber = index + 1;
        if (string.IsNullOrWhiteSpace(shot.Title))
            errors.Add($"Shot {shotNumber} title is required.");
        if (string.IsNullOrWhiteSpace(shot.Description))
            errors.Add($"Shot {shotNumber} description is required.");
        if (string.IsNullOrWhiteSpace(shot.Prompt))
            errors.Add($"Shot {shotNumber} prompt is required.");

        if (shot.DurationSeconds is not { } duration)
            errors.Add($"Shot {shotNumber} durationSeconds is required.");
        else if (!double.IsFinite(duration) || duration is < 0.1 or > 60)
            errors.Add($"Shot {shotNumber} durationSeconds must be finite and between 0.1 and 60 seconds.");
    }

    private static string StripMarkdownFence(string content)
    {
        var trimmed = content.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return trimmed;

        var firstNewLine = trimmed.IndexOf('\n');
        if (firstNewLine < 0 || !trimmed.EndsWith("```", StringComparison.Ordinal))
            return trimmed;

        var opening = trimmed[..firstNewLine].Trim();
        if (!opening.Equals("```", StringComparison.Ordinal)
            && !opening.Equals("```json", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        return trimmed[(firstNewLine + 1)..^3].Trim();
    }

    private sealed class StoryboardPayload
    {
        public string? Title { get; set; }
        public List<ShotPayload?>? Shots { get; set; }
    }

    private sealed class ShotPayload
    {
        public string? Title { get; set; }
        public string? Description { get; set; }
        public string? Prompt { get; set; }
        public double? DurationSeconds { get; set; }
    }
}
