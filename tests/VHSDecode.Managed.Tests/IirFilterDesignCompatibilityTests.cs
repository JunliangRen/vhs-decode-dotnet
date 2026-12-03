using System.Buffers.Binary;
using System.Security.Cryptography;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class IirFilterDesignCompatibilityTests
{
    [Theory]
    [InlineData(17, 4598945745717935080L, "80BE89036352BF12647ACB2DAE1EB5C8C29091D2BD945873FDDFAD7DA6C9CB60")]
    [InlineData(20, 4593888337393463083L, "F41CBB92E2198517F4F263A411C7AE06E88AE1597BE15828A6886B1F4978BC47")]
    public void PinnedVhsSharpnessDesignKeepsEveryCoefficientBit(int order, long cutoffBits, string expectedHash)
    {
        double cutoff = BitConverter.Int64BitsToDouble(cutoffBits);
        TransferFunction highPass = IirFilterDesign.ButterworthHighPassTransferFunction(order, cutoff);

        Assert.Equal(order + 1, highPass.Numerator.Length);
        Assert.Equal(order + 1, highPass.Denominator.Length);
        Assert.Equal(expectedHash, CoefficientHash(highPass));
        Assert.NotEqual(expectedHash, CoefficientHash(
            IirFilterDesign.ButterworthHighPassTransferFunction(order, Math.BitIncrement(cutoff))));
        Assert.NotEqual(expectedHash, CoefficientHash(
            IirFilterDesign.ButterworthHighPassTransferFunction(order - 1, cutoff)));

        highPass.Numerator[0] = double.NaN;
        highPass.Denominator[0] = double.NaN;
        Assert.Equal(expectedHash, CoefficientHash(
            IirFilterDesign.ButterworthHighPassTransferFunction(order, cutoff)));
    }

    private static string CoefficientHash(TransferFunction filter)
    {
        double[] coefficients = [.. filter.Numerator, .. filter.Denominator];
        var bytes = new byte[coefficients.Length * sizeof(double)];
        for (int i = 0; i < coefficients.Length; i++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(i * sizeof(double)), coefficients[i]);
        }

        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
