"""Exercise the same-host runner with real, isolated subprocesses."""

import hashlib
import importlib.util
import json
import errno
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


TOOLS = Path(__file__).resolve().parents[1]
SCRIPT = TOOLS / "benchmark-rf-refactor.py"
sys.path.insert(0, str(TOOLS))
import rf_regression_process

spec = importlib.util.spec_from_file_location("benchmark_rf_refactor", SCRIPT)
benchmark = importlib.util.module_from_spec(spec)
spec.loader.exec_module(benchmark)


FAKE_DECODER = r'''
import json
import os
from pathlib import Path
import sqlite3
import sys
import time

app = Path(__file__)
control = json.loads((app.parent / "behavior.json").read_text())
mode = control.get("mode", "normal")
input_path, output = map(Path, sys.argv[-2:])
bridge = os.environ.get("VHSDECODE_CUDA_FAST_PATH")
output.parent.joinpath("call.json").write_text(
    json.dumps({"app": str(app), "command": sys.argv[1:-2], "input": str(input_path),
                "variant": control["variant"], "download": os.environ["VHSDECODE_CUDA_AUTO_DOWNLOAD"],
                "cuda_bridge": bridge, "cuda_bridge_content": Path(bridge).read_text() if bridge else None,
                "cuda_runtime": os.environ.get("VHSDECODE_CUDA_RUNTIME_PATH")}))
if mode == "timeout":
    time.sleep(20)
if mode == "exit":
    print("failed in fake decode", file=sys.stderr, flush=True)
    sys.exit(7)
if mode == "mutate":
    app.parent.joinpath("unexpected").write_bytes(b"changed")
if mode == "link-app-file":
    os.link(app.parent / "behavior.json", output.parent / "retained-behavior")
if mode == "mutate-input":
    with input_path.open("ab") as stream:
        stream.write(b"changed")
sequences = [1, 2] if mode != "gap" else [1, 1]
locations = [30, 75] if mode != "gap" else [30, 30]
fields = [{"seqNo": n, "fileLoc": loc, "diskLoc": i + 1.25, "isFirstField": i == 0}
          for i, (n, loc) in enumerate(zip(sequences, locations))]
if mode == "reorder":
    fields.reverse()
if mode == "change-field":
    fields[1]["fieldPhaseID"] = 10
video = {"fieldWidth": 2, "fieldHeight": 1, "numberOfSequentialFields": 2}
if mode == "wrong-count":
    video["numberOfSequentialFields"] = 20
if mode == "change-video":
    video["sampleRate"] = 986
def write(suffix, data):
    output.with_name(output.name + suffix).write_bytes(data)
if mode != "omit-metadata":
    write(".tbc.json", json.dumps({"videoParameters": video, "fields": fields},
                                  indent=control.get("metadata_indent")).encode())
write(".tbc", b"123456x8" if mode == "change-plane" else b"123456" if mode == "truncate" else b"12345678")
if mode != "omit-chroma":
    write("_chroma.tbc", b"abcdefgh")
if mode == "extra":
    write(".mystery", b"unexpected")
if mode == "empty-efm":
    write(".efm", b"")
if mode != "omit-db":
    db = sqlite3.connect(str(output) + ".tbc.db")
    db.execute(f"PRAGMA page_size = {control.get('page_size', 4096)}")
    db.execute("CREATE TABLE field_record (capture_id, field_id, file_loc, disk_loc, is_first_field, annotation)")
    for i, field in enumerate(fields):
        loc = field["fileLoc"] + (4 if mode == "wrong-db-field" else 0)
        db.execute("INSERT INTO field_record VALUES (1, ?, ?, ?, ?, ?)",
                   (i, loc, field["diskLoc"], field["isFirstField"], "new" if mode == "change-db" else "original"))
    db.commit()
    db.close()
write(".log", str(output).encode())
print("Took 1 sec to decode 1 frame (10.00 FPS post-setup)")
'''


class RfBenchmarkTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(prefix="rf regression ")
        self.addCleanup(directory.cleanup)
        self.workspace = Path(directory.name).resolve()
        self.reference = self.workspace / "A"
        self.candidate = self.workspace / "B"
        for build, name in ((self.reference, "reference"), (self.candidate, "candidate")):
            build.mkdir()
            (build / "decode.py").write_text(FAKE_DECODER, encoding="utf-8")
            self.set_behavior(build, name)
        self.input = self.workspace / "a sample.s16"
        self.input.write_bytes(b"sample data")
        self.plan = self.workspace / "scenario.json"
        self.artifacts = self.workspace / "artifacts"
        self.manifest = {
            "schema": 1, "launcher": [sys.executable, "-B"],
            "reference": {"directory": "A", "entry": "decode.py", "commit": "1" * 40},
            "candidate": {"directory": "B", "entry": "decode.py", "commit": "2" * 40},
            "timing": {"pairs": 1, "control_pairs": 1, "warmup_pairs": 0, "timeout_seconds": 8},
            "cases": [{"name": "pal-vhs", "input": self.input.name,
                       "input_sha256": hashlib.sha256(self.input.read_bytes()).hexdigest(),
                       "subcommand": "vhs", "backend": "exact", "arguments": ["--pal", "--length", "1"],
                       "output": {"fields": 2, "required": [".tbc.db"], "optional": ["_chroma.tbc"]}}],
        }

    def set_behavior(self, build, variant, **changes):
        (build / "behavior.json").write_text(json.dumps({"variant": variant, **changes}), encoding="utf-8")

    def run_cli(self, *arguments):
        self.plan.write_text(json.dumps(self.manifest), encoding="utf-8")
        command = [sys.executable, "-B", str(SCRIPT), str(self.plan),
                   "--artifact-root", str(self.artifacts), *arguments]
        return subprocess.run(command, cwd=self.workspace, capture_output=True, text=True, timeout=35)

    def test_cuda_uses_each_build_bridge_and_reports_external_vendor_runtime(self):
        self.manifest["cases"][0]["backend"] = "cuda-fast"
        bridge_filename = "vhsdecode_cuda_fast.dll"
        external_bridge = self.workspace / bridge_filename
        external_bridge.write_text("external")
        external_runtime = self.workspace / "cufft64_12.dll"
        environment = {"VHSDECODE_CUDA_FAST_PATH": str(external_bridge),
                       "VHSDECODE_CUDA_RUNTIME_PATH": str(external_runtime),
                       "VHSDECODE_CUDA_AUTO_DOWNLOAD": "1",
                       "VHSDECODE_ARMPL_LIBRARY": str(self.workspace / "armpl_lp64.dll")}
        with patch.dict(os.environ, environment):
            result = self.run_cli("--plan")
            self.assertEqual(1, result.returncode)
            self.assertIn("requires a build-owned bridge", result.stderr)
            self.assertFalse(self.artifacts.exists())
            for build, variant in ((self.reference, "reference"), (self.candidate, "candidate")):
                (build / bridge_filename).write_text(variant)
            result = self.run_cli()
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        bridge_path = str(session / "same-app" / bridge_filename)
        host_environment = report["host"]["environment"]
        self.assertEqual(bridge_path, host_environment["VHSDECODE_CUDA_FAST_PATH"])
        self.assertEqual(str(external_runtime), host_environment["VHSDECODE_CUDA_RUNTIME_PATH"])
        self.assertEqual(environment["VHSDECODE_ARMPL_LIBRARY"], host_environment["VHSDECODE_ARMPL_LIBRARY"])
        for pair in report["cases"][0]["pairs"]:
            for run in pair["runs"].values():
                call = json.loads((session / run["directory"] / "call.json").read_text())
                self.assertEqual(bridge_path, call["cuda_bridge"])
                self.assertEqual(run["build"], call["cuda_bridge_content"])
                self.assertEqual(str(external_runtime), call["cuda_runtime"])
                self.assertEqual("0", call["download"])

    def read_report(self, result):
        line = next(line for line in result.stdout.splitlines() if line.startswith("Report: "))
        report = Path(line.removeprefix("Report: "))
        return report.parent, json.loads(report.read_text(encoding="utf-8"))

    def test_same_app_interleaves_two_builds_and_baseline_control(self):
        self.manifest["timing"].update(pairs=2, control_pairs=2, warmup_pairs=1)
        self.set_behavior(self.candidate, "candidate", metadata_indent=3, page_size=8192)
        (self.reference / "reference-only").mkdir()
        (self.reference / "reference-only" / "asset").write_text("reference", encoding="utf-8")
        (self.candidate / "candidate-only").write_text("candidate", encoding="utf-8")
        result = self.run_cli()
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        self.assertEqual("complete", report["status"])
        self.assertEqual(self.manifest["cases"][0]["input_sha256"], report["cases"][0]["input"]["sha256"])
        self.assertEqual("2" * 40, report["builds"]["candidate"]["declared_commit"])
        for role, source in (("reference", self.reference), ("candidate", self.candidate)):
            self.assertEqual(hashlib.sha256((source / "behavior.json").read_bytes()).hexdigest(),
                             report["builds"][role]["files"]["behavior.json"]["sha256"])
        trials = report["cases"][0]["pairs"]
        self.assertEqual([("warmup", "AB"), ("ab", "AB"), ("aa", "AB"), ("aa", "BA"), ("ab", "BA")],
                         [(trial["cohort"], trial["order"]) for trial in trials])
        for pair in trials:
            for label in pair["order"]:
                run = pair["runs"][label]
                by_path = session / run["directory"]
                call = json.loads((by_path / "call.json").read_text(encoding="utf-8"))
                self.assertEqual(str(session / "same-app" / "decode.py"), call["app"])
                self.assertEqual(str(self.input), call["input"])
                self.assertEqual(["vhs", "--pal", "--length", "1", "--dsp-backend", "exact"], call["command"])
                self.assertEqual("0", call["download"])
                self.assertEqual("candidate" if label == "B" and pair["cohort"] != "aa" else "reference",
                                 call["variant"])
                self.assertEqual(0.1, run["process"]["estimated_post_setup_seconds"])
                self.assertGreater(run["process"]["wall_seconds"], 0)
                self.assertTrue(run["output_matches_reference"])
                signature = json.loads((session / run["output_signature"]).read_text())
                self.assertEqual([30, 75], [field["fileLoc"] for field in signature["fields"]])
                self.assertEqual(2, signature["artifacts"][".tbc.db"]["fields"])
                self.assertEqual(hashlib.sha256(b"1234").hexdigest(), signature["artifacts"][".tbc"]["fields"][0])

    def test_declared_empty_ancillary_and_absent_optional_are_valid(self):
        for build, role in ((self.reference, "reference"), (self.candidate, "candidate")):
            self.set_behavior(build, role, mode="empty-efm")
        self.manifest["cases"][0]["output"].update(required=[".tbc.db", ".efm"],
                                                  optional=["_chroma.tbc", ".pcm"], allow_empty=[".efm"])
        result = self.run_cli("--discard-verified-planes")
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        run = report["cases"][0]["pairs"][0]["runs"]["A"]
        self.assertFalse((session / run["directory"] / "capture.tbc").exists())
        signature = json.loads((session / run["output_signature"]).read_text())
        self.assertEqual(0, signature["artifacts"][".efm"]["bytes"])
        self.assertNotIn(".pcm", signature["artifacts"])
        self.assertTrue((session / run["directory"] / "capture.tbc.db").is_file())

    def test_recorded_gap_preserves_repeated_metadata_with_distinct_database_ordinals(self):
        for build, role in ((self.reference, "reference"), (self.candidate, "candidate")):
            self.set_behavior(build, role, mode="gap")
        self.manifest["cases"][0]["output"]["sequence"] = "recorded"
        result = self.run_cli()
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        signature = json.loads((session / report["cases"][0]["reference_signature"]).read_text())
        self.assertEqual([1, 1], [field["seqNo"] for field in signature["fields"]])
        self.assertEqual([0, 1], [field["output_ordinal"] for field in signature["fields"]])

    def test_fails_on_invalid_capture_or_changed_candidate(self):
        for mode, message in (
            ("reorder", "field sequence is out of order"),
            ("wrong-count", "expected 2"),
            ("omit-metadata", "Missing required capture output"),
            ("truncate", "expected 8 from field geometry"),
            ("wrong-db-field", "SQLite field row does not match"),
            ("change-db", "SQLite output differs"),
            ("change-video", "TBC metadata differs"),
            ("change-field", "field identity or metadata differs at ordinal 1"),
            ("change-plane", "Output plane .tbc differs at field ordinal 1"),
            ("omit-chroma", "Optional output presence differs"),
            ("empty-efm", "Empty capture output"),
            ("extra", "Undeclared capture output"),
        ):
            with self.subTest(mode=mode):
                self.set_behavior(self.candidate, "candidate", mode=mode)
                if mode == "empty-efm":
                    self.manifest["cases"][0]["output"]["optional"].append(".efm")
                result = self.run_cli()
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn(message, result.stderr)
                _, report = self.read_report(result)
                self.assertEqual("failed", report["status"])
                self.assertNotIn("performance", report["cases"][0])

    def test_handled_timeout_and_exit_keep_the_process_report(self):
        for mode, expected, timeout in (("timeout", "timeout", 0.25), ("exit", "failed", 8)):
            with self.subTest(mode=mode):
                self.set_behavior(self.reference, "reference", mode=mode)
                self.manifest["timing"]["timeout_seconds"] = timeout
                result = self.run_cli()
                self.assertEqual(1, result.returncode, result.stderr)
                session, report = self.read_report(result)
                info = json.loads((session / report["cases"][0]["pairs"][0]["runs"]["A"]["directory"]
                                   / "process.json").read_text())
                self.assertEqual(expected, info["status"])
                if mode == "exit":
                    self.assertEqual(7, info["exit_code"])

    def test_fingerprint_failure_and_plan_do_not_create_the_artifact_root(self):
        planned = self.run_cli("--plan")
        self.assertEqual(0, planned.returncode, planned.stderr)
        self.assertEqual("1" * 40, json.loads(planned.stdout)["builds"]["reference"]["declared_commit"])
        self.assertFalse(self.artifacts.exists())
        self.manifest["cases"][0]["input_sha256"] = "a" * 64
        wrong = self.run_cli()
        self.assertEqual(1, wrong.returncode)
        self.assertIn("Input SHA-256 mismatch", wrong.stderr)
        self.assertFalse(self.artifacts.exists())

    def test_declared_parameter_file_is_hashed_and_passed_as_an_absolute_path(self):
        parameters = self.workspace / "custom parameters.json"
        parameters.write_text("{}", encoding="utf-8")
        digest = hashlib.sha256(parameters.read_bytes()).hexdigest()
        self.manifest["cases"][0]["parameter_file"] = {"path": parameters.name, "sha256": digest}
        result = self.run_cli()
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        case = report["cases"][0]
        self.assertEqual(digest, case["parameter_file"]["sha256"])
        for label in ("A", "B"):
            call = session / case["pairs"][0]["runs"][label]["directory"] / "call.json"
            self.assertIn(str(parameters), json.loads(call.read_text())["command"])
        parameters.write_text('{"changed":true}', encoding="utf-8")
        modified = self.run_cli()
        self.assertEqual(1, modified.returncode)
        self.assertIn("Input SHA-256 mismatch", modified.stderr)

    def test_build_and_input_changes_stop_comparison(self):
        for mode, diagnostic in (("mutate", "Application mutated staged files"), ("mutate-input", "File changed")):
            with self.subTest(mode=mode):
                self.set_behavior(self.reference, "reference", mode=mode)
                result = self.run_cli()
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertIn(diagnostic, result.stderr)

    def test_cannot_write_inside_the_build_or_reuse_an_existing_run(self):
        nested = self.reference / "artifacts"
        bad = self.run_cli("--artifact-root", str(nested))
        self.assertEqual(1, bad.returncode)
        self.assertIn("cannot be inside a build", bad.stderr)
        self.assertFalse(nested.exists())
        self.artifacts.mkdir()
        sentinel = self.artifacts / "existing.txt"
        sentinel.write_text("leave untouched", encoding="utf-8")
        successes = [self.run_cli(), self.run_cli()]
        self.assertTrue(all(run.returncode == 0 for run in successes), [run.stderr for run in successes])
        self.assertNotEqual(self.read_report(successes[0])[0], self.read_report(successes[1])[0])
        self.assertEqual("leave untouched", sentinel.read_text(encoding="utf-8"))

    def test_replacing_staged_app_file_does_not_overwrite_an_existing_hard_link(self):
        probe = self.workspace / "hardlink-probe"
        try:
            os.link(self.input, probe)
        except OSError as error:
            if error.errno in (errno.EACCES, errno.EPERM, errno.ENOSYS, errno.EOPNOTSUPP):
                self.skipTest(f"Hard links are unavailable on the scratch filesystem: {error}")
            raise
        probe.unlink()
        self.set_behavior(self.reference, "reference", mode="link-app-file")
        result = self.run_cli()
        self.assertEqual(0, result.returncode, result.stderr)
        session, report = self.read_report(result)
        first = report["cases"][0]["pairs"][0]["runs"]["A"]
        retained = session / first["directory"] / "retained-behavior"
        self.assertEqual("reference", json.loads(retained.read_text())["variant"])

    def test_manifest_rejects_conflicting_args_paths_and_invalid_declared_build(self):
        for section, key, value, pattern in (
            ("case", "arguments", ["--dsp-backend=ipp-fast"], "Conflicting"),
            ("case", "arguments", ["--write-test-ldf=elsewhere"], "Conflicting"),
            ("case", "arguments", ["--write-test=elsewhere"], "Conflicting"),
            ("case", "name", "../outside", "Invalid case name"),
            ("reference", "entry", "../decode.py", "must be a filename"),
            ("reference", "commit", "not-a-commit", "40 hexadecimal digits"),
            ("case", "output", {"fields": 2, "required": ["../outside"]}, "safe artifact suffixes"),
        ):
            with self.subTest(key=key, value=value):
                target = self.manifest["cases"][0] if section == "case" else self.manifest[section]
                original, target[key] = target[key], value
                try:
                    result = self.run_cli()
                    self.assertEqual(1, result.returncode)
                    self.assertIn(pattern, result.stderr)
                    self.assertFalse(self.artifacts.exists())
                finally:
                    target[key] = original


class RfMetricsTests(unittest.TestCase):
    def test_wall_gate_uses_control_variation_and_pairs(self):
        def case(ab, aa):
            def trials(cohort, delta):
                return [{"cohort": cohort, "runs": {"A": {"process": {"wall_seconds": 10}},
                                                     "B": {"process": {"wall_seconds": 10 + delta}}}}
                        for _ in range(4)]
            return benchmark.summarize(trials("ab", ab) + trials("aa", aa), 2)["wall_time_gate"]
        self.assertEqual("within_limit", case(0.05, 0.02))
        self.assertEqual("inconclusive", case(0.30, 0.25))
        self.assertEqual("regression_observed", case(0.30, 0.02))

    def test_cpu_resource_failure_does_not_fabricate_a_value(self):
        with tempfile.TemporaryDirectory(prefix="rf resource ") as directory:
            hook = "windows_cpu_seconds" if sys.platform == "win32" else "cpu_checkpoint"
            with patch.object(rf_regression_process, hook, side_effect=OSError("CPU unavailable for this host")):
                value = rf_regression_process.run_process(
                    [sys.executable, "-B", "-c", "print('output')"], Path(directory), {}, 8)
            self.assertIn("CPU unavailable", value["cpu_unavailable"])
            self.assertNotIn("cpu_seconds", value)
