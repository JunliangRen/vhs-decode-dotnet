using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly struct TbcFieldPayloadPreparation(
    TbcFieldRenderer renderer, bool useApproxFloat32FieldPayloads)
{
    private readonly ExactLengthDoubleWorkspaceCache _chromaWorkspaces = new(1);
    private readonly ExactLengthDoubleWorkspacePool _wavefrontChromaWorkspaces = new(2);

    internal int CreatedWavefrontChromaWorkspaceCount => _wavefrontChromaWorkspaces.CreatedCount;

    internal int RetainedWavefrontChromaWorkspaceCount => _wavefrontChromaWorkspaces.RetainedCount;

    internal TbcLineResampler.ResamplingPlan? PrepareResampling(
        RfDecodedSpan span,
        double[] renderLineLocations,
        int outputFirstLine)
        => span.Chroma is { Length: > 0 } || useApproxFloat32FieldPayloads
            ? renderer.PrepareFieldResampling(renderLineLocations, outputFirstLine)
            : null;

    internal double[]? ResampleChroma(
        double[]? chroma,
        TbcLineResampler.ResamplingPlan? plan,
        double sourcePositionShift,
        bool retainChromaBurstSamples,
        bool useVhsWavefront,
        out bool ownsChromaBurstSamples,
        out ExactLengthDoubleWorkspacePool.Lease? wavefrontWorkspaceLease)
    {
        ownsChromaBurstSamples = false;
        wavefrontWorkspaceLease = null;
        if (plan is null)
        {
            return null;
        }

        if (retainChromaBurstSamples)
        {
            return renderer.ResamplePreparedField(chroma!, plan, sourcePositionShift);
        }

        double[] samples;
        if (useVhsWavefront)
        {
            // Assign the lease before reading so the caller returns it even if resampling throws.
            wavefrontWorkspaceLease = _wavefrontChromaWorkspaces.Rent(plan.DestinationLength);
            samples = wavefrontWorkspaceLease.Buffer;
        }
        else
        {
            // Sequence decoding consumes these samples before the next field.
            samples = _chromaWorkspaces.Get(plan.DestinationLength);
        }

        renderer.ResamplePreparedField(chroma!, plan, samples, sourcePositionShift);
        ownsChromaBurstSamples = true;
        return samples;
    }

    internal void EnsureVhsRenderPayloadMaterialized(
        RfDecodedSpan span,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        double sourcePositionShift)
    {
        RfBlockStreamDecoder.VhsPayloadMaterializer? materializer = span.DeferredVhsPayload;
        if (materializer is null || !materializer.UsesSegmentedEnvelope)
        {
            return;
        }

        int requiredSampleCount = renderer.InterpolationMethod == TbcLineInterpolationMethod.Linear
            ? RequiredLinearVhsRenderPayloadSampleCount(
                span.SampleCount,
                lineLocations,
                firstLine,
                renderer.FrameSpec.OutputLineCount,
                sourcePositionShift)
            : span.SampleCount;
        materializer.EnsurePayloadMaterializedThrough(requiredSampleCount);
    }

    internal static int RequiredLinearVhsRenderPayloadSampleCount(
        int availableSampleCount,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount,
        double sourcePositionShift)
    {
        ArgumentNullException.ThrowIfNull(lineLocations);
        if (availableSampleCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(availableSampleCount));
        }

        if (firstLine < 0
            || lineCount < 0
            || (long)firstLine + lineCount >= lineLocations.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(firstLine));
        }

        if (!double.IsFinite(sourcePositionShift))
        {
            return availableSampleCount;
        }

        double minimumShift = Math.Min(0.0, sourcePositionShift);
        double maximumShift = Math.Max(0.0, sourcePositionShift);
        double minimumPosition = double.PositiveInfinity;
        double maximumPosition = double.NegativeInfinity;
        int lastLine = checked(firstLine + lineCount);
        for (int line = firstLine; line <= lastLine; line++)
        {
            double position = lineLocations[line];
            if (!double.IsFinite(position))
            {
                continue;
            }

            minimumPosition = Math.Min(minimumPosition, position + minimumShift);
            maximumPosition = Math.Max(maximumPosition, position + maximumShift);
        }

        if (!double.IsFinite(minimumPosition)
            || !double.IsFinite(maximumPosition)
            || minimumPosition < TbcLineResampler.SincTapCount)
        {
            return availableSampleCount;
        }

        double requiredEnd = maximumPosition + TbcLineResampler.SincTapCount;
        if (!double.IsFinite(requiredEnd) || requiredEnd >= availableSampleCount)
        {
            return availableSampleCount;
        }

        return Math.Clamp((int)Math.Ceiling(requiredEnd), 0, availableSampleCount);
    }
}
