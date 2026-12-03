import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


TOOLS = Path(__file__).resolve().parents[1]


class PalRfToolEntrypointTests(unittest.TestCase):
    def test_help_works_outside_checkout_directory(self):
        scripts = (
            "compare-pal-rf.py",
            "generate-realtime-pal-rf.py",
            "verify-accelerated-pal-rf.py",
            "verify-linux-arm64-release.py",
            "verify-linux-release.py",
            "verify-macos-release.py",
            "verify-pal-rf.py",
            "verify-preview-pal-rf.py",
        )
        with tempfile.TemporaryDirectory(prefix="rf tools ") as working_directory:
            for script in scripts:
                with self.subTest(script=script):
                    result = self.run_tool(TOOLS / script, working_directory, "--help")
                    self.assertEqual(0, result.returncode, result.stderr)
                    self.assertIn("usage:", result.stdout)

    def test_realtime_fixture_tool_runs_with_only_shared_fixture_module(self):
        with tempfile.TemporaryDirectory(prefix="fixture tools ") as directory:
            tool_copy = Path(directory) / "tools"
            tool_copy.mkdir()
            script = tool_copy / "generate-realtime-pal-rf.py"
            shutil.copyfile(TOOLS / script.name, script)
            shutil.copyfile(TOOLS / "pal_rf_fixture.py", tool_copy / "pal_rf_fixture.py")
            fixture = Path(directory) / "pal-vhs-40msps.s16"
            result = self.run_tool(script, directory, fixture)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(
                "d9615f700c9eff6f16887309efd07b7c11b30604e4aca089983165c878c40744",
                hashlib.sha256(fixture.read_bytes()).hexdigest())

    def test_file_decode_fixture_keeps_the_canonical_digest(self):
        with tempfile.TemporaryDirectory(prefix="rf fixture ") as directory:
            fixture = Path(directory) / "pal-vhs.s16"
            result = self.run_tool(TOOLS / "verify-pal-rf.py", directory, "generate", fixture)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(
                "6fbb241b23f632cfe5deea44b1d1d0069e1727dc169695fd229553160081e53d",
                hashlib.sha256(fixture.read_bytes()).hexdigest())

    @staticmethod
    def run_tool(script, cwd, *arguments):
        environment = os.environ.copy()
        environment.pop("PYTHONPATH", None)
        return subprocess.run(
            [sys.executable, "-B", str(script), *map(str, arguments)], cwd=cwd, env=environment,
            capture_output=True, text=True, timeout=30)
