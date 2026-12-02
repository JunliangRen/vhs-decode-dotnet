#!/usr/bin/env python3
"""Read the release platform contract and verify the Realtime NuGet assets."""

import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import shutil
import sys
from xml.etree import ElementTree
from zipfile import BadZipFile, ZipFile


MANIFEST = Path(__file__).with_name("ReleasePlatforms.props")
LIBRARY_NAMES = {
    "win": "vhsdecode_realtime_preview.dll",
    "linux": "libvhsdecode_realtime_preview.so",
    "osx": "libvhsdecode_realtime_preview.dylib",
}


def load_platforms(path=MANIFEST):
    root = ElementTree.parse(path).getroot()
    if (root.tag != "Project" or root.attrib
            or [child.tag for child in root] != ["ItemGroup"] or root[0].attrib):
        raise ValueError("Expected an MSBuild Project with one ItemGroup")

    platforms = {}
    for item in root[0]:
        known = {"Include", "CliPackage", "RealtimeLibrary", "RealtimeRunner",
                 "RealtimePerformanceRunner", "LinuxGlibc"}
        if item.tag != "ReleasePlatform" or len(item) or set(item.attrib) - known:
            raise ValueError(f"Invalid release platform entry: {item.attrib}")
        rid = item.get("Include", "")
        parts = re.fullmatch(r"(win|linux|osx)-(x64|arm64)", rid)
        if not parts or rid in platforms:
            raise ValueError(f"Invalid or duplicate release RID: {rid}")
        os_name, arch = parts.groups()
        cli = item.get("CliPackage")
        library = item.get("RealtimeLibrary")
        runner = item.get("RealtimeRunner")
        performance_runner = item.get("RealtimePerformanceRunner")
        glibc = item.get("LinuxGlibc")
        if cli not in (None, "true") or not (cli or library):
            raise ValueError(f"{rid}: expected a supported release product")
        if library is not None:
            if library != LIBRARY_NAMES[os_name] or not re.fullmatch(r"[a-z0-9.-]+", runner or ""):
                raise ValueError(f"{rid}: invalid Realtime library or runner")
        elif runner is not None:
            raise ValueError(f"{rid}: Realtime runner requires a Realtime library")
        if performance_runner is not None and (
                library is None or not re.fullmatch(r"[a-z0-9.-]+", performance_runner)
                or performance_runner == runner):
            raise ValueError(f"{rid}: expected a distinct Realtime performance runner")
        if os_name == "linux":
            if not re.fullmatch(r"[0-9]+\.[0-9]+", glibc or ""):
                raise ValueError(f"{rid}: requires a glibc baseline")
        elif glibc is not None:
            raise ValueError(f"{rid}: glibc baseline only applies to Linux")
        platforms[rid] = {
            "rid": rid,
            "arch": arch,
            "cli": cli == "true",
            "library": library,
            "runner": runner,
            "performance_runner": performance_runner,
            "glibc": glibc,
        }

    if not any(p["cli"] for p in platforms.values()) or not any(p["library"] for p in platforms.values()):
        raise ValueError("Expected both CLI and Realtime release platforms")
    return platforms


def require_cli_release(platforms, rid):
    if not platforms.get(rid, {}).get("cli"):
        raise ValueError(f"{rid} is not a CLI release platform")


def realtime_matrix(platforms):
    return {"include": [
        {key: item[key] or "" for key in ("rid", "arch", "runner", "library", "glibc")}
        for item in platforms.values() if item["library"]
    ]}


def realtime_consumer_matrix(platforms):
    rows = []
    for build in realtime_matrix(platforms)["include"]:
        performance_runner = platforms[build["rid"]]["performance_runner"]
        if performance_runner:
            rows.append(dict(build, require_realtime=False))
        rows.append(dict(build, runner=performance_runner or build["runner"], require_realtime=True))
    return {"include": rows}


def stage_native_assets(platforms, download_root, native_root):
    assets = [
        (download_root / f"realtime-native-{rid}" / item["library"], native_root / rid / item["library"])
        for rid, item in platforms.items() if item["library"]
    ]
    for source, _ in assets:
        if not source.is_file() or source.stat().st_size == 0:
            raise ValueError(f"Missing or empty native artifact: {source}")
    for source, destination in assets:
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, destination)


def sha256(stream):
    digest = hashlib.sha256()
    for block in iter(lambda: stream.read(1024 * 1024), b""):
        digest.update(block)
    return digest.digest()


def verify_package(platforms, path, native_root):
    expected = {
        f"runtimes/{rid}/native/{item['library']}": native_root / rid / item["library"]
        for rid, item in platforms.items() if item["library"]
    }
    with ZipFile(path) as package:
        actual = Counter(
            name for name in package.namelist()
            if name.startswith("runtimes/") and not name.endswith("/")
        )
        if actual != Counter(expected.keys()):
            missing = sorted(expected.keys() - actual.keys())
            unexpected = sorted(actual.keys() - expected.keys())
            duplicates = sorted(name for name, count in actual.items() if count > 1)
            raise ValueError(
                f"Unexpected runtime assets. Missing: {missing}; unexpected: {unexpected}; duplicates: {duplicates}"
            )
        for name, source in expected.items():
            try:
                with source.open("rb") as staged, package.open(name) as packed:
                    if (package.getinfo(name).file_size == 0
                            or sha256(staged) != sha256(packed)):
                        raise ValueError(f"Packaged native asset differs from the staged artifact: {name}")
            except FileNotFoundError as error:
                raise ValueError(f"Missing staged native artifact: {source}") from error


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("matrix")
    commands.add_parser("consumer-matrix")
    stage = commands.add_parser("stage")
    stage.add_argument("downloads", type=Path)
    stage.add_argument("native_root", type=Path)
    package = commands.add_parser("package")
    package.add_argument("path", type=Path)
    package.add_argument("native_root", type=Path)
    options = parser.parse_args()
    try:
        platforms = load_platforms()
        if options.command == "matrix":
            print(json.dumps(realtime_matrix(platforms), separators=(",", ":")))
        elif options.command == "consumer-matrix":
            print(json.dumps(realtime_consumer_matrix(platforms), separators=(",", ":")))
        elif options.command == "stage":
            stage_native_assets(platforms, options.downloads, options.native_root)
        else:
            verify_package(platforms, options.path, options.native_root)
    except (BadZipFile, ElementTree.ParseError, OSError, ValueError) as error:
        print(f"Release platforms: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
