using System.Numerics;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

internal static class TbcManagedFieldReader
{
    internal static TbcDecodedField? ReadOwnedImmediateLaserDiscField(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader ownedReader,
        bool overlapLaserDiscRenderDropout)
    {
        DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, begin, readLength);
        TbcFieldDecodePipeline fieldDecoder = session.TbcFieldDecoder;
        if (!ownedReader.IsFor(session.StreamDecoder)
            || session.Spec.Name != "ld"
            || !fieldDecoder.CanOmitEnvelopeForImmediateLaserDiscField)
        {
            throw new InvalidOperationException("The private LD reader's immutable field capability changed.");
        }

        using RfBlockStreamDecoder.RfDecodedSpanLease? lease = ownedReader.Read(
            input,
            window.StartSample,
            window.SampleCount);
        if (lease is null)
        {
            return null;
        }

        bool overlapOwnedCpuRenderDropout = overlapLaserDiscRenderDropout
            && (fieldDecoder.CanOverlapOwnedLaserDiscRenderDropout
                || (ownedReader.CompactRfHighPass && ownedReader.CudaEfm is null && ownedReader.CudaVideo is null
                    && fieldDecoder.CanOverlapOwnedIppLaserDiscRenderDropout));
        bool overlapCudaRenderDropout = (ownedReader.CudaRfHighPassOverlapToken.HasValue
            || (ownedReader.UsesCudaEfmIppRfFft
                && session.ExecutionOptions.SeekFrame == -BigInteger.One
                && !session.ExecutionOptions.IgnoreLeadOut))
            && input.CanSeek && fieldDecoder.CanOverlapOwnedLaserDiscRenderDropout;
        if (overlapOwnedCpuRenderDropout && !overlapCudaRenderDropout
            && ownedReader.CompactRfHighPass && ownedReader.CudaEfm is null && ownedReader.CudaVideo is null
            && session.ExecutionOptions.DspBackend == DspBackend.IppFast && input.CanSeek
            && session.DecodeSampleRateHz == 40_000_000.0 && session.BlockLength == 32_768
            && session.StreamDecoder.BlockStride == 31_712 && session.StreamDecoder.PrefetchBlocks == 0
            && session.LaserDiscAudioOptions is { DecodeDigitalAudio: true, DecodeAnalogAudio: true }
            && StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.ActiveMappedReadAhead is not null)
        {
            return fieldDecoder.DecodeOwnedIppLaserDiscWithParallelLines(lease.Span, fieldNumber);
        }

        return overlapOwnedCpuRenderDropout || overlapCudaRenderDropout
            ? fieldDecoder.DecodeOwnedLaserDiscWithRenderDropoutOverlap(lease.Span, fieldNumber)
            : fieldDecoder.Decode(lease.Span, fieldNumber: fieldNumber);
    }

    internal static TbcDecodedField? ReadForSequence(
        DecodeSession session,
        Stream input,
        long begin,
        int readLength,
        int fieldNumber,
        bool retainVhsChromaBurstSamples,
        bool overlapLaserDiscRenderDropout)
    {
        SequenceReadPlan plan = PlanSequenceRead(session, begin, readLength);
        DecodeReadWindow window = plan.Window;
        if (plan.Route == SequenceReadRoute.StagedVhs)
        {
            using RfBlockStreamDecoder.RfDecodedSpanLease? lease = AcquireStagedVhs(session, input, window);
            if (lease is null)
            {
                return null;
            }

            ConfigureInitialVhsPayload(session, lease, begin);
            return session.TbcFieldDecoder.DecodeVhsForSequence(
                lease.Span,
                fieldNumber,
                retainVhsChromaBurstSamples,
                usePooledOutputBuffers: !retainVhsChromaBurstSamples);
        }

        if (plan.Route == SequenceReadRoute.BorrowedLaserDisc)
        {
            TbcFieldDecodePipeline fieldDecoder = session.TbcFieldDecoder;
            using RfBlockStreamDecoder.RfDecodedSpanLease? lease =
                fieldDecoder.CanOmitEnvelopeForImmediateLaserDiscField
                    ? session.StreamDecoder.ReadLeasedForImmediateLaserDiscField(
                        input,
                        window.StartSample,
                        window.SampleCount)
                    : session.StreamDecoder.ReadLeased(
                        input,
                        window.StartSample,
                        window.SampleCount);
            return lease is null
                ? null
                : fieldDecoder.Decode(lease.Span, fieldNumber: fieldNumber);
        }

        RfDecodedSpan? span = session.StreamDecoder.Read(input, window.StartSample, window.SampleCount);
        if (span is null)
        {
            return null;
        }

        return ShouldDeferCvbsOutputConversion(session)
            ? session.TbcFieldDecoder.DecodeForSequence(span, fieldNumber)
            : session.TbcFieldDecoder.Decode(span, fieldNumber: fieldNumber);
    }

    private static SequenceReadPlan PlanSequenceRead(DecodeSession session, long begin, int readLength)
    {
        DecodeReadWindow window = DecodeReadWindowPlanner.Resolve(session, begin, readLength);
        if (session.Spec.Name == "vhs")
        {
            return new(window, SequenceReadRoute.StagedVhs);
        }

        // LD materializes its field payload before Decode returns. Verbose VITS
        // retains raw input/video samples and therefore requires a detached span.
        if (session.Spec.Name == "ld" && !session.TbcFieldDecoder.PreservesRawMetricSources)
        {
            return new(window, SequenceReadRoute.BorrowedLaserDisc);
        }

        return new(window, SequenceReadRoute.Detached);
    }

    private readonly record struct SequenceReadPlan(DecodeReadWindow Window, SequenceReadRoute Route);

    private enum SequenceReadRoute
    {
        Detached,
        BorrowedLaserDisc,
        StagedVhs
    }

    internal static RfBlockStreamDecoder.RfDecodedSpanLease? AcquireStagedVhs(
        DecodeSession session, Stream input, DecodeReadWindow window)
        => session.StreamDecoder.ReadVhsStagedLeased(input, window.StartSample, window.SampleCount);

    // The caller takes ownership of the lease before configuring its payload.
    internal static void ConfigureInitialVhsPayload(
        DecodeSession session,
        RfBlockStreamDecoder.RfDecodedSpanLease lease,
        long intendedStartSample)
    {
        RfDecodedSpan span = lease.Span;
        RfBlockStreamDecoder.VhsPayloadMaterializer? materializer = span.DeferredVhsPayload;
        if (materializer is null)
        {
            return;
        }

        long intendedOffset = intendedStartSample - span.StartSample;
        if (intendedOffset < 0 || intendedOffset > int.MaxValue)
        {
            return;
        }

        long estimatedEnd = intendedOffset + session.TbcFieldDecoder.EstimateVhsPayloadSampleCount();
        materializer.ConfigureInitialPayloadSampleCount(
            estimatedEnd >= span.SampleCount
                ? span.SampleCount
                : checked((int)estimatedEnd));
    }

    internal static bool ShouldDeferCvbsOutputConversion(DecodeSession session)
    {
        return session.Spec.Name == "cvbs"
            && session.TbcFieldDecoder.CanDeferCvbsOutputConversion;
    }
}
