#!/usr/bin/env python3
"""Build and package the native Intel macOS file decoder."""

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
from urllib.request import urlopen
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parent.parent
MANIFEST = ROOT / "tools/macos-native-packages.json"
RID = "osx-x64"
MINIMUM_MACOS = "15.0"
ARTIFACTS = ROOT / "artifacts"
STAGE = ARTIFACTS / "native/Release" / RID
TEST_STAGE = ARTIFACTS / "native/Tests" / RID / "ipp-probe-fixtures"
DOWNLOADS = ARTIFACTS / "downloads" / RID
RELEASE = ARTIFACTS / "release"
PACKAGE_NAME = f"vhs-decode-dotnet-{RID}"
ALIASES = ("decode", "vhs-decode", "ld-decode", "cvbs-decode", "hifi-decode")
NATIVE_LIBRARIES = ("libsndfile.dylib", "libsoxr.dylib", "libvhsdecode_ipp.dylib")
RUNTIME_PACKS = (f"Microsoft.NETCore.App.Runtime.{RID}", f"Microsoft.AspNetCore.App.Runtime.{RID}")


def run(*arguments, env=None):
    subprocess.run([str(arg) for arg in arguments], cwd=ROOT, env=env, check=True)


def capture(*arguments):
    return subprocess.check_output([str(arg) for arg in arguments], cwd=ROOT, text=True).strip()


def require_intel_macos():
    if (platform.system(), platform.machine()) != ("Darwin", "x86_64"):
        raise ValueError("Run this build on native Intel macOS.")
    if capture("sysctl", "-in", "sysctl.proc_translated") == "1":
        raise ValueError("Use an Intel Mac or Intel macOS runner for this build.")
    if "Architecture: x64" not in capture("dotnet", "--info"):
        raise ValueError("Use the x64 .NET SDK on the Intel macOS runner.")


def sha256(path):
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def check_hash(path, expected):
    actual = sha256(path)
    if actual != expected:
        raise ValueError(f"{path.name}: SHA-256 {actual} differs from {expected}")


def download(package):
    DOWNLOADS.mkdir(parents=True, exist_ok=True)
    path = DOWNLOADS / package["name"]
    if path.exists():
        check_hash(path, package["sha256"])
        return path
    with tempfile.TemporaryDirectory(dir=DOWNLOADS) as temporary:
        candidate = Path(temporary) / path.name
        with urlopen(package["url"], timeout=120) as response, candidate.open("wb") as stream:
            shutil.copyfileobj(response, stream)
        check_hash(candidate, package["sha256"])
        candidate.replace(path)
    return path


def extract_ipp(archive, prefix, kind, licenses):
    with ZipFile(archive) as wheel:
        for member in wheel.namelist():
            parts = PurePosixPath(member).parts
            if len(parts) == 2 and parts[0].endswith(".dist-info") and "LICENSE" in parts[1].upper():
                (licenses / f"{kind}-{parts[1]}").write_bytes(wheel.read(member))
            if len(parts) < 4 or not parts[0].endswith(".data") or parts[1] != "data":
                continue
            expected = {"headers": "include", "static": "lib"}[kind]
            if parts[2] != expected or member.endswith("/"):
                continue
            if any(part in (".", "..") for part in parts):
                raise ValueError(f"Invalid IPP package entry {member}")
            destination = prefix.joinpath(*parts[2:])
            destination.parent.mkdir(parents=True, exist_ok=True)
            with wheel.open(member) as source, destination.open("wb") as target:
                shutil.copyfileobj(source, target)


def cmake_build(source, build, options, env=None):
    run("cmake", "-S", source, "-B", build, "-G", "Ninja",
        "-DCMAKE_BUILD_TYPE=Release", "-DCMAKE_OSX_ARCHITECTURES=x86_64",
        f"-DCMAKE_OSX_DEPLOYMENT_TARGET={MINIMUM_MACOS}",
        "-DCMAKE_POLICY_VERSION_MINIMUM=3.5", *options, env=env)
    run("cmake", "--build", build, "--parallel", env=env)


def build_codecs(work, packages, stage):
    sources = work / "sources"
    prefix = work / "prefix"
    pkg_config = str(prefix / "lib/pkgconfig")
    environment = {**os.environ, "PKG_CONFIG_PATH": pkg_config, "PKG_CONFIG_LIBDIR": pkg_config}
    common = [f"-DCMAKE_INSTALL_PREFIX={prefix}", "-DCMAKE_INSTALL_LIBDIR=lib",
              "-DCMAKE_POSITION_INDEPENDENT_CODE=ON", f"-DCMAKE_PREFIX_PATH={prefix}"]
    options = {
        "ogg": ["-DBUILD_TESTING=OFF", "-DINSTALL_DOCS=OFF"],
        "vorbis": ["-DBUILD_TESTING=OFF", "-DBUILD_EXAMPLES=OFF"],
        "opus": ["-DOPUS_BUILD_TESTING=OFF", "-DOPUS_BUILD_PROGRAMS=OFF", "-DOPUS_BUILD_EXAMPLES=OFF"],
        "flac": ["-DBUILD_CXXLIBS=OFF", "-DBUILD_PROGRAMS=OFF", "-DBUILD_EXAMPLES=OFF",
                 "-DBUILD_TESTING=OFF", "-DBUILD_DOCS=OFF", "-DINSTALL_MANPAGES=OFF", "-DWITH_OGG=ON"],
        "sndfile": ["-DBUILD_PROGRAMS=OFF", "-DBUILD_EXAMPLES=OFF", "-DBUILD_TESTING=OFF",
                    "-DBUILD_REGTEST=OFF", "-DENABLE_EXTERNAL_LIBS=ON", "-DENABLE_MPEG=OFF"],
    }
    source_stage = stage / "licenses/codec-sources"
    source_stage.mkdir(parents=True)
    for name, specific_options in options.items():
        archive = download(packages["codecs"][name])
        with tarfile.open(archive) as tar:
            tar.extractall(sources, filter="data")
        shutil.copy2(archive, source_stage / archive.name)
        source = sources / archive.name.rsplit(".tar.", 1)[0]
        build = work / name
        shared = "ON" if name == "sndfile" else "OFF"
        cmake_build(source, build, [*common, f"-DBUILD_SHARED_LIBS={shared}", *specific_options], environment)
        run("cmake", "--install", build, env=environment)

    soxr_source = ROOT / "third_party/libsoxr/soxr-a66f3ee-source.zip"
    check_hash(soxr_source, packages["soxrSha256"])
    # The tracked source uses Windows path separators in some ZIP entries.
    with ZipFile(soxr_source) as archive:
        for member in archive.infolist():
            archive_name = member.filename.replace("\\", "/")
            parts = PurePosixPath(archive_name).parts
            if not parts or parts[0] != "soxr-a66f3ee" or ".." in parts:
                raise ValueError(f"Invalid libsoxr source entry {member.filename}")
            destination = sources.joinpath(*parts)
            if archive_name.endswith("/"):
                destination.mkdir(parents=True, exist_ok=True)
            else:
                destination.parent.mkdir(parents=True, exist_ok=True)
                destination.write_bytes(archive.read(member))
    shutil.copy2(soxr_source, source_stage / soxr_source.name)
    soxr_build = work / "soxr"
    cmake_build(sources / "soxr-a66f3ee", soxr_build, [
        *common, "-DBUILD_SHARED_LIBS=ON", "-DBUILD_TESTS=OFF", "-DBUILD_LSR_TESTS=OFF",
        "-DWITH_OPENMP=OFF",
    ], environment)
    run("cmake", "--install", soxr_build, env=environment)
    for name in NATIVE_LIBRARIES[:2]:
        shutil.copy2(prefix / "lib" / name, stage / name)


def build_ipp(work, packages, stage, fixtures):
    licenses = stage / "licenses/intel-ipp"
    licenses.mkdir(parents=True)
    prefix = work / "ipp"
    for kind, package in packages["ipp"].items():
        extract_ipp(download(package), prefix, kind, licenses)
        if not list(licenses.glob(f"{kind}-LICENSE*")):
            raise ValueError(f"Missing license in the Intel IPP {kind} package")

    build = work / "ipp-build"
    cmake_build(ROOT / "src/VHSDecode.Ipp.Native", build, [
        f"-DIPP_ROOT={prefix}", f"-DCMAKE_INSTALL_PREFIX={prefix}", "-DBUILD_TESTING=ON",
    ])
    run("ctest", "--test-dir", build, "--output-on-failure")
    run("cmake", "--install", build)
    shutil.copy2(prefix / "lib" / NATIVE_LIBRARIES[2], stage / NATIVE_LIBRARIES[2])
    shutil.copytree(build / "probe-fixtures", fixtures)


def library_paths(otool_output):
    return [line.strip().split(" (", 1)[0] for line in otool_output.splitlines()
            if line.startswith(("\t", " "))]


def validate_library_paths(paths, local_libraries):
    for path in paths:
        if path.startswith(("/usr/lib/", "/System/Library/")):
            continue
        for prefix in ("@rpath/", "@loader_path/", "@executable_path/"):
            if path.startswith(prefix) and path[len(prefix):] in local_libraries:
                break
        else:
            raise ValueError(f"Unexpected Mach-O load path: {path}")


def audit_load_commands(output):
    minimum = None
    for command in re.split(r"(?m)^Load command \d+\s*$", output):
        if re.search(r"(?m)^\s*cmd LC_RPATH$", command):
            path = re.search(r"(?m)^\s*path (.+) \(offset \d+\)$", command)
            if not path or path.group(1).rstrip("/") not in ("@loader_path", "@executable_path"):
                raise ValueError(f"Unexpected Mach-O run path: {command.strip()}")
        if re.search(r"(?m)^\s*cmd LC_BUILD_VERSION$", command):
            if not re.search(r"(?mi)^\s*platform (macos|1)$", command):
                raise ValueError("Mach-O image does not target macOS")
            minimum = re.search(r"(?m)^\s*minos ([\d.]+)$", command)
        elif re.search(r"(?m)^\s*cmd LC_VERSION_MIN_MACOSX$", command):
            minimum = re.search(r"(?m)^\s*version ([\d.]+)$", command)
    if not minimum:
        raise ValueError("Missing Mach-O macOS deployment target")
    version = tuple(map(int, minimum.group(1).split(".")))
    target = tuple(map(int, MINIMUM_MACOS.split(".")))
    if (version + (0, 0, 0))[:3] > (target + (0, 0, 0))[:3]:
        raise ValueError(f"Mach-O requires macOS {minimum.group(1)}, expected {MINIMUM_MACOS} or earlier")


def audit_binaries(directory, filenames):
    libraries = {path.name for path in directory.glob("*.dylib")}
    for filename in filenames:
        path = directory / filename
        if "x86_64" not in capture("lipo", "-archs", path).split():
            raise ValueError(f"Missing x86-64 slice: {path}")
        validate_library_paths(library_paths(capture("otool", "-arch", "x86_64", "-L", path)), libraries)
        audit_load_commands(capture("otool", "-arch", "x86_64", "-l", path))


def audit_ipp_exports(path):
    header = ROOT / "src/VHSDecode.Ipp.Native/include/vhsdecode_ipp.h"
    expected = {"_" + name for name in re.findall(r"\b(vhsdecode_ipp_\w+)\s*\(",
                                                  header.read_text(encoding="utf-8"))}
    actual = set(capture("nm", "-arch", "x86_64", "-gUj", path).splitlines())
    if actual != expected:
        raise ValueError(f"Unexpected IPP bridge exports: missing {expected - actual}, extra {actual - expected}")


def build_native():
    packages = json.loads(MANIFEST.read_text(encoding="utf-8"))
    ARTIFACTS.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ARTIFACTS, prefix="macos-x64-native-") as temporary:
        work = Path(temporary)
        stage = work / "stage"
        fixtures = work / "fixtures"
        build_codecs(work, packages, stage)
        build_ipp(work, packages, stage, fixtures)
        for name in NATIVE_LIBRARIES:
            path = stage / name
            run("install_name_tool", "-id", f"@rpath/{name}", path)
            run("codesign", "--force", "--sign", "-", path)
        audit_binaries(stage, NATIVE_LIBRARIES)
        audit_ipp_exports(stage / NATIVE_LIBRARIES[2])
        shutil.copy2(MANIFEST, stage / "licenses" / MANIFEST.name)
        for source, destination in ((fixtures, TEST_STAGE), (stage, STAGE)):
            destination.parent.mkdir(parents=True, exist_ok=True)
            if destination.exists():
                shutil.rmtree(destination)
            source.replace(destination)


def copy_runtime_notices(assets_path, licenses):
    assets = json.loads(assets_path.read_text(encoding="utf-8-sig"))
    resolved = {item["name"]: item["version"] for framework in assets["project"]["frameworks"].values()
                for item in framework.get("downloadDependencies", [])}
    for name in RUNTIME_PACKS:
        version = re.fullmatch(r"\[([^,]+),\s*\1\]", resolved.get(name, ""))
        if not version:
            raise ValueError(f"Missing resolved runtime pack {name}")
        identity = Path(name.lower()) / version.group(1)
        pack = next((Path(folder) / identity for folder in assets["packageFolders"]
                     if (Path(folder) / identity).is_dir()), None)
        if pack is None:
            raise ValueError(f"Missing restored runtime pack {identity}")
        destination = licenses / "dotnet" / name
        destination.mkdir(parents=True)
        files = {path.name.lower(): path for path in pack.iterdir() if path.is_file()}
        for filename in ("license.txt", "third-party-notices.txt"):
            shutil.copy2(files[filename], destination / files[filename].name)


def package():
    RELEASE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ARTIFACTS, prefix="macos-x64-package-") as temporary:
        root = Path(temporary) / PACKAGE_NAME
        run("dotnet", "publish", ROOT / "src/VHSDecode.Cli/VHSDecode.Cli.csproj",
            "-c", "Release", "-r", RID, "--self-contained", "true", "-o", root)
        for filename in (*ALIASES, *NATIVE_LIBRARIES, "libe_sqlite3.dylib"):
            if not (root / filename).is_file():
                raise ValueError(f"Missing packaged file {filename}")
        for name in ALIASES:
            (root / name).chmod(0o755)
        native_files = [*ALIASES, *(path.name for path in root.glob("*.dylib"))]
        if (root / "createdump").is_file():
            native_files.append("createdump")
        audit_binaries(root, native_files)
        for filename in ("LICENSE", "THIRD-PARTY-NOTICES.md"):
            shutil.copy2(ROOT / filename, root / filename)
        shutil.copy2(ROOT / "docs/MACOS_X64.md", root / "README-OSX-X64.md")
        licenses = root / "licenses"
        licenses.mkdir(exist_ok=True)
        shutil.copytree(STAGE / "licenses", licenses, dirs_exist_ok=True)
        copy_runtime_notices(ROOT / "src/VHSDecode.Cli/obj/project.assets.json", licenses)
        managed = licenses / "managed-nuget"
        managed.mkdir()
        sources = json.loads(MANIFEST.read_text(encoding="utf-8"))["managedNotices"]
        for source in sources:
            archive = download(source)
            shutil.copy2(archive, managed / archive.name)
        for name in ("libsndfile", "libsoxr", "licenses"):
            shutil.copytree(ROOT / "third_party" / name, licenses / name,
                            ignore=shutil.ignore_patterns("*.zip"))
        archive = Path(temporary) / (PACKAGE_NAME + ".tar.gz")
        with tarfile.open(archive, "w:gz") as tar:
            tar.add(root, arcname=PACKAGE_NAME)
        target = RELEASE / archive.name
        archive.replace(target)
        digest = sha256(target)
        target.with_name(target.name + ".sha256").write_text(
            f"{digest}  {target.name}\n", encoding="utf-8", newline="\r\n")
        print(target)


def main():
    from release_platforms import load_platforms, require_cli_release

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("native", "package"))
    args = parser.parse_args()
    require_cli_release(load_platforms(), RID)
    require_intel_macos()
    if args.command == "native":
        build_native()
    else:
        package()


if __name__ == "__main__":
    try:
        main()
    except (KeyError, OSError, ValueError, subprocess.SubprocessError) as error:
        sys.exit(f"Intel macOS build failed: {error}")
