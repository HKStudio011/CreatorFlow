using System.Text;

namespace CreatorFlow.Core.Automations;

/// <summary>Accumulates only the output prefix retained by an automation run record.</summary>
internal sealed class BoundedAutomationOutput
{
    private readonly StringBuilder _buffer = new(AutomationRunStore.MaximumTextLength);

    public int Length => _buffer.Length;

    public void Append(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        var count = Math.Min(chunk.Length, AutomationRunStore.MaximumTextLength - _buffer.Length);
        if (count > 0) _buffer.Append(chunk, 0, count);
    }

    public override string ToString() => _buffer.ToString();
}
