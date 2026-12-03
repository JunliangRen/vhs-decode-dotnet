using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

// These optional optimizations are narrower than the supported CUDA LD file route.
internal readonly record struct LaserDiscCudaFilePlan(bool StandardOutput, bool OverlapHighPass)
{
    internal static LaserDiscCudaFilePlan Create(
        DecodeSession session, bool requiresVideo, bool hasNativeEfm)
    {
        bool standardCudaLdOutput = (requiresVideo || hasNativeEfm)
            && session.RunBounds.RequestedFieldCount > 100
            && session.InputFile != "-" && session.TestLdfOutputPath is null
            && session.StreamDecoder.WorkerThreads == 4 && session.ChromaOptions is null
            && session.ExecutionOptions is
            {
                SuppressFileOutputs: false, Debug: false, WriteDebugData: false,
                VerboseVits: false, UseProfiler: false
            }
            && session.LaserDiscAudioOptions is
            {
                DecodeAnalogAudio: true, WritePreEfm: false, WriteRfTbc: false, Ac3: false
            };
        bool overlapCudaRfHighPass = requiresVideo && standardCudaLdOutput
            && session.LaserDiscAudioOptions is { DecodeDigitalAudio: false };
        return new(standardCudaLdOutput, overlapCudaRfHighPass);
    }

    internal bool AllowsFirstReadPreparation(DecodeSession session, ParsedCommand command, bool useDefaultEngine)
        => StandardOutput && useDefaultEngine
            && OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && !command.Get<bool>("lowband")
            && session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
            && session.TbcFieldDecoder.CanOverlapOwnedLaserDiscRenderDropout;
}
