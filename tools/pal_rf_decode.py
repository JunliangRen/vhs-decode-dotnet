"""Run the existing native PAL VHS decode verification and record its provenance."""

import json
import os
from pathlib import Path
import platform
import re
import subprocess

from pal_rf_capture import clean_environment, read_frame_metadata, run, write_text
from pal_rf_fixture import check_fixture

TOOLS = Path(__file__).resolve().parent

NATIVE_PLATFORMS = {
    "linux-x64": ("Linux", "x86_64", "x64"),
    "linux-arm64": ("Linux", "aarch64", "arm64"),
    "osx-arm64": ("Darwin", "arm64", "arm64"),
    "osx-x64": ("Darwin", "x86_64", "x64"),
    "win-arm64": ("Windows", "arm64", "arm64"),
}
FFT_BACKENDS = {
    "managed": ("exact", "VhsRealFftPlans+ManagedPlan"),
    "vdsp": ("vdsp-fast", "VdspVhsRealFftPlan"),
    "armpl": ("armpl-fast", "ArmPlVhsRealFftPlan"),
}
ARMPL_PLATFORMS = {"linux-arm64", "win-arm64"}


def clean_decode_environment():
    environment = clean_environment()
    for key in tuple(environment):
        if key.startswith("DYLD_"):
            environment.pop(key)
    environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US"
    return environment


def cli_command(cli):
    return ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]


def vhs_command(cli, fixture, backend="exact"):
    command = [*cli_command(cli), "vhs", "--pal", "--length", "1", "--threads", "2",
               "--compat-version", "v0.4.0"]
    if backend is not None:
        command += ["--dsp-backend", backend]
    return [*command, str(fixture)]


def decode(cli, fixture, output, target, fft="managed", automatic=False):
    expected_system, expected_machine, arch = NATIVE_PLATFORMS[target]
    system, machine = platform.system(), platform.machine()
    if system == "Windows":
        machine = os.environ.get("PROCESSOR_ARCHITEW6432", machine).lower()
    if (system, machine) != (expected_system, expected_machine):
        raise ValueError(f"Expected native {target}, found {system} {machine}")
    if target == "osx-x64" and subprocess.check_output(
            ["sysctl", "-in", "sysctl.proc_translated"], text=True).strip() == "1":
        raise ValueError("Expected Intel macOS; the process is running under Rosetta")
    if fft == "vdsp" and target != "osx-arm64":
        raise ValueError("vDSP requires native macOS ARM64")
    if fft == "armpl" and target not in ARMPL_PLATFORMS:
        raise ValueError("ArmPL requires native Linux or Windows ARM64")
    environment = clean_decode_environment()
    host_info = run(["dotnet", "--info"], TOOLS.parent, environment)
    host = re.search(r"^Host:\s*\n(?:[ \t]+[^\n]+\n)*?[ \t]+Architecture:[ \t]+(\S+)", host_info, re.M)
    if not host or host.group(1) != arch:
        raise ValueError(f"Expected a {arch} .NET host:\n{host_info}")
    commit = run(["git", "rev-parse", "HEAD"], TOOLS.parent, environment).strip()
    if not re.fullmatch("[0-9a-f]{40}", commit):
        raise ValueError(f"Could not identify the source revision: {commit}")
    digest = check_fixture(fixture)
    ipp_bridge = next(cli.parent.rglob("*vhsdecode_ipp*"), None)
    if ipp_bridge is not None:
        raise ValueError(f"Expected a CLI build without the IPP bridge, found {ipp_bridge}")
    output.mkdir(parents=True, exist_ok=True)
    if any(output.iterdir()):
        raise ValueError(f"Use an empty output directory: {output}")

    # The same host must reject an explicitly requested IPP backend for the expected reason.
    negative = subprocess.run([*vhs_command(cli, fixture, "ipp-fast"), "ipp-control"], cwd=output,
                              env=environment, capture_output=True, text=True, timeout=180)
    ipp_log = negative.stdout + negative.stderr
    write_text(output / "ipp-control.console.txt", ipp_log)
    expected = ("the v1 native backend requires an x64 process, but this process is Arm64."
                if arch == "arm64" else
                "native library 'vhsdecode_ipp', or one of its IPP dependencies, could not be loaded.")
    reason = "The explicit 'ipp-fast' DSP backend is unavailable: " + expected
    if negative.returncode != 1 or reason not in ipp_log:
        raise ValueError(f"IPP control returned {negative.returncode}:\n{ipp_log}")

    if automatic and target != "osx-arm64":
        unavailable = subprocess.run(
            [*vhs_command(cli, fixture, "vdsp-fast"), "vdsp-control"], cwd=output, env=environment,
            capture_output=True, text=True, timeout=180)
        vdsp_log = unavailable.stdout + unavailable.stderr
        write_text(output / "vdsp-control.console.txt", vdsp_log)
        if unavailable.returncode != 1 or "The explicit 'vdsp-fast' DSP backend is unavailable" not in vdsp_log:
            raise ValueError(f"vDSP control returned {unavailable.returncode}:\n{vdsp_log}")

    if automatic and fft == "managed" and target in ARMPL_PLATFORMS:
        unavailable = subprocess.run(
            [*vhs_command(cli, fixture, "armpl-fast"), "armpl-control"], cwd=output, env=environment,
            capture_output=True, text=True, timeout=180)
        armpl_log = unavailable.stdout + unavailable.stderr
        write_text(output / "armpl-control.console.txt", armpl_log)
        if unavailable.returncode != 1 or "The explicit 'armpl-fast' DSP backend is unavailable" not in armpl_log:
            raise ValueError(f"ArmPL control returned {unavailable.returncode}:\n{armpl_log}")

    backend, plan = FFT_BACKENDS[fft]
    trace = output / f"{fft}-fft.jit.txt"
    environment.update(DOTNET_JitDisasm="*ManagedPlan:Forward* *ManagedPlan:Inverse "
                                      "*VdspVhsRealFftPlan:Forward* *VdspVhsRealFftPlan:Inverse "
                                      "*ArmPlVhsRealFftPlan:Forward* *ArmPlVhsRealFftPlan:Inverse",
                       DOTNET_JitStdOutFile=str(trace))
    console = run([*vhs_command(cli, fixture, None if automatic else backend), "capture"], output, environment)
    write_text(output / "exact.console.txt", console)
    transforms = set(re.findall(r"^; Assembly listing for method VHSDecode\.Core\.Dsp\."
                                r"([\w+]+):(Forward|ForwardOwned|Inverse)\(",
                                trace.read_text(encoding="utf-8"), re.M))
    required_methods = ("Forward", "ForwardOwned", "Inverse") if fft == "managed" else ("Forward", "Inverse")
    if {name for name, _ in transforms} != {plan} or not set(required_methods) <= {method for _, method in transforms}:
        raise ValueError(f"Expected only {fft} RF FFT transforms, observed {sorted(transforms)}")

    prefix = output / "capture"
    metadata = read_frame_metadata(prefix, "vhs")
    video = metadata["videoParameters"]
    if video["system"] != "PAL" or video["tapeFormat"] != "VHS":
        raise ValueError(f"Unexpected decode format: {video}")
    expected_bytes = 2 * video["fieldWidth"] * video["fieldHeight"] * video["numberOfSequentialFields"]
    if prefix.with_suffix(".tbc").stat().st_size != expected_bytes:
        raise ValueError("Luma byte length differs from field geometry")
    report = {"platform": target, "architecture": arch, "kernel_system": system, "kernel_machine": machine,
              "dotnet_host_architecture": host.group(1),
              "commit": commit, "input_sha256": digest, "backend": backend, "selection": "automatic" if automatic else "explicit", "profile": "v0.4.0",
              "rf_fft": fft, "fft_methods": sorted(method for _, method in transforms), "ipp_unavailable": reason}
    write_text(output / "run.json", json.dumps(report, indent=2) + "\n")
    print(json.dumps(report))
