# Intel macOS x64 file decoder

The release target is `osx-x64` on Intel Macs running macOS 15 or 26. Use the
matching self-contained archive for file decode and CPU file preview. The
archive contains the .NET runtime and app-local SQLite, libsndfile, libsoxr
and Intel IPP libraries. Keep the extracted folder together.

Install `ffmpeg` and `ffprobe` for file preview and input conversions that
use FFmpeg. With Homebrew, install both with `brew install ffmpeg`.

```sh
tar -xzf vhs-decode-dotnet-osx-x64.tar.gz
cd vhs-decode-dotnet-osx-x64
./vhs-decode --pal capture.s16 output
./vhs-decode --pal --dsp-backend exact capture.s16 exact-output
./decode vhs --pal --preview-server capture.s16
```

The same `--dsp-backend ipp-fast` option selects IPP on Intel macOS, Linux
x64 and Windows x64. Intel macOS uses IPP 2021.9.1, the Intel release with
downloadable x64 macOS headers and static libraries. Automatic VHS and
LaserDisc file decode and TBC file preview use IPP when its bridge loads.
When the bridge is unavailable, automatic selection uses Exact. An explicit
IPP request reports the failure. HiFi selects IPP for supported quadrature
decodes. CVBS IPP is opt-in. For seekable TBC file preview, use
`--preview-server` or the embedded file API. For streaming RF, the
`VHSDecode.Preview.Realtime` NuGet package carries an `osx-x64` native library
and uses its own native decoder.

## Build and verify

Use an Intel macOS host with the pinned x64 .NET SDK in `global.json`,
Xcode command-line tools, Python 3.13, CMake, Ninja and pkg-config.

```sh
python3 -B tools/build-macos-release.py native
VHSDECODE_REQUIRE_IPP=1 dotnet test --project tests/VHSDecode.Tests/VHSDecode.Tests.csproj \
  -c Release -r osx-x64 --filter-namespace VHSDecode.Tests.Ipp
python3 -B tools/build-macos-release.py package
```

The native build checks the download hashes in
`tools/macos-native-packages.json` and runs the shared native IPP smoke
test. The resulting archive and SHA-256 are under `artifacts/release/`.
The Intel macOS Actions workflow exercises the package on macOS 15 and 26.
It compares the PAL VHS output to local Exact and the Linux IPP reference,
tests missing-bridge fallback, checks the SQLite field sequence, and plays
and seeks the HLS file preview. The separate native PAL parity workflow
checks that the macOS Exact luma and chroma match the other native runners
sample for sample.
