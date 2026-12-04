"""Deterministic PAL RF source used by the compatibility and release gates."""

import hashlib
import struct

PAL_SHA256 = "6fbb241b23f632cfe5deea44b1d1d0069e1727dc169695fd229553160081e53d"


# Frozen integer carrier table: signal generation is independent of libm.
CARRIER = (
    12000, 11996, 11986, 11967, 11942, 11910, 11870, 11823, 11769, 11708, 11640, 11565, 11483, 11394, 11299, 11196, 11087, 10971, 10848, 10719, 10583, 10441, 10293, 10138, 9978, 9811, 9638, 9460, 9276, 9087, 8891, 8691, 8485, 8274, 8059, 7838, 7613, 7383, 7148, 6910, 6667, 6420, 6169, 5915, 5657, 5395, 5131, 4863, 4592, 4319, 4043, 3764, 3483, 3201, 2916, 2629, 2341, 2052, 1761, 1469, 1176, 883, 589, 294, 0, -294, -589, -883, -1176, -1469, -1761, -2052, -2341, -2629, -2916, -3201, -3483, -3764, -4043, -4319, -4592, -4863, -5131, -5395, -5657, -5915, -6169, -6420, -6667, -6910, -7148, -7383, -7613, -7838, -8059, -8274, -8485, -8691, -8891, -9087, -9276, -9460, -9638, -9811, -9978, -10138, -10293, -10441, -10583, -10719, -10848, -10971, -11087, -11196, -11299, -11394, -11483, -11565, -11640, -11708, -11769, -11823, -11870, -11910, -11942, -11967, -11986, -11996, -12000, -11996, -11986, -11967, -11942, -11910, -11870, -11823, -11769, -11708, -11640, -11565, -11483, -11394, -11299, -11196, -11087, -10971, -10848, -10719, -10583, -10441, -10293, -10138, -9978, -9811, -9638, -9460, -9276, -9087, -8891, -8691, -8485, -8274, -8059, -7838, -7613, -7383, -7148, -6910, -6667, -6420, -6169, -5915, -5657, -5395, -5131, -4863, -4592, -4319, -4043, -3764, -3483, -3201, -2916, -2629, -2341, -2052, -1761, -1469, -1176, -883, -589, -294, 0, 294, 589, 883, 1176, 1469, 1761, 2052, 2341, 2629, 2916, 3201, 3483, 3764, 4043, 4319, 4592, 4863, 5131, 5395, 5657, 5915, 6169, 6420, 6667, 6910, 7148, 7383, 7613, 7838, 8059, 8274, 8485, 8691, 8891, 9087, 9276, 9460, 9638, 9811, 9978, 10138, 10293, 10441, 10583, 10719, 10848, 10971, 11087, 11196, 11299, 11394, 11483, 11565, 11640, 11708, 11769, 11823, 11870, 11910, 11942, 11967, 11986, 11996
)
LINE_SAMPLES = 2560
TOTAL_LINES = 2003


def pal_line(line_number):
    samples = [10000] * LINE_SAMPLES
    field_line = (line_number - 10) % 313 if line_number >= 10 else -1
    if 0 <= field_line <= 7:
        first = 1092 if field_line in (3, 4, 5) else 94
        second = 1092 if field_line in (3, 4) else 94
        samples[:first] = [2000] * first
        samples[1280:1280 + second] = [2000] * second
    else:
        samples[:188] = [2000] * 188
        for index in range(400, LINE_SAMPLES):
            phase = (index - 400) % 320
            horizontal = -900 + phase * 1800 // 160 if phase < 160 else 900 - (phase - 160) * 1800 // 160
            samples[index] = 13500 + horizontal - 300 + line_number % 47 * 600 // 46
    return samples


def generate_pal_rf(path, mode):
    # PAL VHS: ire0=4.1 MHz, sync=3.8 MHz; PAL LD: ire0=7.1 MHz, hz/IRE=8000.
    # Values follow the repository's format snapshot. Integer DDS avoids OS-specific math.
    zero_hz = 4_100_000 if mode == "vhs" else 7_100_000
    deviation = 300_000 if mode == "vhs" else 342_857
    phase = 0
    with path.open("wb") as stream:
        for line in range(TOTAL_LINES):
            output = []
            for baseband in pal_line(line):
                frequency = zero_hz + (baseband - 10000) * deviation // 8000
                phase = (phase + frequency * (1 << 32) // 40_000_000) & 0xFFFFFFFF
                output.append(CARRIER[phase >> 24])
            stream.write(struct.pack("<" + "h" * len(output), *output))


def generate_pal_cvbs(path):
    burst = (0, 547, 837, 735, 286, -297, -741, -835, -538)
    with path.open("wb") as stream:
        for line in range(TOTAL_LINES):
            samples = pal_line(line)
            if line < 10 or (line - 10) % 313 > 7:
                samples[224:324] = [10000 + burst[index % len(burst)] for index in range(100)]
            stream.write(struct.pack(f"<{len(samples)}h", *samples))


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_fixture(path):
    digest = sha256(path)
    if digest != PAL_SHA256:
        raise ValueError(f"Unexpected PAL VHS fixture SHA-256: {digest}")
    return digest
