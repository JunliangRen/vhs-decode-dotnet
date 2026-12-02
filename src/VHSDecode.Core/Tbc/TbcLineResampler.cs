using System.Buffers;

namespace VHSDecode.Core.Tbc;

public enum TbcLineInterpolationMethod
{
    Linear,
    Quadratic,
    Cubic
}

public enum TbcSampleResamplingKernel
{
    KaiserSinc16,
    CatmullRom4Float32
}

public sealed class TbcLineResampler
{
    internal const int SincTapCount = TbcKaiserSincResampler.SincTapCount;
    private readonly double? _nominalInputLineLength;
    private readonly int _workerThreads;

    internal sealed class ResamplingPlan : IDisposable
    {
        private readonly TbcLineResampler _owner;
        private readonly bool _pooled;
        private int _disposed;

        internal ResamplingPlan(
            TbcLineResampler owner,
            double[] sourcePositions,
            double[] levelAdjusts,
            int prefixSamples,
            int destinationLength,
            bool pooled)
        {
            _owner = owner;
            SourcePositions = sourcePositions;
            LevelAdjusts = levelAdjusts;
            PrefixSamples = prefixSamples;
            DestinationLength = destinationLength;
            _pooled = pooled;
        }

        internal double[] SourcePositions { get; }

        internal double[] LevelAdjusts { get; }

        internal int PrefixSamples { get; }

        internal int DestinationLength { get; }

        internal void ValidateOwner(TbcLineResampler owner)
        {
            if (!ReferenceEquals(_owner, owner))
            {
                throw new ArgumentException("The resampling plan belongs to a different resampler.", nameof(owner));
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0 || !_pooled)
            {
                return;
            }

            ArrayPool<double>.Shared.Return(SourcePositions);
            ArrayPool<double>.Shared.Return(LevelAdjusts);
        }
    }

    public TbcLineResampler(
        int outputLineLength,
        TbcLineInterpolationMethod interpolationMethod = TbcLineInterpolationMethod.Linear,
        double wowLevelAdjustSmoothing = 0.0,
        double? nominalInputLineLength = null,
        int workerThreads = 1)
    {
        if (outputLineLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLineLength));
        }

        OutputLineLength = outputLineLength;
        InterpolationMethod = interpolationMethod;
        WowLevelAdjustSmoothing = Math.Max(0.0, wowLevelAdjustSmoothing);
        if (nominalInputLineLength.HasValue
            && (!double.IsFinite(nominalInputLineLength.Value) || nominalInputLineLength.Value <= 0.0))
        {
            throw new ArgumentOutOfRangeException(nameof(nominalInputLineLength));
        }

        _nominalInputLineLength = nominalInputLineLength;
        _workerThreads = Math.Max(0, workerThreads);
    }

    public int OutputLineLength { get; }

    public TbcLineInterpolationMethod InterpolationMethod { get; }

    public double WowLevelAdjustSmoothing { get; }

    public static Range GetOutputLineRange(int oneBasedLine, int outputLineLength)
    {
        if (oneBasedLine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(oneBasedLine));
        }

        if (outputLineLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(outputLineLength));
        }

        int start = checked(outputLineLength * (oneBasedLine - 1));
        return new Range(start, start + outputLineLength);
    }

    public double[] ResampleLine(ReadOnlySpan<double> source, IReadOnlyList<double> lineLocations, int line)
    {
        var output = new double[OutputLineLength];
        ResampleLine(source, lineLocations, line, output);
        return output;
    }

    public void ResampleLine(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int line,
        Span<double> destination)
    {
        if (destination.Length != OutputLineLength)
        {
            throw new ArgumentException("Destination length must match the configured output line length.", nameof(destination));
        }

        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        var interpolator = TbcLineGeometry.CreateInterpolator(
            lineLocations, InterpolationMethod, _nominalInputLineLength);
        if (line < 0 || line + 1 >= interpolator.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(line));
        }

        using ResamplingPlan plan = TbcLineResamplingPlanner.Prepare(
            this, interpolator, line, destination.Length, _workerThreads);
        TbcKaiserSincResampler.Resample(source, plan, destination);
    }

    public double[] ResampleLines(ReadOnlySpan<double> source, IReadOnlyList<double> lineLocations, int firstLine, int lineCount)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        using ResamplingPlan plan = PrepareLineResampling(lineLocations, firstLine, lineCount);
        return ResamplePrepared(source, plan);
    }

    internal void ResampleLinePrefixes(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount,
        int samplesPerLine,
        double[] destination)
        => ResampleLinePrefixes(
            source,
            lineLocations,
            firstLine,
            lineCount,
            samplesPerLine,
            destination,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal void ResampleLinePrefixes(
        ReadOnlySpan<double> source,
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount,
        int samplesPerLine,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(destination);
        if (lineCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineCount));
        }

        if (samplesPerLine <= 0 || samplesPerLine > OutputLineLength)
        {
            throw new ArgumentOutOfRangeException(nameof(samplesPerLine));
        }

        int destinationLength = checked(OutputLineLength * lineCount);
        if (destination.Length != destinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the requested output lines.",
                nameof(destination));
        }

        var interpolator = TbcLineGeometry.CreateInterpolator(
            lineLocations, InterpolationMethod, _nominalInputLineLength);
        if (firstLine < 0 || firstLine + lineCount >= interpolator.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(firstLine));
        }

        if (interpolator is not TbcLineGeometry.LinearLineLocationInterpolator linear)
        {
            using ResamplingPlan plan = TbcLineResamplingPlanner.Prepare(
                this, interpolator, firstLine, destinationLength, _workerThreads);
            ResamplePreparedLinePrefixes(
                source,
                plan,
                samplesPerLine,
                destination,
                sampleKernel);
            return;
        }

        using var compact = TbcLineResamplingPlanner.PrepareCompactPrefixes(
            this, linear, firstLine, lineCount, samplesPerLine, _workerThreads);
        switch (sampleKernel)
        {
            case TbcSampleResamplingKernel.KaiserSinc16:
                TbcKaiserSincResampler.ResampleCompactPrefixes(
                    source, compact.SourcePositions, compact.LevelAdjusts, lineCount, samplesPerLine,
                    destination, OutputLineLength, _workerThreads);
                break;
            case TbcSampleResamplingKernel.CatmullRom4Float32:
                TbcCatmullRom4LineResampler.ResampleCompactPrefixes(
                    source, compact.SourcePositions, compact.LevelAdjusts, lineCount, samplesPerLine,
                    destination, OutputLineLength, _workerThreads);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sampleKernel));
        }
    }

    internal ResamplingPlan PrepareLineResampling(
        IReadOnlyList<double> lineLocations,
        int firstLine,
        int lineCount)
    {
        if (lineCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lineCount));
        }

        var interpolator = TbcLineGeometry.CreateInterpolator(
            lineLocations, InterpolationMethod, _nominalInputLineLength);
        if (firstLine < 0 || firstLine + lineCount >= interpolator.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(firstLine));
        }

        int destinationLength = checked(OutputLineLength * lineCount);
        return TbcLineResamplingPlanner.Prepare(
            this, interpolator, firstLine, destinationLength, _workerThreads);
    }

    internal double[] ResamplePrepared(ReadOnlySpan<double> source, ResamplingPlan plan)
        => ResamplePrepared(source, plan, TbcSampleResamplingKernel.KaiserSinc16);

    internal double[] ResamplePrepared(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        plan.ValidateOwner(this);
        var output = new double[plan.DestinationLength];
        ResamplePreparedCore(
            source,
            plan,
            sourcePositionShift: 0.0,
            output,
            sampleKernel);
        return output;
    }

    internal double[] ResamplePreparedShifted(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double sourcePositionShift)
        => ResamplePreparedShifted(
            source,
            plan,
            sourcePositionShift,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal double[] ResamplePreparedShifted(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double sourcePositionShift,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        if (!double.IsFinite(sourcePositionShift))
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePositionShift));
        }

        ArgumentNullException.ThrowIfNull(plan);
        plan.ValidateOwner(this);
        var output = new double[plan.DestinationLength];
        ResamplePreparedCore(
            source,
            plan,
            sourcePositionShift,
            output,
            sampleKernel);
        return output;
    }

    internal ushort[] ResamplePreparedToUInt16(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        VideoOutputConverter converter)
        => ResamplePreparedToUInt16(
            source,
            plan,
            converter,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal ushort[] ResamplePreparedToUInt16(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        TbcSampleResamplingKernel sampleKernel,
        int? maxWorkerThreads = null)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(converter);
        plan.ValidateOwner(this);
        var output = new ushort[plan.DestinationLength];
        ResamplePreparedToUInt16Core(source, plan, converter, output, sampleKernel, maxWorkerThreads);
        return output;
    }

    internal void ResamplePreparedToUInt16(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination)
        => ResamplePreparedToUInt16(
            source,
            plan,
            converter,
            destination,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal void ResamplePreparedToUInt16(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        ResamplePreparedToUInt16Core(
            source,
            plan,
            converter,
            destination,
            sampleKernel);
    }

    internal void ResamplePrepared(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double[] destination)
        => ResamplePrepared(
            source,
            plan,
            destination,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal void ResamplePrepared(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        ResamplePreparedCore(
            source,
            plan,
            sourcePositionShift: 0.0,
            destination,
            sampleKernel);
    }

    internal void ResamplePrepared(
        ReadOnlySpan<float> source,
        ResamplingPlan plan,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        if (sampleKernel != TbcSampleResamplingKernel.CatmullRom4Float32)
        {
            throw new NotSupportedException(
                "A float32 TBC source is supported only by the Catmull-Rom4 Approx kernel; no widening fallback was performed.");
        }

        TbcCatmullRom4LineResampler.Resample(
            source, plan, sourcePositionShift: 0.0, destination, _workerThreads);
    }

    internal double[] ResamplePrepared(
        ReadOnlySpan<float> source,
        ResamplingPlan plan,
        TbcSampleResamplingKernel sampleKernel)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var output = new double[plan.DestinationLength];
        ResamplePrepared(source, plan, output, sampleKernel);
        return output;
    }

    internal ushort[] ResamplePreparedToUInt16(
        ReadOnlySpan<float> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        TbcSampleResamplingKernel sampleKernel)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var output = new ushort[plan.DestinationLength];
        ResamplePreparedToUInt16(
            source,
            plan,
            converter,
            output,
            sampleKernel);
        return output;
    }

    internal void ResamplePreparedToUInt16(
        ReadOnlySpan<float> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(converter);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        if (sampleKernel != TbcSampleResamplingKernel.CatmullRom4Float32)
        {
            throw new NotSupportedException(
                "A float32 TBC source is supported only by the Catmull-Rom4 Approx kernel; no widening fallback was performed.");
        }

        TbcCatmullRom4LineResampler.ResampleToUInt16(source, plan, converter, destination, _workerThreads);
    }

    internal void ResamplePreparedLinePrefixes(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        int samplesPerLine,
        double[] destination)
        => ResamplePreparedLinePrefixes(
            source,
            plan,
            samplesPerLine,
            destination,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal void ResamplePreparedLinePrefixes(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        int samplesPerLine,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        if (samplesPerLine <= 0 || samplesPerLine > OutputLineLength)
        {
            throw new ArgumentOutOfRangeException(nameof(samplesPerLine));
        }

        if (destination.Length % OutputLineLength != 0)
        {
            throw new ArgumentException(
                "Prepared destination length must contain complete output lines.",
                nameof(plan));
        }

        switch (sampleKernel)
        {
            case TbcSampleResamplingKernel.KaiserSinc16:
                TbcKaiserSincResampler.ResamplePrefixes(
                    source, plan, samplesPerLine, destination, OutputLineLength, _workerThreads);
                break;
            case TbcSampleResamplingKernel.CatmullRom4Float32:
                TbcCatmullRom4LineResampler.ResamplePrefixes(
                    source, plan, samplesPerLine, destination, OutputLineLength, _workerThreads);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sampleKernel));
        }
    }

    internal void ResamplePreparedShifted(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double sourcePositionShift,
        double[] destination)
        => ResamplePreparedShifted(
            source,
            plan,
            sourcePositionShift,
            destination,
            TbcSampleResamplingKernel.KaiserSinc16);

    internal void ResamplePreparedShifted(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double sourcePositionShift,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        if (source.IsEmpty)
        {
            throw new ArgumentException("Source must contain at least one sample.", nameof(source));
        }

        if (!double.IsFinite(sourcePositionShift))
        {
            throw new ArgumentOutOfRangeException(nameof(sourcePositionShift));
        }

        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(destination);
        plan.ValidateOwner(this);
        if (destination.Length != plan.DestinationLength)
        {
            throw new ArgumentException(
                "Destination length must match the prepared resampling plan.",
                nameof(destination));
        }

        ResamplePreparedCore(
            source,
            plan,
            sourcePositionShift,
            destination,
            sampleKernel);
    }

    private void ResamplePreparedCore(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        double sourcePositionShift,
        double[] destination,
        TbcSampleResamplingKernel sampleKernel)
    {
        switch (sampleKernel)
        {
            case TbcSampleResamplingKernel.KaiserSinc16:
                if (sourcePositionShift == 0.0)
                {
                    TbcKaiserSincResampler.Resample(source, plan, destination, _workerThreads);
                }
                else
                {
                    TbcKaiserSincResampler.ResampleShifted(
                        source, plan, sourcePositionShift, destination, _workerThreads);
                }

                break;
            case TbcSampleResamplingKernel.CatmullRom4Float32:
                TbcCatmullRom4LineResampler.Resample(
                    source, plan, sourcePositionShift, destination, _workerThreads);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sampleKernel));
        }
    }

    private void ResamplePreparedToUInt16Core(
        ReadOnlySpan<double> source,
        ResamplingPlan plan,
        VideoOutputConverter converter,
        ushort[] destination,
        TbcSampleResamplingKernel sampleKernel,
        int? maxWorkerThreads = null)
    {
        switch (sampleKernel)
        {
            case TbcSampleResamplingKernel.KaiserSinc16:
                TbcKaiserSincResampler.ResampleToUInt16(
                    source, plan, converter, destination, maxWorkerThreads ?? _workerThreads);
                break;
            case TbcSampleResamplingKernel.CatmullRom4Float32:
                TbcCatmullRom4LineResampler.ResampleToUInt16(
                    source, plan, converter, destination, _workerThreads);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(sampleKernel));
        }
    }
}
