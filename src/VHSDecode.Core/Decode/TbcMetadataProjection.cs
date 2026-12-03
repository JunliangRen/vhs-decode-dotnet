using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Formats;
using VHSDecode.Core.Tbc;

namespace VHSDecode.Core.Decode;

internal static class TbcMetadataProjection
{
    internal static JsonObject BuildHeader(
        DecodeSession session,
        int fieldCount,
        VideoOutputConverter? converter = null)
        => TbcMetadataJson.BuildHeader(session, ProjectHeader(session, fieldCount, converter));

    internal static TbcCaptureMetadata ProjectHeader(
        DecodeSession session,
        int fieldCount,
        VideoOutputConverter? converter = null)
    {
        // Resolve PCM first, as the capture header did before separating its formats.
        TbcPcmAudioMetadata pcm = ProjectPcmAudio(session);
        converter ??= session.VideoOutput;
        double black16bIre = ConvertIreForMetadata(session, converter, session.BlackIre);
        double white16bIre = ConvertIreForMetadata(session, converter, 100.0);
        if (session.Spec.Name == "vhs" && session.LevelAdjust != 0.0)
        {
            black16bIre *= 1.0 - session.LevelAdjust;
            white16bIre *= 1.0 + session.LevelAdjust;
        }

        (string gitBranch, string gitCommit) = DecodeVersionInfo.ExtractGitVersionParts(DecodeVersionInfo.Version);
        return new TbcCaptureMetadata(
            pcm,
            fieldCount,
            MetadataSystemName(session),
            gitBranch,
            gitCommit,
            session.TbcFrameSpec.OutputLineLength,
            session.TbcFrameSpec.OutputLineCount,
            session.TbcFrameSpec.OutputSampleRateHz,
            black16bIre,
            white16bIre,
            ConvertIreForMetadata(session, converter, 0.0),
            session.TbcFrameSpec.ColourBurstStart,
            session.TbcFrameSpec.ColourBurstEnd,
            session.TbcFrameSpec.ActiveVideoStart,
            session.TbcFrameSpec.ActiveVideoEnd,
            ProjectApproximation(session.ExecutionOptions));
    }

    private static TbcApproximationMetadata? ProjectApproximation(DecodeExecutionOptions options)
    {
        if (options.DspBackend != DspBackend.ApproxFast)
        {
            return null;
        }

        ApproxProvider provider = options.ApproxProvider
            ?? throw new InvalidOperationException("The approx-fast backend did not resolve an Approx provider.");
        ApproxResampler resampler = options.ApproxResampler
            ?? throw new InvalidOperationException("The approx-fast backend did not resolve an Approx resampler.");
        ApproxPrecision precision = options.ApproxPrecision
            ?? throw new InvalidOperationException("The approx-fast backend did not resolve an Approx precision contract.");
        return new TbcApproximationMetadata(
            ApproximationContract.ForSelection(resampler, precision),
            ApproxProviderParser.ToCommandLineValue(provider),
            ApproxResamplerParser.ToCommandLineValue(resampler),
            options.ApproxPrecisionIsExplicit || precision == ApproxPrecision.Aggressive
                ? ApproxPrecisionParser.ToCommandLineValue(precision)
                : null,
            options.ApproxProviderIsExplicit,
            options.ApproxProviderFellBackFromIpp,
            options.ApproxProviderFellBackFromIpp && !string.IsNullOrWhiteSpace(options.ApproxProviderDiagnostic)
                ? options.ApproxProviderDiagnostic
                : null,
            options.ApproxProviderProcessArchitecture?.ToString());
    }

    internal static void ValidatePcmAudioParameters(DecodeSession session)
        => _ = ProjectPcmAudio(session);

    private static TbcPcmAudioMetadata ProjectPcmAudio(DecodeSession session)
    {
        LaserDiscAudioOptions? audioOptions = session.LaserDiscAudioOptions;
        if (audioOptions?.AnalogAudioFrequencyInteger is { } integerSampleRate)
        {
            if (integerSampleRate.Sign >= 0)
            {
                return new TbcPcmAudioMetadata(integerSampleRate, null);
            }

            double lineMultiplier = (double)BigInteger.Abs(integerSampleRate);
            if (!double.IsFinite(lineMultiplier))
            {
                throw new OverflowException("int too large to convert to float");
            }

            double resolvedSampleRate = (1_000_000.0 / JsonDouble(session.Parameters.SysParams, "line_period"))
                * lineMultiplier;
            return new TbcPcmAudioMetadata(null, resolvedSampleRate);
        }

        double sampleRate = audioOptions?.AnalogAudioFrequency ?? 0.0;
        if (sampleRate < 0.0)
        {
            sampleRate = (1_000_000.0 / JsonDouble(session.Parameters.SysParams, "line_period")) * -sampleRate;
        }

        bool isResolvedNtscRate = sampleRate != 0.0
            && audioOptions?.UseNtscAudioRate == true
            && FormatCatalog.ParentSystem(session.System) == "NTSC";
        return isResolvedNtscRate
            ? new TbcPcmAudioMetadata(null, sampleRate)
            : new TbcPcmAudioMetadata(checked((int)sampleRate), null);
    }

    private static double ConvertIreForMetadata(
        DecodeSession session,
        VideoOutputConverter converter,
        double ire)
    {
        double hz = converter.IreToHz(ire);
        return session.TbcRenderer.ExportRawTbc
            ? (float)hz
            : converter.ConvertHz(hz);
    }

    internal static TbcProjectedField[] ProjectFields(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields,
        IReadOnlyList<TbcFieldOrderDecision>? fieldOrder,
        IReadOnlyList<TbcDecodedField>? fieldIdentities,
        Action<string>? reportWarning)
    {
        if (fieldOrder is not null && fieldOrder.Count != fields.Count)
        {
            throw new ArgumentException("Field order decision count must match decoded field count.", nameof(fieldOrder));
        }

        if (fieldIdentities is not null && fieldIdentities.Count != fields.Count)
        {
            throw new ArgumentException("Field identity count must match decoded field count.", nameof(fieldIdentities));
        }

        var projections = new TbcProjectedField[fields.Count];
        var builder = new FieldProjector(session, reportWarning);
        for (int i = 0; i < fields.Count; i++)
        {
            TbcDecodedField field = fields[i];
            bool defaultFirstField = field.DetectedFirstField ?? (i % 2 == 0);
            TbcFieldOrderDecision decision = fieldOrder?[i]
                ?? new TbcFieldOrderDecision(
                    SeqNo: i + 1,
                    IsFirstField: defaultFirstField,
                    DetectedFirstField: defaultFirstField,
                    IsDuplicateField: false,
                    WriteField: true,
                    SyncConfidence: field.SyncConfidence,
                    DecodeFaults: 0);
            projections[i] = new TbcProjectedField(
                i, builder.Project(field, decision, fieldIdentities?[i]), field.OutputConverter);
        }

        return projections;
    }

    internal sealed class FieldProjector(DecodeSession session, Action<string>? reportWarning = null)
    {
        private readonly ConditionalWeakTable<TbcDecodedField, TbcFieldMetadata> _writtenMetadata = new();
        private TbcDecodedField? _previousLaserDiscFirstField;
        private int? _previousLaserDiscFirstFieldPhaseId;
        private int? _previousLaserDiscFieldPhaseId;

        internal TbcFieldMetadata Project(
            TbcDecodedField field,
            TbcFieldOrderDecision decision,
            TbcDecodedField? fieldIdentity = null)
        {
            TbcDecodedField identity = fieldIdentity ?? field;
            if (_writtenMetadata.TryGetValue(identity, out TbcFieldMetadata? previous)
                && previous.SequenceNumber == decision.SeqNo)
            {
                return previous.Format == TbcMetadataFormat.LaserDisc
                    ? previous with
                    {
                        AudioSampleCount = field.AudioSampleCount,
                        EfmTValueCount = field.EfmTValueCount
                    }
                    : previous;
            }

            int syncConfidence = (decision.DecodeFaults & 1) != 0
                ? 10
                : Math.Min(decision.SyncConfidence, field.SyncConfidence);
            TbcFieldMetadata metadata = session.Spec.Name switch
            {
                "ld" => ProjectLaserDisc(field, decision, syncConfidence),
                "vhs" => ProjectVhs(field, decision, syncConfidence),
                "cvbs" => ProjectCvbs(field, decision, syncConfidence),
                _ => throw new InvalidOperationException($"Unsupported metadata decoder '{session.Spec.Name}'.")
            };

            _writtenMetadata.Remove(identity);
            _writtenMetadata.Add(identity, metadata);
            return metadata;
        }

        private TbcFieldMetadata ProjectLaserDisc(
            TbcDecodedField field, TbcFieldOrderDecision decision, int syncConfidence)
        {
            int fieldPhaseId = field.FieldPhaseId ?? EstimateLaserDiscFieldPhase(session, decision);
            double diskLocation = field.DiskLocation ?? ComputeLaserDiscDiskLocation(session, field);
            long fileLocation = session.ToSourceSampleLocation(field.StartSample);
            double medianBurstIre = TbcVitsMetrics.RoundMetadataFloat(field.MedianBurstIre ?? 0.0, 3);
            TbcDropoutMap? dropouts = ProjectDropouts(field);
            int decodeFaults = ProjectPhaseFaults(decision, fieldPhaseId);

            IReadOnlyDictionary<string, double>? metrics = null;
            int[]? vbiData = null;
            LaserDiscVbiInterpretation? verboseVbi = null;
            if (!decision.IsDuplicateField)
            {
                metrics = ProjectVitsMetrics(field.VitsMetrics is { Count: > 0 }
                    ? field.VitsMetrics
                    : TbcVitsMetrics.ComputeBasicVitsMetrics(
                        session, field, decision.IsFirstField, _previousLaserDiscFirstField,
                        fieldPhaseId, _previousLaserDiscFirstFieldPhaseId));
                vbiData = field.VbiData is { } codes ? [.. codes] : [];
                verboseVbi = InterpretLaserDiscVbi(session, decision, _previousLaserDiscFirstField, field);
            }

            _previousLaserDiscFieldPhaseId = fieldPhaseId;
            if (!decision.IsDuplicateField && decision.IsFirstField)
            {
                _previousLaserDiscFirstField = field;
                _previousLaserDiscFirstFieldPhaseId = fieldPhaseId;
            }

            return new TbcFieldMetadata(
                TbcMetadataFormat.LaserDisc, decision.SeqNo, decision.IsFirstField,
                syncConfidence, diskLocation, fileLocation, fieldPhaseId)
            {
                DecodeFaults = decision.IsDuplicateField ? null : decodeFaults,
                MedianBurstIre = medianBurstIre,
                AudioSampleCount = field.AudioSampleCount,
                EfmTValueCount = field.EfmTValueCount,
                VitsMetrics = metrics,
                VbiData = vbiData,
                VerboseVbi = verboseVbi,
                Dropouts = dropouts
            };
        }

        private TbcFieldMetadata ProjectVhs(
            TbcDecodedField field, TbcFieldOrderDecision decision, int syncConfidence)
            => new(
                TbcMetadataFormat.Vhs, decision.SeqNo, decision.IsFirstField, syncConfidence,
                field.DiskLocation ?? ComputeTapeDiskLocation(session, field),
                session.ToSourceSampleLocation(field.StartSample),
                field.FieldPhaseId ?? EstimateTapeFieldPhase(session, decision))
            {
                DetectedFirstField = decision.DetectedFirstField,
                IsDuplicateField = decision.IsDuplicateField,
                BurstStartLine = field.BurstStartLine ?? 0,
                Dropouts = ProjectDropouts(field),
                VitsMetrics = ProjectBasicVitsMetrics(field, decision),
                DecodeFaults = decision.DecodeFaults == 0 ? null : decision.DecodeFaults
            };

        private TbcFieldMetadata ProjectCvbs(
            TbcDecodedField field, TbcFieldOrderDecision decision, int syncConfidence)
        {
            int fieldPhaseId = field.FieldPhaseId ?? EstimateCvbsFieldPhase(session, decision);
            double diskLocation = field.DiskLocation ?? ComputeLaserDiscDiskLocation(session, field);
            double medianBurstIre = TbcVitsMetrics.RoundMetadataFloat(CvbsMedianBurstIre(field.MedianBurstIre), 3);
            TbcDropoutMap? dropouts = ProjectDropouts(field);
            // The metadata default for unlocked NTSC burst is not measured phase evidence.
            int? verifiedPhaseId = session.TbcRenderer.UseCvbsReceiver && session.System == "NTSC"
                ? field.FieldPhaseId
                : fieldPhaseId;
            int decodeFaults = ProjectPhaseFaults(decision, verifiedPhaseId);
            var metadata = new TbcFieldMetadata(
                TbcMetadataFormat.Cvbs, decision.SeqNo, decision.IsFirstField,
                syncConfidence, diskLocation, field.StartSample, fieldPhaseId)
            {
                DecodeFaults = decision.IsDuplicateField ? null : decodeFaults,
                MedianBurstIre = medianBurstIre,
                VitsMetrics = decision.IsDuplicateField ? null : ProjectBasicVitsMetrics(field, decision),
                VbiData = decision.IsDuplicateField ? null : field.VbiData is { } codes ? [.. codes] : [],
                Dropouts = dropouts
            };
            _previousLaserDiscFieldPhaseId = verifiedPhaseId;
            return metadata;
        }

        private int ProjectPhaseFaults(TbcFieldOrderDecision decision, int? fieldPhaseId)
        {
            int decodeFaults = decision.DecodeFaults;
            if (!decision.IsDuplicateField
                && fieldPhaseId is int current
                && _previousLaserDiscFieldPhaseId is int previous
                && !IsExpectedLaserDiscFieldPhase(previous, current, LaserDiscFieldPhaseCount(session)))
            {
                decodeFaults |= 2;
                reportWarning?.Invoke(
                    $"At field #{decision.SeqNo - 1}, Field phaseID sequence mismatch ({previous}->{current}) (player may be paused)");
            }

            return decodeFaults;
        }

        private IReadOnlyDictionary<string, double> ProjectBasicVitsMetrics(
            TbcDecodedField field, TbcFieldOrderDecision decision)
            => ProjectVitsMetrics(field.VitsMetrics is { Count: > 0 }
                ? field.VitsMetrics
                : TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, decision.IsFirstField));

        private TbcDropoutMap? ProjectDropouts(TbcDecodedField field)
            => session.DropoutOptions.Enabled && field.Dropouts is { Count: > 0 } dropouts
                ? new TbcDropoutMap([.. dropouts.FieldLine], [.. dropouts.StartX], [.. dropouts.EndX])
                : null;
    }

    private static bool IsExpectedLaserDiscFieldPhase(int previous, int current, int fieldPhaseCount)
    {
        return (current == 1 && previous == fieldPhaseCount)
            || current == previous + 1;
    }

    private static double CvbsMedianBurstIre(double? value)
    {
        double median = value ?? 0.0;
        return double.IsNaN(median) ? 0.0 : median;
    }

    private static LaserDiscVbiInterpretation? InterpretLaserDiscVbi(
        DecodeSession session,
        TbcFieldOrderDecision decision,
        TbcDecodedField? previousFirstField,
        TbcDecodedField currentField)
    {
        if (!session.ExecutionOptions.VerboseVits || decision.IsFirstField || previousFirstField is null)
        {
            return null;
        }

        int[] firstCodes = previousFirstField.VbiData ?? [];
        int[] secondCodes = currentField.VbiData ?? [];
        if (firstCodes.Length == 0 && secondCodes.Length == 0)
        {
            return null;
        }

        return LaserDiscVbiInterpreter.Interpret(
            firstCodes.Concat(secondCodes),
            string.Equals(session.System, "PAL", StringComparison.OrdinalIgnoreCase) ? 25 : 30);
    }

    private static double ComputeLaserDiscDiskLocation(DecodeSession session, TbcDecodedField field)
    {
        double framesPerSecond = JsonDouble(session.Parameters.SysParams, "FPS");
        if (framesPerSecond <= 0.0)
        {
            return 0.0;
        }

        double samplesPerField = ((int)(session.DecodeSampleRateHz / (framesPerSecond * 2.0))) + 1;
        return Math.Round((field.StartSample / samplesPerField) * 10.0, MidpointRounding.ToEven) / 10.0;
    }

    private static double ComputeTapeDiskLocation(DecodeSession session, TbcDecodedField field)
    {
        return ComputeLaserDiscDiskLocation(session, field);
    }

    private static int EstimateLaserDiscFieldPhase(DecodeSession session, TbcFieldOrderDecision decision)
    {
        if (FormatCatalog.ParentSystem(session.System) == "NTSC")
        {
            return 1;
        }

        int fieldPhases = LaserDiscFieldPhaseCount(session);
        return ((decision.SeqNo - 1) % fieldPhases) + 1;
    }

    private static int EstimateCvbsFieldPhase(DecodeSession session, TbcFieldOrderDecision decision)
    {
        return session.System is "PAL_M" or "PALM" or "NLINHA"
            ? 0
            : FormatCatalog.ParentSystem(session.System) == "PAL"
                ? EstimateLaserDiscFieldPhase(session, decision)
                : 1;
    }

    private static int EstimateTapeFieldPhase(DecodeSession session, TbcFieldOrderDecision decision)
    {
        if (FormatCatalog.ParentSystem(session.System) == "PAL")
        {
            return 1;
        }

        return (decision.DetectedFirstField, (decision.SeqNo / 2) % 2) switch
        {
            (true, 0) => 1,
            (false, 1) => 2,
            (true, 1) => 3,
            (false, 0) => 4,
            _ => 1
        };
    }

    private static int LaserDiscFieldPhaseCount(DecodeSession session)
        => Math.Max(1, JsonInt(session.Parameters.SysParams, "fieldPhases") ?? 1);


    private static string MetadataSystemName(DecodeSession session)
    {
        if ((session.Spec.Name is "vhs" or "cvbs")
            && session.System is "PAL_M" or "PALM" or "NLINHA")
        {
            return "PAL-M";
        }

        if (session.Spec.Name == "vhs")
        {
            return FormatCatalog.ParentSystem(session.System);
        }

        return session.System;
    }

    private static IReadOnlyDictionary<string, double> ProjectVitsMetrics(IReadOnlyDictionary<string, double> values)
    {
        var metrics = new Dictionary<string, double>(values.Count);
        foreach ((string key, double value) in values)
        {
            if (double.IsFinite(value))
            {
                metrics[key] = value;
            }
        }

        return metrics;
    }

    private static double JsonDouble(JsonElement element, string propertyName)
    {
        return element.GetProperty(propertyName).GetDouble();
    }

    private static int? JsonInt(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out JsonElement property) && property.ValueKind != JsonValueKind.Null
            ? property.GetInt32()
            : null;
    }
}
