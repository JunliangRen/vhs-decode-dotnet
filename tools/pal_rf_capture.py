"""Shared command execution, capture validation and calibrated PAL RF gates."""

from array import array
import json
import os
from pathlib import Path
import subprocess
import sys

from pal_rf_fixture import sha256
import sqlite_compatibility


def write_text(path, text):
    path.write_text(text, encoding="utf-8", newline="\r\n")


def clean_environment():
    environment = dict(os.environ)
    for key in tuple(environment):
        if key.startswith(("DOTNET_", "COREHOST_", "ONEAPI_", "IPP_", "I_MPI_")) or key in (
            "LD_LIBRARY_PATH", "LD_PRELOAD", "MKLROOT", "TBBROOT", "CMPLR_ROOT"):
            environment.pop(key)
    environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    return environment


def run(arguments, cwd, environment):
    result = subprocess.run([str(argument) for argument in arguments], cwd=cwd, env=environment,
                            capture_output=True, text=True, timeout=180)
    if result.returncode:
        raise ValueError(f"Command failed ({result.returncode}): {arguments}\n{result.stdout}\n{result.stderr}")
    return result.stdout + result.stderr


def read_frame_metadata(prefix, mode):
    for suffix in (".tbc", ".tbc.json", ".log"):
        path = Path(str(prefix) + suffix)
        if not path.is_file() or not path.stat().st_size:
            raise ValueError(f"Decode omitted nonempty output {path}")
    metadata = json.loads(Path(str(prefix) + ".tbc.json").read_text())
    video = metadata["videoParameters"]
    if video["numberOfSequentialFields"] != 2 or len(metadata["fields"]) != 2:
        raise ValueError(f"Decode did not complete one frame: {prefix}")
    if mode == "vhs":
        verify_chroma(prefix, video)
    return metadata


def read_result(prefix, backend, provider=None, mode="vhs"):
    metadata = read_frame_metadata(prefix, mode)
    # The production writer uses .tbc.db for both VHS --write_db and LD output.
    database = Path(str(prefix) + ".tbc.db")
    if not database.is_file() or not database.stat().st_size:
        raise ValueError(f"Decode omitted nonempty output {database}")
    sqlite_compatibility.snapshot(database)
    # Exact and IPP retain the upstream metadata schema. Verify IPP in its runtime log.
    video = metadata["videoParameters"]
    if provider and video.get("approxProvider") != provider:
        raise ValueError(f"Decode metadata did not select provider {provider}: {video}")
    return metadata


def verify_chroma(prefix, video):
    path = Path(str(prefix) + "_chroma.tbc")
    expected = video["fieldWidth"] * video["fieldHeight"] * video["numberOfSequentialFields"] * 2
    if not path.is_file() or path.stat().st_size != expected or expected == 0:
        raise ValueError(f"VHS chroma output does not match metadata field geometry: {path}")
    return sha256(path)


def compare_tbc(reference, candidate, video=None):
    return compare_tbc_files(Path(str(reference) + ".tbc"), Path(str(candidate) + ".tbc"), video)


def compare_tbc_files(reference, candidate, video=None, backend="IPP"):
    left = array("H", reference.read_bytes())
    right = array("H", candidate.read_bytes())
    if sys.byteorder != "little":
        left.byteswap()
        right.byteswap()
    if len(left) != len(right) or not left:
        raise ValueError(f"Exact/{backend} TBC geometry differs or is empty")
    deltas = [abs(a - b) for a, b in zip(left, right)]
    maximum = max(deltas)
    rms = (sum(value * value for value in deltas) / len(deltas)) ** 0.5
    metrics = {"samples": len(left), "maximum_delta": maximum, "rms_delta": rms}
    if video is None:
        if maximum > 8 or rms > 1:
            raise ValueError(f"Exact/{backend} TBC mismatch: maximum={maximum}, rms={rms}")
        return metrics
    width = video["fieldWidth"]
    expected_samples = width * video["fieldHeight"] * video["numberOfSequentialFields"]
    if len(left) != expected_samples:
        raise ValueError("TBC byte count does not match metadata field geometry")
    start, end = video["activeVideoStart"], video["activeVideoEnd"]
    if not 0 <= start < end <= width:
        raise ValueError("Invalid active video geometry")
    active = [value for index, value in enumerate(deltas) if start <= index % width < end]
    ire_scale = (video["white16bIre"] - video["black16bIre"]) / 100
    if ire_scale <= 0:
        raise ValueError("Invalid IRE calibration")
    metrics.update(active_maximum_ire=max(active) / ire_scale,
                   active_rms_ire=(sum(value * value for value in active) / len(active)) ** 0.5 / ire_scale)
    # Full decode can make discrete sync/interpolation decisions at RF block edges.
    # Gate picture quality in calibrated IRE, while bounding the whole sync-bearing raster.
    if maximum > 8192 or rms > ire_scale * 0.1 or metrics["active_maximum_ire"] > 2 or metrics["active_rms_ire"] > 0.05:
        raise ValueError(f"Exact/{backend} TBC compatibility gate failed: {metrics}")
    return metrics
