namespace VHSDecode.Core.Decode;

internal sealed class VhsChromaCarrierTableCache
{
    internal const int BurstProbeBufferCapacity = 8;
    private readonly Lock _gate = new();
    private readonly double[]?[] _burstProbeBuffers =
        new double[BurstProbeBufferCapacity][];
    private HeterodyneEntry? _heterodyne;
    private CarrierEntry? _carrier;
    private int _burstProbeBufferCreationCount;

    internal int BurstProbeBufferCreationCount =>
        Volatile.Read(ref _burstProbeBufferCreationCount);

    internal int RetainedBurstProbeBufferCount
    {
        get
        {
            int count = 0;
            for (int index = 0; index < _burstProbeBuffers.Length; index++)
            {
                if (Volatile.Read(ref _burstProbeBuffers[index]) is not null)
                {
                    count++;
                }
            }

            return count;
        }
    }

    internal double[][] GetHeterodyne(
        int sampleCount,
        double fscMHz,
        double colorUnderCarrierMHz,
        double outputSampleRateMHz,
        double phaseDriftRadians,
        int workerThreads)
    {
        lock (_gate)
        {
            if (_heterodyne is { } cached
                && cached.SampleCount == sampleCount
                && cached.FscMHz == fscMHz
                && cached.ColorUnderCarrierMHz == colorUnderCarrierMHz
                && cached.OutputSampleRateMHz == outputSampleRateMHz
                && cached.PhaseDriftRadians == phaseDriftRadians)
            {
                return cached.Table;
            }

            double[][] table = VhsChromaCarrier.BuildHeterodyneTable(
                sampleCount,
                fscMHz,
                colorUnderCarrierMHz,
                outputSampleRateMHz,
                phaseDriftRadians,
                workerThreads);
            _heterodyne = new HeterodyneEntry(
                sampleCount,
                fscMHz,
                colorUnderCarrierMHz,
                outputSampleRateMHz,
                phaseDriftRadians,
                table);
            return table;
        }
    }

    internal (double[] Sin, double[] Cos) GetCarrierTables(
        int sampleCount,
        double carrierMHz,
        double outputSampleRateMHz,
        int workerThreads,
        bool useDoubleAngles = false)
    {
        lock (_gate)
        {
            if (_carrier is { } cached
                && cached.SampleCount == sampleCount
                && cached.CarrierMHz == carrierMHz
                && cached.OutputSampleRateMHz == outputSampleRateMHz
                && cached.UseDoubleAngles == useDoubleAngles)
            {
                return (cached.Sin, cached.Cos);
            }

            (double[] sin, double[] cos) = VhsChromaCarrier.BuildCarrierTables(
                sampleCount,
                carrierMHz,
                outputSampleRateMHz,
                workerThreads,
                useDoubleAngles);
            _carrier = new CarrierEntry(
                sampleCount,
                carrierMHz,
                outputSampleRateMHz,
                useDoubleAngles,
                sin,
                cos);
            return (sin, cos);
        }
    }

    internal double[] RentBurstProbeBuffer(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        for (int index = 0; index < _burstProbeBuffers.Length; index++)
        {
            double[]? candidate = Volatile.Read(ref _burstProbeBuffers[index]);
            if (candidate?.Length == length
                && ReferenceEquals(
                    Interlocked.CompareExchange(
                        ref _burstProbeBuffers[index],
                        null,
                        candidate),
                    candidate))
            {
                return candidate;
            }
        }

        Interlocked.Increment(ref _burstProbeBufferCreationCount);
        return new double[length];
    }

    internal void ReturnBurstProbeBuffer(double[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        for (int index = 0; index < _burstProbeBuffers.Length; index++)
        {
            if (Interlocked.CompareExchange(
                    ref _burstProbeBuffers[index],
                    buffer,
                    null) is null)
            {
                return;
            }
        }
    }

    private sealed record HeterodyneEntry(
        int SampleCount,
        double FscMHz,
        double ColorUnderCarrierMHz,
        double OutputSampleRateMHz,
        double PhaseDriftRadians,
        double[][] Table);

    private sealed record CarrierEntry(
        int SampleCount,
        double CarrierMHz,
        double OutputSampleRateMHz,
        bool UseDoubleAngles,
        double[] Sin,
        double[] Cos);
}
