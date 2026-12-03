namespace VHSDecode.Core.Rf;

internal static class Pcm16RfReadDefaults
{
    internal const int RewindBytes = 2 * 1024 * 1024;
    internal const int SeekThresholdBytes = 40 * 1024 * 1024;
}
