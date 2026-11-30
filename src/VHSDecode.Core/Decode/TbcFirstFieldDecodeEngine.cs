namespace VHSDecode.Core.Decode;

public sealed record TbcFirstFieldDecodeResult(
    bool Success,
    string Message,
    TbcOutputPaths? Paths,
    TbcDecodedField? Field);

public sealed class TbcFirstFieldDecodeEngine
{
    public TbcFirstFieldDecodeEngine(int extraReadLines = 3)
    {
        if (extraReadLines < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(extraReadLines));
        }

        ExtraReadLines = extraReadLines;
    }

    public int ExtraReadLines { get; }

    public TbcFirstFieldDecodeResult TryDecodeAndWrite(DecodeSession session)
    {
        try
        {
            if (!File.Exists(session.InputFile))
            {
                return Fail($"Input file was not found: {session.InputFile}");
            }

            using FileStream input = File.OpenRead(session.InputFile);
            TbcDecodedField field = DecodeFirstField(session, input);
            return WriteDecodedField(session, field);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Fail(ex.Message);
        }
    }

    public TbcDecodedField DecodeFirstField(DecodeSession session, Stream input)
    {
        int readLength = DecodeReadWindowPlanner.EstimateReadSampleCount(session, ExtraReadLines);
        long startSample = session.RunBounds.StartPosition.ResolveForRead();
        DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, startSample, readLength);
        RfDecodedSpan? span = session.StreamDecoder.Read(input, begin: window.StartSample, length: window.SampleCount);
        if (span is null)
        {
            throw new InvalidOperationException(
                $"Input ended before enough samples were available for a first field ({window.SampleCount} samples requested).");
        }

        return session.TbcFieldDecoder.Decode(span);
    }

    public TbcFirstFieldDecodeResult WriteDecodedField(DecodeSession session, TbcDecodedField field)
        => TbcFieldBatchWriter.WriteFirst(session, field);

    public static TbcOutputPaths BuildOutputPaths(DecodeSession session)
        => TbcOutputPaths.For(session);

    public static TbcOutputPaths BuildOutputPaths(string outputBase, bool oldRawChroma = false)
        => TbcOutputPaths.For(outputBase, oldRawChroma);

    private static TbcFirstFieldDecodeResult Fail(string message)
    {
        return new TbcFirstFieldDecodeResult(false, message, null, null);
    }

}
