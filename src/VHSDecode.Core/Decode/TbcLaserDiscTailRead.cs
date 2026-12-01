using System.Runtime.ExceptionServices;

namespace VHSDecode.Core.Decode;

internal sealed record TbcLaserDiscTailRead(
    TbcDecodedField? Field,
    ExceptionDispatchInfo? Failure,
    List<(Action<string, string> Sink, string Level, string Message)> Diagnostics)
{
    internal TbcDecodedField? Complete()
    {
        foreach ((Action<string, string> sink, string level, string message) in Diagnostics)
        {
            sink(level, message);
        }

        Failure?.Throw();
        return Field;
    }

    internal static TbcLaserDiscTailRead Capture(
        TbcSequenceFieldReader readField,
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        int writtenFieldCount,
        bool overlapLaserDiscRenderDropout)
    {
        var diagnostics = new List<(Action<string, string> Sink, string Level, string Message)>();
        void Capture(Action<string, string> sink, string level, string message)
        {
            lock (diagnostics)
            {
                diagnostics.Add((sink, level, message));
            }
        }

        Action<string, string>? fieldSink = session.TbcFieldDecoder.DiagnosticLogger;
        Action<string, string>? renderSink = session.TbcRenderer.DiagnosticLogger;
        Action<string, string> rfSink =
            (level, message) => DecodeSessionLogWriter.Append(session, level, message);
        using IDisposable rfDiagnosticScope =
            session.StreamDecoder.PushDiagnosticLogger((level, message) => Capture(rfSink, level, message));
        try
        {
            session.TbcFieldDecoder.DiagnosticLogger =
                fieldSink is null ? null : (level, message) => Capture(fieldSink, level, message);
            session.TbcRenderer.DiagnosticLogger =
                renderSink is null ? null : (level, message) => Capture(renderSink, level, message);
            try
            {
                TbcDecodedField? field = readField(
                    session, input, begin, readLength, fieldNumber, writtenFieldCount,
                    retainVhsChromaBurstSamples: false,
                    overlapLaserDiscRenderDropout: overlapLaserDiscRenderDropout);
                return new TbcLaserDiscTailRead(field, null, diagnostics);
            }
            catch (Exception exception)
            {
                return new TbcLaserDiscTailRead(null, ExceptionDispatchInfo.Capture(exception), diagnostics);
            }
        }
        finally
        {
            session.TbcFieldDecoder.DiagnosticLogger = fieldSink;
            session.TbcRenderer.DiagnosticLogger = renderSink;
        }
    }
}
