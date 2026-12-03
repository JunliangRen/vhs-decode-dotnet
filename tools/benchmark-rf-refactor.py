#!/usr/bin/env python3
"""Compare two RF decoder builds on identical inputs and one host."""

import argparse
from dataclasses import asdict
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import platform
import sqlite3
from statistics import median
import subprocess
import sys
import tempfile

from rf_regression_manifest import CUDA_BRIDGE, checked_path, fingerprint, load_scenario
from rf_regression_output import PLANES, require_equal_output, signed_outputs
from rf_regression_process import AppSlot, run_process, write_report


def utc_now():
    return datetime.now(timezone.utc).isoformat()


def case_description(case):
    return {"name": case.name, "input": case.fixture.report(),
            "parameter_file": case.parameter_file.report() if case.parameter_file else None,
            "subcommand": case.subcommand, "backend": case.backend, "arguments": list(case.arguments),
            "output": {"fields": case.output.fields, "sequence": case.output.sequence,
                       "required": sorted(case.output.required), "optional": sorted(case.output.optional),
                       "allow_empty": sorted(case.output.allow_empty)}}


def plan_description(plan):
    return {
        "schema": 1, "manifest": plan.manifest.report(), "launcher": list(plan.launcher),
        "launcher_identity": plan.launcher_identity.report() if plan.launcher_identity else None,
        "builds": {"reference": plan.reference.report(), "candidate": plan.candidate.report()},
        "cases": [case_description(case) for case in plan.cases], "timing": asdict(plan.timing),
    }


def execution_environment(plan, staged_app):
    environment = os.environ.copy()
    # Keep a declared CUDA comparison from changing the installed runtime mid-run.
    overrides = {"DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_CLI_UI_LANGUAGE": "en-US",
                 "VHSDECODE_CUDA_AUTO_DOWNLOAD": "0"}
    # The external bridge override would make both builds run the same bridge.
    environment.pop("VHSDECODE_CUDA_FAST_PATH", None)
    if any(case.backend == "cuda-fast" for case in plan.cases):
        overrides["VHSDECODE_CUDA_FAST_PATH"] = str(staged_app / CUDA_BRIDGE)
    environment.update(overrides)
    captured_keys = ("DOTNET_EnableHWIntrinsic", "DOTNET_EnableAVX", "DOTNET_EnableAVX2",
                     "DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_ReadyToRun",
                     "VHSDECODE_PROCESS_DIAGNOSTICS", "VHSDECODE_PROCESS_DIAGNOSTICS_INTERVAL_MS",
                     "VHSDECODE_CUDA_RUNTIME_PATH", "VHSDECODE_CUDA_CACHE_PATH", "CUDA_PATH_V13_0",
                     "CUDA_PATH", "CUDA_VISIBLE_DEVICES", "VHSDECODE_ARMPL_LIBRARY", "ARMPL_DIR",
                     "VHSDECODE_CUDA_FAST_FORCE_LEGACY_INPUT", "VHSDECODE_CUDA_FAST_FORCE_FP32_INPUT",
                     "VHSDECODE_CUDA_FAST_DISABLE_MAPPED_INDEXED_FLAC",
                     "LD_LIBRARY_PATH", "LD_PRELOAD", "DYLD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES")
    return environment, {**overrides, **{key: environment[key] for key in captured_keys if key in environment}}


def round_plan(timing):
    for index in range(timing.warmup_pairs):
        yield "warmup", index, ("A", "B") if index % 2 == 0 else ("B", "A")
    for index in range(max(timing.pairs, timing.control_pairs)):
        cohorts = ("ab", "aa") if index % 2 == 0 else ("aa", "ab")
        for cohort in cohorts:
            limit = timing.pairs if cohort == "ab" else timing.control_pairs
            if index < limit:
                yield cohort, index, ("A", "B") if index % 2 == 0 else ("B", "A")


def paired_deltas(pairs, key):
    results = []
    for trial in pairs:
        first, second = trial["runs"]["A"]["process"].get(key), trial["runs"]["B"]["process"].get(key)
        if first is not None and first > 0 and second is not None and second > 0:
            results.append((second / first - 1.0) * 100)
    return results


def summarize(trials, limit):
    primary = [pair for pair in trials if pair["cohort"] == "ab"]
    controls = [pair for pair in trials if pair["cohort"] == "aa"]
    metrics = {}
    for key in ("wall_seconds", "cpu_seconds", "estimated_post_setup_seconds"):
        ab, aa = paired_deltas(primary, key), paired_deltas(controls, key)
        if ab and aa:
            metrics[key] = {"ab_percent": ab, "aa_percent": aa, "paired_median_percent": median(ab),
                            "median_absolute_control_percent": median(abs(delta) for delta in aa)}
    gate = "insufficient_pairs"
    wall = metrics.get("wall_seconds")
    if wall and len(primary) >= 3 and len(controls) >= 3:
        difference = wall["paired_median_percent"]
        variation = wall["median_absolute_control_percent"]
        if difference - variation > limit:
            gate = "regression_observed"
        elif difference + variation <= limit:
            gate = "within_limit"
        else:
            gate = "inconclusive"
    return {"maximum_regression_percent": limit, "wall_time_gate": gate, "paired_metrics": metrics}


def resolve_artifact_root(path, plan):
    path = Path(os.path.abspath(path))
    checked_path(path.parent)
    for build in (plan.reference, plan.candidate):
        if path.is_relative_to(build.directory):
            raise ValueError(f"Artifact root cannot be inside a build: {path}")
    path.mkdir(exist_ok=True)
    checked_path(path)
    if not path.is_dir():
        raise ValueError(f"Artifact root is not a directory: {path}")
    return path


def create_session(artifact_root, plan):
    path = resolve_artifact_root(artifact_root, plan)
    return Path(tempfile.mkdtemp(prefix="rf-regression-", dir=path))


def compare_case(case, session, slot, plan, environment, record, update_summary, discard_planes):
    case_directory = session / f"case-{case.name}"
    case_directory.mkdir()
    baseline = None
    for cohort, index, order in round_plan(plan.timing):
        pair = {"cohort": cohort, "index": index + 1, "order": "".join(order), "runs": {}}
        record["pairs"].append(pair)
        for label in order:
            variant = "reference" if cohort == "aa" or label == "A" else "candidate"
            build = plan.reference if variant == "reference" else plan.candidate
            case.fixture.verify_stamp()
            if case.parameter_file:
                case.parameter_file.verify_stamp()
            if plan.launcher_identity:
                plan.launcher_identity.verify_stamp()
            slot.stage(build)
            directory = case_directory / f"{cohort}-{index + 1:04}-{label}"
            relative = directory.relative_to(session)
            directory.mkdir()
            destination = directory / "capture"
            command = [*plan.launcher, str(slot.directory / build.entry), *case.command_arguments(destination)]
            entry = {"build": variant, "directory": relative.as_posix()}
            pair["runs"][label] = entry
            update_summary()
            process = run_process(command, directory, environment, plan.timing.timeout_seconds)
            entry["process"] = {key: value for key, value in process.items() if key != "command"}
            signature = signed_outputs(destination, case.output)
            report_path = directory / "output-signature.json"
            write_report(report_path, signature)
            entry["output_signature"] = report_path.relative_to(session).as_posix()
            if baseline is None:
                baseline = signature
                record["reference_signature"] = entry["output_signature"]
            else:
                require_equal_output(baseline, signature)
            slot.verify()
            if discard_planes:
                for suffix in PLANES:
                    if suffix in signature["artifacts"]:
                        destination.with_name(destination.name + suffix).unlink()
                entry["verified_planes_discarded"] = True
            entry["output_matches_reference"] = True
            update_summary()
    record["performance"] = summarize(record["pairs"], plan.timing.maximum_regression_percent)


def run_benchmark(plan, session, discard_planes):
    staged_app = session / "same-app"
    environment, overrides = execution_environment(plan, staged_app)
    report = plan_description(plan)
    report.update({"status": "running", "started_utc": utc_now(),
                   "host": {"platform": platform.platform(), "machine": platform.machine(),
                            "processor": platform.processor(), "logical_cpus": os.cpu_count(),
                            "python": platform.python_version(), "environment": overrides},
                   "discard_verified_planes": discard_planes})
    for case in report["cases"]:
        case["pairs"] = []

    def update_summary():
        write_report(session / "summary.json", report)

    update_summary()
    try:
        slot = AppSlot(staged_app)
        for case, record in zip(plan.cases, report["cases"]):
            compare_case(case, session, slot, plan, environment, record, update_summary, discard_planes)
        for identity in (*plan.inputs, plan.manifest):
            identity.verify_stamp()
        provenance = (*plan.inputs, plan.manifest) if plan.launcher_identity is None else (
            *plan.inputs, plan.manifest, plan.launcher_identity)
        for identity in provenance:
            if fingerprint(identity.path).sha256 != identity.sha256:
                raise ValueError(f"SHA-256 changed during the benchmark: {identity.path}")
        plan.reference.verify()
        plan.candidate.verify()
        report["status"] = "complete"
    except BaseException as error:
        report["status"] = "interrupted" if isinstance(error, KeyboardInterrupt) else "failed"
        report["error"] = {"type": type(error).__name__, "message": str(error)}
        raise
    finally:
        report["finished_utc"] = utc_now()
        update_summary()
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("--artifact-root", type=Path, required=True)
    parser.add_argument("--plan", action="store_true", help="Validate and print the manifest without running anything")
    parser.add_argument("--enforce-performance", action="store_true", help="Require a conclusive wall-time result")
    parser.add_argument("--discard-verified-planes", action="store_true",
                        help="Remove matched TBC planes only after recording their signatures")
    args = parser.parse_args()
    try:
        plan = load_scenario(args.manifest)
        if args.plan:
            print(json.dumps(plan_description(plan), indent=2, allow_nan=False))
            return 0
        session = create_session(args.artifact_root, plan)
        print(f"Report: {session / 'summary.json'}", flush=True)
        report = run_benchmark(plan, session, args.discard_verified_planes)
    except (ValueError, TypeError, OSError, sqlite3.Error, subprocess.SubprocessError) as error:
        print(f"RF regression failed: {error}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        print("RF regression interrupted", file=sys.stderr)
        return 130
    for case in report["cases"]:
        stats = case["performance"]
        wall = stats["paired_metrics"]["wall_seconds"]
        print(f"{case['name']}: matching output; wall {wall['paired_median_percent']:+.2f}%, "
              f"A/A median absolute {wall['median_absolute_control_percent']:.2f}%; {stats['wall_time_gate']}")
    return 2 if args.enforce_performance and any(
        case["performance"]["wall_time_gate"] != "within_limit" for case in report["cases"]) else 0


if __name__ == "__main__":
    sys.exit(main())
