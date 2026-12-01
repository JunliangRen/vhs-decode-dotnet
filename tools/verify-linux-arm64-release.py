#!/usr/bin/env python3
"""Verify the Linux ARM64 package in a clean extraction, with or without ArmPL."""

import argparse
import importlib.util
import json
from pathlib import Path
import platform
import subprocess
import sys

spec = importlib.util.spec_from_file_location("linux_release", Path(__file__).with_name("verify-linux-release.py"))
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


def verify(package, work, expected_backend):
    if (platform.system(), platform.machine()) != ("Linux", "aarch64"):
        raise ValueError("The release smoke test requires native Linux ARM64")
    work.mkdir(parents=True)
    fixture = work / "pal-vhs.s16"
    release.generate_pal_rf(fixture, "vhs")
    environment = release.clean_environment()
    decoded = {}
    for label, flags in (("exact", ["--dsp-backend", "exact"]), ("automatic", [])):
        target = work / label
        target.mkdir()
        prefix = target / "capture"
        console = release.run(
            [package / "vhs-decode", "--pal", "--length", "1", "--threads", "2",
             "--compat-version", "v0.4.0", *flags, fixture, prefix],
            target, environment)
        (target / "console.txt").write_text(console, encoding="utf-8", newline="\r\n")
        data = release.read_frame_metadata(prefix, "vhs")
        video = data["videoParameters"]
        fields = [(field["seqNo"], field["isFirstField"], field["fileLoc"]) for field in data["fields"]]
        if fields != [(1, True, 0), (2, False, 768000)] or (
                video["system"], video["tapeFormat"], video["numberOfSequentialFields"]) != ("PAL", "VHS", 2):
            raise ValueError(f"Unexpected PAL field sequence: {fields}")
        log = prefix.with_suffix(".log").read_text(encoding="utf-8")
        backend = "armpl-fast" if "ArmPL-fast: Arm Performance Libraries FP64 VHS real FFT active." in log else "exact"
        if label == "automatic" and backend != expected_backend or label == "exact" and backend != "exact":
            raise ValueError(f"{label} decode selected {backend}")
        decoded[label] = {"backend": backend, "fields": fields, "video": video}

    if expected_backend == "exact":
        result = subprocess.run(
            [package / "vhs-decode", "--pal", "--dsp-backend", "armpl-fast", fixture, work / "armpl-control"],
            cwd=work, env=environment, capture_output=True, text=True, timeout=30)
        if result.returncode != 1 or "The explicit 'armpl-fast' DSP backend is unavailable" not in result.stdout + result.stderr:
            raise ValueError("The explicit ArmPL control did not reject the unavailable runtime")
    metrics = {}
    for filename in ("capture.tbc", "capture_chroma.tbc"):
        exact, automatic = (work / label / filename for label in decoded)
        metrics[filename] = release.compare_tbc_files(
            exact, automatic, decoded["exact"]["video"], backend=expected_backend)
        if expected_backend == "exact" and release.sha256(exact) != release.sha256(automatic):
            raise ValueError(f"Automatic Exact differs from explicit Exact in {filename}")
    report = {"input_sha256": release.sha256(fixture), "runs": decoded, "planes": metrics}
    (work / "report.json").write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8", newline="\r\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("work", type=Path)
    parser.add_argument("--expected-backend", choices=("exact", "armpl-fast"), default="exact")
    args = parser.parse_args()
    verify(args.package.resolve(), args.work.resolve(), args.expected_backend)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        sys.exit(f"Linux ARM64 package verification failed: {error}")
