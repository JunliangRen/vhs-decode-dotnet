#!/usr/bin/env python3
"""Generate the shared 40 MSPS PAL VHS signal for the Realtime consumer tests."""

import argparse
import importlib.util
from pathlib import Path
import struct


spec = importlib.util.spec_from_file_location("pal_release", Path(__file__).with_name("verify-linux-release.py"))
pal = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pal)

LINE_SAMPLES = 2560
INPUT_RATE = 40_000_000
SAMPLE_COUNT = 4 * 625 * LINE_SAMPLES


def generate(path):
    # Alternate 312- and 313-line fields, with staggered PAL vertical pulses.
    frequencies = [4_100_000] * (625 * LINE_SAMPLES)
    start = 0
    for parity in range(2):
        rows = 312 + parity
        for row in range(9, rows):
            at = start + row * LINE_SAMPLES
            frequencies[at:at + 188] = [3_800_000] * 188
            if row >= 22:
                frequencies[at + 480:at + 2420] = [4_320_000] * 1940
        first_equalizer = start + (parity + 1) * LINE_SAMPLES // 2
        for slot in range(15):
            at = first_equalizer + slot * LINE_SAMPLES // 2
            width = 1092 if 5 <= slot < 10 else 94
            frequencies[at:at + width] = [3_800_000] * width
        start += rows * LINE_SAMPLES

    steps = {hz: (hz << 32) // INPUT_RATE for hz in set(frequencies)}
    phase = 0
    with path.open("wb") as stream:
        for _ in range(SAMPLE_COUNT // len(frequencies)):
            for offset in range(0, len(frequencies), LINE_SAMPLES):
                samples = []
                for hz in frequencies[offset:offset + LINE_SAMPLES]:
                    phase = (phase + steps[hz]) & 0xFFFFFFFF
                    samples.append(pal.CARRIER[phase >> 24])
                stream.write(struct.pack(f"<{LINE_SAMPLES}h", *samples))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", type=Path)
    args = parser.parse_args()
    args.fixture.parent.mkdir(parents=True, exist_ok=True)
    generate(args.fixture)
    print(f"{pal.sha256(args.fixture)}  {args.fixture.name}")
