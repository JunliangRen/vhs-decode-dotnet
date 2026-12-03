#!/usr/bin/env python3
"""Compare one Exact PAL VHS frame from all native CI runners."""

import argparse
import json
from pathlib import Path
import sys

from pal_rf_comparison import PLATFORMS, compare


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for target in PLATFORMS:
        parser.add_argument(target, type=Path)
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    report = {"passed": False}
    try:
        compare({target: vars(args)[target] for target in PLATFORMS}, report)
        report["passed"] = True
    except (OSError, KeyError, TypeError, ValueError) as error:
        report["error"] = str(error)
    result = json.dumps(report, indent=2, allow_nan=False) + "\n"
    args.report.write_text(result, encoding="utf-8", newline="\r\n")
    print(result, end="")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
