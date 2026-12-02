using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct DecodeLaserDiscFileReadPlan(
    bool OverlapTail,
    bool OverlapExactBufferedCpuTail)
{
    internal static void ConfigureReader(
        DecodeFileExecutionPlan plan, DecodeSession session,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? ownedReader)
    {
        ParsedCommand command = plan.Command;
        // The original requested backend distinguishes CPU Exact from the CUDA complement.
        if (ownedReader is not null && command.Spec == CliSpecs.LaserDisc
            && !command.Get<bool>("preview_server") && session.System == "NTSC")
        {
            if (plan.Backend == DspBackend.IppFast)
            {
                ownedReader.EnableCompactCpuPostFmVideoIfSupported();
            }
            else if (plan.Backend == DspBackend.Exact)
            {
                ownedReader.EnableExactLaserDiscS0ReuseIfSupported();
            }
        }
    }

    internal static DecodeLaserDiscFileReadPlan Prepare(
        DecodeFileExecutionPlan plan, DecodeSession session,
        RfBlockStreamDecoder.OwnedImmediateLaserDiscFieldReader? ownedReader,
        CancellationToken cancellationToken)
    {
        ParsedCommand command = plan.Command;
        bool overlapLaserDiscTail = ownedReader is not null
            && (plan.Backend == DspBackend.Exact
                || (plan.Backend == DspBackend.IppFast && ownedReader.CompactCpuPostFmVideo
                    && session.Filters.LdEfm is { Length: 32_768 }
                    && session.Filters.LdAnalogAudio is not null))
            && command.Spec == CliSpecs.LaserDisc
            && session.System == "NTSC" && session.InputFile != "-" && session.TestLdfOutputPath is null
            && session.DecodeSampleRateHz == 40_000_000.0 && session.BlockLength == 32_768
            && session.StreamDecoder.BlockStride == 31_712 && session.StreamDecoder.WorkerThreads == 4
            && session.ChromaOptions is null
            && session.ExecutionOptions is
            {
                SuppressFileOutputs: false, Debug: false, WriteDebugData: false,
                VerboseVits: false, UseProfiler: false
            }
            && session.LaserDiscAudioOptions is
            {
                DecodeDigitalAudio: true, DecodeAnalogAudio: true,
                WritePreEfm: false, WriteRfTbc: false, Ac3: false
            };
        if (overlapLaserDiscTail && plan.Backend == DspBackend.IppFast
            && session.RunBounds.RequestedFieldCount > 100
            && session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod })
        {
            ownedReader!.EnableCompactRfHighPass();
            if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                && session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
                && session.StreamDecoder.PrefetchBlocks == 0
                && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command))
            {
                StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)
                    ?.EnableMappedReadAhead(cancellationToken);
            }
        }

        if (overlapLaserDiscTail && plan.Backend == DspBackend.Exact
            && ownedReader is { ReuseExactLaserDiscS0: true }
            && session.Pipeline.CanProjectOwnedExactLdRawDemod
            && session.RunBounds.RequestedFieldCount > 100
            && session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod })
        {
            ownedReader.EnableExactRawDemodMask();
        }

        bool overlapExactBufferedCpuTail = false;
        if (overlapLaserDiscTail
            && plan.Backend == DspBackend.Exact && ownedReader is { ReuseExactLaserDiscS0: true }
            && OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            && session.RunBounds.RequestedFieldCount > 100
            && session.ExecutionOptions.UpstreamBehaviorProfile == UpstreamBehaviorProfile.V040
            && session.StreamDecoder.PrefetchBlocks == 0
            && session.DropoutOptions is { Enabled: true, Mode: TbcDropoutDetectionMode.LaserDiscDemod }
            && DecodeRunner.HasStandardLaserDiscReadAheadOptions(command)
            && StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader) is { } exactMappedFallback)
        {
            exactMappedFallback.EnableMappedReadAhead(cancellationToken);
            overlapExactBufferedCpuTail = true;
            if (ownedReader.ProjectExactRawDemod)
            {
                session.Pipeline.EnableOwnedExactPostDemodPairedInverse();
                if (session.ExecutionOptions.RequestedThreads == 6)
                {
                    ownedReader.EnableExactMappedRfSix(exactMappedFallback);
                }
            }
        }

        return new(overlapLaserDiscTail, overlapExactBufferedCpuTail);
    }
}
