#!/usr/bin/env python3
"""Compare vDSP-fast with managed Exact on one native Mac."""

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
PLAN_ORDER = ("managed", "vdsp")
PLANES = {"luma": "capture.tbc", "chroma": "capture_chroma.tbc"}


def benchmark(cli, fixture, output, plane_hashes):
    environment = verify.clean_decode_environment()
    environment.update(VHSDECODE_PROCESS_DIAGNOSTICS="1", VHSDECODE_PROCESS_DIAGNOSTICS_INTERVAL_MS="60000")
    pairs = []
    for index in range(10):
        order = PLAN_ORDER if index % 2 == 0 else PLAN_ORDER[::-1]
        measurements = {}
        for fft in order:
            run_dir = output / "timings" / f"{index + 1:02d}-{fft}"
            run_dir.mkdir(parents=True)
            backend = "vdsp-fast" if fft == "vdsp" else "exact"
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
               for fft in PLAN_ORDER}
    return {
        "pairs": pairs,
        "medians": medians,
        "wall_speedup_by_pair": [pair["managed"]["wall_seconds"] / pair["vdsp"]["wall_seconds"]
                                 for pair in measured],
    }


def run(cli, fixture, baseline, output):
    vdsp = output / "vdsp"
    verify.decode(cli, fixture, vdsp, "osx-arm64", fft="vdsp")
    automatic = output / "automatic"
    verify.decode(cli, fixture, automatic, "osx-arm64", fft="vdsp", automatic=True)
    runs = {
        "managed": compare.load_run(baseline, "osx-arm64"),
        "vdsp": compare.load_run(vdsp, "osx-arm64", "vdsp-fast"),
        "automatic": compare.load_run(automatic, "osx-arm64", "vdsp-fast"),
    }
    for key in ("commit", "input_sha256", "dotnet_host_architecture"):
        if len({run[key] for run in runs.values()}) != 1:
            raise ValueError(f"Managed and vDSP runs differ in {key}")
    if (runs["managed"]["rf_fft"] != "managed" or runs["vdsp"]["rf_fft"] != "vdsp"
            or runs["automatic"]["rf_fft"] != "vdsp" or runs["automatic"]["selection"] != "automatic"):
        raise ValueError("Expected explicit Exact and both explicit and automatic vDSP-fast")
    managed_fields, _ = compare.load_metadata(baseline)
    vdsp_fields, _ = compare.load_metadata(vdsp)
    planes = {plane: compare.compare_plane({"managed": baseline, "vdsp": vdsp}, filename, managed_fields["video"])
              for plane, filename in PLANES.items()}
    default_fields, _ = compare.load_metadata(automatic)
    same_fields = managed_fields == vdsp_fields
    if default_fields != vdsp_fields or any(
            verify.release.sha256(automatic / filename) != planes[plane]["sha256"]["vdsp"]
            for plane, filename in PLANES.items()):
        raise ValueError("Automatic vDSP-fast did not match explicit vDSP-fast")
    if not same_fields:
        raise ValueError("vDSP-fast field timing, parity, geometry or calibration differs from Exact")
    # Use the same calibrated picture limits as the IPP release comparison.
    quality = {plane: verify.release.compare_tbc_files(baseline / filename, vdsp / filename,
                                                        managed_fields["video"], backend="vDSP-fast")
               for plane, filename in PLANES.items()}
    report = {
        "host": platform.platform(),
        "cpu_model": subprocess.check_output(["sysctl", "-n", "machdep.cpu.brand_string"], text=True).strip(),
        "configuration": {"frames": 1, "workers": 2, "profile": "v0.4.0"},
        "runs": runs,
        "same_field_and_video_parameters": same_fields,
        "field_and_video_parameters": {"managed": managed_fields, "vdsp": vdsp_fields},
        "bit_identical": same_fields and all(
            plane["comparisons"]["managed vs vdsp"]["different_samples"] == 0 for plane in planes.values()),
        "planes": planes,
        "ipp_release_quality_gate": quality,
    }
    path = output / "comparison.json"
    verify.write_text(path, json.dumps(report, indent=2, allow_nan=False) + "\n")

    half_rate = output / "half-rate"
    half_rate.mkdir()
    command = verify.vhs_command(cli, fixture, "vdsp-fast")
    console = verify.release.run([*command[:-1], "--decode-at-20msps", command[-1], "capture"],
                                 half_rate, verify.clean_decode_environment())
    verify.write_text(half_rate / "console.txt", console)
    half_rate_metadata = verify.release.read_frame_metadata(half_rate / "capture", "vhs")
    log = (half_rate / "capture.log").read_text(encoding="utf-8")
    if "anti-aliased 40-to-20 MSPS" not in log or "vDSP-fast: Accelerate FP64 VHS real FFT active." not in log:
        raise ValueError("Expected vDSP-fast with the VHS 40-to-20 MSPS input path")
    report["half_rate_fields"] = half_rate_metadata["videoParameters"]["numberOfSequentialFields"]
    report["benchmark"] = benchmark(cli, fixture, output, {plane: value["sha256"] for plane, value in planes.items()})
    verify.write_text(path, json.dumps(report, indent=2, allow_nan=False) + "\n")
    print(json.dumps(report, indent=2, allow_nan=False))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("cli", "fixture", "baseline", "output"):
        parser.add_argument(arg, type=Path)
    args = parser.parse_args()
    run(args.cli.resolve(), args.fixture.resolve(), args.baseline.resolve(), args.output.resolve())


if __name__ == "__main__":
    try:
        main()
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f"vDSP PAL VHS experiment failed: {error}")
