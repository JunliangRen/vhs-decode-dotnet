using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NetMQ;
using NetMQ.Sockets;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Rf;
using VHSDecode.Core.Tbc;

using Xunit;

namespace VHSDecode.Tests;

public sealed partial class CompatibilityTests
{
[Fact(DisplayName = "VHS chroma heterodyne table is bit exact across worker counts")]
public void VhsChromaHeterodyneTableIsBitExactAcrossWorkerCounts()
{
    const int sampleCount = 65_537;
    double[][] serial = VhsChromaDecoder.BuildHeterodyneTable(
        sampleCount,
        fscMHz: 315.0 / 88.0,
        colorUnderCarrierMHz: 0.62937,
        outputSampleRateMHz: 28.63636,
        phaseDriftRadians: 0.123456789,
        workerThreads: 1);
    double[][] parallel = VhsChromaDecoder.BuildHeterodyneTable(
        sampleCount,
        fscMHz: 315.0 / 88.0,
        colorUnderCarrierMHz: 0.62937,
        outputSampleRateMHz: 28.63636,
        phaseDriftRadians: 0.123456789,
        workerThreads: 8);

    for (int phase = 0; phase < serial.Length; phase++)
    {
        AssertEqual(DoubleBitsSha256(serial[phase]), DoubleBitsSha256(parallel[phase]));
    }
}

[Fact(DisplayName = "VHS chroma decoder detects burst phase sequence")]
public void VhsChromaDecoderDetectsBurstPhaseSequence()
{
    ChromaBurstDemodulationResult burst = VhsChromaDecoder.DemodBurst(
        [1.0, 2.0],
        lineScale: 0.5,
        lineStart: 0,
        burstStart: 2,
        burstSin: [0.0, 0.0, 0.0, 1.0],
        burstCos: [0.0, 0.0, 1.0, 0.0]);
    AssertClose(Math.Atan2(2.0, 1.0) * 180.0 / Math.PI, burst.PhaseDegrees, 1e-12);
    AssertClose(90.0, burst.PhaseOffsetDegrees, 1e-12);
    AssertClose(Math.Sqrt(5.0), burst.Magnitude, 1e-12);
    AssertClose(1.0, burst.I, 1e-12);
    AssertClose(2.0, burst.Q, 1e-12);

    double[] numbaBurst = Enumerable.Range(0, 70)
        .Select(i => (((i * 37) % 101 - 50) / 8.0) + Math.ScaleB(i + 1.0, -35))
        .ToArray();
    double[] numbaSin = Enumerable.Range(0, 96)
        .Select(i => (double)(float)(((i * 17) % 53 - 26) / 16.0))
        .ToArray();
    double[] numbaCos = Enumerable.Range(0, 96)
        .Select(i => (double)(float)(((i * 29) % 67 - 33) / 16.0))
        .ToArray();
    ChromaBurstDemodulationResult numbaBurstResult = VhsChromaDecoder.DemodBurst(
        numbaBurst,
        lineScale: 0.9989764459848242,
        lineStart: 0,
        burstStart: 7,
        numbaSin,
        numbaCos);
    AssertEqual(0xC038BA000003D400UL, BitConverter.DoubleToUInt64Bits(numbaBurstResult.I));
    AssertEqual(0x400CDFFFFF95D000UL, BitConverter.DoubleToUInt64Bits(numbaBurstResult.Q));
    AssertEqual(0x4038FD155992DCC5UL, BitConverter.DoubleToUInt64Bits(numbaBurstResult.Magnitude));
    AssertEqual(0x4065763E428A68F1UL, BitConverter.DoubleToUInt64Bits(numbaBurstResult.PhaseDegrees));
    AssertEqual(0x3FE4A28575E4BBDAUL, BitConverter.DoubleToUInt64Bits(numbaBurstResult.PhaseOffsetDegrees));

    ChromaBurstDemodulationResult float32BurstResult = VhsChromaDecoder.DemodBurst(
        numbaBurst,
        lineScale: 0.9989764459848242,
        lineStart: 0,
        burstStart: 7,
        numbaSin,
        numbaCos,
        useFloat32Samples: true);
    AssertEqual(0xC038B9FFFFFFC000UL, BitConverter.DoubleToUInt64Bits(float32BurstResult.I));
    AssertEqual(0x400CDFFFFFE90000UL, BitConverter.DoubleToUInt64Bits(float32BurstResult.Q));
    AssertEqual(0x4038FD1559905438UL, BitConverter.DoubleToUInt64Bits(float32BurstResult.Magnitude));
    AssertEqual(0x4065763E42874AC4UL, BitConverter.DoubleToUInt64Bits(float32BurstResult.PhaseDegrees));
    AssertEqual(0x3FE4A28575E4BBDAUL, BitConverter.DoubleToUInt64Bits(float32BurstResult.PhaseOffsetDegrees));

    double[] chroma = Enumerable.Range(0, 12).Select(value => (double)value).ToArray();
    double[] carrierSin = new double[12];
    double[] carrierCos = new double[12];
    carrierCos[8] = 1.0;
    carrierSin[9] = 1.0;
    ChromaBurstDemodulationResult probed = VhsChromaDecoder.ProbeUpconvertedBurst(
        chroma,
        [Enumerable.Repeat(1.0, chroma.Length).ToArray()],
        phaseRotation: 0,
        burstStart: 2,
        burstEnd: 4,
        burstSin: carrierSin,
        burstCos: carrierCos,
        lineScale: 0.75,
        lineNumber: 1,
        lineOffset: 0,
        lineLength: 6,
        burstFilter: padded => padded.Select(value => value * 2.0).ToArray());
    AssertClose(Math.Atan2(18.0, 16.0) * 180.0 / Math.PI, probed.PhaseDegrees, 1e-12);
    AssertClose(45.0, probed.PhaseOffsetDegrees, 1e-12);
    AssertClose(Math.Sqrt((16.0 * 16.0) + (18.0 * 18.0)), probed.Magnitude, 1e-12);
    AssertClose(16.0, probed.I, 1e-12);
    AssertClose(18.0, probed.Q, 1e-12);

    double[] lineLocations = Enumerable.Range(0, 41).Select(line => line * 100.0).ToArray();
    double line17Scale = 0.0;
    ChromaPhaseSequenceResult sequence = VhsChromaDecoder.GetPhaseRotationSequence(
        chromaRotation: null,
        chromaRotationIndex: 0,
        lineLocations,
        lineOffset: 0,
        linesOut: 40,
        inputLineLength: 100,
        burstProbe: (lineNumber, phaseRotation, lineScale) =>
        {
            if (lineNumber == 17)
            {
                line17Scale = lineScale;
            }

            return new ChromaBurstDemodulationResult(0.0, 0.0, 30_000.0, 30_000.0, 0.0);
        },
        detectChromaTrackPhase: false,
        rotationCheckStartLine: 24,
        enableColorKiller: true,
        prevBurstDetectedLine: -1,
        colorSystem: "NTSC");
    AssertEqual(0, sequence.NextChromaRotationIndex);
    AssertEqual(40, sequence.PhaseSequence.Length);
    AssertEqual(17, sequence.BurstDetectedLine);
    AssertClose(30_000.0, sequence.BurstMagnitudeAverage, 1e-12);
    AssertClose(0.0, sequence.BurstPhaseAverageDegrees, 1e-12);
    AssertClose(0.0, sequence.EvenBurstPhaseAverageDegrees, 1e-12);
    AssertClose(0.0, sequence.OddBurstPhaseAverageDegrees, 1e-12);
    AssertClose(1.0, line17Scale, 1e-12);

    ChromaPhaseSequenceResult lowBurst = VhsChromaDecoder.GetPhaseRotationSequence(
        chromaRotation: null,
        chromaRotationIndex: 0,
        lineLocations,
        lineOffset: 0,
        linesOut: 40,
        inputLineLength: 100,
        burstProbe: (_, _, _) => new ChromaBurstDemodulationResult(0.0, 0.0, 1_000.0, 1_000.0, 0.0),
        detectChromaTrackPhase: false,
        rotationCheckStartLine: 24,
        enableColorKiller: true,
        prevBurstDetectedLine: 0,
        colorSystem: "NTSC");
    AssertEqual(-1, lowBurst.BurstDetectedLine);
    AssertClose(1_000.0, lowBurst.BurstMagnitudeAverage, 1e-12);

    ChromaPhaseSequenceResult rotated = VhsChromaDecoder.GetPhaseRotationSequence(
        chromaRotation: [1, 3],
        chromaRotationIndex: 0,
        lineLocations,
        lineOffset: 0,
        linesOut: 40,
        inputLineLength: 100,
        burstProbe: (_, phaseRotation, _) =>
        {
            double phaseRadians = phaseRotation * Math.PI / 2.0;
            return new ChromaBurstDemodulationResult(
                phaseRotation * 90.0,
                0.0,
                30_000.0,
                Math.Cos(phaseRadians) * 30_000.0,
                Math.Sin(phaseRadians) * 30_000.0);
        },
        detectChromaTrackPhase: false,
        rotationCheckStartLine: 24,
        enableColorKiller: false,
        prevBurstDetectedLine: 0,
        colorSystem: "NTSC");
    AssertEqual(1, rotated.NextChromaRotationIndex);
    AssertEqual(1, rotated.PhaseSequence[0].PhaseRotation);
    AssertEqual(2, rotated.PhaseSequence[1].PhaseRotation);
    AssertEqual(3, rotated.PhaseSequence[2].PhaseRotation);
    AssertEqual(0, rotated.PhaseSequence[3].PhaseRotation);

    ChromaPhaseSequenceResult literalTwoTrackRotation = VhsChromaDecoder.GetPhaseRotationSequence(
        chromaRotation: [1, 3, 2],
        chromaRotationIndex: 1,
        lineLocations,
        lineOffset: 0,
        linesOut: 40,
        inputLineLength: 100,
        burstProbe: (_, phaseRotation, _) =>
        {
            double phaseRadians = phaseRotation * Math.PI / 2.0;
            return new ChromaBurstDemodulationResult(
                phaseRotation * 90.0,
                0.0,
                30_000.0,
                Math.Cos(phaseRadians) * 30_000.0,
                Math.Sin(phaseRadians) * 30_000.0);
        },
        detectChromaTrackPhase: false,
        rotationCheckStartLine: 24,
        enableColorKiller: false,
        prevBurstDetectedLine: 0,
        colorSystem: "NTSC");
    AssertEqual(0, literalTwoTrackRotation.NextChromaRotationIndex);

    var burstRefinePhase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        PhaseSequence: Enumerable.Range(3, 11)
            .Select(line => line switch
            {
                12 => new ChromaPhaseLine(LineNumber: line, PhaseRotation: 0, BurstPhaseDegrees: 350.0, BurstPhaseOffsetDegrees: 0.0),
                13 => new ChromaPhaseLine(LineNumber: line, PhaseRotation: 0, BurstPhaseDegrees: 30.0, BurstPhaseOffsetDegrees: 5.0),
                _ => new ChromaPhaseLine(LineNumber: line, PhaseRotation: 0, BurstPhaseDegrees: 0.0)
            })
            .ToArray(),
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 30_000.0,
        BurstPhaseAverageDegrees: 10.0,
        EvenBurstPhaseAverageDegrees: 40.0,
        OddBurstPhaseAverageDegrees: 20.0);
    double[] burstLineLocations = Enumerable.Range(0, 15).Select(line => line * 100.0).ToArray();
    double[] ntscBurstRefined = VhsChromaDecoder.RefineLineLocationsFromBurst(
        burstLineLocations,
        outputLineLength: 20,
        fscRatio: 4.0,
        burstRefinePhase,
        colorSystem: "NTSC");
    AssertClose(900.0, ntscBurstRefined[9], 1e-12);
    AssertClose(1200.0 + ((20.0 / 360.0) * 4.0 * 5.0), ntscBurstRefined[12], 1e-12);
    AssertClose(1300.0 + ((-15.0 / 360.0) * 4.0 * 5.0), ntscBurstRefined[13], 1e-12);

    double[] palBurstRefined = VhsChromaDecoder.RefineLineLocationsFromBurst(
        burstLineLocations,
        outputLineLength: 20,
        fscRatio: 4.0,
        burstRefinePhase,
        colorSystem: "PAL");
    AssertClose(900.0, palBurstRefined[9], 1e-12);
    AssertClose(1200.0 + ((50.0 / 360.0) * 4.0 * 5.0), palBurstRefined[12], 1e-12);
    AssertClose(1300.0 + ((-5.0 / 360.0) * 4.0 * 5.0), palBurstRefined[13], 1e-12);

    var killedBurstPhase = burstRefinePhase with { BurstDetectedLine = -1 };
    AssertSequence(burstLineLocations, VhsChromaDecoder.RefineLineLocationsFromBurst(
        burstLineLocations,
        outputLineLength: 20,
        fscRatio: 4.0,
        killedBurstPhase,
        colorSystem: "PAL"));
}

[Fact(DisplayName = "VHS chroma burst magnitude matches v0.4.0 Numba hypot")]
public void VhsChromaBurstMagnitudeMatchesReleaseHypot()
{
    ChromaBurstDemodulationResult burst = VhsChromaDecoder.DemodBurst(
        [-1937.88232421875, -110.7741928100586, 42.956520080566406, -197.7586212158203],
        lineScale: 1.0,
        lineStart: 0,
        burstStart: 0,
        burstSin: [0.0, 0.0, 1.0, 1.0],
        burstCos: [1.0, 1.0, 0.0, 0.0]);

    AssertEqual(0x40A00CFE60355380UL, BitConverter.DoubleToUInt64Bits(burst.Magnitude));
}

[Fact(DisplayName = "PAL VHS chroma burst probe matches v0.4.0 float64 bits")]
public void PalVhsChromaBurstProbeMatchesReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: false,
        DisableComb: false,
        ChromaDeemphasisFilter: false,
        ChromaAudioNotch: false,
        ChromaOffsetSamples: 0,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "PAL",
        parameters,
        frameSpec,
        decodeOptions)
        ?? throw new InvalidOperationException("Chroma options were not built for PAL VHS.");

    AssertEqual(94, options.BurstStart);
    AssertEqual(150, options.BurstEnd);
    WindowsFrozenBitOracle.Equal(
        "E2A9F54E967697937EBE3D44357B8805D0740FBC6C7651C8B596CC4A69992E86",
        DoubleBitsSha256(options.FinalSosFilter!.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));

    int sampleCount = 3 * frameSpec.OutputLineLength;
    double[] chroma = Enumerable.Range(0, sampleCount)
        .Select(index => (((index * 37) % 101 - 50) / 8.0) + Math.ScaleB(index + 1.0, -35))
        .ToArray();
    double[][] heterodyne = VhsChromaDecoder.BuildHeterodyneTable(
        sampleCount,
        options.FscMHz,
        options.ColorUnderCarrierHz / 1_000_000.0,
        options.FscMHz * 4.0);
    (double[] burstSin, double[] burstCos) = VhsChromaDecoder.BuildCarrierTables(
        sampleCount,
        options.FscMHz,
        options.FscMHz * 4.0);
    double[]? capturedMixed = null;
    double[]? capturedFiltered = null;
    ChromaBurstDemodulationResult result = VhsChromaDecoder.ProbeUpconvertedBurst(
        chroma,
        heterodyne,
        phaseRotation: 3,
        options.BurstStart,
        options.BurstEnd,
        burstSin,
        burstCos,
        lineScale: 0.9989764459848242,
        lineNumber: 2,
        lineOffset: 1,
        frameSpec.OutputLineLength,
        burstFilter: padded =>
        {
            capturedMixed = padded.ToArray();
            capturedFiltered = SosFilter.ApplyForwardBackward(options.FinalSosFilter!, padded);
            return capturedFiltered;
        });

    WindowsFrozenBitOracle.Equal(
        "330869D467CD9D3DBB93F7CF5898D8565F75FFE0C646AA91FF19F272E7147C02",
        DoubleBitsSha256(capturedMixed!));
    WindowsFrozenBitOracle.Equal(
        "25B6D459D47519976AB97BBBED41FFA88AA1E9F4038ACDF246959264BB827929",
        DoubleBitsSha256(capturedFiltered!));
    WindowsFrozenBitOracle.Equal(0x4064C329592D3C5FUL, BitConverter.DoubleToUInt64Bits(result.PhaseDegrees));
    WindowsFrozenBitOracle.Equal(0x4021518B70A91DA9UL, BitConverter.DoubleToUInt64Bits(result.PhaseOffsetDegrees));
    WindowsFrozenBitOracle.Equal(0x402B4FBACBBD83FCUL, BitConverter.DoubleToUInt64Bits(result.Magnitude));
    WindowsFrozenBitOracle.Equal(0xC02A82F3B467500FUL, BitConverter.DoubleToUInt64Bits(result.I));
    WindowsFrozenBitOracle.Equal(0x400A3F02088DC1E6UL, BitConverter.DoubleToUInt64Bits(result.Q));
}

[Fact(DisplayName = "PAL VHS chroma phase sequence matches v0.4.0 float64 bits")]
public void PalVhsChromaPhaseSequenceMatchesReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: false,
        DisableComb: false,
        ChromaDeemphasisFilter: false,
        ChromaAudioNotch: false,
        ChromaOffsetSamples: 0,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "PAL",
        parameters,
        frameSpec,
        decodeOptions)
        ?? throw new InvalidOperationException("Chroma options were not built for PAL VHS.");

    double[] chroma = Enumerable.Range(0, frameSpec.FieldSampleCount)
        .Select(index => (((index * 37) % 101 - 50) / 8.0) + Math.ScaleB(index + 1.0, -35))
        .ToArray();
    const int LineOffset = 3;
    const int InputLineLength = 2_560;
    double[] lineLocations = Enumerable.Range(0, LineOffset + frameSpec.OutputLineCount + 2)
        .Select(line => line * (double)InputLineLength)
        .ToArray();
    ChromaPhaseSequenceResult result = VhsChromaDecoder.AnalyzeFieldPhase(
        chroma,
        options,
        lineLocations,
        InputLineLength,
        lineOffset: LineOffset);

    AssertEqual(1, result.NextChromaRotationIndex);
    AssertEqual(313, result.PhaseSequence.Length);
    AssertEqual(0, result.BurstDetectedLine);
    ChromaPhaseLine first = result.PhaseSequence[0];
    AssertEqual(3, first.LineNumber);
    AssertEqual(0, first.PhaseRotation);
    WindowsFrozenBitOracle.Equal(0x4073B300258A63F3UL, BitConverter.DoubleToUInt64Bits(first.BurstPhaseDegrees));
    WindowsFrozenBitOracle.Equal(0UL, BitConverter.DoubleToUInt64Bits(first.BurstPhaseOffsetDegrees));
    WindowsFrozenBitOracle.Equal(0x403C5B2A5B4885C9UL, BitConverter.DoubleToUInt64Bits(first.BurstMagnitude));
    WindowsFrozenBitOracle.Equal(0x40341DC74D25B16AUL, BitConverter.DoubleToUInt64Bits(first.I));
    WindowsFrozenBitOracle.Equal(0xC033FC2D3DEDF498UL, BitConverter.DoubleToUInt64Bits(first.Q));
    ChromaPhaseLine last = result.PhaseSequence[^1];
    AssertEqual(315, last.LineNumber);
    AssertEqual(0, last.PhaseRotation);
    WindowsFrozenBitOracle.Equal(0x405E9C37E95E4BDAUL, BitConverter.DoubleToUInt64Bits(last.BurstPhaseDegrees));
    WindowsFrozenBitOracle.Equal(0UL, BitConverter.DoubleToUInt64Bits(last.BurstPhaseOffsetDegrees));
    WindowsFrozenBitOracle.Equal(0xC02FDC176ECE9795UL, BitConverter.DoubleToUInt64Bits(last.I));
    WindowsFrozenBitOracle.Equal(0x40390FD7498989E1UL, BitConverter.DoubleToUInt64Bits(last.Q));
    WindowsFrozenBitOracle.Equal(0x403DB233AAC37DF0UL, BitConverter.DoubleToUInt64Bits(last.BurstMagnitude));
    double[] flattened = result.PhaseSequence
        .SelectMany(line => new[]
        {
            (double)line.LineNumber,
            line.PhaseRotation,
            line.BurstPhaseDegrees,
            line.BurstPhaseOffsetDegrees,
            line.BurstMagnitude,
            line.I,
            line.Q
        })
        .ToArray();
    WindowsFrozenBitOracle.Equal(
        "8BFBCFFD123B67693FA6EC24B9EFD91A5D90A9BF38BA1BA8926B41F24B9754FB",
        DoubleBitsSha256(flattened));
    WindowsFrozenBitOracle.Equal(0x4037E9036918DF9AUL, BitConverter.DoubleToUInt64Bits(result.BurstMagnitudeAverage));
    WindowsFrozenBitOracle.Equal(0x40749879C9CA5F7FUL, BitConverter.DoubleToUInt64Bits(result.BurstPhaseAverageDegrees));
    WindowsFrozenBitOracle.Equal(0x4074978FCAA356D3UL, BitConverter.DoubleToUInt64Bits(result.EvenBurstPhaseAverageDegrees));
    WindowsFrozenBitOracle.Equal(0x4074997460E7FB3BUL, BitConverter.DoubleToUInt64Bits(result.OddBurstPhaseAverageDegrees));
}

[Fact(DisplayName = "PAL VHS chroma track-phase sequence matches v0.4.0 float64 bits")]
public void PalVhsChromaTrackPhaseSequenceMatchesReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VHS", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: false,
        DisableComb: false,
        ChromaDeemphasisFilter: false,
        ChromaAudioNotch: false,
        ChromaOffsetSamples: 0,
        DetectChromaTrackPhase: true,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "PAL",
        parameters,
        frameSpec,
        decodeOptions)
        ?? throw new InvalidOperationException("Chroma options were not built for PAL VHS.");

    double[] chroma = Enumerable.Range(0, frameSpec.FieldSampleCount)
        .Select(index => (((index * 37) % 101 - 50) / 8.0) + Math.ScaleB(index + 1.0, -35))
        .ToArray();
    const int LineOffset = 3;
    const int InputLineLength = 2_560;
    double[] lineLocations = Enumerable.Range(0, LineOffset + frameSpec.OutputLineCount + 2)
        .Select(line => line * (double)InputLineLength)
        .ToArray();
    ChromaPhaseSequenceResult result = VhsChromaDecoder.AnalyzeFieldPhase(
        chroma,
        options,
        lineLocations,
        InputLineLength,
        lineOffset: LineOffset);

    AssertEqual(1, result.NextChromaRotationIndex);
    AssertEqual(313, result.PhaseSequence.Length);
    AssertEqual(0, result.BurstDetectedLine);
    AssertIntSequence(
        [0, 3, 2, 1, 0, 3, 2, 1, 0, 3, 2, 1, 0, 3, 2, 1],
        result.PhaseSequence[^16..].Select(line => line.PhaseRotation).ToArray());
    ChromaPhaseLine last = result.PhaseSequence[^1];
    AssertEqual(315, last.LineNumber);
    AssertEqual(1, last.PhaseRotation);
    WindowsFrozenBitOracle.Equal(0x406601C518E0EA83UL, BitConverter.DoubleToUInt64Bits(last.BurstPhaseDegrees));
    WindowsFrozenBitOracle.Equal(0UL, BitConverter.DoubleToUInt64Bits(last.BurstPhaseOffsetDegrees));
    WindowsFrozenBitOracle.Equal(0x403352BDFF350DC5UL, BitConverter.DoubleToUInt64Bits(last.BurstMagnitude));
    double[] flattened = result.PhaseSequence
        .SelectMany(line => new[]
        {
            (double)line.LineNumber,
            line.PhaseRotation,
            line.BurstPhaseDegrees,
            line.BurstPhaseOffsetDegrees,
            line.BurstMagnitude,
            line.I,
            line.Q
        })
        .ToArray();
    WindowsFrozenBitOracle.Equal(
        "1D46B6D78C7F04A749AF47146EFB5A8075917825520B80047D6DF6904D02BAD4",
        DoubleBitsSha256(flattened));
    WindowsFrozenBitOracle.Equal(0x4037E9036918DF9AUL, BitConverter.DoubleToUInt64Bits(result.BurstMagnitudeAverage));
    WindowsFrozenBitOracle.Equal(0x40749879C9CA5F7FUL, BitConverter.DoubleToUInt64Bits(result.BurstPhaseAverageDegrees));
    WindowsFrozenBitOracle.Equal(0x4074978FCAA356D3UL, BitConverter.DoubleToUInt64Bits(result.EvenBurstPhaseAverageDegrees));
    WindowsFrozenBitOracle.Equal(0x4074997460E7FB3BUL, BitConverter.DoubleToUInt64Bits(result.OddBurstPhaseAverageDegrees));
}

[Fact(DisplayName = "VHS chroma carrier matches NumPy float32 trigonometry")]
public void VhsChromaCarrierMatchesNumpyFloat32Trigonometry()
{
    const int sampleCount = 22_032;
    double fscMHz = 315.0 / 88.0;
    (double[] sine, double[] cosine) = VhsChromaDecoder.BuildCarrierTables(
        sampleCount,
        fscMHz,
        outputSampleRateMHz: fscMHz * 4.0);

    (int Index, uint SinBits, uint CosBits)[] expected =
    [
        (21_866, 0x3AA170E3, 0xBF7FFFF3),
        (21_868, 0x3ADFBA02, 0x3F7FFFE8),
        (21_895, 0xBF7FFFFF, 0x39BDF68A),
        (21_897, 0x3F7FFFFD, 0x3A1EAEDC),
        (21_938, 0x3A6ECE96, 0xBF7FFFF9),
        (21_978, 0x3A401941, 0xBF7FFFFB),
        (22_031, 0xBF7FFFF8, 0x3A7DCA34)
    ];
    foreach ((int index, uint sinBits, uint cosBits) in expected)
    {
        AssertEqual(sinBits, BitConverter.SingleToUInt32Bits((float)sine[index]));
        AssertEqual(cosBits, BitConverter.SingleToUInt32Bits((float)cosine[index]));
    }
}

[Fact(DisplayName = "VHS chroma carrier table is bit exact across worker counts")]
public void VhsChromaCarrierTableIsBitExactAcrossWorkerCounts()
{
    const int sampleCount = 65_537;
    (double[] serialSin, double[] serialCos) = VhsChromaDecoder.BuildCarrierTables(
        sampleCount,
        carrierMHz: 315.0 / 88.0,
        outputSampleRateMHz: 28.63636,
        workerThreads: 1);
    (double[] parallelSin, double[] parallelCos) = VhsChromaDecoder.BuildCarrierTables(
        sampleCount,
        carrierMHz: 315.0 / 88.0,
        outputSampleRateMHz: 28.63636,
        workerThreads: 8);

    AssertEqual(DoubleBitsSha256(serialSin), DoubleBitsSha256(parallelSin));
    AssertEqual(DoubleBitsSha256(serialCos), DoubleBitsSha256(parallelCos));
}

[Fact(DisplayName = "VHS chroma phase workspace preserves decode results and carrier fallback")]
public void VhsChromaPhaseWorkspacePreservesDecodeResultsAndCarrierFallback()
{
    var options = new VhsChromaFieldOptions(
        ColorSystem: "PAL",
        OutputLineLength: 20,
        OutputLineCount: 40,
        OutputSampleRateHz: 4_000_000.0,
        FscMHz: 1.0,
        ColorUnderCarrierHz: 0.0,
        BurstStart: 5,
        BurstEnd: 10,
        BurstAbsRef: 10.0,
        ChromaRotation: null,
        DisableComb: true,
        DisablePhaseCorrection: true,
        EnableColorKiller: false,
        DetectChromaTrackPhase: false);
    double[] chroma = BuildOutputChromaCarrier(
        options.OutputLineLength,
        options.OutputLineCount,
        options.FscMHz,
        options.OutputSampleRateHz);
    double[] originalChroma = chroma.ToArray();
    double[] lineLocations = Enumerable.Range(0, options.OutputLineCount + 1)
        .Select(line => line * 100.0)
        .ToArray();
    var carrierTableCache = new VhsChromaCarrierTableCache();
    VhsChromaPhaseAnalysis analysis = VhsChromaDecoder.AnalyzeFieldPhaseWithWorkspace(
        chroma,
        options,
        lineLocations,
        inputLineLength: 100,
        carrierTableCache: carrierTableCache);
    VhsChromaPhaseAnalysis cachedAnalysis = VhsChromaDecoder.AnalyzeFieldPhaseWithWorkspace(
        chroma,
        options,
        lineLocations,
        inputLineLength: 100,
        carrierTableCache: carrierTableCache);

    Assert.Same(analysis.Heterodyne, cachedAnalysis.Heterodyne);
    for (int phase = 0; phase < analysis.Heterodyne.Length; phase++)
    {
        Assert.Same(analysis.Heterodyne[phase], cachedAnalysis.Heterodyne[phase]);
    }

    (double[] carrierSin, double[] carrierCos) = carrierTableCache.GetCarrierTables(
        chroma.Length,
        options.FscMHz,
        options.FscMHz * 4.0,
        options.WorkerThreads);
    (double[] cachedCarrierSin, double[] cachedCarrierCos) = carrierTableCache.GetCarrierTables(
        chroma.Length,
        options.FscMHz,
        options.FscMHz * 4.0,
        options.WorkerThreads);
    Assert.Same(carrierSin, cachedCarrierSin);
    Assert.Same(carrierCos, cachedCarrierCos);

    double[][] changedHeterodyne = carrierTableCache.GetHeterodyne(
        chroma.Length,
        options.FscMHz,
        options.ColorUnderCarrierHz / 1_000_000.0,
        options.FscMHz * 4.0,
        phaseDriftRadians: 0.25,
        options.WorkerThreads);
    double[][] cachedChangedHeterodyne = carrierTableCache.GetHeterodyne(
        chroma.Length,
        options.FscMHz,
        options.ColorUnderCarrierHz / 1_000_000.0,
        options.FscMHz * 4.0,
        phaseDriftRadians: 0.25,
        options.WorkerThreads);
    Assert.NotSame(analysis.Heterodyne, changedHeterodyne);
    Assert.Same(changedHeterodyne, cachedChangedHeterodyne);

    VhsChromaFieldResult prepared = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        analysis);
    VhsChromaFieldResult independent = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        analysis.Phase);
    AssertTrue(prepared.Samples.SequenceEqual(independent.Samples));
    VhsChromaFieldResult cached = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        cachedAnalysis);
    AssertTrue(prepared.Samples.SequenceEqual(cached.Samples));

    const double changedCarrierHz = 1_000_000.0;
    VhsChromaFieldResult preparedFallback = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        analysis,
        previousChromaAfcCarrierHz: changedCarrierHz);
    VhsChromaFieldResult independentFallback = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        analysis.Phase,
        previousChromaAfcCarrierHz: changedCarrierHz);
    AssertTrue(preparedFallback.Samples.SequenceEqual(independentFallback.Samples));
    AssertTrue(chroma.SequenceEqual(originalChroma));
}

[Fact(DisplayName = "VHS chroma decoder emits field samples")]
public void VhsChromaDecoderEmitsFieldSamples()
{
    var options = new VhsChromaFieldOptions(
        ColorSystem: "PAL",
        OutputLineLength: 20,
        OutputLineCount: 40,
        OutputSampleRateHz: 4_000_000.0,
        FscMHz: 1.0,
        ColorUnderCarrierHz: 0.0,
        BurstStart: 5,
        BurstEnd: 10,
        BurstAbsRef: 10.0,
        ChromaRotation: null,
        DisableComb: true,
        DisablePhaseCorrection: true,
        EnableColorKiller: false,
        DetectChromaTrackPhase: false);
    double[] chroma = BuildOutputChromaCarrier(
        options.OutputLineLength,
        options.OutputLineCount,
        options.FscMHz,
        options.OutputSampleRateHz);
    double[] lineLocations = Enumerable.Range(0, options.OutputLineCount + 1).Select(line => line * 100.0).ToArray();

    VhsChromaFieldResult result = VhsChromaDecoder.DecodeField(
        chroma,
        options,
        lineLocations,
        inputLineLength: 100);

    AssertEqual(options.OutputLineLength * options.OutputLineCount, result.Samples.Length);
    AssertEqual(0, result.BurstDetectedLine);
    AssertEqual<int?>(null, result.FieldPhaseId);
    AssertEqual(32767, result.Samples[0]);
    int line16 = 16 * options.OutputLineLength;
    AssertEqual(32746, result.Samples[line16]);
    AssertEqual(32767, result.Samples[line16 + 1]);
    AssertEqual(32746, result.Samples[line16 + 2]);
    AssertEqual(32767, result.Samples[line16 + 3]);

    VhsChromaFieldOptions ntscOptions = options with
    {
        ColorSystem = "NTSC",
        ColorUnderCarrierHz = 1_000_000.0,
        DisableComb = false
    };
    double[]? capturedUpconverted = null;
    double[]? returnedUpconverted = null;
    VhsChromaFieldResult ntscResult = VhsChromaDecoder.DecodeField(
        chroma,
        ntscOptions,
        lineLocations,
        inputLineLength: 100,
        finalFilter: values =>
        {
            returnedUpconverted = values;
            capturedUpconverted = values.ToArray();
            return values;
        });
    double[] deemphasized = VhsChromaDecoder.ApplyBurstDeemphasis(
        chroma,
        lineOffset: 0,
        linesOut: ntscOptions.OutputLineCount,
        lineLength: ntscOptions.OutputLineLength,
        burstStart: ntscOptions.BurstStart,
        burstEnd: ntscOptions.BurstEnd);
    double[][] heterodyne = VhsChromaDecoder.BuildHeterodyneTable(
        chroma.Length,
        ntscOptions.FscMHz,
        ntscOptions.ColorUnderCarrierHz / 1_000_000.0,
        ntscOptions.OutputSampleRateHz / 1_000_000.0);
    double[] expectedUpconverted = VhsChromaDecoder.UpconvertChroma(
        deemphasized,
        lineOffset: 0,
        ntscOptions.OutputLineLength,
        ntscResult.Phase.PhaseSequence,
        heterodyne);
    AssertSequence(expectedUpconverted, capturedUpconverted!);
    AssertSequence(expectedUpconverted, returnedUpconverted!);

    foreach (string colorSystem in new[] { "NTSC", "PAL" })
    {
        VhsChromaFieldOptions currentOptions = ntscOptions with
        {
            ColorSystem = colorSystem,
            UseCurrentChromaProcessing = true
        };
        double[]? capturedCurrent = null;
        double[]? returnedCurrent = null;
        _ = VhsChromaDecoder.DecodeField(
            chroma,
            currentOptions,
            lineLocations,
            inputLineLength: 100,
            finalFilter: values =>
            {
                returnedCurrent = values;
                capturedCurrent = values.ToArray();
                return values;
            });
        AssertSequence(capturedCurrent!, returnedCurrent!);
    }

    VhsChromaFieldResult filteredBurst = VhsChromaDecoder.DecodeField(
        chroma,
        options with { FinalFilter = new TransferFunction([2.0], [1.0]) },
        lineLocations,
        inputLineLength: 100);
    AssertClose(
        result.Phase.BurstMagnitudeAverage * 4.0,
        filteredBurst.Phase.BurstMagnitudeAverage,
        1e-6);

    VhsChromaFieldOptions mutedOutputOptions = options with
    {
        ChromaPreFilter = new TransferFunction([0.0], [1.0])
    };
    ChromaPhaseSequenceResult rawPhase = VhsChromaDecoder.AnalyzeFieldPhase(
        chroma,
        mutedOutputOptions,
        lineLocations,
        inputLineLength: 100);
    AssertClose(result.Phase.BurstMagnitudeAverage, rawPhase.BurstMagnitudeAverage, 1e-6);
    VhsChromaFieldResult mutedOutput = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        mutedOutputOptions,
        rawPhase);
    AssertTrue(mutedOutput.Samples.All(sample => sample == 32767));

    double[] precisionChroma = Enumerable.Range(0, options.OutputLineLength * options.OutputLineCount)
        .Select(index => (double)(float)((((index * 37) % 1000) - 500) / 16.0f))
        .ToArray();
    var identitySos = new SosSection(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);
    VhsChromaFieldOptions precisionOptions = options with
    {
        BurstAbsRef = 4416.0,
        DisableComb = false,
        FinalSosFilter = [identitySos],
        FinalFilter = new TransferFunction([1.0], [1.0])
    };
    var precisionPhase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        Enumerable.Range(0, options.OutputLineCount)
            .Select(line => new ChromaPhaseLine(line, PhaseRotation: 0))
            .ToArray(),
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 1.0,
        BurstPhaseAverageDegrees: 0.0,
        EvenBurstPhaseAverageDegrees: 0.0,
        OddBurstPhaseAverageDegrees: 0.0);
    VhsChromaFieldResult precisionResult = VhsChromaDecoder.DecodeFieldWithPhase(
        precisionChroma,
        precisionOptions,
        precisionPhase);
    double[] precisionMixed = VhsChromaDecoder.UpconvertChroma(
        precisionChroma,
        lineOffset: 0,
        precisionOptions.OutputLineLength,
        precisionPhase.PhaseSequence,
        VhsChromaDecoder.BuildHeterodyneTable(
            precisionChroma.Length,
            precisionOptions.FscMHz,
            precisionOptions.ColorUnderCarrierHz / 1_000_000.0,
            precisionOptions.OutputSampleRateHz / 1_000_000.0));
    double[] precisionFinal = SosFilter.ApplyForwardBackwardFloat32([identitySos], precisionMixed);
    double[] precisionComb = VhsChromaDecoder.ApplyPalComb(
        precisionFinal,
        precisionOptions.OutputLineLength,
        retainFloat32: true);
    ushort[] expectedPrecisionSamples = VhsChromaDecoder.ChromaToU16(
        VhsChromaDecoder.ApplyAutomaticChromaGain(
            precisionComb,
            precisionOptions.BurstAbsRef,
            precisionOptions.BurstStart,
            precisionOptions.BurstEnd,
            precisionOptions.OutputLineLength,
            precisionOptions.OutputLineCount,
            burstDetectedLine: 0,
            useFloat32Rms: true).Samples);
    AssertTrue(precisionResult.Samples.SequenceEqual(expectedPrecisionSamples));
    ushort[] wrongDoublePrecisionSamples = VhsChromaDecoder.ChromaToU16(
        VhsChromaDecoder.ApplyAutomaticChromaGain(
            VhsChromaDecoder.ApplyPalComb(
                precisionFinal,
                precisionOptions.OutputLineLength,
                retainFloat32: false),
            precisionOptions.BurstAbsRef,
            precisionOptions.BurstStart,
            precisionOptions.BurstEnd,
            precisionOptions.OutputLineLength,
            precisionOptions.OutputLineCount,
            burstDetectedLine: 0,
            useFloat32Rms: false).Samples);
    AssertFalse(expectedPrecisionSamples.SequenceEqual(wrongDoublePrecisionSamples));
}

[Theory(DisplayName = "format-specific chroma field matches v0.4.0 bits")]
[InlineData(0, "PAL_M", "VHS", "481FAD75D80528B5B24AC9DC0662CA93EDD193BB3C0CE9EE86A89BDB667756FE")]
[InlineData(1, "MESECAM", "VHS", "5F727C2341456CD7B9A77179A8C5E72FFFF5E01C84E6496AB4F84E3E49C68AE7")]
[InlineData(2, "PAL", "VIDEO8", "D0C90ACD8472376761F707FEE6800FC04003E530A403E0452001A65C854AE71A")]
[InlineData(3, "NTSC", "VIDEO8", "33830785F4E97F98C79792EC0AFB551BF54927E9DCCE15802D19CA8BDC5411D3")]
[InlineData(4, "PAL", "HI8", "C855C6FAC7B9104E90C5790F14D36DAE98095CB59A1A8CFA1D500FB665CE368A")]
[InlineData(5, "NTSC", "HI8", "355A497C272467AEA6A96D66F899755C62F96F23DF7A8D7F3A3D5F918F0E08E8")]
[InlineData(6, "PAL", "BETAMAX", "094AB253A2FBDD1178BBEB30EB08B29971DA05A829C49F6CB55887EDD72A63DB")]
[InlineData(7, "NTSC", "BETAMAX", "AF3927A3C4B0627C9524F5762477287C0BFBEA5BEA0515F3FBE6BF03B732032C")]
[InlineData(8, "NTSC", "BETAMAX_HIFI", "2D25B8CF323C2074B1BEC298DCD45326F56ADAD25FD5CA8563F35D7A5887E040")]
[InlineData(9, "NTSC", "SUPERBETA", "6C363EB432C1D0614E8E1B22F5C133B7C52C4EE55697A29B0C342347EB472DCB")]
[InlineData(10, "PAL", "UMATIC", "F5D0165ABFBEBE08D69CD46124AA464B112C7B8F00D571CF606404B043A093C4")]
[InlineData(11, "PAL", "UMATIC_HI", "E033E041B967E16853F156DE6D653A017F31ED4AAE4460CDB206D38B448A08A1")]
[InlineData(12, "PAL", "UMATIC_SP", "C1149028299896FC891360546FBA135F0F447F5F5F2EDADB35B824A717F60153")]
[InlineData(13, "PAL", "EIAJ", "6BAE892D9D5003069ECAC135630A79FCFD6AB1B55EC96DAB5D2151EF0423811A")]
[InlineData(14, "PAL", "VCR", "DCFD099B3D99C54B79C722F61C9CBA623F3646DA35A0CE73E6E710E4C767C002")]
[InlineData(15, "PAL", "VCR_LP", "9CBEE9C0BE2BC4A91FCC7930240CBE3EA85896352E6270AE0071288DEDB684DB")]
[InlineData(16, "PAL", "VIDEO2000", "E5F7E5A4A4F275B9027CF9BADB3A8723A0EBECFA77812FF3AAFB54ACACBE39B5")]
[InlineData(17, "PAL", "VHSHQ", "B4636C71044769326039D759C6B9F61AC7FFDE90964761879E161EA241DD405B")]
[InlineData(18, "PAL", "SVHS", "CEFA28AFCE2BF3A2A4FB6BCF7177AE43A77A6A707E4C0892DCD40CF3F8EFEE86")]
[InlineData(19, "PAL", "SVHS_ET", "F745052A75D0FEBAD2C95C0B3C3B85323076B6E899C9ECB6B3A3F853DC3DCA34")]
[InlineData(20, "NTSC", "UMATIC", "18834718B936D8DB2B1598831E38F29AE61ED4964A029D1EC564273EEFEC44E5")]
[InlineData(21, "NTSC", "VHSHQ", "1C503EAA76D4F968585F98CD3502B2CE365758E7E0DCD134AC05DD17FDA5994B")]
[InlineData(22, "NTSC", "SVHS", "97AC5FC2F8AADC8104A271C9B2E2FA961F246143C78FC754F0463F4E9E23225F")]
[InlineData(23, "NTSC", "SVHS_ET", "2BA7F57E26DC932AE19905D7654E1F30313E448EED995A3949AD601AC5CB1006")]
[InlineData(24, "NLINHA", "VHS", "B35A743D46E45AA1DF82BD4D3ADC0AC055454437849EC85515687DC23D730421")]
[InlineData(25, "PAL", "VHS", "61033C0998FF4B024670D5F0C4074CB8EF49613CA974621ABA38518A60CE3EEE")]
[InlineData(26, "NTSC", "VHS", "B4ACBFE26CE1DD6F2D69C53C30E922B8D287E1EAF4E40BAFB57F8CEDB1EC01C6")]
public void FormatSpecificChromaFieldMatchesReleaseBits(
    int caseIndex,
    string system,
    string format,
    string expectedHash)
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters(system, format, "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    bool chromaDeemphasis = format is "VIDEO8" or "HI8";
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: false,
        DisableComb: system == "MESECAM",
        ChromaDeemphasisFilter: chromaDeemphasis,
        ChromaAudioNotch: false,
        ChromaOffsetSamples: 0,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        system,
        parameters,
        frameSpec,
        decodeOptions)
        ?? throw new InvalidOperationException($"Chroma options were not built for {system} {format}.");

    var chroma = new double[frameSpec.FieldSampleCount];
    uint state = unchecked(0x12345678u + ((uint)caseIndex * 0x01020304u));
    for (int i = 0; i < chroma.Length; i++)
    {
        state = unchecked((state * 1_664_525u) + 1_013_904_223u);
        int signed = (int)((state >> 8) & 0xFFFFu) - 32_768;
        chroma[i] = (float)((signed / 8.0) + (((i % 17) - 8) * 0.03125));
    }

    int lineOffset = FormatCatalog.ParentSystem(system) == "NTSC" ? 1 : 3;
    ChromaPhaseLine[] phaseLines = Enumerable.Range(0, frameSpec.OutputLineCount)
        .Select(index =>
        {
            int line = lineOffset + index;
            return new ChromaPhaseLine(
                line,
                ((line * 3) + caseIndex + 1) % 4,
                ((line * 17) + (caseIndex * 23)) % 360 - 180.0,
                BurstPhaseOffsetDegrees: 0.0,
                BurstMagnitude: 30_000.0,
                I: 30_000.0,
                Q: 0.0);
        })
        .ToArray();
    var phase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        phaseLines,
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 30_000.0,
        BurstPhaseAverageDegrees: 0.0,
        EvenBurstPhaseAverageDegrees: 0.0,
        OddBurstPhaseAverageDegrees: 0.0);

    VhsChromaFieldResult result = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        phase,
        isFirstField: true,
        fieldNumber: 0,
        lineOffset: lineOffset);
    string actualHash = Convert.ToHexString(SHA256.HashData(
        TbcOutputWriter.ToLittleEndianBytes(result.Samples)));
    AssertEqual($"{system} {format}: {expectedHash}", $"{system} {format}: {actualHash}");
}

[Fact(DisplayName = "PAL Betamax chroma AFC field matches v0.4.0 bits")]
public void PalBetamaxChromaAfcFieldMatchesReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "BETAMAX", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: true,
        DisableComb: false,
        ChromaDeemphasisFilter: false,
        ChromaAudioNotch: false,
        ChromaOffsetSamples: 5,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "PAL",
        parameters,
        frameSpec,
        decodeOptions,
        decodeSampleRateHz: 40_000_000.0)
        ?? throw new InvalidOperationException("Chroma options were not built for PAL Betamax.");

    var chroma = new double[frameSpec.FieldSampleCount];
    uint state = 0xCAFEBABEu;
    for (int i = 0; i < chroma.Length; i++)
    {
        state = unchecked((state * 1_664_525u) + 1_013_904_223u);
        double noise = ((int)((state >> 16) & 0xFFFFu) - 32_768) / 256.0;
        double square = ((i * 40) & 1023) < 512 ? 3_000.0 : -3_000.0;
        chroma[i] = (float)(square + noise);
    }

    const int LineOffset = 3;
    ChromaPhaseLine[] phaseLines = Enumerable.Range(0, frameSpec.OutputLineCount)
        .Select(index =>
        {
            int line = LineOffset + index;
            return new ChromaPhaseLine(
                line,
                ((line * 3) + 2) % 4,
                ((line * 17) + 11) % 360 - 180.0,
                BurstPhaseOffsetDegrees: 0.0,
                BurstMagnitude: 30_000.0,
                I: 30_000.0,
                Q: 0.0);
        })
        .ToArray();
    var phase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        phaseLines,
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 30_000.0,
        BurstPhaseAverageDegrees: 0.0,
        EvenBurstPhaseAverageDegrees: 0.0,
        OddBurstPhaseAverageDegrees: 0.0);

    VhsChromaFieldResult result = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        phase,
        isFirstField: true,
        fieldNumber: 0,
        lineOffset: LineOffset);

    ChromaCarrierEstimate carrier = result.CarrierEstimate
        ?? throw new InvalidOperationException("PAL Betamax chroma AFC did not estimate a carrier.");
    AssertEqual(0x4124E70A0A0C8458UL, BitConverter.DoubleToUInt64Bits(carrier.CarrierHz));
    AssertEqual(0xC0A40DF5F37BA800UL, BitConverter.DoubleToUInt64Bits(carrier.OffsetHz));
    AssertEqual(0UL, BitConverter.DoubleToUInt64Bits(carrier.PhaseRadians));
    AssertEqual(
        "0A4872FDB67D33A999D8F74BA5701FDD6DC3D26FD9B94248D2D6DBC7178A300E",
        DoubleBitsSha256(options.ChromaPreSosFilter!.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    double[] rawPrefiltered = SosFilter.ApplyForwardBackward(options.ChromaPreSosFilter!, chroma);
    AssertEqual(
        "B41DA0F37284E6271D41790BED83A69DA89FBE13E8A28D83419607124A36EC6B",
        DoubleBitsSha256(rawPrefiltered));
    double[] prefiltered = VhsChromaDecoder.ApplyChromaPreFilter(chroma, options);
    AssertEqual(
        "7030D3DF464EFB398474BA43ECB1B1BF224FBC299CA09922F1F51762D969A357",
        DoubleBitsSha256(prefiltered));
    double[] mixed = VhsChromaDecoder.UpconvertChroma(
        prefiltered,
        LineOffset,
        frameSpec.OutputLineLength,
        phase.PhaseSequence,
        VhsChromaDecoder.BuildHeterodyneTable(
            prefiltered.Length,
            options.FscMHz,
            carrier.CarrierHz / 1_000_000.0,
            options.FscMHz * 4.0,
            carrier.PhaseRadians));
    AssertEqual(
        "89DA11D0A4277D7B5532133D0FFE59D7B0CB27EA2F1E25CFDF3344A8FE3EAFBE",
        FloatBitsSha256(mixed));
    double[] filtered = SosFilter.ApplyForwardBackwardFloat32(options.FinalSosFilter!, mixed);
    AssertEqual(
        "01287D5AE385CD82DBFFEB4E3003411C7ECA84442E4B2EDED5100D6588483EA0",
        FloatBitsSha256(filtered));
    double[] combined = VhsChromaDecoder.ApplyPalComb(
        filtered,
        frameSpec.OutputLineLength,
        retainFloat32: true);
    AssertEqual(
        "E20514D67A9066387E0C5EA09E80A42AE6319DEEEDB0447A183CFA39640C03E6",
        FloatBitsSha256(combined));
    double[] gained = VhsChromaDecoder.ApplyAutomaticChromaGain(
        combined,
        options.BurstAbsRef,
        options.BurstStart,
        options.BurstEnd,
        options.OutputLineLength,
        options.OutputLineCount,
        burstDetectedLine: 0,
        useFloat32Rms: true).Samples;
    AssertEqual(
        "18A0B3EB6B99CE174B1D0643C65C86C7BDD749268C0433EFA5AFA0BE86A6070A",
        DoubleBitsSha256(gained));
    AssertEqual(
        "9EA84B99076A817D74D9D4C7A55A5D5E5FC385104DB8E5F9B5B866AB772917BE",
        Convert.ToHexString(SHA256.HashData(TbcOutputWriter.ToLittleEndianBytes(result.Samples))));
}

[Fact(DisplayName = "PAL Video8 chroma AFC notch stages match v0.4.0 bits")]
public void PalVideo8ChromaAfcNotchStagesMatchReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("PAL", "VIDEO8", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: true,
        DisableComb: false,
        ChromaDeemphasisFilter: true,
        ChromaAudioNotch: true,
        ChromaOffsetSamples: 5,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    var filterOptions = new DecodeFilterOptions(
        VideoNotchHz: 2_500_000.0,
        VideoNotchQ: 20.0,
        UseChromaAfc: true);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "PAL",
        parameters,
        frameSpec,
        decodeOptions,
        filterOptions,
        decodeSampleRateHz: 40_000_000.0)
        ?? throw new InvalidOperationException("Chroma options were not built for PAL Video8.");

    double[] chroma = Enumerable.Range(0, frameSpec.FieldSampleCount)
        .Select(index => (((index * 37) % 1009 - 504) / 16.0) + Math.ScaleB(index + 1.0, -38))
        .ToArray();
    WindowsFrozenBitOracle.Equal(
        "B6E7F9D11E7590251DF679134348A993A965100237785106073111D30426D661",
        DoubleBitsSha256(chroma));
    AssertEqual(4, options.ChromaPreFilterMoveSamples);
    WindowsFrozenBitOracle.Equal(
        "C1B4827F13A540C821CE52B1B7949ED0CC8DD353948F23202AFF291CAD14DEAE",
        DoubleBitsSha256(options.ChromaPreSosFilter!.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    double[] prefiltered = SosFilter.ApplyForwardBackward(options.ChromaPreSosFilter!, chroma);
    WindowsFrozenBitOracle.Equal(
        "8DCADDC1D99E48EF097E27C2A6ABDE576716E2E4CB6B242311C8C5BB9E216BED",
        DoubleBitsSha256(prefiltered));

    TransferFunction audioNotch = options.ChromaAudioNotchFilter
        ?? throw new InvalidOperationException("PAL Video8 chroma audio notch was not built.");
    WindowsFrozenBitOracle.Equal(
        "EBD8C993F4A13029975F960A48757CDB900D794B5C480AC552753A362F50D164",
        DoubleBitsSha256(audioNotch.Numerator));
    WindowsFrozenBitOracle.Equal(
        "DD55346011633A862B26189FEDFAC818E3C7F6DBB5918E7530FDC93FA676B2C6",
        DoubleBitsSha256(audioNotch.Denominator));
    double[] afterAudio = IirFilter.ApplyForwardBackward(audioNotch, prefiltered);
    WindowsFrozenBitOracle.Equal(
        "3A000F5F90DF82BDBEE492186E79316E09D9D910DCD41F94CA6D56F7B49304EE",
        DoubleBitsSha256(afterAudio));

    TransferFunction videoNotch = options.ChromaVideoNotchFilter
        ?? throw new InvalidOperationException("PAL Video8 chroma video notch was not built.");
    WindowsFrozenBitOracle.Equal(
        "B430632801F26DE0FE7A47C64AD1F21BA473E4AB6804623E9F780D7B1E05D284",
        DoubleBitsSha256(videoNotch.Numerator));
    WindowsFrozenBitOracle.Equal(
        "D9361FA6F897C3E657C2F2949E847FAA1B66FCC03A1415CA37CB08F666D16084",
        DoubleBitsSha256(videoNotch.Denominator));
    double[] afterVideo = IirFilter.ApplyForwardBackward(videoNotch, afterAudio);
    WindowsFrozenBitOracle.Equal(
        "D610B01E5B9063DA016A038154DEBB2F7C623498EAE71512515A18F9CE42A1DC",
        DoubleBitsSha256(afterVideo));

    double[] shifted = VhsChromaDecoder.ApplyChromaPreFilter(chroma, options);
    WindowsFrozenBitOracle.Equal(
        "8850F30E8DCCA202ACE4FF9ED1FB27E3A84625979B39FED8575D6724C1D43231",
        DoubleBitsSha256(shifted));

    const int LineOffset = 3;
    ChromaPhaseLine[] phaseLines = Enumerable.Range(0, frameSpec.OutputLineCount)
        .Select(index =>
        {
            int line = LineOffset + index;
            return new ChromaPhaseLine(
                line,
                ((line * 3) + 2) % 4,
                ((line * 17) + 11) % 360 - 180.0,
                BurstPhaseOffsetDegrees: 0.0,
                BurstMagnitude: 30_000.0,
                I: 30_000.0,
                Q: 0.0);
        })
        .ToArray();
    var phase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        phaseLines,
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 30_000.0,
        BurstPhaseAverageDegrees: 0.0,
        EvenBurstPhaseAverageDegrees: 0.0,
        OddBurstPhaseAverageDegrees: 0.0);
    VhsChromaFieldResult result = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        phase,
        isFirstField: true,
        fieldNumber: 0,
        lineOffset: LineOffset);
    ChromaCarrierEstimate carrier = result.CarrierEstimate
        ?? throw new InvalidOperationException("PAL Video8 chroma AFC did not estimate a carrier.");
    WindowsFrozenBitOracle.Equal(0x41265A0BC0000000UL, BitConverter.DoubleToUInt64Bits(carrier.NominalCarrierHz));
    WindowsFrozenBitOracle.Equal(0x41265970D7EDC111UL, BitConverter.DoubleToUInt64Bits(carrier.CarrierHz));
    WindowsFrozenBitOracle.Equal(0xC0535D0247DDE000UL, BitConverter.DoubleToUInt64Bits(carrier.OffsetHz));
    WindowsFrozenBitOracle.Equal(0UL, BitConverter.DoubleToUInt64Bits(carrier.PhaseRadians));

    double[] upconverted = VhsChromaDecoder.UpconvertChroma(
        shifted,
        LineOffset,
        frameSpec.OutputLineLength,
        phase.PhaseSequence,
        VhsChromaDecoder.BuildHeterodyneTable(
            shifted.Length,
            options.FscMHz,
            carrier.CarrierHz / 1_000_000.0,
            options.FscMHz * 4.0,
            carrier.PhaseRadians));
    WindowsFrozenBitOracle.Equal(
        "041DF1E00CF5B76A566AD045AF96BF0E266782BE583AAC6583116BCFDB0D0EEE",
        FloatBitsSha256(upconverted));
    double[] final = SosFilter.ApplyForwardBackwardFloat32(options.FinalSosFilter!, upconverted);
    WindowsFrozenBitOracle.Equal(
        "2D98CAD5F0FC9798C48F7C46B988CF352568BE5646D9287912900F7DD12D9B81",
        FloatBitsSha256(final));

    TransferFunction deemphasis = options.ChromaDeemphasisFilter
        ?? throw new InvalidOperationException("PAL Video8 chroma deemphasis was not built.");
    WindowsFrozenBitOracle.Equal(
        "EE08B71006DADC75E379AF7D3BDE25DA4CB5260F31A68642DB3D6552B784D708",
        DoubleBitsSha256(deemphasis.Numerator));
    WindowsFrozenBitOracle.Equal(
        "A8E9E38D1AB7F9FCAA428AF95168A8A1C5C9576681DE8F5A34D415E27572CD47",
        DoubleBitsSha256(deemphasis.Denominator));
    double[] deemphasized = IirFilter.ApplyForward(deemphasis, final);
    WindowsFrozenBitOracle.Equal(
        "DA42D875C0FBDFE4E7E390103F9B3F647C3FD2908EDC82EB8A931B6E0893AAB0",
        DoubleBitsSha256(deemphasized));
    double[] combined = VhsChromaDecoder.ApplyPalComb(
        deemphasized,
        frameSpec.OutputLineLength,
        retainFloat32: false);
    WindowsFrozenBitOracle.Equal(
        "C884AA2F0882D5A3FB6697766C5AE1622D29C33473BA93641E1E4DAC4D39D97F",
        DoubleBitsSha256(combined));
    AutomaticChromaGainResult gained = VhsChromaDecoder.ApplyAutomaticChromaGain(
        combined,
        options.BurstAbsRef,
        options.BurstStart,
        options.BurstEnd,
        options.OutputLineLength,
        options.OutputLineCount,
        burstDetectedLine: 0,
        useFloat32Rms: false);
    int line16Start = 16 * options.OutputLineLength;
    WindowsFrozenBitOracle.Equal(0x3FB55C4B60C8F0D5UL, BitConverter.DoubleToUInt64Bits(combined[line16Start]));
    WindowsFrozenBitOracle.Equal(0x40B181A0E988718EUL, BitConverter.DoubleToUInt64Bits(gained.Samples[line16Start]));
    WindowsFrozenBitOracle.Equal(0x3FC431611A5BC9C4UL, BitConverter.DoubleToUInt64Bits(gained.MeanBurstRms));
    WindowsFrozenBitOracle.Equal(
        "9BA09CDA0429425FA616D47ADDEE36420305E77ACB1C7590B3EE810A5F665482",
        DoubleBitsSha256(gained.Samples));
    WindowsFrozenBitOracle.Equal(
        "7E2DC277018708D982DF3C518807118D8E30CF0597661B2B16D0DB042A2CDED0",
        Convert.ToHexString(SHA256.HashData(TbcOutputWriter.ToLittleEndianBytes(result.Samples))));
}

[Fact(DisplayName = "NTSC Video8 chroma AFC notch field matches v0.4.0 bits")]
public void NtscVideo8ChromaAfcNotchFieldMatchesReleaseBits()
{
    FormatParameterSet parameters = FormatCatalog.Default.GetTapeParameters("NTSC", "VIDEO8", "sp");
    TbcFrameSpec frameSpec = TbcFrameSpec.FromParameters(parameters);
    var decodeOptions = new ChromaDecodeOptions(
        IsColorUnder: true,
        WriteChroma: true,
        SkipChroma: false,
        UseChromaAfc: true,
        DisableComb: false,
        ChromaDeemphasisFilter: true,
        ChromaAudioNotch: true,
        ChromaOffsetSamples: 5,
        DetectChromaTrackPhase: false,
        EnableColorKiller: false,
        DisableBurstHsync: false,
        DisablePhaseCorrection: false,
        UseOldRawChromaOutput: false);
    var filterOptions = new DecodeFilterOptions(
        VideoNotchHz: 2_500_000.0,
        VideoNotchQ: 20.0,
        UseChromaAfc: true);
    VhsChromaFieldOptions options = VhsChromaFieldOptionsBuilder.Build(
        "NTSC",
        parameters,
        frameSpec,
        decodeOptions,
        filterOptions,
        decodeSampleRateHz: 40_000_000.0)
        ?? throw new InvalidOperationException("Chroma options were not built for NTSC Video8.");

    AssertEqual(70, options.BurstStart);
    AssertEqual(122, options.BurstEnd);
    AssertEqual(3, options.ChromaPreFilterMoveSamples);
    AssertEqual(4_100.0, options.BurstAbsRef);
    double[] chroma = Enumerable.Range(0, frameSpec.FieldSampleCount)
        .Select(index => (((index * 37) % 1009 - 504) / 16.0) + Math.ScaleB(index + 1.0, -38))
        .ToArray();
    WindowsFrozenBitOracle.Equal(
        "0DEC95390F9EA9D4C5D107BE5735DB6D4F388A328DE359000BC9B23535111F26",
        DoubleBitsSha256(chroma));
    WindowsFrozenBitOracle.Equal(
        "C1B4827F13A540C821CE52B1B7949ED0CC8DD353948F23202AFF291CAD14DEAE",
        DoubleBitsSha256(options.ChromaPreSosFilter!.SelectMany(section => new[]
        {
            section.B0,
            section.B1,
            section.B2,
            section.A0,
            section.A1,
            section.A2
        }).ToArray()));
    double[] rawPrefiltered = SosFilter.ApplyForwardBackward(options.ChromaPreSosFilter!, chroma);
    WindowsFrozenBitOracle.Equal(
        "7B1DF5C0A54B4E19AC3358B433DA17090F0B087AD5E871C478EFE4E645206DEC",
        DoubleBitsSha256(rawPrefiltered));

    TransferFunction audioNotch = options.ChromaAudioNotchFilter
        ?? throw new InvalidOperationException("NTSC Video8 chroma audio notch was not built.");
    WindowsFrozenBitOracle.Equal(
        "536717C5CDBBD6D3156A8F6AE9206E84A83AB7D7BDC52BD683E263646C5BBF07",
        DoubleBitsSha256(audioNotch.Numerator));
    WindowsFrozenBitOracle.Equal(
        "0D879E20592216C09AC2C00CDC93ACAF1F7E0FC72B7B12EFD77AB54984F72B53",
        DoubleBitsSha256(audioNotch.Denominator));
    TransferFunction videoNotch = options.ChromaVideoNotchFilter
        ?? throw new InvalidOperationException("NTSC Video8 chroma video notch was not built.");
    WindowsFrozenBitOracle.Equal(
        "7BB4EEB22A771B14DDA878BA3DE8FC6C58FF5B85BD2006633380BC4C983CC8AA",
        DoubleBitsSha256(videoNotch.Numerator));
    WindowsFrozenBitOracle.Equal(
        "7E240C5672C10A594698EF75390D2C61AB541AC278E620241FED5189849D9703",
        DoubleBitsSha256(videoNotch.Denominator));
    double[] shifted = VhsChromaDecoder.ApplyChromaPreFilter(chroma, options);
    WindowsFrozenBitOracle.Equal(
        "5A58E5EBCB401031D876E98D7C17F475CE32D217304F2556E0EBDEC0939C511A",
        DoubleBitsSha256(shifted));

    const int LineOffset = 1;
    ChromaPhaseLine[] phaseLines = Enumerable.Range(0, frameSpec.OutputLineCount)
        .Select(index =>
        {
            int line = LineOffset + index;
            return new ChromaPhaseLine(
                line,
                ((line * 3) + 2) % 4,
                ((line * 17) + 11) % 360 - 180.0,
                BurstPhaseOffsetDegrees: 0.0,
                BurstMagnitude: 30_000.0,
                I: 30_000.0,
                Q: 0.0);
        })
        .ToArray();
    var phase = new ChromaPhaseSequenceResult(
        NextChromaRotationIndex: 0,
        phaseLines,
        BurstDetectedLine: 0,
        BurstMagnitudeAverage: 30_000.0,
        BurstPhaseAverageDegrees: 0.0,
        EvenBurstPhaseAverageDegrees: 0.0,
        OddBurstPhaseAverageDegrees: 0.0);
    VhsChromaFieldResult result = VhsChromaDecoder.DecodeFieldWithPhase(
        chroma,
        options,
        phase,
        isFirstField: true,
        fieldNumber: 0,
        lineOffset: LineOffset);
    AssertEqual(1, result.FieldPhaseId);
    ChromaCarrierEstimate carrier = result.CarrierEstimate
        ?? throw new InvalidOperationException("NTSC Video8 chroma AFC did not estimate a carrier.");
    WindowsFrozenBitOracle.Equal(0x4126A389808FC2E8UL, BitConverter.DoubleToUInt64Bits(carrier.CarrierHz));
    WindowsFrozenBitOracle.Equal(0xC0993D3829E03C00UL, BitConverter.DoubleToUInt64Bits(carrier.OffsetHz));
    WindowsFrozenBitOracle.Equal(0UL, BitConverter.DoubleToUInt64Bits(carrier.PhaseRadians));

    double[] burstDeemphasized = VhsChromaDecoder.ApplyBurstDeemphasis(
        shifted,
        LineOffset,
        frameSpec.OutputLineCount,
        frameSpec.OutputLineLength,
        options.BurstStart,
        options.BurstEnd);
    WindowsFrozenBitOracle.Equal(
        "7402948922F352B6F278BC5C3A2AAC75F3BC0DAF05C7D844C1AAFF93C1A0218D",
        DoubleBitsSha256(burstDeemphasized));
    double[] upconverted = VhsChromaDecoder.UpconvertChromaPhaseCompensated(
        burstDeemphasized,
        LineOffset,
        frameSpec.OutputLineLength,
        phase.PhaseSequence,
        options.ColorUnderCarrierHz,
        options.FscMHz,
        targetPhaseEvenDegrees: -33.0,
        targetPhaseOddDegrees: -33.0);
    WindowsFrozenBitOracle.Equal(
        "A4A6D4BB874F1581F783562FB3A5158859A3A1EF126E0694B14CE97CCB938109",
        FloatBitsSha256(upconverted));
    double[] final = SosFilter.ApplyForwardBackwardFloat32(options.FinalSosFilter!, upconverted);
    WindowsFrozenBitOracle.Equal(
        "4298B29BBCBEFAD3FA65827DBE0F64CE307C9DFB04BCE0EEF74D47799B0FD9D5",
        FloatBitsSha256(final));

    TransferFunction deemphasis = options.ChromaDeemphasisFilter
        ?? throw new InvalidOperationException("NTSC Video8 chroma deemphasis was not built.");
    WindowsFrozenBitOracle.Equal(
        "CB8C8CE40001180E6B0FC224AB24715F674BD9352567822238CDC26B1C449FB4",
        DoubleBitsSha256(deemphasis.Numerator));
    WindowsFrozenBitOracle.Equal(
        "13D6AA3FC2CA709B0BE2F47F5852C312E62ED577151DA9049925A4F2C5E4CB36",
        DoubleBitsSha256(deemphasis.Denominator));
    double[] deemphasized = IirFilter.ApplyForward(deemphasis, final);
    WindowsFrozenBitOracle.Equal(
        "312339E85BACF17572EF28914B49C8AEE43DA03CCD2E49B530AA367673B77391",
        DoubleBitsSha256(deemphasized));
    double[] combined = VhsChromaDecoder.ApplyNtscComb(
        deemphasized,
        frameSpec.OutputLineLength,
        retainFloat32: false);
    WindowsFrozenBitOracle.Equal(
        "0BBCE9403D67AAEF2C9463192EEB8245AAEDF106D21FA3FC37A32BD0984175DC",
        DoubleBitsSha256(combined));
    AutomaticChromaGainResult gained = VhsChromaDecoder.ApplyAutomaticChromaGain(
        combined,
        options.BurstAbsRef,
        options.BurstStart,
        options.BurstEnd,
        options.OutputLineLength,
        options.OutputLineCount,
        burstDetectedLine: 0,
        useFloat32Rms: false);
    WindowsFrozenBitOracle.Equal(0x3FC4DCC0311381E5UL, BitConverter.DoubleToUInt64Bits(gained.MeanBurstRms));
    WindowsFrozenBitOracle.Equal(
        "30817DCD29D76CFE8C3BB4024519DB6EF3FB80F0B9626925F9FA2796B009BF67",
        DoubleBitsSha256(gained.Samples));
    WindowsFrozenBitOracle.Equal(
        "A639D0AD8D38590162FDF8D5345A5F06FE5DB90BAD5B4B36A9CE5E195A74C183",
        Convert.ToHexString(SHA256.HashData(TbcOutputWriter.ToLittleEndianBytes(result.Samples))));
}

[Fact(DisplayName = "VHS chroma AFC tracks carrier offset")]
public void VhsChromaAfcTracksCarrierOffset()
{
    const double sampleRateHz = 4_000_000.0;
    const double nominalHz = 1_000_000.0;
    const double carrierHz = 1_007_812.5;
    double[] chroma = Enumerable.Range(0, 4096)
        .Select(i => Math.Cos(Math.Tau * carrierHz * i / sampleRateHz))
        .ToArray();

    ChromaCarrierEstimate estimate = VhsChromaDecoder.EstimateChromaCarrier(
        chroma,
        sampleRateHz,
        nominalHz,
        lineFrequencyHz: 20_000.0,
        fineTuneStepHz: 20_000.0)
        ?? throw new InvalidOperationException("Carrier estimate was not produced.");

    AssertClose(carrierHz, estimate.PeakCarrierHz, 1e-6);
    AssertClose(carrierHz, estimate.CarrierHz, 1e-6);
    AssertClose(carrierHz - nominalHz, estimate.OffsetHz, 1e-6);

    double[] competingPeaks = Enumerable.Range(0, 4096)
        .Select(i =>
            (0.7 * Math.Cos(Math.Tau * nominalHz * i / sampleRateHz))
            + Math.Cos(Math.Tau * carrierHz * i / sampleRateHz))
        .ToArray();
    ChromaCarrierEstimate closest = VhsChromaDecoder.EstimateChromaCarrier(
        competingPeaks,
        sampleRateHz,
        nominalHz,
        lineFrequencyHz: 20_000.0,
        fineTuneStepHz: 20_000.0)
        ?? throw new InvalidOperationException("Competing carrier estimate was not produced.");
    AssertClose(nominalHz, closest.PeakCarrierHz, 1e-6);
    AssertClose(nominalHz, closest.CarrierHz, 1e-6);

    const double outOfBandPeakHz = 1_250_000.0;
    double[] outOfBand = Enumerable.Range(0, 4096)
        .Select(i => Math.Cos(Math.Tau * outOfBandPeakHz * i / sampleRateHz))
        .ToArray();
    ChromaCarrierEstimate clipped = VhsChromaDecoder.EstimateChromaCarrier(
        outOfBand,
        sampleRateHz,
        nominalHz,
        lineFrequencyHz: 20_000.0,
        fineTuneStepHz: 20_000.0)
        ?? throw new InvalidOperationException("Out-of-band carrier estimate was not produced.");
    AssertClose(outOfBandPeakHz, clipped.PeakCarrierHz, 1e-6);
    AssertTrue(clipped.CarrierHz >= 960_000.0 && clipped.CarrierHz <= 1_040_000.0);

    const double ntscOutputRateHz = (315_000_000.0 / 88.0) * 4.0;
    const int precisionBin = 179;
    double precisionCarrierHz = BitConverter.Int64BitsToDouble(unchecked((long)0x41231872a62e8ba4UL));
    double[] precisionCarrier = Enumerable.Range(0, 4096)
        .Select(i => Math.Cos(Math.Tau * precisionCarrierHz * i / ntscOutputRateHz))
        .ToArray();
    ChromaCarrierEstimate precisionEstimate = VhsChromaDecoder.EstimateChromaCarrier(
        precisionCarrier,
        ntscOutputRateHz,
        precisionCarrierHz,
        lineFrequencyHz: 15_734.0,
        fineTuneStepHz: 4_000.0)
        ?? throw new InvalidOperationException("Precision carrier estimate was not produced.");
    AssertEqual(
        BitConverter.DoubleToInt64Bits(precisionCarrierHz),
        BitConverter.DoubleToInt64Bits(precisionEstimate.PeakCarrierHz));
    AssertEqual(precisionBin, (int)Math.Round(precisionEstimate.PeakCarrierHz / (1.0 / (4096 * (1.0 / ntscOutputRateHz)))));
}
}
