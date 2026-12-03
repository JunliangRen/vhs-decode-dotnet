#!/usr/bin/env python3
"""Generate the shared PAL VHS fixture or exercise Exact on one supported native host."""

import argparse
from pathlib import Path
import subprocess
import sys

from pal_rf_decode import FFT_BACKENDS, NATIVE_PLATFORMS, decode
from pal_rf_fixture import check_fixture, generate_pal_rf


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("generate").add_argument("fixture", type=Path)
    run = commands.add_parser("decode")
    run.add_argument("cli", type=Path)
    run.add_argument("fixture", type=Path)
    run.add_argument("output", type=Path)
    run.add_argument("--platform", choices=NATIVE_PLATFORMS, required=True)
    run.add_argument("--default-backend", action="store_true", help="Verify automatic selection with no IPP")
    args = parser.parse_args()
    if args.command == "generate":
        args.fixture.parent.mkdir(parents=True, exist_ok=True)
        generate_pal_rf(args.fixture, "vhs")
        print(check_fixture(args.fixture))
    else:
        fft = "vdsp" if args.default_backend and args.platform == "osx-arm64" else "managed"
        decode(args.cli.resolve(), args.fixture.resolve(), args.output.resolve(), args.platform,
               fft=fft, automatic=args.default_backend)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.TimeoutExpired) as error:
        sys.exit(f"Native PAL RF validation failed: {error}")
