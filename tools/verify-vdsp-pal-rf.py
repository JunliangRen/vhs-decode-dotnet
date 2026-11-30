#!/usr/bin/env python3
"""Compare the experimental vDSP FFT with managed Exact on one native Mac."""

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
    command = verify.vhs_command(cli, fixture)
    environment = verify.clean_decode_environment()
    environment.update(VHSDECODE_PROCESS_DIAGNOSTICS="1", VHSDECODE_PROCESS_DIAGNOSTICS_INTERVAL_MS="60000")
    pairs = []
    for index in range(10):
        order = PLAN_ORDER if index % 2 == 0 else PLAN_ORDER[::-1]
        measurements = {}
        for fft in order:
            run_dir = output / "timings" / f"{index + 1:02d}-{fft}"
            run_dir.mkdir(parents=True)
            run_env = dict(environment)
            if fft == "vdsp":
                run_env[verify.VDSP_EXPERIMENT] = "1"
            start = perf_counter()
            console = verify.release.run([*command, "capture"], run_dir, run_env)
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
    runs = {fft: compare.load_run(directory, "osx-arm64")
            for fft, directory in (("managed", baseline), ("vdsp", vdsp))}
    for key in ("commit", "input_sha256", "dotnet_host_architecture"):
        if runs["managed"][key] != runs["vdsp"][key]:
            raise ValueError(f"Managed and vDSP runs differ in {key}")
    if any(runs[fft].get("rf_fft") != fft for fft in PLAN_ORDER):
        raise ValueError("The two runs must exercise distinct FFT implementations")
    managed_fields, _ = compare.load_metadata(baseline)
    vdsp_fields, _ = compare.load_metadata(vdsp)
    planes = {plane: compare.compare_plane({"managed": baseline, "vdsp": vdsp}, filename, managed_fields["video"])
              for plane, filename in PLANES.items()}
    same_fields = managed_fields == vdsp_fields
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
    }
    path = output / "comparison.json"
    verify.write_text(path, json.dumps(report, indent=2, allow_nan=False) + "\n")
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
