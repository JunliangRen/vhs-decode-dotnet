#!/usr/bin/env python3
"""Build and stage the pinned Hi-Fi libsoxr for an ARM64 CLI or test consumer."""

import argparse
import hashlib
from pathlib import Path, PurePosixPath
import platform
import shutil
import subprocess
import tempfile
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
ARCHIVE = ROOT / "third_party/libsoxr/soxr-a66f3ee-source.zip"
SHA256 = "d43f523965810ab91337d86da2ecbffaaeda0001609e48a14bb1fcc8e864d4d2"
TARGETS = {
    "win-arm64": ("Windows", "soxr.dll"),
    "osx-arm64": ("Darwin", "libsoxr.dylib"),
    "linux-arm64": ("Linux", "libsoxr.so"),
}


def extract_sources(directory):
    if hashlib.sha256(ARCHIVE.read_bytes()).hexdigest() != SHA256:
        raise ValueError("Pinned libsoxr source archive SHA-256 differs")
    with ZipFile(ARCHIVE) as archive:
        for member in archive.infolist():
            name = member.filename.replace("\\", "/")
            parts = PurePosixPath(name).parts
            if not parts or parts[0] != "soxr-a66f3ee" or ".." in parts:
                raise ValueError(f"Invalid libsoxr source entry {member.filename!r}")
            target = directory.joinpath(*parts)
            if name.endswith("/"):
                target.mkdir(parents=True, exist_ok=True)
            else:
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.read(member))
    return directory / "soxr-a66f3ee"


def build(rid):
    host, library = TARGETS[rid]
    if platform.system() != host or (host != "Windows" and platform.machine().lower() not in ("arm64", "aarch64")):
        raise ValueError(f"{rid} requires a {host} host and an ARM64 toolchain")
    stage = ROOT / "artifacts/native/Release" / rid
    stage.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="vhs-soxr-") as scratch:
        directory = Path(scratch)
        source = extract_sources(directory / "src")
        build_root = directory / "build"
        prefix = directory / "install"
        target = ["-A", "ARM64"] if host == "Windows" else []
        subprocess.run(["cmake", "-S", str(source), "-B", str(build_root), *target,
                        f"-DCMAKE_INSTALL_PREFIX={prefix}", "-DCMAKE_BUILD_TYPE=Release",
                        "-DCMAKE_POLICY_VERSION_MINIMUM=3.5", "-DBUILD_SHARED_LIBS=ON",
                        "-DBUILD_TESTS=OFF", "-DBUILD_LSR_TESTS=OFF", "-DWITH_OPENMP=OFF"], check=True)
        subprocess.run(["cmake", "--build", str(build_root), "--config", "Release", "--parallel", "4"], check=True)
        subprocess.run(["cmake", "--install", str(build_root), "--config", "Release"], check=True)
        outputs = list(prefix.rglob(library))
        if len(outputs) != 1 or not outputs[0].is_file():
            raise ValueError(f"Expected one native {library} in {prefix}, found {outputs}")
        shutil.copyfile(outputs[0].resolve(strict=True), stage / library)
    print(stage / library)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("runtime_identifier", choices=TARGETS)
    build(parser.parse_args().runtime_identifier)
