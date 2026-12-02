using System.Numerics;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

internal static class TbcSequenceNavigation
{
    internal static long ResolveInitialDecodeStart(
        DecodeSession session, Stream input, int readLength, TbcSequenceFieldReader readField)
    {
        if (session.Spec.Name == "cvbs" && session.ExecutionOptions.SeekFrame != -BigInteger.One)
        {
            throw new InvalidOperationException("ERROR: Seeking failed");
        }

        if (session.Spec.Name != "ld" || session.ExecutionOptions.SeekFrame == -BigInteger.One)
        {
            return session.RunBounds.StartPosition.ResolveForRead();
        }

        BigInteger targetFrame = session.ExecutionOptions.SeekFrame;
        DecodeSessionLogWriter.Append(session, "INFO", "Beginning seek");
        long nominalFieldSamples = session.TbcFieldDecoder.EstimateNominalFieldSampleCount();
        DecodeStartPosition seekStart = session.RunBounds.HasExplicitStartFrame
            ? session.RunBounds.StartFramePosition
            : DecodeStartPosition.FromInteger(targetFrame * 2 * nominalFieldSamples);
        long current = seekStart.ResolveForRead();

        ApplyLaserDiscMtf(session, 0.0, invalidateCachedBlocks: true);
        try
        {
            return ResolveLaserDiscSeekStart(
                session,
                input,
                readLength,
                targetFrame,
                nominalFieldSamples,
                current,
                readField);
        }
        finally
        {
            ApplyLaserDiscMtf(session, 1.0, invalidateCachedBlocks: true);
        }
    }

    private static long ResolveLaserDiscSeekStart(
        DecodeSession session,
        Stream input,
        int readLength,
        BigInteger targetFrame,
        long nominalFieldSamples,
        long current,
        TbcSequenceFieldReader readField)
    {
        for (int retry = 0; retry < 3; retry++)
        {
            if (!TryReadLaserDiscFrameNumber(
                    session,
                    input,
                    readLength,
                    current,
                    out int frameNumber,
                    out long frameStart,
                    out long probeStart,
                    readField))
            {
                break;
            }

            current = probeStart;
            if (targetFrame == frameNumber)
            {
                DecodeSessionLogWriter.Append(session, "INFO", "Finished seek");
                session.RuntimeReporter?.WriteDirectErrorLine(
                    $"Finished seeking, starting at frame {frameNumber}");
                return frameStart;
            }

            current = ClampSamplePosition(
                current + (((targetFrame - frameNumber) * 2 - 1) * nominalFieldSamples));
        }

        throw new InvalidOperationException("ERROR: Seeking failed");
    }

    internal static bool RequiresInitialSeek(DecodeSession session)
        => session.Spec.Name is "cvbs" or "ld"
            && session.ExecutionOptions.SeekFrame != -BigInteger.One;

    private static long ClampSamplePosition(BigInteger samplePosition)
    {
        if (samplePosition <= BigInteger.Zero)
        {
            return 0;
        }

        return samplePosition >= long.MaxValue
            ? long.MaxValue
            : (long)samplePosition;
    }

    private static bool TryReadLaserDiscFrameNumber(
        DecodeSession session,
        Stream input,
        int readLength,
        long begin,
        out int frameNumber,
        out long frameStart,
        out long probeStart,
        TbcSequenceFieldReader readField)
    {
        frameNumber = 0;
        frameStart = begin;
        probeStart = begin;
        long current = begin;
        int validFieldCount = 0;
        TbcDecodedField? previous = null;
        int framesPerSecond = string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase) ? 25 : 30;
        session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
        for (int attempt = 0; attempt < 10; attempt++)
        {
            TbcDecodedField? field;
            try
            {
                field = readField(
                    session,
                    input,
                    current,
                    readLength,
                    fieldNumber: validFieldCount,
                    writtenFieldCount: 0);
            }
            catch (TbcFieldDecodeRecoveryException ex)
            {
                TbcFieldReadRecovery.ReportDiagnostic(session, ex);
                session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                current = Math.Max(0L, checked(current + ex.SuggestedOffsetSamples));
                continue;
            }

            if (field is null)
            {
                if (probeStart != 0)
                {
                    probeStart = 0;
                    current = 0;
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    continue;
                }

                return false;
            }

            long next = TbcFieldSequenceDecodeEngine.EstimateNextFieldStart(session, field);
            if (next <= current)
            {
                throw new InvalidOperationException("Decoded field did not advance the input position.");
            }

            if (previous is not null)
            {
                LaserDiscVbiInterpretation interpretation = LaserDiscVbiInterpreter.Interpret(
                    (previous.VbiData ?? []).Concat(field.VbiData ?? []),
                    framesPerSecond);
                if (interpretation.IsEarlyClv)
                {
                    DecodeSessionLogWriter.Append(
                        session,
                        "ERROR",
                        "Cannot seek in early CLV disks w/o timecode");
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    return false;
                }

                if (interpretation.FrameNumber.HasValue)
                {
                    frameNumber = interpretation.FrameNumber.Value;
                    frameStart = LaserDiscSeekDecodeStart(session, field);
                    DecodeSessionLogWriter.Append(
                        session,
                        "INFO",
                        $"seeking: file loc {LaserDiscSeekFileFrame(session, field)} frame # {frameNumber}");
                    session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
                    return true;
                }
            }

            previous = field;
            validFieldCount++;
            current = next;
            session.TbcFieldDecoder.DiscardLaserDiscPreviousFieldContextAfterRecovery();
        }

        return false;
    }

    private static long LaserDiscSeekFileFrame(DecodeSession session, TbcDecodedField field)
    {
        double framesPerSecond = session.Parameters.SysParams.GetProperty("FPS").GetDouble();
        double samplesPerField = ((int)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        return checked((long)Math.Floor((field.StartSample / samplesPerField) / 2.0));
    }

    private static long LaserDiscSeekDecodeStart(DecodeSession session, TbcDecodedField field)
    {
        long samplesPerField = session.TbcFieldDecoder.EstimateNominalFieldSampleCount();
        long fieldIndex = checked((long)(field.StartSample / (double)samplesPerField));
        return checked(fieldIndex * samplesPerField);
    }

    internal static void ApplyLaserDiscMtf(
        DecodeSession session,
        double targetMtf,
        bool invalidateCachedBlocks)
    {
        Complex[] response = LaserDiscRfFilterBuilder.BuildLaserDiscMtf(
            session.Parameters,
            session.FilterOptions,
            targetMtf,
            session.DecodeSampleRateHz,
            session.BlockLength);
        if (response.Length != session.Filters.RfMtf.Length
            || response.Length != session.Filters.RfMtfMagnitude.Length)
        {
            throw new InvalidOperationException("Dynamic LD MTF response length did not match the active RF filter set.");
        }

        for (int i = 0; i < response.Length; i++)
        {
            session.Filters.RfMtf[i] = response[i];
            session.Filters.RfMtfMagnitude[i] = response[i].Magnitude;
        }

        session.StreamDecoder.UpdateLaserDiscCompatibilityMtf(response);

        if (invalidateCachedBlocks)
        {
            session.StreamDecoder.InvalidateCachedBlocks();
        }
    }
}
