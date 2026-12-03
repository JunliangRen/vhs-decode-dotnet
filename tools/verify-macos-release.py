#!/usr/bin/env python3
"""Verify Intel macOS archives and compare the same PAL sample across IPP versions."""

import argparse
from contextlib import closing, contextmanager
import json
from pathlib import Path
import re
import sqlite3
from statistics import median
import struct
import subprocess
import sys
from time import perf_counter

from pal_rf_capture import compare_tbc, compare_tbc_files, read_result, run, write_text
from pal_rf_comparison import compare_plane, load_metadata
from pal_rf_decode import clean_decode_environment, cli_command, vhs_command
from pal_rf_fixture import TOTAL_LINES, check_fixture, generate_pal_rf, pal_line
from pal_rf_preview import verify as verify_preview
import sqlite_compatibility


IPP_VERSION = json.loads(Path(__file__).with_name("macos-native-packages.json").read_text(encoding="utf-8"))["ippVersion"]
PLANES = {"luma": "capture.tbc", "chroma": "capture_chroma.tbc"}


def verify_ipp_log(log, version):
    expected = rf"(?:^| - INFO - )Intel IPP DSP backend: {re.escape(version)}(?:\s|$)"
    if not re.search(expected, log, re.M):
        raise ValueError(f"Decode did not load Intel IPP {version}")


def verify_database(database, fields):
    snapshot = sqlite_compatibility.snapshot(database)
    with closing(sqlite3.connect(database.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        actual = db.execute(
            "SELECT field_id, is_first_field, file_loc FROM field_record ORDER BY field_id"
        ).fetchall()
    # JSON sequence numbers are one-based. SQLite stores zero-based field IDs.
    expected = [(row["seqNo"] - 1, int(row["isFirstField"]), row["fileLoc"]) for row in fields]
    if actual != expected:
        raise ValueError(f"SQLite field rows differ from TBC metadata: {actual} != {expected}")
    return {key: snapshot[key] for key in ("schema_sha256", "sql_dump_sha256")}


def compare_frames(directories, gate_luma=False):
    metadata = {name: load_metadata(path)[0] for name, path in directories.items()}
    first = next(iter(metadata.values()))
    if any(value != first for value in metadata.values()):
        raise ValueError(f"Field order, timing, geometry or calibration differs: {list(directories)}")
    report = {plane: compare_plane(directories, filename, first["video"])
              for plane, filename in PLANES.items()}
    if gate_luma:
        baseline = next(iter(directories.values())) / PLANES["luma"]
        report["luma_gate"] = {
            name: compare_tbc_files(baseline, path / PLANES["luma"], first["video"])
            for name, path in list(directories.items())[1:]
        }
    return report


def require_equal_frames(first, second):
    report = compare_frames({"first": first, "second": second})
    for plane, statistics in report.items():
        if any(result["different_samples"] for result in statistics["comparisons"].values()):
            raise ValueError(f"{plane} differs between {first.name} and {second.name}")


def capture_vhs(cli, fixture, output, backend, version=None):
    output.mkdir(parents=True)
    run_env = clean_decode_environment()
    start = perf_counter()
    console = run([*vhs_command(cli, fixture, backend), "--write_db", "capture"], output, run_env)
    elapsed = perf_counter() - start
    write_text(output / "console.txt", console)
    log = (output / "capture.log").read_text(encoding="utf-8")
    if version:
        verify_ipp_log(log, version)
    elif "Intel IPP DSP backend:" in log:
        raise ValueError("Expected a managed Exact decode, found IPP")
    contract, _ = load_metadata(output)
    database = verify_database(output / "capture.tbc.db", contract["fields"])
    return elapsed, database


@contextmanager
def without_bridge(bridge):
    renamed = bridge.with_suffix(".disabled")
    if renamed.exists():
        raise ValueError(f"Unexpected displaced IPP library {renamed}")
    bridge.rename(renamed)
    try:
        yield
    finally:
        renamed.rename(bridge)


def verify_laserdisc(cli, work):
    fixture = work / "pal-ld.s16"
    generate_pal_rf(fixture, "ld")
    outputs = {}
    for backend in ("exact", "ipp-fast"):
        prefix = work / f"ld-{backend}"
        console = run([*cli_command(cli), "ld", "--pal", "--length", "1", "--threads", "2",
                               "--noEFM", "--disable_analog_audio", "--dsp-backend", backend,
                               fixture, prefix], work, clean_decode_environment())
        write_text(prefix.with_suffix(".console.txt"), console)
        if backend == "ipp-fast":
            verify_ipp_log(prefix.with_suffix(".log").read_text(encoding="utf-8"), IPP_VERSION)
        metadata = read_result(prefix, backend, mode="ld")
        outputs[backend] = (prefix, metadata["videoParameters"])
    exact, video = outputs["exact"]
    ipp, ipp_video = outputs["ipp-fast"]
    keys = ("fieldWidth", "fieldHeight", "numberOfSequentialFields", "activeVideoStart", "activeVideoEnd")
    if any(video[key] != ipp_video[key] for key in keys):
        raise ValueError("LaserDisc IPP field geometry differs from Exact")
    return compare_tbc(exact, ipp, video)


def verify_cvbs(cli, work):
    fixture = work / "pal-cvbs.s16"
    # Same pulse and active-picture geometry as the package fixture on Linux.
    burst = (0, 547, 837, 735, 286, -297, -741, -835, -538)
    with fixture.open("wb") as stream:
        for line in range(TOTAL_LINES):
            samples = pal_line(line)
            if line < 10 or (line - 10) % 313 > 7:
                samples[224:324] = [10000 + burst[index % len(burst)] for index in range(100)]
            stream.write(struct.pack(f"<{len(samples)}h", *samples))

    outputs = {}
    for backend in ("exact", "ipp-fast"):
        prefix = work / f"cvbs-{backend}"
        console = run([*cli_command(cli), "cvbs", "--pal", "--length", "1", "--write_db",
                               "--dsp-backend", backend, fixture, prefix], work, clean_decode_environment())
        write_text(prefix.with_suffix(".console.txt"), console)
        if backend == "ipp-fast":
            verify_ipp_log(prefix.with_suffix(".log").read_text(encoding="utf-8"), IPP_VERSION)
        metadata = read_result(prefix, backend, mode="cvbs")
        outputs[backend] = (prefix, metadata)
    exact, exact_metadata = outputs["exact"]
    ipp, ipp_metadata = outputs["ipp-fast"]
    video = exact_metadata["videoParameters"]
    for key in ("fieldWidth", "fieldHeight", "numberOfSequentialFields", "activeVideoStart", "activeVideoEnd"):
        if video[key] != ipp_metadata["videoParameters"][key]:
            raise ValueError(f"CVBS IPP field geometry differs from Exact at {key}")
    return compare_tbc(exact, ipp, video)


def verify_flac_vhs(cli, fixture, work, exact):
    # The raw RF loader treats 40 kHz mono FLAC as a packed 40 MSPS sample stream.
    encoded = work / "pal-vhs.flac"
    run(["ffmpeg", "-nostdin", "-loglevel", "error", "-f", "s16le", "-ar", "40000", "-ac", "1",
                 "-i", fixture, "-c:a", "flac", encoded], work, clean_decode_environment())
    decoded = work / "flac-exact"
    capture_vhs(cli, encoded, decoded, "exact")
    require_equal_frames(exact, decoded)


def verify_package(package, fixture, work, linux):
    cli = package / "decode"
    paths = {
        name: work / name for name in ("exact", "ipp", "ipp-repeat", "automatic", "fallback")
    }
    work.mkdir(parents=True)
    for name in ("decode", "vhs-decode", "ld-decode", "cvbs-decode", "hifi-decode"):
        run([package / name, "--help"], work, clean_decode_environment())

    databases = {}
    for name, backend in (("exact", "exact"), ("ipp", "ipp-fast"),
                          ("ipp-repeat", "ipp-fast"), ("automatic", None)):
        _, databases[name] = capture_vhs(cli, fixture, paths[name], backend,
                                        IPP_VERSION if name != "exact" else None)
    for name in ("ipp-repeat", "automatic"):
        require_equal_frames(paths["ipp"], paths[name])
        if databases["ipp"] != databases[name]:
            raise ValueError(f"SQLite output differs between explicit IPP and {name}")

    with without_bridge(package / "libvhsdecode_ipp.dylib"):
        capture_vhs(cli, fixture, paths["fallback"], None)
        require_equal_frames(paths["exact"], paths["fallback"])
        unavailable = subprocess.run(
            [*vhs_command(cli, fixture, "ipp-fast"), "explicit-missing-ipp"], cwd=work,
            env=clean_decode_environment(), capture_output=True, text=True, timeout=180)
        diagnostic = unavailable.stdout + unavailable.stderr
        write_text(work / "explicit-missing-ipp.console.txt", diagnostic)
        if unavailable.returncode != 1 or "native library 'vhsdecode_ipp'" not in diagnostic:
            raise ValueError(f"Explicit IPP did not report a missing bridge: {diagnostic}")
        verify_preview(cli, fixture, work / "preview-exact", "exact", clean_decode_environment())
    verify_preview(cli, fixture, work / "preview-ipp", "ipp-fast", clean_decode_environment())
    verify_flac_vhs(cli, fixture, work, paths["exact"])

    timings = {"exact": [], "ipp-fast": []}
    for pair in range(4):
        order = ("exact", "ipp-fast") if pair % 2 == 0 else ("ipp-fast", "exact")
        for backend in order:
            elapsed, _ = capture_vhs(cli, fixture, work / "timing" / f"{pair}-{backend}", backend,
                                     IPP_VERSION if backend == "ipp-fast" else None)
            timings[backend].append(elapsed)
    return {
        "input_sha256": check_fixture(fixture),
        "ipp_version": IPP_VERSION,
        "vhs": compare_frames({"mac-exact": paths["exact"], "mac-ipp": paths["ipp"],
                               "linux-ipp": linux}, gate_luma=True),
        "laserdisc": verify_laserdisc(cli, work),
        "cvbs": verify_cvbs(cli, work),
        "sqlite": databases,
        "elapsed_seconds": timings,
        "median_elapsed_seconds": {name: median(values) for name, values in timings.items()},
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    subcommands = parser.add_subparsers(dest="command", required=True)
    linux = subcommands.add_parser("linux-reference")
    linux.add_argument("cli", type=Path)
    linux.add_argument("fixture", type=Path)
    linux.add_argument("output", type=Path)
    mac = subcommands.add_parser("package")
    for name in ("package", "fixture", "work", "linux"):
        mac.add_argument(name, type=Path)
    args = parser.parse_args()
    fixture = args.fixture.resolve()
    check_fixture(fixture)
    if args.command == "linux-reference":
        linux_version = json.loads(Path(__file__).with_name("linux-ipp-packages.json").read_text(
            encoding="utf-8"))["runtimeVersion"]
        capture_vhs(args.cli.resolve(), fixture, args.output.resolve(), "ipp-fast", linux_version)
    else:
        report = verify_package(args.package.resolve(), fixture, args.work.resolve(), args.linux.resolve())
        output = json.dumps(report, indent=2, allow_nan=False) + "\n"
        write_text(args.work / "report.json", output)
        print(output, end="")


if __name__ == "__main__":
    try:
        main()
    except (KeyError, OSError, ValueError, sqlite3.Error, subprocess.SubprocessError) as error:
        sys.exit(f"Intel macOS package verification failed: {error}")
