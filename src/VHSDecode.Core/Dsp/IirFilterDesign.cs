using System.Numerics;
using static VHSDecode.Core.Dsp.IirPoleZeroDesign;
using static VHSDecode.Core.Dsp.ScipyIirCompatibility;

namespace VHSDecode.Core.Dsp;

public sealed record TransferFunction(double[] Numerator, double[] Denominator);

public enum ShelfKind
{
    Low,
    High
}

public static class IirFilterDesign
{
    public static SosSection[] ButterworthLowPass(int order, double normalizedCutoff)
    {
        return ButterworthLowHighPass(order, normalizedCutoff, highPass: false);
    }

    internal static SosSection[] ButterworthLowPassScipySos(int order, double normalizedCutoff)
    {
        (Complex[] digitalPoles, double digitalGain) = DesignButterworthLowPassZpk(
            order,
            normalizedCutoff);
        if ((order & 1) == 0)
        {
            var digitalZeros = new Complex[order];
            Array.Fill(digitalZeros, -Complex.One);
            return ZpkToNearestSos(digitalZeros, digitalPoles, digitalGain);
        }

        var paddedZeros = new Complex[order + 1];
        Array.Fill(paddedZeros, -Complex.One, 0, order);
        var paddedPoles = new Complex[order + 1];
        digitalPoles.CopyTo(paddedPoles, 0);
        return ZpkToNearestSos(paddedZeros, paddedPoles, digitalGain);
    }

    internal static TransferFunction ButterworthLowPassTransferFunction(int order, double normalizedCutoff)
    {
        (Complex[] digitalPoles, double digitalGain) = DesignButterworthLowPassZpk(
            order,
            normalizedCutoff);
        double[] numerator = PolynomialFromRepeatedRealRoot(-1.0, order);
        for (int i = 0; i < numerator.Length; i++)
        {
            numerator[i] *= digitalGain;
        }

        Complex[] denominatorComplex = PolynomialFromRootsNumpy(digitalPoles);
        return new TransferFunction(numerator, ToRealCoefficients(denominatorComplex));
    }

    internal static (Complex[] DigitalPoles, double DigitalGain) DesignButterworthLowPassZpk(
        int order,
        double normalizedCutoff)
    {
        if (order <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        ValidateNormalizedFrequency(normalizedCutoff);
        const double digitalSampleRate = 2.0;
        double warped = (2.0 * digitalSampleRate)
            * Math.Tan((Math.PI * normalizedCutoff) / digitalSampleRate);
        Complex[] prototypePoles = BuildButterworthPrototypePoles(
            order,
            useComplexAngleDivision: true);
        var analogPoles = new Complex[order];
        for (int i = 0; i < analogPoles.Length; i++)
        {
            analogPoles[i] = new Complex(
                prototypePoles[i].Real * warped,
                prototypePoles[i].Imaginary * warped);
        }

        double analogGain = Math.Pow(warped, order);
        double bilinearScale = 2.0 * digitalSampleRate;
        var digitalPoles = new Complex[order];
        Complex bilinearDenominatorProduct = Complex.One;
        for (int i = 0; i < order; i++)
        {
            Complex denominator = new(
                bilinearScale - analogPoles[i].Real,
                -analogPoles[i].Imaginary);
            Complex digitalPole = NumpyComplexDivide(
                new Complex(
                    bilinearScale + analogPoles[i].Real,
                    analogPoles[i].Imaginary),
                denominator);
            digitalPoles[i] = digitalPole.Imaginary == 0.0
                ? new Complex(digitalPole.Real, 0.0)
                : digitalPole;
            bilinearDenominatorProduct = NumpySimdComplexMultiply(
                bilinearDenominatorProduct,
                denominator);
        }

        double digitalGain = analogGain * NumpyComplexDivide(
            Complex.One,
            bilinearDenominatorProduct).Real;
        return (digitalPoles, digitalGain);
    }

    public static SosSection[] ButterworthHighPass(int order, double normalizedCutoff)
    {
        return ButterworthLowHighPass(order, normalizedCutoff, highPass: true);
    }

    internal static SosSection[] ButterworthHighPassScipySos(int order, double normalizedCutoff)
    {
        (_, _, Complex[] digitalPoles, double digitalGain) = DesignButterworthHighPassZpk(
            order,
            normalizedCutoff,
            matchScipySosReduction: true);
        if ((order & 1) == 0)
        {
            var digitalZeros = new Complex[order];
            Array.Fill(digitalZeros, Complex.One);
            return ZpkToNearestSos(digitalZeros, digitalPoles, digitalGain);
        }

        var sections = new List<(SosSection Section, double Radius)>((order + 1) / 2);
        var remainingPoles = digitalPoles.ToList();
        int realIndex = remainingPoles.FindIndex(value => value.Imaginary == 0.0);
        if (realIndex < 0)
        {
            throw new InvalidOperationException("An odd Butterworth filter must have one real pole.");
        }

        Complex realPole = remainingPoles[realIndex];
        remainingPoles.RemoveAt(realIndex);
        sections.Add((
            new SosSection(1.0, -1.0, 0.0, 1.0, -realPole.Real, 0.0),
            realPole.Magnitude));

        while (remainingPoles.Count > 0)
        {
            int firstIndex = remainingPoles.FindIndex(value => value.Imaginary > 0.0);
            Complex first = remainingPoles[firstIndex];
            remainingPoles.RemoveAt(firstIndex);
            int secondIndex = IndexOfNearest(remainingPoles, Complex.Conjugate(first));
            Complex second = remainingPoles[secondIndex];
            remainingPoles.RemoveAt(secondIndex);
            sections.Add((
                new SosSection(
                    1.0,
                    -2.0,
                    1.0,
                    1.0,
                    -(first + second).Real,
                    NumpyComplexMultiply(first, second).Real),
                Math.Max(first.Magnitude, second.Magnitude)));
        }

        SosSection[] ordered = sections
            .OrderBy(section => section.Radius)
            .Select(section => section.Section)
            .ToArray();
        ordered[0] = ordered[0] with
        {
            B0 = ordered[0].B0 * digitalGain,
            B1 = ordered[0].B1 * digitalGain,
            B2 = ordered[0].B2 * digitalGain
        };
        return ordered;
    }

    public static TransferFunction ButterworthHighPassTransferFunction(int order, double normalizedCutoff)
    {
        if (VhsSharpnessHighPass.CreatePinned(order, normalizedCutoff) is { } pinned)
        {
            return pinned;
        }

        (_, _, Complex[] digitalPoles, double digitalGain) = DesignButterworthHighPassZpk(
            order,
            normalizedCutoff);
        double[] numerator = PolynomialFromRepeatedRealRoot(1.0, order);
        for (int i = 0; i < numerator.Length; i++)
        {
            numerator[i] *= digitalGain;
        }

        Complex[] denominatorComplex = PolynomialFromRootsNumpy(digitalPoles);
        return new TransferFunction(numerator, ToRealCoefficients(denominatorComplex));
    }

    internal static (
        Complex[] PrototypePoles,
        Complex[] AnalogPoles,
        Complex[] DigitalPoles,
        double DigitalGain) DesignButterworthHighPassZpk(
            int order,
            double normalizedCutoff,
            bool matchScipySosReduction = false)
    {
        if (order <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        ValidateNormalizedFrequency(normalizedCutoff);

        const double digitalSampleRate = 2.0;
        double warped = (2.0 * digitalSampleRate)
            * Math.Tan((Math.PI * normalizedCutoff) / digitalSampleRate);
        Complex[] prototypePoles = BuildButterworthPrototypePoles(order);

        Complex prototypePoleProduct = Complex.One;
        foreach (Complex pole in prototypePoles)
        {
            prototypePoleProduct = matchScipySosReduction && (order & 1) == 0
                ? NumpySimdComplexMultiply(prototypePoleProduct, -pole)
                : NumpyComplexMultiply(prototypePoleProduct, -pole);
        }

        double analogGain = NumpyComplexDivide(Complex.One, prototypePoleProduct).Real;
        var analogPoles = new Complex[order];
        for (int i = 0; i < analogPoles.Length; i++)
        {
            analogPoles[i] = NumpyComplexDivide(new Complex(warped, 0.0), prototypePoles[i]);
        }

        double bilinearScale = 2.0 * digitalSampleRate;
        var digitalPoles = new Complex[order];
        Complex bilinearDenominatorProduct = Complex.One;
        double bilinearNumeratorProduct = 1.0;
        for (int i = 0; i < order; i++)
        {
            Complex denominator = new(
                bilinearScale - analogPoles[i].Real,
                -analogPoles[i].Imaginary);
            digitalPoles[i] = NumpyComplexDivide(
                new Complex(
                    bilinearScale + analogPoles[i].Real,
                    analogPoles[i].Imaginary),
                denominator);
            bilinearDenominatorProduct = matchScipySosReduction
                ? NumpySimdComplexMultiply(bilinearDenominatorProduct, denominator)
                : NumpyComplexMultiply(bilinearDenominatorProduct, denominator);
            bilinearNumeratorProduct *= bilinearScale;
        }

        double digitalGain = analogGain * NumpyComplexDivide(
            new Complex(bilinearNumeratorProduct, 0.0),
            bilinearDenominatorProduct).Real;
        return (prototypePoles, analogPoles, digitalPoles, digitalGain);
    }

    internal static Complex[] BuildButterworthPrototypePoles(
        int order,
        bool useComplexAngleDivision = false)
    {
        if (order == 2)
        {
            return
            [
                new Complex(-0.7071067811865476, 0.7071067811865476),
                new Complex(-0.7071067811865476, -0.7071067811865476)
            ];
        }

        if (order == 6)
        {
            return
            [
                new Complex(-0.25881904510252096, 0.9659258262890682),
                new Complex(-0.7071067811865476, 0.7071067811865476),
                new Complex(-0.9659258262890683, 0.25881904510252074),
                new Complex(-0.9659258262890683, -0.25881904510252074),
                new Complex(-0.7071067811865476, -0.7071067811865476),
                new Complex(-0.25881904510252096, -0.9659258262890682)
            ];
        }

        if (order == 12)
        {
            return
            [
                new Complex(-0.13052619222005193, 0.9914448613738104),
                new Complex(-0.38268343236508984, 0.9238795325112867),
                new Complex(-0.6087614290087207, 0.7933533402912352),
                new Complex(-0.7933533402912353, 0.6087614290087205),
                new Complex(-0.9238795325112867, 0.3826834323650898),
                new Complex(-0.9914448613738104, 0.13052619222005157),
                new Complex(-0.9914448613738104, -0.13052619222005157),
                new Complex(-0.9238795325112867, -0.3826834323650898),
                new Complex(-0.7933533402912353, -0.6087614290087205),
                new Complex(-0.6087614290087207, -0.7933533402912352),
                new Complex(-0.38268343236508984, -0.9238795325112867),
                new Complex(-0.13052619222005193, -0.9914448613738104)
            ];
        }

        if (order == 20)
        {
            return
            [
                new Complex(-0.078459095727845, 0.996917333733128),
                new Complex(-0.23344536385590525, 0.9723699203976767),
                new Complex(-0.38268343236508984, 0.9238795325112867),
                new Complex(-0.5224985647159487, 0.8526401643540923),
                new Complex(-0.6494480483301837, 0.7604059656000309),
                new Complex(-0.7604059656000309, 0.6494480483301837),
                new Complex(-0.8526401643540923, 0.5224985647159488),
                new Complex(-0.9238795325112867, 0.3826834323650898),
                new Complex(-0.9723699203976766, 0.2334453638559054),
                new Complex(-0.996917333733128, 0.07845909572784494),
                new Complex(-0.996917333733128, -0.07845909572784494),
                new Complex(-0.9723699203976766, -0.2334453638559054),
                new Complex(-0.9238795325112867, -0.3826834323650898),
                new Complex(-0.8526401643540923, -0.5224985647159488),
                new Complex(-0.7604059656000309, -0.6494480483301837),
                new Complex(-0.6494480483301837, -0.7604059656000309),
                new Complex(-0.5224985647159487, -0.8526401643540923),
                new Complex(-0.38268343236508984, -0.9238795325112867),
                new Complex(-0.23344536385590525, -0.9723699203976767),
                new Complex(-0.078459095727845, -0.996917333733128)
            ];
        }

        var poles = new Complex[order];
        for (int index = 0, m = -order + 1; index < order; index++, m += 2)
        {
            double angle = useComplexAngleDivision
                ? NumpyComplexDivide(
                    new Complex(0.0, Math.PI * m),
                    new Complex(2.0 * order, 0.0)).Imaginary
                : (Math.PI * m) / (2.0 * order);
            poles[index] = new Complex(-Math.Cos(angle), -Math.Sin(angle));
        }

        return poles;
    }

    public static (int Order, double NormalizedCutoff) ButterworthLowPassOrder(
        double normalizedPassFrequency,
        double normalizedStopFrequency,
        double passRippleDb,
        double stopAttenuationDb)
    {
        ValidateNormalizedFrequency(normalizedPassFrequency);
        ValidateNormalizedFrequency(normalizedStopFrequency);
        if (normalizedPassFrequency >= normalizedStopFrequency)
        {
            throw new ArgumentException("Low-pass stop frequency must be above the pass frequency.");
        }

        if (passRippleDb <= 0.0 || stopAttenuationDb <= 0.0 || passRippleDb >= stopAttenuationDb)
        {
            throw new ArgumentException("Butterworth attenuation values must satisfy 0 < passRippleDb < stopAttenuationDb.");
        }

        double warpedPass = Math.Tan(Math.PI * normalizedPassFrequency / 2.0);
        double warpedStop = Math.Tan(Math.PI * normalizedStopFrequency / 2.0);
        double naturalRatio = warpedStop / warpedPass;
        double pass = Math.Pow(10.0, 0.1 * Math.Abs(passRippleDb)) - 1.0;
        double stop = Math.Pow(10.0, 0.1 * Math.Abs(stopAttenuationDb)) - 1.0;
        int order = checked((int)Math.Ceiling(
            Math.Log10(stop / pass) / (2.0 * Math.Log10(naturalRatio))));
        double prototypeNatural = Math.Pow(pass, -1.0 / (2.0 * order));
        double warpedNatural = prototypeNatural * warpedPass;
        double normalizedNatural = Math.Atan(warpedNatural) * 2.0 / Math.PI;
        return (order, normalizedNatural);
    }

    public static TransferFunction ButterworthBandPass(int order, double normalizedLowCutoff, double normalizedHighCutoff)
    {
        (Complex[] digitalZeros, Complex[] digitalPoles, Complex gain) = DesignButterworthBandPassZpk(
            order,
            normalizedLowCutoff,
            normalizedHighCutoff);
        Complex[] numerator = PolynomialFromRootsOpenBlasDot(digitalZeros);
        Complex[] denominator = PolynomialFromRootsOpenBlasDot(digitalPoles);

        for (int i = 0; i < numerator.Length; i++)
        {
            numerator[i] *= gain;
        }

        return new TransferFunction(ToRealCoefficients(numerator), ToRealCoefficients(denominator));
    }

    internal static SosSection[] ChebyshevTypeIIBandPassSos(
        int order, double stopAttenuationDb, double lowCutoffHz, double highCutoffHz, double sampleRateHz)
        => ChebyshevIirDesign.ChebyshevTypeIIBandPassSos(
            order, stopAttenuationDb, lowCutoffHz, highCutoffHz, sampleRateHz);

    internal static SosSection[] ChebyshevTypeIIHighPassSos(
        int order, double stopAttenuationDb, double cutoffHz, double sampleRateHz)
        => ChebyshevIirDesign.ChebyshevTypeIIHighPassSos(order, stopAttenuationDb, cutoffHz, sampleRateHz);

    public static SosSection[] ButterworthBandPassSos(int order, double normalizedLowCutoff, double normalizedHighCutoff)
    {
        if (order == 1)
        {
            return [ButterworthBandPassFirstOrderSos(normalizedLowCutoff, normalizedHighCutoff)];
        }

        (Complex[] zeros, Complex[] poles, Complex gain) = DesignButterworthBandPassZpk(
            order,
            normalizedLowCutoff,
            normalizedHighCutoff);
        return ZpkToNearestSos(zeros, poles, gain.Real);
    }

    private static SosSection ButterworthBandPassFirstOrderSos(
        double normalizedLowCutoff,
        double normalizedHighCutoff)
    {
        ValidateNormalizedFrequency(normalizedLowCutoff);
        ValidateNormalizedFrequency(normalizedHighCutoff);
        if (normalizedLowCutoff >= normalizedHighCutoff)
        {
            throw new ArgumentException("Band-pass low cutoff must be below the high cutoff.");
        }

        const double sampleRate = 2.0;
        const double bilinearScale = 2.0 * sampleRate;
        double warpedLow = (2.0 * sampleRate)
            * Math.Tan((Math.PI * normalizedLowCutoff) / sampleRate);
        double warpedHigh = (2.0 * sampleRate)
            * Math.Tan((Math.PI * normalizedHighCutoff) / sampleRate);
        double bandwidth = warpedHigh - warpedLow;
        double center = Math.Sqrt(warpedLow * warpedHigh);

        double analogPoleReal = (-1.0 * bandwidth) / 2.0;
        double analogPoleImaginary = Math.Sqrt(
            (center * center) - (analogPoleReal * analogPoleReal));
        Complex analogPole1 = new(analogPoleReal, -analogPoleImaginary);
        Complex analogPole2 = new(analogPoleReal, analogPoleImaginary);
        Complex digitalPole1 = NumpyComplexDivide(
            new Complex(
                bilinearScale + analogPole1.Real,
                analogPole1.Imaginary),
            new Complex(
                bilinearScale - analogPole1.Real,
                -analogPole1.Imaginary));
        Complex digitalPole2 = NumpyComplexDivide(
            new Complex(
                bilinearScale + analogPole2.Real,
                analogPole2.Imaginary),
            new Complex(
                bilinearScale - analogPole2.Real,
                -analogPole2.Imaginary));

        Complex denominatorProduct = NumpyComplexMultiply(
            new Complex(
                bilinearScale - analogPole1.Real,
                -analogPole1.Imaginary),
            new Complex(
                bilinearScale - analogPole2.Real,
                -analogPole2.Imaginary));
        Complex gainRatio = NumpyComplexDivide(
            new Complex(bilinearScale, 0.0),
            denominatorProduct);
        double gain = bandwidth * gainRatio.Real;
        double denominator1 = -(digitalPole1.Real + digitalPole2.Real);
        double denominator2 = NumpyComplexMultiply(digitalPole1, digitalPole2).Real;
        return new SosSection(
            gain,
            0.0 * gain,
            -1.0 * gain,
            1.0,
            denominator1,
            denominator2);
    }

    public static TransferFunction ButterworthBandStop(int order, double normalizedLowCutoff, double normalizedHighCutoff)
    {
        (Complex[] digitalZeros, Complex[] digitalPoles, double digitalGain) = DesignButterworthBandStopZpk(
            order,
            normalizedLowCutoff,
            normalizedHighCutoff);
        Complex[] numerator = PolynomialFromRootsNumpy(digitalZeros);
        Complex[] denominator = PolynomialFromRootsNumpy(digitalPoles);
        for (int i = 0; i < numerator.Length; i++)
        {
            numerator[i] = new Complex(
                numerator[i].Real * digitalGain,
                numerator[i].Imaginary * digitalGain);
        }

        return new TransferFunction(ToRealCoefficients(numerator), ToRealCoefficients(denominator));
    }

    internal static (Complex[] DigitalZeros, Complex[] DigitalPoles, double DigitalGain)
        DesignButterworthBandStopZpk(
            int order,
            double normalizedLowCutoff,
            double normalizedHighCutoff)
    {
        if (order <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        ValidateNormalizedFrequency(normalizedLowCutoff);
        ValidateNormalizedFrequency(normalizedHighCutoff);
        if (normalizedLowCutoff >= normalizedHighCutoff)
        {
            throw new ArgumentException("Band-stop low cutoff must be below the high cutoff.");
        }

        const double sampleRate = 2.0;
        double warpedLow = 2.0 * sampleRate * Math.Tan(Math.PI * normalizedLowCutoff / 2.0);
        double warpedHigh = 2.0 * sampleRate * Math.Tan(Math.PI * normalizedHighCutoff / 2.0);
        double bandwidth = warpedHigh - warpedLow;
        double center = Math.Sqrt(warpedLow * warpedHigh);

        Complex[] prototypePoles = BuildButterworthPrototypePoles(order);
        Complex prototypePoleProduct = Complex.One;
        foreach (Complex pole in prototypePoles)
        {
            prototypePoleProduct = NumpyComplexMultiply(prototypePoleProduct, -pole);
        }

        double analogGain = NumpyComplexDivide(Complex.One, prototypePoleProduct).Real;
        var positiveAnalogPoles = new Complex[order];
        var negativeAnalogPoles = new Complex[order];
        double centerSquared = center * center;
        for (int i = 0; i < order; i++)
        {
            Complex highPassPole = NumpyComplexDivide(
                new Complex(bandwidth / 2.0, 0.0),
                prototypePoles[i]);
            Complex squared = NumpyComplexMultiply(highPassPole, highPassPole);
            Complex root = Complex.Sqrt(new Complex(squared.Real - centerSquared, squared.Imaginary));
            positiveAnalogPoles[i] = highPassPole + root;
            negativeAnalogPoles[i] = highPassPole - root;
        }

        Complex[] analogPoles = [.. positiveAnalogPoles, .. negativeAnalogPoles];
        Complex[] analogZeros =
        [
            .. Enumerable.Repeat(new Complex(0.0, center), order),
            .. Enumerable.Repeat(new Complex(0.0, -center), order)
        ];
        double bilinearScale = 2.0 * sampleRate;
        var digitalZeros = new Complex[analogZeros.Length];
        var digitalPoles = new Complex[analogPoles.Length];
        Complex bilinearNumeratorProduct = Complex.One;
        Complex bilinearDenominatorProduct = Complex.One;
        for (int i = 0; i < analogZeros.Length; i++)
        {
            Complex bilinearNumerator = new(
                bilinearScale + analogZeros[i].Real,
                analogZeros[i].Imaginary);
            Complex bilinearDenominator = new(
                bilinearScale - analogZeros[i].Real,
                -analogZeros[i].Imaginary);
            digitalZeros[i] = NumpyComplexDivide(bilinearNumerator, bilinearDenominator);
            bilinearNumeratorProduct = NumpyComplexMultiply(bilinearNumeratorProduct, bilinearDenominator);
        }

        for (int i = 0; i < analogPoles.Length; i++)
        {
            Complex bilinearNumerator = new(
                bilinearScale + analogPoles[i].Real,
                analogPoles[i].Imaginary);
            Complex bilinearDenominator = new(
                bilinearScale - analogPoles[i].Real,
                -analogPoles[i].Imaginary);
            digitalPoles[i] = NumpyComplexDivide(bilinearNumerator, bilinearDenominator);
            bilinearDenominatorProduct = NumpyComplexMultiply(bilinearDenominatorProduct, bilinearDenominator);
        }

        double digitalGain = analogGain * NumpyComplexDivide(
            bilinearNumeratorProduct,
            bilinearDenominatorProduct).Real;
        return (digitalZeros, digitalPoles, digitalGain);
    }

    public static TransferFunction Notch(double normalizedFrequency, double q)
    {
        ValidateNormalizedFrequency(normalizedFrequency);
        if (q <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(q));
        }

        double bandwidth = (normalizedFrequency / q) * Math.PI;
        double omega = normalizedFrequency * Math.PI;
        double beta = Math.Tan(bandwidth / 2.0);
        double gain = 1.0 / (1.0 + beta);
        double cos = Math.Cos(omega);
        return new TransferFunction(
            [gain, (-2.0 * cos) * gain, gain],
            [1.0, (-2.0 * gain) * cos, (2.0 * gain) - 1.0]);
    }

    public static TransferFunction PeakingConstantQ(double normalizedFrequency, double gainDb, double bandwidthOctaves)
    {
        ValidateNormalizedFrequency(normalizedFrequency);
        if (bandwidthOctaves <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bandwidthOctaves));
        }

        double q = 1.0 / (2.0 * Math.Sinh((Math.Log(2.0) / 2.0) * bandwidthOctaves));
        double gain = Math.Pow(10.0, gainDb / 20.0);
        double zeroGain = gainDb > 0 ? gain : 1.0;
        double poleGain = gainDb > 0 ? 1.0 : gain;
        double warped = 4.0 * Math.Tan(Math.PI * normalizedFrequency / 2.0);

        double[] analogNumerator = [1.0, (zeroGain / q) * warped, warped * warped];
        double[] analogDenominator = [1.0, (1.0 / (poleGain * q)) * warped, warped * warped];
        return BilinearSecondOrder(analogNumerator, analogDenominator, sampleRate: 2.0);
    }

    public static TransferFunction Shelf(
        double centerFrequencyHz,
        double gainDb,
        ShelfKind kind,
        double sampleRateHz,
        double q)
    {
        if (centerFrequencyHz <= 0 || sampleRateHz <= 0 || centerFrequencyHz >= sampleRateHz / 2.0)
        {
            throw new ArgumentOutOfRangeException(nameof(centerFrequencyHz));
        }

        if (q <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(q));
        }

        double gain = Math.Pow(10.0, gainDb / 40.0);
        double omega = Math.Tau * (centerFrequencyHz / sampleRateHz);
        double alpha = Math.Sin(omega) / (2.0 * q);
        double cos = Math.Cos(omega);
        double rootGain = Math.Sqrt(gain);

        double b0;
        double b1;
        double b2;
        double a0;
        double a1;
        double a2;
        if (kind == ShelfKind.Low)
        {
            b0 = gain * ((gain + 1.0) - ((gain - 1.0) * cos) + (2.0 * rootGain * alpha));
            b1 = 2.0 * gain * ((gain - 1.0) - ((gain + 1.0) * cos));
            b2 = gain * ((gain + 1.0) - ((gain - 1.0) * cos) - (2.0 * rootGain * alpha));
            a0 = (gain + 1.0) + ((gain - 1.0) * cos) + (2.0 * rootGain * alpha);
            a1 = -2.0 * ((gain - 1.0) + ((gain + 1.0) * cos));
            a2 = (gain + 1.0) + ((gain - 1.0) * cos) - (2.0 * rootGain * alpha);
        }
        else
        {
            b0 = gain * ((gain + 1.0) + ((gain - 1.0) * cos) + (2.0 * rootGain * alpha));
            b1 = -2.0 * gain * ((gain - 1.0) + ((gain + 1.0) * cos));
            b2 = gain * ((gain + 1.0) + ((gain - 1.0) * cos) - (2.0 * rootGain * alpha));
            a0 = (gain + 1.0) - ((gain - 1.0) * cos) + (2.0 * rootGain * alpha);
            a1 = 2.0 * ((gain - 1.0) - ((gain + 1.0) * cos));
            a2 = (gain + 1.0) - ((gain - 1.0) * cos) - (2.0 * rootGain * alpha);
        }

        return new TransferFunction([b0, b1, b2], [a0, a1, a2]);
    }

    public static TransferFunction VideoDeEmphasisShelf(
        double sampleRateHz,
        double gainDb,
        double midpointHz,
        double q)
    {
        TransferFunction preEmphasis = Shelf(midpointHz, gainDb, ShelfKind.High, sampleRateHz, q);
        return new TransferFunction(
            preEmphasis.Denominator.ToArray(),
            preEmphasis.Numerator.ToArray());
    }

    public static TransferFunction EmphasisIir(double zeroTimeConstant, double poleTimeConstant, double sampleRateHz)
    {
        if (zeroTimeConstant <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(zeroTimeConstant));
        }

        if (poleTimeConstant <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(poleTimeConstant));
        }

        if (sampleRateHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz));
        }

        double zeroFrequency = 2.0 * sampleRateHz * Math.Tan((1.0 / zeroTimeConstant) / (2.0 * sampleRateHz));
        double poleFrequency = 2.0 * sampleRateHz * Math.Tan((1.0 / poleTimeConstant) / (2.0 * sampleRateHz));
        double gain = poleFrequency / zeroFrequency;
        return BilinearFirstOrder(
            [gain, gain * zeroFrequency],
            [1.0, poleFrequency],
            sampleRateHz);
    }

    public static Complex[] FrequencyResponse(TransferFunction filter, int length, bool whole = true)
        => IirFrequencyResponse.FrequencyResponse(filter, length, whole);

    public static Complex[] FrequencyResponse(IReadOnlyList<SosSection> sections, int length, bool whole = true)
        => IirFrequencyResponse.FrequencyResponse(sections, length, whole);

    public static double[] MagnitudeResponse(IReadOnlyList<SosSection> sections, int length, bool whole = true)
        => IirFrequencyResponse.MagnitudeResponse(sections, length, whole);

    private static SosSection[] ButterworthLowHighPass(int order, double normalizedCutoff, bool highPass)
    {
        if (order <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        ValidateNormalizedFrequency(normalizedCutoff);
        double k = Math.Tan(Math.PI * normalizedCutoff / 2.0);
        int secondOrderSections = order / 2;
        bool hasFirstOrder = (order % 2) != 0;
        var sections = new List<SosSection>(secondOrderSections + (hasFirstOrder ? 1 : 0));

        for (int sectionIndex = 0; sectionIndex < secondOrderSections; sectionIndex++)
        {
            double q = 1.0 / (2.0 * Math.Sin(((2.0 * sectionIndex) + 1.0) * Math.PI / (2.0 * order)));
            sections.Add(highPass ? HighPassBiquad(k, q) : LowPassBiquad(k, q));
        }

        if (hasFirstOrder)
        {
            sections.Add(highPass ? HighPassFirstOrder(k) : LowPassFirstOrder(k));
        }

        return sections.ToArray();
    }

    private static SosSection LowPassFirstOrder(double k)
    {
        double norm = 1.0 / (1.0 + k);
        return new SosSection(k * norm, k * norm, 0.0, 1.0, (k - 1.0) * norm, 0.0);
    }

    private static SosSection HighPassFirstOrder(double k)
    {
        double norm = 1.0 / (1.0 + k);
        return new SosSection(norm, -norm, 0.0, 1.0, (k - 1.0) * norm, 0.0);
    }

    private static SosSection LowPassBiquad(double k, double q)
    {
        double k2 = k * k;
        double norm = 1.0 / (1.0 + (k / q) + k2);
        return new SosSection(
            k2 * norm,
            2.0 * k2 * norm,
            k2 * norm,
            1.0,
            2.0 * (k2 - 1.0) * norm,
            (1.0 - (k / q) + k2) * norm);
    }

    private static SosSection HighPassBiquad(double k, double q)
    {
        double k2 = k * k;
        double norm = 1.0 / (1.0 + (k / q) + k2);
        return new SosSection(
            norm,
            -2.0 * norm,
            norm,
            1.0,
            2.0 * (k2 - 1.0) * norm,
            (1.0 - (k / q) + k2) * norm);
    }

    private static (Complex[] Zeros, Complex[] Poles, Complex Gain) DesignButterworthBandPassZpk(
        int order,
        double normalizedLowCutoff,
        double normalizedHighCutoff)
    {
        if (order <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(order));
        }

        ValidateNormalizedFrequency(normalizedLowCutoff);
        ValidateNormalizedFrequency(normalizedHighCutoff);
        if (normalizedLowCutoff >= normalizedHighCutoff)
        {
            throw new ArgumentException("Band-pass low cutoff must be below the high cutoff.");
        }

        const double sampleRate = 2.0;
        double warpedLow = 2.0 * sampleRate * Math.Tan(Math.PI * normalizedLowCutoff / 2.0);
        double warpedHigh = 2.0 * sampleRate * Math.Tan(Math.PI * normalizedHighCutoff / 2.0);
        double bandwidth = warpedHigh - warpedLow;
        double center = Math.Sqrt(warpedLow * warpedHigh);
        Complex[] prototypePoles = BuildButterworthPrototypePoles(order);
        var positiveAnalogPoles = new Complex[order];
        var negativeAnalogPoles = new Complex[order];
        for (int i = 0; i < order; i++)
        {
            Complex scaledPole = prototypePoles[i] * (bandwidth / 2.0);
            Complex root = Complex.Sqrt(
                NumpyComplexMultiply(scaledPole, scaledPole) - (center * center));
            positiveAnalogPoles[i] = scaledPole + root;
            negativeAnalogPoles[i] = scaledPole - root;
        }

        Complex[] analogPoles = [.. positiveAnalogPoles, .. negativeAnalogPoles];
        double bilinearScale = 2.0 * sampleRate;
        var digitalZeros = new Complex[2 * order];
        for (int i = 0; i < order; i++)
        {
            digitalZeros[i] = Complex.One;
            digitalZeros[order + i] = -Complex.One;
        }

        var digitalPoles = new Complex[analogPoles.Length];
        Complex denominatorProduct = Complex.One;
        for (int i = 0; i < analogPoles.Length; i++)
        {
            Complex pole = analogPoles[i];
            Complex denominator = new(bilinearScale - pole.Real, -pole.Imaginary);
            digitalPoles[i] = NumpyComplexDivide(
                new Complex(bilinearScale + pole.Real, pole.Imaginary),
                denominator);
            denominatorProduct = NumpySimdComplexMultiply(denominatorProduct, denominator);
        }

        double analogGain = Math.Pow(bandwidth, order);
        double numeratorProduct = Math.Pow(bilinearScale, order);
        double digitalGain = analogGain * NumpyComplexDivide(
            new Complex(numeratorProduct, 0.0),
            denominatorProduct).Real;
        return (digitalZeros, digitalPoles, new Complex(digitalGain, 0.0));
    }

    private static TransferFunction BilinearSecondOrder(
        ReadOnlySpan<double> analogNumerator,
        ReadOnlySpan<double> analogDenominator,
        double sampleRate)
    {
        if (analogNumerator.Length != 3 || analogDenominator.Length != 3)
        {
            throw new ArgumentException("Only second-order transfer functions are supported.");
        }

        double c = 2.0 * sampleRate;
        double c2 = c * c;
        double n0 = (analogNumerator[0] * c2) + (analogNumerator[1] * c) + analogNumerator[2];
        double n1 = (-2.0 * analogNumerator[0] * c2) + (2.0 * analogNumerator[2]);
        double n2 = (analogNumerator[0] * c2) - (analogNumerator[1] * c) + analogNumerator[2];
        double d0 = (analogDenominator[0] * c2) + (analogDenominator[1] * c) + analogDenominator[2];
        double d1 = (-2.0 * analogDenominator[0] * c2) + (2.0 * analogDenominator[2]);
        double d2 = (analogDenominator[0] * c2) - (analogDenominator[1] * c) + analogDenominator[2];

        return new TransferFunction(
            [n0 / d0, n1 / d0, n2 / d0],
            [1.0, d1 / d0, d2 / d0]);
    }

    private static TransferFunction BilinearFirstOrder(
        ReadOnlySpan<double> analogNumerator,
        ReadOnlySpan<double> analogDenominator,
        double sampleRate)
    {
        if (analogNumerator.Length != 2 || analogDenominator.Length != 2)
        {
            throw new ArgumentException("Only first-order transfer functions are supported.");
        }

        // SciPy 1.18 splits 2*fs through sqrt before polynomial expansion.
        double factor = Math.Sqrt(sampleRate * 2.0);
        double inverseFactor = 1.0 / factor;
        double numeratorConstant = (analogNumerator[1] * inverseFactor)
            + (analogNumerator[0] * -factor);
        double numeratorLinear = (analogNumerator[1] * inverseFactor)
            + (analogNumerator[0] * factor);
        double denominatorConstant = (analogDenominator[1] * inverseFactor)
            + (analogDenominator[0] * -factor);
        double denominatorLinear = (analogDenominator[1] * inverseFactor)
            + (analogDenominator[0] * factor);

        return new TransferFunction(
            [numeratorLinear / denominatorLinear, numeratorConstant / denominatorLinear],
            [denominatorLinear / denominatorLinear, denominatorConstant / denominatorLinear]);
    }

    private static Complex EvaluatePolynomial(ReadOnlySpan<double> coefficients, double omega)
    {
        Complex sum = Complex.Zero;
        for (int k = 0; k < coefficients.Length; k++)
        {
            sum += coefficients[k] * Complex.FromPolarCoordinates(1.0, -omega * k);
        }

        return sum;
    }

    private static Complex EvaluatePolynomial(ReadOnlySpan<Complex> coefficients, double omega)
    {
        Complex sum = Complex.Zero;
        for (int k = 0; k < coefficients.Length; k++)
        {
            sum += coefficients[k] * Complex.FromPolarCoordinates(1.0, -omega * k);
        }

        return sum;
    }

    internal static Complex[] PolynomialFromRoots(IReadOnlyList<Complex> roots)
    {
        Complex[] coefficients = [Complex.One];
        foreach (Complex root in roots)
        {
            var next = new Complex[coefficients.Length + 1];
            for (int i = 0; i < coefficients.Length; i++)
            {
                next[i] += coefficients[i];
                next[i + 1] -= coefficients[i] * root;
            }

            coefficients = next;
        }

        return coefficients;
    }

    private static double[] PolynomialFromRepeatedRealRoot(double root, int count)
    {
        double[] coefficients = [1.0];
        for (int rootIndex = 0; rootIndex < count; rootIndex++)
        {
            var next = new double[coefficients.Length + 1];
            for (int i = 0; i < coefficients.Length; i++)
            {
                next[i] += coefficients[i];
                next[i + 1] -= coefficients[i] * root;
            }

            coefficients = next;
        }

        return coefficients;
    }

    private static double[] ToRealCoefficients(IReadOnlyList<Complex> coefficients)
    {
        var real = new double[coefficients.Count];
        for (int i = 0; i < coefficients.Count; i++)
        {
            real[i] = coefficients[i].Real;
        }

        return real;
    }

    private static void ValidateNormalizedFrequency(double normalizedFrequency)
    {
        if (normalizedFrequency <= 0.0 || normalizedFrequency >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizedFrequency), "Frequency must be normalized to the Nyquist range (0, 1).");
        }
    }
}
