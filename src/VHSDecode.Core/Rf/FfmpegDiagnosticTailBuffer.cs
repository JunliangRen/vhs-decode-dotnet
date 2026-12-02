namespace VHSDecode.Core.Rf;

internal sealed class FfmpegDiagnosticTailBuffer
{
    internal const int DefaultMaximumLines = 64;
    internal const int DefaultMaximumCharacters = 32 * 1024;

    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly int _maximumLines;
    private readonly int _maximumCharacters;
    private int _storedCharacters;

    public FfmpegDiagnosticTailBuffer(
        int maximumLines = DefaultMaximumLines,
        int maximumCharacters = DefaultMaximumCharacters)
    {
        _maximumLines = maximumLines > 0
            ? maximumLines
            : throw new ArgumentOutOfRangeException(nameof(maximumLines));
        _maximumCharacters = maximumCharacters > Environment.NewLine.Length
            ? maximumCharacters
            : throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
    }

    public void Clear()
    {
        lock (_gate)
        {
            _lines.Clear();
            _storedCharacters = 0;
        }
    }

    public void AppendLine(string line)
    {
        if (line.Length == 0)
        {
            return;
        }

        int maximumLineCharacters = _maximumCharacters - Environment.NewLine.Length;
        string retained = line.Length <= maximumLineCharacters
            ? line
            : line[^maximumLineCharacters..];
        int retainedCharacters = retained.Length + Environment.NewLine.Length;

        lock (_gate)
        {
            _lines.Enqueue(retained);
            _storedCharacters += retainedCharacters;
            while (_lines.Count > _maximumLines || _storedCharacters > _maximumCharacters)
            {
                string removed = _lines.Dequeue();
                _storedCharacters -= removed.Length + Environment.NewLine.Length;
            }
        }
    }

    public string GetText()
    {
        lock (_gate)
        {
            return string.Join(Environment.NewLine, _lines);
        }
    }
}
