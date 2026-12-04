#!/usr/bin/env python3
"""Check native Arm64 CVBS, LaserDisc outputs, and seekable PAL LaserDisc preview."""

import argparse
from array import array
import json
from pathlib import Path
import re
import subprocess
import sys
from time import perf_counter

from pal_rf_capture import compare_tbc_files, read_result, run, write_text
from pal_rf_comparison import FIELD_KEYS, VIDEO_KEYS
from pal_rf_decode import clean_decode_environment, cli_command
from pal_rf_fixture import generate_pal_cvbs, generate_pal_rf, sha256
from pal_rf_preview import verify as verify_preview


ACCELERATORS = {
    "vdsp-fast": ("Vdsp", "vDSP-fast: Accelerate"),
    "armpl-fast": ("ArmPl", "ArmPL-fast: Arm Performance Libraries"),
}


def capture(cli, mode, fixture, directory, backend, args, plan_class=None):
    directory.mkdir()
    prefix = directory / "capture"
    env = clean_decode_environment()
    trace = directory / "native-fft.jit.txt"
    if plan_class:
        env.update(DOTNET_JitDisasm=f"*{plan_class}:Forward* *{plan_class}:Inverse*",
                   DOTNET_JitStdOutFile=str(trace))
    if backend:
        args = [*args, "--dsp-backend", backend]
    start = perf_counter()
    console = run([*cli_command(cli), mode, "--pal", "--length", "1", "--threads", "2",
                   *args, fixture, prefix], directory, env)
    elapsed = perf_counter() - start
    write_text(directory / "console.txt", console)
    metadata = read_result(prefix, backend, mode=mode)
    video = metadata["videoParameters"]
    contract = {
        "video": {key: video.get(key) for key in VIDEO_KEYS},
        "fields": [{key: field.get(key) for key in FIELD_KEYS} for field in metadata["fields"]],
    }
    if plan_class:
        methods = set(re.findall(rf"^; Assembly listing for method .*\b{plan_class}:(Forward|Inverse)\(",
                                 trace.read_text(encoding="utf-8"), re.M))
        if methods != {"Forward", "Inverse"}:
            raise ValueError(f"Expected forward and inverse {plan_class} calls, observed {sorted(methods)}")
    return contract, video, elapsed


def compare_audio(reference, candidate):
    if reference.suffix == ".efm":
        left, right = reference.read_bytes(), candidate.read_bytes()
        if not left or left != right:
            raise ValueError("Synthetic LaserDisc EFM timing symbols differ or are empty")
        return {"timing_symbols": len(left)}
    left = array("h", reference.read_bytes())
    right = array("h", candidate.read_bytes())
    if sys.byteorder != "little":
        left.byteswap()
        right.byteswap()
    if not left or len(left) != len(right):
        raise ValueError(f"Missing audio samples or changed sample counts: {reference.name}")
    deltas = [abs(a - b) for a, b in zip(left, right)]
    maximum = max(deltas)
    rms = (sum(x * x for x in deltas) / len(deltas)) ** 0.5
    if maximum > 4 or rms > 1:
        raise ValueError(f"Audio samples differ for {reference.name}: maximum={maximum}, rms={rms}")
    return {"samples": len(left), "maximum_delta": maximum, "rms_delta": rms}


def verify_decode(cli, work, mode, fixture, backend, name, args, audio=()):
    prefix, diagnostic = ACCELERATORS[backend]
    plan, transform = ("ComplexFft64Plan", "LaserDisc full-complex FFT") if mode == "ld" else (
        "VhsRealFftPlan", "CVBS real FFT")
    exact, native, automatic = [work / f"{name}-{variant}" for variant in ("exact", backend, "default")]
    expected, video, exact_seconds = capture(cli, mode, fixture, exact, "exact", args)
    actual, _, native_seconds = capture(cli, mode, fixture, native, backend, args, prefix + plan)
    default, _, _ = capture(cli, mode, fixture, automatic, None, args)
    if expected != actual or default != actual:
        raise ValueError(f"{mode} field positions, order, geometry or calibration differ")
    expected_log = f"{diagnostic} FP64 {transform} active."
    for directory, must_accelerate in ((exact, False), (native, True), (automatic, mode == "ld")):
        logged = expected_log in (directory / "capture.log").read_text(encoding="utf-8")
        if logged != must_accelerate:
            raise ValueError(f"Unexpected {backend} selection in {directory}")
    default_reference = native if mode == "ld" else exact
    for suffix in (".tbc", *audio):
        if sha256(automatic / ("capture" + suffix)) != sha256(default_reference / ("capture" + suffix)):
            raise ValueError(f"{name} automatic backend output differs from explicit selection for {suffix}")
    return {
        "fixture_sha256": sha256(fixture),
        "fields": len(expected["fields"]),
        "fft_plan": prefix + plan,
        "quality": compare_tbc_files(exact / "capture.tbc", native / "capture.tbc", video, backend=backend),
        "audio": {suffix: compare_audio(exact / ("capture" + suffix), native / ("capture" + suffix))
                  for suffix in audio},
        "elapsed_seconds": {"exact": exact_seconds, backend: native_seconds},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("work", type=Path)
    parser.add_argument("--backend", choices=ACCELERATORS, required=True)
    args = parser.parse_args()
    cli, work, backend = args.cli.resolve(), args.work.resolve(), args.backend
    work.mkdir(parents=True)
    cvbs = work / "pal-cvbs.s16"
    ld = work / "pal-ld.s16"
    generate_pal_cvbs(cvbs)
    generate_pal_rf(ld, "ld")
    report = {
        "cvbs": verify_decode(cli, work, "cvbs", cvbs, backend, "cvbs", ["--write_db"]),
        "cvbs_50ohm": verify_decode(cli, work, "cvbs", cvbs, backend, "cvbs-50ohm", ["--write_db", "--50ohms"]),
        "ld": verify_decode(cli, work, "ld", ld, backend, "ld", ["--preEFM"], audio=(".efm", ".prefm", ".pcm")),
    }
    verify_preview(cli, ld, work / "ld-preview", backend, clean_decode_environment(), mode="ld")
    write_text(work / "report.json", json.dumps(report, indent=2, allow_nan=False) + "\n")
    cvbs.unlink()
    ld.unlink()


if __name__ == "__main__":
    try:
        main()
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f"ARM native video verification failed: {error}")
