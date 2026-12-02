import ctypes
import importlib.util
from pathlib import Path
import struct
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("linux_native", Path(__file__).resolve().parents[1] / "verify-linux-native.py")
native = importlib.util.module_from_spec(spec)
spec.loader.exec_module(native)


class LinuxNativeAuditTests(unittest.TestCase):
    def test_realtime_arm64_checks_elf_machine_glibc_and_static_codec_dependencies(self):
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", header, 16, 3, 183)
        limits = dict(native.DEFAULT_LIMITS, GLIBC="2.35")
        versions = "Version needs section '.gnu.version_r':\n Name: GLIBC_2.35"
        libc = "(NEEDED) Shared library: [libc.so.6]"
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "libvhsdecode_realtime_preview.so"
            path.write_bytes(header)
            with patch.object(native, "run_tool", side_effect=[libc, versions, ""]):
                self.assertEqual(["libc.so.6"], native.audit_realtime_library(path, limits, "linux-arm64")["needed"])
            with self.assertRaisesRegex(ValueError, "Expected x86-64"):
                native.audit_realtime_library(path, limits, "linux-x64")
            with patch.object(native, "run_tool", side_effect=[libc, versions.replace("2.35", "2.36")]):
                with self.assertRaisesRegex(ValueError, "above GLIBC_2.35"):
                    native.audit_realtime_library(path, limits, "linux-arm64")
            for dynamic in (
                "(NEEDED) Shared library: [libavcodec.so.61]",
                "(NEEDED) Shared library: [ld-linux-x86-64.so.2]",
                "(RUNPATH) Library runpath: [$ORIGIN]",
            ):
                with self.subTest(dynamic=dynamic), patch.object(native, "run_tool", side_effect=[dynamic, versions, ""]):
                    with self.assertRaisesRegex(ValueError, "Unexpected Realtime runtime dependencies"):
                        native.audit_realtime_library(path, limits, "linux-arm64")

    def test_realtime_x64_keeps_glibc_vector_math_and_its_native_loader(self):
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", header, 16, 3, 62)
        libraries = ["ld-linux-x86-64.so.2", "libc.so.6", "libm.so.6", "libmvec.so.1"]
        dynamic = "\n".join(f"(NEEDED) Shared library: [{library}]" for library in libraries)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "libvhsdecode_realtime_preview.so"
            path.write_bytes(header)
            with patch.object(native, "run_tool", side_effect=[dynamic, "", ""]):
                self.assertEqual(libraries, native.audit_realtime_library(path, native.DEFAULT_LIMITS, "linux-x64")["needed"])
            wrong_loader = "(NEEDED) Shared library: [ld-linux-aarch64.so.1]"
            with patch.object(native, "run_tool", side_effect=[wrong_loader, "", ""]):
                with self.assertRaisesRegex(ValueError, "Unexpected Realtime runtime dependencies.*ld-linux-aarch64"):
                    native.audit_realtime_library(path, native.DEFAULT_LIMITS, "linux-x64")

    def test_optional_lttng_is_scoped_to_coreclr_provider_only(self):
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", header, 16, 3, 62)
        with tempfile.TemporaryDirectory() as directory:
            for filename, missing, accepted in (
                ("libcoreclrtraceptprovider.so", "liblttng-ust.so.0", True),
                ("libvhsdecode_ipp.so", "liblttng-ust.so.0", False),
                ("libcoreclrtraceptprovider.so", "libstdc++.so.6", False),
            ):
                path = Path(directory) / filename
                path.write_bytes(header)
                with patch.object(native, "run_tool", side_effect=[f"(NEEDED) Shared library: [{missing}]", "", f"{missing} => not found"]):
                    if accepted:
                        self.assertEqual([missing], native.audit_elf(path, native.DEFAULT_LIMITS)["optional_missing"])
                    else:
                        with self.assertRaises(ValueError):
                            native.audit_elf(path, native.DEFAULT_LIMITS)

    def test_missing_system_dependency_fails_elf_audit(self):
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", header, 16, 3, 62)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "missing.so"
            path.write_bytes(header)
            with patch.object(native, "run_tool", side_effect=[
                "(NEEDED) Shared library: [libstdc++.so.6]", "", "libstdc++.so.6 => not found"]):
                with self.assertRaisesRegex(ValueError, "Unresolved ELF dependencies"):
                    native.audit_elf(path, native.DEFAULT_LIMITS)

    def test_package_checks_nested_elf_before_accepting_root_assets(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ("decode", "libcoreclr.so", "libe_sqlite3.so", "libsndfile.so", "libsoxr.so", "libvhsdecode_ipp.so"):
                (root / name).write_bytes(b"\x7fELF")
            (root / "nested").mkdir()
            nested = root / "nested/newer.so"
            nested.write_bytes(b"\x7fELF")
            def audit(path, limits, rid):
                if path == nested:
                    raise ValueError("Requires GLIBC_2.35")
                return {}
            with patch.object(native, "audit_elf", side_effect=audit):
                with self.assertRaisesRegex(ValueError, "nested.*Requires GLIBC_2.35"):
                    native.audit_package(root, native.DEFAULT_LIMITS, Path("unused"))

    def test_package_cannot_omit_required_runtime_elf(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "decode").write_bytes(b"\x7fELF")
            with patch.object(native, "audit_elf", return_value={}):
                with self.assertRaisesRegex(ValueError, "missing required ELF: libcoreclr"):
                    native.audit_package(root, native.DEFAULT_LIMITS, Path("unused"))

    def test_runtime_info_layout_matches_real_c_abi(self):
        self.assertEqual(240, ctypes.sizeof(native.IppRuntimeInfo))
        self.assertEqual(32, native.IppRuntimeInfo.cpu_features.offset)
        self.assertEqual(48, native.IppRuntimeInfo.ipp_name.offset)
        self.assertEqual(208, native.IppRuntimeInfo.ipp_target_cpu.offset)

    def test_version_definitions_do_not_raise_import_baseline(self):
        text = """Version definition section '.gnu.version_d' contains 1 entry:
  Name: GLIBC_2.43
Version needs section '.gnu.version_r' contains 3 entries:
  Name: GLIBC_2.2.5 Flags: none
  Name: GLIBC_2.34 Flags: none
  Name: GLIBCXX_3.4.11 Flags: none
  Name: CXXABI_1.3.9 Flags: none
"""
        actual = native.parse_version_requirements(text)
        self.assertEqual(["2.2.5", "2.34"], actual["GLIBC"])
        native.enforce_version_limits(actual, native.DEFAULT_LIMITS)

    def test_all_abi_namespaces_have_enforced_limits(self):
        for namespace, newer in (("GLIBC", "2.35"), ("GLIBCXX", "3.4.30"), ("CXXABI", "1.3.14"), ("GCC", "4.3.0")):
            with self.subTest(namespace=namespace), self.assertRaises(ValueError):
                native.enforce_version_limits({namespace: [newer]}, native.DEFAULT_LIMITS)

    def test_unsupported_and_private_abi_requirements_are_rejected(self):
        for value in ("PRIVATE", "ABI_DT_RELR"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                native.parse_version_requirements("Version needs section '.gnu.version_r':\n Name: GLIBC_" + value)

    def test_numeric_version_order_and_trailing_zero_normalization(self):
        self.assertGreater(native.version_key("2.10"), native.version_key("2.9"))
        self.assertEqual(native.version_key("2.34"), native.version_key("2.34.0"))

    def test_cwd_absolute_and_escaping_loader_paths_are_rejected(self):
        for value in ("", "/opt/intel/oneapi/lib", ".", "$ORIGIN/../outside", "${ORIGIN}/../../", "$ORIGIN:"):
            with self.subTest(value=value), self.assertRaises(ValueError):
                native.parse_dynamic_section(f" 0x (RUNPATH) Library runpath: [{value}]")

    def test_origin_relative_loader_paths_are_allowed(self):
        needed, paths = native.parse_dynamic_section(""" 0x (NEEDED) Shared library: [libstdc++.so.6]
 0x (NEEDED) Shared library: [libc.so.6]
 0x (RUNPATH) Library runpath: [$ORIGIN:${ORIGIN}/native]
""")
        self.assertEqual(["libc.so.6", "libstdc++.so.6"], needed)
        self.assertEqual(["$ORIGIN:${ORIGIN}/native"], paths)

    def test_absolute_needed_library_paths_are_rejected(self):
        with self.assertRaises(ValueError):
            native.parse_dynamic_section(" 0x (NEEDED) Shared library: [/opt/intel/libipps.so]")

    def test_x64_executable_and_shared_elf_headers_are_accepted(self):
        for kind in (2, 3):
            with self.subTest(kind=kind):
                header = bytearray(64)
                header[:7] = b"\x7fELF\x02\x01\x01"
                struct.pack_into("<HH", header, 16, kind, 62)
                native.assert_elf(header, "linux-x64")

    def test_arm64_elf_architecture_is_distinct(self):
        header = bytearray(64)
        header[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", header, 16, 3, 183)
        native.assert_elf(header, "linux-arm64")
        with self.assertRaisesRegex(ValueError, "x86-64"):
            native.assert_elf(header, "linux-x64")

    def test_truncated_wrong_architecture_and_wrong_kind_are_rejected(self):
        good = bytearray(64)
        good[:7] = b"\x7fELF\x02\x01\x01"
        struct.pack_into("<HH", good, 16, 3, 62)
        cases = [good[:20], bytearray(64)]
        for offset, value in ((4, 1), (5, 2), (6, 0), (16, 1), (18, 183)):
            changed = good.copy()
            changed[offset] = value
            cases.append(changed)
        for header in cases:
            with self.subTest(header=bytes(header[:20])), self.assertRaises(ValueError):
                native.assert_elf(header, "linux-x64")

    def test_export_contract_is_complete(self):
        contract = Path(__file__).resolve().parents[2] / "src/VHSDecode.Ipp.Native/include/vhsdecode_ipp.h"
        exports = native.expected_exports(contract)
        self.assertIn("vhsdecode_ipp_fft64_forward_real", exports)
        self.assertIn("vhsdecode_ipp_sos32_set_state", exports)
        self.assertIn("vhsdecode_ipp_status_string", exports)
        self.assertGreaterEqual(len(exports), 38)


if __name__ == "__main__":
    unittest.main()
