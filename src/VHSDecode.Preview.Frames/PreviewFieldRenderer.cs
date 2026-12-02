using VHSDecode.Core.Decode;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Preview;

internal sealed record PreviewRenderedField(
    byte[] Luma,
    byte[] ChromaU,
    byte[] ChromaV,
    bool[] LumaDropouts,
    bool[] ChromaDropouts);

internal sealed class PreviewFieldRenderer
{
    private readonly PreviewFieldGeometry _geometry;
    private readonly PreviewFieldChromaRenderer _chroma;
    private readonly byte[] _lumaLut;
    private readonly VideoOutputConverter _videoOutput;
    private VideoOutputConverter? _alternateLumaConverter;
    private byte[]? _alternateLumaLut;

    internal PreviewFieldRenderer(
        DecodeSession session,
        int width,
        int height,
        bool fullRaster = false,
        bool nativeChroma = false)
    {
        _geometry = new PreviewFieldGeometry(session, width, height, fullRaster, nativeChroma);
        _videoOutput = session.VideoOutput;
        _lumaLut = BuildLumaLut(_videoOutput);
        _chroma = new PreviewFieldChromaRenderer(_geometry);
    }

    internal PreviewRenderedField Render(TbcDecodedField field, bool isFirstField)
    {
        ArgumentNullException.ThrowIfNull(field);
        bool separateChroma = field.ChromaSamples is { Length: > 0 } chroma
            && chroma.Length >= field.Samples.Length;
        var luma = new byte[checked(_geometry.Width * _geometry.HalfHeight)];
        RenderLuma(field, separateChroma, luma);

        var chromaU = new byte[checked(_geometry.ChromaWidth * _geometry.ChromaHeight)];
        var chromaV = new byte[chromaU.Length];
        Array.Fill(chromaU, (byte)128);
        Array.Fill(chromaV, (byte)128);
        if (_chroma.HasBurst)
        {
            ReadOnlySpan<ushort> chromaSource = separateChroma
                ? field.ChromaSamples!
                : field.Samples;
            _chroma.RenderPlanes(
                chromaSource,
                separateChroma,
                isFirstField,
                field.FieldPhaseId,
                chromaU,
                chromaV);
        }

        (bool[] lumaDropouts, bool[] chromaDropouts) = PreviewFieldDropoutMasks.Build(_geometry, field.Dropouts);
        return new PreviewRenderedField(
            luma,
            chromaU,
            chromaV,
            lumaDropouts,
            chromaDropouts);
    }

    internal byte[] RenderFieldBgra(TbcDecodedField field, bool isFirstField, PreviewRectangle? region = null)
    {
        PreviewRectangle bounds = region ?? new(0, 0, _geometry.Width, _geometry.HalfHeight);
        var bgra = GC.AllocateUninitializedArray<byte>(checked(bounds.Width * bounds.Height * 4));
        _chroma.RenderBgra(field, isFirstField, bounds, GetLumaLut(field.OutputConverter), bgra);
        return bgra;
    }

    private void RenderLuma(
        TbcDecodedField field,
        bool separateChroma,
        Span<byte> destination)
    {
        ReadOnlySpan<ushort> samples = field.Samples;
        ReadOnlySpan<byte> luma = GetLumaLut(field.OutputConverter);
        if (separateChroma)
        {
            RenderSeparateLuma(samples, destination, luma);
            return;
        }

        for (int y = 0; y < _geometry.HalfHeight; y++)
        {
            int sourceOffset = checked(_geometry.SourceLines[y] * _geometry.SourceLineLength);
            int destinationOffset = checked(y * _geometry.Width);
            for (int x = 0; x < _geometry.Width; x++)
            {
                int sourceColumn = _geometry.SourceColumns[x];
                int index = sourceOffset + sourceColumn;
                if (sourceColumn >= _geometry.SourceLineLength || (uint)index >= (uint)samples.Length)
                {
                    destination[destinationOffset + x] = 16;
                    continue;
                }

                ushort value = samples[index];
                if (sourceColumn >= 2)
                {
                    int previous = index - 2;
                    if ((uint)previous < (uint)samples.Length)
                    {
                        value = (ushort)(((int)value + samples[previous] + 1) / 2);
                    }
                }

                destination[destinationOffset + x] = luma[value];
            }
        }
    }

    private void RenderSeparateLuma(
        ReadOnlySpan<ushort> samples,
        Span<byte> destination,
        ReadOnlySpan<byte> luma)
    {
        for (int y = 0; y < _geometry.HalfHeight; y++)
        {
            int sourceOffset = checked(_geometry.SourceLines[y] * _geometry.SourceLineLength);
            int destinationOffset = checked(y * _geometry.Width);
            for (int x = 0; x < _geometry.Width; x++)
            {
                int sourceColumn = _geometry.SourceColumns[x];
                int index = sourceOffset + sourceColumn;
                destination[destinationOffset + x] = sourceColumn < _geometry.SourceLineLength && (uint)index < (uint)samples.Length
                    ? luma[samples[index]]
                    : (byte)16;
            }
        }
    }

    private byte[] GetLumaLut(VideoOutputConverter? converter)
    {
        // Per-field RF calibration can change Ire0 and HzIre without changing the TBC output mapping.
        if (!_geometry.FullRaster || converter is null || SameLumaMapping(converter, _videoOutput))
            return _lumaLut;
        if (_alternateLumaConverter is null || !SameLumaMapping(converter, _alternateLumaConverter))
        {
            _alternateLumaLut = BuildLumaLut(converter);
            _alternateLumaConverter = converter;
        }
        return _alternateLumaLut!;
    }

    private static bool SameLumaMapping(VideoOutputConverter left, VideoOutputConverter right) =>
        left.OutputZero == right.OutputZero && left.OutputScale == right.OutputScale
        && left.VSyncIre == right.VSyncIre;

    private static byte[] BuildLumaLut(VideoOutputConverter converter)
    {
        var output = new byte[ushort.MaxValue + 1];
        for (int value = 0; value < output.Length; value++)
        {
            double ire = converter.OutputToIre((ushort)value);
            output[value] = (byte)Math.Clamp(
                (int)Math.Round(16.0 + (ire * 2.19), MidpointRounding.AwayFromZero),
                16,
                235);
        }

        return output;
    }
}
