using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class DecodeFileExecutionPlanTests
{
    [Theory]
    [InlineData("vhs", "v0.4.0", false, "NativeCuda", "cuda-fast")]
    [InlineData("vhs", "current", false, "ManagedVhsCuda", "exact")]
    [InlineData("ld", "v0.4.0", false, "ManagedLaserDiscCudaEfm", "exact")]
    [InlineData("ld", "v0.4.0", true, "ManagedLaserDiscCudaVideo", "exact")]
    public void CudaRouteSeparatesExecutionFromTheManagedComplement(
        string format, string profile, bool videoOnly, string route, string managedBackend)
    {
        DecodeCommandSpec spec = format == "vhs" ? CliSpecs.Vhs : CliSpecs.LaserDisc;
        List<string> args = ["--dsp-backend", "cuda-fast"];
        if (spec == CliSpecs.Vhs)
            args.AddRange(["--compat-version", profile]);
        if (videoOnly)
            args.Add("--noEFM");
        args.AddRange(["input.s16", "output"]);
        ParsedCommand command = Parse(spec, [.. args]);

        var plan = Resolve(command, UnexpectedProbe, UnexpectedProbe, UnexpectedProbe);

        Assert.Same(command, plan.Command);
        Assert.Equal(DspBackend.CudaFast, plan.Backend);
        Assert.Equal(route, plan.Route.ToString());
        Assert.Equal(managedBackend, plan.ManagedCommand.Get<string>("dsp_backend"));
        Assert.Same(command.OptionSources, plan.ManagedCommand.OptionSources);
        Assert.Equal(command.Positionals, plan.ManagedCommand.Positionals);
    }

    [Theory]
    [InlineData("vhs", true, true, true, DspBackend.VdspFast, "vdsp")]
    [InlineData("vhs", false, true, true, DspBackend.ArmPlFast, "vdsp,armpl")]
    [InlineData("vhs", false, false, true, DspBackend.IppFast, "vdsp,armpl,ipp")]
    [InlineData("vhs", false, false, false, DspBackend.Exact, "vdsp,armpl,ipp")]
    [InlineData("ld", true, true, true, DspBackend.VdspFast, "vdsp")]
    [InlineData("ld", false, true, true, DspBackend.ArmPlFast, "vdsp,armpl")]
    [InlineData("ld", false, false, true, DspBackend.IppFast, "vdsp,armpl,ipp")]
    [InlineData("ld", false, false, false, DspBackend.Exact, "vdsp,armpl,ipp")]
    public void AutomaticRfDecodeProbesInOrderAndKeepsDefaultProvenance(
        string name, bool vdsp, bool armPl, bool ipp, DspBackend backend, string expectedProbes)
    {
        DecodeCommandSpec spec = name == "ld" ? CliSpecs.LaserDisc : CliSpecs.Vhs;
        ParsedCommand command = Parse(spec, ["input.s16", "output"]);
        var probes = new List<string>();
        bool Probe(string name, bool available)
        {
            probes.Add(name);
            return available;
        }

        var plan = Resolve(command, () => Probe("ipp", ipp), () => Probe("vdsp", vdsp),
            () => Probe("armpl", armPl));

        Assert.Equal(expectedProbes, string.Join(",", probes));
        Assert.Equal(DecodeFileRoute.ManagedCpu, plan.Route);
        Assert.Equal(backend, plan.Backend);
        Assert.Equal(DspBackendParser.ToCommandLineValue(backend), plan.Command.Get<string>("dsp_backend"));
        Assert.Equal(ParsedOptionSource.Default, plan.Command.GetSource("dsp_backend"));
        Assert.Same(plan.Command, plan.ManagedCommand);
    }

    [Fact]
    public void HostedPreviewAndCvbsDoNotTakeTheOfflineDefaultPath()
    {
        var preview = FileDecodeRequest.ForPreviewFile(
            CliSpecs.Vhs, "input.s16", pal: true, 40_000_000, DspBackend.Automatic, threads: null);
        var cvbs = new FileDecodeRequest(Parse(CliSpecs.Cvbs, ["input.s16", "output"]));

        Assert.Equal(DspBackend.Exact, DecodeFileExecutionPlan.Resolve(
            preview, UnexpectedProbe, UnexpectedProbe, UnexpectedProbe).Backend);
        Assert.Equal(DspBackend.Exact, DecodeFileExecutionPlan.Resolve(
            cvbs, UnexpectedProbe, UnexpectedProbe, UnexpectedProbe).Backend);
    }

    [Theory]
    [InlineData("exact", DspBackend.Exact)]
    [InlineData("ipp-fast", DspBackend.IppFast)]
    [InlineData("vdsp-fast", DspBackend.VdspFast)]
    [InlineData("armpl-fast", DspBackend.ArmPlFast)]
    [InlineData("approx-fast", DspBackend.ApproxFast)]
    public void ExplicitCpuBackendKeepsTheOriginalCommand(string option, DspBackend expected)
    {
        ParsedCommand command = Parse(CliSpecs.Vhs, ["--dsp-backend", option, "input.s16", "output"]);
        var plan = Resolve(command, UnexpectedProbe, UnexpectedProbe, UnexpectedProbe);

        Assert.Same(command, plan.Command);
        Assert.Same(command, plan.ManagedCommand);
        Assert.Equal(expected, plan.Backend);
        Assert.Equal(DecodeFileRoute.ManagedCpu, plan.Route);
    }

    [Theory]
    [InlineData("ld", DspBackend.VdspFast)]
    [InlineData("ld", DspBackend.ArmPlFast)]
    [InlineData("cvbs", DspBackend.VdspFast)]
    [InlineData("cvbs", DspBackend.ArmPlFast)]
    public void ExplicitNativeVideoBackendKeepsTheOriginalCommand(string name, DspBackend backend)
    {
        DecodeCommandSpec spec = name == "ld" ? CliSpecs.LaserDisc : CliSpecs.Cvbs;
        ParsedCommand command = Parse(spec,
            ["--dsp-backend", DspBackendParser.ToCommandLineValue(backend), "input.s16", "output"]);

        var plan = Resolve(command, UnexpectedProbe, UnexpectedProbe, UnexpectedProbe);

        Assert.Equal(backend, plan.Backend);
        Assert.Equal(DecodeFileRoute.ManagedCpu, plan.Route);
        Assert.Same(command, plan.ManagedCommand);
        Assert.Equal(ParsedOptionSource.ExplicitValue, plan.Command.GetSource("dsp_backend"));
    }

    private static DecodeFileExecutionPlan Resolve(
        ParsedCommand command, Func<bool> ipp, Func<bool> vdsp, Func<bool> armPl)
        => DecodeFileExecutionPlan.Resolve(new FileDecodeRequest(command), ipp, vdsp, armPl);

    private static ParsedCommand Parse(DecodeCommandSpec spec, string[] args)
        => new CommandLineParser().Parse(spec, args);

    private static bool UnexpectedProbe() => throw new InvalidOperationException("Unexpected backend probe.");
}
