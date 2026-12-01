#!/usr/bin/env python3
"""Compare a native real FFT accelerator with managed Exact on one host."""

import argparse
import importlib.util
import json
from pathlib import Path
import platform
import re
from statistics import median
import subprocess
import sys
from time import perf_counter


def load_tool(name):
    path = Path(__file__).with_name(name + ".py")
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


verify = load_tool("verify-pal-rf")
compare = load_tool("compare-pal-rf")
ACCELERATORS = {"osx-arm64": ("vdsp", "vDSP-fast: Accelerate"),
                "linux-arm64": ("armpl", "ArmPL-fast: Arm Performance Libraries"),
                "win-arm64": ("armpl", "ArmPL-fast: Arm Performance Libraries")}
PLANES = {"luma": "capture.tbc", "chroma": "capture_chroma.tbc"}


def benchmark(cli, fixture, output, plane_hashes, accelerator):
    plan_order = ("managed", accelerator)
    environment = verify.clean_decode_environment()
    environment.update(VHSDECODE_PROCESS_DIAGNOSTICS="1", VHSDECODE_PROCESS_DIAGNOSTICS_INTERVAL_MS="60000")
    pairs = []
    for index in range(10):
        order = plan_order if index % 2 == 0 else plan_order[::-1]
        measurements = {}
        for fft in order:
            run_dir = output / "timings" / f"{index + 1:02d}-{fft}"
            run_dir.mkdir(parents=True)
            backend, _ = verify.FFT_BACKENDS[fft]
            command = verify.vhs_command(cli, fixture, backend)
            start = perf_counter()
            console = verify.release.run([*command, "capture"], run_dir, environment)
            elapsed = perf_counter() - start
            verify.write_text(run_dir / "console.txt", console)
            for plane, filename in PLANES.items():
                if verify.release.sha256(run_dir / filename) != plane_hashes[plane][fft]:
                    raise ValueError(f"{run_dir} did not match its traced {fft} output for {plane}")
                (run_dir / filename).unlink()
            speed = re.search(r"to decode 1 frames? \(([0-9.]+) FPS post-setup\)", console)
            records = [json.loads(line) for line in (run_dir / "capture.process.jsonl").read_text().splitlines()]
            first, last = records[0], records[-1]
            if speed is None or first["kind"] != "start" or last["kind"] != "stop" or last["exitCode"] != 0:
                raise ValueError(f"{run_dir} did not report a successful one-frame decode and process timing")
            measurements[fft] = {
                "wall_seconds": elapsed,
                "post_setup_seconds": 1 / float(speed.group(1)),
                "process_cpu_seconds": last["cpuSeconds"] - first["cpuSeconds"],
                "managed_allocated_bytes": last["managedAllocatedBytes"] - first["managedAllocatedBytes"],
            }
        pairs.append({"order": order, "warmup": index < 2, "measurements": measurements})

    measured = [pair["measurements"] for pair in pairs if not pair["warmup"]]
    metrics = measured[0]["managed"].keys()
    medians = {fft: {metric: median(pair[fft][metric] for pair in measured) for metric in metrics}
               for fft in plan_order}
    return {
        "pairs": pairs,
        "medians": medians,
        "wall_speedup_by_pair": [pair["managed"]["wall_seconds"] / pair[accelerator]["wall_seconds"]
                                 for pair in measured],
    }


def run(cli, fixture, baseline, output, target):
    accelerator, log_prefix = ACCELERATORS[target]
    backend, _ = verify.FFT_BACKENDS[accelerator]
    candidate = output / accelerator
    verify.decode(cli, fixture, candidate, target, fft=accelerator)
    automatic = output / "automatic"
    verify.decode(cli, fixture, automatic, target, fft=accelerator, automatic=True)
    runs = {
        "managed": compare.load_run(baseline, target),
        accelerator: compare.load_run(candidate, target, backend),
        "automatic": compare.load_run(automatic, target, backend),
    }
    for key in ("commit", "input_sha256", "dotnet_host_architecture"):
        if len({run[key] for run in runs.values()}) != 1:
            raise ValueError(f"Managed and {backend} runs differ in {key}")
    if (runs["managed"]["rf_fft"] != "managed" or runs[accelerator]["rf_fft"] != accelerator
            or runs["automatic"]["rf_fft"] != accelerator or runs["automatic"]["selection"] != "automatic"):
        raise ValueError(f"Expected explicit Exact and both explicit and automatic {backend}")
    managed_fields, _ = compare.load_metadata(baseline)
    if target in verify.ARMPL_PLATFORMS:
        fallback = baseline / "default"
        runs["fallback"] = compare.load_run(fallback, target)
        fallback_fields, _ = compare.load_metadata(fallback)
        if (runs["fallback"]["selection"] != "automatic" or fallback_fields != managed_fields
                or any(verify.release.sha256(fallback / filename) != verify.release.sha256(baseline / filename)
                       for filename in PLANES.values())):
            raise ValueError("Automatic Exact fallback did not match the explicit Exact decode")

    candidate_fields, _ = compare.load_metadata(candidate)
    planes = {plane: compare.compare_plane({"managed": baseline, accelerator: candidate}, filename, managed_fields["video"])
              for plane, filename in PLANES.items()}
    default_fields, _ = compare.load_metadata(automatic)
    same_fields = managed_fields == candidate_fields
    if default_fields != candidate_fields or any(
            verify.release.sha256(automatic / filename) != planes[plane]["sha256"][accelerator]
            for plane, filename in PLANES.items()):
        raise ValueError(f"Automatic {backend} did not match explicit {backend}")
    if not same_fields:
        raise ValueError(f"{backend} field timing, parity, geometry or calibration differs from Exact")
    # Use the same calibrated picture limits as the IPP release comparison.
    quality = {plane: verify.release.compare_tbc_files(baseline / filename, candidate / filename,
                                                        managed_fields["video"], backend=backend)
               for plane, filename in PLANES.items()}
    report = {
        "host": platform.platform(),
        "cpu_model": cpu_model(target),
        "configuration": {"frames": 1, "workers": 2, "profile": "v0.4.0"},
        "runs": runs,
        "same_field_and_video_parameters": same_fields,
        "field_and_video_parameters": {"managed": managed_fields, accelerator: candidate_fields},
        "bit_identical": same_fields and all(
            plane["comparisons"][f"managed vs {accelerator}"]["different_samples"] == 0 for plane in planes.values()),
        "planes": planes,
        "ipp_release_quality_gate": quality,
    }
    path = output / "comparison.json"
    verify.write_text(path, json.dumps(report, indent=2, allow_nan=False) + "\n")

    half_rate = output / "half-rate"
    half_rate.mkdir()
    command = verify.vhs_command(cli, fixture, backend)
    console = verify.release.run([*command[:-1], "--decode-at-20msps", command[-1], "capture"],
                                 half_rate, verify.clean_decode_environment())
    verify.write_text(half_rate / "console.txt", console)
    half_rate_metadata = verify.release.read_frame_metadata(half_rate / "capture", "vhs")
    log = (half_rate / "capture.log").read_text(encoding="utf-8")
    if "anti-aliased 40-to-20 MSPS" not in log or f"{log_prefix} FP64 VHS real FFT active." not in log:
        raise ValueError(f"Expected {backend} with the VHS 40-to-20 MSPS input path")
    report["half_rate_fields"] = half_rate_metadata["videoParameters"]["numberOfSequentialFields"]
    if report["half_rate_fields"] != 2:
        raise ValueError("Expected two fields from the 20 MSPS decode")
    report["benchmark"] = benchmark(cli, fixture, output,
                                    {plane: value["sha256"] for plane, value in planes.items()}, accelerator)
    verify.write_text(path, json.dumps(report, indent=2, allow_nan=False) + "\n")
    print(json.dumps(report, indent=2, allow_nan=False))


def cpu_model(target):
    if target == "osx-arm64":
        return subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"], text=True).strip()
    if target == "win-arm64":
        return platform.processor() or platform.machine()
    return subprocess.check_output(["lscpu"], text=True).strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("cli", "fixture", "baseline", "output"):
        parser.add_argument(arg, type=Path)
    parser.add_argument("--platform", choices=ACCELERATORS, default="osx-arm64")
    args = parser.parse_args()
    run(args.cli.resolve(), args.fixture.resolve(), args.baseline.resolve(), args.output.resolve(), args.platform)


if __name__ == "__main__":
    try:
        main()
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f"Accelerated PAL VHS validation failed: {error}")
