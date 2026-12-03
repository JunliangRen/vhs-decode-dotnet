using System.Runtime.InteropServices;
using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using VHSDecode.Preview;
using Xunit;

namespace VHSDecode.Tests;

public sealed class ApproxFastPreviewTests
{
    [Fact(DisplayName = "Preview templates and windows preserve an explicit Approx provider")]
    public void TemplatesAndWindowsPreserveProvider()
    {
        ParsedCommand command = Parse(
            "--preview-server",
            "--dsp-backend",
            "approx-fast",
            "--approx-provider",
            "managed",
            "input.ldf");

        FileDecodeRequest template = PreviewDecodeCommandFactory.CreateFastTemplate(
            new FileDecodeRequest(command));
        FileDecodeRequest window = template.ForWindow(
            startSeconds: 1.25,
            sourceSampleRateHz: 40_000_000.0,
            requestedFrames: 3);

        Assert.Equal(DspBackend.ApproxFast, template.Backend);
        Assert.Equal("managed", template.Options.Get<string>("approx_provider"));
        Assert.Equal(ParsedOptionSource.ExplicitValue, template.Options.GetSource("dsp_backend"));
        Assert.Equal(ParsedOptionSource.ExplicitValue, template.Options.GetSource("approx_provider"));
        Assert.Equal("managed", window.Options.Get<string>("approx_provider"));
        Assert.Equal(ParsedOptionSource.ExplicitValue, window.Options.GetSource("approx_provider"));
    }

    [Theory(DisplayName = "Preview windows retain the resolved Approx settings")]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowSessionsReuseResolvedApproxSettings(bool explicitProvider)
    {
        string[] explicitOptions = explicitProvider
            ? ["--approx-provider", "managed", "--approx-precision", "balanced", "--approx-resampler", "catmull-rom4"]
            : [];
        ParsedCommand command = Parse(
            ["--preview-server", "--dsp-backend", "approx-fast", "--pal", "--threads", "1",
                .. explicitOptions, "input.s16"]);
        PreviewDecodeSourcePlan preview = PreviewDecodeCommandFactory.PlanSource(new FileDecodeRequest(command));

        using DecodeSession initial = DecodeSessionFactory.OpenPreviewSource(
            preview.Template, out DecodeSessionSourceSettings settings);
        using DecodeSession later = DecodeSessionFactory.CreateForPreviewWindow(settings,
            FileDecodeWindow.FromSeconds(1.25, preview.SourceSampleRateHz, requestedFrames: 3));
        using DecodeSession earlier = DecodeSessionFactory.CreateForPreviewWindow(settings,
            FileDecodeWindow.FromSeconds(0.0, preview.SourceSampleRateHz, requestedFrames: 2));

        DecodeExecutionOptions execution = initial.ExecutionOptions;
        Assert.Equal(DspBackend.ApproxFast, execution.DspBackend);
        Assert.Equal(ApproxPrecision.Balanced, execution.ApproxPrecision);
        Assert.Equal(explicitProvider, execution.ApproxPrecisionIsExplicit);
        Assert.Equal(explicitProvider ? ApproxResampler.CatmullRom4 : ApproxResampler.Sinc16, execution.ApproxResampler);
        Assert.Equal(explicitProvider, execution.ApproxProviderIsExplicit);
        Assert.Equal(RuntimeInformation.ProcessArchitecture, execution.ApproxProviderProcessArchitecture);
        if (explicitProvider)
        {
            Assert.Equal(ApproxProvider.Managed, execution.ApproxProvider);
            Assert.False(execution.ApproxProviderFellBackFromIpp);
            Assert.Null(execution.ApproxProviderDiagnostic);
        }
        else
        {
            // Test both real outcomes. x64 uses IPP when it can create the transform;
            // missing IPP or a non-x64 process uses the host's managed selection.
            ApproxProviderSelection expected = ApproxProviderResolver.Resolve(
                requestedValue: null, isExplicit: false, RuntimeInformation.ProcessArchitecture);
            Assert.Equal(expected.Provider, execution.ApproxProvider);
            Assert.Equal(expected.FellBackFromIpp, execution.ApproxProviderFellBackFromIpp);
            Assert.Equal(expected.Diagnostic, execution.ApproxProviderDiagnostic);
        }

        Assert.Equal(execution, settings.ExecutionOptions);
        Assert.Equal(execution, later.ExecutionOptions);
        Assert.Equal(execution, earlier.ExecutionOptions);
        Assert.Equal(25_000_000L, later.RunBounds.StartSample);
        Assert.Equal(0L, earlier.RunBounds.StartSample);
        Assert.NotSame(initial.Filters.RfMtf, later.Filters.RfMtf);
        Assert.NotSame(later.Filters.RfMtf, earlier.Filters.RfMtf);
    }

    private static ParsedCommand Parse(params string[] arguments)
        => new CommandLineParser().Parse(CliSpecs.Vhs, arguments);
}
