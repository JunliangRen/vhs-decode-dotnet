# Test suites

- `VHSDecode.Managed.Tests` runs standalone using only `VHSDecode.Core`. Use it
  for in-memory DSP, parser, routing, and ownership cases that can run without
  native libraries, external encoders, Preview, or a subprocess fixture.
- `VHSDecode.Tests` hosts integration cases for decoded output, preview
  pipelines, external processes, and native interop. It stages the process
  fixture and selects native test assets for the effective test RID.
- The Windows and Linux release jobs use the checked-in selections in
  [verification-suites.json](../tools/verification-suites.json). They run both
  test projects and keep separate report and minimum-count gates for each.
  The same selections specify Windows ISA and scalar modes and the required
  test run against the native Realtime library for every packaged RID.
- [The PAL RF workflow](../.github/workflows/pal-rf-parity.yml) compares
  native hosts using a generated PAL VHS RF input. The Realtime package
  workflow also tests consumers of the staged NuGet and retains its sustained
  throughput checks. Those product checks run independently of the managed
  test projects.

An optional native test with a missing library reports a skip. The dedicated
jobs set `VHSDECODE_REQUIRE_IPP`, `VHSDECODE_REQUIRE_VDSP`,
`VHSDECODE_REQUIRE_ARMPL`, or `VHSDECODE_REQUIRE_REALTIME` to `1` for the library
the job supplies. A missing required capability fails the selected test.
