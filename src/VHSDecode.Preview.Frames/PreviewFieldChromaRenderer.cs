using VHSDecode.Core.Decode;

namespace VHSDecode.Preview;

internal sealed class PreviewFieldChromaRenderer
{
    private const double MinimumBurstMagnitude = 64.0;
    private const double NtscUScale = -3.8 / 256.0;
    private const double NtscVScale = -2.75 / 256.0;
    private const double PalUScale = -2.445 / 256.0;
    private const double PalVScale = 1.733 / 256.0;
    private readonly PreviewFieldGeometry _geometry;
    private readonly int[] _realPrefix0;
    private readonly int[] _imaginaryPrefix0;
    private readonly int[] _realPrefix1;
    private readonly int[] _imaginaryPrefix1;
    private readonly BurstVector[] _burstVectors;
    private readonly BurstRotation[] _burstRotations;

    internal PreviewFieldChromaRenderer(PreviewFieldGeometry geometry)
    {
        _geometry = geometry;
        int prefixLength = checked(_geometry.SourceLineLength + 1);
        _realPrefix0 = new int[prefixLength];
        _imaginaryPrefix0 = new int[prefixLength];
        _realPrefix1 = new int[prefixLength];
        _imaginaryPrefix1 = new int[prefixLength];
        int burstStorageLineCount = checked(_geometry.SourceLines[^1] + 3);
        _burstVectors = new BurstVector[burstStorageLineCount];
        _burstRotations = new BurstRotation[burstStorageLineCount];
    }

    internal bool HasBurst => (_geometry.PalChroma || _geometry.NtscChroma)
        && _geometry.BurstEnd > _geometry.BurstStart;

    internal void RenderBgra(
        TbcDecodedField field,
        bool isFirstField,
        PreviewRectangle bounds,
        ReadOnlySpan<byte> luma,
        Span<byte> bgra)
    {
        int right = bounds.X + bounds.Width;
        int bottom = bounds.Y + bounds.Height;
        ReadOnlySpan<ushort> samples = field.Samples;
        bool separateChroma = field.ChromaSamples is { Length: > 0 } chroma
            && chroma.Length >= samples.Length;
        ReadOnlySpan<ushort> chromaSource = separateChroma ? field.ChromaSamples! : samples;
        BurstRotation[]? bursts = HasBurst
            ? BuildBurstRotations(chromaSource, separateChroma)
            : null;
        int stride = bounds.Width * 4;
        int colorStart = Math.Max(bounds.X, _geometry.ActiveStart);
        int colorEnd = Math.Min(right, _geometry.ActiveEnd);
        for (int y = bounds.Y; y < bottom; y++)
        {
            int lineOffset = y * _geometry.SourceLineLength;
            ReadOnlySpan<ushort> line = samples.Slice(
                Math.Min(samples.Length, lineOffset),
                Math.Clamp(samples.Length - lineOffset, 0, _geometry.SourceLineLength));
            Span<byte> row = bgra.Slice((y - bounds.Y) * stride, stride);
            bool hasColor = colorStart < colorEnd && bursts is not null && bursts[y].Valid
                && BuildDemodulatedPrefixes(chromaSource, y, separateChroma, _realPrefix0, _imaginaryPrefix0);
            int x = bounds.X;
            if (hasColor)
            {
                for (; x < colorStart; x++)
                    WriteMonochrome(row, line, luma, bounds.X, x, separateChroma);

                for (; x < colorEnd; x++)
                {
                    _ = TryDecodeChroma(_realPrefix0, _imaginaryPrefix0, y, bursts![y],
                        isFirstField, field.FieldPhaseId, x, out double u, out double v);
                    PreviewFrame.WriteBgra(row, (x - bounds.X) * 4, NativeLuma(line, luma, x, separateChroma),
                        ChromaByte(u), ChromaByte(v));
                }
            }

            for (; x < right; x++)
                WriteMonochrome(row, line, luma, bounds.X, x, separateChroma);
        }
    }

    private static byte NativeLuma(ReadOnlySpan<ushort> line, ReadOnlySpan<byte> luma, int x,
        bool separateChroma)
    {
        if (x >= line.Length)
            return 16;

        int value = line[x];
        if (!separateChroma && x >= 2)
            value = (value + line[x - 2] + 1) / 2;
        return luma[value];
    }

    private static void WriteMonochrome(Span<byte> row, ReadOnlySpan<ushort> line,
        ReadOnlySpan<byte> luma, int firstColumn, int x, bool separateChroma)
    {
        int offset = (x - firstColumn) * 4;
        byte gray = (byte)(((NativeLuma(line, luma, x, separateChroma) - 16) * 298 + 128) >> 8);
        row[offset] = gray;
        row[offset + 1] = gray;
        row[offset + 2] = gray;
        row[offset + 3] = 255;
    }

    internal void RenderPlanes(
        ReadOnlySpan<ushort> samples,
        bool separateChroma,
        bool isFirstField,
        int? fieldPhaseId,
        Span<byte> destinationU,
        Span<byte> destinationV)
    {
        BurstRotation[] bursts = BuildBurstRotations(samples, separateChroma);
        for (int y = 0; y < _geometry.ChromaHeight; y++)
        {
            int fieldY0 = y * 2;
            int fieldY1 = Math.Min(_geometry.HalfHeight - 1, fieldY0 + 1);
            int sourceLine0 = _geometry.SourceLines[fieldY0];
            int sourceLine1 = _geometry.SourceLines[fieldY1];
            BurstRotation burst0 = bursts[sourceLine0];
            BurstRotation burst1 = bursts[sourceLine1];
            bool validPrefix0 = BuildDemodulatedPrefixes(
                samples,
                sourceLine0,
                separateChroma,
                _realPrefix0,
                _imaginaryPrefix0);
            bool validPrefix1 = BuildDemodulatedPrefixes(
                samples,
                sourceLine1,
                separateChroma,
                _realPrefix1,
                _imaginaryPrefix1);
            int destinationOffset = y * _geometry.ChromaWidth;
            for (int x = 0; x < _geometry.ChromaWidth; x++)
            {
                if (_geometry.FullRaster && (x * 2 < _geometry.ActiveStart || x * 2 >= _geometry.ActiveEnd))
                {
                    continue;
                }

                double u0 = 128.0;
                double v0 = 128.0;
                bool valid0 = validPrefix0 && TryDecodeChroma(
                    _realPrefix0,
                    _imaginaryPrefix0,
                    sourceLine0,
                    burst0,
                    isFirstField,
                    fieldPhaseId,
                    x,
                    out u0,
                    out v0);
                double u1 = 128.0;
                double v1 = 128.0;
                bool valid1 = validPrefix1 && TryDecodeChroma(
                    _realPrefix1,
                    _imaginaryPrefix1,
                    sourceLine1,
                    burst1,
                    isFirstField,
                    fieldPhaseId,
                    x,
                    out u1,
                    out v1);
                if (!valid0 && !valid1)
                {
                    continue;
                }

                double u = valid0 && valid1 ? (u0 + u1) * 0.5 : valid0 ? u0 : u1;
                double v = valid0 && valid1 ? (v0 + v1) * 0.5 : valid0 ? v0 : v1;
                destinationU[destinationOffset + x] = ChromaByte(u);
                destinationV[destinationOffset + x] = ChromaByte(v);
            }
        }
    }

    private BurstRotation[] BuildBurstRotations(
        ReadOnlySpan<ushort> samples,
        bool separateChroma)
    {
        int lineCount = samples.Length / _geometry.SourceLineLength;
        int firstActiveLine = _geometry.SourceLines[0];
        int lastActiveLine = _geometry.SourceLines[^1];
        Array.Clear(_burstRotations, firstActiveLine, lastActiveLine - firstActiveLine + 1);
        int firstBurstLine = _geometry.PalChroma
            ? Math.Max(0, firstActiveLine - 2)
            : firstActiveLine;
        int lastBurstLine = _geometry.PalChroma
            ? Math.Min(lineCount - 1, lastActiveLine + 2)
            : Math.Min(lineCount - 1, lastActiveLine);
        for (int sourceLine = firstBurstLine; sourceLine <= lastBurstLine; sourceLine++)
        {
            _burstVectors[sourceLine] = DetectBurstVector(
                samples,
                sourceLine,
                separateChroma);
        }

        int lastAvailableActiveLine = Math.Min(lastActiveLine, lineCount - 1);
        for (int sourceLine = firstActiveLine; sourceLine <= lastAvailableActiveLine; sourceLine++)
        {
            BurstVector vector = _burstVectors[sourceLine];
            double magnitude = Math.Sqrt(
                (vector.Real * vector.Real)
                + (vector.Imaginary * vector.Imaginary));
            if (magnitude < MinimumBurstMagnitude)
            {
                continue;
            }

            _burstRotations[sourceLine] = new BurstRotation(
                vector.Real / magnitude,
                vector.Imaginary / magnitude,
                _geometry.PalChroma ? DetectPalVSwitch(_burstVectors, sourceLine, lineCount) : 0,
                true);
        }

        return _burstRotations;
    }

    private bool BuildDemodulatedPrefixes(
        ReadOnlySpan<ushort> samples,
        int sourceLine,
        bool separateChroma,
        Span<int> realPrefix,
        Span<int> imaginaryPrefix)
    {
        int lineOffset = checked(sourceLine * _geometry.SourceLineLength);
        if (lineOffset < 0
            || lineOffset + _geometry.SourceLineLength > samples.Length
            || (!separateChroma && _geometry.ChromaPrefixStart < 2))
        {
            return false;
        }

        int real = 0;
        int imaginary = 0;
        realPrefix[_geometry.ChromaPrefixStart] = 0;
        imaginaryPrefix[_geometry.ChromaPrefixStart] = 0;
        for (int x = _geometry.ChromaPrefixStart; x < _geometry.ChromaPrefixEnd; x++)
        {
            int value = ChromaSampleScaledByTwo(samples, lineOffset, x, separateChroma);
            AccumulateDemodulated(value, x, ref real, ref imaginary);
            realPrefix[x + 1] = real;
            imaginaryPrefix[x + 1] = imaginary;
        }

        return true;
    }

    private BurstVector DetectBurstVector(
        ReadOnlySpan<ushort> samples,
        int sourceLine,
        bool separateChroma)
    {
        int lineOffset = checked(sourceLine * _geometry.SourceLineLength);
        if (lineOffset < 0 || lineOffset + _geometry.SourceLineLength > samples.Length)
        {
            return default;
        }

        double real = 0.0;
        double imaginary = 0.0;
        int count = _geometry.BurstEnd - _geometry.BurstStart;
        if (count == 0)
        {
            return default;
        }

        for (int x = _geometry.BurstStart; x < _geometry.BurstEnd; x++)
        {
            double value = ChromaSample(samples, lineOffset, x, separateChroma);
            AccumulateDemodulated(value, x, ref real, ref imaginary);
        }

        return new BurstVector(real / count, imaginary / count);
    }

    private static int DetectPalVSwitch(
        ReadOnlySpan<BurstVector> vectors,
        int sourceLine,
        int availableLineCount)
    {
        if (sourceLine < 2 || sourceLine + 2 >= availableLineCount)
        {
            return 0;
        }

        BurstVector current = vectors[sourceLine];
        BurstVector delayed = vectors[sourceLine - 2];
        BurstVector advanced = vectors[sourceLine + 2];
        BurstVector previous = vectors[sourceLine - 1];
        BurstVector next = vectors[sourceLine + 1];
        double currentReal =
            (current.Real - ((delayed.Real + advanced.Real) * 0.5)) * 0.5;
        double currentImaginary =
            (current.Imaginary - ((delayed.Imaginary + advanced.Imaginary) * 0.5)) * 0.5;
        double oppositeReal = (next.Real - previous.Real) * 0.5;
        double oppositeImaginary = (next.Imaginary - previous.Imaginary) * 0.5;

        double currentMagnitudeSquared =
            (currentReal * currentReal) + (currentImaginary * currentImaginary);
        if (currentMagnitudeSquared == 0.0)
        {
            return 0;
        }

        double realDifference = currentReal - oppositeReal;
        double imaginaryDifference = currentImaginary - oppositeImaginary;
        double differenceMagnitudeSquared =
            (realDifference * realDifference)
            + (imaginaryDifference * imaginaryDifference);
        return differenceMagnitudeSquared < currentMagnitudeSquared * 2.0 ? 1 : -1;
    }

    private bool TryDecodeChroma(
        ReadOnlySpan<int> realPrefix,
        ReadOnlySpan<int> imaginaryPrefix,
        int sourceLine,
        BurstRotation burst,
        bool isFirstField,
        int? fieldPhaseId,
        int destinationX,
        out double u,
        out double v)
    {
        u = 128.0;
        v = 128.0;
        if (!burst.Valid)
        {
            return false;
        }

        int start = _geometry.ChromaStarts[destinationX];
        int end = _geometry.ChromaEnds[destinationX];
        int count = end - start;
        if (count <= 0)
        {
            return false;
        }

        double real = ((realPrefix[end] - realPrefix[start]) * 0.5) / count;
        double imaginary = ((imaginaryPrefix[end] - imaginaryPrefix[start]) * 0.5) / count;
        double rotatedReal = (real * burst.Real) + (imaginary * burst.Imaginary);
        double rotatedImaginary = (imaginary * burst.Real) - (real * burst.Imaginary);
        if (_geometry.NtscChroma)
        {
            u += rotatedReal * NtscUScale;
            v += rotatedImaginary * NtscVScale;
            return true;
        }

        double switchSign = burst.VSwitch;
        if (switchSign == 0.0)
        {
            switchSign = isFirstField == ((sourceLine & 1) == 0) ? 1.0 : -1.0;
            int phase = Math.Clamp(fieldPhaseId ?? 1, 1, 8);
            if (phase is 3 or 4 or 7 or 8)
            {
                switchSign = -switchSign;
            }
        }

        u += (rotatedReal + (switchSign * rotatedImaginary)) * PalUScale;
        v += (rotatedReal - (switchSign * rotatedImaginary)) * PalVScale;
        return true;
    }

    private static double ChromaSample(
        ReadOnlySpan<ushort> samples,
        int lineOffset,
        int x,
        bool separateChroma)
    {
        int index = lineOffset + x;
        if (separateChroma)
        {
            return samples[index] - 32767.0;
        }

        return ((int)samples[index] - samples[index - 2]) * 0.5;
    }

    private static int ChromaSampleScaledByTwo(
        ReadOnlySpan<ushort> samples,
        int lineOffset,
        int x,
        bool separateChroma)
    {
        int index = lineOffset + x;
        return separateChroma
            ? checked(((int)samples[index] - 32767) * 2)
            : (int)samples[index] - samples[index - 2];
    }

    private static void AccumulateDemodulated(
        double value,
        int x,
        ref double real,
        ref double imaginary)
    {
        switch (x & 3)
        {
            case 0:
                real += value;
                break;
            case 1:
                imaginary -= value;
                break;
            case 2:
                real -= value;
                break;
            default:
                imaginary += value;
                break;
        }
    }

    private static void AccumulateDemodulated(
        int value,
        int x,
        ref int real,
        ref int imaginary)
    {
        switch (x & 3)
        {
            case 0:
                real += value;
                break;
            case 1:
                imaginary -= value;
                break;
            case 2:
                real -= value;
                break;
            default:
                imaginary += value;
                break;
        }
    }

    private static byte ChromaByte(double value)
        => (byte)Math.Clamp(
            (int)Math.Round(value, MidpointRounding.AwayFromZero),
            16,
            240);

    private readonly record struct BurstRotation(
        double Real,
        double Imaginary,
        int VSwitch,
        bool Valid);

    private readonly record struct BurstVector(
        double Real,
        double Imaginary);
}
