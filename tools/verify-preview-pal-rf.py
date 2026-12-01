#!/usr/bin/env python3
"""Decode and seek actual VHS preview media served by the CLI over loopback."""

import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
import time
from urllib.request import build_opener, ProxyHandler
from urllib.error import URLError


def get(opener, base, path):
    with opener.open(base + path, timeout=150) as response:
        return response.read()


def verify(cli, fixture, work, backend, environment=None, *, explicit_backend=False):
    work.mkdir(parents=True)
    preview_input = work / "preview.s16"
    # Use whole pairs of the fixture's 313-line fields and span three HLS windows.
    pair = fixture.read_bytes()[:2 * 2 * 313 * 2560]
    if len(pair) != 2 * 2 * 313 * 2560:
        raise ValueError("PAL RF fixture is too short")
    with preview_input.open("wb") as stream:
        for _ in range(110):
            stream.write(pair)
    command = ["dotnet", str(cli)] if cli.suffix == ".dll" else [str(cli)]
    backend_args = ["--dsp-backend", backend] if explicit_backend else []
    log = work / "console.txt"
    opener = build_opener(ProxyHandler({}))
    with log.open("wb") as console:
        process = subprocess.Popen(
            [*command, "vhs", "--pal", "--preview-server", "--preview-port", "0", *backend_args,
             "--threads", "2", "--compat-version", "v0.4.0", str(preview_input)],
            stdout=console, stderr=subprocess.STDOUT, cwd=work, env=environment)
        try:
            deadline = time.monotonic() + 90
            while time.monotonic() < deadline:
                match = re.search(r"Preview server: (http://127\.0\.0\.1:\d+/)", log.read_text(encoding="utf-8", errors="replace"))
                if match:
                    base = match.group(1)
                    break
                if process.poll() is not None:
                    raise ValueError(f"Preview exited ({process.returncode}); see {log}")
                time.sleep(0.25)
            else:
                raise ValueError(f"Preview did not start; see {log}")

            info = json.loads(get(opener, base, "api/info"))
            if (info["system"], info["decodeBackend"]) != ("PAL", backend) or info["windowCount"] < 2:
                raise ValueError(f"Unexpected preview info: {info}")
            manifest = get(opener, base, "hls/index.m3u8").decode("utf-8")
            windows = [0, info["windowCount"] - 1]
            results = []
            for window in windows:
                prefix = f"hls/window/{window}"
                segment_path = prefix + "/segment/0.m4s"
                if segment_path.removeprefix("hls/") not in manifest:
                    raise ValueError(f"Missing preview window in manifest: {segment_path}")
                media = work / f"window-{window}.mp4"
                media.write_bytes(get(opener, base, prefix + "/init.mp4") + get(opener, base, segment_path))
                subprocess.run(["ffmpeg", "-v", "error", "-xerror", "-i", str(media), "-f", "null", "-"],
                               check=True, timeout=90)
                probe = subprocess.check_output(
                    ["ffprobe", "-v", "error", "-count_frames", "-select_streams", "v:0",
                     "-show_entries", "stream=codec_name,nb_read_frames", "-of", "json", str(media)],
                    timeout=90, text=True)
                stream = json.loads(probe)["streams"][0]
                if stream["codec_name"] != "h264" or int(stream["nb_read_frames"]) < 1:
                    raise ValueError(f"No playable H.264 frames in window {window}: {stream}")
                results.append({"window": window, "frames": int(stream["nb_read_frames"])})
            (work / "report.json").write_text(json.dumps({"preview": info, "windows": results}, indent=2) + "\n",
                                               encoding="utf-8", newline="\r\n")
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=10)
            preview_input.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("cli", "fixture", "work"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--expected-backend", required=True)
    parser.add_argument("--explicit-backend", action="store_true",
                        help="Pass the expected backend explicitly to the preview command.")
    args = parser.parse_args()
    verify(args.cli.resolve(), args.fixture.resolve(), args.work.resolve(), args.expected_backend,
           explicit_backend=args.explicit_backend)


if __name__ == "__main__":
    try:
        main()
    except (OSError, URLError, ValueError, KeyError, subprocess.SubprocessError) as error:
        sys.exit(f"PAL preview verification failed: {error}")
