#!/usr/bin/env python3
"""Compare one native Linux Exact PAL VHS frame from the two CI runners."""

import argparse
from array import array
import hashlib
import json
import math
from pathlib import Path
import re
import sys


ARCHITECTURES = ("x64", "arm64")
VIDEO_KEYS = (
    "system", "tapeFormat", "numberOfSequentialFields", "fieldWidth", "fieldHeight",
    "activeVideoStart", "activeVideoEnd", "colourBurstStart", "colourBurstEnd",
    "sampleRate", "black16bIre", "blanking16bIre", "white16bIre",
)
FIELD_KEYS = (
    "seqNo", "isFirstField", "detectedFirstField", "isDuplicateField",
    "fileLoc", "diskLoc", "fieldPhaseID",
)


def load_run(directory, architecture):
    run = json.loads((directory / "run.json").read_text(encoding="utf-8"))
    if run["architecture"] != architecture or run["backend"] != "exact" or run["profile"] != "v0.4.0":
        raise ValueError(f"{directory}: expected {architecture}, the exact backend and the v0.4.0 profile")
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


def compare_plane(directories, filename, video):
    width, height = video["fieldWidth"], video["fieldHeight"]
    sample_count = width * height * video["numberOfSequentialFields"]
    start, end = video["activeVideoStart"], video["activeVideoEnd"]
    arrays = []
    hashes = {}
    for architecture, directory in zip(ARCHITECTURES, directories):
        data = (directory / filename).read_bytes()
        if len(data) != sample_count * 2:
            raise ValueError(f"{directory / filename}: expected {sample_count * 2} bytes, found {len(data)}")
        hashes[architecture] = hashlib.sha256(data).hexdigest()
        samples = array("H", data)
        if sys.byteorder != "little":
            samples.byteswap()
        arrays.append(samples)

    maximum = squared_sum = 0
    peak = None
    changed = active_changed = 0
    changed_lines = [set() for _ in range(video["numberOfSequentialFields"])]
    for index, (x64, arm64) in enumerate(zip(*arrays)):
        if x64 == arm64:
            continue
        line, x = divmod(index, width)
        field, y = divmod(line, height)
        changed_lines[field].add(y)
        changed += 1
        active_changed += start <= x < end
        delta = abs(x64 - arm64)
        squared_sum += delta * delta
        if delta > maximum:
            maximum = delta
            peak = {"seqNo": field + 1, "line_0based": y, "x_0based": x, "x64": x64, "arm64": arm64}
    return {
        "samples": sample_count, "sha256": hashes, "different_samples": changed,
        "active_video_differences": active_changed, "outside_active_video_differences": changed - active_changed,
        "maximum_delta": maximum, "rms_delta": math.sqrt(squared_sum / sample_count),
        "first_maximum": peak, "changed_lines_0based_by_field": [sorted(lines) for lines in changed_lines],
    }


def compare(directories, report):
    runs = {arch: load_run(directory, arch) for arch, directory in zip(ARCHITECTURES, directories)}
    report["runs"] = runs
    if runs["x64"]["commit"] != runs["arm64"]["commit"]:
        raise ValueError("The runners decoded different Git commits")
    if runs["x64"]["input_sha256"] != runs["arm64"]["input_sha256"]:
        raise ValueError("The runners decoded different PAL VHS samples")

    contracts = {}
    annotations = {}
    for arch, directory in zip(ARCHITECTURES, directories):
        contract, metadata = load_metadata(directory)
        contracts[arch] = contract
        # Host descriptions, VITS measurements and diagnostics remain available in the report.
        annotations[arch] = {
            "video": {k: v for k, v in metadata["videoParameters"].items() if k not in VIDEO_KEYS},
            "fields": [{k: v for k, v in field.items() if k not in FIELD_KEYS} for field in metadata["fields"]],
        }
    report["field_and_video_parameters"] = contracts
    report["metadata_annotations"] = annotations
    if contracts["x64"] != contracts["arm64"]:
        raise ValueError("Field timing, parity, geometry or video calibration differs")

    planes = {}
    report["planes"] = planes
    for plane, filename in (("luma", "capture.tbc"), ("chroma", "capture_chroma.tbc")):
        planes[plane] = compare_plane(directories, filename, contracts["x64"]["video"])
    if any(plane["different_samples"] for plane in planes.values()):
        raise ValueError("Quantized Exact output differs between architectures; see per-plane deltas")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("x64", type=Path)
    parser.add_argument("arm64", type=Path)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = {"passed": False}
    try:
        compare((args.x64, args.arm64), report)
        report["passed"] = True
    except (OSError, KeyError, TypeError, ValueError) as error:
        report["error"] = str(error)
    result = json.dumps(report, indent=2, allow_nan=False) + "\n"
    args.report.write_text(result, encoding="utf-8", newline="\r\n")
    print(result, end="")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
