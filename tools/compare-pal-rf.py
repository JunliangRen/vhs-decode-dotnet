#!/usr/bin/env python3
"""Compare one Exact PAL VHS frame from all native CI runners."""

import argparse
from array import array
import hashlib
from itertools import combinations
import json
import math
from pathlib import Path
import re
import sys


PLATFORMS = ("linux-x64", "linux-arm64", "osx-arm64", "osx-x64", "win-arm64")
VIDEO_KEYS = (
    "system", "tapeFormat", "numberOfSequentialFields", "fieldWidth", "fieldHeight",
    "activeVideoStart", "activeVideoEnd", "colourBurstStart", "colourBurstEnd",
    "sampleRate", "black16bIre", "blanking16bIre", "white16bIre",
)
FIELD_KEYS = (
    "seqNo", "isFirstField", "detectedFirstField", "isDuplicateField",
    "fileLoc", "diskLoc", "fieldPhaseID",
)


def load_run(directory, target, backend="exact"):
    run = json.loads((directory / "run.json").read_text(encoding="utf-8"))
    _, architecture = target.split("-")
    if (run["platform"] != target or run["dotnet_host_architecture"] != architecture
            or run["backend"] != backend or run["profile"] != "v0.4.0"):
        raise ValueError(f"{directory}: expected native {target}, the {backend} backend and the v0.4.0 profile")
    if not re.fullmatch("[0-9a-f]{40}", run["commit"]) or not re.fullmatch("[0-9a-f]{64}", run["input_sha256"]):
        raise ValueError(f"{directory}: invalid Git commit or PAL VHS sample SHA-256")
    return run


def load_metadata(directory):
    metadata = json.loads((directory / "capture.tbc.json").read_text(encoding="utf-8"))
    video = {key: metadata["videoParameters"][key] for key in VIDEO_KEYS}
    fields = [{key: field[key] for key in FIELD_KEYS} for field in metadata["fields"]]
    if (video["system"], video["tapeFormat"], video["fieldWidth"],
            video["fieldHeight"], video["numberOfSequentialFields"]) != ("PAL", "VHS", 1135, 313, 2):
        raise ValueError(f"{directory}: expected one 1135 × 313 field pair of PAL VHS")
    if not (0 <= video["colourBurstStart"] < video["colourBurstEnd"] <= video["activeVideoStart"]
            < video["activeVideoEnd"] <= video["fieldWidth"]
            and video["black16bIre"] < video["white16bIre"] and video["sampleRate"] > 0):
        raise ValueError(f"{directory}: invalid burst, active video bounds, or calibration")
    if len(fields) != 2:
        raise ValueError(f"{directory}: decoded {len(fields)} fields, expected 2")
    for field, seq, first, file_loc in zip(fields, (1, 2), (True, False), (0, 768000)):
        if (field["seqNo"] != seq or field["isFirstField"] is not first
                or field["isDuplicateField"] is not False or field["fileLoc"] != file_loc):
            raise ValueError(f"{directory}: unexpected field order or RF sample location: {field}")
    return {"video": video, "fields": fields}, metadata


def load_plane(directory, filename, sample_count):
    path = directory / filename
    data = path.read_bytes()
    if len(data) != sample_count * 2:
        raise ValueError(f"{path}: expected {sample_count * 2} bytes, found {len(data)}")
    samples = array("H", data)
    if sys.byteorder != "little":
        samples.byteswap()
    return samples, hashlib.sha256(data).hexdigest()


def compare_samples(left, right, video):
    width, height = video["fieldWidth"], video["fieldHeight"]
    start, end = video["activeVideoStart"], video["activeVideoEnd"]
    maximum = squared_sum = 0
    peak = None
    changed = active_changed = 0
    field_count = video["numberOfSequentialFields"]
    changed_lines = [set() for _ in range(field_count)]
    changed_by_field = [0] * field_count
    for index, (a, b) in enumerate(zip(left, right)):
        if a == b:
            continue
        line, x = divmod(index, width)
        field, y = divmod(line, height)
        changed_lines[field].add(y)
        changed_by_field[field] += 1
        changed += 1
        active_changed += start <= x < end
        delta = abs(a - b)
        squared_sum += delta * delta
        if delta > maximum:
            maximum = delta
            peak = {"seqNo": field + 1, "line_0based": y, "x_0based": x, "first": a, "second": b}
    return {
        "different_samples": changed, "different_samples_by_field": changed_by_field,
        "active_video_differences": active_changed, "outside_active_video_differences": changed - active_changed,
        "maximum_delta": maximum, "rms_delta": math.sqrt(squared_sum / len(left)),
        "first_maximum": peak, "changed_lines_0based_by_field": [sorted(lines) for lines in changed_lines],
    }


def compare_plane(directories, filename, video):
    samples_per_field = video["fieldWidth"] * video["fieldHeight"]
    sample_count = samples_per_field * video["numberOfSequentialFields"]
    planes = {target: load_plane(directory, filename, sample_count)
              for target, directory in directories.items()}
    comparisons = {}
    for first, second in combinations(planes, 2):
        comparisons[f"{first} vs {second}"] = compare_samples(planes[first][0], planes[second][0], video)
    return {
        "samples": sample_count,
        "samples_per_field": samples_per_field,
        "sha256": {target: digest for target, (_, digest) in planes.items()},
        "comparisons": comparisons,
    }


def compare(directories, report):
    runs = {target: load_run(directory, target) for target, directory in directories.items()}
    report["runs"] = runs
    if len({run["commit"] for run in runs.values()}) != 1:
        raise ValueError("The runners decoded different Git commits")
    if len({run["input_sha256"] for run in runs.values()}) != 1:
        raise ValueError("The runners decoded different PAL VHS samples")

    contracts = {}
    annotations = {}
    for target, directory in directories.items():
        contract, metadata = load_metadata(directory)
        contracts[target] = contract
        # Host descriptions, VITS measurements and diagnostics remain available in the report.
        annotations[target] = {
            "video": {k: v for k, v in metadata["videoParameters"].items() if k not in VIDEO_KEYS},
            "fields": [{k: v for k, v in field.items() if k not in FIELD_KEYS} for field in metadata["fields"]],
        }
    report["field_and_video_parameters"] = contracts
    report["metadata_annotations"] = annotations
    reference = contracts["linux-x64"]
    planes = {}
    report["planes"] = planes
    for plane, filename in (("luma", "capture.tbc"), ("chroma", "capture_chroma.tbc")):
        planes[plane] = compare_plane(directories, filename, reference["video"])
    if any(contract != reference for contract in contracts.values()):
        raise ValueError("Field timing, parity, geometry or video calibration differs")
    if any(result["different_samples"] for plane in planes.values()
           for result in plane["comparisons"].values()):
        raise ValueError("Quantized Exact output differs between platforms; see per-plane deltas")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for target in PLATFORMS:
        parser.add_argument(target, type=Path)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = {"passed": False}
    try:
        compare({target: vars(args)[target] for target in PLATFORMS}, report)
        report["passed"] = True
    except (OSError, KeyError, TypeError, ValueError) as error:
        report["error"] = str(error)
    result = json.dumps(report, indent=2, allow_nan=False) + "\n"
    args.report.write_text(result, encoding="utf-8", newline="\r\n")
    print(result, end="")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
