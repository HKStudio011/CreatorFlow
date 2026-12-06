using CreatorFlow.Core.Automations;

namespace CreatorFlow.Test;

public class BoundedAutomationOutputTests
{
    [Fact]
    public void Append_ManyChunksBeyondRunCap_KeepsBoundedPrefix()
    {
        var output = new BoundedAutomationOutput();

        output.Append(new string('a', 12_000));
        output.Append(new string('b', 12_000));
        output.Append("ignored");

        Assert.Equal(20_000, output.Length);
        Assert.Equal(new string('a', 12_000) + new string('b', 8_000), output.ToString());
    }
}
