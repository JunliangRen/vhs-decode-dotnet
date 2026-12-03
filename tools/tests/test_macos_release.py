import hashlib
from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
import unittest
from zipfile import ZipFile


TOOLS = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOLS))


def load_tool(filename):
    path = TOOLS / filename
    spec = spec_from_file_location(path.stem, path)
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


build = load_tool("build-macos-release.py")
verify = load_tool("verify-macos-release.py")


class MachOAuditTests(unittest.TestCase):
    def test_accepts_system_and_app_local_libraries(self):
        raw = ("decode:\n"
               "\t@rpath/libhostfxr.dylib (compatibility version 0.0.0, current version 0.0.0)\n"
               "\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1.0.0)\n"
               "\t/System/Library/Frameworks/CoreFoundation.framework/Versions/A/CoreFoundation\n")
        build.validate_library_paths(build.library_paths(raw), {"libhostfxr.dylib"})

    def test_rejects_nonportable_and_missing_load_paths(self):
        for path in ("/opt/homebrew/lib/libFLAC.dylib", "/usr/local/lib/libogg.dylib",
                     "@rpath/libmissing.dylib", "@loader_path/../libknown.dylib", "libknown.dylib"):
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "Unexpected Mach-O load path"):
                build.validate_library_paths([path], {"libknown.dylib"})

    def test_checks_macos_minimum_and_loader_rpath(self):
        image = ("Load command 1\n      cmd LC_BUILD_VERSION\n platform MACOS\n    minos 15.0\n"
                 "Load command 2\n      cmd LC_RPATH\n     path @loader_path (offset 12)\n")
        build.audit_load_commands(image)
        build.audit_load_commands(image.replace("platform MACOS", "platform 1").replace("15.0", "15.0.0"))
        with self.assertRaisesRegex(ValueError, "requires macOS 26.0"):
            build.audit_load_commands(image.replace("15.0", "26.0"))
        with self.assertRaisesRegex(ValueError, "does not target macOS"):
            build.audit_load_commands(image.replace("platform MACOS", "platform IOS"))
        with self.assertRaisesRegex(ValueError, "Unexpected Mach-O run path"):
            build.audit_load_commands(image.replace("@loader_path", "/tmp/build"))
        with self.assertRaisesRegex(ValueError, "Missing Mach-O macOS deployment target"):
            build.audit_load_commands("Load command 1\n      cmd LC_SEGMENT_64\n")
        build.audit_load_commands("Load command 1\ncmd LC_VERSION_MIN_MACOSX\nversion 10.15\nsdk 11.0\n")


class IntelPackageTests(unittest.TestCase):
    def test_copies_the_notices_from_each_resolved_dotnet_pack(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            assets = root / "project.assets.json"
            dependencies = []
            for name in build.RUNTIME_PACKS:
                pack = root / name.lower() / "11.0.1"
                pack.mkdir(parents=True)
                (pack / "LICENSE.txt").write_text(name, encoding="utf-8")
                (pack / "THIRD-PARTY-NOTICES.TXT").write_text(name, encoding="utf-8")
                dependencies.append({"name": name, "version": "[11.0.1, 11.0.1]"})
            assets.write_text(json.dumps({"packageFolders": {str(root): {}}, "project": {"frameworks": {
                "net11.0": {"downloadDependencies": dependencies},
            }}}), encoding="utf-8")
            build.copy_runtime_notices(assets, root / "licenses")
            for name in build.RUNTIME_PACKS:
                notices = root / "licenses/dotnet" / name / "THIRD-PARTY-NOTICES.TXT"
                self.assertEqual(notices.read_text(encoding="utf-8"), name)

    def test_hash_mismatch_fails_before_extraction(self):
        with tempfile.TemporaryDirectory() as directory:
            package = Path(directory) / "intel.whl"
            package.write_bytes(b"test")
            build.check_hash(package, hashlib.sha256(b"test").hexdigest())
            with self.assertRaisesRegex(ValueError, "SHA-256"):
                build.check_hash(package, "0" * 64)

    def test_extracts_selected_apple_assets_and_license(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            wheel = root / "intel.whl"
            with ZipFile(wheel, "w") as archive:
                archive.writestr("ipp_static.data/data/lib/libipps.a", b"archive")
                archive.writestr("ipp_static.data/data/include/unexpected.h", b"unrelated")
                archive.writestr("ipp_static.dist-info/LICENSE.txt", "Intel license")
            licenses = root / "licenses"
            licenses.mkdir()
            build.extract_ipp(wheel, root / "prefix", "static", licenses)
            self.assertEqual((root / "prefix/lib/libipps.a").read_bytes(), b"archive")
            self.assertEqual((licenses / "static-LICENSE.txt").read_text(), "Intel license")
            self.assertFalse((root / "prefix/include").exists())

    def test_bridge_is_restored_even_when_decode_fails(self):
        with tempfile.TemporaryDirectory() as directory:
            bridge = Path(directory) / "libvhsdecode_ipp.dylib"
            bridge.write_bytes(b"bridge")
            with self.assertRaisesRegex(ValueError, "failure"):
                with verify.without_bridge(bridge):
                    self.assertFalse(bridge.exists())
                    raise ValueError("failure")
            self.assertEqual(bridge.read_bytes(), b"bridge")


class DecodeEvidenceTests(unittest.TestCase):
    def test_ipp_version_must_be_the_runtime_diagnostic(self):
        verify.verify_ipp_log("Decoding\nIntel IPP DSP backend: 2021.9.1 (target=l9)\n", "2021.9.1")
        verify.verify_ipp_log(
            "2026-12-01 10:00:00,000 - lddecode - INFO - Intel IPP DSP backend: 2021.9.1 (target=l9)\n",
            "2021.9.1")
        for log in ("Intel IPP DSP backend: 2021.9.10", "Detected Intel IPP 2021.9.1", ""):
            with self.subTest(log=log), self.assertRaisesRegex(ValueError, "did not load"):
                verify.verify_ipp_log(log, "2021.9.1")

    def test_database_requires_the_same_field_id_parity_and_rf_position(self):
        with tempfile.TemporaryDirectory() as directory:
            database = Path(directory) / "capture.tbc.db"
            with sqlite3.connect(database) as connection:
                connection.executescript(
                    "CREATE TABLE field_record(field_id INTEGER, is_first_field INTEGER, file_loc INTEGER);"
                    "INSERT INTO field_record VALUES(1,0,768000),(0,1,0);")
            connection.close()
            fields = [{"seqNo": 1, "isFirstField": True, "fileLoc": 0},
                      {"seqNo": 2, "isFirstField": False, "fileLoc": 768000}]
            evidence = verify.verify_database(database, fields)
            self.assertEqual(len(evidence["schema_sha256"]), 64)
            for updated in ({"seqNo": 3}, {"isFirstField": True}, {"fileLoc": 760000}):
                with self.subTest(updated=updated), self.assertRaisesRegex(ValueError, "field rows differ"):
                    verify.verify_database(database, [fields[0], {**fields[1], **updated}])


if __name__ == "__main__":
    unittest.main()
