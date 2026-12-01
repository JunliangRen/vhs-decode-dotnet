#!/usr/bin/env python3
"""Compare complete VHS RF decodes without loading the capture or TBC planes into memory."""

import argparse
from array import array
import json
import math
from pathlib import Path
import sys

VIDEO_KEYS = ("system", "tapeFormat", "fieldWidth", "fieldHeight", "sampleRate",
              "numberOfSequentialFields", "activeVideoStart", "activeVideoEnd")
FIELD_KEYS = ("seqNo", "isFirstField", "isDuplicateField")


def read_run(prefix, wall_seconds):
    metadata = json.loads(Path(f"{prefix}.tbc.json").read_text(encoding="utf-8"))
    video = metadata["videoParameters"]
    fields = metadata["fields"]
    count = video["numberOfSequentialFields"]
    if not count or count != len(fields):
        raise ValueError(f"{prefix}: field count does not match output metadata")
    diagnostics = Path(f"{prefix}.process.jsonl")
    with diagnostics.open(encoding="utf-8") as stream:
        records = [json.loads(line) for line in stream]
    stop = records[-1]
    if stop["kind"] != "stop" or stop["exitCode"] != 0:
        raise ValueError(f"{prefix}: missing a successful decode completion record")
    return video, fields, {
        "fields": count, "wall_seconds": wall_seconds, "fields_per_second": count / wall_seconds,
        "peak_working_set_bytes": max(record.get("peakWorkingSetBytes", 0) for record in records),
    }


def compare_plane(reference, candidate, video):
    per_field = video["fieldWidth"] * video["fieldHeight"]
    count = video["numberOfSequentialFields"]
    expected_bytes = per_field * count * 2
    if reference.stat().st_size != expected_bytes or candidate.stat().st_size != expected_bytes:
        raise ValueError(f"TBC geometry does not match the metadata: {reference}, {candidate}")
    changed = maximum = total_squared = 0
    changed_by_field = []
    with reference.open("rb") as left, candidate.open("rb") as right:
        for _ in range(count):
            a, b = left.read(per_field * 2), right.read(per_field * 2)
            if a == b:
                changed_by_field.append(0)
                continue
            a, b = array("H", a), array("H", b)
            if sys.byteorder != "little":
                a.byteswap()
                b.byteswap()
            different = 0
            for first, second in zip(a, b):
                if first != second:
                    delta = abs(first - second)
                    different += 1
                    total_squared += delta * delta
                    maximum = max(maximum, delta)
            changed += different
            changed_by_field.append(different)
    samples = per_field * count
    return {"samples": samples, "different_samples": changed, "different_samples_by_field": changed_by_field,
            "maximum_delta": maximum, "rms_delta": math.sqrt(total_squared / samples)}


def compare(reference, candidate, reference_seconds, candidate_seconds):
    video, fields, first = read_run(reference, reference_seconds)
    other_video, other_fields, second = read_run(candidate, candidate_seconds)
    report = {"reference": first, "candidate": second}
    report["same_geometry"] = all(video[key] == other_video[key] for key in VIDEO_KEYS)
    order = lambda entries: [tuple(field[key] for key in FIELD_KEYS) for field in entries]
    report["same_field_order"] = order(fields) == order(other_fields)
    if report["same_geometry"]:
        report["maximum_rf_position_delta"] = max(abs(a["fileLoc"] - b["fileLoc"])
                                                   for a, b in zip(fields, other_fields))
        report["planes"] = {
            plane: compare_plane(Path(str(reference) + suffix), Path(str(candidate) + suffix), video)
            for plane, suffix in (("luma", ".tbc"), ("chroma", "_chroma.tbc"))
        }
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("--reference-seconds", type=float, required=True)
    parser.add_argument("--candidate-seconds", type=float, required=True)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if min(args.reference_seconds, args.candidate_seconds) <= 0:
        parser.error("Wall times must be positive")
    result = compare(args.reference, args.candidate, args.reference_seconds, args.candidate_seconds)
    args.report.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8", newline="\r\n")
    return 0 if result["same_geometry"] and result["same_field_order"] else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, KeyError, IndexError) as error:
        sys.exit(f"VHS RF regression comparison failed: {error}")
