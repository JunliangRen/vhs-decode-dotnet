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
[Fact(DisplayName = "frequency parser handles standard suffixes")]
public void FrequencyParserHandlesStandardSuffixes()
{
    AssertClose(40.0, FrequencyParser.ParseMHz("40"), 1e-12);
    AssertClose(40.0, FrequencyParser.ParseMHz("40MHz"), 1e-12);
    AssertClose(0.0441, FrequencyParser.ParseMHz("44.1kHz"), 1e-12);
    AssertClose(1000.0, FrequencyParser.ParseMHz("1GHz"), 1e-12);
    AssertThrows<FormatException>(() => FrequencyParser.ParseMHz("cxadc"));
}

[Fact(DisplayName = "frequency parser handles fsc suffixes")]
public void FrequencyParserHandlesFscSuffixes()
{
    AssertClose((315.0e6 / 88.0) / 1.0e6, FrequencyParser.ParseMHz("1fsc"), 1e-12);
    AssertClose(8.0 * (315.0e6 / 88.0) / 1.0e6, FrequencyParser.ParseMHz("8fsc"), 1e-12);
    AssertClose(((283.75 * 15625) + 25) / 1.0e6, FrequencyParser.ParseMHz("1fSCPAL"), 1e-12);
}

[Fact(DisplayName = "common input frequency accepts the cxadc alias")]
public void CommonInputFrequencyAcceptsCxadcAlias()
{
    AssertClose((8.0 * 315.0) / 88.0, Parse(CliSpecs.Vhs, ["-f", "cxadc"]).Get<double>("inputfreq"), 1e-12);
    AssertClose((8.0 * 315.0) / 88.0, Parse(CliSpecs.Cvbs, ["--frequency", "cxadc"]).Get<double>("inputfreq"), 1e-12);
    AssertThrows<CommandLineParseException>(() => Parse(CliSpecs.Vhs, ["-f", "CXADC"]));
    AssertThrows<CommandLineParseException>(() => Parse(CliSpecs.LaserDisc, ["-f", "cxadc", "in", "out"]));
}

[Fact(DisplayName = "CLI string choices preserve upstream case sensitivity")]
public void CliStringChoicesPreserveUpstreamCaseSensitivity()
{
    AssertThrows<ArgumentException>(() => Parse(CliSpecs.Vhs, ["--wow_interpolation_method", "Linear"]));
    AssertThrows<ArgumentException>(() => Parse(CliSpecs.Vhs, ["--field_order_action", "Detect"]));
    AssertThrows<ArgumentException>(() => Parse(CliSpecs.Cvbs, ["--wow_interpolation_method", "Cubic"]));
    AssertThrows<ArgumentException>(() => Parse(CliSpecs.LaserDisc, ["--wow_interpolation_method", "Quadratic", "in", "out"]));
}

[Fact(DisplayName = "CLI parser matches argparse errors and abbreviations")]
public void CliParserMatchesArgparseErrorsAndAbbreviations()
{
    AssertParseError(CliSpecs.Vhs, ["--tf"], "argument --tf/--tape_format: expected one argument");
    AssertParseError(
        CliSpecs.Vhs,
        ["--tf", "NOPE"],
        "argument --tf/--tape_format: invalid choice: 'NOPE' (choose from TYPEC, UMATIC_SP, HI8, TYPEB, UMATIC, BETAMAX, VCR_LP, VHD, VHS, VIDEO2000, UMATIC_HI, SVHS, EIAJ, VCR, QUADRUPLEX, VHSHQ, BETAMAX_HIFI, VIDEO8, SUPERBETA, SVHS_ET)");
    AssertParseError(CliSpecs.Vhs, ["-s", "abc"], "argument -s/--start: invalid int value: 'abc'");
    AssertParseError(CliSpecs.Vhs, ["--notch", "abc"], "argument --notch: invalid parse_frequency value: 'abc'");
    AssertParseError(CliSpecs.Vhs, ["--fm_audio_notch", "abc"], "argument --fm_audio_notch: invalid float value: 'abc'");
    AssertParseError(CliSpecs.Vhs, ["--ire0_adjust=abc"], "argument --ire0_adjust: Allowed values: hsync, backporch");
    AssertParseError(CliSpecs.Vhs, ["--pal=yes"], "argument -p/--pal: ignored explicit argument 'yes'");
    AssertParseError(CliSpecs.Vhs, ["--not"], "ambiguous option: --not could match --notch, --notch_q");
    AssertParseError(CliSpecs.LaserDisc, ["--wat"], "the following arguments are required: infile, outfile");
    AssertParseError(CliSpecs.LaserDisc, ["--wat", "in", "out"], "unrecognized arguments: --wat");

    ParsedCommand abbreviated = Parse(CliSpecs.Vhs, ["--overw"]);
    AssertTrue(abbreviated.Get<bool>("overwrite"));

    ParsedCommand attached = Parse(CliSpecs.Vhs, ["-s3", "-pn"]);
    AssertEqual(3, attached.Get<int>("start"));
    AssertTrue(attached.Get<bool>("pal"));
    AssertTrue(attached.Get<bool>("ntsc"));

    ParsedCommand optional = Parse(CliSpecs.Vhs, ["--fm_audio_notch", "-2"]);
    AssertClose(-2.0, optional.Get<double>("fm_audio_notch"), 0.0);

    var diagnostics = new StringWriter();
    AssertFalse(UpstreamIoArgumentValidator.ValidateInput(string.Empty, diagnostics));
    AssertFalse(UpstreamIoArgumentValidator.ValidateOutput(string.Empty, diagnostics));
    AssertEqual(
        "WARN: input file not specified" + Environment.NewLine
        + "WARN: output file '' not found" + Environment.NewLine,
        diagnostics.ToString());
}

[Fact(DisplayName = "dispatcher recognizes decode.py compatible subcommands")]
public void DispatcherRecognizesSubcommands()
{
    AssertTrue(DecodeDispatcher.TryDispatch(["vhs", "in", "out"], out DecodeCommandSpec? spec, out string[] rest));
    AssertEqual("vhs", spec!.Name);
    AssertEqual(2, rest.Length);

    AssertTrue(DecodeDispatcher.TryDispatch(["ld-decode", "in", "out"], out spec, out rest));
    AssertEqual("ld", spec!.Name);
    AssertEqual("in", rest[0]);

    AssertStringSequence(
        ["vhs", "--pal", "in", "out"],
        DecodeDispatcher.NormalizeInvocation(["--pal", "in", "out"], "vhs-decode.exe"));
    AssertStringSequence(
        ["cvbs", "in", "out"],
        DecodeDispatcher.NormalizeInvocation(["in", "out"], "CVBS-DECODE"));
    AssertStringSequence(
        ["ld", "--version"],
        DecodeDispatcher.NormalizeInvocation(["--version"], "ld-decode.exe"));
    AssertStringSequence(
        ["hifi", "--pal", "in.s16", "out.wav"],
        DecodeDispatcher.NormalizeInvocation(
            ["--pal", "in.s16", "out.wav"],
            "hifi-decode.exe"));
    AssertStringSequence(
        ["vhs", "in", "out"],
        DecodeDispatcher.NormalizeInvocation(["vhs", "in", "out"], "decode.exe"));
}

[Fact(DisplayName = "CLI specs cover upstream decode option names")]
public void CliSpecsCoverUpstreamDecodeOptionNames()
{
    string[] common =
    [
        "-h",
        "--help",
        "--system",
        "-s",
        "--start",
        "--start_fileloc",
        "-l",
        "--length",
        "--overwrite",
        "--write_db",
        "-f",
        "--frequency",
        "--cxadc",
        "-t",
        "--threads",
        "--dsp-backend",
        "--ct",
        "--chroma_trap",
        "--sl",
        "--sharpness",
        "--notch",
        "--notch_q",
        "-p",
        "--pal",
        "-n",
        "--ntsc",
        "--pm",
        "--palm",
        "--NTSCJ",
        "--debug",
        "--skip_hsync_refine",
        "--noAGC",
        "--AGC"
    ];

    string[] vhs =
    [
        "--tf",
        "--tape_format",
        "--ts",
        "--tape_speed",
        "--params_file",
        "--orc",
        "-L",
        "--level_adjust",
        "--ire0_adjust",
        "--high_boost",
        "--wow_level_adjust_smoothing",
        "--wow_interpolation_method",
        "--nodd",
        "--no_diff_demod",
        "--fm_audio_notch",
        "--noclamp",
        "--no_clamping",
        "--clamp",
        "--nld",
        "--non_linear_deemphasis",
        "--sd",
        "--sub_deemphasis",
        "--y_comb",
        "--cafc",
        "--chroma_AFC",
        "-T",
        "--track_phase",
        "--dctp",
        "--detect_chroma_track_phase",
        "--dpc",
        "--disable_phase_correction",
        "--dbh",
        "--disable_burst_hsync",
        "--ck",
        "--enable_color_killer",
        "--no_comb",
        "--skip_chroma",
        "--dp",
        "--debug_plot",
        "--drh",
        "--disable_right_hsync",
        "--level_detect_divisor",
        "--no_resample",
        "--fallback_vsync",
        "--relaxed_line0",
        "--field_order_confidence",
        "--field_order_action",
        "--use_saved_levels",
        "--export_raw_tbc",
        "--noDOD",
        "-D",
        "--dod_t",
        "--dod_threshold_p",
        "--dod_t_abs",
        "--dod_threshold_abs",
        "--dod_h",
        "--dod_hysteresis",
        "--gnrc",
        "--gnuradio_rf_afe"
    ];

    string[] cvbs =
    [
        "-S",
        "--seek",
        "-A",
        "--auto_sync",
        "--no_auto_sync",
        "-C",
        "--clamp_agc",
        "--agc_speed",
        "--agc_gain_factor",
        "--agc_set_gain",
        "--right_hand_hsync",
        "--wow_level_adjust_smoothing",
        "--wow_interpolation_method"
    ];

    string[] ld =
    [
        "-h",
        "--help",
        "--version",
        "-v",
        "--start",
        "-s",
        "--length",
        "-l",
        "--seek",
        "-S",
        "--PAL",
        "-p",
        "--pal",
        "--NTSC",
        "-n",
        "--ntsc",
        "--NTSCJ",
        "-j",
        "-m",
        "--MTF",
        "--MTF_offset",
        "--noAGC",
        "--noDOD",
        "--noEFM",
        "--preEFM",
        "--disable_analog_audio",
        "--disable_analogue_audio",
        "--daa",
        "--AC3",
        "--start_fileloc",
        "--ignoreleadout",
        "--verboseVITS",
        "--RF_TBC",
        "--lowband",
        "--NTSC_color_notch_filter",
        "-N",
        "--V4300D_notch_filter",
        "-V",
        "--deemp_low",
        "--deemp_high",
        "--deemp_strength",
        "--wow_level_adjust_smoothing",
        "--wow_interpolation_method",
        "-t",
        "--threads",
        "--dsp-backend",
        "-f",
        "--frequency",
        "--analog_audio_frequency",
        "--ntsc_audio_rate",
        "--video_bpf_low",
        "--video_bpf_high",
        "--video_lpf",
        "--video_lpf_order",
        "--audio_filterwidth",
        "--use_profiler",
        "--write-test-ldf"
    ];

    AssertSpecAcceptsOptionNames(CliSpecs.Vhs, common.Concat(vhs));
    AssertSpecAcceptsOptionNames(CliSpecs.Cvbs, common.Concat(cvbs));
    AssertSpecAcceptsOptionNames(CliSpecs.LaserDisc, ld);
}

[Fact(DisplayName = "decode runner prints command help before validation")]
public void DecodeRunnerPrintsCommandHelpBeforeValidation()
{
    var standaloneHashes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["vhs"] = "71DBA1B5BE8587535C481513B037BABF6A59AFFB9DFD93F28B399B4C871065EC",
        ["cvbs"] = "0E8912D0CAB1DC5ECC2C490E362228FBB7EE0E24BCE98AE7BE5DBD42CF54B5E0",
        ["ld"] = "768DDF7BC0C62AE16B44A4ED58ABFEA0980ECA94FAF094347CC9DD939A1F292C",
        ["hifi"] = "D7AEBC4B2CA236292979EBD92CA38454ECE0C2049C3E49A8F5E4E91397ACB658"
    };
    var facadeHashes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["vhs"] = "5FC447010136F78C73717309295F164F860C159BB09243B852024A4A365BEAE0",
        ["cvbs"] = "7BF1D5E648CB731BB9782B0677E9030CE65877A509C13030BB3E9187383D9B01",
        ["ld"] = "592939EA91373AD0CF47108C769BA369B434CB7FCE41B4D3CBA04367D4F1A7C9",
        ["hifi"] = "3089FE4A8CE563A00F082770194434DF6629EE98C633664EF8DEB170A5C74D84"
    };

    foreach (DecodeCommandSpec spec in CliSpecs.AllCommands)
    {
        foreach (string helpOption in new[] { "-h", "--help" })
        {
            ParsedCommand command = Parse(spec, [helpOption]);
            var output = new StringWriter();
            var error = new StringWriter();

            int exitCode = new DecodeRunner().Run(
                command,
                output,
                error,
                TestContext.Current.CancellationToken);

            AssertEqual(0, exitCode);
            AssertContains(output.ToString(), $"usage: {spec.Aliases[0]}");
            AssertFalse(output.ToString().Contains($"usage: decode.py {spec.Name}", StringComparison.Ordinal));
            AssertContains(output.ToString(), "-h, --help");
            AssertContains(output.ToString(), "infile");
            AssertContains(output.ToString(), "outfile");
            if (spec.Name == "vhs")
            {
                AssertFalse(output.ToString().Contains("--approx-provider", StringComparison.Ordinal));
            }
            string standaloneHelp = output.ToString();
            if (spec.Name == "hifi")
            {
                AssertContains(standaloneHelp, "--betamax");
                standaloneHelp = standaloneHelp[..standaloneHelp.IndexOf("NTSC Betamax HiFi options:", StringComparison.Ordinal)];
            }
            AssertEqual(standaloneHashes[spec.Name], Utf8LfSha256(standaloneHelp));
            AssertEqual(string.Empty, error.ToString());
        }

        ParsedCommand facade = new CommandLineParser().Parse(spec, ["--help"], "decode.py");
        var facadeOutput = new StringWriter();
        AssertEqual(0, new DecodeRunner().Run(
            facade,
            facadeOutput,
            TextWriter.Null,
            TestContext.Current.CancellationToken));
        AssertContains(facadeOutput.ToString(), "usage: decode.py ");
        AssertFalse(facadeOutput.ToString().Contains($"usage: decode.py {spec.Name}", StringComparison.Ordinal));
        if (spec.Name == "vhs")
        {
            AssertFalse(facadeOutput.ToString().Contains("--approx-provider", StringComparison.Ordinal));
        }
        string facadeHelp = facadeOutput.ToString();
        if (spec.Name == "hifi")
        {
            AssertContains(facadeHelp, "--beta-reference-offset");
            facadeHelp = facadeHelp[..facadeHelp.IndexOf("NTSC Betamax HiFi options:", StringComparison.Ordinal)];
        }
        AssertEqual(facadeHashes[spec.Name], Utf8LfSha256(facadeHelp));
    }

    AssertEqual("vhs-decode", DecodeDispatcher.InvocationProgramName("C:\\tools\\vhs-decode.exe"));
    AssertEqual("decode.py", DecodeDispatcher.InvocationProgramName("C:\\tools\\decode.exe"));
}

[Fact(DisplayName = "vhs parser applies defaults and aliases")]
public void VhsParserAppliesDefaultsAndAliases()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, ["--tf", "betamax", "--ts", "SLP", "-f", "8fsc", "-t", "2", "input.u8", "outbase"]);
    AssertEqual("BETAMAX", command.Get<string>("tape_format"));
    AssertEqual("slp", command.Get<string>("tape_speed"));
    AssertClose(8.0 * (315.0e6 / 88.0) / 1.0e6, command.Get<double>("inputfreq"), 1e-12);
    AssertEqual(2, command.Get<int>("threads"));
    AssertEqual("input.u8", command.InputFile);
    AssertEqual("outbase", command.OutputBase);
    AssertEqual("NTSC", VideoSystemSelector.Select(command));
}

[Fact(DisplayName = "vhs parser handles optional ire0_adjust normalization")]
public void VhsParserHandlesIre0Adjust()
{
    ParsedCommand flagOnly = Parse(CliSpecs.Vhs, ["--ire0_adjust", "in", "out"]);
    AssertEqual("backporch", flagOnly.Get<string>("ire0_adjust"));
    AssertEqual("in", flagOnly.InputFile);

    ParsedCommand explicitValue = Parse(CliSpecs.Vhs, ["--ire0_adjust", "hsync,backporch", "in", "out"]);
    AssertEqual("hsync,backporch", explicitValue.Get<string>("ire0_adjust"));
    AssertEqual("in", explicitValue.InputFile);
}

[Fact(DisplayName = "vhs parser keeps invalid ire0_adjust follower positional")]
public void VhsParserKeepsInvalidIre0FollowerPositional()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, ["--ire0_adjust", "capture.ldf", "out"]);
    AssertEqual("backporch", command.Get<string>("ire0_adjust"));
    AssertEqual("capture.ldf", command.InputFile);
    AssertEqual("out", command.OutputBase);
}

[Fact(DisplayName = "vhs system selection rejects incompatible flags")]
public void VhsSystemSelectionRejectsConflicts()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, ["--pal", "--ntsc"]);
    AssertThrows<ArgumentException>(() => VideoSystemSelector.Select(command));

    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        File.WriteAllBytes(inputPath, [0]);
        var cases = new (DecodeCommandSpec Spec, string[] Options, string Message)[]
        {
            (CliSpecs.Vhs, ["--pal", "--ntsc"], "ERROR: Can only be PAL or NTSC"),
            (CliSpecs.Vhs, ["--palm", "--pal"], "ERROR: Can only be PAL-M or PAL"),
            (CliSpecs.Vhs, ["--palm", "--ntsc"], "ERROR: Can only be PAL-M or NTSC"),
            (CliSpecs.Cvbs, ["--pal", "--ntsc"], "ERROR: Can only be PAL or NTSC"),
            (CliSpecs.LaserDisc, ["--PAL", "--NTSC"], "ERROR: Can only be PAL or NTSC"),
            (CliSpecs.LaserDisc, ["--PAL", "--AC3"], "ERROR: AC3 audio decoding is only supported for NTSC")
        };

        for (int i = 0; i < cases.Length; i++)
        {
            (DecodeCommandSpec spec, string[] options, string message) = cases[i];
            ParsedCommand conflict = Parse(spec, [.. options, inputPath, Path.Combine(tempDirectory, $"out-{i}")]);
            var output = new StringWriter();
            var error = new StringWriter();
            AssertEqual(1, new DecodeRunner().Run(
                conflict,
                output,
                error,
                TestContext.Current.CancellationToken));
            AssertEqual(message + Environment.NewLine, output.ToString());
            AssertEqual(string.Empty, error.ToString());
        }
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "CVBS runner preserves v0.4.0 unsupported-system failures")]
public void CvbsRunnerPreservesReleaseUnsupportedSystemFailures()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.s16");
        File.WriteAllBytes(inputPath, [0, 0]);
        foreach (string system in new[] { "PAL_M", "PALM", "MESECAM", "405", "819", "NLINHA" })
        {
            ParsedCommand command = Parse(CliSpecs.Cvbs, [
                "--system",
                system,
                "--length",
                "0",
                inputPath,
                Path.Combine(tempDirectory, "out-" + system)
            ]);
            var output = new StringWriter();
            var error = new StringWriter();

            AssertEqual(1, new DecodeRunner().Run(
                command,
                output,
                error,
                TestContext.Current.CancellationToken));
            AssertEqual(string.Empty, output.ToString());
            string normalized = system == "PALM" ? "PAL_M" : system;
            AssertEqual($"('Unknown video system!', '{normalized}')" + Environment.NewLine, error.ToString());
        }
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "cvbs parser handles agc options")]
public void CvbsParserHandlesAgcOptions()
{
    ParsedCommand command = Parse(CliSpecs.Cvbs, ["--clamp_agc", "--agc_speed", "0.25", "--right_hand_hsync", "in", "out"]);
    AssertTrue(command.Get<bool>("clamp_agc"));
    AssertTrue(command.Get<bool>("rhs_hsync"));
    AssertClose(0.25, command.Get<double>("agc_speed"), 1e-12);
}

[Fact(DisplayName = "CVBS runner preserves v0.4.0 chroma-trap constructor failure")]
public void CvbsRunnerPreservesReleaseChromaTrapConstructorFailure()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.s16");
        string outputBase = Path.Combine(tempDirectory, "capture");
        File.WriteAllBytes(inputPath, [0, 0]);
        var output = new StringWriter();
        var error = new StringWriter();

        AssertEqual(1, new DecodeRunner().Run(
            Parse(CliSpecs.Cvbs, [
                "--pal",
                "--chroma_trap",
                inputPath,
                outputBase
            ]),
            output,
            error,
            TestContext.Current.CancellationToken));

        AssertEqual(string.Empty, output.ToString());
        AssertEqual(
            "ChromaSepClass.__init__() missing 1 required positional argument: 'logger'"
            + Environment.NewLine,
            error.ToString());
        AssertTrue(File.Exists(outputBase + ".log"));
        AssertEqual(0L, new FileInfo(outputBase + ".log").Length);
        AssertFalse(File.Exists(outputBase + ".tbc"));
        AssertFalse(File.Exists(outputBase + ".tbc.json"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "ld parser handles audio and filter options")]
public void LdParserHandlesAudioAndFilterOptions()
{
    ParsedCommand command = Parse(CliSpecs.LaserDisc, ["--AC3", "--ntsc_audio_rate", "--video_lpf", "6.5MHz", "in.ldf", "out"]);
    AssertTrue(command.Get<bool>("AC3"));
    AssertTrue(command.Get<bool>("ntsc_audio_rate"));
    AssertClose(6.5, command.Get<double>("vlpf"), 1e-12);
    AssertEqual("in.ldf", command.InputFile);
}

[Fact(DisplayName = "ld parser allows version without positionals")]
public void LdParserAllowsVersionWithoutPositionals()
{
    ParsedCommand command = Parse(CliSpecs.LaserDisc, ["--unknown-before-version", "--version", "ignored"]);
    AssertTrue(command.Get<bool>("version"));
    AssertEqual(0, command.Positionals.Count);
    var output = new StringWriter();
    AssertEqual(0, new DecodeRunner().Run(
        command,
        output,
        TextWriter.Null,
        TestContext.Current.CancellationToken));
    AssertEqual(DecodeVersionInfo.Version + Environment.NewLine, output.ToString());
}

[Fact(DisplayName = "decode version info parses upstream git formats")]
public void DecodeVersionInfoParsesUpstreamGitFormats()
{
    AssertEqual(("main", "abcdef"), DecodeVersionInfo.ExtractGitVersionParts("main:abcdef:extra"));
    AssertEqual(("feature", "1234567"), DecodeVersionInfo.ExtractGitVersionParts("feature/1234567"));
    AssertEqual(("release", "beefcafe"), DecodeVersionInfo.ExtractGitVersionParts("1.2.3+git.beefcafe.dirty"));
    AssertEqual(("vhs_decode", "g4315520"), DecodeVersionInfo.ExtractGitVersionParts(DecodeVersionInfo.Version));
}

[Fact(DisplayName = "decode version OS info matches Python platform shape")]
public void DecodeVersionOsInfoMatchesPythonPlatformShape()
{
    string osInfo = DecodeVersionInfo.OsInfo();
    string[] parts = osInfo.Split(':', 3);
    AssertEqual(3, parts.Length);
    AssertTrue(parts.All(part => !string.IsNullOrWhiteSpace(part)));
    if (OperatingSystem.IsWindows())
    {
        System.Version version = Environment.OSVersion.Version;
        AssertEqual("Windows", parts[0]);
        AssertEqual(version.Build >= 22_000 ? "11" : "10", parts[1]);
        AssertEqual($"{version.Major}.{version.Minor}.{version.Build}", parts[2]);
    }
}

[Fact(DisplayName = "decode session logs match upstream entry points")]
public void DecodeSessionLogsMatchUpstreamEntryPoints()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        using DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "input.u8",
            Path.Combine(tempDirectory, "vhs")
        ]));
        string vhsLog = File.ReadAllText(DecodeSessionLogWriter.Write(vhs));
        AssertContains(vhsLog, " - lddecode - DEBUG - Sys Parameters:");
        AssertContains(vhsLog, "Sys Parameters: " + Environment.NewLine + "{");
        AssertContains(vhsLog, "RF Parameters: " + Environment.NewLine + "{");
        AssertContains(vhsLog, Environment.NewLine + "    \"");
        AssertEqual(2, vhsLog.Split("\"hz_ire\":", StringSplitOptions.None).Length - 1);
        AssertEqual(2, vhsLog.Split("\"ire0\":", StringSplitOptions.None).Length - 1);
        AssertEqual(2, vhsLog.Split("\"vsync_ire\":", StringSplitOptions.None).Length - 1);
        AssertEqual(1, vhsLog.Split("\"track_ire0_offset\":", StringSplitOptions.None).Length - 1);
        AssertContains(
            vhsLog,
            "\"track_ire0_offset\": ["
                + Environment.NewLine
                + "        0,"
                + Environment.NewLine
                + "        0"
                + Environment.NewLine
                + "    ]");
        string[] sortedSysKeys = vhs.Parameters.SysParams.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        AssertTrue(vhsLog.IndexOf("\"" + sortedSysKeys[0] + "\"", StringComparison.Ordinal)
            < vhsLog.IndexOf("\"" + sortedSysKeys[1] + "\"", StringComparison.Ordinal));

        using DecodeSession ld = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
            "--NTSC",
            "input.s16",
            Path.Combine(tempDirectory, "ld")
        ]), blockLength: 4096);
        string ldLog = File.ReadAllText(DecodeSessionLogWriter.Write(ld));
        AssertContains(ldLog, " - lddecode - DEBUG - ld-decode version vhs_decode:g4315520");
        AssertFalse(ldLog.Contains("Sys Parameters", StringComparison.Ordinal));
        AssertFalse(ldLog.Contains("RF Parameters", StringComparison.Ordinal));

        using DecodeSession cvbs = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "input.s16",
            Path.Combine(tempDirectory, "cvbs")
        ]), blockLength: 4096);
        string cvbsLogPath = DecodeSessionLogWriter.Write(cvbs);
        AssertEqual(string.Empty, File.ReadAllText(cvbsLogPath));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "decode session factory creates VHS raw sessions")]
public void DecodeSessionFactoryCreatesVhsRawSessions()
{
    ParsedCommand command = Parse(CliSpecs.Vhs, ["--pal", "--tf", "svhs", "input.u8", "outbase"]);
    DecodeSession session = DecodeSessionFactory.Create(command);
    AssertEqual("vhs", session.Spec.Name);
    AssertEqual("PAL", session.System);
    AssertEqual("SVHS", session.Parameters.TapeFormat);
    AssertEqual(32 * 1024, session.BlockLength);
    AssertEqual(1024, session.BlockCut);
    AssertEqual(1024, session.BlockCutEnd);
    AssertEqual(30 * 1024, session.StreamDecoder.BlockStride);
    AssertClose(40_000_000.0, session.DecodeSampleRateHz, 1e-12);
    AssertClose(0.18, session.DropoutOptions.ThresholdFraction, 1e-12);
    AssertEqual(TbcDropoutDetectionMode.TapeEnvelope, session.DropoutOptions.Mode);
    AssertTrue(session.HSyncRefineOptions.Enabled);
    AssertTrue(session.HSyncRefineOptions.UseRightHSync);
    AssertTrue(session.SyncDetectionOptions.DetectLevels);
    AssertEqual(3, session.SyncDetectionOptions.LevelDetectDivisor);
    AssertFalse(session.SyncDetectionOptions.UseSavedLevels);
    AssertFalse(session.SyncDetectionOptions.UseFallbackVSync);
    AssertFalse(session.SyncDetectionOptions.RelaxedLine0);
    AssertFalse(session.FilterOptions.LdClipDemodForVideo);
    var defaultVhsLoader = (FfmpegStreamSampleLoader)session.Loader;
    AssertStringSequence(["-f", "u8"], defaultVhsLoader.InputArguments.ToArray());
    AssertEqual(0, defaultVhsLoader.OutputArguments.Count);
    AssertEqual(32 * 1024, session.Filters.Video.Length);
    var vhsSyncAnalyzer = (SyncAnalyzer)PrivateFieldValue(session.TbcFieldDecoder, "_syncAnalyzer")!;
    AssertClose(0.7, vhsSyncAnalyzer.HSyncToleranceUs, 1e-12);
    AssertClose(0.9, vhsSyncAnalyzer.EqualizingToleranceUs, 1e-12);
    AssertType<VsyncSerrationDetector>(session.TbcFieldDecoder.FieldSynchronizer.SerrationDetector!);

    DecodeSession savedLevels = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--use_saved_levels", "input.u8", "outbase"]));
    AssertTrue(savedLevels.SyncDetectionOptions.UseSavedLevels);
    AssertFalse(savedLevels.SyncDetectionOptions.ClampDcOffset);

    DecodeSession fallbackVsync = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--fallback_vsync", "--relaxed_line0", "input.u8", "outbase"]));
    AssertTrue(fallbackVsync.SyncDetectionOptions.UseFallbackVSync);
    AssertTrue(fallbackVsync.SyncDetectionOptions.RelaxedLine0);

    DecodeSession clampDcOffset = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--clamp", "input.u8", "outbase"]));
    AssertTrue(clampDcOffset.SyncDetectionOptions.ClampDcOffset);

    DecodeSession noClampDcOffset = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--noclamp", "input.u8", "outbase"]));
    AssertFalse(noClampDcOffset.SyncDetectionOptions.ClampDcOffset);

    DecodeSession noHSyncRefine = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--skip_hsync_refine", "input.u8", "outbase"]));
    AssertFalse(noHSyncRefine.HSyncRefineOptions.Enabled);
    AssertFalse(noHSyncRefine.HSyncRefineOptions.UseRightHSync);

    DecodeSession noRightHSync = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--disable_right_hsync", "input.u8", "outbase"]));
    AssertTrue(noRightHSync.HSyncRefineOptions.Enabled);
    AssertFalse(noRightHSync.HSyncRefineOptions.UseRightHSync);

    ParsedCommand resampling = Parse(CliSpecs.Vhs, ["-f", "8fsc", "input.u8", "outbase"]);
    DecodeSession resampledSession = DecodeSessionFactory.Create(resampling);
    AssertClose(40_000_000.0, resampledSession.DecodeSampleRateHz, 1e-12);
    AssertType<FfmpegStreamSampleLoader>(resampledSession.Loader);

    ParsedCommand noResample = Parse(CliSpecs.Vhs, ["-f", "8fsc", "--no_resample", "--level_detect_divisor", "10", "input.u8", "outbase"]);
    DecodeSession nativeRateSession = DecodeSessionFactory.Create(noResample);
    AssertClose(FrequencyParser.ParseMHz("8fsc") * 1_000_000.0, nativeRateSession.DecodeSampleRateHz, 1e-6);
    AssertType<UInt8SampleLoader>(nativeRateSession.Loader);
    AssertClose(0.35, nativeRateSession.DropoutOptions.ThresholdFraction, 1e-12);
    AssertEqual(7, nativeRateSession.SyncDetectionOptions.LevelDetectDivisor);

    DecodeSession nativeLds = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["capture.lds", "outbase"]));
    AssertType<PackedDdD4To40SampleLoader>(nativeLds.Loader);
    DecodeSession directS16 = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["capture.s16", "outbase"]));
    AssertType<Int16SampleLoader>(directS16.Loader);
    DecodeSession nativeLdf = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["capture.ldf", "outbase"]));
    AssertType<FfmpegPcm16SampleLoader>(nativeLdf.Loader);
    DecodeSession streamedWave = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["capture.wav", "outbase"]));
    AssertType<FfmpegStreamSampleLoader>(streamedWave.Loader);
    DecodeSession nativeWave = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--no_resample", "capture.wav", "outbase"]));
    AssertType<FfmpegPcm16SampleLoader>(nativeWave.Loader);
    AssertThrows<NotSupportedException>(() => DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["capture.r30", "outbase"])));
    DecodeSession nativeR30 = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--no_resample", "capture.r30", "outbase"]));
    AssertType<Packed3To32SampleLoader>(nativeR30.Loader);

    DecodeSession cxadcResampled = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--cxadc", "input.u8", "outbase"]));
    AssertClose(40_000_000.0, cxadcResampled.DecodeSampleRateHz, 1e-12);
    AssertClose(0.18, cxadcResampled.DropoutOptions.ThresholdFraction, 1e-12);

    DecodeSession cxadcNative = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--cxadc", "--no_resample", "input.u8", "outbase"]));
    AssertClose(FrequencyParser.CxAdcMHz * 1_000_000.0, cxadcNative.DecodeSampleRateHz, 1e-6);
    AssertClose(0.35, cxadcNative.DropoutOptions.ThresholdFraction, 1e-12);

    DecodeSession invalidDivisor = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--level_detect_divisor", "11", "input.u8", "outbase"]));
    AssertEqual(1, invalidDivisor.SyncDetectionOptions.LevelDetectDivisor);

    DecodeSession cvbsDefault = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["input.u8", "outbase"]));
    var cvbsDefaultLoader = (FfmpegStreamSampleLoader)cvbsDefault.Loader;
    AssertStringSequence(["-f", "u8"], cvbsDefaultLoader.InputArguments.ToArray());
    AssertEqual(0, cvbsDefaultLoader.OutputArguments.Count);
    AssertTrue(cvbsDefault.HSyncRefineOptions.Enabled);
    AssertFalse(cvbsDefault.HSyncRefineOptions.UseRightHSync);
    AssertFalse(cvbsDefault.SyncDetectionOptions.DetectLevels);
    AssertTrue(cvbsDefault.SyncDetectionOptions.CvbsAutoSync);
    AssertEqual(TbcDropoutDetectionMode.Disabled, cvbsDefault.DropoutOptions.Mode);
    AssertTrue(cvbsDefault.TbcFieldDecoder.FieldSynchronizer.SerrationDetector is null);

    DecodeSession cvbsNoAutoSync = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--no_auto_sync", "input.u8", "outbase"]));
    AssertFalse(cvbsNoAutoSync.SyncDetectionOptions.CvbsAutoSync);

    DecodeSession cvbsNoHSyncRefine = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--skip_hsync_refine", "input.u8", "outbase"]));
    AssertTrue(cvbsNoHSyncRefine.HSyncRefineOptions.Enabled);
    AssertFalse(cvbsNoHSyncRefine.HSyncRefineOptions.UseRightHSync);
    DecodeSession cvbsRightHSync = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["--right_hand_hsync", "input.u8", "outbase"]));
    AssertTrue(cvbsRightHSync.HSyncRefineOptions.Enabled);
    AssertTrue(cvbsRightHSync.HSyncRefineOptions.UseRightHSync);

    DecodeSession cvbsResampled = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["-f", "8fsc", "input.u8", "outbase"]));
    AssertClose(40_000_000.0, cvbsResampled.DecodeSampleRateHz, 1e-12);
    var cvbsResampledLoader = (FfmpegStreamSampleLoader)cvbsResampled.Loader;
    AssertStringSequence(["-f", "u8"], cvbsResampledLoader.InputArguments.ToArray());
    AssertEqual("-filter:a", cvbsResampledLoader.OutputArguments[0]);
    AssertContains(cvbsResampledLoader.OutputArguments[1], "asetrate=28636363.636363");
    AssertContains(cvbsResampledLoader.OutputArguments[1], "aresample=40000000");
    AssertThrows<NotSupportedException>(() => DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, ["input.lds", "outbase"])));

    DecodeSession laserDisc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]));
    AssertEqual(TbcDropoutDetectionMode.LaserDiscDemod, laserDisc.DropoutOptions.Mode);
    AssertTrue(laserDisc.TbcFieldDecoder.FieldSynchronizer.SerrationDetector is null);
}

[Fact(DisplayName = "decode session factory applies common notch options")]
public void DecodeSessionFactoryAppliesCommonNotchOptions()
{
    DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--notch",
        "2.5MHz",
        "--notch_q",
        "20",
        "input.u8",
        "out"
    ]), blockLength: 4096);

    DecodeSession vhsWithoutNotch = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "input.u8",
        "out"
    ]), blockLength: 4096);

    AssertClose(2_500_000.0, vhs.FilterOptions.VideoNotchHz!.Value, 1e-9);
    AssertClose(20.0, vhs.FilterOptions.VideoNotchQ, 1e-12);
    AssertTrue(vhs.Filters.RfVideoMagnitude[256] < vhsWithoutNotch.Filters.RfVideoMagnitude[256] * 1e-6);
    AssertClose(vhsWithoutNotch.Filters.VideoMagnitude[256], vhs.Filters.VideoMagnitude[256], 1e-12);
    AssertClose(vhsWithoutNotch.Filters.VideoLowPass05Magnitude[256], vhs.Filters.VideoLowPass05Magnitude[256], 1e-12);

    DecodeSession cvbs = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--notch",
        "2.5MHz",
        "--notch_q",
        "15",
        "input.u8",
        "out"
    ]), blockLength: 4096);
    DecodeSession cvbsWithoutNotch = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "input.u8",
        "out"
    ]), blockLength: 4096);

    AssertClose(2_500_000.0, cvbs.FilterOptions.VideoNotchHz!.Value, 1e-9);
    AssertClose(15.0, cvbs.FilterOptions.VideoNotchQ, 1e-12);
    AssertClose(cvbsWithoutNotch.Filters.VideoMagnitude[256], cvbs.Filters.VideoMagnitude[256], 1e-12);
}

[Fact(DisplayName = "decode session factory applies VHS FM audio notch options")]
public void DecodeSessionFactoryAppliesVhsFmAudioNotchOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "input.u8",
        "out"
    ]), blockLength: 20_000);

    DecodeSession explicitNotch = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--fm_audio_notch",
        "12",
        "input.u8",
        "out"
    ]), blockLength: 20_000);

    DecodeSession flagOnly = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "input.u8",
        "out",
        "--fm_audio_notch"
    ]), blockLength: 20_000);

    DecodeSession hi8Default = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--tf",
        "HI8",
        "input.u8",
        "out"
    ]), blockLength: 20_000);

    DecodeSession hi8Fractional = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--tf",
        "HI8",
        "--fm_audio_notch",
        "0.5",
        "input.u8",
        "out"
    ]), blockLength: 20_000);

    int leftBin = FrequencyBin(JsonDouble(explicitNotch.Parameters.RfParams, "fm_audio_channel_0_freq"), explicitNotch.DecodeSampleRateHz, explicitNotch.BlockLength);
    int rightBin = FrequencyBin(JsonDouble(explicitNotch.Parameters.RfParams, "fm_audio_channel_1_freq"), explicitNotch.DecodeSampleRateHz, explicitNotch.BlockLength);

    AssertClose(0.0, plain.FilterOptions.FmAudioNotchQ, 1e-12);
    AssertClose(12.0, explicitNotch.FilterOptions.FmAudioNotchQ, 1e-12);
    AssertClose(10.0, flagOnly.FilterOptions.FmAudioNotchQ, 1e-12);
    AssertTrue(explicitNotch.Filters.RfVideoMagnitude[leftBin] < plain.Filters.RfVideoMagnitude[leftBin] * 1e-6);
    AssertTrue(explicitNotch.Filters.RfVideoMagnitude[rightBin] < plain.Filters.RfVideoMagnitude[rightBin] * 1e-6);
    AssertTrue(flagOnly.Filters.RfVideoMagnitude[leftBin] < plain.Filters.RfVideoMagnitude[leftBin] * 1e-6);

    int hi8LeftBin = FrequencyBin(JsonDouble(hi8Default.Parameters.RfParams, "fm_audio_channel_0_freq"), hi8Default.DecodeSampleRateHz, hi8Default.BlockLength);
    AssertClose(1.0, hi8Default.FilterOptions.FmAudioNotchQ, 1e-12);
    AssertClose(0.5, hi8Fractional.FilterOptions.FmAudioNotchQ, 1e-12);
    AssertTrue(hi8Default.Filters.RfVideoMagnitude[hi8LeftBin] < hi8Fractional.Filters.RfVideoMagnitude[hi8LeftBin] * 1e-6);
}

[Fact(DisplayName = "decode session factory applies VHS high boost options")]
public void DecodeSessionFactoryAppliesVhsHighBoostOptions()
{
    DecodeSession plainVhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "input.u8",
        "out"
    ]));

    DecodeSession explicitBoost = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--high_boost",
        "2.5",
        "input.u8",
        "out"
    ]));

    DecodeSession catalogBoost = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--tf",
        "UMATIC",
        "--ts",
        "vp",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plainVhs.FilterOptions.RfHighBoost);
    AssertClose(2.5, explicitBoost.FilterOptions.RfHighBoost!.Multiplier, 1e-12);
    AssertClose(JsonDouble(explicitBoost.Parameters.RfParams, "boost_bpf_low"), explicitBoost.FilterOptions.RfHighBoost.LowHz, 1e-12);
    AssertClose(JsonDouble(explicitBoost.Parameters.RfParams, "boost_bpf_high"), explicitBoost.FilterOptions.RfHighBoost.HighHz, 1e-12);
    AssertClose(1.0, catalogBoost.FilterOptions.RfHighBoost!.Multiplier, 1e-12);
    AssertClose(JsonDouble(catalogBoost.Parameters.RfParams, "boost_bpf_low"), catalogBoost.FilterOptions.RfHighBoost.LowHz, 1e-12);
    AssertClose(JsonDouble(catalogBoost.Parameters.RfParams, "boost_bpf_high"), catalogBoost.FilterOptions.RfHighBoost.HighHz, 1e-12);
}

[Fact(DisplayName = "decode session factory applies diff demod repair options")]
public void DecodeSessionFactoryAppliesDiffDemodRepairOptions()
{
    DecodeSession enabled = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "input.u8",
        "out"
    ]));

    DecodeSession disabled = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--no_diff_demod",
        "input.u8",
        "out"
    ]));

    double expected = (JsonDouble(enabled.Parameters.SysParams, "ire0")
        + (JsonDouble(enabled.Parameters.SysParams, "hz_ire") * 100.0)) * 2.0;
    AssertClose(expected, enabled.FilterOptions.DiffDemodRepair!.MaxValue, 1e-6);
    AssertEqual(null, disabled.FilterOptions.DiffDemodRepair);
    AssertEqual(RfFmDemodulatorMode.VhsRustApproximation, enabled.FilterOptions.FmDemodulatorMode);
    AssertEqual(RfFmDemodulatorMode.VhsRustApproximation, disabled.FilterOptions.FmDemodulatorMode);
}

[Fact(DisplayName = "decode session factory applies Betamax fsc notch")]
public void DecodeSessionFactoryAppliesBetamaxFscNotch()
{
    DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]), blockLength: 7040);

    DecodeSession betamax = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--tf",
        "BETAMAX",
        "input.u8",
        "out"
    ]), blockLength: 7040);

    double fscHz = JsonDouble(betamax.Parameters.SysParams, "fsc_mhz") * 1_000_000.0;
    int fscBin = FrequencyBin(fscHz, betamax.DecodeSampleRateHz, betamax.BlockLength);
    AssertEqual(null, vhs.FilterOptions.BetamaxFscNotchHz);
    AssertClose(fscHz, betamax.FilterOptions.BetamaxFscNotchHz!.Value, 1e-6);
    DecodeFilterSet betamaxWithoutPostNotch = DecodeFilterSetBuilder.BuildBasic(
        betamax.Parameters,
        betamax.DecodeSampleRateHz,
        betamax.BlockLength,
        betamax.FilterOptions with { BetamaxFscNotchHz = null });
    AssertClose(betamaxWithoutPostNotch.VideoMagnitude[fscBin], betamax.Filters.VideoMagnitude[fscBin], 1e-12);
    AssertTrue(betamax.Filters.VideoLowPass05Magnitude[fscBin] > 0.0);
}

[Fact(DisplayName = "decode session factory applies chroma trap options")]
public void DecodeSessionFactoryAppliesChromaTrapOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));

    DecodeSession vhsTrap = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--chroma_trap",
        "input.u8",
        "out"
    ]));

    DecodeSession cvbsTrap = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--pal",
        "--chroma_trap",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plain.FilterOptions.ChromaTrap);
    AssertClose(JsonDouble(vhsTrap.Parameters.SysParams, "fsc_mhz") * 1_000_000.0, vhsTrap.FilterOptions.ChromaTrap!.FscHz, 1e-6);
    AssertClose(JsonDouble(cvbsTrap.Parameters.SysParams, "fsc_mhz") * 1_000_000.0, cvbsTrap.FilterOptions.ChromaTrap!.FscHz, 1e-6);
}

[Fact(DisplayName = "decode session factory applies chroma options")]
public void DecodeSessionFactoryAppliesChromaOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--ntsc",
        "input.u8",
        "out"
    ]));

    ChromaDecodeOptions plainChroma = plain.ChromaOptions!;
    AssertTrue(plainChroma.IsColorUnder);
    AssertTrue(plainChroma.WriteChroma);
    AssertFalse(plainChroma.SkipChroma);
    AssertFalse(plainChroma.UseChromaAfc);
    AssertFalse(plainChroma.DisableComb);
    AssertFalse(plainChroma.ChromaDeemphasisFilter);
    AssertFalse(plainChroma.ChromaAudioNotch);
    AssertEqual(5, plainChroma.ChromaOffsetSamples);
    AssertFalse(plainChroma.UseOldRawChromaOutput);
    AssertTrue(plain.TbcFieldDecoder.HasChromaOutput);
    AssertTrue(plain.TbcFieldDecoder.ChromaFieldOptions!.FinalFilter is not null);
    AssertTrue(plain.TbcFieldDecoder.ChromaFieldOptions.FinalSosFilter is not null);
    JsonElement colorBurstUs = plain.Parameters.SysParams.GetProperty("colorBurstUS");
    double outputSamplesPerUsec = JsonDouble(plain.Parameters.SysParams, "outfreq");
    AssertEqual(
        (int)Math.Floor(colorBurstUs[0].GetDouble() * outputSamplesPerUsec) - 5,
        plain.TbcFieldDecoder.ChromaFieldOptions.BurstStart);
    AssertEqual(
        (int)Math.Ceiling(colorBurstUs[1].GetDouble() * outputSamplesPerUsec) + 10,
        plain.TbcFieldDecoder.ChromaFieldOptions.BurstEnd);
    AssertFalse(plain.TbcFieldDecoder.ChromaFieldOptions.BurstStart == plain.TbcFrameSpec.ColourBurstStart - 5);
    AssertFalse(plain.TbcFieldDecoder.ChromaFieldOptions.BurstEnd == plain.TbcFrameSpec.ColourBurstEnd + 10);

    DecodeSession oldRawChroma = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--orc",
        "input.u8",
        "out"
    ]));
    AssertTrue(oldRawChroma.ChromaOptions!.UseOldRawChromaOutput);

    DecodeSession typeC = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--tf",
        "TYPEC",
        "input.u8",
        "out"
    ]));
    AssertFalse(typeC.ChromaOptions!.IsColorUnder);
    AssertFalse(typeC.ChromaOptions.WriteChroma);
    AssertFalse(typeC.TbcFieldDecoder.HasChromaOutput);

    DecodeSession skipped = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--skip_chroma",
        "input.u8",
        "out"
    ]));
    AssertTrue(skipped.ChromaOptions!.SkipChroma);
    AssertFalse(skipped.ChromaOptions.WriteChroma);

    DecodeSession rawTbc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--export_raw_tbc",
        "input.u8",
        "out"
    ]));
    AssertFalse(rawTbc.ChromaOptions!.WriteChroma);
    AssertFalse(rawTbc.TbcFieldDecoder.HasChromaOutput);

    DecodeSession betamaxPal = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--tf",
        "BETAMAX",
        "input.u8",
        "out"
    ]));
    AssertTrue(betamaxPal.ChromaOptions!.UseChromaAfc);

    DecodeSession betamaxNtsc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--ntsc",
        "--tf",
        "BETAMAX",
        "input.u8",
        "out"
    ]));
    AssertFalse(betamaxNtsc.ChromaOptions!.UseChromaAfc);

    DecodeSession explicitAfc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--chroma_AFC",
        "input.u8",
        "out"
    ]));
    AssertTrue(explicitAfc.ChromaOptions!.UseChromaAfc);
    AssertTrue(explicitAfc.FilterOptions.UseChromaAfc);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions!.ChromaPreFilter is not null);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaPreSosFilter is not null);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaPreFilterMoveSamples > 0);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcTrackCarrier);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcLineFrequencyHz > 0);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcFineTuneStepHz > 0);
    ChromaAfcMeasurementFilterSet afcMeasurementFilters = explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcMeasurementFilters
        ?? throw new Exception("Expected chroma AFC measurement filters.");
    AssertTrue(afcMeasurementFilters.HighPass.Length > 0);
    AssertTrue(afcMeasurementFilters.LowPass.Length > 0);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcPreFilterLowHz > 0.0);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcPreFilterUpperRatio > 1.0);
    AssertTrue(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcPreFilterOrder > 0);
    AssertClose(
        explicitAfc.DecodeSampleRateHz,
        explicitAfc.TbcFieldDecoder.ChromaFieldOptions.ChromaAfcDecodeSampleRateHz,
        1e-6);
    AssertFalse(explicitAfc.TbcFieldDecoder.ChromaFieldOptions.DisableBurstHsync);

    DecodeSession mesecam = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--system",
        "MESECAM",
        "input.u8",
        "out"
    ]));
    AssertTrue(mesecam.ChromaOptions!.DisableComb);

    DecodeSession hi8 = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--tf",
        "HI8",
        "input.u8",
        "out"
    ]));
    AssertTrue(hi8.ChromaOptions!.ChromaDeemphasisFilter);
    AssertTrue(hi8.ChromaOptions.ChromaAudioNotch);
    AssertTrue(hi8.ChromaOptions.WriteChroma);
    AssertTrue(hi8.TbcFieldDecoder.ChromaFieldOptions!.ChromaDeemphasisFilter is not null);
    AssertTrue(hi8.TbcFieldDecoder.ChromaFieldOptions.ChromaAudioNotchFilter is null);
    AssertTrue(plain.TbcFieldDecoder.ChromaFieldOptions.ChromaDeemphasisFilter is null);

    DecodeSession hi8Afc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--tf",
        "HI8",
        "--chroma_AFC",
        "input.u8",
        "out"
    ]));
    AssertTrue(hi8Afc.TbcFieldDecoder.ChromaFieldOptions!.ChromaAudioNotchFilter is not null);

    DecodeSession flags = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--detect_chroma_track_phase",
        "--enable_color_killer",
        "--disable_burst_hsync",
        "--disable_phase_correction",
        "--no_comb",
        "input.u8",
        "out"
    ]));
    AssertTrue(flags.ChromaOptions!.DetectChromaTrackPhase);
    AssertTrue(flags.ChromaOptions.EnableColorKiller);
    AssertTrue(flags.ChromaOptions.DisableBurstHsync);
    AssertTrue(flags.ChromaOptions.DisablePhaseCorrection);
    AssertTrue(flags.ChromaOptions.DisableComb);
    AssertTrue(flags.TbcFieldDecoder.ChromaFieldOptions!.DisableBurstHsync);
}

[Fact(DisplayName = "decode session factory applies sharpness options")]
public void DecodeSessionFactoryAppliesSharpnessOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));

    DecodeSession sharp = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--sharpness",
        "50",
        "input.u8",
        "out"
    ]));

    JsonElement lowBand = sharp.Parameters.RfParams.GetProperty("video_eq").GetProperty("loband");
    AssertEqual(null, plain.FilterOptions.SharpnessEq);
    AssertClose(0.5, sharp.FilterOptions.SharpnessEq!.Level, 1e-12);
    AssertClose(JsonDouble(lowBand, "corner"), sharp.FilterOptions.SharpnessEq.CornerHz, 1e-12);
    AssertClose(JsonDouble(lowBand, "transition"), sharp.FilterOptions.SharpnessEq.TransitionHz, 1e-12);
    AssertEqual(JsonInt(lowBand, "order_limit"), sharp.FilterOptions.SharpnessEq.OrderLimit);
}

[Fact(DisplayName = "decode session factory applies nonlinear deemphasis options")]
public void DecodeSessionFactoryAppliesNonlinearDeemphasisOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));

    DecodeSession nld = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--nld",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plain.FilterOptions.NonlinearDeemphasis);
    AssertClose(JsonDouble(nld.Parameters.RfParams, "nonlinear_highpass_freq"), nld.FilterOptions.NonlinearDeemphasis!.HighPassHz, 1e-12);
    AssertClose(JsonDouble(nld.Parameters.RfParams, "nonlinear_highpass_limit_l"), nld.FilterOptions.NonlinearDeemphasis.LimitLow, 1e-12);
    AssertClose(JsonDouble(nld.Parameters.RfParams, "nonlinear_highpass_limit_h"), nld.FilterOptions.NonlinearDeemphasis.LimitHigh, 1e-12);
    AssertEqual(1, nld.FilterOptions.NonlinearDeemphasis.Order);
}

[Fact(DisplayName = "decode session factory applies sub-deemphasis options")]
public void DecodeSessionFactoryAppliesSubDeemphasisOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--ts",
        "sp",
        "input.u8",
        "out"
    ]));

    DecodeSession explicitSub = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--sd",
        "input.u8",
        "out"
    ]));

    DecodeSession formatEnabled = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--ts",
        "lp",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plain.FilterOptions.SubDeemphasis);
    AssertClose(JsonDouble(explicitSub.Parameters.RfParams, "nonlinear_highpass_freq"), explicitSub.FilterOptions.SubDeemphasis!.HighPassHz, 1e-12);
    AssertClose(700_000.0, explicitSub.FilterOptions.SubDeemphasis.AmplitudeLowPassHz, 1e-12);
    double expectedScaling = explicitSub.Parameters.RfParams.TryGetProperty("nonlinear_exp_scaling", out JsonElement scaling)
        ? scaling.GetDouble()
        : 0.25;
    AssertClose(expectedScaling, explicitSub.FilterOptions.SubDeemphasis.ExponentialScaling, 1e-12);
    AssertTrue(formatEnabled.FilterOptions.SubDeemphasis is not null);
}

[Fact(DisplayName = "decode session factory applies y-comb options")]
public void DecodeSessionFactoryAppliesYCombOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));

    DecodeSession explicitComb = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--y_comb",
        "2.0",
        "input.u8",
        "out"
    ]));

    DecodeSession flagOnlyComb = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out",
        "--y_comb"
    ]));

    AssertClose(0.0, plain.TbcRenderer.YCombLimitHz, 1e-12);
    AssertClose(JsonDouble(explicitComb.Parameters.SysParams, "hz_ire") * 2.0, explicitComb.TbcRenderer.YCombLimitHz, 1e-12);
    AssertClose(JsonDouble(flagOnlyComb.Parameters.SysParams, "hz_ire") * 1.5, flagOnlyComb.TbcRenderer.YCombLimitHz, 1e-12);
}

[Fact(DisplayName = "decode session factory applies ire0 adjust options")]
public void DecodeSessionFactoryAppliesIre0AdjustOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));
    DecodeSession flagOnly = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--ire0_adjust",
        "input.u8",
        "out"
    ]));
    DecodeSession explicitPal = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--ire0_adjust",
        "hsync,backporch",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plain.TbcRenderer.Ire0Adjust);
    AssertTrue(flagOnly.TbcRenderer.Ire0Adjust!.BackPorch);
    AssertFalse(flagOnly.TbcRenderer.Ire0Adjust.HSync);
    AssertEqual(74, flagOnly.TbcRenderer.Ire0Adjust.BackPorchStart);
    AssertEqual(124, flagOnly.TbcRenderer.Ire0Adjust.BackPorchEnd);
    AssertTrue(explicitPal.TbcRenderer.Ire0Adjust!.BackPorch);
    AssertTrue(explicitPal.TbcRenderer.Ire0Adjust.HSync);
    AssertEqual(96, explicitPal.TbcRenderer.Ire0Adjust.BackPorchStart);
    AssertEqual(160, explicitPal.TbcRenderer.Ire0Adjust.BackPorchEnd);
}

[Fact(DisplayName = "decode session factory applies export raw TBC options")]
public void DecodeSessionFactoryAppliesExportRawTbcOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));
    DecodeSession raw = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--export_raw_tbc",
        "input.u8",
        "out"
    ]));

    AssertFalse(plain.FilterOptions.ExportRawTbc);
    AssertFalse(plain.TbcRenderer.ExportRawTbc);
    AssertTrue(raw.FilterOptions.ExportRawTbc);
    AssertTrue(raw.TbcRenderer.ExportRawTbc);
}

[Fact(DisplayName = "decode session factory applies track phase options")]
public void DecodeSessionFactoryAppliesTrackPhaseOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));
    DecodeSession tracked = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--pal",
        "--tf",
        "VHSHQ",
        "--track_phase",
        "1",
        "input.u8",
        "out"
    ]));
    DecodeSession secamIgnored = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--system",
        "MESECAM",
        "--track_phase",
        "2",
        "input.u8",
        "out"
    ]));

    AssertEqual(null, plain.TbcRenderer.TrackPhaseIre0Offset);
    AssertEqual(1, tracked.TbcRenderer.TrackPhaseIre0Offset!.TrackPhase);
    AssertClose(7812.5, tracked.TbcRenderer.TrackPhaseIre0Offset.Offset0Hz, 1e-12);
    AssertClose(0.0, tracked.TbcRenderer.TrackPhaseIre0Offset.Offset1Hz, 1e-12);
    AssertEqual<int?>(1, tracked.TbcFieldDecoder.ChromaFieldOptions!.InitialChromaRotationIndex);
    AssertEqual<int?>(1, tracked.TbcFieldDecoder.CaptureState().Chroma.ChromaRotationIndex);
    AssertEqual<int?>(null, plain.TbcFieldDecoder.ChromaFieldOptions!.InitialChromaRotationIndex);
    AssertEqual(null, secamIgnored.TbcRenderer.TrackPhaseIre0Offset);
    AssertThrows<ArgumentException>(() => DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--track_phase",
        "2",
        "input.u8",
        "out"
    ])));
}

[Fact(DisplayName = "decode session factory applies wow interpolation options")]
public void DecodeSessionFactoryAppliesWowInterpolationOptions()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "input.u8",
        "out"
    ]));
    DecodeSession vhsCubic = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--wow_interpolation_method",
        "cubic",
        "input.u8",
        "out"
    ]));
    DecodeSession cvbsQuadratic = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--wow_interpolation_method",
        "quadratic",
        "input.s16",
        "out"
    ]));
    DecodeSession ldCubic = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--wow_interpolation_method",
        "cubic",
        "input.s16",
        "out"
    ]));
    DecodeSession vhsSmoothing = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--wow_level_adjust_smoothing",
        "4",
        "input.u8",
        "out"
    ]));

    AssertEqual(TbcLineInterpolationMethod.Linear, plain.TbcRenderer.InterpolationMethod);
    AssertClose(JsonDouble(plain.Parameters.SysParams, "frame_lines") / 2.0, plain.TbcRenderer.WowLevelAdjustSmoothing, 1e-12);
    AssertEqual(TbcLineInterpolationMethod.Cubic, vhsCubic.TbcRenderer.InterpolationMethod);
    AssertEqual(TbcLineInterpolationMethod.Quadratic, cvbsQuadratic.TbcRenderer.InterpolationMethod);
    AssertClose(0.0, cvbsQuadratic.TbcRenderer.WowLevelAdjustSmoothing, 1e-12);
    AssertEqual(TbcLineInterpolationMethod.Cubic, ldCubic.TbcRenderer.InterpolationMethod);
    AssertClose(0.0, ldCubic.TbcRenderer.WowLevelAdjustSmoothing, 1e-12);
    AssertClose(4.0, vhsSmoothing.TbcRenderer.WowLevelAdjustSmoothing, 1e-12);
}

[Fact(DisplayName = "decode session factory applies field-order options")]
public void DecodeSessionFactoryAppliesFieldOrderOptions()
{
    DecodeSession explicitDrop = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--field_order_confidence",
        "125",
        "--field_order_action",
        "drop",
        "input.u8",
        "out"
    ]));

    AssertEqual(TbcFieldOrderAction.Drop, explicitDrop.FieldOrderOptions.Action);
    AssertEqual(100, explicitDrop.FieldOrderOptions.Confidence);
    AssertTrue(explicitDrop.FieldOrderOptions.AllowProgressiveFlip);

    DecodeSession negativeConfidence = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--field_order_confidence",
        "-10",
        "input.u8",
        "out"
    ]));
    AssertEqual(0, negativeConfidence.FieldOrderOptions.Confidence);

    DecodeSession typeC = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--tf",
        "TYPEC",
        "--field_order_action",
        "duplicate",
        "input.u8",
        "out"
    ]));

    AssertEqual(TbcFieldOrderAction.None, typeC.FieldOrderOptions.Action);
    AssertEqual(100, typeC.FieldOrderOptions.Confidence);
    AssertFalse(typeC.FieldOrderOptions.AllowProgressiveFlip);
}

[Fact(DisplayName = "decode session factory applies execution options")]
public void DecodeSessionFactoryAppliesExecutionOptions()
{
    DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--threads",
        "7",
        "--write_db",
        "--debug",
        "--debug_plot",
        "plot.json",
        "input.u8",
        "outbase"
    ]));

    AssertEqual(7, vhs.ExecutionOptions.RequestedThreads);
    AssertEqual(0, vhs.ExecutionOptions.WorkerThreads);
    AssertEqual(0, vhs.StreamDecoder.WorkerThreads);
    AssertEqual(0, vhs.StreamDecoder.PrefetchBlocks);
    AssertEqual(-1, vhs.ExecutionOptions.SeekFrame);
    AssertTrue(vhs.ExecutionOptions.WriteDebugData);
    AssertTrue(vhs.ExecutionOptions.Debug);
    AssertEqual("plot.json", vhs.ExecutionOptions.DebugPlotPath);
    AssertFalse(vhs.ExecutionOptions.IgnoreLeadOut);
    AssertFalse(vhs.ExecutionOptions.VerboseVits);
    AssertFalse(vhs.ExecutionOptions.UseProfiler);
    AssertFalse(vhs.ExecutionOptions.CxAdcCompatibilityMode);

    DecodeSession cvbs = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--threads",
        "3",
        "--seek",
        "42",
        "input.u8",
        "outbase"
    ]));

    AssertEqual(3, cvbs.ExecutionOptions.RequestedThreads);
    AssertEqual(3, cvbs.ExecutionOptions.WorkerThreads);
    AssertEqual(3, cvbs.StreamDecoder.WorkerThreads);
    AssertEqual(0, cvbs.StreamDecoder.PrefetchBlocks);
    AssertEqual(42, cvbs.ExecutionOptions.SeekFrame);

    DecodeSession ld = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--threads",
        "2",
        "--seek",
        "123",
        "--ignoreleadout",
        "--verboseVITS",
        "--use_profiler",
        "input.s16",
        "outbase"
    ]));

    AssertEqual(2, ld.ExecutionOptions.RequestedThreads);
    AssertEqual(2, ld.ExecutionOptions.WorkerThreads);
    AssertEqual(2, ld.StreamDecoder.WorkerThreads);
    AssertEqual(0, ld.StreamDecoder.PrefetchBlocks);
    AssertEqual(123, ld.ExecutionOptions.SeekFrame);
    AssertTrue(ld.ExecutionOptions.IgnoreLeadOut);
    AssertTrue(ld.ExecutionOptions.VerboseVits);
    AssertTrue(ld.ExecutionOptions.UseProfiler);

    DecodeSession cxadc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--cxadc",
        "--no_resample",
        "input.u8",
        "outbase"
    ]));
    AssertTrue(cxadc.ExecutionOptions.CxAdcCompatibilityMode);

    DecodeSession parallelVhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--threads",
        "7",
        "--no_resample",
        "input.s16",
        "outbase"
    ]));
    AssertEqual(
        RfBlockStreamDecoder.RecommendedPrefetchBlocks(7, Environment.ProcessorCount),
        parallelVhs.StreamDecoder.PrefetchBlocks);
    AssertEqual(7, parallelVhs.TbcFieldDecoder.WorkerThreads);
}

[Fact(DisplayName = "decode session applies VHS params file overrides")]
public void DecodeSessionAppliesVhsParamsFileOverrides()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string paramsFile = Path.Combine(tempDirectory, "params.json");
        File.WriteAllText(paramsFile, """
            {
              "sys_params": {
                "outlinelen": 999,
                "hz_ire": 12345.0,
                "not_a_sys_param": 1
              },
              "rf_params": {
                "video_lpf_freq": 3000000.0,
                "not_a_rf_param": true
              }
            }
            """);

        DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
            "--pal",
            "--params_file",
            paramsFile,
            "input.u8",
            "out"
        ]));

        AssertEqual(999, JsonInt(session.Parameters.SysParams, "outlinelen"));
        AssertClose(12_345.0, JsonDouble(session.Parameters.SysParams, "hz_ire"), 1e-12);
        AssertClose(12_345.0, JsonDouble(session.Parameters.RfParams, "hz_ire"), 1e-12);
        AssertClose(3_000_000.0, JsonDouble(session.Parameters.RfParams, "video_lpf_freq"), 1e-12);
        AssertFalse(session.Parameters.SysParams.TryGetProperty("not_a_sys_param", out _));
        AssertFalse(session.Parameters.RfParams.TryGetProperty("not_a_rf_param", out _));
        AssertEqual(999, session.TbcFrameSpec.OutputLineLength);
        AssertClose(12_345.0, session.VideoOutput.HzIre, 1e-12);

        AssertThrows<ArgumentException>(() => Parse(CliSpecs.Vhs, [
            "--params_file",
            Path.Combine(tempDirectory, "missing.json")
        ]));

        TextReader originalInput = Console.In;
        try
        {
            Console.SetIn(new StringReader("{\"sys_params\":{\"ire0\":123456.0}}"));
            DecodeSession stdinSession = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
                "--pal",
                "--params_file",
                "-",
                "input.u8",
                "out"
            ]));
            AssertClose(123_456.0, JsonDouble(stdinSession.Parameters.SysParams, "ire0"), 1e-12);
        }
        finally
        {
            Console.SetIn(originalInput);
        }
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "decode session factory applies LD overrides")]
public void DecodeSessionFactoryAppliesLdOverrides()
{
    ParsedCommand command = Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--lowband",
        "--video_bpf_low",
        "3MHz",
        "--video_bpf_high",
        "12MHz",
        "--video_lpf",
        "6.5MHz",
        "--video_lpf_order",
        "4",
        "--deemp_low",
        "0.25",
        "--deemp_high",
        "1.5",
        "--deemp_strength",
        "0.75",
        "input.s16",
        "outbase"
    ]);

    DecodeSession session = DecodeSessionFactory.Create(command);
    AssertEqual("ld", session.Spec.Name);
    AssertEqual("PAL", session.System);
    AssertEqual(1024, session.BlockCut);
    AssertEqual(32, session.BlockCutEnd);
    AssertType<Int16SampleLoader>(session.Loader);
    AssertTrue(session.FilterOptions.LdClipDemodForVideo);
    AssertEqual(RfFmDemodulatorMode.ConjugateProduct, session.FilterOptions.FmDemodulatorMode);
    AssertClose(3_000_000.0, JsonDouble(session.Parameters.RfParams, "video_bpf_low"), 1e-6);
    AssertClose(12_000_000.0, JsonDouble(session.Parameters.RfParams, "video_bpf_high"), 1e-6);
    AssertClose(6_500_000.0, JsonDouble(session.Parameters.RfParams, "video_lpf_freq"), 1e-6);
    AssertEqual(4, JsonInt(session.Parameters.RfParams, "video_lpf_order"));
    AssertClose(1.0 / (1.5 * 1_000_000.0), session.Parameters.RfParams.GetProperty("video_deemp")[0].GetDouble(), 1e-18);
    AssertClose(1.0 / (0.25 * 1_000_000.0), session.Parameters.RfParams.GetProperty("video_deemp")[1].GetDouble(), 1e-18);
    AssertClose(0.75, JsonDouble(session.Parameters.RfParams, "video_deemp_strength"), 1e-12);

    DecodeSession explicitFortyMHz = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "-f",
        "40",
        "input.u8",
        "outbase"
    ]));
    var explicitFortyLoader = (FfmpegStreamSampleLoader)explicitFortyMHz.Loader;
    AssertStringSequence(["-f", "u8"], explicitFortyLoader.InputArguments.ToArray());
    AssertEqual(0, explicitFortyLoader.OutputArguments.Count);
    AssertThrows<NotSupportedException>(() => DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "-f",
        "40",
        "input.lds",
        "outbase"
    ])));
}

[Fact(DisplayName = "decode session factory applies LD audio options")]
public void DecodeSessionFactoryAppliesLdAudioOptions()
{
    DecodeSession defaults = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]));

    LaserDiscAudioOptions defaultAudio = defaults.LaserDiscAudioOptions!;
    AssertTrue(defaults.LaserDiscAudioOptions is not null);
    AssertTrue(defaultAudio.DecodeDigitalAudio);
    AssertTrue(defaults.Filters.LdEfm is not null);
    AssertFalse(defaultAudio.WritePreEfm);
    AssertTrue(defaultAudio.DecodeAnalogAudio);
    AssertTrue(defaults.Filters.LdAnalogAudio is not null);
    AssertTrue(defaults.Filters.LdAnalogAudio!.DecimationFactor > 1);
    AssertClose(7.5, defaults.BlackIre, 1e-12);
    AssertClose(44_100.0, defaultAudio.AnalogAudioFrequency, 1e-12);
    AssertFalse(defaultAudio.UseNtscAudioRate);
    AssertFalse(defaultAudio.Ac3);
    AssertFalse(defaultAudio.WriteRfTbc);
    AssertEqual(null, defaults.Filters.LdAc3);
    AssertTrue(defaultAudio.UseAgc);
    AssertFalse(defaultAudio.AudioFilterWidthHz.HasValue);
    LaserDiscAnalogAudioOutputOptions analogOutput = LaserDiscAnalogAudioOutputOptions.Create(
        defaults.Spec.Name, defaults.Parameters, defaults.Filters, defaults.TbcFrameSpec, defaultAudio)!;
    AssertClose(JsonDouble(defaults.Parameters.SysParams, "FPS"), analogOutput.FramesPerSecond, 1e-12);
    double nominalLineLength = SyncAnalyzer.FromParameters(defaults.Parameters, defaults.DecodeSampleRateHz)
        .NominalLineLength;
    // This synthetic seek distinguishes the configured fractional NTSC rate from 30 fps.
    const int skippedFieldIntervals = 670;
    long nextRead = (long)Math.Round(
        defaults.DecodeSampleRateHz / analogOutput.FramesPerSecond / 2.0 * skippedFieldIntervals);
    TbcFieldDecodePipeline fieldDecoder = defaults.TbcFieldDecoder;
    fieldDecoder.RestoreStateForRetry(fieldDecoder.CaptureState() with
    {
        PreviousAnalogAudioStartSample = 0,
        PreviousAnalogAudioFieldNumber = 1,
    });
    var audioProbe = new LaserDiscAnalogAudioBlock(
        Enumerable.Repeat(analogOutput.LeftCarrierHz + 1_000.0, 1_024).ToArray(),
        Enumerable.Repeat(analogOutput.RightCarrierHz - 1_000.0, 1_024).ToArray(),
        32);
    // A committed-field anchor makes the configured frame rate affect the audio clock.
    short[]? pcm = fieldDecoder.DownscaleAnalogAudio(
        audioProbe, [0, nominalLineLength, nominalLineLength * 2, nominalLineLength * 3],
        fieldLineCount: 1, fieldStartSample: nextRead, decodedFieldNumber: 0, isFirstField: false);
    Assert.Equal(new short[] { -88, 88, -88, 88 }, pcm);
    WindowsFrozenBitOracle.Equal(
        "D3311591D460B00BBC7CA2401EE502637BCEBF2F666D7D124B2B3D1EE29F53DA",
        ComplexBitsSha256(defaults.Filters.LdAnalogAudio!.Left.Stage2Filter));

    DecodeSession customAnalog = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--analog_audio_frequency",
        "48000",
        "input.s16",
        "outbase"
    ]));
    AssertClose(48_000.0, customAnalog.LaserDiscAudioOptions!.AnalogAudioFrequency, 1e-12);

    DecodeSession ntscRate = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--ntsc_audio_rate",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(ntscRate.LaserDiscAudioOptions!.UseNtscAudioRate);
    AssertClose(-2.8, ntscRate.LaserDiscAudioOptions.AnalogAudioFrequency, 1e-12);

    DecodeSession palRateIgnored = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--ntsc_audio_rate",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(palRateIgnored.LaserDiscAudioOptions!.UseNtscAudioRate);
    AssertClose(44_100.0, palRateIgnored.LaserDiscAudioOptions.AnalogAudioFrequency, 1e-12);

    DecodeSession toggled = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--preEFM",
        "--disable_analog_audio",
        "--AC3",
        "--RF_TBC",
        "--noAGC",
        "--audio_filterwidth",
        "150kHz",
        "input.s16",
        "outbase"
    ]));

    LaserDiscAudioOptions toggledAudio = toggled.LaserDiscAudioOptions!;
    AssertFalse(toggledAudio.DecodeDigitalAudio);
    AssertEqual(null, toggled.Filters.LdEfm);
    AssertTrue(toggledAudio.WritePreEfm);
    AssertFalse(toggledAudio.DecodeAnalogAudio);
    AssertEqual(null, toggled.Filters.LdAnalogAudio);
    AssertClose(0.0, toggledAudio.AnalogAudioFrequency, 1e-12);
    AssertTrue(toggledAudio.Ac3);
    AssertTrue(toggledAudio.WriteRfTbc);
    AssertFalse(toggledAudio.UseAgc);
    AssertClose(0.15, toggledAudio.AudioFilterWidthHz!.Value, 1e-12);
    AssertClose(JsonDouble(toggled.Parameters.SysParams, "audio_rfreq_AC3"), JsonDouble(toggled.Parameters.SysParams, "audio_rfreq"), 1e-9);
    AssertTrue(toggled.Parameters.SysParams.GetProperty("AC3").GetBoolean());
    AssertClose(0.15, JsonDouble(toggled.Parameters.RfParams, "audio_filterwidth"), 1e-12);
    AssertTrue(toggled.Filters.LdAc3 is not null);
    AssertTrue(toggled.Filters.LdAc3Magnitude is not null);
    int ac3CarrierBin = FrequencyBin(JsonDouble(toggled.Parameters.SysParams, "audio_rfreq_AC3"), toggled.DecodeSampleRateHz, toggled.BlockLength);
    AssertTrue(toggled.Filters.LdAc3Magnitude![ac3CarrierBin] > 0.5);

    DecodeSession bareAudioFilterWidth = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--audio_filterwidth",
        "150000",
        "input.s16",
        "outbase"
    ]));
    AssertClose(150_000.0, bareAudioFilterWidth.LaserDiscAudioOptions!.AudioFilterWidthHz!.Value, 1e-9);
    AssertClose(150_000.0, JsonDouble(bareAudioFilterWidth.Parameters.RfParams, "audio_filterwidth"), 1e-9);

    DecodeSession ac3Only = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "--AC3",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(ac3Only.LaserDiscAudioOptions!.Ac3);
    AssertFalse(ac3Only.LaserDiscAudioOptions.WriteRfTbc);
    AssertTrue(ac3Only.Filters.LdAc3 is not null);
}

[Fact(DisplayName = "decode session factory applies LD analog audio notch state")]
public void DecodeSessionFactoryAppliesLdAnalogAudioNotchState()
{
    DecodeSession ntsc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(ntsc.Parameters.SysParams.GetProperty("analog_audio").GetBoolean());
    AssertFalse(ntsc.Parameters.SysParams.GetProperty("AC3").GetBoolean());
    AssertTrue(ntsc.FilterOptions.LdNtscAnalogAudioNotch);

    DecodeSession ntscDisabledAnalogOutput = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]));
    AssertFalse(ntscDisabledAnalogOutput.LaserDiscAudioOptions!.DecodeAnalogAudio);
    AssertTrue(ntscDisabledAnalogOutput.Parameters.SysParams.GetProperty("analog_audio").GetBoolean());
    AssertTrue(ntscDisabledAnalogOutput.FilterOptions.LdNtscAnalogAudioNotch);

    DecodeSession pal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(pal.Parameters.SysParams.GetProperty("analog_audio").GetBoolean());
    AssertFalse(pal.FilterOptions.LdNtscAnalogAudioNotch);

    DecodeSession palDisabledAnalogOutput = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]));
    AssertFalse(palDisabledAnalogOutput.Parameters.SysParams.GetProperty("analog_audio").GetBoolean());
    AssertFalse(palDisabledAnalogOutput.FilterOptions.LdNtscAnalogAudioNotch);
}

[Fact(DisplayName = "decode session factory applies LD NTSC color notch")]
public void DecodeSessionFactoryAppliesLdNtscColorNotch()
{
    DecodeSession plain = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    DecodeSession notch = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--NTSC_color_notch_filter",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    AssertFalse(plain.FilterOptions.LdNtscColorNotch);
    AssertTrue(notch.FilterOptions.LdNtscColorNotch);
    double notchCenterHz = Math.Sqrt(JsonDouble(notch.Parameters.RfParams, "video_lpf_freq") * 5_000_000.0);
    int colorWobbleBin = (int)Math.Round(notchCenterHz / notch.DecodeSampleRateHz * notch.BlockLength);
    AssertTrue(notch.Filters.VideoLowPassMagnitude[colorWobbleBin] < plain.Filters.VideoLowPassMagnitude[colorWobbleBin] * 0.1);
    AssertTrue(notch.Filters.VideoMagnitude[colorWobbleBin] < plain.Filters.VideoMagnitude[colorWobbleBin] * 0.1);

    DecodeSession palIgnored = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--NTSC_color_notch_filter",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    AssertFalse(palIgnored.FilterOptions.LdNtscColorNotch);
}

[Fact(DisplayName = "decode session factory applies LD PAL V4300D notch")]
public void DecodeSessionFactoryAppliesLdPalV4300DNotch()
{
    DecodeSession pal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--V4300D_notch_filter",
        "input.s16",
        "outbase"
    ]));

    AssertTrue(pal.FilterOptions.LdPalV4300DNotch);
    AssertFalse(pal.FilterOptions.LdNtscColorNotch);

    DecodeSession ntscIgnored = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--V4300D_notch_filter",
        "input.s16",
        "outbase"
    ]));

    AssertFalse(ntscIgnored.FilterOptions.LdPalV4300DNotch);
}

[Fact(DisplayName = "decode session factory applies LD MTF options")]
public void DecodeSessionFactoryAppliesLdMtfOptions()
{
    DecodeSession defaultMtf = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    DecodeSession disabledMtf = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--MTF",
        "0",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    DecodeSession customMtf = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--MTF",
        "0.5",
        "--MTF_offset",
        "0.25",
        "input.s16",
        "outbase"
    ]), blockLength: 4096);

    AssertClose(1.0, defaultMtf.FilterOptions.LdMtfLevel!.Value, 1e-12);
    AssertClose(0.0, defaultMtf.FilterOptions.LdMtfOffset, 1e-12);
    AssertClose(0.0, disabledMtf.FilterOptions.LdMtfLevel!.Value, 1e-12);
    AssertClose(0.5, customMtf.FilterOptions.LdMtfLevel!.Value, 1e-12);
    AssertClose(0.25, customMtf.FilterOptions.LdMtfOffset, 1e-12);

    int mtfBin = (int)Math.Round(JsonDouble(defaultMtf.Parameters.RfParams, "MTF_freq") * 1_000_000.0 / defaultMtf.DecodeSampleRateHz * defaultMtf.BlockLength);
    AssertTrue(defaultMtf.Filters.RfMtfMagnitude[mtfBin] > disabledMtf.Filters.RfMtfMagnitude[mtfBin]);
    AssertClose(1.0, disabledMtf.Filters.RfMtfMagnitude[mtfBin], 1e-12);
    AssertTrue(customMtf.Filters.RfMtfMagnitude[mtfBin] > disabledMtf.Filters.RfMtfMagnitude[mtfBin]);
    AssertTrue(customMtf.Filters.RfMtfMagnitude[mtfBin] < defaultMtf.Filters.RfMtfMagnitude[mtfBin]);
}

[Fact(DisplayName = "decode session factory wires LD field refiners")]
public void DecodeSessionFactoryWiresLdFieldRefiners()
{
    DecodeSession ntsc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]));

    object? ntscBurst = PrivateFieldValue(ntsc.TbcFieldDecoder, "_laserDiscNtscBurstRefineOptions");
    AssertTrue(ntsc.TbcFieldDecoder.LaserDiscPalPilotFrequencyMHz is null);
    if (ntscBurst is not LaserDiscNtscBurstRefineOptions ntscBurstOptions)
    {
        throw new Exception($"Expected LD NTSC burst refine options, got {ntscBurst?.GetType().Name ?? "null"}.");
    }

    AssertClose(JsonDouble(ntsc.Parameters.SysParams, "fsc_mhz"), ntscBurstOptions.FscMHz, 1e-12);

    DecodeSession pal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "outbase"
    ]));

    object? palBurst = PrivateFieldValue(pal.TbcFieldDecoder, "_laserDiscNtscBurstRefineOptions");
    AssertTrue(palBurst is null);
    double palPilotFrequencyMHz = pal.TbcFieldDecoder.LaserDiscPalPilotFrequencyMHz
        ?? throw new Exception("Expected the LD PAL pilot refiner.");
    AssertClose(JsonDouble(pal.Parameters.SysParams, "pilot_mhz"), palPilotFrequencyMHz, 1e-12);

    DecodeSession cvbsNtsc = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--ntsc",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(cvbsNtsc.TbcFieldDecoder.LaserDiscPalPilotFrequencyMHz is null);
    AssertType<LaserDiscNtscBurstRefineOptions>(
        PrivateFieldValue(cvbsNtsc.TbcFieldDecoder, "_laserDiscNtscBurstRefineOptions")!);
    AssertTrue(cvbsNtsc.Filters.CvbsVideoBurst is not null);

    DecodeSession cvbsPal = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--pal",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(cvbsPal.TbcFieldDecoder.LaserDiscPalPilotFrequencyMHz is null);
    AssertTrue(PrivateFieldValue(cvbsPal.TbcFieldDecoder, "_laserDiscNtscBurstRefineOptions") is null);
    AssertTrue(cvbsPal.Filters.CvbsVideoBurst is not null);

    DecodeSession cvbsPalM = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
        "--palm",
        "input.s16",
        "outbase"
    ]));
    AssertTrue(PrivateFieldValue(cvbsPalM.TbcFieldDecoder, "_laserDiscNtscBurstRefineOptions") is null);
    AssertEqual<int?>(1, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "PAL", fieldNumber: 0));
    AssertEqual<int?>(8, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "PAL", fieldNumber: 7));
    AssertEqual<int?>(1, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "PAL", fieldNumber: 8));
    AssertEqual<int?>(0, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "PAL_M", fieldNumber: 3));
    AssertEqual<int?>(0, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "NLINHA", fieldNumber: 3));
    AssertEqual<int?>(null, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("cvbs", "NTSC", fieldNumber: 3));
    AssertEqual<int?>(null, TbcFieldDecodePipeline.CvbsFallbackFieldPhaseId("ld", "PAL", fieldNumber: 3));
}

[Fact(DisplayName = "decode run bounds honor start length and fileloc")]
public void DecodeRunBoundsHonorStartLengthAndFileloc()
{
    DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--pal", "--start", "3", "--length", "4", "input.u8", "out"]));
    int nominalVhsField = vhs.TbcFieldDecoder.EstimateNominalFieldSampleCount();
    AssertEqual(
        (int)(vhs.DecodeSampleRateHz / (JsonDouble(vhs.Parameters.SysParams, "FPS") * 2.0)) + 1,
        nominalVhsField);
    AssertEqual(3L * 2L * nominalVhsField, vhs.RunBounds.StartSample);
    AssertEqual(8, vhs.RunBounds.RequestedFieldCount);

    DecodeSession fileLoc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--start", "9", "--start_fileloc", "12345.9", "--length", "1", "input.u8", "out"]));
    AssertEqual(12345L, fileLoc.RunBounds.StartSample);
    AssertEqual(2, fileLoc.RunBounds.RequestedFieldCount);

    DecodeSession negativeFileLoc = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--start", "9", "--start_fileloc", "-2", "input.u8", "out"]));
    AssertEqual(0L, negativeFileLoc.RunBounds.StartSample);

    DecodeSession ld = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, ["--PAL", "--start", "1.5", "--length", "2", "input.s16", "out"]));
    int nominalLdField = ld.TbcFieldDecoder.EstimateNominalFieldSampleCount();
    AssertEqual(
        (int)(ld.DecodeSampleRateHz / (JsonDouble(ld.Parameters.SysParams, "FPS") * 2.0)) + 1,
        nominalLdField);
    AssertEqual((long)Math.Floor(1.5 * 2.0 * nominalLdField), ld.RunBounds.StartSample);
    AssertEqual(4, ld.RunBounds.RequestedFieldCount);

    DecodeSession zeroLength = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--length", "0", "input.u8", "out"]));
    AssertEqual(0, new TbcFieldSequenceDecodeEngine().DecodeFields(zeroLength, Stream.Null).Count);
}

[Fact(DisplayName = "LD read windows match upstream block alignment")]
public void LaserDiscReadWindowsMatchUpstreamBlockAlignment()
{
    DecodeSession ntsc = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--NTSC",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));

    AssertEqual(1_024, ntsc.BlockCut);
    AssertEqual(32, ntsc.BlockCutEnd);
    AssertEqual(31_712, ntsc.StreamDecoder.BlockStride);

    int ntscRequest = DecodeReadWindowPlanner.EstimateReadSampleCount(ntsc, extraReadLines: 3);
    AssertEqual(950_272, ntscRequest);
    AssertEqual(new DecodeReadWindow(0, 951_360), DecodeReadWindowPlanner.Resolve(ntsc, 0, ntscRequest));
    AssertEqual(
        new DecodeReadWindow(665_952, 983_072),
        DecodeReadWindowPlanner.Resolve(ntsc, 700_000, ntscRequest));

    DecodeSession pal = DecodeSessionFactory.Create(Parse(CliSpecs.LaserDisc, [
        "--PAL",
        "--noEFM",
        "--disable_analog_audio",
        "input.s16",
        "out"
    ]));

    int palRequest = DecodeReadWindowPlanner.EstimateReadSampleCount(pal, extraReadLines: 3);
    AssertEqual(1_081_344, palRequest);
    AssertEqual(new DecodeReadWindow(0, 1_109_920), DecodeReadWindowPlanner.Resolve(pal, 0, palRequest));

    DecodeSession vhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["input.u8", "out"]));
    int vhsRequest = DecodeReadWindowPlanner.EstimateReadSampleCount(vhs, extraReadLines: 3);
    AssertEqual(950_272, vhsRequest);
    AssertEqual(new DecodeReadWindow(0, 952_320), DecodeReadWindowPlanner.Resolve(vhs, 123, vhsRequest));

    DecodeSession palVhs = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, ["--pal", "input.u8", "out"]));
    AssertEqual(1_081_344, DecodeReadWindowPlanner.EstimateReadSampleCount(palVhs, extraReadLines: 0));

    DecodeSession system819 = DecodeSessionFactory.Create(Parse(CliSpecs.Vhs, [
        "--system",
        "819",
        "--tape_format",
        "QUADRUPLEX",
        "input.u8",
        "out"
    ]));
    AssertEqual(1_015_808, DecodeReadWindowPlanner.EstimateReadSampleCount(system819, extraReadLines: 99));
    AssertTrue(system819.TbcFieldDecoder.FieldSynchronizer.SerrationDetector is null);

    AssertThrows<ArgumentOutOfRangeException>(() => DecodeReadWindowPlanner.EstimateReadSampleCount(ntsc, -1));
    AssertThrows<ArgumentOutOfRangeException>(() => DecodeReadWindowPlanner.Resolve(ntsc, -1, ntscRequest));
    AssertThrows<ArgumentOutOfRangeException>(() => DecodeReadWindowPlanner.Resolve(ntsc, 0, -1));
}

[Fact(DisplayName = "decode output preflight rejects conflicting outputs")]
public void DecodeOutputPreflightRejectsConflictingOutputs()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string inputPath = Path.Combine(tempDirectory, "input.u8");
        string outputBase = Path.Combine(tempDirectory, "capture");
        File.WriteAllBytes(inputPath, [1, 2, 3]);
        File.WriteAllBytes(outputBase + "_chroma.tbc", []);

        ParsedCommand conflict = Parse(CliSpecs.Vhs, [inputPath, outputBase]);
        IReadOnlyList<string> conflicts = DecodeOutputPreflight.FindExistingOutputConflicts(conflict);
        AssertEqual(1, conflicts.Count);
        AssertEqual(outputBase + "_chroma.tbc", conflicts[0]);
        AssertThrows<ArgumentException>(() => DecodeOutputPreflight.Validate(conflict));
        var conflictOutput = new StringWriter();
        AssertEqual(1, new DecodeRunner().Run(
            conflict,
            conflictOutput,
            TextWriter.Null,
            TestContext.Current.CancellationToken));
        AssertEqual(
            "Existing decode files found, remove them or run command with --overwrite" + Environment.NewLine
            + "\t " + outputBase + "_chroma.tbc" + Environment.NewLine,
            conflictOutput.ToString());

        ParsedCommand overwrite = Parse(CliSpecs.Vhs, ["--overwrite", inputPath, outputBase]);
        AssertEqual(0, DecodeOutputPreflight.FindExistingOutputConflicts(overwrite).Count);
        DecodeOutputPreflight.Validate(overwrite);

        ParsedCommand sameLdf = Parse(CliSpecs.LaserDisc, ["--write-test-ldf", inputPath, inputPath, outputBase]);
        AssertThrows<ArgumentException>(() => DecodeOutputPreflight.Validate(sameLdf));

        string missingDirectoryOutput = Path.Combine(tempDirectory, "missing", "capture");
        ParsedCommand missingVhsOutputDirectory = Parse(CliSpecs.Vhs, [inputPath, missingDirectoryOutput]);
        AssertThrows<ArgumentException>(() => DecodeOutputPreflight.Validate(missingVhsOutputDirectory));
        ParsedCommand missingCvbsOutputDirectory = Parse(CliSpecs.Cvbs, [inputPath, missingDirectoryOutput]);
        AssertThrows<ArgumentException>(() => DecodeOutputPreflight.Validate(missingCvbsOutputDirectory));

        ParsedCommand missingInput = Parse(CliSpecs.Vhs, [Path.Combine(tempDirectory, "missing.u8"), outputBase]);
        AssertThrows<ArgumentException>(() => DecodeOutputPreflight.Validate(missingInput));

        ParsedCommand stdinInput = Parse(CliSpecs.Vhs, ["-", Path.Combine(tempDirectory, "stdin-capture")]);
        DecodeOutputPreflight.Validate(stdinInput);

        string ldOutputBase = Path.Combine(tempDirectory, "ld-capture");
        File.WriteAllBytes(ldOutputBase + ".pcm", []);
        ParsedCommand ldNoConflict = Parse(CliSpecs.LaserDisc, [inputPath, ldOutputBase]);
        AssertEqual(0, DecodeOutputPreflight.FindExistingOutputConflicts(ldNoConflict).Count);
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "decode runner handles empty native decodes")]
public void DecodeRunnerHandlesEmptyNativeDecodes()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        string nativeInput = Path.Combine(tempDirectory, "input.u8");
        File.WriteAllBytes(nativeInput, [1, 2, 3, 4]);
        string nativeBase = Path.Combine(tempDirectory, "native");
        ParsedCommand native = Parse(CliSpecs.Vhs, ["--pal", nativeInput, nativeBase]);
        var nativeError = new StringWriter();
        int nativeExit = new DecodeRunner().Run(
            native,
            TextWriter.Null,
            nativeError,
            TestContext.Current.CancellationToken);
        AssertEqual(0, nativeExit);
        AssertContains(nativeError.ToString(), "Completed without handling any frames.");
        AssertFalse(nativeError.ToString().Contains("Input ended before enough samples were available", StringComparison.Ordinal));
        AssertFalse(nativeError.ToString().Contains("Initialized vhs decode session", StringComparison.Ordinal));
        AssertFalse(nativeError.ToString().Contains("The .NET decode engine is not complete yet", StringComparison.Ordinal));
        AssertEqual(0L, new FileInfo(nativeBase + ".tbc").Length);
        AssertEqual(0L, new FileInfo(nativeBase + "_chroma.tbc").Length);
        AssertFalse(File.Exists(nativeBase + ".tbc.json"));
        AssertEqual("{", File.ReadAllText(nativeBase + ".tbc.json.tmp"));
        string nativeLog = File.ReadAllText(nativeBase + ".log");
        AssertFalse(nativeLog.Contains("vhs-decode-dotnet", StringComparison.Ordinal));
        AssertContains(nativeLog, " - lddecode - DEBUG - Sys Parameters:");
        AssertContains(nativeLog, " - lddecode - DEBUG - RF Parameters:");

        string cxadcBase = Path.Combine(tempDirectory, "cxadc");
        var cxadcError = new StringWriter();
        int cxadcExit = new DecodeRunner().Run(
            Parse(CliSpecs.Vhs, ["--pal", "--cxadc", "--no_resample", nativeInput, cxadcBase]),
            TextWriter.Null,
            cxadcError,
            TestContext.Current.CancellationToken);
        AssertEqual(0, cxadcExit);
        AssertContains(cxadcError.ToString(), "--cxadc is deprecated! use -f 8fsc instead!");
        string cxadcLog = File.ReadAllText(cxadcBase + ".log");
        int cxadcWarningIndex = cxadcLog.IndexOf(
            " - lddecode - WARNING - --cxadc is deprecated! use -f 8fsc instead!",
            StringComparison.Ordinal);
        int cxadcSysIndex = cxadcLog.IndexOf(" - lddecode - DEBUG - Sys Parameters:", StringComparison.Ordinal);
        AssertTrue(cxadcWarningIndex >= 0);
        AssertTrue(cxadcWarningIndex < cxadcSysIndex);

        string ldInput = Path.Combine(tempDirectory, "input.s16");
        File.WriteAllBytes(ldInput, [0, 0, 1, 0]);
        string ldBase = Path.Combine(tempDirectory, "ld-pal");
        var ldPalWarning = new StringWriter();
        int ldExit = new DecodeRunner().Run(
            Parse(CliSpecs.LaserDisc, ["--PAL", "--ntsc_audio_rate", ldInput, ldBase]),
            TextWriter.Null,
            ldPalWarning,
            TestContext.Current.CancellationToken);
        AssertEqual(0, ldExit);
        AssertContains(ldPalWarning.ToString(), "WARNING: --ntsc_audio_rate ignored for PAL (audio is already frame-locked at 44100hz)");
        AssertContains(ldPalWarning.ToString(), "Completed without handling any frames.");
        AssertEqual(0L, new FileInfo(ldBase + ".tbc").Length);
        AssertEqual(0L, new FileInfo(ldBase + ".efm").Length);
        AssertEqual(0L, new FileInfo(ldBase + ".pcm").Length);
        AssertFalse(File.Exists(ldBase + ".tbc.json"));
        AssertEqual("{", File.ReadAllText(ldBase + ".tbc.json.tmp"));
        string ldDbPath = ldBase + ".tbc.db";
        AssertTrue(File.Exists(ldDbPath));
        AssertEqual(0L, SqliteLong(ldDbPath, "SELECT COUNT(*) FROM capture"));
        AssertEqual(0L, SqliteLong(ldDbPath, "SELECT COUNT(*) FROM field_record"));
        AssertContains(
            File.ReadAllText(ldBase + ".log"),
            " - lddecode - DEBUG - ld-decode version vhs_decode:g4315520");

        string resamplingBase = Path.Combine(tempDirectory, "resampling");
        ParsedCommand resamplingMissingInput = Parse(CliSpecs.Vhs, ["-f", "8fsc", Path.Combine(tempDirectory, "missing.u8"), resamplingBase]);
        var missingInputOutput = new StringWriter();
        AssertEqual(1, new DecodeRunner().Run(
            resamplingMissingInput,
            missingInputOutput,
            TextWriter.Null,
            TestContext.Current.CancellationToken));
        AssertContains(missingInputOutput.ToString(), "ERROR: input file");
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}

[Fact(DisplayName = "ported complex angle matches expected quadrants")]
public void PortedComplexAngleMatchesExpectedQuadrants()
{
    double[] result = PortedMath.ComplexAngle([new Complex(1, 0), new Complex(0, 1), new Complex(-1, 0), new Complex(0, -1)]);
    AssertClose(0.0, result[0], 1e-12);
    AssertClose(Math.PI / 2, result[1], 1e-12);
    AssertClose(Math.PI, result[2], 1e-12);
    AssertClose(-Math.PI / 2, result[3], 1e-12);
}

[Fact(DisplayName = "TBC field sequence engine omits empty CVBS metadata")]
public void TbcFieldSequenceEngineOmitsEmptyCvbsMetadata()
{
    string tempDirectory = Path.Combine(Path.GetTempPath(), "vhsdecode-dotnet-tests-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDirectory);
    try
    {
        using DecodeSession session = DecodeSessionFactory.Create(Parse(CliSpecs.Cvbs, [
            "--pal",
            "input.s16",
            Path.Combine(tempDirectory, "empty-cvbs")
        ]));
        var error = new StringWriter();
        session.RuntimeReporter = new DecodeRuntimeReporter(TextWriter.Null, error);
        DecodeSessionLogWriter.Write(session);
        int reads = 0;
        var engine = new TbcFieldSequenceDecodeEngine(
            readField: (_, _, _, _, _) => reads++ == 0
                ? throw new TbcFieldDecodeRecoveryException(
                    TbcFieldDecodeRecoveryKind.NoSyncPulses,
                    40_000_000,
                    "no sync",
                    stopAfterDecodedFields: true)
                : null);

        TbcFieldSequenceDecodeResult result = engine.TryDecodeAndWrite(session, Stream.Null);

        AssertTrue(result.Success);
        AssertEqual(2, reads);
        AssertEqual(0, result.WrittenFieldCount);
        AssertEqual(
            "Unable to find any sync pulses, skipping one second" + Environment.NewLine,
            error.ToString());
        AssertContains(
            File.ReadAllText(session.OutputBase + ".log"),
            " - lddecode - ERROR - Unable to find any sync pulses, skipping one second");
        AssertTrue(File.Exists(result.Paths!.TbcPath));
        AssertEqual(0L, new FileInfo(result.Paths.TbcPath).Length);
        AssertFalse(File.Exists(result.Paths.JsonPath));
        AssertEqual("{", File.ReadAllText(result.Paths.JsonPath + ".tmp"));
        AssertFalse(File.Exists(result.Paths.JsonPath + ".fields.tmp"));
    }
    finally
    {
        Directory.Delete(tempDirectory, recursive: true);
    }
}
}
