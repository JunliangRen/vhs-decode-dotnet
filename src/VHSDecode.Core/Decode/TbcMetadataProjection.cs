using System.Globalization;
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
    internal static JsonObject BuildDocument(
        DecodeSession session,
        IReadOnlyList<TbcDecodedField> fields,
        IReadOnlyList<TbcFieldOrderDecision>? fieldOrder = null,
        IReadOnlyList<TbcDecodedField>? fieldIdentities = null,
        Action<string>? reportWarning = null)
    {
        VideoOutputConverter converter = fields.LastOrDefault(field => field.OutputConverter is not null)?.OutputConverter
            ?? session.VideoOutput;
        JsonObject root = BuildHeader(session, fields.Count, converter);
        root["fields"] = BuildFieldArray(session, fields, fieldOrder, fieldIdentities, reportWarning);
        return root;
    }

    internal static JsonObject BuildHeader(
        DecodeSession session,
        int fieldCount,
        VideoOutputConverter? converter = null)
    {
        return new JsonObject
        {
            ["pcmAudioParameters"] = BuildPcmAudioParameters(session),
            ["videoParameters"] = BuildVideoParameters(
                session,
                fieldCount,
                converter ?? session.VideoOutput)
        };
    }

    private static JsonObject BuildVideoParameters(
        DecodeSession session,
        int fieldCount,
        VideoOutputConverter converter)
    {
        double black16bIre = ConvertIreForMetadata(session, converter, session.BlackIre);
        double white16bIre = ConvertIreForMetadata(session, converter, 100.0);
        if (session.Spec.Name == "vhs" && session.LevelAdjust != 0.0)
        {
            black16bIre *= 1.0 - session.LevelAdjust;
            white16bIre *= 1.0 + session.LevelAdjust;
        }

        JsonObject videoParameters = new()
        {
            ["numberOfSequentialFields"] = fieldCount,
            ["osInfo"] = DecodeVersionInfo.OsInfo(),
            ["version"] = DecodeVersionInfo.Version
        };

        (string gitBranch, string gitCommit) = DecodeVersionInfo.ExtractGitVersionParts(DecodeVersionInfo.Version);
        if (!string.IsNullOrEmpty(gitBranch))
        {
            videoParameters["gitBranch"] = gitBranch;
        }

        if (!string.IsNullOrEmpty(gitCommit))
        {
            videoParameters["gitCommit"] = gitCommit;
        }

        videoParameters["system"] = MetadataSystemName(session);
        videoParameters["fieldWidth"] = session.TbcFrameSpec.OutputLineLength;
        videoParameters["sampleRate"] = session.TbcFrameSpec.OutputSampleRateHz;
        videoParameters["black16bIre"] = black16bIre;
        videoParameters["white16bIre"] = white16bIre;
        videoParameters["blanking16bIre"] = ConvertIreForMetadata(session, converter, 0.0);
        videoParameters["fieldHeight"] = session.TbcFrameSpec.OutputLineCount;

        AddIfPresent(videoParameters, "colourBurstStart", session.TbcFrameSpec.ColourBurstStart);
        AddIfPresent(videoParameters, "colourBurstEnd", session.TbcFrameSpec.ColourBurstEnd);
        AddIfPresent(videoParameters, "activeVideoStart", session.TbcFrameSpec.ActiveVideoStart);
        AddIfPresent(videoParameters, "activeVideoEnd", session.TbcFrameSpec.ActiveVideoEnd);
        if (session.Spec.Name == "vhs")
        {
            videoParameters["tapeFormat"] = session.Parameters.TapeFormat;
        }

        if (session.UsesVhsCudaCurrentFft)
        {
            videoParameters["dspBackend"] = DspBackendParser.CudaFastValue;
        }

        if (session.ExecutionOptions.DspBackend == DspBackend.ApproxFast)
        {
            ApproxProvider provider = session.ExecutionOptions.ApproxProvider
                ?? throw new InvalidOperationException(
                    "The approx-fast backend did not resolve an Approx provider.");
            ApproxResampler resampler = session.ExecutionOptions.ApproxResampler
                ?? throw new InvalidOperationException(
                    "The approx-fast backend did not resolve an Approx resampler.");
            ApproxPrecision precision = session.ExecutionOptions.ApproxPrecision
                ?? throw new InvalidOperationException(
                    "The approx-fast backend did not resolve an Approx precision contract.");
            videoParameters["dspBackend"] = DspBackendParser.ApproxFastValue;
            videoParameters["approximationContract"] =
                ApproximationContract.ForSelection(resampler, precision);
            videoParameters["approxProvider"] =
                ApproxProviderParser.ToCommandLineValue(provider);
            videoParameters["approxResampler"] =
                ApproxResamplerParser.ToCommandLineValue(resampler);
            if (session.ExecutionOptions.ApproxPrecisionIsExplicit
                || precision == ApproxPrecision.Aggressive)
            {
                videoParameters["approxPrecision"] =
                    ApproxPrecisionParser.ToCommandLineValue(precision);
            }
            videoParameters["approxProviderSelection"] =
                session.ExecutionOptions.ApproxProviderIsExplicit
                    ? "explicit"
                    : "automatic";
            videoParameters["approxProviderFallback"] =
                session.ExecutionOptions.ApproxProviderFellBackFromIpp;
            if (session.ExecutionOptions.ApproxProviderFellBackFromIpp
                && !string.IsNullOrWhiteSpace(
                    session.ExecutionOptions.ApproxProviderDiagnostic))
            {
                videoParameters["approxProviderFallbackReason"] =
                    session.ExecutionOptions.ApproxProviderDiagnostic;
            }
            if (session.ExecutionOptions.ApproxProviderProcessArchitecture is { } architecture)
            {
                videoParameters["approxProviderArchitecture"] = architecture.ToString();
            }
        }

        return videoParameters;
    }

    internal static void ValidatePcmAudioParameters(DecodeSession session)
        => _ = BuildPcmAudioParameters(session);

    private static JsonObject BuildPcmAudioParameters(DecodeSession session)
    {
        LaserDiscAudioOptions? audioOptions = session.LaserDiscAudioOptions;
        JsonNode sampleRateNode;
        if (audioOptions?.AnalogAudioFrequencyInteger is { } integerSampleRate)
        {
            if (integerSampleRate.Sign >= 0)
            {
                sampleRateNode = JsonNode.Parse(
                    integerSampleRate.ToString(CultureInfo.InvariantCulture))!;
            }
            else
            {
                double lineMultiplier = (double)BigInteger.Abs(integerSampleRate);
                if (!double.IsFinite(lineMultiplier))
                {
                    throw new OverflowException("int too large to convert to float");
                }

                double sampleRate = (1_000_000.0 / JsonDouble(session.Parameters.SysParams, "line_period"))
                    * lineMultiplier;
                sampleRateNode = JsonValue.Create(sampleRate);
            }
        }
        else
        {
            double sampleRate = audioOptions?.AnalogAudioFrequency ?? 0.0;
            if (sampleRate < 0.0)
            {
                sampleRate = (1_000_000.0 / JsonDouble(session.Parameters.SysParams, "line_period")) * -sampleRate;
            }

            bool isResolvedNtscRate = sampleRate != 0.0
                && audioOptions?.UseNtscAudioRate == true
                && FormatCatalog.ParentSystem(session.System) == "NTSC";
            sampleRateNode = isResolvedNtscRate
                ? JsonValue.Create(sampleRate)
                : JsonValue.Create(checked((int)sampleRate));
        }

        return new JsonObject
        {
            ["bits"] = 16,
            ["isLittleEndian"] = true,
            ["isSigned"] = true,
            ["sampleRate"] = sampleRateNode
        };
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

    private static JsonArray BuildFieldArray(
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

        var array = new JsonArray();
        var builder = new FieldObjectBuilder(session, reportWarning);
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
            array.Add(builder.Add(field, decision, fieldIdentities?[i]));
        }

        return array;
    }

    internal sealed class FieldObjectBuilder(DecodeSession session, Action<string>? reportWarning = null)
    {
        private readonly ConditionalWeakTable<TbcDecodedField, WrittenMetadata> _writtenMetadata = new();
        private sealed record WrittenMetadata(int SeqNo, JsonObject Metadata);
        private TbcDecodedField? _previousLaserDiscFirstField;
        private int? _previousLaserDiscFirstFieldPhaseId;
        private int? _previousLaserDiscFieldPhaseId;

        public JsonObject Add(
            TbcDecodedField field,
            TbcFieldOrderDecision decision,
            TbcDecodedField? fieldIdentity = null)
        {
            TbcDecodedField identity = fieldIdentity ?? field;
            if (_writtenMetadata.TryGetValue(identity, out WrittenMetadata? previous)
                && previous is not null
                && previous.SeqNo == decision.SeqNo)
            {
                JsonObject duplicate = previous.Metadata.DeepClone().AsObject();
                if (session.Spec.Name == "ld")
                {
                    duplicate["audioSamples"] = field.AudioSampleCount;
                    duplicate["efmTValues"] = field.EfmTValueCount;
                }

                return duplicate;
            }

            int decodeFaults = decision.DecodeFaults;
            int syncConfidence = (decision.DecodeFaults & 1) != 0
                ? 10
                : Math.Min(decision.SyncConfidence, field.SyncConfidence);
            JsonObject fieldInfo;

            if (session.Spec.Name == "ld")
            {
                int fieldPhaseId = field.FieldPhaseId ?? EstimateLaserDiscFieldPhase(session, decision);
                fieldInfo = new JsonObject
                {
                    ["isFirstField"] = decision.IsFirstField,
                    ["syncConf"] = syncConfidence,
                    ["seqNo"] = decision.SeqNo,
                    ["diskLoc"] = field.DiskLocation ?? ComputeLaserDiscDiskLocation(session, field),
                    ["fileLoc"] = session.ToSourceSampleLocation(field.StartSample),
                    ["medianBurstIRE"] = TbcVitsMetrics.RoundMetadataFloat(field.MedianBurstIre ?? 0.0, 3)
                };
                AddDropouts(session, field, fieldInfo);
                fieldInfo["fieldPhaseID"] = fieldPhaseId;

                if (!decision.IsDuplicateField
                    && _previousLaserDiscFieldPhaseId.HasValue
                    && !IsExpectedLaserDiscFieldPhase(
                        _previousLaserDiscFieldPhaseId.Value,
                        fieldPhaseId,
                        LaserDiscFieldPhaseCount(session)))
                {
                    decodeFaults |= 2;
                    ReportFieldPhaseMismatch(decision, _previousLaserDiscFieldPhaseId.Value, fieldPhaseId);
                }
                if (!decision.IsDuplicateField)
                {
                    fieldInfo["decodeFaults"] = decodeFaults;
                    IReadOnlyDictionary<string, double>? metrics = field.VitsMetrics is { Count: > 0 }
                        ? field.VitsMetrics
                        : TbcVitsMetrics.ComputeBasicVitsMetrics(
                            session,
                            field,
                            decision.IsFirstField,
                            _previousLaserDiscFirstField,
                            fieldPhaseId,
                            _previousLaserDiscFirstFieldPhaseId);
                    fieldInfo["vitsMetrics"] = ToJsonObject(metrics);
                    fieldInfo["vbi"] = new JsonObject
                    {
                        ["vbiData"] = ToJsonArray(field.VbiData ?? [])
                    };

                    LaserDiscVbiInterpretation? vbiInterpretation = InterpretLaserDiscVbi(
                        session,
                        decision,
                        _previousLaserDiscFirstField,
                        field);
                    if (vbiInterpretation is not null)
                    {
                        AddLaserDiscVerboseVbiFields(fieldInfo, vbiInterpretation);
                    }
                }

                _previousLaserDiscFieldPhaseId = fieldPhaseId;
                if (!decision.IsDuplicateField && decision.IsFirstField)
                {
                    _previousLaserDiscFirstField = field;
                    _previousLaserDiscFirstFieldPhaseId = fieldPhaseId;
                }

                fieldInfo["audioSamples"] = field.AudioSampleCount;
                fieldInfo["efmTValues"] = field.EfmTValueCount;
            }
            else if (session.Spec.Name == "vhs")
            {
                fieldInfo = new JsonObject
                {
                    ["isFirstField"] = decision.IsFirstField,
                    ["detectedFirstField"] = decision.DetectedFirstField,
                    ["isDuplicateField"] = decision.IsDuplicateField,
                    ["burstStartLine"] = field.BurstStartLine ?? 0,
                    ["syncConf"] = syncConfidence,
                    ["seqNo"] = decision.SeqNo,
                    ["diskLoc"] = field.DiskLocation ?? ComputeTapeDiskLocation(session, field),
                    ["fileLoc"] = session.ToSourceSampleLocation(field.StartSample),
                    ["fieldPhaseID"] = field.FieldPhaseId ?? EstimateTapeFieldPhase(session, decision)
                };
                AddDropouts(session, field, fieldInfo);
                IReadOnlyDictionary<string, double>? metrics = field.VitsMetrics is { Count: > 0 }
                    ? field.VitsMetrics
                    : TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, decision.IsFirstField);
                fieldInfo["vitsMetrics"] = ToJsonObject(metrics);
                if (decodeFaults != 0)
                {
                    fieldInfo["decodeFaults"] = decodeFaults;
                }
            }
            else if (session.Spec.Name == "cvbs")
            {
                int fieldPhaseId = field.FieldPhaseId ?? EstimateCvbsFieldPhase(session, decision);
                fieldInfo = new JsonObject
                {
                    ["isFirstField"] = decision.IsFirstField,
                    ["syncConf"] = syncConfidence,
                    ["seqNo"] = decision.SeqNo,
                    ["diskLoc"] = field.DiskLocation ?? ComputeLaserDiscDiskLocation(session, field),
                    ["fileLoc"] = field.StartSample,
                    ["medianBurstIRE"] = TbcVitsMetrics.RoundMetadataFloat(CvbsMedianBurstIre(field.MedianBurstIre), 3)
                };
                AddDropouts(session, field, fieldInfo);
                fieldInfo["fieldPhaseID"] = fieldPhaseId;
                // The NTSC receiver leaves an unlocked burst as captured. Its
                // required metadata default carries no measured phase evidence.
                int? verifiedPhaseId = session.TbcRenderer.UseCvbsReceiver && session.System == "NTSC"
                    ? field.FieldPhaseId
                    : fieldPhaseId;
                if (!decision.IsDuplicateField
                    && verifiedPhaseId is int currentPhase
                    && _previousLaserDiscFieldPhaseId.HasValue
                    && !IsExpectedLaserDiscFieldPhase(
                        _previousLaserDiscFieldPhaseId.Value,
                        currentPhase,
                        LaserDiscFieldPhaseCount(session)))
                {
                    decodeFaults |= 2;
                    ReportFieldPhaseMismatch(decision, _previousLaserDiscFieldPhaseId.Value, fieldPhaseId);
                }
                if (!decision.IsDuplicateField)
                {
                    fieldInfo["decodeFaults"] = decodeFaults;
                    IReadOnlyDictionary<string, double>? metrics = field.VitsMetrics is { Count: > 0 }
                        ? field.VitsMetrics
                        : TbcVitsMetrics.ComputeBasicVitsMetrics(session, field, decision.IsFirstField);
                    fieldInfo["vitsMetrics"] = ToJsonObject(metrics);
                    fieldInfo["vbi"] = new JsonObject
                    {
                        ["vbiData"] = ToJsonArray(field.VbiData ?? [])
                    };
                }
                _previousLaserDiscFieldPhaseId = verifiedPhaseId;
            }
            else
            {
                throw new InvalidOperationException($"Unsupported metadata decoder '{session.Spec.Name}'.");
            }

            _writtenMetadata.Remove(identity);
            _writtenMetadata.Add(identity, new WrittenMetadata(decision.SeqNo, fieldInfo));
            return fieldInfo;
        }

        private void ReportFieldPhaseMismatch(TbcFieldOrderDecision decision, int previous, int current)
        {
            reportWarning?.Invoke(
                $"At field #{decision.SeqNo - 1}, Field phaseID sequence mismatch ({previous}->{current}) (player may be paused)");
        }
    }

    private static void AddDropouts(
        DecodeSession session,
        TbcDecodedField field,
        JsonObject fieldInfo)
    {
        if (!session.DropoutOptions.Enabled || field.Dropouts is not { Count: > 0 } dropouts)
        {
            return;
        }

        fieldInfo["dropOuts"] = new JsonObject
        {
            ["fieldLine"] = ToJsonArray(dropouts.FieldLine),
            ["startx"] = ToJsonArray(dropouts.StartX),
            ["endx"] = ToJsonArray(dropouts.EndX)
        };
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

    private static void AddLaserDiscVerboseVbiFields(JsonObject fieldInfo, LaserDiscVbiInterpretation interpretation)
    {
        if (interpretation.FrameNumber.HasValue)
        {
            fieldInfo["cavFrameNr"] = interpretation.FrameNumber.Value;
        }

        if (interpretation.IsClv && interpretation.ClvMinutes.HasValue)
        {
            fieldInfo["clvMinutes"] = interpretation.ClvMinutes.Value;
        }

        if (interpretation.IsClv
            && !interpretation.IsEarlyClv
            && interpretation.ClvSeconds.HasValue
            && interpretation.ClvFrameNumber.HasValue)
        {
            fieldInfo["clvSeconds"] = interpretation.ClvSeconds.Value;
            fieldInfo["clvFrameNr"] = interpretation.ClvFrameNumber.Value;
        }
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


    private static void AddIfPresent(JsonObject target, string name, int? value)
    {
        if (value.HasValue)
        {
            target[name] = value.Value;
        }
    }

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

    private static JsonArray ToJsonArray(int[] values)
    {
        JsonArray array = [.. values];
        return array;
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, double> values)
    {
        var obj = new JsonObject();
        foreach ((string key, double value) in values)
        {
            if (double.IsFinite(value))
            {
                obj[key] = value;
            }
        }

        return obj;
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
