using System.Numerics;

namespace VHSDecode.Core.Dsp;

// Full complex spectrum in normal FFT bin order. The inverse applies 1/N.
// The output prefix may alias the entire input but may not partially overlap it.
// Each worker owns its plan and the output tail belongs to the caller.
internal interface IComplexFft64Plan : IDisposable
{
    int Length { get; }

    void Forward(ReadOnlySpan<Complex> input, Span<Complex> output);
    void Inverse(ReadOnlySpan<Complex> input, Span<Complex> output);
}
