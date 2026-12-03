"""Validated input and build contracts for a same-host RF regression run."""

from dataclasses import dataclass
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import stat

CUDA_BRIDGE = "vhsdecode_cuda_fast.dll"


FORBIDDEN_ARGUMENTS = {
    "-", "--", "--dsp-backend", "--preview-server", "--params_file", "--write-test-ldf",
    "--gnrc", "--gnuradio_rf_afe", "-h", "--help", "-v", "--version",
}
ARTIFACT_SUFFIX = re.compile(r"[._][A-Za-z0-9][A-Za-z0-9._-]*\Z")
CASE_NAME = re.compile(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\Z")
DIAGNOSTICS = frozenset({".log", ".process.jsonl"})


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON property: {key}")
        result[key] = value
    return result


def invalid_constant(value):
    raise ValueError(f"Invalid JSON number: {value}")


def read_json(path):
    with path.open(encoding="utf-8-sig") as stream:
        return json.load(stream, object_pairs_hook=unique_object, parse_constant=invalid_constant)


def check_object(value, required, optional, name):
    if not isinstance(value, dict):
        raise ValueError(f"{name} must be an object")
    missing = set(required) - value.keys()
    unknown = value.keys() - set(required) - set(optional)
    if missing or unknown:
        raise ValueError(f"{name}: missing {sorted(missing)}, unknown {sorted(unknown)}")
    return value


def check_text(value, name):
    if not isinstance(value, str) or not value.strip() or "\0" in value:
        raise ValueError(f"{name} must be a nonempty string")
    return value


def check_tokens(value, name):
    if not isinstance(value, list):
        raise ValueError(f"{name} must be an array of argument strings")
    return tuple(check_text(token, name) for token in value)


def check_integer(value, minimum, maximum, name):
    if type(value) is not int or not minimum <= value <= maximum:
        raise ValueError(f"{name} must be an integer between {minimum} and {maximum}")
    return value


def check_decimal(value, minimum, maximum, name):
    if type(value) not in (float, int) or not minimum <= value <= maximum or not math.isfinite(value):
        raise ValueError(f"{name} must be a finite number between {minimum} and {maximum}")
    return float(value)


def check_digest(value, length, name):
    if not isinstance(value, str) or not re.fullmatch(rf"[0-9a-fA-F]{{{length}}}", value):
        raise ValueError(f"{name} must have {length} hexadecimal digits")
    return value.lower()


def is_link(info):
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def checked_path(path):
    path = Path(os.path.abspath(path))
    for member in (*reversed(path.parents), path):
        if is_link(member.lstat()):
            raise ValueError(f"Symbolic links and reparse points are not supported: {member}")
    return path


def file_stamp(path):
    info = path.lstat()
    if is_link(info) or not stat.S_ISREG(info.st_mode):
        raise ValueError(f"Expected a regular file: {path}")
    return (info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, stat.S_IMODE(info.st_mode))


def fingerprint(path):
    before = file_stamp(path)
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(block)
    if before != file_stamp(path):
        raise ValueError(f"File changed while hashing: {path}")
    return FileIdentity(path, before, digest.hexdigest())


@dataclass(frozen=True)
class FileIdentity:
    path: Path
    stamp: tuple
    sha256: str

    def verify_stamp(self):
        if self.stamp != file_stamp(self.path):
            raise ValueError(f"File changed during the benchmark: {self.path}")

    def report(self):
        return {"path": str(self.path), "bytes": self.stamp[2], "sha256": self.sha256}


def build_files(directory):
    files = {}
    directories = set()
    for folder, names, filenames in os.walk(directory, onerror=_raise_walk_error):
        folder = Path(folder)
        for name in names:
            child = folder / name
            if is_link(child.lstat()):
                raise ValueError(f"Unexpected directory link in build: {child}")
            directories.add(child.relative_to(directory).as_posix())
        for name in filenames:
            child = folder / name
            files[child.relative_to(directory).as_posix()] = fingerprint(child)
    return files, directories


def _raise_walk_error(error):
    raise error


@dataclass(frozen=True)
class Build:
    directory: Path
    entry: str
    commit: str
    files: dict
    directories: set

    def verify(self):
        files, directories = build_files(self.directory)
        if directories != self.directories or files != self.files:
            raise ValueError(f"Build changed during the benchmark: {self.directory}")

    def report(self):
        contents = {name: identity.report() for name, identity in sorted(self.files.items())}
        return {"directory": str(self.directory), "entry": self.entry, "declared_commit": self.commit,
                "files": contents, "directories": sorted(self.directories)}


def load_build(base, value, name):
    check_object(value, ("directory", "entry", "commit"), (), name)
    directory = checked_path(base / check_text(value["directory"], f"{name}.directory"))
    if not directory.is_dir():
        raise ValueError(f"{name}.directory must be a build directory")
    entry = check_text(value["entry"], f"{name}.entry")
    if Path(entry).name != entry or not re.fullmatch(r"[A-Za-z0-9_.-]+", entry):
        raise ValueError(f"{name}.entry must be a filename directly in the build directory")
    commit = check_digest(value["commit"], 40, f"{name}.commit")
    files, directories = build_files(directory)
    if entry not in files:
        raise ValueError(f"Build entry not found: {directory / entry}")
    return Build(directory, entry, commit, files, directories)


@dataclass(frozen=True)
class Output:
    fields: int
    required: frozenset
    optional: frozenset
    sequence: str
    allow_empty: frozenset


def artifact_suffixes(value, name):
    tokens = check_tokens(value, name)
    if (len(set(token.lower() for token in tokens)) != len(tokens)
            or any(not ARTIFACT_SUFFIX.fullmatch(token) or token.lower() in DIAGNOSTICS for token in tokens)):
        raise ValueError(f"{name} requires unique, safe artifact suffixes")
    return frozenset(tokens)


def load_output(value):
    check_object(value, ("fields",), ("required", "optional", "sequence", "allow_empty"), "output")
    required = artifact_suffixes(value.get("required", []), "output.required") | {".tbc", ".tbc.json"}
    optional = artifact_suffixes(value.get("optional", []), "output.optional")
    if len({name.lower() for name in required | optional}) != len(required) + len(optional):
        raise ValueError("Output artifact definitions overlap or differ only by case")
    sequence = value.get("sequence", "strict")
    if sequence not in ("strict", "recorded"):
        raise ValueError("output.sequence must be strict or recorded")
    allow_empty = artifact_suffixes(value.get("allow_empty", []), "output.allow_empty")
    if allow_empty - (required | optional) or allow_empty & {".tbc", ".tbc.json", ".tbc.db", "_chroma.tbc"}:
        raise ValueError("output.allow_empty can name only declared ancillary output files")
    return Output(check_integer(value["fields"], 1, 10_000_000, "output.fields"),
                  required, optional, sequence, allow_empty)


@dataclass(frozen=True)
class Case:
    name: str
    fixture: FileIdentity
    parameter_file: FileIdentity | None
    subcommand: str
    backend: str
    arguments: tuple
    output: Output

    def command_arguments(self, destination):
        parameters = ["--params_file", str(self.parameter_file.path)] if self.parameter_file else []
        return [self.subcommand, *self.arguments, *parameters, "--dsp-backend", self.backend,
                str(self.fixture.path), str(destination)]


def load_case(base, value, fingerprints):
    check_object(value, ("name", "input", "input_sha256", "subcommand", "backend", "output"),
                 ("arguments", "parameter_file"), "case")
    name = check_text(value["name"], "case.name")
    if not CASE_NAME.fullmatch(name):
        raise ValueError(f"Invalid case name: {name}")
    arguments = check_tokens(value.get("arguments", []), "case.arguments")
    for token in arguments:
        option = token.split("=", 1)[0].lower()
        if (option in FORBIDDEN_ARGUMENTS or option.startswith("--")
                and any(flag.startswith(option) for flag in FORBIDDEN_ARGUMENTS)):
            raise ValueError(f"Conflicting or externally directed decode argument: {token}")
    subcommand, backend = value["subcommand"], value["backend"]
    if subcommand not in ("vhs", "ld", "cvbs"):
        raise ValueError(f"Unsupported RF subcommand: {subcommand}")
    if backend not in ("exact", "ipp-fast", "vdsp-fast", "armpl-fast", "approx-fast", "cuda-fast"):
        raise ValueError(f"Unsupported RF backend: {backend}")
    output = load_output(value["output"])
    fixture = checked_input(base, value["input"], value["input_sha256"], fingerprints)
    parameter_file = None
    if "parameter_file" in value:
        info = check_object(value["parameter_file"], ("path", "sha256"), (), "parameter_file")
        if subcommand != "vhs":
            raise ValueError("parameter_file is available only for the VHS command")
        parameter_file = checked_input(base, info["path"], info["sha256"], fingerprints)
    return Case(name, fixture, parameter_file, subcommand, backend, arguments, output)


def checked_input(base, path, sha256, fingerprints):
    absolute = checked_path(base / check_text(path, "input path"))
    expected = check_digest(sha256, 64, "input SHA-256")
    identity = fingerprints.get(absolute)
    if identity is None:
        identity = fingerprints[absolute] = fingerprint(absolute)
    if identity.sha256 != expected:
        raise ValueError(f"Input SHA-256 mismatch: {absolute}; expected {expected}, got {identity.sha256}")
    return identity


@dataclass(frozen=True)
class Timing:
    pairs: int
    control_pairs: int
    warmup_pairs: int
    timeout_seconds: float
    maximum_regression_percent: float


def load_timing(value):
    check_object(value, (), ("pairs", "control_pairs", "warmup_pairs", "timeout_seconds",
                             "maximum_regression_percent"), "timing")
    return Timing(
        check_integer(value.get("pairs", 8), 1, 1000, "timing.pairs"),
        check_integer(value.get("control_pairs", 4), 1, 1000, "timing.control_pairs"),
        check_integer(value.get("warmup_pairs", 1), 0, 1000, "timing.warmup_pairs"),
        check_decimal(value.get("timeout_seconds", 180), 0.01, 86400, "timing.timeout_seconds"),
        check_decimal(value.get("maximum_regression_percent", 2), 0, 100, "timing.maximum_regression_percent"))


@dataclass(frozen=True)
class Scenario:
    manifest: FileIdentity
    launcher: tuple
    launcher_identity: FileIdentity | None
    reference: Build
    candidate: Build
    cases: tuple
    inputs: tuple
    timing: Timing


def load_scenario(path):
    path = checked_path(path)
    manifest = fingerprint(path)
    data = check_object(read_json(path), ("schema", "reference", "candidate", "cases"), ("launcher", "timing"), "manifest")
    manifest.verify_stamp()
    if type(data["schema"]) is not int or data["schema"] != 1:
        raise ValueError("Unsupported manifest schema")
    timing = load_timing(data.get("timing", {}))
    fingerprints = {}
    if not isinstance(data["cases"], list) or not data["cases"]:
        raise ValueError("At least one RF case is required")
    cases = tuple(load_case(path.parent, value, fingerprints) for value in data["cases"])
    if len({case.name.casefold() for case in cases}) != len(cases):
        raise ValueError("Case names must be unique")
    reference = load_build(path.parent, data["reference"], "reference")
    candidate = load_build(path.parent, data["candidate"], "candidate")
    if reference.entry != candidate.entry:
        raise ValueError("Both builds need the same entry filename for the shared launch path")
    if any(case.backend == "cuda-fast" for case in cases):
        for build in (reference, candidate):
            if CUDA_BRIDGE not in build.files:
                raise ValueError(f"CUDA-fast case requires a build-owned bridge: {build.directory / CUDA_BRIDGE}")
    launcher = check_tokens(data.get("launcher", []), "launcher")
    if reference.entry.lower().endswith(".dll") and not launcher:
        launcher = ("dotnet",)
    if launcher:
        executable = launcher[0]
        if os.path.dirname(executable):
            executable = str(path.parent / executable)
        host = shutil.which(executable)
        if host is None:
            raise ValueError(f"Cannot find launcher: {launcher[0]}")
        identity = fingerprint(Path(host).resolve(strict=True))
        launcher = (str(identity.path), *launcher[1:])
    else:
        identity = None
    return Scenario(manifest, launcher, identity, reference, candidate, cases, tuple(fingerprints.values()), timing)
