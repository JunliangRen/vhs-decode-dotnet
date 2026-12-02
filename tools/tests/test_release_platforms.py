import importlib.util
from pathlib import Path
import tempfile
import unittest
from zipfile import ZipFile
import warnings


spec = importlib.util.spec_from_file_location(
    "release_platforms", Path(__file__).resolve().parents[1] / "release_platforms.py"
)
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleasePlatformContractTests(unittest.TestCase):
    def test_keeps_cli_artifacts_distinct_from_the_six_realtime_assets(self):
        platforms = release.load_platforms()
        self.assertEqual(
            {"win-x64", "linux-x64", "linux-arm64", "osx-x64"},
            {rid for rid, platform in platforms.items() if platform["cli"]},
        )
        rows = release.realtime_matrix(platforms)["include"]
        self.assertEqual(6, len(rows))
        self.assertEqual(
            {"win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"},
            {row["rid"] for row in rows},
        )
        arm = next(row for row in rows if row["rid"] == "linux-arm64")
        self.assertEqual(
            {"rid": "linux-arm64", "arch": "arm64", "runner": "ubuntu-22.04-arm",
             "library": "libvhsdecode_realtime_preview.so", "glibc": "2.35"},
            arm,
        )

    def test_every_realtime_consumer_has_a_strict_gate_and_intel_mac_keeps_compatibility(self):
        platforms = release.load_platforms()
        build = {row["rid"]: row for row in release.realtime_matrix(platforms)["include"]}
        rows = release.realtime_consumer_matrix(platforms)["include"]
        strict = {row["rid"]: row for row in rows if row["require_realtime"]}
        self.assertEqual(set(build), set(strict))
        self.assertEqual(7, len(rows))
        for rid, entry in build.items():
            runner = "macos-26-intel" if rid == "osx-x64" else entry["runner"]
            self.assertEqual(dict(entry, runner=runner, require_realtime=True), strict[rid])
        self.assertEqual("macos-15-intel", build["osx-x64"]["runner"])
        self.assertEqual(
            [dict(build["osx-x64"], require_realtime=False)],
            [row for row in rows if not row["require_realtime"]],
        )

    def test_cli_release_gate_rejects_realtime_only_and_unsupported_targets(self):
        platforms = release.load_platforms()
        for rid in ("win-x64", "linux-x64", "linux-arm64", "osx-x64"):
            with self.subTest(rid=rid):
                release.require_cli_release(platforms, rid)
        for rid in ("osx-arm64", "win-arm64", "linux-musl-arm64"):
            with self.subTest(rid=rid), self.assertRaisesRegex(ValueError, "not a CLI release platform"):
                release.require_cli_release(platforms, rid)

    def test_rejects_invalid_platform_definitions(self):
        document = release.MANIFEST.read_text(encoding="utf-8")
        invalid = [
            (document.replace("<ItemGroup>", """<ItemGroup Condition="false">"""), "one ItemGroup"),
            (document.replace("linux-arm64", "linux-x64"), "duplicate"),
            (document.replace("linux-arm64", "linux-musl-arm64"), "Invalid or duplicate"),
            (document.replace('LinuxGlibc="2.35"', ""), "requires a glibc baseline"),
            (document.replace('RealtimeRunner="ubuntu-22.04-arm"', ""), "invalid Realtime"),
            (document.replace('RealtimePerformanceRunner="macos-26-intel"',
                              'RealtimePerformanceRunner="macos-15-intel"'), "distinct Realtime"),
            (document.replace('RealtimePerformanceRunner="macos-26-intel"',
                              'RealtimePerformanceRunner="macos 26 intel"'), "distinct Realtime"),
            (document.replace("libvhsdecode_realtime_preview.so", "foreign.so"), "invalid Realtime"),
            (document.replace('CliPackage="true"', 'CliPackage="false"'), "supported release product"),
        ]
        with tempfile.TemporaryDirectory() as temporary:
            manifest = Path(temporary) / "manifest.props"
            for contents, error in invalid:
                with self.subTest(error=error):
                    manifest.write_text(contents, encoding="utf-8", newline="\r\n")
                    with self.assertRaisesRegex(ValueError, error):
                        release.load_platforms(manifest)


class RealtimePackageAssetsTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.downloads = self.root / "downloads"
        self.staged = self.root / "native"
        self.package = self.root / "test.nupkg"
        self.platforms = release.load_platforms()
        self.assets = {}
        for rid, item in self.platforms.items():
            if item["library"]:
                name = item["library"]
                directory = self.downloads / f"realtime-native-{rid}"
                directory.mkdir(parents=True)
                payload = rid.encode("ascii")
                (directory / name).write_bytes(payload)
                self.assets[f"runtimes/{rid}/native/{name}"] = payload
        self.linux_arm = "runtimes/linux-arm64/native/libvhsdecode_realtime_preview.so"

    def write_package(self, entries):
        with ZipFile(self.package, "w") as package:
            package.writestr("lib/net11.0/VHSDecode.Preview.Realtime.dll", b"managed")
            for name, payload in entries:
                package.writestr(name, payload)

    def test_stages_and_verifies_the_exact_native_payload_for_every_rid(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        self.write_package(self.assets.items())
        release.verify_package(self.platforms, self.package, self.staged)

    def test_fails_before_partial_staging_if_arm64_artifact_is_missing_or_empty(self):
        source = self.downloads / "realtime-native-linux-arm64/libvhsdecode_realtime_preview.so"
        source.unlink()
        for exists in (False, True):
            with self.subTest(empty=exists):
                if exists:
                    source.touch()
                with self.assertRaisesRegex(ValueError, "Missing or empty.*linux-arm64"):
                    release.stage_native_assets(self.platforms, self.downloads, self.staged)
                self.assertFalse(self.staged.exists())

    def test_rejects_missing_extra_and_duplicate_assets(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        fixtures = [
            ([(key, value) for key, value in self.assets.items() if key != self.linux_arm],
             r"Missing: \['runtimes/linux-arm64/"),
            ([*self.assets.items(), ("runtimes/linux-musl-arm64/native/library.so", b"extra")],
             r"unexpected: \['runtimes/linux-musl-arm64/"),
            ([*self.assets.items(), (self.linux_arm, b"duplicated")],
             r"duplicates: \['runtimes/linux-arm64/"),
        ]
        for entries, error in fixtures:
            with self.subTest(error=error), warnings.catch_warnings():
                warnings.filterwarnings("ignore", message="Duplicate name:.*")
                self.write_package(entries)
                with self.assertRaisesRegex(ValueError, error):
                    release.verify_package(self.platforms, self.package, self.staged)

    def test_rejects_empty_or_swapped_arm64_payloads_even_at_the_right_path(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        for wrong in (b"", b"linux-x64"):
            with self.subTest(payload=wrong):
                self.write_package({**self.assets, self.linux_arm: wrong}.items())
                with self.assertRaisesRegex(ValueError, "differs.*linux-arm64"):
                    release.verify_package(self.platforms, self.package, self.staged)
