using VHSDecode.Core.Dsp;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcFieldPipelineOptions(
    TbcDropoutDetectionOptions Dropout,
    int FieldOrderConfidence,
    HSyncRefineOptions HSyncRefine,
    SyncDetectionOptions SyncDetection,
    ChromaDecodeOptions? Chroma,
    LaserDiscAudioOptions? LaserDiscAudio);

internal readonly record struct TbcFieldPipelineTiming(double FramesPerSecond, double? ActiveVideoStartUs);
