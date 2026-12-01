namespace VHSDecode.Core.Decode;

internal sealed class DeferredFieldDiagnostics(
    Action<string, string> sink,
    List<(string Level, string Message)> fieldMessages,
    List<(string Level, string Message)> renderMessages)
{
    public void FlushFieldDiagnostics()
    {
        Flush(fieldMessages);
    }

    public void FlushRenderDiagnostics()
    {
        Flush(renderMessages);
    }

    private void Flush(List<(string Level, string Message)> messages)
    {
        foreach ((string level, string message) in messages)
        {
            sink(level, message);
        }

        messages.Clear();
    }
}
