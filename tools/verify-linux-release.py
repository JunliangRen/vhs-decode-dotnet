#!/usr/bin/env python3
"""Exercise real VHS/LD IPP from an extracted, self-contained Linux package."""

import argparse
import json
from pathlib import Path
import sqlite3
import subprocess
import sys

from pal_rf_capture import clean_environment, compare_tbc, read_result, run, verify_chroma
from pal_rf_fixture import generate_pal_rf, sha256
import sqlite_compatibility

IPP_VERSION = json.loads(Path(__file__).with_name("linux-ipp-packages.json").read_text(encoding="utf-8"))["runtimeVersion"]


def decode_arguments(root, mode, backend, input_path, prefix):
    # LaserDisc does not accept the VHS overwrite/write_db command surface.
    mode_options = ["--overwrite", "--write_db"] if mode == "vhs" else ["--noEFM", "--disable_analog_audio"]
    return [root / f"{mode}-decode", "--pal", "--length", "1", "--threads", "2",
            *mode_options, "--dsp-backend", backend, input_path, prefix]


def verify(root, work):
    root = root.resolve()
    work.mkdir(parents=True, exist_ok=True)
    # Commands intentionally run outside the package, in a directory containing spaces.
    cwd = work / "unrelated working directory"
    cwd.mkdir(exist_ok=True)
    environment = clean_environment()
    for name in ("decode", "vhs-decode", "ld-decode", "cvbs-decode", "hifi-decode"):
        run([root / name, "--help"], cwd, environment)
    results = {}
    for mode in ("vhs", "ld"):
        input_path = (work / f"pal-{mode}.s16").resolve()
        generate_pal_rf(input_path, mode)
        prefixes = {}
        metadata_by_label = {}
        for label, backend, extra, provider in (
            ("exact", "exact", [], None),
            ("ipp", "ipp-fast", [], None),
            ("ipp-repeat", "ipp-fast", [], None),
        ):
            prefix = (work / f"{mode}-{label}").resolve()
            output = run(decode_arguments(root, mode, backend, input_path, prefix), cwd, environment)
            if backend == "ipp-fast" and f"Intel IPP DSP backend: {IPP_VERSION} " not in Path(str(prefix) + ".log").read_text():
                raise ValueError(f"Decode did not initialize the pinned Linux IPP runtime: {prefix}")
            (work / f"{mode}-{label}.console.txt").write_bytes(output.replace("\r\n", "\n").replace("\n", "\r\n").encode())
            metadata_by_label[label] = read_result(prefix, backend, provider, mode)
            prefixes[label] = prefix
        repeated_suffixes = (".tbc", ".tbc.json") + (("_chroma.tbc",) if mode == "vhs" else ())
        for suffix in repeated_suffixes:
            if sha256(Path(str(prefixes["ipp"]) + suffix)) != sha256(Path(str(prefixes["ipp-repeat"]) + suffix)):
                raise ValueError(f"IPP repeated decode is nondeterministic: {mode}{suffix}")
        database = sqlite_compatibility.compare_databases(
            Path(str(prefixes["ipp"]) + ".tbc.db"),
            Path(str(prefixes["ipp-repeat"]) + ".tbc.db"))
        if metadata_by_label["exact"] != metadata_by_label["ipp"]:
            raise ValueError(f"Exact/IPP field timing, geometry or metadata differs: {mode}")
        results[mode] = {"input_sha256": sha256(input_path),
                         "ipp_database": database,
                         "exact_vs_ipp": compare_tbc(prefixes["exact"], prefixes["ipp"], metadata_by_label["exact"]["videoParameters"]),
                         "ipp_tbc_sha256": sha256(Path(str(prefixes["ipp"]) + ".tbc"))}
        if mode == "vhs":
            results[mode]["ipp_chroma_sha256"] = verify_chroma(prefixes["ipp"], metadata_by_label["ipp"]["videoParameters"])
    # Automatic and explicit float32 providers must both work with the packaged runtime.
    for label, extra, provider in (
        ("auto", [], "ipp"), ("managed", ["--approx-provider", "managed"], "managed"),
        ("explicit-ipp", ["--approx-provider", "ipp"], "ipp"),
    ):
        prefix = (work / f"vhs-approx-{label}").resolve()
        run([root / "vhs-decode", "--pal", "--length", "1", "--threads", "2", "--overwrite",
             "--write_db", "--dsp-backend", "approx-fast", *extra,
             (work / "pal-vhs.s16").resolve(), prefix], cwd, environment)
        read_result(prefix, "approx-fast", provider)
    results["approx_providers"] = ["auto:ipp", "explicit:ipp", "explicit:managed"]
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("work", type=Path)
    options = parser.parse_args()
    try:
        result = verify(options.package, options.work.resolve())
        text = json.dumps(result, indent=2, sort_keys=True) + "\n"
        (options.work / "IPP-SMOKE.json").write_bytes(text.replace("\n", "\r\n").encode())
        print(text, end="")
    except (ValueError, OSError, sqlite3.Error, subprocess.TimeoutExpired) as error:
        print(f"Linux IPP package smoke failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
