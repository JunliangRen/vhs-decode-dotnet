#!/usr/bin/env python3
"""Decode and seek actual VHS preview media served by the CLI over loopback."""

import argparse
from pathlib import Path
import subprocess
import sys
from urllib.error import URLError

from pal_rf_preview import verify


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
