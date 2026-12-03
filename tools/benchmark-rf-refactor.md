# Same-host RF regression benchmark

`benchmark-rf-refactor.py` compares two builds of the file decoder on the same
host using the same backends, RF captures, and decode arguments. Use Python 3.10
or newer. Each trial runs in a fresh directory while every build uses the same
staged executable path. Neither source build is modified.

```sh
python -B tools/benchmark-rf-refactor.py scenario.json --artifact-root artifacts/rf-regression --plan
python -B tools/benchmark-rf-refactor.py scenario.json --artifact-root artifacts/rf-regression
```

Use `--plan` to validate and print the build and input identities without
creating artifacts or launching a decoder. The artifact root's parent must
already exist. Every run creates a new session under the artifact root.

## Scenario

Resolve paths relative to the manifest directory or use absolute paths. Each
build directory must contain the entry file and all of its private managed and
native dependencies. Use the same entry filename in both directories. If the
entry is a `.dll`, the default launcher is `dotnet`. For apphosts or self-contained
executables, omit the launcher. The build commit is a declaration and the report
independently records the SHA-256 of every staged source file and the launcher.

```json
{
  "schema": 1,
  "launcher": ["dotnet"],
  "reference": {
    "directory": "reference-app",
    "entry": "decode.dll",
    "commit": "<40 hexadecimal digits>"
  },
  "candidate": {
    "directory": "candidate-app",
    "entry": "decode.dll",
    "commit": "<40 hexadecimal digits>"
  },
  "timing": {
    "pairs": 8,
    "control_pairs": 4,
    "warmup_pairs": 1,
    "timeout_seconds": 180,
    "maximum_regression_percent": 2
  },
  "cases": [
    {
      "name": "ntsc-ld-exact",
      "input": "captures/ntsc-ld.flac",
      "input_sha256": "<64 hexadecimal digits>",
      "subcommand": "ld",
      "backend": "exact",
      "arguments": ["--ntsc", "--threads", "4", "--length", "120"],
      "output": {
        "fields": 240,
        "required": [".tbc.db", ".pcm", ".efm"]
      }
    }
  ]
}
```

Use the `vhs`, `ld`, or `cvbs` subcommand. The runner supplies input, output
prefix, and `--dsp-backend`. For VHS custom parameters add
`"parameter_file": {"path": "custom.json", "sha256": "<64 hexadecimal digits>"}`
to the case. The runner validates that file alongside the RF input. A CUDA
case requires `vhsdecode_cuda_fast.dll` at the root of each build and uses the
copy staged for that trial. Use an already installed or packaged cuFFT runtime.
The report records the staged bridge path and any explicit cuFFT/ArmPL paths or
native loader overrides supplied by the host. CUDA's console output identifies
the cuFFT runtime it selected.

The output contract always requires `.tbc` and `.tbc.json`. Add other expected
suffixes to `required` or `optional`. Optional outputs must have the same
presence on both builds and all control runs. Output suffixes are relative to
the capture prefix, such as `_chroma.tbc`. Any ancillary output that can validly
be empty must be listed in `allow_empty` as well. Console output, capture logs
and process diagnostics are retained for inspection.

By default, the JSON field sequence must be contiguous from one, with
increasing RF positions. Set `"sequence": "recorded"` for a fixture with
deliberate gap recovery or repeated source fields. The recorded sequence must
still match the reference. When a SQLite database is present, the tool checks
the schema and canonical SQL values, as well as its zero-based ordered field
IDs and their correspondence to the TBC metadata.

## Results

- `summary.json` records the manifest, executable and fixture fingerprints,
  per-case trial order, correctness status, process metrics and timing results.
- Each trial preserves `stdout.txt`, `stderr.txt`, `process.json` and
  `output-signature.json` in its output directory. JSON is compared by normalized
  content. TBC luma and chroma each carry a byte signature for every field.
- `--discard-verified-planes` retains the field signatures and removes the
  matched luma and chroma files after validation. A mismatching trial keeps its
  output files.
- Wall time covers the launched process. Windows CPU time is for the
  decoder process. POSIX CPU time covers the waited decoder and any children it
  reaped. Post-setup time is an estimate from the decoder's rounded FPS if the
  console reports it. Unavailable metrics are reported without a numerical
  value.

The runner warms up both builds, alternates A/B and B/A, and interleaves
baseline A/A controls with measured comparisons. It reports all paired
differences, the median A/B percentage, and the median absolute A/A percentage.
A positive percentage means the candidate took longer. With at least three
pairs per cohort, the timing result exceeds the limit when the A/B median
minus the control variation exceeds the limit. It is within the limit when the
same median plus control variation stays within the limit. The remaining
results are inconclusive. This is a descriptive noise check.

The default exit status is nonzero for process, provenance, or output failures.
Use `--enforce-performance` when the command must also obtain a conclusive
within-limit result. The existing `benchmark-ipp.ps1` remains the
single-build Exact-versus-IPP benchmark.
