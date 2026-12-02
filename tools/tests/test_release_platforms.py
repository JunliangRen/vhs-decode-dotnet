import importlib.util
import struct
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


def native_header(rid, *, executable=False, wrong_bitness=False):
    platform, arch = rid.split("-")
    if platform == "win":
        data = bytearray(104)
        data[:2] = b"MZ"
        struct.pack_into("<I", data, 60, 64)
        data[64:68] = b"PE\0\0"
        struct.pack_into("<H", data, 68, {"x64": 0x8664, "arm64": 0xAA64}[arch])
        struct.pack_into("<HHH", data, 84, 16, 2 if executable else 0x2000,
                         0x10B if wrong_bitness else 0x20B)
    elif platform == "linux":
        data = bytearray(152)
        data[:7] = b"\x7fELF\x02\x01\x01"
        if wrong_bitness:
            data[4] = 1
        struct.pack_into("<HH", data, 16, 2 if executable else 3, {"x64": 62, "arm64": 183}[arch])
        struct.pack_into("<Q", data, 32, 64)  # Program header table
        struct.pack_into("<HH", data, 54, 56, 1)
        struct.pack_into("<IIQQQQ", data, 64, 2, 0, 120, 0, 0, 32)
    else:
        data = bytearray(32)
        struct.pack_into("<IIII", data, 0, 0xFEEDFACE if wrong_bitness else 0xFEEDFACF,
                         {"x64": 0x01000007, "arm64": 0x0100000C}[arch], 0, 2 if executable else 6)
    return bytes(data)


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
                payload = native_header(rid)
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

    def test_rejects_wrong_native_kind_even_when_the_pack_matches_staging(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        for rid, item in self.platforms.items():
            other = rid.split("-")[0] + ("-arm64" if rid.endswith("-x64") else "-x64")
            for payload in (native_header(other), native_header(rid, executable=True),
                            native_header(rid, wrong_bitness=True), native_header(rid)[:18]):
                with self.subTest(rid=rid, payload=payload):
                    library = item["library"]
                    (self.staged / rid / library).write_bytes(payload)
                    assets = {**self.assets, f"runtimes/{rid}/native/{library}": payload}
                    self.write_package(assets.items())
                    with self.assertRaisesRegex(ValueError, rf"{rid}.*matching 64-bit dynamic library"):
                        release.verify_package(self.platforms, self.package, self.staged)
            (self.staged / rid / item["library"]).write_bytes(native_header(rid))

    def test_rejects_linux_pie_with_a_matching_machine_and_et_dyn(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        rid = "linux-arm64"
        library = self.platforms[rid]["library"]
        for error in ("interpreter", "static-pie", "table-truncated", "dynamic-outside-file"):
            payload = bytearray(native_header(rid))
            if error == "interpreter":
                struct.pack_into("<I", payload, 64, 3)  # PT_INTERP
            elif error == "static-pie":
                struct.pack_into("<QQ", payload, 120, 0x6FFFFFFB, 0x08000000)
            elif error == "table-truncated":
                struct.pack_into("<H", payload, 56, 2)
            else:
                struct.pack_into("<Q", payload, 72, len(payload))
            with self.subTest(error=error):
                (self.staged / rid / library).write_bytes(payload)
                assets = {**self.assets, f"runtimes/{rid}/native/{library}": payload}
                self.write_package(assets.items())
                with self.assertRaisesRegex(ValueError, "linux-arm64.*matching 64-bit dynamic library"):
                    release.verify_package(self.platforms, self.package, self.staged)

    def test_rejects_empty_or_swapped_arm64_payloads_even_at_the_right_path(self):
        release.stage_native_assets(self.platforms, self.downloads, self.staged)
        for wrong in (b"", b"linux-x64"):
            with self.subTest(payload=wrong):
                self.write_package({**self.assets, self.linux_arm: wrong}.items())
                with self.assertRaisesRegex(ValueError, "differs.*linux-arm64"):
                    release.verify_package(self.platforms, self.package, self.staged)
