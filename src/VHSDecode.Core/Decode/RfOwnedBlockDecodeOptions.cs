using VHSDecode.Core.Dsp;

namespace VHSDecode.Core.Decode;

// Per-block instructions for the private immediate LD reader. A default value
// leaves the regular stream path unchanged. The ordinal is used only with jobs.
internal readonly record struct RfOwnedBlockDecodeOptions(
    double[]? EnvelopeShape = null,
    RfDemodulator.DeferredLaserDiscHighPass[]? DeferredHighPass = null,
    int DeferredHighPassOrdinal = -1,
    bool DeferEfm = false,
    bool DeferPostFmVideo = false,
    bool CompactPostFmVideo = false,
    bool ReuseExactLaserDiscS0 = false,
    bool CompactRfHighPass = false,
    bool ProjectRawDemod = false);
