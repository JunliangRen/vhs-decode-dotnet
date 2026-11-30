using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

public sealed record LaserDiscAnalogAudioOutputOptions(
    double LinePeriodUs,
    int LineCount,
    double OutputFrequency,
    double LeftCarrierHz,
    double RightCarrierHz,
    double FramesPerSecond = 0.0)
{
    internal static LaserDiscAnalogAudioOutputOptions? Create(
        string commandName,
        FormatParameterSet parameters,
        DecodeFilterSet filters,
        TbcFrameSpec frameSpec,
        LaserDiscAudioOptions? audio)
    {
        if (commandName != "ld" || audio is null || !audio.DecodeAnalogAudio
            || audio.AnalogAudioFrequency == 0.0 || filters.LdAnalogAudio is null)
        {
            return null;
        }

        var system = parameters.SysParams;
        return new LaserDiscAnalogAudioOutputOptions(
            system.GetProperty("line_period").GetDouble(),
            frameSpec.OutputLineCount,
            audio.AnalogAudioFrequency,
            system.GetProperty("audio_lfreq").GetDouble(),
            system.GetProperty("audio_rfreq").GetDouble(),
            system.GetProperty("FPS").GetDouble());
    }
}

public sealed record LaserDiscRfTbcOptions(
    bool WriteRfTbc,
    double VideoWhiteOffsetSamples)
{
    internal static LaserDiscRfTbcOptions? Create(
        string commandName, DecodeFilterSet filters, LaserDiscAudioOptions? audio)
    {
        if (commandName != "ld" || audio is null || (!audio.WriteRfTbc && !audio.Ac3))
        {
            return null;
        }

        return new LaserDiscRfTbcOptions(WriteRfTbc: true, VideoWhiteOffsetSamples: filters.LdVideoWhiteOffset);
    }
}
