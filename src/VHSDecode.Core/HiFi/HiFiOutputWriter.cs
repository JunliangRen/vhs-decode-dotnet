namespace VHSDecode.Core.HiFi;

internal sealed class HiFiOutputWriter : IDisposable
{
    private readonly HiFiOutputPlan _plan;
    private readonly IHiFiFloatWriter _primary;
    private readonly IHiFiFloatWriter? _secondary;
    private float _leftPeak;
    private float _rightPeak;
    private bool _completed;
    private bool _disposed;

    public HiFiOutputWriter(HiFiDecodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _plan = HiFiOutputPlan.Create(options);
        _primary = Open(_plan.Primary);
        if (_plan.Secondary is { } secondary)
        {
            try
            {
                _secondary = Open(secondary);
            }
            catch
            {
                _primary.Dispose();
                throw;
            }
        }
    }

    public bool IsDualMono => _plan.IsDualMono;

    public void WriteInitialPadding(int finalAudioOverlap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int roundedHalfOverlap = checked((int)Math.Round(
            finalAudioOverlap / 2.0,
            MidpointRounding.ToEven));
        int floatCount = checked(roundedHalfOverlap * 2);
        if (floatCount == 0)
        {
            return;
        }

        float[] padding = new float[floatCount];
        _primary.Write(padding);
        _secondary?.Write(padding);
    }

    public void Write(HiFiPostProcessedBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        ObjectDisposedException.ThrowIf(_disposed, this);
        _leftPeak = Math.Max(_leftPeak, block.LeftPeak);
        _rightPeak = Math.Max(_rightPeak, block.RightPeak);
        if (_secondary is { } secondary)
        {
            _primary.Write(block.Left);
            secondary.Write(block.Right);
        }
        else
        {
            _primary.Write(block.Stereo);
        }
    }

    public void Complete(float leftPeak, float rightPeak, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed)
        {
            return;
        }

        try
        {
            _primary.Complete();
            _secondary?.Complete();
        }
        finally
        {
            _primary.Dispose();
            _secondary?.Dispose();
        }

        _completed = true;
        if (_plan.Secondary is { } secondary)
        {
            CompleteTrack(_plan.Primary, leftPeak, "Channel 1: ", output);
            CompleteTrack(secondary, rightPeak, "Channel 2: ", output);
        }
        else
        {
            CompleteTrack(_plan.Primary, Math.Max(leftPeak, rightPeak), string.Empty, output);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (!_completed)
        {
            try
            {
                Complete(_leftPeak, _rightPeak, TextWriter.Null);
            }
            catch
            {
                _primary.Dispose();
                _secondary?.Dispose();
            }
        }

        _disposed = true;
    }

    internal static string GetNormalizeFilename(string path, int sampleRate)
        => HiFiOutputNormalization.GetFilename(path, sampleRate);

    internal static string GetDualMonoFilename(string path, string channelSuffix)
        => HiFiOutputPlan.GetDualMonoFilename(path, channelSuffix);

    private IHiFiFloatWriter Open(HiFiOutputTrack track)
        => _plan.Normalize
            ? HiFiOutputNormalization.Open(track, _plan.SampleRate)
            : HiFiPcm24Writer.Open(track, _plan.SampleRate);

    private void CompleteTrack(HiFiOutputTrack track, float peak, string label, TextWriter output)
    {
        output.Write($"{Environment.NewLine}{label}Peak gain is {(peak * 100.0f):F2}%.");
        if (_plan.Normalize)
        {
            HiFiOutputNormalization.Complete(track, _plan.SampleRate, peak, output);
        }
    }
}
