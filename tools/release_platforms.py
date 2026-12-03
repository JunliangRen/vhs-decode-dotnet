#!/usr/bin/env python3
"""Read the release platform contract and verify the Realtime NuGet assets."""

import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import re
import shutil
import struct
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


def is_elf_shared_library(stream, header, size):
    program_offset, = struct.unpack_from("<Q", header, 32)
    entry_size, count = struct.unpack_from("<HH", header, 54)
    if entry_size != 56 or count == 0 or not (64 <= program_offset <= size - entry_size * count):
        return False

    dynamic_table = None
    for index in range(count):
        stream.seek(program_offset + index * entry_size)
        segment = stream.read(entry_size)
        if len(segment) != entry_size:
            return False
        kind, _, offset, _, _, stored_size = struct.unpack_from("<IIQQQQ", segment)
        if kind == 3:  # PT_INTERP
            return False
        if kind == 2:  # PT_DYNAMIC
            if dynamic_table is not None or stored_size < 16 or stored_size % 16 or offset > size - stored_size:
                return False
            dynamic_table = offset, stored_size

    if dynamic_table is None:
        return False

    offset, stored_size = dynamic_table
    stream.seek(offset)
    for _ in range(stored_size // 16):
        entry = stream.read(16)
        if len(entry) != 16:
            return False
        tag, value = struct.unpack("<QQ", entry)
        if tag == 0x6FFFFFFB and value & 0x08000000:  # DT_FLAGS_1 and DF_1_PIE
            return False
        if tag == 0:  # DT_NULL
            return True
    return False


def verify_native_image(stream, rid, size):
    """Check the library kind and machine recorded in a RID-specific native image."""
    os_name, arch = rid.split("-")
    header = stream.read(64)
    valid = False
    if os_name == "win" and len(header) == 64 and header[:2] == b"MZ":
        pe, = struct.unpack_from("<I", header, 60)
        if 64 <= pe <= size - 26:
            stream.seek(pe)
            coff = stream.read(26)
            if len(coff) == 26 and coff[:4] == b"PE\0\0":
                machine, = struct.unpack_from("<H", coff, 4)
                optional_size, flags, magic = struct.unpack_from("<HHH", coff, 20)
                valid = (machine == {"x64": 0x8664, "arm64": 0xAA64}[arch]
                         and bool(flags & 0x2000) and magic == 0x20B
                         and 2 <= optional_size <= size - pe - 24)
    elif os_name == "linux" and len(header) == 64 and header[:7] == b"\x7fELF\x02\x01\x01":
        kind, machine = struct.unpack_from("<HH", header, 16)
        valid = (kind == 3 and machine == {"x64": 62, "arm64": 183}[arch]
                 and is_elf_shared_library(stream, header, size))
    elif os_name == "osx" and len(header) >= 32:
        magic, machine, _, kind = struct.unpack_from("<IIII", header)
        valid = (magic == 0xFEEDFACF and kind == 6
                 and machine == {"x64": 0x01000007, "arm64": 0x0100000C}[arch])
    if not valid:
        raise ValueError(f"{rid}: packaged native asset is not a matching 64-bit dynamic library")


def verify_package(platforms, path, native_root):
    expected = {
        f"runtimes/{rid}/native/{item['library']}": (rid, native_root / rid / item["library"])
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
        for name, (rid, source) in expected.items():
            try:
                with source.open("rb") as staged, package.open(name) as packed:
                    size = package.getinfo(name).file_size
                    if size == 0 or sha256(staged) != sha256(packed):
                        raise ValueError(f"Packaged native asset differs from the staged artifact: {name}")
                    packed.seek(0)
                    verify_native_image(packed, rid, size)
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
