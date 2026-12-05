using System.Text.Json;
using System.Text.Json.Nodes;
using CreatorFlow.Core.Storyboard;

namespace CreatorFlow.Test;

public class StoryboardParserTests
{
    [Fact]
    public void Parse_PlainJson_ReturnsPendingWithOrderedShots_AndIgnoresExtraFields()
    {
        const string content = """
            {
              "title": "Morning in the old quarter",
              "outsideSchema": { "ignored": true },
              "shots": [
                {
                  "title": "Opening",
                  "description": "A quiet street at dawn.",
                  "prompt": "Wide cinematic shot of an old street at dawn",
                  "durationSeconds": 0.1,
                  "shotOrder": 99,
                  "outsideSchema": "ignored"
                },
                {
                  "title": "Market",
                  "description": "The market comes alive.",
                  "prompt": "Tracking shot through a busy morning market",
                  "durationSeconds": 60,
                  "shotOrder": -4
                }
              ]
            }
            """;

        var draft = StoryboardParser.Parse("delegation-1", "parent-1", content);

        Assert.Equal("delegation-1", draft.DelegationId);
        Assert.Equal("parent-1", draft.ParentSessionId);
        Assert.Equal("Morning in the old quarter", draft.Title);
        Assert.Equal(StoryboardStatus.Pending, draft.Status);
        Assert.Empty(draft.ValidationErrors);
        Assert.Equal(2, draft.Shots.Count);
        Assert.Equal(new[] { 0, 1 }, draft.Shots.Select(shot => shot.ShotOrder));
        Assert.Equal("Opening", draft.Shots[0].Title);
        Assert.Equal(0.1, draft.Shots[0].DurationSeconds);
        Assert.Equal("Market", draft.Shots[1].Title);
        Assert.Equal(60, draft.Shots[1].DurationSeconds);
    }

    [Fact]
    public void Parse_FencedJson_ReturnsPending()
    {
        const string content = """
            ```json
            {
              "title": "One shot",
              "shots": [
                {
                  "title": "Only shot",
                  "description": "A description.",
                  "prompt": "A prompt",
                  "durationSeconds": 5
                }
              ]
            }
            ```
            """;

        var draft = StoryboardParser.Parse("delegation-2", "parent-2", content);

        Assert.Equal(StoryboardStatus.Pending, draft.Status);
        Assert.Empty(draft.ValidationErrors);
        Assert.Single(draft.Shots);
        Assert.Equal(0, draft.Shots[0].ShotOrder);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    public void Parse_ShotCountOutsideOneToTwelve_ReturnsInvalidWithErrors(int shotCount)
    {
        var content = JsonSerializer.Serialize(new
        {
            title = "Invalid shot count",
            shots = Enumerable.Range(0, shotCount).Select(index => new
            {
                title = $"Shot {index}",
                description = "Description",
                prompt = "Prompt",
                durationSeconds = 3,
            }),
        });

        var draft = StoryboardParser.Parse("delegation-3", "parent-3", content);

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Contains(draft.ValidationErrors, error => error.Contains("1", StringComparison.Ordinal)
            && error.Contains("12", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_MissingStoryboardTitle_ReturnsInvalidWithError()
    {
        const string content = """
            {
              "shots": [
                { "title": "Shot", "description": "Description", "prompt": "Prompt", "durationSeconds": 3 }
              ]
            }
            """;

        var draft = StoryboardParser.Parse("delegation-4", "parent-4", content);

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Contains(draft.ValidationErrors, error => error.Contains("title", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("prompt")]
    [InlineData("durationSeconds")]
    public void Parse_MissingShotField_ReturnsInvalidWithError(string field)
    {
        var json = JsonNode.Parse("""
            {
              "title": "Missing field",
              "shots": [
                { "title": "Shot", "description": "Description", "prompt": "Prompt", "durationSeconds": 3 }
              ]
            }
            """)!;
        json["shots"]![0]!.AsObject().Remove(field);

        var draft = StoryboardParser.Parse("delegation-5", "parent-5", json.ToJsonString());

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Contains(draft.ValidationErrors, error => error.Contains(field, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("61")]
    [InlineData("\"NaN\"")]
    public void Parse_InvalidDuration_ReturnsInvalidWithError(string duration)
    {
        var content = $$"""
            {
              "title": "Invalid duration",
              "shots": [
                { "title": "Shot", "description": "Description", "prompt": "Prompt", "durationSeconds": {{duration}} }
              ]
            }
            """;

        var draft = StoryboardParser.Parse("delegation-6", "parent-6", content);

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Contains(draft.ValidationErrors, error => error.Contains("duration", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_NullShot_ReturnsInvalidWithError()
    {
        const string content = """
            { "title": "Null shot", "shots": [null] }
            """;

        var draft = StoryboardParser.Parse("delegation-7", "parent-7", content);

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.Contains(draft.ValidationErrors, error => error.Contains("Shot 1", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_MalformedJson_ReturnsInvalidWithError()
    {
        var draft = StoryboardParser.Parse("delegation-8", "parent-8", "{not valid json");

        Assert.Equal(StoryboardStatus.Invalid, draft.Status);
        Assert.NotEmpty(draft.ValidationErrors);
    }
}
