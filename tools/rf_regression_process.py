"""Shared app staging and timed subprocess execution for the RF comparator."""

import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import tempfile
import time

from rf_regression_manifest import checked_path, file_stamp, fingerprint, is_link


def write_report(path, report):
    path = checked_path(path.parent) / path.name
    text = json.dumps(report, indent=2, allow_nan=False) + "\n"
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".rf-report-", delete=False) as stream:
        temporary = Path(stream.name)
        try:
            stream.write(text.replace("\n", "\r\n").encode("utf-8"))
            stream.close()
            os.replace(temporary, path)
        finally:
            stream.close()
            temporary.unlink(missing_ok=True)


class AppSlot:
    """Switch build files without changing the app's absolute load path."""

    def __init__(self, directory):
        self.directory = directory
        self.directory.mkdir()
        self.build = None
        self.stamps = {}

    def verify(self):
        checked_path(self.directory)
        seen_files = set()
        seen_dirs = set()
        for folder, dirs, files in os.walk(self.directory, onerror=raise_error):
            for directory in dirs:
                path = Path(folder) / directory
                if is_link(path.lstat()):
                    raise ValueError(f"Application created a directory link: {path}")
                seen_dirs.add(path.relative_to(self.directory).as_posix())
            for filename in files:
                path = Path(folder) / filename
                name = path.relative_to(self.directory).as_posix()
                actual = file_stamp(path)
                if self.stamps.get(name) != actual:
                    raise ValueError(f"Application mutated staged files: {path}")
                seen_files.add(name)
        expected_dirs = self.build.directories if self.build else set()
        if seen_files != self.stamps.keys() or seen_dirs != expected_dirs:
            raise ValueError(f"Application layout changed: {self.directory}")

    def stage(self, build):
        self.verify()
        if self.build is build:
            return
        previous = self.build
        if previous:
            for name in previous.files.keys() - build.files.keys():
                (self.directory / name).unlink()
                del self.stamps[name]
            for name in sorted(previous.directories - build.directories, key=lambda value: -value.count("/")):
                (self.directory / name).rmdir()
        for name in sorted(build.directories):
            (self.directory / name).mkdir(exist_ok=True)
        for name, source in build.files.items():
            source.verify_stamp()
            earlier = previous.files.get(name) if previous else None
            if earlier and earlier.sha256 == source.sha256 and earlier.stamp[4] == source.stamp[4]:
                continue
            destination = self.directory / name
            descriptor, temporary_path = tempfile.mkstemp(dir=destination.parent, prefix=".rf-app-")
            os.close(descriptor)
            temporary = Path(temporary_path)
            try:
                shutil.copy2(source.path, temporary)
                if fingerprint(temporary).sha256 != source.sha256:
                    raise ValueError(f"Build file changed while staging: {source.path}")
                os.replace(temporary, destination)
                self.stamps[name] = file_stamp(destination)
            finally:
                temporary.unlink(missing_ok=True)
        self.build = build


def raise_error(error):
    raise error


def cpu_checkpoint():
    if os.name == "nt":
        return None
    import resource
    usage = resource.getrusage(resource.RUSAGE_CHILDREN)
    return usage.ru_utime + usage.ru_stime


def windows_cpu_seconds(process):
    import ctypes
    from ctypes import wintypes
    creation, exit_time, kernel, user = (wintypes.FILETIME() for _ in range(4))
    get_process_times = ctypes.WinDLL("kernel32", use_last_error=True).GetProcessTimes
    get_process_times.argtypes = [wintypes.HANDLE, *[ctypes.POINTER(wintypes.FILETIME)] * 4]
    get_process_times.restype = wintypes.BOOL
    # The native Popen handle stays valid after wait, including for short-lived commands.
    status = get_process_times(int(process._handle), ctypes.byref(creation), ctypes.byref(exit_time),
                               ctypes.byref(kernel), ctypes.byref(user))
    if not status:
        raise ctypes.WinError(ctypes.get_last_error())
    return sum((value.dwHighDateTime << 32) + value.dwLowDateTime for value in (kernel, user)) / 10_000_000.0


def stop_tree(process):
    if os.name != "nt":
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    else:
        system_root = os.environ.get("SystemRoot")
        if system_root:
            taskkill = Path(system_root) / "System32" / "taskkill.exe"
            try:
                subprocess.run([str(taskkill), "/T", "/F", "/PID", str(process.pid)], timeout=10,
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            except (OSError, subprocess.TimeoutExpired):
                pass
        if process.poll() is None:
            process.kill()
    process.wait(timeout=10)


POST_SETUP = re.compile(rb"to decode ([1-9][0-9]*) frames? \(([0-9]+(?:\.[0-9]+)?) FPS post-setup\)")


def post_setup_metrics(directory):
    for filename in ("stdout.txt", "stderr.txt"):
        with (directory / filename).open("rb") as stream:
            stream.seek(max((directory / filename).stat().st_size - 65536, 0))
            matches = POST_SETUP.findall(stream.read())
        if matches:
            frames, fps = matches[-1]
            rate = float(fps)
            if rate > 0:
                return {"post_setup_fps": rate, "estimated_post_setup_seconds": int(frames) / rate}
    return {}


def run_process(command, directory, environment, timeout):
    report = {"command": command, "exit_code": None, "status": "launch_failed"}
    started = None
    try:
        pre_cpu = cpu_checkpoint()
    except (OSError, ImportError) as error:
        report["cpu_unavailable"] = str(error)
        pre_cpu = None
    try:
        with (directory / "stdout.txt").open("xb") as stdout, (directory / "stderr.txt").open("xb") as stderr:
            started = time.perf_counter()
            with subprocess.Popen(command, cwd=directory, env=environment, stdin=subprocess.DEVNULL,
                                  stdout=stdout, stderr=stderr, start_new_session=os.name != "nt") as process:
                try:
                    process.wait(timeout=timeout)
                except subprocess.TimeoutExpired:
                    report["status"] = "timeout"
                    report["wall_seconds"] = time.perf_counter() - started
                    stop_tree(process)
                except BaseException:
                    report["status"] = "interrupted"
                    stop_tree(process)
                    raise
                else:
                    report["status"] = "complete" if process.returncode == 0 else "failed"
                report["exit_code"] = process.returncode
                if "wall_seconds" not in report:
                    report["wall_seconds"] = time.perf_counter() - started
                try:
                    if os.name == "nt":
                        report["cpu_seconds"] = windows_cpu_seconds(process)
                        report["cpu_scope"] = "decoder process only"
                    elif pre_cpu is not None:
                        report["cpu_seconds"] = cpu_checkpoint() - pre_cpu
                        report["cpu_scope"] = "waited decoder and descendants it reaped"
                except OSError as error:
                    report["cpu_unavailable"] = str(error)
        report.update(post_setup_metrics(directory))
    except (OSError, subprocess.SubprocessError) as error:
        report["error"] = str(error)
    finally:
        write_report(directory / "process.json", report)
    if report["status"] != "complete" or "error" in report:
        raise ValueError(f"Decoder {report['status']} at {directory}: {report.get('error', report['exit_code'])}")
    return report
