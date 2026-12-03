using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Dsp.CudaFast;
using VHSDecode.Core.Rf;

namespace VHSDecode.Preview;

public sealed class DecodePreviewSegmentProvider : IPreviewSegmentProvider
{
    private readonly PreviewWindowSource _source;
    private readonly PreviewWindowBuilds _windowBuilds;

    private DecodePreviewSegmentProvider(
        DecodeSessionSourceSettings sourceSettings,
        PreviewServerOptions options,
        double baseStartSeconds,
        double decodeSampleRateHz,
        PreviewTimeline timeline,
        PreviewMediaInfo mediaInfo,
        PreviewEncoderBackend encoderBackend,
        CudaFastPreviewDecodeSession? cudaSession,
        int decoderThreads,
        bool ippAccelerationEnabled,
        ApproxProviderSelection? approxProviderSelection,
        double sourceSampleRateHz,
        DecodeFilterSet? startupFilters)
    {
        _source = new PreviewWindowSource(
            sourceSettings, options, baseStartSeconds, sourceSampleRateHz, decodeSampleRateHz,
            timeline, mediaInfo, encoderBackend, cudaSession, startupFilters);
        Timeline = timeline;
        MediaInfo = mediaInfo;
        DecoderThreads = decoderThreads;
        IppAccelerationEnabled = ippAccelerationEnabled;
        ApproxProvider = approxProviderSelection?.Provider;
        ApproxProviderIsExplicit = approxProviderSelection?.IsExplicit ?? false;
        ApproxProviderFellBackFromIpp =
            approxProviderSelection?.FellBackFromIpp ?? false;
        ApproxProviderArchitecture = approxProviderSelection?.ProcessArchitecture;
        ApproxProviderDiagnostic = approxProviderSelection?.Diagnostic;
        SourceSampleRateHz = sourceSampleRateHz;
        DecodeSampleRateHz = decodeSampleRateHz;
        _windowBuilds = new PreviewWindowBuilds(
            cudaSession is null ? options.MaximumConcurrentWindowBuilds : 1, _source);
    }

    public PreviewMediaInfo MediaInfo { get; }

    public PreviewTimeline Timeline { get; }

    public int DecoderThreads { get; }

    public bool IppAccelerationEnabled { get; }

    public bool IppFastEnabled => IppAccelerationEnabled && !ApproxFastEnabled;

    public bool ApproxFastEnabled => ApproxProvider is not null;

    public ApproxProvider? ApproxProvider { get; }

    public bool ApproxProviderIsExplicit { get; }

    public bool ApproxProviderFellBackFromIpp { get; }

    public Architecture? ApproxProviderArchitecture { get; }

    public string? ApproxProviderDiagnostic { get; }

    public bool CudaFastEnabled => _source.CudaFastEnabled;

    public double SourceSampleRateHz { get; }

    public double DecodeSampleRateHz { get; }

    internal event Action<PreviewWindowGenerationUpdate>? WindowGenerationUpdated;

    public static async Task<DecodePreviewSegmentProvider> CreateAsync(
        ParsedCommand command,
        PreviewServerOptions options,
        CancellationToken cancellationToken = default,
        TextWriter? diagnosticOutput = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (options.Region == PreviewRegion.FullRaster && command.GetSource("dsp_backend") != ParsedOptionSource.Default
            && DspBackendParser.Parse(command.Get<string>("dsp_backend")) == DspBackend.CudaFast)
        {
            throw new NotSupportedException("Full-raster preview requires a CPU decode backend.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        PreviewDecodeSourcePlan source = PreviewDecodeCommandFactory.PlanSource(new FileDecodeRequest(command));
        using DecodeSession session = DecodeSessionFactory.OpenPreviewSource(
            source.Template, out DecodeSessionSourceSettings sourceSettings);
        double framesPerSecond = sourceSettings.Tbc.FramesPerSecond;
        double inputSampleRateHz = source.SourceSampleRateHz;
        double sourceDuration = await PreviewSourceProbe.GetDurationSecondsAsync(
            command.InputFile,
            inputSampleRateHz,
            options.FfprobePath,
            cancellationToken).ConfigureAwait(false);
        double baseStartSeconds = ResolveBaseStartSeconds(command, framesPerSecond, inputSampleRateHz);
        if (baseStartSeconds >= sourceDuration)
        {
            throw new ArgumentException(
                $"Preview start {baseStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s is beyond the {sourceDuration.ToString("0.###", CultureInfo.InvariantCulture)} s RF input.");
        }

        double duration = sourceDuration - baseStartSeconds;
        BigInteger requestedLength = command.Get<BigInteger>("length");
        if (requestedLength >= BigInteger.Zero)
        {
            double requestedSeconds = ToFiniteDouble(requestedLength) / framesPerSecond;
            duration = Math.Min(duration, requestedSeconds);
        }

        if (duration <= 0.0)
        {
            throw new ArgumentException("Preview length must include at least one video frame.");
        }

        var timeline = new PreviewTimeline(
            duration,
            framesPerSecond,
            options.SegmentSeconds,
            options.SegmentsPerWindow);
        (int width, int height) = PreviewFileDecoder.Dimensions(session, options.Region);
        bool cudaPreview = session.ExecutionOptions.DspBackend == DspBackend.CudaFast;
        PreviewEncoderBackend encoderBackend = cudaPreview
            ? PreviewEncoderBackend.Nvenc
            : await PreviewEncoderSelector.SelectAsync(
                options.FfmpegPath,
                width,
                height,
                options.Crf,
                session.System,
                framesPerSecond,
                cancellationToken).ConfigureAwait(false);
        CudaFastPreviewDecodeSession? cudaSession = null;
        if (cudaPreview)
        {
            if (command.Spec.Name != "vhs"
                || !string.Equals(
                    command.Get<string>("tape_format"),
                    "VHS",
                    StringComparison.OrdinalIgnoreCase)
                || Math.Abs(inputSampleRateHz - 40_000_000.0) > 0.5)
            {
                throw new NotSupportedException(
                    "CUDA-fast preview requires the VHS command, VHS tape format, and native 40 MSPS RF input; no CPU preview fallback was performed.");
            }
            if (!CudaFastDecodeRunner.TryGetInputSampleCount(
                    command.InputFile,
                    out long totalSourceSamples))
            {
                throw new NotSupportedException(
                    $"CUDA-fast preview cannot determine the RF sample count for '{command.InputFile}'.");
            }
            cudaSession = CudaFastPreviewDecodeSession.Create(
                command.InputFile,
                totalSourceSamples,
                session.System,
                command.Get<string>("tape_speed"),
                width,
                height,
                framesPerSecond * 2.0,
                options.Crf,
                checked(timeline.FramesPerSegment * 2),
                diagnosticOutput ?? TextWriter.Null,
                cancellationToken);
        }
        string backendValue = DspBackendParser.ToCommandLineValue(
            session.ExecutionOptions.DspBackend);
        ApproxProviderSelection? approxProviderSelection =
            session.ExecutionOptions.ApproxProvider is { } provider
                ? new ApproxProviderSelection(
                    provider,
                    session.ExecutionOptions.ApproxProviderIsExplicit,
                    session.ExecutionOptions.ApproxProviderFellBackFromIpp,
                    session.ExecutionOptions.ApproxProviderProcessArchitecture
                        ?? RuntimeInformation.ProcessArchitecture,
                    session.ExecutionOptions.ApproxProviderDiagnostic)
                : null;
        bool twentyMspsRf = Math.Abs(
            session.DecodeSampleRateHz - 20_000_000.0) <= 1e-6;
        var mediaInfo = new PreviewMediaInfo(
            command.Spec.Name == "ld" ? "LaserDisc" : "VHS",
            session.System,
            framesPerSecond * 2.0,
            timeline.DurationSeconds,
            width,
            height,
            options.Crf,
            Interlaced: false,
            backendValue,
            cudaPreview
                ? "40-to-20-msps-gpu/fast-color/gpu-bob/cross-field-dropout/chroma-stabilized/no-audio"
                : (twentyMspsRf ? "20-msps-rf/" : string.Empty)
                    + "fast-color/full-frame-motion/dropout-conceal/no-audio",
            cudaPreview
                ? "NVENC block-linear CUDA array + FFmpeg copy-mux"
                : PreviewEncoderSelector.DisplayName(encoderBackend)) { Region = options.Region };
        // The setup session only supplies geometry and options. Its using scope
        // ends before any window can take ownership of these filter arrays.
        return new DecodePreviewSegmentProvider(
            sourceSettings,
            options,
            baseStartSeconds,
            session.DecodeSampleRateHz,
            timeline,
            mediaInfo,
            encoderBackend,
            cudaSession,
            session.ExecutionOptions.WorkerThreads,
            DspBackendKernelPolicy.UsesIpp(
                session.ExecutionOptions.DspBackend,
                session.ExecutionOptions.ApproxProvider),
            approxProviderSelection,
            inputSampleRateHz,
            cudaPreview ? null : session.Filters);
    }

    public async Task<PreviewSegmentWindow> GenerateWindowAsync(
        int windowIndex,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_windowBuilds.IsClosing, this);
        if ((uint)windowIndex >= (uint)Timeline.WindowCount)
        {
            throw new ArgumentOutOfRangeException(nameof(windowIndex));
        }

        return await _windowBuilds.RunAsync(
            token => BuildWindowAsync(windowIndex, token), cancellationToken).ConfigureAwait(false);
    }

    private async Task<PreviewSegmentWindow> BuildWindowAsync(int windowIndex, CancellationToken cancellationToken)
    {
        long startedTimestamp = Stopwatch.GetTimestamp();
        NotifyWindowGenerationUpdated(
            PreviewWindowGenerationUpdate.Started(windowIndex, startedTimestamp));
        PreviewSegmentWindow window;
        try
        {
            window = await Task.Run(
                () => _source.Generate(windowIndex, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            NotifyWindowGenerationUpdated(
                PreviewWindowGenerationUpdate.Abandoned(windowIndex, startedTimestamp));
            throw;
        }

        NotifyWindowGenerationUpdated(PreviewWindowGenerationUpdate.Completed(
            windowIndex,
            Timeline.FrameCountInWindow(windowIndex),
            startedTimestamp,
            Stopwatch.GetTimestamp()));
        return window;
    }

    private void NotifyWindowGenerationUpdated(PreviewWindowGenerationUpdate update)
    {
        try
        {
            WindowGenerationUpdated?.Invoke(update);
        }
        catch (Exception ex) when (ex is IOException
            or InvalidOperationException
            or ObjectDisposedException)
        {
            // Console progress is observational and must not fail a media request.
        }
    }

    public ValueTask DisposeAsync() => _windowBuilds.DisposeAsync();

    internal static (int Width, int Height) PreviewDimensions(string system)
        => PreviewFileDecoder.Dimensions(system);

    internal static double ResolveBaseStartSeconds(
        ParsedCommand command,
        double framesPerSecond,
        double sourceSampleRateHz)
    {
        double startFileLocation = command.Get<double>("start_fileloc");
        if (startFileLocation != -1.0)
        {
            return Math.Max(0.0, startFileLocation / sourceSampleRateHz);
        }

        object? start = command.Values.TryGetValue("start", out object? value) ? value : null;
        double frames = start switch
        {
            int integer => integer,
            BigInteger integer => ToFiniteDouble(integer),
            double floating => floating,
            _ => 0.0
        };
        return Math.Max(0.0, frames / framesPerSecond);
    }

    private static double ToFiniteDouble(BigInteger value)
    {
        double converted = (double)value;
        return double.IsFinite(converted) ? converted : double.MaxValue;
    }
}
