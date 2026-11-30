# Compatibility evidence inventory

[English README](../README.md) | [简体中文](../README.zh-CN.md) |
[日本語](../README.ja.md)

This shared document preserves the detailed implementation, numerical-boundary,
fixture, and output-hash inventory that previously made the main README too
long. The three localized README files summarize this same project state and
link here for language-neutral technical evidence.

## Project baseline

.NET 11 rewrite of the decode-facing parts of
[`oyvindln/vhs-decode`](https://github.com/oyvindln/vhs-decode).

Current upstream snapshot used for analysis:

- Repository: `oyvindln/vhs-decode`
- Release: `v0.4.0`
- Commit: `43155200da87c0d49eb37d8ec09b1372075ee8e4`

> [!IMPORTANT]
> This is a work-in-progress compatibility port, not yet a drop-in replacement
> for every upstream format, option, and real-world capture. The verified scope
> and known gaps are documented below.

## Table of contents

- [Scope](#scope)
- [Compatibility status](#compatibility-status)
  - [At a glance](#at-a-glance)
  - [Implemented and verified](#implemented-and-verified)
    - [Solution and command entry points](#solution-and-command-entry-points)
    - [HiFi decode](#hifi-decode)
    - [CLI parsing and format catalog](#cli-parsing-and-format-catalog)
    - [Input and container loading](#input-and-container-loading)
    - [DSP and filter foundations](#dsp-and-filter-foundations)
    - [LaserDisc video and audio](#laserdisc-video-and-audio)
    - [Metadata, databases, and sidecars](#metadata-databases-and-sidecars)
    - [VHS luma and RF processing](#vhs-luma-and-rf-processing)
    - [VHS chroma processing](#vhs-chroma-processing)
    - [Decode engine and field rendering](#decode-engine-and-field-rendering)
    - [Signal processing, sync, and recovery parity](#signal-processing-sync-and-recovery-parity)
    - [Runtime behavior and streaming output](#runtime-behavior-and-streaming-output)
  - [Differential verification](#differential-verification)
    - [VHS verification](#vhs-verification)
    - [CVBS verification](#cvbs-verification)
    - [LaserDisc verification](#laserdisc-verification)
  - [Remaining compatibility work](#remaining-compatibility-work)
- [Build and test](#build-and-test)
- [License](#license)

## Scope

This port targets the decode CLIs only:

- `decode.py vhs`
- `decode.py cvbs`
- `decode.py ld`
- `decode.py hifi`
- standalone aliases equivalent to `vhs-decode`, `cvbs-decode`, `ld-decode`,
  and `hifi-decode`

The double-click GUI launcher and other user-operation UI, filter tuning, and
TBC utility tools are intentionally outside the port scope unless they are
required by the decode pipeline itself.

## Compatibility status

### At a glance

| Area | Status | Current boundary |
| --- | --- | --- |
| Solution and tests | Implemented | .NET 11, `.slnx`, and xUnit v3 work with Visual Studio Test Explorer and `dotnet test`. |
| CLI and arguments | Implemented and snapshot-tested | `decode`, `vhs-decode`, `cvbs-decode`, `ld-decode`, and `hifi-decode` expose the v0.4.0 decode-facing command surface. |
| HiFi decode | Implemented; more real-capture verification remains | PAL VHS and NTSC 8mm synthetic RF baselines plus a bounded four-second NTSC Betamax explicit-carrier gate match Python WAV bytes and decoded FLAC PCM. |
| VHS decode | Implemented; rare parity gaps remain | All valid format/filter combinations and extensive NTSC field/output fixtures are covered. |
| CVBS decode | Implemented for release-supported runtime systems | PAL and NTSC execute as v0.4.0 does; uncommon vblank and option interactions still need broader fixtures. |
| LaserDisc decode | Implemented; rare parity gaps remain | Video, EFM, analog audio, AC3, RF-TBC, metadata, and sidecars are wired with PAL/NTSC differential coverage. |
| Input containers | Broadly implemented | Raw input, narrowly gated direct raw FLAC through bundled libsndfile, and common FFmpeg/PyAV container paths are covered; rare codec/timestamp cases remain. |
| Output and recovery | Implemented; edge cases remain | Streaming TBC/audio writes, JSON recovery, SQLite, logs, and failure ordering are covered. |
| Interactive UI and developer tooling | Out of scope | The double-click GUI launcher, Matplotlib `--debug_plot` windows, and line-profiler report are intentionally not rendered. |

The status table is intentionally conservative. "Implemented" means the decode
path exists and has focused compatibility tests; it does not claim that every
possible capture has already been proven byte-for-byte identical.

### Implemented and verified

#### Solution and command entry points

- Visual Studio compatible `VHSDecodeDotNet.slnx`
- `net11.0` CLI and core library plus a standard
  `Microsoft.NET.Test.Sdk`/xUnit v3 test project discoverable in Visual Studio
  Test Explorer
- `decode.py`-style top-level dispatch for `vhs`, `cvbs`, `ld`, and `hifi`
- the CLI builds as `decode.exe` and also emits `vhs-decode.exe`,
  `cvbs-decode.exe`, `ld-decode.exe`, and `hifi-decode.exe` apphost aliases
  that infer their subcommand from the executable name
- compatibility option registry for VHS, CVBS, and LaserDisc decode commands

#### HiFi decode

- the complete v0.4.0 HiFi argparse surface is represented by a typed command
  spec: all 42 options, aliases, defaults, frequency parsing, VHS/8mm default
  selection, preview overrides, and both standalone/facade help snapshots are
  locked to upstream
- HiFi command execution now connects native raw/container input routing,
  Release 4.0 bias measurement behavior and per-block carrier progress, exact
  first/middle/final overlap framing, bounded parallel block decoding, ordered
  audio post-processing,
  dual-mono naming and padding, WAV or FLAC PCM24 output, normalization,
  cancellation/error finalization, Release 4.0's per-block progress bar and
  five-line timing/buffer reports, and facade/standalone command dispatch
- the WAV PCM16 hashes below record historical v0.4.0 comparisons. Current WAV
  output shares FLAC's PCM24 quantizer. The PAL VHS and NTSC 8mm regression
  tests compare the resulting WAV sample bytes to the prior release's decoded
  PCM24 FLAC samples.
- a full-command 2,800,000-sample, 6 MHz PAL VHS HiFi synthetic RF baseline
  reproduces Release 4.0's single first/final block and Numba negative-index
  worker copy behavior; the resulting 22,796-frame PCM16 WAV is byte-for-byte
  identical with SHA-256
  `325A4ABFB4922FE814338BAB377A94E6C2FD96277244813433A72F6ED5723553`
- a matching 6 MHz NTSC 8mm HiFi baseline covers its asymmetric carrier
  deviations and the Nyquist-symmetric left AFE edge; its 22,796-frame PCM16
  WAV is byte-for-byte identical with SHA-256
  `E1AAF3F68DF1392617BC28D162D2E3DD2AFE6251E91E06D4D3191540C3EFA83F`
- a bounded four-second, 320,000,000-byte slice from the same private local
  40 MHz NTSC Betamax HiFi capture used by the video gate below was decoded
  with explicit 1.38/1.68 MHz carrier overrides because upstream
  `hifi-decode` exposes only VHS and 8mm presets. Python v0.4.0 one-worker and
  this port's one-worker, default-worker, and five-worker runs produced
  byte-for-byte identical 192,132-frame stereo PCM16 WAVs with SHA-256
  `885B39EA234769370CB971FB258BDBFBF32EE94D7F8A7AB7D93D803741F569B2`.
  The default PCM24 FLAC outputs also have identical 48 kHz stereo geometry
  and decode to the same PCM32 bytes with SHA-256
  `7F74444F0D4FA80B63260BC731906E13293C48A75B2B38CD7303904BE202E2E1`.
  Their compressed container bytes are intentionally not a compatibility gate
  when libFLAC build details differ. The port bundles the official libsndfile
  1.2.2 Windows DLL and preserves the clipped PCM24 conversion and compression
  used in this comparison. A separate 10,000-sample deterministic
  gate has zero decoded PCM24 differences from the pinned Python environment.
  This preserves Python's sample conversion without starting FFmpeg and
  certifies the explicit-carrier artifacts for this bounded slice, not a
  Betamax preset that upstream does not provide.
  Redirected console output is also excluded from a byte-exact claim because
  upstream multiprocessing changes child-message ordering and can discard
  buffered bias lines
- HiFi bias pre-reading preserves Release 4.0's omission of `--raw_format`:
  raw files are measured according to their extension, while stdin prints the
  measurement heading and then raises the same required-format error even when
  an override was supplied
- HiFi FLAC input uses buffered FFmpeg decoding as the bit-exact stand-in for
  Release 4.0's libsndfile path, avoiding `nobuffer` short-file truncation;
  10,000 deterministic 24-bit samples match after int16 normalization and FLAC
  `STREAMINFO` supplies the exact progress total
- HiFi LDF and unknown-container routing now preserves Release 4.0's observable
  tool sequence and arguments: both LD readers are probed first, LDF prefers the
  `flac` raw decoder before FFmpeg, and fallback FFmpeg paths retain
  `-fflags nobuffer` plus their version/warning diagnostics
- HiFi `--gnuradio` now exposes the Release 4.0 REP endpoint on port 5555 and
  returns the summed filtered channels as native float32 after each client
  request; the streaming decoder forces the same single-worker ordering for
  this mode
- HiFi `--preview` now routes every post-processed stereo block to a native
  Windows WinMM 44.1 kHz PCM16 stream while continuing to write the requested
  output file; float32 conversion preserves Release 4.0's truncate-and-wrap
  behavior, and systems without an available device retain its existing
  `preview is not available` fallback
- HiFi raw-input normalization covers `u8`, `u10le`, `u12le`, `u16le`, `s8`,
  `s10le`, `s12le`, `s16le`/`raw`, and `f32le`; representative extrema and
  center values match all 54 upstream v0.4.0 float32 bit patterns exactly
- HiFi AFE and stream planning covers all VHS/8mm PAL/NTSC carrier,
  deviation, notch-width, field-rate, and override combinations plus the
  quadrature/Hilbert IF rates, exact `Fraction(float)` resampling ratios,
  soxr quality profiles, half-second/custom block sizing, overlap rounding,
  rate-sync warning state, and final-block output lengths from v0.4.0
- HiFi quadrature and Hilbert FM discriminator kernels preserve v0.4.0's
  carrier/deviation casts, finite oscillator geometry, conjugate phase
  differencing, analytic-signal multiplier quirk, unwrap behavior, float32
  clipping, and untouched final output sample; deterministic power-of-two and
  arbitrary-length vectors match all 29 upstream output/oscillator hashes
- HiFi block resampling dynamically uses the exact libsoxr revision embedded by
  python-soxr 1.1.0, with LQ/MQ/HQ/VHQ routing, exact large
  `Fraction(float)` rates, `last=True` flushing, per-block `clear()`, separate
  stereo state, and unchanged-rate bypasses; 11 vectors spanning every real
  HiFi rate stage match v0.4.0 float32 output byte for byte
- HiFi AFE execution reproduces the 22nd-order, 220 dB Chebyshev-II
  forward/backward band-pass path at the actual Rust float32 coefficient
  boundary for every VHS/8mm carrier-width pair, both 40 MHz quadrature and
  8,388,608 Hz Hilbert IF rates, the 6 MHz NTSC 8mm Nyquist-symmetric carrier
  pairing, and arbitrary carrier overrides
- the HiFi block demodulation stage connects exact IF resampling, independent
  left/right AFE filters, quadrature or Hilbert FM, 192 kHz resampling, and
  Numba-fastmath-compatible DC cancellation/trimming; two deterministic
  524,288-sample stereo chains and mono channel routing match v0.4.0 output
  bits, including reduction boundaries from 1 through 94,000 samples
- the standalone HiFi dropout-compensation kernel reproduces Release 4.0's
  128-point NumPy complex64 FFT and SIMD magnitude detector,
  Numba-fastmath mean/standard-deviation reductions, overlapping range
  routing, raised-cosine DC correction, and copy/mute fades for stereo,
  dual-mono, and single-channel modes bit for bit
- the standalone HiFi head-switch interpolation path reproduces Release 4.0's
  22nd-order, 200 dB Chebyshev-II high-pass filter, SciPy peak distance,
  prominence and width semantics, Windows NumPy AVX2 equal-priority order,
  boundary merging, linear gap repair, and Numba-compatible smoothing bit for
  bit
- the public HiFi block decoder now follows Release 4.0's complete in-block
  order through DOC, head-switch repair, final libsoxr conversion, stereo,
  mid/side and mono mixing, float32 gain, and next-block automatic carrier
  tuning; full RF-to-audio blocks covering all seven audio modes and a retuned
  second block match upstream output bits, including the mono alias/double-gain
  quirk
- the stateful HiFi audio post-processor reproduces Release 4.0's cascaded
  1 Hz DC blocker, VHS and 8mm deemphasis order, peak/RMS expander envelopes,
  first-block state priming, 1.5 ms startup mute, stereo interleave, and
  per-channel peak tracking; five two-block scenarios match upstream float32
  output and state bits exactly
- nonzero HiFi spectral noise reduction reproduces Release 4.0's stateful
  nonstationary gate, including SciPy float32 STFT/ISTFT, noisereduce mask
  geometry, forward/backward temporal smoothing, two-block history, end
  padding, and independent stereo state; three-block 44.1/48 kHz baselines at
  reduction amounts 0.25, 0.5, and 1.0 plus a two-block full post-processing
  chain match upstream float32 output byte for byte

#### CLI parsing and format catalog

- upstream `-h` / `--help` handling for all three decode commands, including
  zero-exit help before positional argument validation
- complete v0.4.0 argparse help snapshots for the three standalone and three
  `decode.py` facade invocations, preserving usage wrapping, metavar spelling,
  section grouping, descriptions, and normalized upstream program names
- parser coverage test that verifies current VHS/CVBS/LD specs accept the
  upstream decode-facing argparse option names and aliases
- VHS `--ire0_adjust` preserves Release 4.0's exact-name pre-normalization,
  abbreviated-option consumption, comma-part validation, and lowercased value
  shape rather than applying generic optional-argument behavior
- VHS `--params_file` validates by performing argparse-style read opens,
  preserving Python errno/path representations for missing, denied, invalid,
  and directory inputs while accepting standard input and Windows devices
- Python 3 numeric argument conversion for integer, float, and frequency
  options, including underscore separators, Unicode decimal digits,
  arbitrary-precision parsed integers, signed `NaN`/infinity, suffix-adjacent
  whitespace behavior, and argparse's `-\.?\d` negative-option boundary
- byte-for-byte regenerated v0.4.0 format parameter catalog covering all 560
  tape system/format/speed combinations, 7 CVBS systems, and 4 LD variants
- a full decode compatibility matrix constructs filters and demodulates one
  32768-sample RF block for all 357 valid tape combinations; all 1,428
  float32 channels match v0.4.0 byte for byte, including the 75 internal
  non-color-under burst references, with smoke coverage for all 7 CVBS systems
  and all 4 normal/lowband LD variants

#### Input and container loading

- native RF sample loader foundation for `.u8`, `.r8`, `.s16`, `.u16`, `.r16`,
  `.rf`, `.lds`, `.r30`, and mono PCM16 `.wav`
- direct raw `fLaC` `.ldf`/`.flac` input on native-input routes uses bundled
  libsndfile only for a complete 34-byte STREAMINFO describing 40 kHz mono
  PCM16 with a known nonzero sample count; lazy open, seek-free sequential
  reads, exact random seeks, a pooled PCM16 workspace, per-read native error
  checks, and same-sample FFmpeg recovery after native open/seek/decode failure
  or a reported-length boundary are covered by focused and real-backend tests;
  clean native EOF remains EOF when FFmpeg is unavailable
- the FFmpeg-backed RF container loader remains authoritative for Ogg/FLAC,
  stereo, PCM24, other rates, unknown totals, headers rejected by the narrow
  gate, `.vhs`, `.wav`, `raw.oga`, default VHS `.flac`, every CVBS input, and
  other supported containers, retaining the upstream-style 2 MB rewind cache
  and 40 MB seek/restart threshold
- container seeks probe the decoded stream's actual sample rate and convert RF
  sample offsets to FFmpeg timestamps from that rate, so `--no_resample`
  captures such as 17.9 MHz FLAC do not silently seek as if they were 40 MHz
- converted container streams reproduce v0.4.0 PyAV `AudioResampler` plane
  geometry: `ffprobe` supplies stream rate/channel/format data, while FFmpeg
  frame metadata supplies every converted frame's sample count and first-frame
  PTS. The loader retains the observable 32-sample aligned plane padding,
  including FFmpeg's 64-byte zeroed safety area, `AudioResampler`'s
  non-shrinking high-water plane capacity, and its alternating recycled tail
  samples, and maps seeks in that padded sample space. Release 4.0 SHA and
  reconstructed plane baselines cover 40 kHz and 17.9 kHz mono/stereo WAV,
  PCM16/PCM24 FLAC,
  Ogg/FLAC LDF, AAC, MP3, ALAC, Vorbis, and stereo float WAV, including MP3's
  short initial frame, Vorbis large-frame-to-small-frame transitions, variable
  terminal frames, nonzero restarts beyond the 2 MB rewind window, and EOF
  frame flushing
- native mono signed-16 `.ldf` restarts also apply the first decoded frame PTS,
  matching `LoadLDF` even when the logical frame needs no plane padding; a
  direct 32,768-sample large-seek block matches the v0.4.0 float64 SHA-256
  `A15E39BFDBE078336B11DA499A489B2AAD1467136A7F848482591D89AD1940DA`
- a private direct-raw-FLAC RF window matched the Release 1.4.4 FFmpeg baseline
  through the product decoder under default, `--threads 0`, and `--threads 20`:
  luma, chroma, raw JSON, stdout, normalized stderr/logs, and every ordered
  `fileLoc` were exact. A longer 100-frame/200-field pair also matched all
  surfaces while wall time moved from 8.319 s to 7.345 s and sampled aggregate
  `decode` plus FFmpeg peak working set moved from 797.0 to 724.9 MiB. The
  timing is scoped single-pair evidence, not a universal percentage
- non-geometry FFmpeg stderr retains a thread-safe tail capped at 64 lines and
  32 KiB, so untagged failure details remain available without unbounded memory
  growth during long container decodes
- complete static 48 kHz IMA ADPCM WAV inputs use an internal FFmpeg
  n8.1.2-compatible 2-, 3-, 4-, and 5-bit mono/stereo block decoder, avoiding
  host-FFmpeg decoder drift; exact logical-frame, stereo-downmix, plane-padding,
  and random-read baselines cover all eight bit-depth/channel combinations,
  while other sample rates retain the FFmpeg resampling path
- upstream-style FFmpeg stdin fallback for unrecognized RF input containers
- upstream-style FFmpeg stdin resampling loader for raw RF inputs when
  `--inputfreq`, `-f`, or `--cxadc` requires conversion to 40 MHz, including
  a 16 MB rewind buffer for overlap-save reads
- VHS loader routing preserves the v0.4.0 quirk that the FFmpeg stdin path is
  used whenever `--no_resample` is absent, even for an already-40-MHz source;
  only lowercase `.lds` and `.ldf` bypass it at 40 MHz, while `.r30` requires
  `--no_resample`
- the positional input name `-` reads RF from standard input like v0.4.0;
  preflight does not require a file literally named `-`, and the decode engine
  leaves the caller-owned stdin stream open
- CVBS input loader selection now follows upstream sample-frequency handling,
  so `-f/--frequency` and `--cxadc` route through FFmpeg to produce 40 MHz RF
- LD explicit `-f/--frequency` loader selection now follows upstream
  `make_loader` behavior even when the value is already 40 MHz, including the
  FFmpeg stdin path and packed `.lds`/`.r30` resampling rejection
- frequency parsing compatible with upstream suffix handling, including `fsc`,
  `fscpal`, and `cxadc`
- VHS/CVBS system selection and conflict checks

#### DSP and filter foundations

- ports of upstream Rust helper math for complex angle, angle unwrap, and
  forward difference
- port of upstream `unwrap_hilbert` instantaneous-frequency demod helper
- PocketFFT-compatible radix-2/Bluestein real and complex transforms, analytic
  signal generation, and FM demodulation helpers
- reusable RF demod block skeleton with frequency-domain RF/video filters
- LD blocks reuse one full input spectrum across RF video/high-pass, EFM, and
  analog-audio branches when those side channels are active
- frequency-domain low-pass/band-pass super-Gaussian, ramp, mirror, apply, and
  roll helpers
- Butterworth low-pass/high-pass and notch IIR design plus BA/SOS frequency
  response helpers
- upstream-compatible constant-Q RF peaking and video de-emphasis shelf filters
- LD-style time-constant emphasis/de-emphasis IIR for post-demod video

#### LaserDisc video and audio

- LD NTSC `--NTSC_color_notch_filter`, applying the upstream-style
  post-demod video low-pass band-stop between the active `video_lpf_freq` and
  5 MHz
- LD PAL `--V4300D_notch_filter`, applying the upstream-style 8.42-8.6 MHz
  RF FFT anomaly snip before RF video filtering without mutating cached input
  spectra; anomaly detection now uses NumPy-compatible complex magnitudes and
  pairwise float64 `mean + 3*std` reduction rather than squared magnitudes
- LD post-demod video filtering now applies the upstream IEC 60856/60857
  group-delay all-pass equalizer on the output video path while leaving the
  sync/burst reference paths magnitude-compatible
- LD `--deemp_low`, `--deemp_high`, and `--deemp_strength` now preserve the
  v0.4.0 time-constant conversion and NumPy array-power dispatch, including
  native complex power, small-integer powers, and the scalar `0.5` square-root
  fast path; a custom PAL block locks all five float32 demod channels bit-exact
- LD video/reference output now follows upstream's clipped demod FFT source,
  limiting the post-demod video path to 1.5 MHz through 0.75 * sample-rate
  while preserving the unmodified `demod_raw` channel
- LD block output now applies v0.4.0's float32 storage boundary to filtered
  video, raw demod, 0.5 MHz video, burst/pilot references, RF high-pass data,
  and first-stage analog-audio channels before cross-block/field processing
- NTSC and PAL LD 32768-sample v0.4.0 reference blocks are bit-exact after
  float32 storage: NTSC covers `demod_raw`, `video`, `video05`, and
  `demod_burst`, while PAL also covers `demod_pilot`; the PAL regression locks
  SciPy-compatible real-input FFT, IIR response, analytic-signal, raw-demod,
  and pilot double bits before the float32 storage boundary
- LD 0.5 MHz sync/reference video path now follows upstream `FVideo05` by using
  `Fvideo_lpf * Fdeemp * F0_5`, excluding the output-only group-delay equalizer
  and `video_deemp_strength`
- LD color-burst and PAL pilot reference paths now generate upstream-shaped
  `demod_burst` / `demod_pilot` side channels from `Fvideo_lpf * Fdeemp`,
  including the 40-sample burst FIR delay compensation through block and stream
  decode
- LD PAL field decode now uses the `demod_pilot` side channel for upstream-style
  two-pass pilot phase line-location refinement after HSYNC refinement
- PAL pilot circular averaging reproduces NumPy complex128 pairwise blocks,
  recursive splitting, and reciprocal mean scaling before phase correction
- LD NTSC field decode now uses the `demod_burst` side channel for upstream-style
  two-pass burst zero-crossing line-location refinement and LD `fieldPhaseID`
  detection
- LD decode session construction now wires the PAL pilot and NTSC burst field
  refiners into real `ld-decode` sessions
- LD sync-loss recovery now follows the v0.4.0 written-field state in serial
  and worker configurations: an initial no-sync span skips one second, while a
  no-sync span after output logs `skipping one field`, advances by 200 nominal
  lines, and continues decoding; missing field starts log the upstream
  `dropping field` diagnostic and use the same 200-line advance. Every invalid
  LD field also clears the previous line-zero, parity, PAL/NTSC phase, and
  player-skip context before retrying, matching upstream's `prevfield=None`
- LD `--seek` now uses v0.4.0's ten-attempt field probe, advances through
  recoverable fields without consuming valid-field sequence state, scans later
  VBI pairs when the first pair has no frame code, and falls back to file start
  only after EOF at a nonzero probe location; seek progress, completion, and
  early-CLV diagnostics match the upstream messages. A successful match lands
  on the nominal field boundary containing the paired second field, including
  upstream's block-aligned `readloc` truncation. Probe demodulation uses upstream
  target MTF 0 (including `--MTF_offset`) and restores normal target MTF 1 on
  both success and failure
- LD `--MTF` and `--MTF_offset` RF compensation path, using upstream
  `MTF_freq`, `MTF_poledist`, and `MTF_basemult` format parameters before
  Hilbert FM demodulation, with bit-exact NumPy power coverage for fractional,
  positive-integer, and negative-integer levels; automatic MTF now tracks the
  rounded `blackToWhiteRFRatio` over 30 CAV or 900 CLV fields, applies NumPy's
  pairwise float64 mean and the v0.4.0 scaling formula, and transactionally
  re-decodes a field when the level moves by at least 0.05; smaller updates
  retain the source pipeline's one-field speculative-decode delay; CAV/CLV
  state is re-evaluated for every completed VBI field pair, including
  empty-code pairs, while metadata-rejected skip/filler fields leave it
  unchanged;
  the source black/white RF standard deviations use NumPy float64 pairwise
  reduction before the upstream four-decimal ratio rounding
- LD field construction now receives v0.4.0's pre-write `fields_written`
  count for speculative initial reads, the current count for same-field
  MTF/AGC retries, and a realigned current count after recovery
- LD EFM digital-audio front-end path, using the upstream 0-1.9 MHz
  amplitude/phase equalizer curve plus 20 kHz-1.6 MHz super-Gaussian band-pass,
  honoring `--noEFM`, and emitting clipped int16 EFM payloads from RF block and
  overlap-save stream decoding through field slicing, the upstream-style EFM
  PLL, `.efm` output, optional `--preEFM` `.prefm` output, and JSON
  `efmTValues` metadata
- LD audio option model for `--noEFM`, `--preEFM`,
  `--disable_analog_audio`, `--AC3`, `--RF_TBC`,
  `--analog_audio_frequency`, `--ntsc_audio_rate`, and
  `--audio_filterwidth`, including AC3 right-channel carrier and audio
  filter-width parameter overrides plus v0.4.0's unit quirk where the parsed
  MHz value is passed through as Hz (`150kHz` becomes `0.15`, while bare
  `150000` becomes 150 kHz), and the upstream PAL warning when
  `--ntsc_audio_rate` is ignored
- LD NTSC RF video now applies upstream-style left/right analog-audio carrier
  band-stop notches from the runtime `analog_audio` state, including the
  upstream behavior where `--disable_analog_audio` disables PCM output but keeps
  the NTSC RF video notch path active
- LD first-field AGC level tracking, enabled by default and disabled by
  `--noAGC`, estimating sync/blank/white from hsync/back-porch windows plus
  `LD_VITS_*` slices before field rendering
- LD analog-audio decode path, including upstream-style RF audio FFT slicing,
  first-stage Hilbert FM demodulation, whole-read second-stage 20 kHz
  low-pass/75 us de-emphasis overlap filtering with shared stereo peak
  suppression, line-location/wow-aware downscaling to interleaved int16
  PCM, `.pcm` sidecar output, JSON `audioSamples` metadata, and top-level
  `pcmAudioParameters` with resolved `--ntsc_audio_rate` sample rates
- LD analog-audio phase 2 preserves the upstream float32 in-place carrier
  subtraction before its complex FFT; on the NTSC issue-176 fixture this makes
  the default `.pcm` output bit-exact instead of differing by 1 LSB at 17
  samples
- LD `--RF_TBC` field RF sidecar path, using the upstream cubic per-line RF
  resampler with estimated video-white delay compensation, parity-specific
  263/262 or 312/313 line counts, NumPy-style rounded int16 wrapping, and
  default ffmpeg `.tbc.ldf` output
- LD `--AC3` RF audio path, including upstream-style AC3 band-pass FFT filter,
  internal RF_TBC generation when AC3 is enabled, signed 8-bit AC3 demod input
  scaling, and the default `sox | ld-ac3-demodulate | ld-ac3-decode` pipeline
  for `.ac3` sidecar output; on Windows, inherited native anonymous-pipe
  handles connect the three processes directly and the decoder's stdout/stderr
  share one `.ac3.log` handle, matching v0.4.0's process topology and stream
  boundaries. A real-tool integration baseline compares output bytes and
  stable diagnostics with the equivalent direct OS pipeline and covers output
  paths containing spaces
- LD AC3 front-end tests now use a deterministic 32768-sample RF_TBC fixture
  generated against SciPy's `butter`/`freqz`/FFT path, checking selected complex
  response bins and the SHA-256 of all 31744 emitted signed-8-bit samples

#### Metadata, databases, and sidecars

- LD `.tbc.json` now carries upstream-shaped field metadata keys for
  `diskLoc`, `medianBurstIRE`, `fieldPhaseID`, `vbi.vbiData`, and optional
  `vitsMetrics`, with field decode now filling upstream-style
  `medianBurstIRE` from the decoded color-burst window and default
  disk-location / field-phase derivation when detailed LD phase analysis has
  not populated them yet
- LD field metadata now computes default `vitsMetrics` from TBC samples when
  explicit metrics are not already present, including upstream default `wSNR`
  and `bPSNR` output keys from `LD_VITS_whitelocs` / `blacksnr_slice`
- LD `--verboseVITS` field metadata now adds the upstream TBC-derived verbose
  VITS metrics that can be computed from rendered fields, including NTSC
  `ntscWhiteFlagSNR`, `greyPSNR`, `greyIRE`, `ntscLine19Burst0IRE`,
  `whiteIRE`, `blackLinePostTBCIRE`, RF/pre-TBC metrics `greyRFLevel`,
  `whiteRFLevel`, `blackLineRFLevel`, `blackLinePreTBCIRE`,
  `blackToWhiteRFRatio`, NTSC line-19 comb/color metrics
  `ntscLine19ColorPhase`, `ntscLine19ColorRawSNR`,
  `ntscLine19Burst70IRE`, `ntscLine19Color3DRawSNR`, and PAL
  `palVITSBurst50Level`
- VHS/CVBS/LD `.tbc.json` `videoParameters` now preserves the upstream
  inherited `numberOfSequentialFields`, `osInfo`, `version`, and parsed git
  branch/commit keys when present
- LD `--verboseVITS` now follows upstream JSON formatting behavior: default
  `.tbc.json` output is compact, while verbose VITS writes indented metadata
- LD lead-out handling now follows upstream's two-code rule when decoded VBI
  line codes contain `0x80EEEE`, and `--ignoreleadout` keeps decoding past it
- LD field decode now extracts Philips VBI line codes from lines 16-18 using
  the upstream 24-crossing / 2 us spacing check, populating `.tbc.json`
  `vbi.vbiData` and feeding the lead-out detector
- LD verbose VITS metadata now interprets CAV frame codes and CLV
  minute/second/frame codes from paired field VBI data, emitting
  `cavFrameNr`, `clvMinutes`, `clvSeconds`, and `clvFrameNr`; CAV/CLV frame
  status log records retain v0.4.0's trailing space while special lead and
  pulldown statuses remain unpadded in the log message
- LD/CVBS `.tbc.json` `decodeFaults` now follows the upstream field metadata
  shape, including zero-valued LD/CVBS entries and LD's field-phase sequence
  mismatch bit when `fieldPhaseID` does not advance through the configured
  phase cycle
- LD/CVBS field objects are emitted in v0.4.0 insertion order; NTSC falls back to
  phase 1, PAL uses the full burst-presence and double-pass zero-crossing
  detector for its eight-field phase, and PAL-M/NLINHA core sessions use 0;
  phase and repeated-parity fault bits therefore combine in `decodeFaults`
- LD/CVBS `medianBurstIRE` now uses upstream `roundfloat(..., 3)` ties-to-even
  rounding in the shared metadata tree, so JSON and SQLite store the same
  three-decimal value
- LD/VHS/CVBS black setup now follows upstream entry-point behavior: selected
  NTSC non-NTSC-J sources use 7.5 IRE setup, while PAL/PAL-M/NTSC-J paths keep
  `blackIRE` at 0
- `.tbc.json` `videoParameters` now mirrors upstream JSON by omitting the
  SQLite-only/default `decoder` value
- `.tbc.json` field metadata now omits local debug-only pulse/line-threshold
  keys so the emitted field objects stay closer to upstream decode output
- LD/CVBS `.tbc.json` field metadata now omits VHS-only
  `detectedFirstField`/`isDuplicateField` keys while retaining them on VHS
- VHS/CVBS `.tbc.json` `vitsMetrics` now preserves upstream's object shape even
  when no metrics are measurable, while LD SQLite output skips empty
  `vits_metrics` rows like upstream
- zero-noise VITS slices preserve the decoder-specific override: VHS/CVBS emit
  a finite `0.0` PSNR value, while LD's infinite result is filtered from JSON
- `.tbc.db` capture rows now use upstream's empty-string defaults for missing
  `git_branch`/`git_commit` metadata rather than SQLite `NULL`
- VHS/CVBS `--write_db` now creates the upstream-style `.tbc.db` SQLite sidecar,
  with `capture`, `pcm_audio_parameters`, `field_record`, `vits_metrics`, `vbi`,
  and `drop_outs` rows derived from the same metadata tree used for `.tbc.json`
- LD creates `.tbc.db` unconditionally like v0.4.0 rather than gating it on
  the VHS/CVBS `--write_db` switch, including a capture row and no field rows
  when the input ends before a field can be decoded
- v0.4.0's shared VHS/CVBS DB writer argument-order behavior is preserved:
  CVBS and VHS `--noDOD` field/subtable rows use `capture_id = 0` while the
  capture row remains `1`; SQLite foreign-key checking is left disabled upstream
- VHS DB field rows use the zero-based TBC output position for `field_id`.
  A repeated field keeps its original JSON `seqNo` and receives a distinct DB
  row at its output position. CVBS uses `seqNo - 1`. Both formats leave the
  LD-only `audio_samples`, `efm_t_values`, and `median_burst_ire` columns `NULL`
- PAL-M `--write_db` retains v0.4.0's schema mismatch: JSON system `PAL-M` is
  inserted unchanged even though the SQLite CHECK accepts only `PAL_M`, so the
  capture insert fails with a constraint error
- VHS/CVBS `.tbc.json` now preserves the upstream inherited top-level
  `pcmAudioParameters` block with a zero sample rate
- VHS `diskLoc` now uses v0.4.0's exact
  `int(inputHz / (FPS * 2)) + 1` samples-per-field denominator, avoiding drift
  from output-line-count approximations on long captures
- VHS `File Frame N` deliberately reports the source RF timeline as
  `floor(diskLoc / 2)`, not the number of frames already emitted to TBC. A
  no-sync 100 ms jump advances this source position without writing a field,
  while completion progress continues to use `fieldsWritten / 2`, matching
  v0.4.0 when bad pre-roll makes the displayed file frame exceed TBC length
- VHS output `seqNo` is assigned from the number of fields already written, so
  initial second-field skips and later duplicate/drop repairs preserve the same
  repeated or non-contiguous sequence numbers as v0.4.0
- VHS field-order state advances only when metadata is actually written:
  ignored opening second fields and dropped fields do not become the next
  comparison anchor, duplicate fillers do, and the last-valid cache remains
  keyed by the field's originally detected parity even when metadata parity is
  repaired; luma, chroma, JSON, and SQLite all consume this one write sequence
- normal CLI `--length` termination counts that same written sequence, matching
  v0.4.0: dropped fields make decoding continue, while inserted fillers count
  toward the requested two-fields-per-frame target and can end the loop
- LD/CVBS `syncConf` now carries v0.4.0's line-zero anchor confidence: three
  local/next/previous estimates retain 100, a strong local-only estimate caps
  at 90, and previous-field recovery subtracts 10 with a floor of 10; the final
  positive second-difference test over `linelocs` can cap that value at 45,
  after which field-order repair confidence can lower it further
- JSON layout matches v0.4.0's streaming dumper: VHS/CVBS and ordinary LD output
  are compact, while LD `--verboseVITS` keeps root keys flush-left and indents
  each nested object by four spaces
- JSON double tokens use Python-compatible spelling, retaining `.0` and signed
  zero for integral floats and normalizing scientific notation to forms such as
  `1e-07`; non-finite values remain rejected like `allow_nan=False`
- VHS/CVBS `-f cxadc` resolves to v0.4.0's `28.636363... MHz` special value,
  while LD continues to reject it; interpolation and field-order choices remain
  case-sensitive like their argparse definitions
- `--field_order_confidence` applies v0.4.0's `0..100` clamp before the value
  reaches field-cadence detection, including exact handling of negative and
  greater-than-100 CLI values
- LD `--version`/`-v` is scanned before all other arguments, and VHS
  `--params_file` validates files during parsing while retaining argparse's `-`
  stdin input convention
- Cython field cadence resolution now retains first/second boundary confidence
  below the user threshold, continues the previous alternating cadence first,
  and permits fallback parity to override only when it exceeds both measurements;
  half-line boundary rounding uses C ties-away-from-zero behavior

#### VHS luma and RF processing

- initial decode filter-set builder that derives basic RF/video responses from
  embedded upstream format parameters
- VHS RF video filtering preserves v0.4.0's magnitude-only zero-phase response;
  the transfer-function phase is not carried into the Hilbert FM input
- main post-demod video response path that combines video LPF and VHS-style
  de-emphasis where upstream parameters provide it
- VHS/CVBS `--notch` and `--notch_q` common option support with the distinct
  v0.4.0 stage ordering: VHS applies the FFT notch to the input RF spectrum
  before RF video filtering/FM demodulation and repeats the BA notch in the
  color-under branch, while CVBS applies zero-phase BA filtering to direct luma
  after the optional chroma trap and derives its 0.5 MHz branch from that luma
- VHS `--fm_audio_notch` RFVideo dual-notch support at the upstream
  `fm_audio_channel_0_freq`/`fm_audio_channel_1_freq` carriers, including
  flag-only Q=10 parsing and HI8's upstream default auto-enable behavior;
  enabled formats without both carrier parameters emit the exact v0.4.0
  disabled-filter warning
- VHS format-parameter fallback warnings and PAL/NTSC VHS-field-class fallback
  diagnostics are emitted with the exact v0.4.0 text and initialization order;
  all constructor-time warnings precede the Sys/RF DEBUG records in `.log`
- `PAL_M`, `NLINHA`, and `MESECAM` retain v0.4.0's VHS-only field-class
  restriction: other tape formats preserve earlier initialization diagnostics,
  then fail before creating TBC or JSON output artifacts
- VHS `--high_boost` RF residual boost path, using command-line overrides or
  upstream `boost_bpf_mult` defaults and applying the RF top-band boost during
  Hilbert demodulation; a zero-valued RF envelope skips the boost and emits
  v0.4.0's exact weak-signal warning once for that block
- VHS diff-demod spike repair path, honoring `--no_diff_demod` and replacing
  out-of-range FM demod spikes with upstream-style diffed-Hilbert windows;
  replacement candidates are snapshotted before mutation like Numba's
  `np.where`, preserving overlapping repair windows
- VHS dropout detection defaults now follow upstream effective-sample-rate
  selection, using the cxadc threshold only for native ~28 MHz decode paths
- Betamax/BETAMAX_HIFI automatic `fsc` notch behavior, using upstream SciPy
  Q=2 forward/backward BA filtering after NLD/sub-deemphasis on the main video
  path without applying it to the 0.5 MHz DOD branch
- VHS `--chroma_trap` luma comb trap path, resampling to 8*fsc, applying the
  upstream-style 4-sample delayed average, then resampling back before
  post-demod video filtering; CVBS retains the same reusable core path but its
  CLI preserves v0.4.0's missing-`logger` constructor failure
- VHS `--sharpness` VideoEQ path, using upstream `video_eq.loband` parameters
  to high-pass the demodulated video and add the scaled high-frequency band
  back before chroma trap and post-demod video filtering
- VHS `--nld` / `--non_linear_deemphasis` path, extracting the configured
  SciPy-shaped Butterworth high-pass or band-pass branch from the same
  post-demod video spectrum, clipping it to upstream
  `nonlinear_highpass_limit_*`, and subtracting it from the main video
- VHS `--sd` / `--sub_deemphasis` nonlinear sub-deemphasis path, including
  format-parameter auto-enable via `use_sub_deemphasis`, PocketFFT/SciPy Hilbert
  analytic-envelope alignment, amplitude low-pass smoothing, and
  logistic/static factor controls
- VHS `--y_comb` field-output comb filter, applying the upstream adjacent-line
  limited blend to resampled Hz lines before 16-bit TBC conversion
- VHS/CVBS/LD `--wow_interpolation_method` line-location interpolation mode,
  selecting linear, SciPy-compatible quadratic not-a-knot, or natural-cubic
  coordinate interpolation during TBC field resampling
- VHS/CVBS/LD `--wow_level_adjust_smoothing` field-resampler amplitude
  compensation from line-location wow factors, including median/MAD outlier
  rejection, recursive smoothing, negative spline-derivative behavior, and
  VHS's upstream half-frame default; resampled pixels use the exact v0.4.0
  embedded 65,537-phase, 16-tap Kaiser-windowed sinc table rather than a
  runtime-generated approximation or linear sample interpolation
- VHS `--ire0_adjust` field-output level correction, recalculating field
  black/blanking from the middle-third backporch medians and optionally
  rescaling Hz/IRE from the hsync-to-backporch difference; successful
  measurements emit the exact ordered `calculated ire0: %.02f` and
  `calculated hz_ire: %.02f` DEBUG diagnostics
- VHS `--track_phase` field-output IRE0 compensation, applying
  `track_ire0_offset[next_track_phase ^ field_number]` after burst phase lock,
  falling back to the CLI-seeded phase when chroma analysis is skipped, and
  matching upstream SECAM/MESECAM ignore behavior plus 0/1 validation

#### VHS chroma processing

- VHS chroma option model for colour-under write/no-write decisions,
  `--skip_chroma`, `--chroma_AFC`, Betamax PAL CAFC auto-enable,
  SECAM/MESECAM comb disabling, Video8/Hi8 chroma de-emphasis, chroma audio
  notch detection, and burst/phase/color-killer flags
- VHS color-under `demod_burst` branch now carries an upstream-style chroma
  burst band-pass through RF block and overlap-save stream decoding. The input
  block uses the same SciPy-shaped Butterworth SOS forward/backward filter as
  v0.4.0, then optional input-rate chroma-audio and `--notch` filters in upstream
  order, followed by `chroma_offset` roll, DC removal, and TBC-resampled
  per-field `ChromaBurstSamples` consumed by the upconversion/ACC/comb stage
- VHS chroma output helpers now cover upstream-style signed chroma to uint16
  mapping, chroma roll/DC removal, NTSC/PAL simple chroma comb, burst
  deemphasis, and automatic chroma gain primitives
- VHS chroma upconversion primitives now include upstream-style four-phase
  heterodyne table generation plus line-by-line normal and NTSC phase-compensated
  upconversion helpers
- VHS chroma burst phase primitives now cover upstream-style I/Q burst
  demodulation, line-scale phase offset, phase-rotation sequencing, rotation
  flip checks, burst-level averaging, and color-killer line detection
- VHS chroma burst probing now mirrors upstream padded burst extraction,
  float32-heterodyne/float64-chroma multiplication, float64 zero-phase burst
  filtering, and carrier-table I/Q demodulation with Numba's double-FMA
  reduction order
- VHS chroma field decode now wires TBC-resampled `demod_burst` samples through
  phase probing, upconversion, comb/ACC, uint16 conversion, and
  `TbcDecodedField.ChromaSamples` for sidecar writes
- burst-locked VHS line refinement preserves v0.4.0's
  `phase_sequence[max(9, burst_detected_line):]` list-index slice, including
  its nonzero field-line-offset behavior, before applying PAL odd/even or NTSC
  average phase corrections
- VHS chroma field sessions now receive chroma options from
  `DecodeSessionFactory`, and color-under fields apply the upstream-style final
  chroma band-pass before comb/ACC via the new generic IIR forward/backward
  filter path
- Video8/Hi8 chroma deemphasis now ports the upstream constant-Q peaking biquad
  and applies it in the chroma field path before comb/ACC
- VHS `--chroma_AFC` now keeps RF-block chroma raw for TBC and applies the
  upstream-style post-TBC chroma band-pass, optional chroma audio/video notches,
  roll, and DC removal before burst probing/upconversion
- VHS `--chroma_AFC` carrier tracking now estimates the TBC-domain
  color-under peak and phase, clips/fine-tunes it with upstream line-rate
  rules, and feeds the dynamic carrier into heterodyne generation; whole-field
  non-power-of-two transforms use a Bluestein FFT, and peak selection follows
  v0.4.0 by choosing the closest strict local maximum above one third of the
  global power peak rather than simply choosing the strongest bin
- post-TBC chroma filter design, carrier probing, and heterodyne generation use
  v0.4.0's `4 * fsc_mhz` rate instead of the inherited TBC `outfreq`; this
  preserves MESECAM's distinct 17.624 MHz chroma path while its field output
  remains at the PAL-family 17.734475 MHz rate
- PAL Betamax's mandatory chroma AFC path preserves the upstream float64 SOS
  prefilter after TBC, then reproduces the rolled float64 Numba fast-math mean
  reduction before carrier estimation and float32 heterodyne processing
- PAL/NTSC Video8 AFC now preserves the complete optional chroma-audio/user
  notch chain, keeps NTSC phase-compensated multiplication in float64 until the
  float32 `uphet` write, and reproduces Numba's distinct float64 2H PAL and 1H
  NTSC comb subtraction orders
- VHS chroma burst phase now feeds upstream-style burst-locked line-location
  refinement before field rendering, with `--disable_burst_hsync` preserving
  the sync-only line positions
- VHS chroma phase probing now applies the same zero-phase `FChromaFinal`
  filter to each padded burst window as v0.4.0 before I/Q demodulation, and
  NTSC fields apply the upstream post-burst amplitude doubling before
  heterodyne upconversion
- opt-in `--compat-version current` replaces only the final color-under SOS
  stage with pinned upstream PR 341's asymmetric zero-phase Super-Gaussian
  filter; burst and track-phase analysis deliberately retain the legacy
  `FChromaFinal` path
- the Super-Gaussian implementation reproduces SciPy 1.18's symmetric
  reflection padding, complex `next_fast_len`, float32 DUCC mixed-radix
  rFFT/irFFT staging, float64 response construction, complex64 multiply, and
  trimmed float32 output. SHA-256 oracles cover the production NTSC, PAL,
  PAL-M/NLINE, and MESECAM field lengths, while `v0.4.0` and non-color-under
  routing tests prove that the release-compatible default remains unchanged
- a production-shaped 355,255-sample PAL field captured immediately before the
  pinned upstream filter was replayed through the port. The complete float32
  result matched SciPy byte-for-byte with SHA-256
  `C114D82D0F7D2DE4BEA1CD232DC4DB3673FDAEF6E1DCC390E4776297FE03C021`;
  the fixed RF fixture is synthetic, so this gate does not claim broad
  real-capture certification
- a fresh four-frame fixed-RF comparison against clean v0.4.0 commit
  `43155200da87c0d49eb37d8ec09b1372075ee8e4` matched luma, chroma, raw stdout,
  all eight ordered `fileLoc` values, semantic JSON after normalizing only
  version identity, timing-normalized stderr, and all 161 timestamp-normalized
  log lines. Luma/chroma/stdout SHA-256 values were
  `ED63EAAD11C8F776B232D3029B01EA6005DE454BECD4F31BEF6844557B0D624D`,
  `C3966B01723E3C78DAD99E38F0EAEBF08AC09A0798124D3E65873094CD10ABCB`,
  and `A92076E647A71EAB0234BF3B87731608A20C44641860EB14115A6BBE9EE44250`;
  exact output and normalized diagnostics were deterministic at `--threads 0`,
  automatic workers, and `--threads 20`
- the same four-frame fixture now also matches merged upstream PR 341 commit
  `2f21e8ed6018b14561396cc95f1f6828054470b8` under `current`, both with the
  default CTI and with `--cti_mix 0`. The default-CTI luma/chroma/stdout
  SHA-256 values were
  `D6FFC7D55A018E16D4A25C07E380AC38564D4F34577FB6659DB74FB5BEE04B0B`,
  `6747ED23AE7507C9BE0ACE343B78A53ADBC2B28D4071B203DC8CCEA3BA2E0469`,
  and `F123DFA25A98821012737DE86FFD8BBF22ACCAAD7A8634F6ECB647B2D88B1CEF`.
  All eight ordered `fileLoc` values, semantic JSON, timing-normalized stderr,
  and all 199 timestamp-normalized log lines matched, including recovery-log
  order. `--threads 0`, automatic workers, and `--threads 20` were identical.
  This resolves the historical four-frame `current` mismatch recorded by the
  earlier Super-Gaussian implementation
- a separate natural-start 20-frame `current` comparison on a private local PAL
  VHS RF capture against merged upstream PR 341 commit
  `2f21e8ed6018b14561396cc95f1f6828054470b8` matched all 40 fields. Luma and
  chroma SHA-256 values were
  `512CADF432E18565FA6C0FE5FADAA70F173207ADB139906709CBDE3015FAC952`
  and `D366BB2ECB5F3CFB3361A9517F76F66EA83418D7FB2AE5A3F01E1EAF93EB0E52`;
  ordered `fileLoc`, raw stdout, timing-normalized stderr, all 754
  timestamp-normalized log lines, and JSON after normalizing only source
  identity also matched. Exact `current` produced the same raw TBC/JSON/stdout
  and normalized diagnostics at `--threads 0`, default, and `--threads 20`.
  This independently corroborates the fixed-RF gate on a real capture.
  `current` remains opt-in because it targets a newer upstream behavior profile
  rather than the release-default v0.4.0 contract
- the updated VHS `current` target is upstream commit
  `1bc3ab4f02d1c0af624129ba3dd62f25d1c159c8`. A fresh build of that upstream
  commit was compared on three 10-frame RF windows: a native NTSC 20 MSPS
  capture, its resampled 40 MSPS derivative, and a native PAL S-VHS 40 MSPS
  capture. All three backends matched the 20 ordered field records and the
  luma TBC in each window. Exact also matched each chroma TBC byte-for-byte.
  IPP's largest chroma difference was 41 of 65,535 code values, with at most
  0.404% of samples different in a window. CUDA's FP64 RF path produced
  identical chroma for the native captures and differed by one code value
  at 17 samples in the resampled NTSC window. MESECAM carrier conversion and
  its matching post-TBC filter, along with SECAM method 1, remain open
  compatibility gaps.
- VHS `--track_phase 0|1` now seeds the first field's chroma rotation index as
  well as the track-dependent luma `ire0` adjustment, with each rendered field
  consuming the same detected/alternated next-track index that v0.4.0 stores
  before Hz-to-TBC conversion
- VHS `--export_raw_tbc` raw TBC path, switching the TBC video source to
  demodulated RF, writing resampled fields as little-endian float32 samples,
  and emitting raw-Hz JSON video level metadata
- VHS `--field_order_confidence` and `--field_order_action` field-cadence
  handling, including TYPEC's upstream forced `none` action, disabled
  progressive flip, duplicate/drop compensation in TBC field writes, and JSON
  metadata; progressive correction forces `syncConf: 10` even when the raw
  field confidence is lower, while ordinary fields retain that raw lower value;
  progressive/manual flips and duplicate/drop repairs emit the exact v0.4.0
  error diagnostics, including TYPEC's intentional silent manual correction
- SVHS custom luma filter support for embedded upstream response files plus
  high/low shelf entries

#### Decode engine and field rendering

- RF block decode pipeline that connects a sample loader, filter set, and FM
  demodulator for one block
- CVBS direct-luma block path that bypasses RF FM demodulation, preserves
  the upstream SciPy 1.18 DUCC real-FFT/inverse-FFT input round-trip, preserves
  auto-sync composite samples as luma, and applies upstream-style
  `--no_auto_sync` raw-sample mapping before existing video/TBC processing
- CVBS `--clamp_agc` field-output clamp/gain path, including upstream blank
  and sync median windows, per-line blank ramp subtraction, AGC speed smoothing,
  `--agc_gain_factor`, and `--agc_set_gain`; measured sync/blank levels use the
  upstream speculative-field delay rather than becoming visible one field too
  early, and that delay participates in transactional field-state restore
- VHS `--clamp` blanking DC offset compensation during sync level detection,
  while keeping upstream's default `--noclamp`/`--no_clamping` no-op behavior
- CVBS `.tbc.json` field metadata now follows the upstream LD-shaped path,
  including `diskLoc`, `medianBurstIRE`, `fieldPhaseID`, `vitsMetrics`, and
  `vbi.vbiData` while omitting unused `audioSamples`; PAL-M CVBS now uses
  upstream's fixed `fieldPhaseID` 0 fallback
- decode session factory that turns parsed VHS/CVBS/LD commands into upstream
  format parameters, native loaders, filter sets, and RF block pipelines
- decode execution option model for upstream thread counts, debug/profiler
  toggles, VHS debug-plot worker-thread disabling, CVBS/LD `--seek`, and LD
  lead-out/VITS runtime flags
- LD `--seek` now performs upstream-style VBI frame-number probing with up to
  three coarse-location retries before normal field decoding starts
- CVBS `--seek` now follows upstream's current behavior by failing with
  `ERROR: Seeking failed`, since CVBS frame-number decoding returns no target
- VHS `--params_file` JSON overrides for existing `sys_params`/`rf_params`
  keys, including upstream-style decoder level key synchronization from system
  parameters into RF decoder parameters; unknown keys emit the exact v0.4.0
  INFO diagnostics, while changed dictionaries use Python `repr` in DEBUG log
  records and retain the original per-group construction order
- upstream-style decode run bounds for `--start`, `--start_fileloc`, and
  `--length`, converting frame requests into field/sample positions with
  v0.4.0's exact `int(sampleRate / (FPS * 2)) + 1` coarse field length for
  VHS/CVBS/LD sessions
- decode output preflight checks for VHS/CVBS existing `.tbc`, `_chroma.tbc`,
  `.log`, and `.tbc.json` outputs unless `--overwrite` is supplied, plus LD
  `--write-test-ldf` input/output self-overwrite protection
- the v0.4.0 `--orc` preflight quirk is retained: output is `.tbcy`/`.tbcc`, but
  conflict detection still checks only the legacy `.tbc`/`_chroma.tbc` names
- VHS/CVBS output preflight also verifies that the output directory is writable
  before decode startup, matching upstream's early output-file check
- decode preflight now reports missing input files before constructing a decode
  session
- LD `--write-test-ldf` bug-report capture export, reading from the actual
  decoded/seeked field start plus upstream-compatible 1,100,000-sample
  lookahead; bundled libsndfile writes mono 40 kHz PCM16 FLAC by default with
  sample-exact decoded PCM, while unavailable native loading falls back to the
  upstream-style FFmpeg Ogg/FLAC pipe
- sequential overlap-save RF block stream decoder with upstream-style
  blockcut/blockcut_end trimming and stitching
- sync analysis foundation for raw pulse detection, HSYNC/EQ/VSYNC
  classification, mean line-length estimation, and line-location gap filling
- TBC line resampling foundation that maps detected line locations into fixed
  output-width lines
- upstream-compatible Hz/IRE to 16-bit TBC sample conversion with PAL/NTSC
  output scaling and round/clip behavior
- TBC frame specification and field renderer that combine line resampling,
  output conversion, and explicit little-endian `.tbc` field bytes
- v0.4.0 field downscaling follows upstream's physical output-line origin:
  NTSC begins at line 1, while PAL first/second fields begin at line 3/4;
  sinc scaling includes the skipped-line wow prefix, uses nominal input line
  length normalization, and quantizes through float32 like `scale_field`
- the nominal input line length used by wow-level compensation is the
  ties-to-even rounded format line period at the active decode sample rate;
  NTSC VHS fields also receive v0.4.0's unconditional 117.25-degree FSC line
  shift after burst refinement, including when no per-line correction exists
- decode sessions now expose the target TBC shape and renderer derived from
  upstream format parameters
- VHS `.tbc.json` video-level metadata honors `--level_adjust` (default `0.1`)
  and applies the resulting upstream-style black/white 16-bit IRE headroom;
  CVBS retains its hard-coded but unused `0.2` session value while its inherited
  LD metadata path leaves the levels unadjusted, and VHS includes
  `videoParameters.tapeFormat`
- initial decoded-span to TBC field pipeline that detects sync pulses, estimates
  line locations, fills missing line positions, and renders 16-bit field samples
- multi-field TBC decode engine that repeatedly reads field-sized decoded spans,
  advances with v0.4.0 `nextfieldoffset` semantics (next vblank EQ1 start minus
  eight nominal lines, or `linelocs[outlinecount - 7]` as fallback), and writes appended `.tbc`
  fields plus upstream-shaped `.tbc.json` field metadata including `diskLoc`
  `fieldPhaseID`, `burstStartLine`, and VHS `vitsMetrics` `wSNR`/`bPSNR`
  computed from upstream white/black TBC windows
- VHS/CVBS/LD field reads now use v0.4.0's inherited 350-line NTSC or 400-line
  PAL request formulas plus two cache blocks; VHS 819-line decoding uses its
  500-line override, and all three decode paths apply the upstream leading cut,
  block alignment, and inclusive effective-stride span
- invalid fields now preserve v0.4.0's recoverable decode advances instead of
  terminating the sequence: VHS no-pulse spans jump 100 ms, LD/CVBS initial
  no-pulse spans jump one second, missing first HSYNC advances 100 tape lines or
  200 LD/CVBS lines, CVBS no-pulse spans after output advance 200 lines and
  continue, and short trailing data backs up from line0 by 20 lines; after a
  valid VHS field, short spans also emit the exact two upstream INFO records
  with Python-formatted line counts and timing values
- VHS chroma sidecar output contract for decoded chroma fields, writing
  upstream-named `_chroma.tbc` files by default and `.tbcy`/`.tbcc` pairs when
  `--orc` is supplied
- field-order planner for upstream-style repeated-field handling, including
  `detect`, `duplicate`, `drop`, and `none` actions plus JSON
  `isDuplicateField`/`decodeFaults` metadata
- LD repeated-field handling now follows upstream's LD-specific metadata
  policy: close repeated parity flips the current field with fault bit 1, while
  wider skipped-field gaps insert the last opposite field before the current one
- LD filler lookup stays keyed to the raw detected parity after a close-parity
  correction, and a wider-gap skipped field retains v0.4.0's early-return
  metadata shape: no `decodeFaults`, `vitsMetrics`, or `vbi` JSON keys and no
  corresponding SQLite VITS/VBI rows, with `decode_faults` left `NULL`
- LD/CVBS/VHS filler writes reuse the previously serialized field metadata
  verbatim, while LD refreshes only the repeated PCM/EFM counts; this prevents
  filler insertion from inventing phase faults or advancing VITS/VBI state
- CVBS field-order repair follows its inherited LD state machine rather than
  VHS `detect/drop`: close repeated parity is corrected and written with fault
  bit 1, wider gaps insert the cached opposite raw parity, and the current
  skipped field uses the same sparse metadata shape
- sync-derived first/second-field parity detection from upstream-style vblank
  boundary consensus, falling back to VSYNC boundary gaps when only sparse
  pulses are available
- dropout detection now follows three distinct v0.4.0 paths: VHS/tape formats
  use only the RF envelope, LD uses only its demod/RFHPF error map, and CVBS
  keeps `doDOD=False` and suppresses `dropOuts` metadata
- VHS/tape DOD uses the NumPy-compatible float32 pairwise whole-read envelope
  mean and float32 percentage multiplication, or the supplied absolute
  threshold; it keeps the parity-specific `lineoffset + 1` field bounds and
  preserves v0.4.0's actual hysteresis/merge behavior plus its zero-width
  next-line boundary records
- LD DOD combines PAL/NTSC IRE validity windows, HSYNC/expected VSYNC minimums,
  raw demod excursions above Nyquist, and RFHPF excursions above
  `3 * std(rfhpf)` using Numba's float32 mean/squared deltas, float64 sum and
  result, then NumPy's float32 scalar-comparison boundary and NaN semantics;
  demod/0.5MHz validity bounds retain their upstream float32 arrays and active
  AGC levels, while field limits use Python integer truncation; dynamic range
  extension, last-range padding, ties-to-even endpoints, multi-line splitting,
  and JSON `dropOuts` coordinates are preserved separately
- block and stream decoding now carry a `demod_05`-style 0.5MHz video low-pass
  branch built from the upstream 65-tap FIR shape with the 32-sample output
  offset applied; DOD uses its upstream `-30..115 IRE` / sync-area validity
  window
- block and stream decoding also carry the RFHPF branch required by LD dropout
  detection
- RFHPF DOD now carries a `video_rot`-style offset estimated from a fake FM
  signal and zero-crossing probe, and applies that offset before mapping RFHPF
  anomalies into demod/TBC coordinates
- CLI runner initializes native raw decode sessions, performs multi-field
  `.tbc` output, writes `outbase.log` diagnostics, returns `0` on success and
  the conventional runtime failure code `1` without the former .NET-port
  disclaimer; argument errors remain exit code `2`
- release identity now matches v0.4.0's generated `vhsdecode._version` metadata
  as `vhs_decode:g4315520`; LD `--version`, JSON/SQLite `version` and git fields,
  and `outbase.log` all use that same upstream-compatible value and logging prefix

#### Signal processing, sync, and recovery parity

- SOS direct-form filtering plus forward/backward zero-phase filtering;
  high-order Butterworth band-pass design now follows SciPy's ZPK transform,
  NumPy/OpenBLAS complex-product rounding, and `np.poly` convolution order,
  including bit-exact NTSC VHS order-8 BA coefficients
- ports of upstream zero-crossing, pulse detection, Hilbert multiplier, and
  super-Gaussian envelope helpers
- pulse detection uses AVX comparisons only to locate the next threshold state
  transition; state commits, pulse-length filtering, position scaling, and
  append order remain scalar. Unsupported AVX CPUs and short inputs retain the
  original scalar path. Randomized xUnit v3 coverage checks every SIMD-lane
  start offset and NaN boundaries against a scalar oracle
- ports of fallback v-sync location means and crude sync/blank level detection
- VHS sync threshold selection now estimates sync/blank levels from the 0.5 MHz
  branch when available, and honors upstream-style `--level_detect_divisor`
  bounds/capping and exact correction warnings before using
  `(sync + blank) / 2` for pulse detection;
  `--use_saved_levels` reuses the previous field's detected sync/blank levels
  when available, retries fresh level detection if the saved levels fail to
  produce usable sync/line locations, and proactively reruns full detection on
  the next field when the current field has at least 30 line-location errors;
  the cross-field decision is preserved by speculative/retry state snapshots
- VHS pulse classification now uses the wider v0.4.0 HSYNC +/-0.7 us and
  equalizing +/-0.9 us tolerances; LD/CVBS retain +/-0.5 us
- CVBS automatic sync now derives per-field sync/blank levels from the 0.5 MHz
  branch, updates `ire0`/`hz_ire`, and performs v0.4.0's second pulse-threshold
  pass from measured VSYNC and neighboring equalizing-pulse black levels;
  `--no_auto_sync` retains the static input conversion path
- CVBS block demodulation now preserves v0.4.0's direct-luma path rather than
  passing video through the LD/VHS `FVideo` response; its 65-tap `demod_05` and
  81-tap FSC +/- 0.2 MHz `demod_burst` branches are independent FIR outputs,
  including the upstream float32 quantization of burst samples; the DUCC real
  transforms and NumPy SIMD complex multiplication are double-bit exact for
  `demod` and `demod_05`, while deterministic full-block float32 hashes match
  all three upstream channels
- CVBS NTSC retains the inherited LD burst line-location refiner because the
  v0.4.0 class defines `_refine_linelocs_burst` instead of overriding
  `refine_linelocs_burst`; PAL CVBS has no corresponding burst refiner
- CVBS clamp AGC preserves per-line blank/sync ordering for piecewise DC
  correction and carries the previous field's final-third median levels into
  the next auto-sync pass as v0.4.0 `agc_blank_level`/`agc_sync_level` state;
  its median, in-place DC correction, gain division, and VSYNC subtraction
  retain NumPy's float32 staging before the final float64 output scaling
- CVBS clamp AGC tracks separate raw detected and smoothed used gain extrema;
  successful CLI runs print the four v0.4.0 statistics lines to stderr and the
  final `saving JSON and exiting` line to stdout (fixed `--agc_set_gain` does
  not create automatic-gain statistics)
- VHS long-pulse recovery now rechecks pulses between `hsync_max` and three
  times that length at a threshold 10 IRE below the merged pulse's first sample,
  recovering HSYNC pulses whose back porch was included by the first pass
- vblank group filtering preserves the separate v0.4.0 minimum spans: VHS uses
  the relaxed greater-than-9 threshold while LD/CVBS require greater than 12
- PAL CVBS bad-line repair preserves the release override that disables
  second-derivative error marking, while PAL LD still recomputes that mask after
  pilot refinement
- VHS/CVBS HSYNC line-location refinement now runs against the 0.5 MHz
  low-pass branch when available, including upstream-style sync/porch midpoint
  recrossing and sample-rate-scaled right-edge correction; `--skip_hsync_refine`
  disables it, and right-edge refinement is controlled by VHS
  `--disable_right_hsync` / CVBS `--right_hand_hsync`
- normal field `line0` selection now ignores the preserved pre-vblank read
  context, refines raw pulses through the upstream
  HSYNC-to-EQ1-to-VSYNC-to-EQ2-to-HSYNC state order with `numPulses`-scaled
  earliest transitions, and uses the upstream pairwise half-line distance
  consensus when enough markers survive; next-field offsets use the following
  EQ1 start and retain the upstream eight-line read lead-in
- when both the opening and following vblank groups are present, line0 now uses
  the v0.4.0 two-group consensus: six internal distances per group plus sixteen
  cross-group distances, accepted only when the two first-HSYNC estimates agree
  within 0.5H; source priority then matches upstream combined/fallback/single/
  previous-field ordering
- refined sync pulses now map to field lines with the v0.4.0 Cython nearest-fit
  walk: each pulse is consumed at most once within `meanLineLen / 1.5`, while
  lines without a nearby pulse retain their reference-grid estimate
- refined-pulse mean line length and parity use the same longest contiguous
  HSYNC run and boundary confidence ordering as v0.4.0, including its run-count
  edge semantics rather than averaging every detected pulse spacing
- vblank refinement retains accepted partial state transitions while scanning
  toward a complete HSYNC/EQ1/VSYNC/EQ2/HSYNC group, including direct partial
  transitions allowed by the Cython state machine instead of discarding the
  whole candidate at the first missing pulse class
- typed VHS/CVBS/LD decode fields now require a vblank, explicit fallback, or
  previous-field anchor for line0; an otherwise valid run of ordinary HSYNC
  pulses no longer becomes a silently misaligned field
- VHS `--fallback_vsync` now retains v0.4.0's previous first-HSYNC location and
  read offset, derives its approximate search center from
  `frame_lines / 2 - 8`, and snaps a damaged/missing line0 to a pulse within
  0.7H; `--relaxed_line0` forces that prediction when no nearby pulse is found
- fallback VSync is implicitly enabled for TYPEC, EIAJ, 405-line, and 819-line
  VHS decoding exactly as in v0.4.0, without requiring `--fallback_vsync`
- `--fallback_vsync` also ports the v0.4.0 first-field recovery path that needs
  no previous-field state: close duplicate-pulse filtering, four ordered
  HSYNC/EQ/VSYNC boundary patterns, 0.08H candidate validation, out-of-range
  backup selection, 0.7H prediction snapping, and the long-VSYNC 240p/288p
  fallback are shared by VHS and CVBS decoding; all five line0 backup,
  out-of-range, whole-block prediction, and long-pulse guess INFO diagnostics
  retain the exact upstream text and trigger branch
- ambiguous HSYNC-to-EQ fallback boundaries use NumPy-compatible float64
  pairwise means and standard deviations for their three content intervals, so
  a value just outside the 5% decision boundary is not falsely accepted as
  line0 by sequential-sum rounding
- when a later field has no usable vblank group, normal decoding now predicts
  first HSYNC from the previous relative first-HSYNC/readloc pair without
  requiring `--fallback_vsync`; NTSC uses the previous field length while PAL
  preserves v0.4.0's intentional current-field-length rule
- fallback and history anchors both pass through libc-style integer rounding
  and the upstream line-grid correction; only valid HSYNC pulses at or after
  the first post-vblank HSYNC line participate, including when readloc repeats
  or moves backwards during recovery
- cross-field prediction now also retains upstream `prev_hsync_diff`: a real
  sync location within +/-0.5H of its prediction records the residual timing
  drift, and the next history-only field reapplies it without allowing an
  estimated field to feed the error back into itself
- history-only first-HSYNC predictions preserve v0.4.0's two libc
  `round()` steps, including away-from-zero half-sample behavior before line0
  is reconstructed
- if a history-only estimate places first HSYNC at or before sample zero and
  the new span contains only EQ/VSYNC pulses, decoding now mirrors v0.4.0 by
  anchoring first HSYNC to the first valid pulse and retaining the resulting
  negative line0 instead of dropping the field; the sinc resampler uses its
  existing endpoint extension for source coordinates outside the read span
- FFmpeg-backed container/resampling loaders now distinguish normal EOF from
  process failure after stdout closes, surfacing non-zero ffmpeg exits with
  captured stderr instead of silently treating them as short reads
- VHS `--gnrc` / `--gnuradio_rf_afe` now implements the v0.4.0 bidirectional
  GNU Radio bridge: a REP raw-RF source on port 5555, an automatically selected
  REQ processed-RF sink on ports 5555..6666, little-endian float32 payloads,
  ASCII `0` pull requests, and multi-message receive assembly before RF demod
- VHS color-burst processing now uses the decoder's raw floor/ceil microsecond
  window before its -5/+10 padding; it no longer reuses the separately rounded
  `-1.4`-pixel JSON metadata coordinates, which shifted burst phase and ACC
- chroma AFC carrier measurement now runs through the v0.4.0 paired
  forward-backward Butterworth high/low-pass probe (`3 dB` pass, `30 dB` stop,
  `24 * fH` transition), searches the complete positive FFT for relative
  extrema, chooses the peak nearest the nominal carrier, and only then applies
  the `+/-2 fH` PLL limit
- VHS burst phase/track analysis now runs once on the raw TBC chroma before
  AFC output filtering, is reused for burst-based line correction and final
  chroma, and keeps the previous field's AFC carrier/phase for the next lock;
  this removes two redundant full chroma filter/FFT passes per field
- VHS dropped-field recovery now maps Python's `prevfield=None` color-killer
  behavior by resetting only the previous burst-detected line to zero; field
  rotation, chroma AFC, HSync, saved-level, and RF continuity state remain
  intact. A directed xUnit v3 test covers valid-state-to-recovery reset. With
  `--enable_color_killer`, the four-frame fixed RF fixture is exact against
  both Python v0.4.0 and PR341/current at threads 0, automatic, and 20, while a
  separate private local PAL VHS RF capture is exact for 40 current-profile
  fields and 754 normalized log lines at the same worker settings
- chroma heterodyne/FSC tables, mixed `uphet` samples, comb arithmetic, and
  final SOS filtering now retain the upstream float32 boundaries through to
  ACC, including `sci-rs` float32 state/coefficient arithmetic
- final chroma filtering now retains SciPy's four-section Butterworth SOS shape;
  the full upconverted field uses upstream `sci-rs` float32 filtering, while
  burst probing preserves the float64 TBC chroma path, upstream MHz cutoff
  arithmetic, double-FMA I/Q reduction, and platform C-runtime `hypot`
- RF color-under extraction likewise uses float32 `sci-rs` SOS filtering and
  reproduces Numba fastmath's vectorized float32 DC-mean reduction; when an
  optional SciPy BA audio/video notch promotes the path to double, float64 DC
  removal retains the corresponding Numba fast-math reduction order
- automatic chroma gain now mirrors `lddecode.utils.rms`: burst amplitude is
  the standard deviation after removing the burst window's DC mean, not the
  uncentered root-mean-square value
- VHS metadata now preserves v0.4.0's PAL-field workaround: PAL-parent tape
  formats emit `fieldPhaseID: 1` on every field, while PAL-M/NLINHA retain the
  NTSC field-class four-phase fallback; the NTSC fallback uses the originally
  detected parity even when progressive handling repairs `isFirstField`
- VHS JSON and SQLite capture metadata now use the inherited parent system like
  v0.4.0, so CLI-reachable MESECAM, 405-line, and 819-line captures identify as
  `PAL` while PAL-M/NLINHA preserve their existing `PAL-M` behavior
- JSON `osInfo` now follows Python `platform`'s `system:release:version` shape
  (for example `Windows:11:10.0.26220`) instead of .NET's distinguishable OS
  description and `VersionString`
- CVBS fields now decode the inherited three-line Philips VBI payload and
  burst median for JSON/SQLite metadata, while LD-only line repair, player-skip,
  lead-out, EFM, and audio behavior remains disabled
- LD/CVBS burst-median slices now use Python `lineslice` boundaries: positive
  starts truncate with `int()` and stops include the upstream `+1` sample,
  instead of rounding both endpoints and shortening fractional windows
- Philips VBI zero-crossing search now truncates fractional starts and counts
  exactly like `calczc_do`; its regression fixture runs at the real 40 MHz rate
  so the upstream 0.2-us follow-up window remains eight samples rather than zero
- LD AGC/VITS slicing now distinguishes upstream pre-TBC and post-TBC rules:
  pre-TBC starts scale with neighboring wow-adjusted line length and include
  `+1` at the stop, while output slices round the two unmodified endpoints
- LD internally computes the four-decimal `blackToWhiteRFRatio` even without
  `--verboseVITS`; the scalar is retained for automatic MTF without keeping
  every decoded field's full raw RF arrays in memory; its white-slice gate now
  shares the VITS path's `uint16` subtraction wrap and NumPy pairwise float64
  mean, including the exact 90-IRE acceptance boundary
- verbose LD VITS metadata keeps v0.4.0's raw-then-round calculation order,
  including the unrounded RF-level ratio, upstream metric insertion order,
  and the rule that `ntscLine19Burst0IRE` exists only when the 3D line-19
  colour measurement succeeds; white and white-flag gates use NumPy pairwise
  float64 means, while `blackLinePostTBCIRE` averages quantized output codes
  before performing the single scalar IRE conversion
- quantized LD VITS IRE conversion preserves the upstream dtype split: direct
  grey-level arrays retain `uint16` subtraction wrap and Numba's sequential
  mean, PAL `palVITSBurst50Level` and NTSC `ntscLine19Burst0IRE` retain
  sequential Numba RMS, and PSNR/RF-level `np.std` paths remain pairwise
- NTSC line-19 colour statistics preserve the release's literal 40..100
  `uint16` gate (including its rejection of ordinary scaled 70-IRE codes),
  float32 comb arithmetic, zeroed two-sample edges, IQ phase mapping, and
  110..230 statistics window; I/Q and magnitude reductions use NumPy's
  pairwise float32 order, while phase conversion and SNR retain float32
  `atan2`/`log10` arithmetic through their final stored values
- LD MTF and AGC adjustments share a one-retry field transaction: sync history,
  parity, chroma AFC, analog-audio timing, burst phase, and player-skip state
  roll back before the same input location is demodulated again, while the new
  MTF response and valid AGC calibration remain active; AGC uses the upstream
  0.5-IRE first-field and 2-IRE later-field thresholds
- PAL LD/CVBS burst medians now add the parity-specific physical line offset
  (`+2` first field, `+3` second field) just like `Field.lineslice`, instead of
  sampling the earlier logical line number directly
- LD PAL/NTSC burst-level and burst-median measurements now retain Numba's
  sequential float32 mean, centering, square, and RMS reductions; PAL's
  positive 30-IRE rejection gate compares the float32-centered peak, while
  burst phase detection shares the same reduction helpers
- NumPy float64 and Numba float32 median paths now propagate input NaNs instead
  of sorting them away, including the release's distinct signed quiet-NaN
  results for empty reductions; LD AGC/burst aggregation and the shared
  CVBS/VHS sync, TBC AGC, serration, and wow-correction paths use these helpers
- LD `computedelays` fake-signal generation now mirrors the upstream
  LPF/burst/pre-emphasis probe before estimating `video_white`, `video_sync`,
  and RF high-pass rotation offsets
- the delay probe also follows LD's clipped-demod `FVideo` path and measures
  zero crossings after the upstream float32 `demod` quantization
- all three LD delays are derived from one shared fake-RF decode containing the
  upstream five-sample zero gap; VHS/CVBS retain their v0.4.0 zero-delay
  overrides and avoid this LD-only startup FFT work
- LD `video_white` and `video_sync` delay estimates retain the fractional
  zero-crossing location from v0.4.0; RF-TBC cubic scaling uses the sub-sample
  white delay directly, while VITS raw slices apply Python-style integer
  truncation only at the call sites that do so upstream
- LD RF high-pass overlap-save blocks apply the upstream
  `blockcut - video_rot` crop before the later DOD error-map shift; serial and
  parallel block decoding preserve the same cross-block alignment
- LD sync detection now uses the 0.5 MHz branch for both pulse passes, rejects
  fields without a greater-than-10-us VSYNC pulse, recalibrates the first
  undecoded field's `ire0` from NumPy-style 15th-percentile video when the
  initial pass is empty, and applies the LD-specific 0.75..2.5 us neighboring
  equalizing-pulse window when rebuilding the threshold; that initial probe
  and the 50/85th-percentile AGC white slices retain NumPy's float64 virtual
  indexes, float32 weak-scalar interpolation, right-weight rounding, and NaN
  propagation, while each line's sync/blank calibration retains Numba's
  float32 median and even-midpoint rounding
- LD NTSC burst-refined line locations now apply the final upstream 117.25
  degree FSC phase shift, including fields where no per-line burst adjustment
  could be measured
- LD fields now carry upstream-style `linebad` state from two passes of the
  greater-than-4-sample second-derivative test; PAL pilot and NTSC burst paths
  linearly repair marked runs between surrounding good lines, with NTSC's
  line-zero anchor restriction and burst-missing lines preserved
- LD and CVBS now emit v0.4.0's exact possible-player-skip warning when field
  sync confidence is below 50 and normalized field length falls outside the
  inclusive `output_lines +/- 2` range, including NumPy NaN comparison behavior
- LD analog audio tick generation now uses the parity-specific field line
  count (NTSC 263/262 and PAL 312/313) instead of the maximum TBC field height,
  generates ticks by index like `numpy.arange`, and mutes an interval unless
  both demodulated channels cover its end sample; any such TBC failure emits
  v0.4.0's analog-audio muting warning once for the affected field
- 16 kHz-and-higher LD PCM now recomputes each field's fractional sample offset
  from the previous absolute RF read location and field number, including
  NumPy-compatible ties-to-even gap rounding; normally accepted fields advance
  that anchor even without current PCM, while skip/filler writes preserve the
  prior anchor. Lower-rate and HSYNC-locked modes retain the upstream
  zero-offset-per-field behavior
- right-edge HSYNC refinement now runs independently of the left edge and can
  clear a derivative-marked `linebad` entry; left and right validation use the
  distinct v0.4.0 IRE windows (`-65..110` and `-65..30`) and the right-derived
  location retains the sample-rate-scaled 2.25-at-40-MHz correction
- HSYNC dynamic level refinement now mirrors the Cython window arithmetic
  (whose `c_median` helper is actually an arithmetic mean), carries the last
  positive porch level across lines, uses it when overshoot exceeds 30 IRE,
  and retries a failed left-edge midpoint with that prior porch reference
- it also preserves v0.4.0's `c_max` initialization bug: the helper begins at
  `NaN`, making its nominal back-porch branch unreachable, so the first valid
  line uses the front porch and later lines reuse the previous positive porch
- LD `--preEFM` now remains nested under enabled digital EFM output like
  v0.4.0, so `--noEFM --preEFM` does not create an empty `.prefm` sidecar
- LD player-skip handling now mirrors the previous field's eight-line
  `skip_check` score, the 100-valid-pulse first-VBlank limit, shortened-field
  detection, and end-anchored HSYNC line-number repair after line 23; its
  full-line `nb_median` keeps float32 even-midpoint rounding before the
  VSync/blank IRE classifications
- LD line-location lookahead lengths now follow the parity-specific v0.4.0
  formulas: NTSC uses `outlinecount + 10`, while PAL includes its 2/3-line
  field offset plus three additional lookahead lines
- valid inputs that end before one complete field now follow the upstream
  zero-field path: TBC and enabled chroma/LD audio sidecars are empty, no final
  JSON is published, `.tbc.json.tmp` contains only `{`, and an enabled SQLite
  database contains its schema but no capture or field rows; VHS/LD report
  `Completed without handling any frames.` and exit successfully, while
  non-empty completion uses the exact upstream completion text

#### Runtime behavior and streaming output

- runtime reporting now mirrors v0.4.0 across LD, VHS, and CVBS: frame status
  text is logged at DEBUG while stdout receives the same 80-column padded
  carriage-return line, INFO-and-higher diagnostics go to stderr and first
  clear an active status line, and cleanup reports total decode time plus
  post-setup FPS; a one-frame PAL CVBS transcript is byte-exact on stdout, has
  the exact phase warning on stderr, and matches the upstream timing-line shape
- session-internal RF, sync, AGC, and audio diagnostics now use that same
  `.log` plus runtime-reporter route instead of being hidden from stderr
- LD, VHS, and CVBS streaming output now take the same periodic recovery JSON
  snapshots: every read while fewer than 100 fields have been written and again
  at each 500-field boundary; VHS then checks free output-disk space and, below
  10 GiB, emits the exact pause/resume messages and polls once per second until
  space returns, while disk-query errors are ignored and LD/CVBS never query it
- Ctrl+C now cancels LD, VHS, and CVBS field decoding plus VHS low-disk waits;
  after at least one committed field it finalizes partial TBC/JSON output
  without temporary metadata files, while pre-field cancellation preserves the
  zero-field JSON-dumper artifact; it then emits v0.4.0's exact termination
  line, reports cleanup timing, and exits with status 1
- unexpected LD, VHS, and CVBS field-read exceptions now emit v0.4.0's exact
  bug-report header, current sample, argparse `Namespace(...)` value spelling
  and ordering, and exception line on stderr, followed by a Python-shaped
  source traceback; default-versus-explicit numeric values, suppressed
  `noAGC`, quoted paths, and `params_file` handles retain Python repr behavior,
  while partial TBC/chroma/JSON/SQLite output is finalized before exit status 1
- `-t/--threads` now drives parallel RF block demodulation and filtering while
  keeping stream/FFmpeg/GNU Radio reads ordered; `-t 1` and debug-plot `0`
  retain the deterministic single-thread path, and parallel blocks are stitched
  in their original overlap-save order
- adjacent field reads now reuse a stream-scoped, 16-block decoded RF cache,
  avoiding duplicate FFT work across overlap windows while keeping memory
  bounded; backward seeks, input-stream changes, and dynamic LD MTF changes
  invalidate the cache before further decoding
- VHS RF production now uses one continuous ordered input producer with at
  most 32 lookahead slots and eight concurrent block decodes. Blocks publish
  independently, so the caller waits only for a requested block rather than
  draining the full lookahead batch. Stream changes, backward reads, cache
  invalidation, and disposal cancel and join the producer before direct input
  access, preserving the single-reader FFmpeg/GNU Radio contract
- a gate-controlled concurrency test blocks a later speculative input while a
  required earlier block completes; the next field returns before the gate is
  released, loader concurrency remains exactly one, diagnostics are still
  emitted only when ordered blocks are consumed, and 256-read stress tests keep
  decoded plus prefetched caches within their hard capacities
- on a 20-core .NET `11.0.100-preview.6.26359.118` fixture, a paired default
  chroma/resampling 40-frame PAL VHS probe at `--threads 20` improved from an
  11.60 s saved pre-continuous-pipeline median to 7.71 s, a 33.5% gain; average
  active cores increased from roughly 2.2-2.5 to 3.3-3.7, while TBC, JSON, and
  chroma SHA-256 remained byte-identical
- the current default-path 40/160/320-frame runs completed in
  7.65/26.58/52.51 s with 1.76/1.88/1.67 GiB peak working sets and
  1.42/1.30/1.28 GiB second-half medians; all 320 requested frames were written,
  showing a bounded working set rather than decode-length growth
- worker-enabled VHS field decode overlaps luma TBC rendering with chroma field
  decode, permits only one in-flight chroma task, then commits chroma state in
  field order before advancing. A 160-frame full-path A/B moved from 20.13 s to
  18.55 s (7.8%); TBC, chroma, and JSON SHA-256 remained byte-identical. The
  xUnit v3 field test also compares every serial and four-worker luma/chroma
  sample across two consecutive stateful fields
- little-endian TBC/chroma output now writes directly from `ushort` spans,
  eliminating about 455 MB of full-field temporary byte-array payload over a
  160-frame run; the big-endian fallback rents and returns one bounded buffer.
  The xUnit v3 allocation probe writes 400,000 samples with less than 1 KiB of
  thread-local allocation after warm-up. The fresh 160-frame outputs retained
  luma SHA-256
  `8AF14AEB2C40D65963DFBBC33947557CFB29154AD0011FF90DCD4C75EE12D6E5`
  and chroma SHA-256
  `3C53B4F22CB0E14BA3B86B4B39770E18A17C6E8BEE6A56E843A73AC27ECA3102`;
  the measured wall time remained within run-to-run noise
- a zero-copy `--length 320` longevity run reached fixture EOF after 204 frames
  in 24.26 s (8.54 FPS post-setup). Private-memory quarter medians were
  1.495/1.563/1.601/1.543 GiB with a 1.73 GiB peak, showing no monotonic
  late-run growth. Luma and chroma each contained 409 complete fields with no
  trailing bytes, and JSON contained the same 409 fields. SHA-256 values were
  luma `FCD83E68BDF6EFB3C2583349519B24E750155DE6B4C256D0B5F9CE4E76BE94E9`,
  chroma `B7CE0EF8768B7731FFAD9E7B8FE4162A24D0CC02620FC32F639A7ED078BF065B`,
  and JSON `EAACE43594DEC574360B664D932E23F10E1B428BA4268A91BA6A1858BFEDD4AD`
- the verified 40-frame output hashes are TBC
  `2F540BF1F9A132281A8D26C0EEADEBC7617A366E296EEB5FF69FF9346836CD05`, JSON
  `FCDCDEAA9D3BAD8949AAEFACBFDE2E8688A13568FF71836EBB37E758780CB67F`, and
  chroma `7811643DBFBEDC95E8401C1F8062B9D74630F7B15AE98DF1D2C0BD81DC5BE296`
- the managed DUCC FFT path now reuses per-worker scratch buffers, shares
  immutable root tables, writes packet transforms back in place, and performs
  discardable inverse transforms in place. On the deterministic PAL LD fixture
  with `--length 1 --threads 5 --disable_analog_audio --noEFM`, the three-run
  median fell from 1.307 s to 1.163 s; a four-field Core probe reduced managed
  allocation from 5.12 GiB to 1.96 GiB while preserving bit-exact output
- stride-aligned RF windows now return their assembled channel arrays without
  cloning every full field, and long TBC sinc resampling jobs share the decode
  worker budget while `--threads 0/1` retain the serial path; serial and
  parallel linear, quadratic, and cubic interpolation remain bit-exact
- linear TBC resampling now evaluates its constant derivative once per line,
  performs the same median/MAD outlier repair before expansion, and overlaps
  source-position generation with level preparation through a fixed two-way
  task; an isolated default-chroma probe improved from 9.46 to 7.88 s with all
  three output hashes unchanged
- VHS heterodyne/carrier tables use bounded parallel construction, and the
  phase-analysis heterodyne workspace is reused only when decode carrier and
  phase values still match; AFC changes rebuild the table. Dedicated xUnit v3
  tests compare serial/parallel table hashes and prepared/fallback decode output
- the managed real forward and inverse FFT radix-4 kernels use pinned pointer
  indexing while preserving arithmetic order. A 32768-point isolated inverse
  benchmark improved median throughput by about 6.5%; the forward median moved
  from 204.7 us to 195.9 us (4.3%) with the exact same hash. A 384-block PAL VHS
  composite was neutral at 841.96/841.19 ms, so no whole-block gain is claimed
- float32 SOS forward/backward filtering now rents its padded working array,
  processes only the exact requested span, and returns the rental synchronously.
  Matched 40-frame GC traces reduced sampled managed allocation from 16.772 to
  16.178 GiB and `Single[]` allocation from 651.68 to 47.25 MiB. Five interleaved
  full-path A/B runs were wall-time neutral at 5.541/5.537 s, while median CPU
  time moved from 20.000 to 19.438 s. TBC, chroma, and JSON hashes matched
  exactly. A fixture-limited 204-frame run completed in 23.39 s with
  1.147/0.886/0.888/0.917 GiB private-memory quarter medians and a 1.755 GiB
  peak; all 409-field outputs matched the previously recorded SHA-256 values
- default linear TBC resampling now rents its exact-used source-position and
  level-adjust arrays, then returns them only after synchronous serial or
  parallel resampling completes. Matched 40-frame GC traces reduced sampled
  managed allocation from 16.178 to 14.892 GiB and `Double[]` allocation from
  13.601 to 12.316 GiB. Five interleaved full-path A/B runs reduced median wall
  time from 5.684 to 5.571 s (2.0%) and CPU time from 19.031 to 18.891 s; TBC,
  chroma, and JSON hashes matched exactly. A repeated fixture-limited 204-frame
  run had flat 1.025/1.047/1.007/1.042 GiB private-memory quarter medians and a
  1.869 GiB peak, while all 409-field hashes remained exact
- VHS diff-demod spike repair now copies the analytic signal into the exact
  active span of a full-length `Complex[]` retained by the existing
  decoder-owned real-FFT workspace pool, differences it in place, and never
  exposes that scratch array. Returned analytic data retains independent
  ownership, while paths without a VHS workspace retain the allocating
  fallback. A standard 32,768-sample workspace grows by 512 KiB; the existing
  16-slot cap therefore limits additional retained memory to 8 MiB. The xUnit
  v3 warm-block probe reduced thread-local allocation from 2,892,520 to
  2,360,208 bytes and enforces a 2,600,000-byte ceiling. Matched 10-frame GC
  traces reduced total sampled allocation from 4.134 to 3.861 GiB and
  `Complex[]` allocation from 622.63 to 340.02 MiB. Across two rounds of five
  interleaved 40-frame pairs, combined wall-time medians were approximately
  5.54/5.57 s (baseline/current), so no speedup is claimed. Two reversed
  204-frame pairs were likewise neutral: current/baseline completed in
  23.38/23.28 s, then baseline/current in 23.75/23.64 s. Current private-memory
  quarter medians were 1.22/1.29/1.50/1.05 and 1.11/1.38/1.10/1.32 GiB, with
  1.87 and 1.96 GiB peaks and no monotonic rise. Both variants emitted 409
  sequential fields with zero remainder. Exact current/baseline SHA-256 values
  were `FCD83E68BDF6EFB3C2583349519B24E750155DE6B4C256D0B5F9CE4E76BE94E9`
  for luma TBC, `B7CE0EF8768B7731FFAD9E7B8FE4162A24D0CC02620FC32F639A7ED078BF065B`
  for chroma TBC, and
  `EAACE43594DEC574360B664D932E23F10E1B428BA4268A91BA6A1858BFEDD4AD`
  for JSON
- the 16-tap TBC sinc kernel pins its source and lookup table for pointer
  indexing while preserving clamp, FMA, float-conversion, and accumulation
  order. The first PAL-sized field pass improved from 3.929 to 3.727 ms (5.1%),
  and its interior-window path added 1.6%. The current AVX/FMA path converts and
  multiplies all 16 independent interior taps in vector lanes, stores the float
  products, then adds them to the double result in original tap order. Edges,
  sources shorter than 16 samples, and hardware without AVX/FMA retain the
  scalar implementation. Five interleaved PAL-field A/B runs reduced the
  serial median from 21.588 to 18.741 ms (13.2%) and the 20-worker median from
  5.579 to 5.330 ms (4.5%); both produced
  `22872784886D616621B77044BBF7B3E5DB56A88313C741D779A6187B3F9AF4CB`.
  Five interleaved 40-frame full-path pairs reduced median wall time from 5.511
  to 5.478 s (0.6%) and CPU time from 19.297 to 17.922 s (7.1%). TBC, chroma,
  and JSON hashes remained `E42AB3A9F480610A032B0D4813BF4BAD1BF7A5CBEC00CF56EEEC359C2DD9D7CB`,
  `7269E13798026A9FBDB199594A1AB46EE4BDD0EE800A8387CB3807A2EB8946AB`,
  and `06AB7E6C28D6DE2C70C7902D6FB296BE664153CFA73C254F2F305C5729FBFC6E`.
  In two reversed 204-frame pairs, baseline/current wall time was 23.79/23.53 s
  and current/baseline was 23.40/23.70 s. Current private-memory quarter medians
  were 1.015/0.964/1.319/1.169 and 1.144/1.196/1.343/1.552 GiB with 1.61 and
  1.96 GiB peaks, not a monotonic rise. Both variants emitted 408 sequential
  metadata fields and complete payloads; exact luma/chroma/JSON hashes were
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- VHS chroma phase analysis now uses one carrier-table cache owned by the
  decode pipeline. It retains at most one four-phase heterodyne set and one
  burst sine/cosine set. Exact sample-count, frequency, carrier, and phase keys
  return the original arrays; a changed key atomically replaces the previous
  entry, so AFC and shape changes remain compatible without an unbounded cache.
  Cache misses call the unchanged bounded-parallel builders, and all consumers
  treat the retained arrays as read-only. Matched 40-frame GC traces reduced
  sampled allocation from 13.854 to 12.579 GiB, `Double[]` allocation from
  12,611.83 to 11,311.73 MiB, and Gen2 collections from 38 to 31. In five
  interleaved full-path A/B pairs, median wall time fell from 5.49 to 5.30 s
  (3.5%) and CPU time from 19.23 to 18.05 s (6.1%). Exact TBC, chroma, and JSON
  hashes remained `E42AB3A9F480610A032B0D4813BF4BAD1BF7A5CBEC00CF56EEEC359C2DD9D7CB`,
  `7269E13798026A9FBDB199594A1AB46EE4BDD0EE800A8387CB3807A2EB8946AB`,
  and `06AB7E6C28D6DE2C70C7902D6FB296BE664153CFA73C254F2F305C5729FBFC6E`.
  Two reversed fixture-limited 204-frame pairs completed baseline/current in
  23.20/22.19 s and 23.68/22.53 s (4.4% and 4.8% faster). Current private-memory
  quarter medians were 1.168/1.300/1.505/1.446 and
  1.062/1.832/1.515/1.739 GiB, with 1.93 and 2.00 GiB peaks and intervening
  declines rather than monotonic growth. Both variants emitted fields 1 through
  409 and exact luma/chroma/JSON hashes
  `FCD83E68BDF6EFB3C2583349519B24E750155DE6B4C256D0B5F9CE4E76BE94E9`,
  `B7CE0EF8768B7731FFAD9E7B8FE4162A24D0CC02620FC32F639A7ED078BF065B`,
  and `EAACE43594DEC574360B664D932E23F10E1B428BA4268A91BA6A1858BFEDD4AD`
- VHS chroma phase analysis now reads the pipeline's field-owned resampled
  array instead of cloning it. The decode entry also passes its read-only span
  directly to `ApplyChromaPreFilter`, which creates the sole writable field
  copy before filtering. Public span-based analysis still creates an owned
  array, and a regression assertion verifies that prepared and independent
  decode paths leave caller input unchanged. Relative to the carrier-cache
  checkpoint, matched 40-frame traces reduced sampled allocation from 12.580
  to 12.147 GiB and `Double[]` allocation from 11,309.71 to 10,871.59 MiB.
  Gen2 counts moved from 32 to 37 in this pair, so no collection-count gain is
  claimed. Five interleaved A/B runs reduced median wall time from 5.209 to
  5.175 s (0.7%) and CPU time from 18.188 to 17.094 s (6.0%). TBC, chroma, and
  JSON hashes remained
  `E42AB3A9F480610A032B0D4813BF4BAD1BF7A5CBEC00CF56EEEC359C2DD9D7CB`,
  `7269E13798026A9FBDB199594A1AB46EE4BDD0EE800A8387CB3807A2EB8946AB`,
  and `06AB7E6C28D6DE2C70C7902D6FB296BE664153CFA73C254F2F305C5729FBFC6E`.
  Two reversed 204-frame pairs completed baseline/current in 22.07/21.68 s
  and 22.10/21.69 s (1.8% and 1.9% faster). Current private-memory quarter
  medians were 1.552/1.662/1.773/1.368 and 1.738/1.708/1.798/1.793 GiB, with
  2.05 and 2.02 GiB peaks and intervening declines. Both variants emitted
  fields 1 through 408 with exact luma/chroma/JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Multi-block RF reads now assemble completed immutable blocks into disjoint
  final-window ranges with a second bounded `Parallel.For`. The operation uses
  the existing `WorkerThreads` limit and decoded-block array; it adds no output
  buffers or retained queue. Six required channels and optional chroma, burst,
  pilot, and EFM channels copy in parallel. Analog-audio phase-two work remains
  ordered, while single-thread, one-block, and stateful sequential decoders keep
  the prior path. Unit coverage compares all six required and four optional
  serial/parallel channels exactly. Five interleaved 40-frame A/B runs
  reduced median wall time from 5.165 to 4.878 s (5.6%), while CPU time rose
  from 18.172 to 18.875 s
  (3.9%), demonstrating increased core use rather than reduced work. TBC,
  chroma, and JSON hashes remained
  `E42AB3A9F480610A032B0D4813BF4BAD1BF7A5CBEC00CF56EEEC359C2DD9D7CB`,
  `7269E13798026A9FBDB199594A1AB46EE4BDD0EE800A8387CB3807A2EB8946AB`,
  and `06AB7E6C28D6DE2C70C7902D6FB296BE664153CFA73C254F2F305C5729FBFC6E`.
  Two reversed `--length 204` pairs completed baseline/current in 21.31/20.35
  and 21.84/20.18 s (4.5% and 7.6% faster). Current private-memory quarter
  medians were 1.438/1.025/1.467/1.042 and 1.221/1.692/1.724/1.861 GiB, with
  1.93 and 2.06 GiB peaks and intervening declines. Both variants emitted
  fields 1 through 408 with exact luma/chroma/JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Real-session multi-worker VHS output now writes each field's luma and chroma
  payloads concurrently to their independent streams. Both writes are joined
  before the written count advances or the next field is read, so active-file
  preview boundaries and field ordering retain the synchronous behavior. The
  serial and custom-reader paths keep their prior ordered writes, while a
  coordinated-stream xUnit test proves that the production branch enters both
  payload writes concurrently. Five interleaved 40-frame A/B runs reduced
  median wall time from 4.98 to 4.87 s (2.2%), while median CPU time rose from
  18.20 to 19.50 s as both writes consumed otherwise idle capacity. TBC,
  chroma, and JSON hashes remained
  `E42AB3A9F480610A032B0D4813BF4BAD1BF7A5CBEC00CF56EEEC359C2DD9D7CB`,
  `7269E13798026A9FBDB199594A1AB46EE4BDD0EE800A8387CB3807A2EB8946AB`,
  and `06AB7E6C28D6DE2C70C7902D6FB296BE664153CFA73C254F2F305C5729FBFC6E`.
  Two reversed `--length 204` pairs completed baseline/current in
  20.451/20.181 and 20.483/20.353 s (1.3% and 0.6% faster). Current
  private-memory quarter medians were 1.717/1.782/1.177/1.624 and
  1.307/1.533/0.929/1.700 GiB, with 2.033 and 2.059 GiB peaks and intervening
  declines. Both variants emitted fields 1 through 408 with exact hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Multi-worker production VHS output now extends that same-field parallelism
  with a dedicated payload worker and a `BlockingCollection` capacity of one.
  The producer can decode the next field while the current luma/chroma payloads
  drain, but the single consumer still orders field metadata, both payloads,
  and the corresponding recovery snapshot. Completion first drains and joins
  the worker; background write failures are rethrown on the decode thread, and
  serial/public custom-reader paths remain synchronous. A standard xUnit v3
  test blocks the first luma write, proves the second field read has started,
  proves JSON is not published early, then verifies preview-visible one-field
  JSON after releasing the payload. The existing chroma-failure lifecycle test
  also runs through the worker and retains v0.4.0's first-field metadata while
  returning the original write error. Five interleaved 40-frame pairs reduced
  median wall/CPU time from 4.90/16.09 to 4.79/15.47 s (2.2%/3.9%). Two reversed
  204-frame pairs completed baseline/current in 20.23/19.54 and 20.05/19.19 s
  (3.4% and 4.3% faster). Current working-set quarter peaks were
  1.355/0.738/0.955/1.143 and 1.272/0.952/0.974/1.091 GiB, with 1.35/1.27 GiB
  maxima and intervening declines. All variants emitted fields 1 through 408
  with exact luma/chroma/JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Production VHS sessions now discard raw input, raw demodulation, and RF
  high-pass block arrays after all block-local consumers finish. Field assembly
  retains only video, low-pass video, envelope, and requested optional channels;
  the unused RF high-pass filter/inverse transform is not run. LD, CVBS, and the
  default direct pipeline API retain all prior channels. A standard xUnit v3
  comparison verifies exact required-channel samples and the compact span's
  independent available-sample count. Five interleaved 40-frame A/B runs reduced
  median wall/CPU time from 6.01/18.86 to 5.02/17.45 s (16.5%/7.5%). Two
  reversed 204-frame pairs completed baseline/current in 20.48/20.28 and
  20.61/19.87 s; CPU time was 79.88/68.91 and 77.17/72.44 s. Baseline working-set
  quarter peaks were 1.98/1.95/2.01/2.08 and 1.96/2.01/2.05/1.95 GiB; current
  quarters were 1.41/1.20/1.47/1.67 and 1.58/1.42/1.13/1.51 GiB. Peak memory
  therefore moved from 2.05-2.08 GiB to 1.58-1.67 GiB without monotonic growth.
  Both variants emitted fields 1 through 408 with exact luma/chroma/JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Compact VHS stream blocks now keep the pooled real and imaginary analytic
  components split through FM demodulation and diff-demod repair. Four finite
  angles also normalize and widen their frequency differences with SSE4.1/AVX;
  non-finite lanes and unsupported hardware retain scalar behavior. Only the
  full direct API materializes the returned full-length `Complex[] Analytic`.
  xUnit v3 compares split, interleaved SIMD, and scalar results bit for bit over
  nine lengths including NaN and infinity inputs, while a compact/full RF block
  comparison proves exact retained channels and the omitted analytic output.
  Candidate trace samples reduced split unwrap exclusive time from 1.28% to
  0.26%, RF demodulation inclusive time from 7.02% to 5.43%, and native memmove
  from 1.52% to 1.26%. Five interleaved 40-frame pairs were wall-time neutral at
  5.02/5.03 s; median CPU time fell from 17.73 to 17.28 s and median peak working
  set from 1.47 to 1.26 GiB. Two reversed 204-frame pairs remained within wall
  noise; current quarter peaks were 1.31/1.04/1.34/1.41 and
  1.30/1.08/1.32/1.17 GiB, with 1.41/1.32 GiB maxima and no monotonic growth.
  All four long runs emitted exact luma, chroma, and JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Compact VHS stream blocks now retain eligible float32 SOS chroma as
  `float[]` until RF span assembly, where AVX or the exact scalar fallback
  widens it once into the reusable field buffer. Full/direct RF blocks retain
  the public `double[] Chroma` contract. Standard xUnit v3 coverage compares
  full and compact block values before assembly and full/compact RF spans after
  assembly. Matched 10-frame traces reduced sampled managed allocation from
  2.95 to 2.89 GiB and `Double[]` allocation from 2.75 to 2.60 GiB, while
  `Single[]` rose from 0.03 to 0.11 GiB. Five interleaved 40-frame pairs reduced
  median wall/CPU time from 4.831/16.50 to 4.769/15.75 s (1.3%/4.5%). Two
  reversed 204-frame pairs were wall-time neutral at baseline/current
  19.73/19.83 and 19.87/19.73 s; current peak working sets were 1.46/1.39 GiB.
  All long variants retained exact luma, chroma, and JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- Resampling-loader selection now recognizes the exact no-op case for lowercase
  `.s16` input declared at exactly 40.0 MHz and uses `Int16SampleLoader` instead
  of launching an FFmpeg PCM pass-through. Other extensions, case variants, and
  rates such as 40.000001 MHz retain the prior FFmpeg path. Session/factory
  xUnit v3 assertions lock the boundary. A fresh 40-frame trace contained no
  `FfmpegStreamSampleLoader`, `OpenFfmpegOutput`, or input-pump `Stream.CopyTo`
  frame among its top 300 inclusive methods. Five interleaved 40-frame pairs
  reduced median wall/CPU time from 5.33/17.11 to 4.97/15.94 s (6.8%/6.8%) and
  median peak working set from 1.23 to 1.13 GiB. Two reversed 204-frame pairs
  completed baseline/current in 21.50/20.86 and 21.67/21.54 s; candidate peaks
  were 1.39/1.35 GiB. All variants retained exact luma/chroma/JSON hashes
  `7C732FDB97CA95900ED353ABF1DBD0A37BBE3D8609886E16A7B55CCAE1D5B236`,
  `82F1D3A9E3A3BD73A5AA07A63C930892CBB7125D857725D736C721CCBED18494`,
  and `DDEFFB4DC96F4DAB031BDAF6BA385C1DD6C2EAEE31E53ECD244826C12F21D081`
- VHS RF-envelope preparation now converts four doubles to float32, clears the
  sign bits, and writes the rotated float64 values through AVX while preserving
  the scalar tail and wrap path. A 32K-block isolated median improved from
  57.5 us to 13.3 us (76.9%); 40-frame median time moved from 7.55 s to 7.39 s,
  a 160-frame run moved from 26.95 s to 25.70 s, all three hashes remained exact,
  and quarter private-memory medians stayed bounded at 1.34/1.48/1.50/1.45 GiB
- VHS Rust-style FM unwrap now computes four independent atan approximations
  through AVX/SSE, then commits the phase differences in original sample order;
  non-finite groups and unsupported hardware retain the scalar path. The
  isolated 32K-block median moved from 610.1 us to 130.7 us (78.6%). In five
  interleaved 40-frame full-path pairs, median wall time moved from 7.43 s to
  7.41 s and median CPU time from 27.88 s to 26.36 s (5.5% less CPU), while TBC,
  JSON, and chroma hashes remained exact. A 160-frame run completed in 26.48 s
  with 1.45/1.47/1.40/1.23 GiB quarter private-memory medians and a 1.79 GiB peak
- Python's arbitrary-precision thread values now survive until their v0.4.0
  runtime use: VHS debug plots ignore even enormous positive or negative values,
  CVBS/LD negative values retain the nonzero request with zero demod workers for
  zero-field completion, active VHS negatives report `max_workers must be greater
  than 0`, and unrepresentably large active worker counts report `can't start new
  thread` after creating only the upstream empty log artifact. Differential
  zero-field VHS/CVBS/LD probes match output sets and sizes, and the LD SQLite and
  JSON temporary artifacts are byte-identical
- HiFi non-positive thread counts now retain v0.4.0's zero-worker queue state:
  `0` and `-1` consume their two or one idle input buffers before waiting,
  smaller values wait before reading, and an early EOF prints the finishing
  message but never reports success while preserving the empty audio artifact
- VHS `--cxadc` now emits v0.4.0's exact deprecation warning to stderr and as a
  timestamped `WARNING` record in `.log` before the Sys/RF debug records
- command help now uses the actual executable/script name and mirrors argparse's
  post-dispatch usage shape, so facade help no longer exposes the already-popped
  `vhs`/`cvbs`/`ld` subcommand
- LD `--write-test-ldf` now reports the upstream start/end range, short-read
  location, sample count, and success line after the completion message; the
  zero-field path also attempts the requested 1,100,000-sample lookahead file
- LD `--write-test-ldf` freezes its start offset immediately after rough/precise
  seek and uses the decoder's final offset after recovery skips for its end;
  `--length 0 --seek` still performs the upstream frame probe before exporting
- LD lead-out detection now scopes the two required `0x80EEEE` codes to one
  first/second-field pair, resets that scope even when a new first field has no
  decodable VBI code, preserves the ordered CAV/CLV early-return rules, and only
  stops after processing a paired second field, preventing sparse or later line
  codes from triggering termination across unrelated frames
- native `.wav` dispatch now follows v0.4.0's container-loader path alongside
  `.ldf`, `.flac`, `.vhs`, and `raw.oga`, retaining timed seek/rewind behavior
  and accepting WAV encodings beyond the low-level mono PCM16 helper
- VHS sync-level detection now includes v0.4.0's VBI serration path: decimated
  dual-direction vertical envelopes, line-harmonic power minima, original
  arbitrage and EQ-pulse duration gates, two-measurement moving levels, and
  upstream sanity checks; detected levels are then refined from long VSync
  pulse interiors and surrounding EQ-pulse back porches before falling back to
  the 30-step/5-IRE pulse-count search and finally the legacy level detector;
  `--fallback_vsync` enables the upstream abnormal-long-pulse candidate, while
  405/819-line systems retain the upstream serration bypass
- the v0.4.0 serration default path now preserves the upstream detector
  watermark: reversed sync/blank defaults are used only after a completed
  measurement reports no serration, while an unmeasured detector performs the
  normal first observation. Field-state overrides keep their original
  precedence, and warning text/classification matches the upstream fallback
  branch; the opt-in `current` profile remains isolated from this v0.4.0 rule
- VSync envelope/minima work and harmonic power-ratio search now overlap over
  one shared read-only padded input; candidate arbitration, moving levels, and
  detector state updates remain ordered after both branches finish
- long VSync interiors and surrounding EQ back porches use NumPy-compatible
  float64 pairwise means during serration level refinement, preserving the
  calibrated sync and blank values instead of sequential-sum rounding
- serration half-amplitude splitting uses the upstream Numba float64 fast-math
  reduction order, preserving peak/valley classification at ULP boundaries
- CVBS and LaserDisc pulse recalibration uses NumPy-compatible float64 means,
  preserving the upstream 5-IRE acceptance boundary for long VSync pulses
- sequence decoding now commits each field as soon as field-order planning
  releases it: main/chroma TBC and LD EFM, pre-EFM, PCM, RF-TBC, and AC3
  sidecars stay open and preserve their cross-field state instead of retaining
  every decoded payload until EOF; VITS/3D metadata is calculated before the
  large RF/video/chroma/audio arrays are released, JSON fields stream through
  a temporary fragment, and SQLite rows are inserted incrementally, bounding
  sequence memory to the field-order/previous-field state
- active main/chroma TBC and raw LD PCM/EFM/pre-EFM handles use CPython's
  deny-none sharing on Windows, so a viewer can read them while decoding
  continues; recovery JSON snapshots remain complete, atomically published,
  and readable between field checkpoints
- recovery JSON checkpoints now run on a single background writer like v0.4.0:
  checkpoints are skipped while that writer is busy, each accepted snapshot is
  frozen at its current field boundary, and cleanup always queues and joins the
  final snapshot before SQLite and payload finalization continue
- SQLite capture/PCM rows are created lazily immediately before the first field
  row and committed first like v0.4.0; each accepted field then refreshes and
  commits `number_of_sequential_fields`, so recovery databases never retain the
  previous `0` count, and output-stage failures finalize earlier JSON/DB state
  while preserving the original error
- streaming output handles now open before the first field read like v0.4.0;
  VHS/CVBS `--write_db` creates the SQLite schema before main video and chroma,
  while LD creates main video and enabled PCM/EFM/RF/AC3 sidecars before its
  mandatory database, so startup failures retain exactly the earlier artifacts
  without starting JSON metadata
- output cleanup now publishes JSON and completes SQLite before closing payloads,
  then closes VHS chroma/main video or LD main video/PCM/EFM/RF/AC3 in v0.4.0
  order; first-field main TBC or chroma write failures retain the field already
  committed to JSON/SQLite even though `fields_written` has not advanced
- successful VHS/LD and CVBS completion notices now precede JSON/SQLite and
  payload finalization; LD test-LDF path/range lines are emitted before encoding,
  sample totals before the selected FLAC encoder closes, and the success line
  afterward
- LD streaming output now preserves v0.4.0's write order across failure points:
  pre-EFM/EFM precede JSON/SQLite metadata, main TBC follows metadata, and
  RF_TBC/AC3 plus analog PCM follow main TBC; a field with no analog payload
  records `audioSamples: 0` without failing, and disabled EFM records zero
  T-values even if stale counts are supplied; startup creates analog PCM before
  EFM/pre-EFM and then RF_TBC/AC3, retaining the same earlier empty artifacts
  when a later sidecar cannot be created

### Differential verification

#### VHS verification

- deterministic 32768-sample v0.4.0 block baselines cover all 357 valid
  system/format/speed combinations across PAL, PAL-M, NTSC, MESECAM, 405, 819,
  and NLINHA: all 1,428 `demod`, `demod_05`, `demod_burst`, and `envelope`
  channels are float32 byte-exact, including all 75 narrow internal burst
  references for non-color-under formats. Four additional float64 SHA-256
  gates lock complete PAL QUADRUPLEX/SP and PAL VHD/LP video and burst blocks;
  SciPy SOS section ordering, real-input Hilbert transforms, and NumPy
  complex-magnitude rounding preserve the source bits while those formats
  continue not to emit a chroma sidecar
- thirty independently discoverable deterministic full-field chroma baselines
  cover every explicitly routed PAL/NTSC color-under family: VHS, VHSHQ,
  S-VHS/S-VHS ET, U-matic variants, Betamax/HiFi/SuperBeta, Video8/Hi8, EIAJ,
  VCR/VCR-LP, and Video 2000, plus PAL-M, MESECAM, NLINHA, Betamax AFC, and
  PAL/NTSC Video8 AFC with chroma-audio plus user notches. All 9,150,099 output
  samples match v0.4.0 bit for bit, with staged hashes locking prefilters,
  notches, carrier estimates, heterodyne/phase compensation, final filters,
  deemphasis, comb, and automatic chroma gain
- complete deterministic 313-line PAL VHS burst-phase sequences with track
  detection both disabled and enabled match v0.4.0 bit for bit, including
  every per-line phase/I/Q/magnitude tuple, bottom-of-field lookahead and phase
  reuse, the next-track rotation index, burst detection, and
  odd/even/combined averages
- a two-field real NTSC VHS/FLAC fixture now matches the v0.4.0 checkout byte
  for byte: main TBC
  `60A6409696FD27F2012D9DF40DB97D141BE1F3D6315D3F6D4AD45A88B59FB1FF`,
  chroma TBC
  `D46FC4327DAE2D3389EEF456329EDF642C132D7872379D18BD2DA958521A9AC7`,
  and JSON
  `3A8B067383B6E3F9BCDDB77DC982F4ACC83BB4D9567FDEE161BC16029341737E`;
  NumPy-compatible `hypot`, SciPy linear-derivative ordering, Numba FMA wow
  smoothing, and float32 SOS/comb/ACC selection preserve the boundary bits
- that fixture's 7,271-byte `.log` also matches all 41 v0.4.0 records and raw
  line endings after replacing only the dynamic timestamps; the initial RF
  projection includes `hz_ire`, `ire0`, `track_ire0_offset`, and `vsync_ire`,
  sync-level failure reasons retain their upstream ordering, and VHS sequence
  completion performs the producer's final one-field lookahead before logging
  the completed file frame
- all eight built-in `video_lpf_extra` order/corner combinations now preserve
  SciPy's SOS section construction and complete 32K-bin response bits,
  including odd-order zero/pole padding; SciPy's order-12 high-pass poles and
  NumPy's `linspace` ramp order now make the PAL VHS aggregate RF response
  byte-exact with SHA-256
  `27C68FEE9D6C846C9548E9EA2161BE73AB6504DF39264D583235E94113DB327B`
- a bounded 10-frame real 40 MHz NTSC `BETAMAX_HIFI` capture gate matches
  Python v0.4.0 `--threads 0` exactly for luma, chroma, JSON, stdout,
  timing-normalized stderr, and timestamp-normalized logs. The respective
  artifact hashes are
  `64E5B324447D6FA621E7CEF7FD3DDE84A66546A8FF93C212500415DB308D8ABF`,
  `F5977278A723F391CC65A47179D0B701A0BA954AB8B3F347CEEC247B9CE874FB`,
  and
  `53E658F2B90BDB16B5DBF3C104146EA76F091A7634F144701CFDF3D6C49147A1`.
  The current upstream behavior profile independently matches its upstream
  snapshot for the same six surfaces. This gate covers v0.4.0's empty-HSync
  median-unit fallback, unrounded file-frame status, and the exact SciPy
  order-12 Butterworth poles used by the format's RF high-pass filter
- a 1,000-frame real PAL VHS checkpoint matches Python v0.4.0 `--threads 0`
  exactly under both the port's default 5-worker mode and `--threads 20`:
  luma
  `053C4208578AFC8EC75F7F3C68C34042A365B01FC27F84B206E87D21E8A02FC5`,
  chroma
  `21AED884AF49F3DA6B529D24E575BC10A04F9404D43F8757B24362A0EA723B6D`,
  JSON
  `37288BB3EC5342E4B8AEF559B38317D5C92643161163DF02086ABDB92EC5015F`,
  stdout
  `BF01F848ADB4B9542B7DA2A1A70B67412A81DCC73F9C0EFC1EB156796169649F`,
  all 2,000 `fileLoc`-aligned field records, and all 5,132
  timestamp-normalized log lines; staged field/render diagnostics retain the
  producer/downscale order and suppress only the terminal lookahead render
  diagnostic, matching upstream
- a separate 1,000-frame / 2,000-field real NTSC-J VHS `.ldf` checkpoint begins
  after a large native-container seek and exactly matches Python v0.4.0
  `--threads 0` under the port's serial, default 5-worker, and 20-worker modes:
  luma
  `DFAFC53CD737FAC59F98B25B3E4DC1E89B585C412670E448F5DC0F1AB1291314`,
  chroma
  `BC51CCFDCFD6F1D75A5681F8F24D09D8F9255A2FC8E66DE65F4D00F2F9BB1F1B`,
  JSON
  `488F29B1A5F8699138DB83CCB404CA8A08BFA3A3348E22A9030DFE9A1717E848`,
  stdout
  `B1BCC69E3FFDF247A58C00E5A64E1582CAC2E82E9ADC9AF0B0DB8459F6EAAEE8`,
  all 2,000 ordered `fileLoc` values from `243978240` through `1577932800`,
  and all 3,473 timestamp-normalized log lines with SHA-256
  `7DB59631905D6D9C78A965D93DB6CF76D36B98C99AC34BA39FD63CDAB17EE3A0`;
  wall times were 397.158 s for Python, then 175.531 s, 80.761 s, and
  58.527 s for the port's serial, default, and 20-worker modes respectively
- a fresh follow-up of that NTSC-J 1,000-frame gate used current Python v0.4.0
  `--threads 0` and the AVX pulse-transition candidate at `--threads 20`.
  Wall times were 390.077 s and 57.609 s respectively (6.77x; 85.2% less),
  with exact luma, chroma, JSON, stdout, all 2,000 ordered `fileLoc` values,
  and all 3,413 current timestamp-normalized log lines. The normalized-log
  SHA-256 was
  `AFD6419A7D8474C53F309D16806180541AC8D616E0B733CAC498C9EEE805CEF6`.
  A direct Python rerun and clean merged main reproduced that 3,413-line gate;
  the 3,473-line archive above remains historical and was not changed by the
  AVX candidate. The candidate used 232.172 s CPU (4.03 active cores) and
  peaked at 1.323 GiB working set. Python CPU/memory are omitted because its
  launcher delegates the decode to child processes. A three-run same-binary
  160-frame scalar/AVX A/B at `--threads 20` moved wall medians from
  12.029 s to 11.854 s (1.5%) and CPU medians from 46.984 s to 46.250 s
  (1.6%); all five hashes and `fileLoc` ranges remained exact
- the two-entry exact-shape VSync analysis-workspace candidate preserves the
  existing per-entry 1,048,576-sample retention cap and evicts the
  least-recently-used shape. A matched real PAL 10-frame GC trace reduced
  sampled managed allocation from 1.633 to 1.463 GiB (10.4%), sampled
  `Double[]` allocation from 1,464.83 to 1,295.74 MiB (11.5%), and
  `AnalysisWorkspace` allocation from 205.69 to 34.28 MiB (83.3%). Five
  interleaved 160-frame `--threads 20` pairs moved wall medians from 10.188 to
  10.029 s and mean wall time from 10.217 to 10.030 s; all five pairs were
  0.9-3.7% faster, while peak-working-set medians fell from 1.375 to 0.936 GiB.
  A 400-frame gate moved wall/CPU/peak from
  24.032 s/101.969 s/1.455 GiB to 23.722 s/97.828 s/0.958 GiB, with candidate
  quarter-working-set medians of 0.705/0.752/0.776/0.654 GiB. PAL
  serial/default/20/64-worker runs produced one exact luma, chroma, JSON,
  stdout, normalized-stderr, and normalized-log hash set. The 1,000-frame
  large-seek NTSC-J gate also exactly matched Python v0.4.0 `--threads 0` for
  those six artifacts, all 2,000 ordered `fileLoc` values from `243978240`
  through `1577932800`, and all 52 startup recovery diagnostics
- the fixed-order BA-IIR candidate specializes the common order-3, order-4,
  and order-5 paths without changing coefficient types, per-sample expression
  order, state updates, or buffer ownership; all other shapes retain the
  generic implementation. Isolated medians improved by 1.77-1.88x with
  unchanged managed allocation. Five interleaved real PAL 160-frame
  `--threads 20` pairs moved wall medians from 14.116 to 12.897 s (8.6%) and
  CPU medians from 53.156 to 49.813 s (6.3%); every candidate run was faster,
  and all ten runs produced one exact luma, chroma, JSON, stdout,
  normalized-stderr, and timestamp-normalized-log hash set. Two reversed-order
  400-frame pairs were 7.0-7.7% faster, stayed at or below 1.551 GiB peak
  working set, and matched those six artifacts. Candidate
  serial/default-5/20/64-worker runs were also exact across all six artifacts.
  A fresh 160-frame large-seek gate on the same local NTSC-J RF capture also
  matched all six artifacts between the main baseline at 20 workers and the
  candidate at serial/default-5/20/64 workers. PAL and NTSC-J construct the
  same three specialized filter orders, the independent scalar xUnit oracle
  covers all three paths, all 848 tests pass, and the established 1,000-frame
  NTSC-J gate above remains unchanged
- nonlinear and sub-deemphasis now retain one exact-key, read-only high-pass
  response per `RfDemodulator`. Each cache has one entry keyed by block length
  and the immutable high-pass parameters; a miss replaces that entry under a
  lock, so concurrent first use builds once and arbitrary block shapes cannot
  accumulate.
  On the same private local 40 MHz NTSC `BETAMAX_HIFI` `.lds` capture, five
  interleaved and reversed 160-frame `--threads 20` pairs against baseline
  `846ad28` moved wall medians from 16.294 to 16.220 s (0.5% less) and means
  from 16.603 to 16.257 s (2.1% less), with the candidate winning four pairs.
  CPU medians moved from 116.641 to 114.234 s (2.1% less) and means from
  117.633 to 113.417 s (3.6% less), with all five candidate runs using less
  CPU. Peak-working-set medians moved from 1.868 to 1.753 GiB, but individual
  peaks were noisy. All ten runs produced one exact luma
  `99EB149DFA75CFDEDC25178E323ABBEF2FDA8B25124E0B336BF0FEAC23199BFC`,
  chroma
  `5EED27F942741394B3212CDC5AC43BFAE4FE02A9E7A23CFB248E26059DD9EC9F`,
  JSON
  `C96DA156519FF42D6E6148F32CC5FE774380CAD6D6CAD013C5583530937933A9`,
  stdout
  `25D082E67E56DE130E156602087A0AA90200997E3FA647B7A84E962E46A5BA93`,
  normalized-stderr, and 1,132-line timestamp-normalized-log set. Serial and
  default-worker candidates matched that same six-surface baseline. An opt-in
  `current` 160-frame pair separately matched its profile's six surfaces and
  all 320 `fileLoc` values while CPU time moved from 122.750 to 115.141 s.
  Two 400-frame candidate runs were deterministic for all six surfaces and 800
  `fileLoc` values; the measured run completed in 37.012 s, peaked at
  1.949 GiB, and had quarter working-set medians of
  0.879/1.208/1.266/1.187 GiB
- complex PocketFFT transforms now consume the actual final mixed-radix buffer
  directly instead of copying it once more before the existing sample-by-sample
  `Complex` conversion. Radix and packet order, arithmetic, normalization,
  data types, and worker-local ownership are unchanged. A deterministic
  32,768-point odd-pass test locks both forward and inverse bit hashes. Twelve
  real gates covered v0.4.0 and `current` at one, default-five, and 20 workers;
  six interleaved 160-frame pairs matched luma, chroma, raw JSON, stdout,
  normalized stderr/logs, and every ordered `fileLoc`. In two opposite-order
  1,000-frame pairs, combined process CPU time fell from 1,122.171 to
  1,111.078 s (0.99%) while wall time was effectively unchanged at
  151.782/151.650 s; the eliminated copy's 374.725 ms `Memmove` trace caller
  disappeared and sampled allocation remained effectively unchanged
- radix-8 zero-frequency butterflies now receive precomputed integer
  input/output bases and strides, replacing repeated `InputIndex` and
  `OutputIndex` arithmetic without changing the twiddled loop or any
  floating-point expression. Existing 64-point and 32,768-point bit-hash
  tests remain exact. Twelve v0.4.0/current one/default-five/20-worker real
  gates and six order-reversed 160-frame pairs matched luma, chroma, raw JSON,
  stdout, normalized stderr/logs, and every ordered `fileLoc`; paired CPU
  medians fell 3.53% while wall medians were neutral. Two opposite-order
  1,000-frame pairs also matched all 2,000 `fileLoc` values and the applicable
  output/log surfaces. Combined process CPU time fell from 1,056.06 to
  1,017.89 s (3.61%) while wall time moved from 138.962 to 138.308 s (0.47%);
  allocation remained neutral and post-startup 100-frame intervals stayed
  between 6.607 and 6.794 s without progressive growth
- float32 SOS forward/backward filtering now stores steady-state and scaled
  initial conditions in flat spans, stack-backed through 32 sections, and
  reuses the scaled span for the backward pass. Coefficients, conversion
  points, float expressions, sample-major section order, reversal order, and
  ownership are unchanged. One-, two-, four-, and generic-section bit hashes
  remain exact, while a warm focused benchmark reduced allocation from about
  240 to 72 bytes per call. Twelve v0.4.0/current one/default-five/20-worker
  real gates and six order-reversed 160-frame pairs matched all seven
  compatibility surfaces. Two opposite-order 1,000-frame pairs matched all
  2,000 ordered `fileLoc` values and applicable artifact/log surfaces;
  combined counter allocation fell 0.54%, combined CPU was effectively
  unchanged, wall time was throughput-neutral, and post-startup 100-frame
  intervals stayed between 6.877 and 7.121 s without progressive growth
- float32 SOS coefficient conversion now writes into a bounded stack-backed
  span through 32 sections, with a heap fallback above that boundary. Casts,
  float expressions, filtering order, and ownership are unchanged. Existing
  bit hashes and a new 33-section fallback case remain exact; warm focused
  allocation fell from about 72 to zero bytes per call. Twelve
  v0.4.0/current one/default-five/20-worker gates and six interleaved 160-frame
  pairs matched all seven compatibility surfaces. Two opposite-order
  1,000-frame pairs matched every applicable artifact/log surface and all
  2,000 ordered `fileLoc` values. The baseline's 2.538 MiB across 25 sampled
  `FloatSosSection[]` events disappeared; whole-pipeline counters and timing
  remained noisy/neutral, and post-startup intervals showed no progressive
  slowdown
- mixed-radix PocketFFT packet transforms now write results back into their
  existing worker-local `Complex32` packet spans. The unchanged plan copies
  input into thread-static `Value[]`, executes the same roots, twiddles,
  arithmetic, ordering, and normalization, then writes back without allocating
  a result array. Existing SciPy and ownership hashes remain exact; warm
  large-multipass allocation fell below 64 KiB. Eight reversed microbenchmark
  pairs reduced median allocation by 99.35%, while isolated timing was neutral.
  Twelve v0.4.0/current one/default-five/20-worker gates, six interleaved
  160-frame pairs, matched traces, and two opposite-order 1,000-frame pairs
  matched every applicable artifact/log surface and ordered `fileLoc`.
  Long-pair wall time fell 5.22%, counter allocation 9.17%, GC pause 45.49%,
  and Gen0 collections 79.5%; post-startup intervals stayed between 6.500 and
  6.860 s without progressive slowdown
- complex PocketFFT plans now return whichever worker-local `Value[]` contains
  the final radix pass instead of copying that buffer back into the input
  workspace before the existing `Complex32` writeback. Radices, twiddles,
  arithmetic order, data types, normalization, ownership, and workspace bounds
  are unchanged. All 53 focused SciPy/ownership/large-transform xUnit v3 cases
  passed both normally and with hardware intrinsics disabled. Four interleaved
  160-frame Exact/current 20-worker pairs, 24 v0.4.0/current
  serial/default/20-worker Exact and IPP-fast gates, and a reordered 30-run
  current worker matrix matched luma, chroma, raw JSON, stdout, normalized
  stderr/logs, and every ordered `fileLoc`. Two opposite-order 1,000-frame
  Exact/current 20-worker pairs matched all 2,000-field surfaces while combined
  wall time fell from 79.767 to 78.634 s (1.42%), combined process CPU time fell
  from 650.047 to 629.078 s (3.23%), and peak working set stayed within
  387.8-393.7 MiB without progressive growth. The isolated 239,580-point
  microbenchmark was scheduling-noisy and is therefore treated as
  throughput-neutral rather than independent speed evidence
- compact complex VHS demodulation now reuses the leased worker's exact-length
  `RawEnvelope` for the non-escaping raw FM result and `Real` for the optional
  diff-demod repair result. Retained diagnostic arrays remain independently
  owned, and data types, expressions, SIMD order, FFT behavior, repair order,
  workspace-pool cap, and ordered state/output commit are unchanged. Focused
  xUnit v3 tests compare repair output with an independently reconstructed
  allocating oracle and verify retained arrays bit for bit after repeated
  leases. Six short v0.4.0/current serial/default-five/20-worker gates, eight
  current/20-worker 500-frame runs, four current/20-worker 1,000-frame runs,
  and four 500-frame runs for each longer v0.4.0/default/high-worker
  combination matched all applicable artifact/log surfaces and every ordered
  `fileLoc`; the refreshed five-path matrix passed 60/60 compatibility gates.
  Two opposite-order 1,000-frame counter pairs reduced allocation from
  111.461 to 88.022 GiB (21.03%) and GC pause from 0.994 to 0.791 s (20.43%)
  while instrumented wall time remained neutral/noisy. A 3,000-frame
  candidate run completed its first/middle/final thirds in
  72.00/69.11/68.50 s with non-monotonic working-set-quarter medians of
  721.87/1,304.73/601.61/864.18 MiB, supporting bounded memory and no
  progressive slowdown. A self-contained validation `decode.exe` built from
  the same production code had SHA-256
  `333D051E361FE425EA893EE819129BB1CFC9249CF77E29746C94252F263D19D0`;
  a 100-frame strict gate against the measured candidate executable matched
  luma, chroma, JSON, stdout, normalized stderr/logs, and ordered `fileLoc`
- one-frame non-default NTSC VHS fixtures are also byte-exact for
  `--sharpness 20`, `--fm_audio_notch 10`, and the combined
  `--high_boost 1.3 --sharpness 20 --nld --sd` path; the stateful sharpness
  overlap is cached by RF block number so field retries and overlapping reads
  do not advance its leading-edge filter state twice
- the same fixture is byte-exact for `--notch 2.5 --notch_q 20`, `--y_comb 2`,
  `--no_comb`, `--disable_burst_hsync`, `--disable_phase_correction`, and both
  `--wow_interpolation_method quadratic` and `cubic`; y-comb retains NumPy's
  float32 ufunc boundaries, while the spline modes reproduce SciPy's knot
  construction, banded LU coefficients, de Boor evaluation, and full field
  lookahead
- the second non-default matrix is byte-exact for `--dctp`,
  `--skip_hsync_refine`, `--track_phase 1`,
  `--wow_level_adjust_smoothing 500`, `--dod_t_abs 5000`, `--noDOD`,
  `--ire0_adjust backporch`, and `--cafc`; the CAFC outputs are luma
  `07C32163B703C1EDD3F6FE6AA4F7BEF17A589175E16646FA5DC50D98E9851040`,
  chroma
  `75A63071BB180445FE159539618B9A6846866783DCF391B57A7AFCEF97C4B8FD`,
  and JSON
  `3A8B067383B6E3F9BCDDB77DC982F4ACC83BB4D9567FDEE161BC16029341737E`;
  this includes NumPy `rfftfreq` ordering, dynamic SciPy-compatible SOS
  coefficients, upstream's delayed AFC carrier used for burst locking,
  float32 roll/mean/subtract behavior, and Numba's four-sample output-cast
  boundary behavior
- the third NTSC VHS matrix is byte-exact for `--ct`, `--nodd`, `--clamp`,
  `--NTSCJ`, `-L`, `--ck`, `--skip_chroma`, `--drh`,
  `--level_detect_divisor`, `--fallback_vsync`, `--use_saved_levels`,
  `--export_raw_tbc`, `-D`, `--dod_h`, both HSYNC IRE-adjust combinations,
  both field-order controls, `--relaxed_line0`, `--debug`, the flag-only
  `--y_comb` and `--fm_audio_notch` defaults, and `--params_file`; raw TBC VITS
  measurements use the pre-quantization float32 payload, and unknown parameter
  file keys retain upstream's ignored-key behavior
- `--orc` produces byte-exact `.tbcy`, `.tbcc`, and JSON artifacts, while
  `--write_db` produces the byte-exact 69,632-byte v0.4.0 SQLite database
  `1E227CFBE8BD4CC62D04472F532995510469BC3D9F16DADF20B09A16A1314FF4`,
  including per-field commit sequencing, schema text, and SQLite header values

#### CVBS verification

- a deterministic two-field 40 MHz PAL CVBS capture is byte-exact for TBC
  `55D7A354F16DF188294B6F45D6047BF8FA35D07BAC559C420190DEDE1E2B5DC9`
  and JSON
  `71AA2B324AEE3D605BA64968C306BEE4E53E51D28AD8F058E4FBF3AA319A6E7F`;
  normalized logs also match the upstream 7-to-2 phase-sequence warning and
  frame status, while PAL vblank bad-line repair, pre-offset burst medians, and
  line-offset sync confidence reproduce the field internals that generate them
- the CVBS CLI preserves v0.4.0's constructor behavior: PAL and NTSC start, while
  accepted parser values PAL-M, MESECAM, 405, 819, and NLINHA fail with the
  upstream `Unknown video system!` tuple; their core parameter/filter baselines
  remain covered without exposing behavior the release executable did not have
- CVBS `--chroma_trap` preserves v0.4.0's
  `ChromaSepClass.__init__()` missing-`logger` failure, exits with status 1, and
  leaves only the empty `.log` created before construction
- on a deterministic varying-level PAL CVBS fixture, `--clamp_agc` now
  reproduces v0.4.0 byte for byte across all 710,510 TBC samples; the TBC and
  JSON SHA-256 hashes are respectively
  `96149002C71C87735AE9D609DCC5693F60A12AD361A09D2F26DCB3CBF9FAF624`
  and `783A0DAC238A72433523659AC73C6A2D11357684631071A0A8DEE206E323EBDC`,
  while phase, burst, VITS, location metadata, AGC statistics, and normalized
  logs also match
- fixed-gain CVBS with `--clamp_agc --agc_set_gain 1.25` now uses NumPy's
  float64 pairwise standard-deviation reduction for VITS metadata; TBC and JSON
  are byte-exact with respective SHA-256 hashes
  `6EDE21D03EF83CEB25231E57A79921023DD146B802BE081C2AA07F59E2DD302C`
  and `8139B8B89EB9516ACD0CA6B2502214A5DF0B2598527B8A76B132E6174BBBD60B`
- zero-field CVBS runs additionally preserve the
  `Unable to find any sync pulses, skipping one second` log entry alongside the
  shared LD/VHS/CVBS zero-field artifacts described above
- on the same varying-level fixture, default non-clamped CVBS with `--threads 0`
  now reproduces v0.4.0's synchronous speculative-field timing: each requested
  field is rendered with the next decoded field's `ire0`/`hz_ire`, the producer
  lookahead is not written past `--length`, all 710,510 TBC samples and the
  complete JSON are byte-exact with respective SHA-256 hashes
  `EA2060F1C50E450ECD68E41719F55060733BF1E0CF26DF1F784EF61E3513EF51`
  and `783A0DAC238A72433523659AC73C6A2D11357684631071A0A8DEE206E323EBDC`,
  and normalized logs match in order and content
- PAL CVBS `--start_fileloc` rough seeks now preserve v0.4.0's initial
  non-first-field drop, direct local-vblank line-zero anchor, previous-field
  projection, equal-distance pulse priority, and speculative `fields_written`
  numbering; at sample 768000 the TBC and JSON are byte-exact with respective
  SHA-256 hashes
  `A8F4B43D282FAE92DE2535AEF94215B23292AAA6A10643C553630EE633B3F66B`
  and `52688B18FC14F2BAA031A16C9BAA566B7BE8C089E62480BA8AABEFEFF841CF4E`,
  while normalized warnings and frame status also match
- worker-thread CVBS now reproduces v0.4.0's shared `ire0`/`hz_ire` timing as
  well: the next field starts before current-field resampling, the first
  producer handoff preserves Python's resampler warm-up window, later fields
  snapshot whichever shared levels are visible after resampling, and unused
  lookahead completes without being written past `--length`; two- and
  four-field runs are byte-exact for TBC and complete JSON, with the two-field
  TBC hash
  `995ACC39AE430A5B279D4E52750F8899C69B3B292A08E71BA5B6D507C298001A`
  and the same JSON hash
  `783A0DAC238A72433523659AC73C6A2D11357684631071A0A8DEE206E323EBDC`,
  while normalized logs also match in order and content
- multi-frame PAL CVBS now projects line zero from the exact final line of the
  previous valid field, matching v0.4.0's `prevfield` state instead of
  accumulating first-HSYNC approximation error; serial and worker four-field,
  serial six-field, `--skip_hsync_refine`, and combined AGC/notch/sharpness/wow
  runs are byte-exact, with default four-field TBC, JSON, and SQLite SHA-256
  hashes `9230E3BC7AECF8921A9AF1C6D2B045D73CC6768D5E01D2DBC70C0E6D4CDB5FCF`,
  `9138992DC2262BB0D1C8F01A21A0689B7FE003D0ABBCDD9F75681286B5731F45`,
  and `BEFE6A50C4962EC355698F91B59AAB999252619C300BCC9BB42D1C543EC57C33`
- PAL CVBS `--start_fileloc 900000` now rejects the partial leading field
  without committing its sync history, emits the exact upstream missing-data
  diagnostic, and resumes with byte-exact TBC, JSON, SQLite, and normalized
  logs; their hashes are
  `E18F221C706DE0460CF3FB4904C4129E9B591B28F8368857A3576968EFCC711A`,
  `8E49196977ABC45ACF283096E0CF6818BA66BC85411EBE1EDCDD9AF8D2604737`,
  and `2E5EFF842103DD2741AB6DC5796CBD04AA1C2A5EDCE7DAAD29D09F2D25643D56`
- a PAL CVBS valid-field/gap/valid-field sequence now discards v0.4.0's
  `prevfield` context after the missing-data recovery, retains CVBS float64
  demod precision for burst levels, renders a serial pending field with levels
  published by the failed lookahead, and reproduces the phase warning,
  `Skipped field`, filler fields, and frame-status ordering; serial and worker
  TBC hashes are respectively
  `0EAAFAE79BDD6B527F19C44C22D89B47307F14207191BF56E32FA9D844E81BFD`
  and `036186D8E0C4D8529452FC7DA7931BE40442D8BF24F79C1A34A08045A8F2E6F4`,
  their JSON hashes are
  `D6745F35F2A897328ABDB33352C39491049307181E33BB674D6F26545582A4B3`
  and `77BF4525761F33E080C9A77B987E4492CFB014858037ACB79B311D2D8310FE8C`,
  and both normalized logs match in order and content
- when the same PAL CVBS sequence contains a long region with no sync pulses,
  decoding after existing output now emits the v0.4.0 first-HSYNC and
  `skipping one field` diagnostics, advances by 200 nominal lines, and resumes
  at the later valid fields; serial and worker TBC hashes are respectively
  `AFD2CEE7A1904ACD7204DD06B7FC0B4D60842D80E7520CE7F1F191E04556EA9A`
  and `0A79CAE640BE95E70EC94222109FDA3052F434F5D7F394DF14FD89C5B205C93B`,
  their JSON hashes are
  `657E299D6C473FDEB8A5524BDEAB7442F8D56432948094713DFE0273F91F5F15`
  and `68E1CF7CE8FCE4E35560B7C90243E4EA672BFCDEBB697EB5C5EA0E9A577AC278`,
  and all 19 normalized log entries match in both modes

#### LaserDisc verification

- a deterministic one-frame 40 MHz PAL LD RF fixture now exercises the full
  pilot/burst/vblank, bad-line repair, eight-field phase, dropout, VITS,
  TBC/JSON/SQLite, and frame-status path; PAL pilot repair recomputes the final
  derivative-error mask like v0.4.0, restoring exact `syncConf` values 90/100
  and the exact second-field dropout coordinates; all 710,510 main TBC samples,
  the complete JSON, and SQLite now match v0.4.0 byte for byte with respective
  SHA-256 hashes
  `CEB246557CCEE237A1743D7D6D6CB456F8B9C434C2E32162BB53013B9BBE9E2B`,
  `36C054543634092C86DC1F1D21CDCBD88586A617E3D9872A86429C7258E179AE`,
  and `1BDF01C859AC0459BD7C1FB870E617B59BA002089A996A2C2160D27A5EA87550`,
  while normalized logs match in order and content
- on the same PAL fixture, default EFM and analog audio plus `--preEFM` now
  produce six byte-exact artifacts: main TBC
  `CEB246557CCEE237A1743D7D6D6CB456F8B9C434C2E32162BB53013B9BBE9E2B`,
  EFM
  `C339CC79B347DAAAB3AE91A96BEBA10E219CA88EB88A29FBAABA34AE9615BC28`,
  pre-EFM
  `4C6D6FA834D00E6F5252E56F00103CF88A15B9E6F1C8DF9817D298A12444FC43`,
  PCM
  `EF7D695A7C64035C468E2B7920463EBE5F8D96FE95CD899CB6886F1D42EFBE66`,
  JSON
  `7843C72518D0579736D070AB61B906C8B07B78ADCEC1F5930A82FE96D64EFF93`,
  and SQLite
  `F4F32D79CDEEBF99150C4D25FE4DE86D628C1677947DC3A3E17D78ED8A5519A6`
- PAL LD `--start_fileloc 768000` rough seeks now preserve v0.4.0's dropped
  initial second field, direct local and next-vblank anchors, previous-field
  end-line projection, speculative `fields_written` numbering, and pre-metadata
  AGC confidence. With analog audio and EFM disabled, TBC, JSON, and SQLite are
  byte-exact with respective SHA-256 hashes
  `73EF90BC04EB585ACA2448D276992FD94BCF3F1E98137E202D82D6CE9761249D`,
  `AEEFE8AB9874B5BE76740F34D6E60B0A27B7D8723674FD85B7FDD7D58E11CBEC`,
  and `450143AAB21235F964342ED1A4A799659927935821E6BB2670F7F9704CF033EE`;
  normalized logs also match the field-zero auto-level warning and frame status
- `--verboseVITS` on that PAL LD fixture retains the byte-exact main TBC and
  reproduces v0.4.0's centered burst RMS, including the exact second-field
  `palVITSBurst50Level` value `4.159`; the same centered calculation is used for
  NTSC `ntscLine19Burst0IRE`. Release 4.0's PAL verbose JSON dumper itself raises
  on NumPy `float32` metrics, so the differential used an analysis-only scalar
  adapter to expose the intended metric values while this port emits valid JSON
- a deterministic one-frame 40 MHz NTSC LD cadence fixture now follows
  v0.4.0's three-way local/next/previous line-zero median and its integer
  nominal-line-length burst timing, including the 16-sample zero-crossing scan
  limit and stop-on-miss behavior; field phases `3`/`4`, sync confidence,
  dropout coordinates, verbose VITS values, and the absence of a phase-sequence
  warning match upstream. All 478,660 main TBC samples, the complete JSON, and
  SQLite match v0.4.0 byte for byte with respective SHA-256 hashes
  `DF8E6DAA683029BADBA311083A88F3F65BCF29B2F0F2F3269A53B62EFE33922D`,
  `93B7123DE4322001E086961310EC9B1FDCB30DD173DD69A8224F615FFD7E7E4A`,
  and `B78F02B5CEA3577FCEEEA43C72CED2634968CFAD2D13DE18169C6384C2429A15`,
  while normalized logs match in order and content
- a one-frame real NTSC LD/LDF fixture with default EFM and analog audio also
  matches v0.4.0 byte for byte: main TBC
  `7F19286F84D563D58983C50326CE16433ED9DA90459ADA658532EB38A5AF686A`,
  JSON
  `BC03B954C7A031B0FD1CF93622DA2CA1AB1B17DF26B0D8B88D305123F7B4E95E`,
  EFM
  `666F71DB7CA1A6BE4B7181F83549E957AA78A5BCFD1B4BDB0E149908F55E4EEA`,
  and PCM
  `2E5CB3BFBD008213846433BAC078D07B1C5D79195965FBB3A4BB4C62EC152D41`

### Managed AVX2 Hilbert real-spectrum scaling

The VHS/LD analytic-signal spectrum pass now scales four finite
double-precision complex values per AVX2 iteration. The two component-wise
multiplies use no FMA or reduction. A group containing any non-finite complex
component or real multiplier executes the original `Complex * double`
expression for all four values; scalar tails and hosts without AVX2 use that
same expression. Fifteen focused xUnit v3 cases compare exact bits across
production-sized and exceptional inputs, reject unequal lengths, verify warm
zero-allocation reuse, and pass with native AVX2, AVX2 disabled, and all
hardware intrinsics disabled.

On one fixed private local 40 MHz PAL VHS `.ldf` fixture, two opposite-order
1,000-frame Exact `current --threads 20` pairs produced one luma, chroma, raw
JSON, stdout, timing-normalized stderr, timestamp-normalized log, and ordered
`fileLoc` hash set. The pairs split one win each. Combined wall time moved from
83.678 to 83.419 seconds (0.31%, 1.0031x throughput) and combined process CPU
time from 661.375 to 660.375 seconds (0.15%), so end-to-end throughput is
classified as neutral. Candidate peak working set remained bounded at or below
393.6 MiB without progressive growth or OOM; resident-memory reduction is not
claimed.

Twenty-four baseline/candidate gates covered Exact and IPP-fast, v0.4.0 and
`current`, at explicit zero, omitted/default-five, and 20 workers. Three final
real-input intrinsic gates matched native AVX2 with both disabled modes. All
seven artifact/log surfaces matched across candidate, baseline, and worker
counts. Forty-five candidate matrix runs refreshed Exact v0.4.0, Exact
`current`, and IPP-fast `current` at default, 1, 5, 10, and 20 workers in three
reordered passes and produced one deterministic hash set per profile/backend
combination. The unaffected IPP-fast v0.4.0 measurements were retained. The
single-file executable was built from candidate commit `3740bf1`, based on
merged main `8409b1f`, and had SHA-256
`0F119B82507E8ACB5FF0CF8EE4C407436671828B1981CC9FCDC824B2F34ACD19`.

### Remaining compatibility work

These are bounded parity and verification gaps, not unimplemented top-level
decode commands.

#### Input and containers

- remaining rare container codec/timestamp edge cases outside the verified PCM
  WAV, IMA ADPCM WAV, native FLAC, Ogg/FLAC LDF, AAC, MP3, ALAC, Vorbis, and
  float WAV paths

#### HiFi

- remaining HiFi real-capture end-to-end output baselines; the command runner,
  Windows live preview, and GNU Radio path are wired

#### LaserDisc

- remaining real-capture PAL LD and AC3 end-to-end fixtures and verbose VITS
  edge cases beyond the deterministic PAL calibration

#### VHS and CVBS

- remaining non-default VHS/CVBS vblank edge cases, real-capture chroma
  track-phase transitions, and uncommon cross-option parity
- remaining rare real-capture first-HSYNC/vblank edge cases and complete
  upstream JSON/SQLite field metadata

#### Cross-cutting output parity

- remaining upstream TBC field-writer integration and bit-compat edge handling
- bit-compatible `.tbc`, `_chroma.tbc`, `.tbc.json`, `.log`, analog/AC3 audio,
  and optional test `.ldf` outputs across the remaining formats, options, and
  real-capture edge cases

## Build and test

```powershell
dotnet build VHSDecodeDotNet.slnx
dotnet test --solution VHSDecodeDotNet.slnx --no-build
```

The current formal solution build completes with zero warnings and errors, and
the xUnit v3 project exposes 1,615 independently discoverable tests
to `dotnet test` and Visual Studio Test Explorer. On the
same Windows machine and fixtures, Release wall-clock measurements for one
frame were 2.346 s versus 7.193 s for NTSC VHS and 1.651 s versus 5.865 s for
NTSC LD (this port versus the v0.4.0 Python virtual environment); all output
hashes listed above remained identical.

### Managed AVX/AVX2 radix-11 PocketFFT butterflies

The managed float32 radix-11 pass evaluates four contiguous frequency indices
with AVX and, for the final stage, four independent packets with AVX2 gather.
Every lane retains scalar coefficient, add/subtract, twiddle, and conversion
order. Non-finite or conservatively overflow-prone groups, scalar tails, and
hosts without the required ISA execute the original scalar path. No FMA,
reduction, reassociation, shared state, or sample-sized allocation was added;
unsafe code is limited to pinned packet gather/store.

All 61 mixed-radix tests pass with normal intrinsics, AVX2 disabled, AVX
disabled, and all hardware intrinsics disabled. A dedicated scalar-reference
test covers lengths 55, 121, and 363 in both directions with signed zero,
subnormal, minimum-normal, maximum-finite, infinity, and distinct NaN payloads.
Two independent 10-pair length-363 kernel processes retained exact output bits
and moved the median-of-medians from 103.415 to 34.925 ms (66.23% lower).

Three opposite-order 1,000-frame Exact `current --threads 20` pairs against
main `dbc617e` matched exit status, field count, luma, chroma, raw JSON, stdout,
normalized stderr/logs, and ordered `fileLoc`. The candidate won 3/3; mean wall
time moved from 37.328 to 36.734 seconds (1.59% lower, 1.016x throughput), CPU
time from 295.823 to 293.208 seconds (0.88% lower), and average active cores
from 7.925 to 7.982. A separate 2,000-frame run completed 4,000 fields with
4,000 unique `fileLoc` values. Peak/final working set was 647.43/604.34 MiB,
the three section means were 590.37/598.75/601.05 MiB, and the post-20% slope
was -24.81 MiB/min, with no progressive growth or OOM.

The refreshed same-batch 90-run public matrix uses candidate commit `2d4b2e9`
and a self-contained binary with SHA-256
`259BCD77F395D723181260C58569B1FE0C5170DF5EA89D904469ECA63A51E60D`.
All 60 .NET runs and all 15 Python PR341 runs were deterministic within each
profile/mode. Python v0.4.0 again produced 15 distinct luma, chroma, JSON, and
normalized-log hash sets, so the strict oracle remains `g4315520 --threads 0`.

### Managed AVX radix-3 PocketFFT butterflies

The managed float32 radix-3 pass processes four independent complex indices per
`Vector256<float>` while preserving the scalar expression and twiddle order in
each lane. Non-finite or conservatively overflow-prone packets, tails, and
AVX-disabled hosts execute the original scalar indices. There is no FMA,
reduction, reassociation, shared scratch state, allocation, or cross-transform
state. Optimized JIT disassembly contains separate `vmulps`, `vaddps`, and
`vsubps` instructions and no FMA.

All 60 mixed-radix tests pass with normal intrinsics, AVX disabled, and all
hardware intrinsics disabled. A dedicated scalar-reference test checks lengths
33, 726, and 990, AVX-safe signed-zero/subnormal/minimum-normal patterns, and
fallback maximum-finite/infinity/distinct-NaN patterns in forward and backward
directions. Three opposite-order 1,000-frame Exact `current --threads 20` pairs
matched exit status, field count, luma, chroma, raw JSON, stdout, normalized
stderr/logs, and ordered `fileLoc`. Mean wall time moved from 37.288 to 36.909
seconds (1.02% lower), CPU from 301.984 to 292.766 seconds (3.05% lower), and
average active cores from 8.10 to 7.93. Pair wall directions were -0.79%, +0.21%,
and -2.46%; memory remained bounded. Three `--threads 0` pairs matched the same
surfaces and moved mean wall time from 41.030 to 40.219 seconds. v0.4.0 and
IPP-fast do not enter this managed current-profile FFT path.

### Managed AVX radix-5 PocketFFT butterflies

The managed float32 radix-5 pass evaluates four independent complex indices in
one `Vector256<float>` while retaining each scalar lane's expression and twiddle
order. Packets with non-finite values or magnitudes above a conservative
overflow bound execute the four original scalar indices. Tails and AVX-disabled
hosts also retain scalar execution; the vector path introduces no FMA,
reduction, reassociation, allocation, shared scratch, or cross-transform state.

All 59 mixed-radix tests pass with normal intrinsics, AVX disabled, and all
hardware intrinsics disabled. A direct length-55 scalar-reference test separately
covers AVX-safe signed zero, subnormal, minimum-normal, and signed-one patterns,
plus scalar-fallback maximum finite, infinity, and distinct NaN payloads in
forward and backward transforms. The double radix-8 path now also preflights a
plan-specific safe magnitude and falls back for extreme/non-finite inputs. Its
four storage/overlap tests pass in the same three intrinsic modes. JIT
disassembly of the radix-5 storage butterfly contained four `vmulps`, four
`vaddps`, one `vsubps`, and no FMA instruction.

Two opposite-order 1,000-frame Exact `current --threads 20` pairs matched exit
status, field count, luma, chroma, raw JSON, stdout, normalized stderr/logs, and
ordered `fileLoc`. Mean wall time moved from 38.483 to 37.800 seconds (1.78%
lower), CPU time was effectively flat at 308.664 versus 308.188 seconds, average
active cores moved from 8.02 to 8.15, and average peak working set moved from
361.6 to 353.1 MiB. The same-batch 90-run public matrix covers Python v0.4.0,
Python PR341, Exact v0.4.0/current, and IPP-fast v0.4.0/current at default, 1, 5,
10, and 20 workers. All 60 .NET and 15 Python PR341 runs were deterministic
within profile/mode; Python v0.4.0 again produced 15 distinct luma, chroma,
JSON, and normalized-log hash sets, so the strict oracle remains
`g4315520 --threads 0`.

### Prior managed AVX radix-8 PocketFFT butterflies

The managed float32 PocketFFT radix-8 pass processes four independent complex
indices with `Vector256<float>` while retaining each scalar lane's add,
subtract, multiply, rotate, and twiddle order. The implementation does not use
FMA, reductions, reassociation, shared scratch state, or new allocations; tails
and AVX-disabled hosts retain the scalar loop.

All 58 mixed-radix tests passed with normal intrinsics, AVX disabled, and all
hardware intrinsics disabled. A frozen 3,840-value scalar-oracle test covers
signed zero, minimum subnormal and normal values, signed one third, and signed
one in both forward and backward transforms.

Two opposite-order 1,000-frame Exact `current --threads 20` pairs matched luma,
chroma, raw JSON, stdout, normalized stderr/logs, and ordered `fileLoc`. Combined
mean wall time moved from 36.800 to 36.149 seconds (1.77% lower), and CPU time
from 308.508 to 298.828 seconds (3.14% lower). The 30-run current matrix was
deterministic across the same seven surfaces at default, 1, 5, 10, and 20
workers for Exact and IPP-fast. Opposite-order zero- and one-worker gates were
output-exact. Paired serial CPU time was effectively flat, but wall timing was
inconclusive, so no serial speedup is claimed. Memory remained bounded without
OOM.

### AVX current chroma ACC segment scaling

The `current` VHS automatic chroma gain segment now scales four independent
samples with managed AVX while preserving the scalar gain recurrence, float32
conversion points, multiply order, and non-finite fallback. AVX-disabled hosts
run the original scalar expressions. The path introduces no FMA, reduction,
new array, pooled-buffer lifetime, or cross-field state change.

All 15 focused xUnit v3 tests passed with normal intrinsics, AVX disabled, and
all hardware intrinsics disabled. Bit-pattern coverage includes vector tails,
signed zero, subnormals, maximum finite values, infinities, and distinct NaN
payloads. JIT inspection confirmed scalar gain additions, AVX conversion and
multiply instructions, and no FMA instruction.

Five interleaved 1,000-frame Exact `current --threads 20` pairs across two
independent sessions favored the candidate in four pairs. Session wall medians
improved by 0.97% and 0.57%; the first session reduced CPU time by 1.24%, while
the second had a noisy 2.20% CPU increase and therefore supports no Exact CPU
efficiency claim. Two IPP-fast pairs reduced wall time by 1.63% and CPU time by
3.44%. Every paired run matched exit status, luma, chroma, raw JSON, stdout,
normalized stderr/logs, and ordered `fileLoc`. Additional Exact and IPP-fast
gates covered one worker, explicit zero, default five, and 20 workers. Baseline
and candidate memory peaks remained inside the existing roughly 715 MiB
observed process window with no progressive growth or OOM.

### Fused Exact VHS analytic-spectrum traversal

The Exact VHS analytic path now applies its RF video filter, MTF filter, and
real Hilbert scale in one ordered traversal instead of three. Binary64 FMA
expressions, rounding points, and stage order are unchanged. Non-finite pairs
retain the scalar sequence, and aliased spans fall back to the original
three-pass implementation.

Twelve alternating 1,048,576-element pairs reduced the warmed kernel median
from 4.280 to 2.976 ms (1.438x), with bit-identical output and zero steady-state
allocation. Four 400-frame pairs reduced end-to-end median wall time from 16.50
to 16.33 seconds. One profile-matched 1,000-frame Exact `--threads 20` A/B pair
per profile measured `current` at 38.198 versus 37.951 seconds and v0.4.0 at
48.146 versus 47.135 seconds. These are single-pair observations, not sustained
throughput claims. First/final-third working-set medians remained bounded with
small variation for both candidate runs.

Every A/B matched luma, chroma, raw JSON, stdout, normalized stderr/log, and
ordered `fileLoc`. A further 12-run matrix covered both Exact profiles and
`--threads 0`, default-five, `1`, `5`, `10`, and `20`; two fully scalar runs
matched normal `--threads 1` artifacts. The refreshed 90-run six-path batch
kept one hash per captured surface for all 60 .NET runs, while Python v0.4.0
again produced 15 artifact hash sets in 15 runs. The strict oracle therefore
remains Python v0.4.0 `g4315520 --threads 0`.

### Bounded libsndfile RF input blocks

The compact parallel raw-FLAC RF path now returns exact 32K input arrays to a
loader-owned pool capped at 48 entries (about 12 MiB). Sequential libsndfile
decode, public/diagnostic reads, arithmetic, and native PCM16 conversion remain
unchanged; fallback results are copied before entering loader-owned storage.

On one private local PAL VHS RF capture, a 100-frame trace reduced sampled
allocation from 3,561,003,024 to 986,114,768 bytes (72.31%) with exact luma,
chroma, raw JSON, normalized logs, and ordered `fileLoc`. Two opposite-order
1,000-frame `current`/Exact/20-worker pairs reduced combined allocation from
43.96 to 16.63 GiB (62.18%), GC pause from 0.380 to 0.253 seconds (33.46%), and
Gen2 collections from 151 to 40. Combined wall time changed by only -0.28%, so
throughput is classified as neutral. Candidate working set stayed below
772 MiB, and steady 100-frame intervals remained near 7.0 seconds without OOM
or progressive slowdown. Twelve v0.4.0/current and 0/default/20-worker gates
matched luma, chroma, raw JSON, stdout, normalized stderr/log, and ordered
`fileLoc` across baseline, candidate, and worker counts.

### Deterministic parallel current VHS sync quantiles

For Exact `current` VHS fields of at least 524,288 samples, sync-level quantile
selection uses at most four worker-local slabs and fixed-order integer
reductions. Its current 11+11+10-bit staging resolves the same final 32-bit
sortable prefix as the previous 16+16-bit form. Exceptional-value fallback,
source-order candidate collection, Quickselect, floating-point expressions,
and cross-field state remain serial and unchanged. Maximum private histogram
storage is 16 KiB per worker, or 64 KiB at the detector's four-worker cap, and
is cleared before reuse; product concurrency remains bounded by the existing
field-worker scheduler. One-worker and smaller-field calls retain the prior
serial path. IPP-fast deliberately retains the previous dense route after the
compact form failed its performance gate there.

Three focused tests exercise serial/parallel bit identity while reusing dirty
one-/two-bucket workspaces, exceptional values at every worker boundary,
ignored poison values beyond the active backing-array length, and warm
caller-thread allocation. The zero-warning Release build and all 1,382 xUnit
v3 tests passed under native, AVX2-disabled, and all-intrinsics-disabled
execution; separate local logs retain each test summary.
Twelve real-RF gates covered Exact v0.4.0/current at explicit zero workers,
omitted/default workers, and 20 workers. Luma, chroma, raw JSON, stdout,
normalized stderr/log, every ordered `fileLoc`, and cross-thread determinism
matched the pre-change build.

On one private local PAL VHS RF capture, a short one-worker gate was neutral;
four default-five 160-frame pairs split two wins each and changed medians from
24.987 to 25.080 seconds, also neutral. Four 10-worker pairs moved medians from
20.029 to 19.766 seconds (1.31%) with three candidate wins. Six 20-worker
pairs all favored the candidate and reduced medians from 18.622 to 17.739
seconds (4.74%; 4.97% more throughput). A sampled trace showed the former
serial selector work split into the two worker-local histogram loops while
final selection remained serial.

Two opposite-order 1,000-frame/2,000-field pairs matched luma, chroma, raw
JSON, normalized stderr/log, and every ordered `fileLoc`. Mean wall time fell
from 78.559 to 76.495 seconds (2.63%; 2.70% more throughput). Separate thread
gates also matched stdout and cross-thread determinism. Combined allocation
moved from 16.570 to 16.661 GiB and GC pause from 0.247 to 0.259 seconds, so
neither is claimed as an improvement. The maximum once-per-second candidate
working-set sample was 779.98 MiB, Gen2 collections moved from 42 to 40, and
both runs completed without progressive sampled growth or OOM.

The compact-staging follow-up passed 25 focused detector tests. In eight fixed
production-size paired probe batches, its median fell from 0.966511 to 0.891624
seconds with checksum `000000002704317B` unchanged. Two opposite-order
1,000-frame Exact `current --threads 20` pairs matched luma, chroma, raw JSON,
ordered `fileLoc`, stdout, normalized stderr, and normalized logs while combined
wall time fell from 82.260 to 80.387 seconds (2.28%, 1.0233x throughput) and CPU
time fell from 644.594 to 640.391 seconds (0.65%). Working-set samples remained
bounded without progressive growth or OOM. The final strict candidate gate
comprised 44 baseline/candidate runs, and all 1,382 tests again passed under
native, AVX2-disabled, and all-intrinsics-disabled execution.

### Split-input VHS Rust phase-difference AVX

The internal caller-buffer real/imaginary VHS Rust FM path processes eight
finite float32 lanes per AVX block while preserving the existing conversion
points, polynomial multiply/add order, floor-based tau wrapping, frequency
scaling, and float-to-double output. A block containing any non-finite lane
uses the scalar fallback, and four-lane/scalar tails remain in place. The
interleaved `Complex` path stays four-wide because its eight-lane candidate
regressed Exact `current --threads 20` wall time by 6.83% despite lower CPU
time. JIT disassembly of the adopted path contained separate multiply and add
instructions and no FMA.

Two opposite-order 1,000-frame IPP-fast `current --threads 20` pairs reduced
combined wall time from 71.280 to 70.645 seconds (0.89%, 1.0090x throughput),
CPU time from 416.906 to 415.891 seconds (0.24%), and allocation from 1.326 to
1.319 GiB. Maximum sampled working set was 383.5 MiB versus 384.6 MiB on main,
with no progressive first-to-final-third growth. Twenty-four Exact/IPP-fast
real-RF gates covered v0.4.0/current at zero, default-five, and 20 workers;
every captured luma, chroma, raw JSON, stdout, normalized stderr/log, and
ordered `fileLoc` surface matched. Thirteen focused tests passed with native
hardware, AVX2 disabled, and all hardware intrinsics disabled; the complete
1,385-test suite and zero-warning Release build passed.

### Decoder-owned PAL chroma upconversion

The Exact `current` PAL decoder now applies heterodyne upconversion directly to
its exclusive resampled chroma field. Public read-only calls keep allocating an
independent output. The internal path validates every heterodyne table and all
normalized NumPy-style line ranges before writing, accepts only non-overlapping
sorted ranges or one legal tail-to-head wrap, and falls back before mutation
for unsupported layouts. Multiplication, `(double)(float)` conversion, gap
zeroing, subsequent filters/comb/gain, and cross-field state are unchanged.

Focused xUnit v3 tests cover bit-exact sorted, gapped, and real PAL wrapped
layouts; untouched-input fallback on duplicate ranges; and a production-sized
complete PAL field with less than 256 KiB of warm caller-thread allocation.
All 1,236 tests passed under native, AVX2-disabled, and all-intrinsics-disabled
execution. Twelve v0.4.0/current and zero/default/20-worker real-RF gates
matched luma, chroma, raw JSON, stdout, normalized stderr/log, ordered
`fileLoc`, and cross-thread determinism.

On one private local PAL VHS RF sample, an 80-frame allocation trace reduced
sampled object bytes from 872,958,736 to 415,617,272 (52.39%) and sampled
allocation amount from 2,065,610,264 to 1,606,599,696 (22.22%). The baseline's
235,891,312-byte `UpconvertChroma` and 221,894,168-byte field-copy allocation
stacks disappeared. Six balanced 80-frame/20-worker pairs split four candidate
wins and two losses, with mean wall time moving from 11.942 to 11.776 seconds;
short throughput is classified as near-neutral.

One matched 1,000-frame/2,000-field counter pair reduced managed allocation
from 8.254 to 3.009 GiB (63.54%), GC pause from 0.134 to 0.113 seconds (15.63%),
Gen2 collections from 20 to 2, and maximum sampled working set from 773.29 to
439.86 MiB (43.12%). Candidate first/last-quarter working-set medians were
405.84/406.51 MiB without progressive growth or OOM. Wall time moved from
74.130 to 73.217 seconds (1.23%; 1.25% more throughput), retained as a scoped
single-pair observation rather than a general speed claim. Every checked
artifact/log surface and all 2,000 ordered `fileLoc` values remained exact.

### IPP-fast worker-local float32 SOS

The opt-in IPP-fast VHS path now runs the long chroma-burst SOS cascade through
worker-local native IPP single-precision biquad contexts. The pool snapshots
normalized coefficients, reconstructs the existing float32 steady-state
initial conditions in the same expression order, resets both forward passes
explicitly, and retains at most 12 idle contexts. Exact never constructs or
calls the new ABI v1.2 (`0x00010002`) entry points.

Native smoke coverage and standard xUnit v3 tests validate the six-float ABI
row, scalar numerical agreement, split/in-place/reset/state behavior, parallel
determinism, disposal, and a four-context retention bound. The full Release
suite passed all 1,295 tests. Six 40-frame Exact main/candidate pairs covered
v0.4.0 and `current` at one, default-five, and 20 workers; luma, chroma, raw
JSON, stdout, normalized stderr/log, and all ordered `fileLoc` values matched
byte for byte. Candidate IPP-fast v0.4.0 and `current` also produced one luma,
chroma, raw-JSON, stdout, and ordered-`fileLoc` hash at zero, default, and 20
workers. Sampled peak working set stayed bounded at 281.2-707.4 MiB.

Three interleaved 200-frame `current --dsp-backend ipp-fast --threads 20`
pairs moved median wall time from 9.740 to 9.480 seconds (2.67% lower, 1.027x
throughput) and process CPU time from 52.160 to 48.590 seconds (6.84% lower).
The refreshed 40-frame public matrix used three runs for each of the 10
IPP-fast profile/worker cells. The current 20-worker median was 2.433 seconds,
7.559x faster than profile-matched Python PR341 on that fixed window.

This route intentionally inherits IPP-fast's numerically-close contract.
Against main on the 200-frame window, 0.172492% of luma samples and 12.995980%
of chroma samples differed. Mean absolute errors were 0.031664 and 0.154614;
RMS errors were 11.216850 and 1.817706. One field changed its dropout decision,
producing the luma maximum difference of 26,666 and the only raw-JSON property
difference; field count, `seqNo`, stdout, normalized stderr, and every ordered
`fileLoc` remained equal. This is not an Exact compatibility claim.

### Vectorized native PCM16 ingest

The native libsndfile RF loader now converts PCM16 input to `double` eight
samples at a time on AVX2 systems, with the original scalar conversion retained
for vector tails and non-AVX2 hosts. Signed 16-bit integers are exactly
representable as `double`; the implementation adds no scaling, FMA, reduction,
sample reordering, or extra long-lived buffer. A standard xUnit v3 test checks
all 65,536 PCM16 values and every vector tail. All 31 loader tests pass under
native, AVX2-disabled, and all-intrinsics-disabled execution. The zero-warning
Release build and all 1,299 tests passed.

Twelve short Exact baseline/candidate gates covered v0.4.0 and `current` at
zero, default-five, and 20 workers. Luma, chroma, raw JSON, stdout,
timing-normalized stderr, timestamp-normalized logs, every ordered `fileLoc`,
and cross-thread determinism matched. Three additional fixed 100-frame
IPP-fast/current 20-worker pairs matched the same surfaces. Their
decoder-reported baseline times were 5.02/5.00/5.01 seconds and candidate times
were 4.91/5.22/4.96 seconds. The two candidate wins, one loss, and 5.01-to-5.03
second arithmetic-mean change classify end-to-end throughput as near-neutral.
The isolated conversion median moved from 72.241 to 44.311 ms (38.66% lower,
1.630x throughput). The refreshed 60-run public matrix was
deterministic within each profile/backend; its IPP-fast/current 20-worker cell
was 2.378 seconds, 7.735x faster than the profile-matched Python PR341
measurement on the fixed private window.

### AVX current VHS sync boxcar

The raw benchmark run directories are retained locally because they include
the private fixture path. The measurements in this section are reported local
evidence, not an independently reproducible public benchmark corpus.

The `current` VHS nine-tap sync boxcar evaluates four adjacent output samples
per AVX vector. Every lane retains the scalar kernel's ascending nine
multiplications and additions; no FMA, reassociation, worker-cap change,
allocation, or retained buffer was introduced. Vector tails and non-AVX hosts
continue through the original scalar loop. A standard xUnit v3 test compares
the production output bits with an independent scalar reference at lengths 9,
10, and 10,003 for two, three, and four workers. The same test covers NaN
payloads, infinities, subnormals, minimum normals, and signed zero. CI reruns
all 25 focused sync tests in a separate process with
`DOTNET_EnableHWIntrinsic=0` to exercise the scalar fallback.

Five alternating fixed 40-frame `ipp-fast + current --threads 20` pairs moved
median wall time from 2.452 to 2.359 seconds (3.81% lower, 1.040x throughput)
and median process CPU time from 12.063 to 11.031 seconds (8.55% lower). The
candidate won four pairs and lost one; median sampled peak working set remained
effectively flat at 356.4 versus 355.6 MiB. A final 200-frame pair moved wall
time from 8.904 to 8.777 seconds (1.43% lower) and CPU time from 47.219 to
44.891 seconds (4.93% lower), with both peak working sets at 363.8 MiB.

All paired runs matched exit status, field count, luma, chroma, raw JSON,
stdout, timing-normalized stderr, timestamp-normalized logs, and ordered
`fileLoc`. Thirty Release matrix runs refreshed Exact `current` and IPP-fast
`current` at default, 1, 5, 10, and 20 workers with three repetitions per cell;
each backend produced one luma, chroma, JSON, stdout, normalized stderr/log,
and ordered-`fileLoc` hash set. The Release solution built with zero warnings
or errors, and all 1,319 xUnit v3 tests passed.

### Current chroma-burst fitter preparation fusion

The `current` chroma-burst fitter now prepares cosine, sine, residual, and
Jacobian values in one ascending-index pass, accumulates its four sequential
sums in that same original order, and omits the temporary theta and sine
buffers. It
does not change data types, per-sample expressions, the pinned dot reduction,
solver order, worker boundaries, or decoder state transitions, and it adds no
FMA or reassociation.

Nine alternating 100,000-call process runs moved the complete-`Fit` median
from 1,625.603 to 1,489.642 ms (8.36%, 1.091x throughput) with one checksum and an
unchanged 2,080-byte allocation count. Three interleaved 1,000-frame Exact
`current --threads 20` pairs on the same private local 40 MHz PAL VHS sample
numerically favored the candidate: mean wall time moved from 39.572 to 39.416
seconds (0.39%). The 95% paired-difference interval of -0.011 to 0.322 seconds
includes zero, and mean process CPU time increased 1.24%; end-to-end
throughput is therefore classified as neutral, without a CPU-efficiency
claim. Sampled working set remained
below the established 741 MiB bound, without a resident-memory reduction
claim.

All six paired long runs and one final-source confirmation run matched luma,
chroma, raw JSON, stdout, normalized stderr/log, and all 2,000 ordered
`fileLoc` values. Twelve additional gates covered Exact
v0.4.0/current at zero, default-five, and 20 workers, with exact baseline,
candidate, and cross-thread surfaces. The three pinned fitter tests passed
with native instructions and with AVX disabled. The full Release suite
completed with 1,397 passes and four IPP-runtime-dependent skips.

### Real-capture LaserDisc Exact and IPP complex FFT

A 70,913,336,872-byte NTSC LaserDisc RF capture was used to replace the prior
fixture-only LD confidence boundary. Its FLAC stream contains 2,687,500,288
mono PCM16 samples at the 40,000-Hz container convention for 40 MS/s RF and
reports embedded PCM MD5 `F48ADE2E10178110FDB555FB827A2B78`. Python v0.4.0
commit `g4315520 --threads 0` remained the strict oracle.

The Exact investigation found four real-file boundaries that synthetic blocks
had not exposed:

- libsndfile 1.2.2 reported successful random seeks but returned samples from
  the wrong location once the FLAC stream exceeded `Int32.MaxValue` samples;
  such large raw-FLAC captures now use the bit-exact FFmpeg loader;
- Python's LD `DemodCache` captures the current MTF response for a four-field
  speculative block range, retaining those responses across gentle MTF updates
  until a retry flush; the streaming decoder now models that bounded schedule
  without retaining four fields of decoded payload;
- LD AGC wow adjustment uses fixed `rf.linelen`, not a pulse-derived per-field
  mean line length; and
- `File Frame` status uses the unrounded read location, avoiding a one-frame
  logging error at values such as `1807.99` that serialize as `diskLoc: 1808.0`.

Three five-frame windows beginning at requested `start_fileloc` values
240,000,000, 1,200,000,000, and 2,200,000,000 were decoded independently by
Python Exact, .NET Exact, and .NET IPP-fast. The first window included video,
EFM, and analog audio; the other two isolated video while covering middle and
late random seeks. TBC, JSON, SQLite, ordered `fileLoc`, VBI, field phase,
normalized logs, and every enabled audio artifact matched byte for byte. The
full-path first-window hashes were:

| Artifact | SHA-256 |
| --- | --- |
| `.tbc` | `DB0AEBDE2E3984D930488060921A8EC3207F1329CD9D0BE95D8486721FA269CB` |
| `.efm` | `6CC42B0295F77EBF92A6CF7EA2B59BBD61317FE104F72B6CF9CEE091E47E4120` |
| `.pcm` | `55231F00BA69980AFA0B585F8B51848B5B4205686345B7F683F70BF4990463D7` |
| `.tbc.json` | `E4641E46EA422FE5382C1A1641F62446D97EE7B3C0A813481112E6B90F6D558D` |
| `.tbc.db` | `9AA32BDB3567D25C3DDBB828F7ADE0B5594F0080916ADB350CB35646DB70C34A` |

The native bridge ABI is now v1.3 (`0x00010003`) and exposes reusable
power-of-two double-precision C2C FFT contexts with unnormalized forward and
1/N inverse transforms. LD video, EFM, and analog-audio full-complex FFT stages
route through bounded per-length IPP context pools; Exact does not construct or
call them. Native smoke tests cover out-of-place and in-place round trips, and
managed tests cover numerical agreement, deterministic reuse, parallel callers,
multiple lengths, disposal, and the 32-idle-context bound.

Two balanced 100-frame, full-path, `--threads 20` Exact/IPP run pairs produced
one TBC, EFM, PCM, JSON, SQLite, and normalized-log hash set across all four
runs. Exact wall times were 17.127/17.387 seconds and IPP times were
15.895/16.495 seconds: the two-run arithmetic mean fell 6.15%, with 6.56% more
throughput. Mean process CPU time fell from 79.227 to 52.047 seconds (34.31%).
This is a short, two-pair observation, not a universal performance claim. A
separate 500-frame/1,000-field IPP run completed in 51.670 seconds with all
sequential fields and audio artifacts, 1,079 MiB maximum sampled working set,
and no OOM or progressive slowdown; it is a bounded run, not an unlimited
duration guarantee.

The isolated Release solution built with zero warnings or errors, the native
static-link smoke test passed on IPP 2026.0 AVX2, and all 1,349 xUnit v3 tests
passed. Despite byte identity on this capture, `ipp-fast` retains its
numerically-close contract because other RF content can cross floating-point
decision thresholds.

`ffmpeg` and `ffprobe` must be available on `PATH` for RF container inputs
outside the narrowly gated direct 40 kHz mono PCM16 raw-FLAC route. That direct
libsndfile route is additionally limited to at most `Int32.MaxValue` samples;
larger raw-FLAC captures use FFmpeg to preserve exact random access. Default
HiFi FLAC output and LD `--write-test-ldf` still use bundled libsndfile. HiFi
`.wav` and recognized raw input paths do not require either FFmpeg tool.

### Seekable low-accuracy colour preview

VHS and LaserDisc now provide an opt-in loopback HLS/fMP4 preview server that
accepts only the RF input path and suppresses TBC, chroma-TBC, JSON, SQLite,
EFM, audio, and decoder-log output. Each two-second window now requests the full
continuous timeline frame count, derives low-cost colour with a 4fSC
one-dimensional demodulator whose PAL V-switch follows the measured burst on
neighbouring lines, and applies lightweight paired-line/same-field
dropout concealment. The muted browser player starts automatically and keeps
two future windows requested as lookahead. Startup separately reports the
initialized DSP backend, decoder worker count, and separate in-place window-ID
and per-window plus aggregate generation-FPS lines. This is a navigation contract, not a substitute
for the export chroma comb or a multi-frame dropout-repair pass.

An earlier pre-deinterlacing Release/Exact/CRF-31 validation used one private
40 MHz PAL VHS raw-FLAC capture and one private 40 MHz NTSC LaserDisc raw-FLAC
capture. Both retained visible colour. Those historical files used the former
top-field-first 25/30000/1001 fps encoder path and are not evidence for the
current progressive output contract.

A final 2026-08-16 local Release/IPP-fast/CRF-31 validation used one private
21,389,175,871-byte PAL VHS 40 MHz raw-FLAC `.ldf` capture with 20 decoder
workers; its filename is intentionally not published. Startup selected
`NVENC + CUDA YADIF x2` on an RTX 4070. FFprobe
reported H.264 Main level 3.1, limited-range YUV420P, progressive 768x576/50
fps, BT.470BG primaries/matrix, and BT.709 transfer. Window 5 began at the
expected global PTS of 10.000000 seconds; FFprobe counted 100 frames and
framemd5 found 100 unique hashes. Warm uncached sequential windows completed
HTTP delivery in 2.241-2.321 seconds, with a 2.274-second median (21.99 source
frames/s). Two uncached windows requested concurrently completed in 3.090
seconds total (32.36 aggregate source frames/s). These measurements include RF
decode, CUDA upload/deinterlacing, NVENC, fMP4 packaging, and HTTP delivery.

A subsequent optimization pass froze that pre-pass Release build, then ran four
balanced interleaved A/B rounds on the same capture and machine. Each process
warmed window 79, measured window 80 alone, and then measured windows 81/82
concurrently. Stopping the sink as soon as the requested full-motion frames were
assembled, replacing per-pixel colour range rescans with scaled-integer prefix
sums, and specializing the separate-chroma luma loop reduced mean single-window
HTTP wall time from 2.277 to 1.972 seconds (13.37% less wall time, 15.44% more
throughput). Mean parent-process CPU time was unchanged at 12.621 seconds. Mean
two-window wall time fell from 2.463 to 2.190 seconds (11.09%, 12.48% more
throughput), while parent-process CPU time fell from 23.664 to 21.684 seconds
(8.37%). PAL window 82 retained the same 993,062-byte media fragment and SHA-256
`2692B7C083B3526225E86D3FA8613421BD587AA52A9CB40E40B3A04F315CD806`;
FFmpeg framemd5 reported 100 frames and zero differing lines, with first PTS
164.000000 seconds. A real NTSC LaserDisc preview at window 5 likewise retained
the same 10,991-byte fragment and SHA-256
`EB3BBAD3BF5199763DA83887898C7AFFE68CDF950AEC87A49E9990412DCC2CF2`;
its 120 framemd5 lines matched and first PTS remained 10.010000 seconds.

The standard-VHS preview path now adds one further automatic optimization for
declared 40 MSPS input: a fixed 31-tap half-band anti-alias FIR maps source
coordinates to an internal 20 MSPS RF stream before the decoder hot path. The
preview route still needs no extra option and now behaves as if the public
`--decode-at-20msps` switch were forced. Native 20 MSPS VHS input remains native.
Complete IPP-fast and CUDA-fast VHS decode can opt into the same rate explicitly,
while Exact, S-VHS, every other tape format, and LaserDisc retain their previous
sample-rate and loader behavior. Unit coverage locks DC gain,
the 5.78 MHz VHS passband, rejection of a 15 MHz alias component, source-position
mapping, raw/packed-loader selection, `start_fileloc` time conversion, format
and backend gating, source-coordinate metadata, and both public option spellings.

The initial same-machine 2026-08-16 half-rate A/B froze the preceding 40 MSPS preview build
at SHA-256
`BBEF8B513ED68E4EB6E868E5F2B3DCB53457E70D5517914DD734D34F5A29DAB8`.
Three balanced fresh-process window-40 pairs on the same private PAL VHS
capture reduced mean end-to-end HTTP wall time from 2.19 to 2.06 seconds
(5.92% less, 6.30% more source-frame throughput) and mean parent-process CPU
time from 14.29 to 11.79 seconds (17.46% less). Every run within each variant
reproduced one media-fragment hash.

The retained loader-buffer reuse subpass then reduced the four-window candidate
mean from 6.66 to 6.50 seconds (2.40%) and parent-process CPU time from 38.17
to 35.20 seconds (7.78%); mean peak working set fell from 1,467.50 to 995.30
MiB (32.18%). Its window-40 media SHA-256 remained exactly
`D711387CC73D3675F39819A15246FBB00B75C2EE248E3A284BB92F9E8DB1F445`.
The final two balanced five-window process pairs over windows 0/40/80/160/300
reduced mean total wall time from 12.155 to 9.539 seconds (21.52%, 27.43% more
throughput), parent-process CPU time from 66.289 to 47.391 seconds (28.51%), and
mean peak working set from 1,706.29 to 1,407.09 MiB (17.54%). These
process-memory readings include runtime GC and the server's retained media cache
and therefore describe these runs, not a universal peak-memory guarantee.

Against the frozen 40 MSPS preview output, windows 20/40/80 measured all-plane
SSIM 0.975058/0.967491/0.959524 and average PSNR
39.268701/38.422357/33.980897 dB. All produced 100 progressive PAL frames with
stable colour and motion in manual inspection. A matched two-frame normal
IPP-fast decode retained byte-identical luma TBC, chroma TBC, and JSON; its logs
also matched after timestamp normalization. The complete .NET 11 Preview 7
suite executed 1,512 cases: 1,510 passed and the two unavailable AMF device
cases skipped; test discovery listed 1,500 cases.

A separate 10 MSPS feasibility experiment was rejected. The retained VHS RF
parameters extend to 5.78-5.91 MHz, above a 10 MSPS stream's 5 MHz Nyquist
limit. A preview-only prototype clipped those filters and the resampling
passband to 4.75 MHz; it ran at 30.62 source frames/s, essentially no faster
than the unmodified 12 MSPS trial at 30.83, while falling to all-plane SSIM
0.933773 and 22.475608 dB luma PSNR and showing visible horizontal tearing and
ghosting. None of the 10 MSPS clipping code is retained. Real-capture evidence
for this rate reduction is PAL VHS only; NTSC and routing boundaries are covered
by automated contracts but are not claimed as a real-NTSC-VHS certification.

An isolated two-segment/four-second prototype decoded adjacent windows in one
session. Against two independent concurrent windows, its two-run mean
parent-process CPU time was 21.54% lower (19.008 versus 24.227 seconds), but wall
time was 11.25% higher (3.299 versus 2.966 seconds) and a requested first segment
would wait for the whole batch. It was therefore not enabled on the interactive
seek path. These short local measurements establish the tested capture and
machine only; they are not universal throughput or power claims.

The same capture exposed a pre-existing PAL preview defect at window 82: the
former field-parity heuristic selected the wrong V-switch on every other source
frame, visibly alternating red/teal content with yellow/blue. The replacement
classifies the switch from current and neighbouring +/-1/2-line burst vectors.
Across the 100 encoded frames, mean adjacent `signalstats` hue movement fell
from 16.681 to 0.364 degrees and the maximum from 35.254 to 1.439 degrees;
mean U/V differences fell from 3.628/2.394 to 1.020/0.827. Matched uncached
windows 80-82 took 7.99 seconds before and 7.92 seconds after, while their
combined fMP4 media size fell from 3,555,968 to 3,231,639 bytes. This is one
local PAL capture and is not a universal colour-accuracy certification.

The local backend matrix also produced compliant PAL 50p and NTSC
60000/1001p fMP4 through NVENC, QSV advanced VPP, and libx264 CPU fallback;
AMF was skipped because no AMD runtime/device was installed. In the in-app
Chromium player, muted autoplay advanced beyond 20 seconds while buffering
grew to 24 seconds. A seek to 180 seconds continued to 184.71 seconds with a
180-188 second buffered range, readyState 4, and no recorded browser error. No
decoder output artifacts were created beside the source.

### Direct segmented VHS envelope analysis

For requests of 20 or more workers, staged VHS payload materialization now
keeps the retained decoder blocks as the envelope source instead of first
copying the complete RF envelope into the span workspace. The exact mean keeps
the existing 128-sample recursive split, eight-lane float32 leaf reduction,
conversion points, and addition order. Dropout detection keeps source index
order, thresholds, hysteresis, merge distance, minimum length, and final range
order. Lower worker counts retain the previous contiguous path, and explicit
full materialization remains available to existing callers. A shared atomic
idle/ordinary/staged state prevents ordinary cache operations and staged
acquisition from entering together. Ordinary reads and explicit invalidation
are rejected until the staged lease is disposed, so cache eviction cannot return
referenced pooled block arrays prematurely.

The high-worker xUnit test crosses block boundaries, proves that payload
assembly leaves the destination envelope deferred, compares mean bits and
several dropout windows against the contiguous implementation, then verifies
the eventual full materialization. It also verifies cache-mutating operations
are rejected while the lease is active and resume after disposal. A blocking
loader regression starts an ordinary read first, proves staged acquisition is
rejected, and holds maximum loader concurrency at one. A separate
test fixes the prior path at one
worker below the gate. All 1,425 standard xUnit v3 tests passed. The 13
reduction and 34 block-cache tests also passed with all .NET hardware
intrinsics disabled.

Two opposite-order 1,000-frame Exact `current --threads 20` pairs each produced
2,000 ordered fields. Exit status, luma, chroma, raw JSON, stdout, normalized
stderr/log, and ordered `fileLoc` matched. Median wall time moved from 43.001 to
42.880 seconds (0.28% lower), CPU time from 342.50 to 324.50 seconds (5.26%
lower), and peak working set from 753.0 to 721.2 MiB. Two 160-frame v0.4.0
pairs moved median wall time from 10.893 to 10.670 seconds (2.05% lower), CPU
time from 78.44 to 77.49 seconds, and peak working set from 795.1 to 752.9 MiB.

Read-only local review found the cache-ownership race before publication. Four
opposite-order 1,000-frame pre/post-gate pairs matched all nine compatibility
surfaces. Baseline/candidate wall medians were 39.770/39.932 seconds; paired
changes were +0.94%, +1.15%, -1.04%, and -0.03%, splitting two wins each.
Median CPU time moved from 320.23 to 314.67 seconds (1.74% lower), and median
peak working set from 405.25 to 399.84 MiB. The final atomic gate is classified
as performance-neutral. The final CRLF-normalized 103,562,852-byte executable
has SHA-256 `17A2A5306BD2DA34B92D5FF19ECA68D91B7B9BE450A37A09E6A628AB5CFD455D`.

Four separately packaged 160-frame Exact `current` pairs split two wins each.
Their baseline/candidate wall medians were 7.691/7.909 seconds and CPU medians
were 67.50/68.02 seconds, with contradictory pair directions. That short-window
result is classified as inconclusive, not a speedup or regression. The final
90-run overview matrix started from zero with one candidate binary and three
complete measurements per cell. All 60 .NET runs and all 15 Python PR341 runs
were deterministic within each profile; Python v0.4.0 again produced 15
different luma, chroma, JSON, and normalized-log hash sets in 15 runs. The
strict oracle therefore remains Python v0.4.0 `g4315520 --threads 0`.

### Direct-output managed double PocketFFT

The double-precision managed complex FFT plan now chooses caller output or one
worker-local scratch buffer as its initial source from pass parity, so the final
pass lands directly in caller output. The former final full-array copy and second
retained `Value[]` buffer are removed. Factorization, twiddles, radix order,
normalization, data type, and floating-point expression order are unchanged.
Complex overlap preserves memmove-equivalent behavior; overlapping real input
uses a guarded two-buffer fallback until all input has been consumed.

Three xUnit v3 tests freeze power-of-two forward/inverse/real hashes, repeated
small transforms after large scratch growth, and exact plus shifted overlap. A
special-value path-consistency case compares signed zero, subnormal, maximum
finite, infinity, and distinct NaN payloads bit for bit across repeated,
caller-output, and in-place storage paths; the real case also crosses the guarded
two-buffer overlap fallback. It is intentionally not a machine-specific absolute
special-value oracle. The class passes on native hardware, with AVX disabled, and
with all .NET hardware intrinsics disabled.

Four final 160-frame Exact `current` 5-worker pairs matched exit status, field
count, luma, chroma, raw JSON, stdout, normalized stderr/log, and every ordered
`fileLoc`. The candidate won three pairs; median wall time moved from 20.72 to
20.36 seconds (1.73% lower), CPU time from 84.20 to 83.51 seconds (0.83% lower),
and median peak working set from 370.5 to 364.2 MiB. Two order-reversed
1,000-frame `current --threads 20` pairs on the normal production path moved
median wall time from 41.10 to 40.12 seconds (2.38% lower), CPU time 2.33% lower,
and peak working set about 23 MiB lower. All nine compatibility surfaces matched.

The refreshed 90-run public matrix uses the same private local PAL VHS `.ldf`
fixture without publishing its filename. All 60 .NET runs and all 15 Python
PR341 runs were deterministic within their profile/mode. Python v0.4.0 produced
15 distinct luma, chroma, JSON, and normalized-log hash sets, so the strict
oracle remains `g4315520 --threads 0`.

### Ordered AVX TBC sinc accumulation

Commit `8a37251` keeps the existing AVX/FMA weight and product expressions,
float32 products, double accumulation, casts, and left-to-right 16-tap addition
order. It emits the fixed additions through scalar SSE2 intrinsics with every
new tap as the left operand, matching the baseline NaN-payload order, and
suppresses redundant clearing of the fully overwritten stack buffer; scalar
and boundary paths are unchanged.

Three interleaved 1,000-frame Exact `current --threads 20` pairs matched exit
status, field count, luma, chroma, raw JSON, stdout, normalized stderr/logs, and
ordered `fileLoc`. The candidate won 3/3; mean wall time moved from 35.242 to
35.179 seconds (0.18% lower), while mean CPU moved from 281.84 to 286.22 seconds
(1.55% higher) and mean active cores from 8.00 to 8.14. A 24-run
gate covered Exact/IPP-fast, v0.4.0/`current`, and serial/default/20-worker modes.
Four real-RF intrinsic variants and 34 focused TBC tests under normal, no-AVX,
and fully scalar execution were exact. Distinct positive/negative NaN payloads,
infinities, and signed zero also matched the saved main binary bit for bit. The
full xUnit v3 suite reported 1,429
passes and four expected local IPP-runtime skips.

A separate 2,000-frame counter gate completed 4,000 fields exactly and moved
wall time from 68.724 to 68.473 seconds (0.37% lower). Candidate working set was
353.1 MiB median and 359.6 MiB maximum, with 352.0/357.2 MiB first/final-third
medians. Nine post-startup 200-frame intervals stayed within 6.446-6.699 seconds,
showing no progressive throughput decay or OOM trend.

### Managed AVX Super-Gaussian spectrum mask

The managed Exact chroma final filter applies its Super-Gaussian spectrum mask
to four `Complex32` values at a time on AVX hardware. Components are widened
from float to double before preserving the original lane-local multiply,
subtract/add, and double-to-float conversion points. The loop contains no FMA,
horizontal reduction, or reassociation. It checks both double results before
storing a vector; a NaN or infinity returns that vector and the remaining tail
to the original no-inline scalar JIT shape. Unaligned spans, scalar tails, and
the IPP implementation retain their prior behavior.

Eight alternating process-level kernel pairs each applied a 178,201-point mask
2,000 times. All 16 runs produced SHA-256
`71D268BFA031E0E6321CD5E3067D340DF5CF3338326947539F171D9B2C42ECF3`.
Scalar/AVX wall-time medians were 1,210.850/167.083 ms, an 86.20% reduction and
7.247x throughput gain; median CPU time fell 86.18%. Release disassembly used
`vmulpd`, `vsubpd`, and `vaddpd` without fused multiply-add. Focused xUnit v3
coverage includes 539 finite combinations, every vector-tail length, unaligned
slices with sentinels, and the complete 12-by-12-by-12 exceptional-value cross.
Default JIT, `TieredCompilation=0`, forced AVX-off, and fully disabled hardware
intrinsics matched the corresponding saved-main scalar behavior.

Six interleaved 1,000-frame Exact `current --threads 20` release-binary pairs
matched exit status, luma, chroma, raw JSON, stdout, normalized stderr/logs, and
all 2,000 ordered `fileLoc` values. The candidate won five pairs; the remaining
pair was 0.03% slower. Independent wall-time medians moved from 35.879 to
35.608 seconds (0.76%, 1.008x), CPU time from 298.148 to 295.141 seconds
(1.01%), and effective cores from 8.18 to 8.38 (2.43%). Median peak working set
moved from 352.5 to 345.9 MiB and private bytes from 364.8 to 357.9 MiB.

The final candidate based on main `1b97a24` passed 12 Exact and 12 IPP-fast
profile/thread release gates plus native, AVX-disabled, and all-intrinsics-off
Exact gates. All seven artifact/log surfaces and ordered `fileLoc` matched.
The accepted 60-run public matrix performed three complete runs for every
backend/profile/thread cell and retained one hash set per cell. A prior batch
was discarded when unrelated high-CPU processes appeared; each accepted run
required a low external-CPU sample before launch. All 1,448 xUnit v3 tests
passed. The final 103,591,012-byte single-file executable has SHA-256
`CFC47ADC6BF8B1EA5999EFC24D959AB3F85C4D67F2060CC87E304BFC80C4740C`.

### .NET 11 Preview 7 toolchain and release-path gate

The 2026-08-15 toolchain refresh uses SDK
`11.0.100-preview.7.26381.103` and runtime `11.0.0-preview.7.26381.103`. It pins
the SDK through `global.json` and keeps the three overview READMEs, three detailed
READMEs, project guidance, and release workflow aligned. CI installs from
`global.json` and fails if `dotnet --version` does not exactly match the pin. A
Preview 7 top-level package audit with prereleases enabled
reported no available updates in any of the four solution projects.

The first Preview 7 full-suite run exposed one real runtime-semantic difference:
`Enumerable.Min(double)` now preserves the first NaN payload in an all-NaN
sequence. The zero-copy serration helper was updated to the same behavior; the
focused normal and all-hardware-intrinsics-disabled gates then passed, followed
by all 1,500 xUnit v3 tests. The IPP AVX2 native bridge build and smoke test also
passed, and the Release win-x64 self-contained single-file publish completed
without warnings or errors.

The performance candidate was built from commit `21b8b01`. Its product version
is `2.1.0+21b8b01998fb7519cf3616820e181dba93f23d10`; the 135,168,326-byte
`decode.exe` SHA-256 is
`9426C7693B63BCB7661946BD856B790EA0207A48AD8257791197AC450DF3161B`.
The binary contains Preview 7 runtime identifiers and no Preview 6 identifier.

The refreshed startup-inclusive PAL VHS matrix used one fixed private 40 MHz
`.ldf` input (21,389,175,871 bytes; SHA-256
`B05B76CCE4F3CA825587477AEFC0FB6225C5B955D8C13335C05BCBFD75EE99FD`),
`--start 100 --length 160`, Exact/IPP-fast, v0.4.0/`current`, and
default/1/5/10/20-worker modes. All 60 runs exited successfully. Every one of
the twenty three-run cells retained exactly one luma, chroma, raw-JSON, stdout,
normalized-stderr, normalized-log, and ordered-`fileLoc` hash set. The detailed
READMEs record all medians and ranges. The preceding Preview 6 release snapshot
was a separate campaign, so differences between the two snapshots are
descriptive and are not attributed causally to the runtime.

### Experimental CUDA-fast full-signal backend

The opt-in `--dsp-backend cuda-fast` path is separate from the managed Exact
and IPP-fast field engines. Its native bridge pins cuVHS commit
`c55e72073f44b27e8839efb842e4345af39887f7`, uses CUDA 13 and cuFFT, and
accepts managed random-read callbacks so raw FLAC input does not require a
temporary unpacked capture. Unsupported formats, rates, options, GPUs, or
missing native components fail explicitly; the route never silently changes
to a CPU backend. Its contract is Windows x64, NVIDIA compute 7.5 or newer,
and PAL/NTSC VHS SP/LP/EP at native 40 MSPS, or at internal 20 MSPS from
40/native-20 MSPS input when `--decode-at-20msps` is explicit. It has an independent
numerical contract and does not claim Exact, IPP-fast, `v0.4.0`, or `current`
hash compatibility.

Static review of the pinned source found GPU ordering hazards in FM analytic
differencing and chroma burst accumulation. The bridge applies guarded source
patches that respectively use an out-of-place analytic buffer and a fixed-order
burst reduction. Writer parity is pipeline-owned instead of process-static, so
two decodes in one process retain identical field order. The upstream
in-decode dropout concealment is replaced by a maintained Exact-style metadata
detector. It consumes dynamic field offsets and means, implements the 0.18
threshold, 1.25 hysteresis, 30-sample merge gap, strict greater-than-10 minimum
run, and Exact PAL parity geometry, and does not modify pixels. Configuration
fails if the pinned source no longer matches those guards. The full GPU signal
plane is FP32, including cuFFT storage and transforms; only one-time high-order
host filter design stays FP64 before explicit coefficient quantization. Native
bridge ABI v6 accepts direct PCM16 from raw signed-16, eligible libsndfile, and
FFmpeg PCM16 loaders, halves host-to-device input bytes, and converts exactly
representable signed-16 values into the FP32 signal plane on GPU. The managed
FP32 callback remains available as a fallback. Persistent chroma workspace, a
16-field full-decode cap, a measured 12-field device-preview cap, and a
parallel deterministic sync-pulse kernel
remove the largest avoidable setup, transfer, and serial-scan costs. ABI v6
also separates the requested output-field cap from available RF input. The
native pipeline can scan past weak/no-signal leaders, requires stable
horizontal cadence before fallback field-order seeding, rejects invalid fields
and a leading second field, and terminates after exactly the requested number
of complete alternating fields. The detector classifies 32-sample warp masks
with ballot operations, then runs the unchanged Exact state machine over only
the transition bits. An isolated 500-frame A-B-B-A reduced median wall time by
13.64% and increased throughput by 15.79%; its 16-field detector stage fell
from about 43.22 to 7.41 ms with byte-identical luma/chroma/JSON.

A deterministic fixed-tree FP64 burst-mean reduction precedes the
sample-parallel roll. This changed raw chroma bits from the prior serial order,
but final runs remained repeatable, old/new lossless rendered output measured
SSIM 1.000000, displayed Exact-aligned SSIM values were unchanged, and average
PSNR moved from 35.699052 to 35.699053 dB. A one-batch pageable PCM16 prefetch
overlaps RF input with the current GPU/output tail and overlaps the initial
read with CUDA/cuFFT setup. Its internal 500-frame A-B-B-A reduced the median
from 11.649328 to 9.175967 seconds (21.24% less wall time and 26.96% more
throughput) without changing final files. One-second JSON checkpoint throttling
improved a paired median by 2.96%, with the explicit tradeoff that crash
recovery metadata can be roughly one second stale; finalization always writes
the complete JSON. Four-MiB TBC stdio buffers improved a four-run median by
1.68%. Shared burst FFT storage (-0.48%), a neutral/noisy 16-Msample managed
read block, page-locked input (-0.84%), and asynchronous dropout allocation
(about -12%) were rejected.
A CUDA 13.0.88 Release build using MSVC 14.44 passed its native smoke,
parallel-pulse, direct Exact-style dropout, and synthetic NTSC pipeline tests
on an RTX 4070 (compute 8.9, 12 GiB VRAM). ABI v6 adds a validated full-decode
device-decimation factor: factor two uses the existing anti-alias CUDA FIR,
then runs the complete sync/FM/TBC/chroma/dropout graph at 20 MSPS. Factor one
retains normal 40 MSPS or accepts native 20 MSPS. Invalid rate/factor pairs
fail at the native boundary.

A final startup-inclusive interleaved gate used the same current executable,
the fixed private real PAL 40 MHz `.ldf`, `--start_fileloc 320000000`, and
`--length 100`, with two runs per backend/rate. CUDA 40 MSPS completed in
2.91/2.85 seconds and CUDA 20 MSPS in 2.66/2.71 seconds; the 2.880/2.685-second
medians establish 6.77% less wall time and 7.26% more throughput for this short
CUDA request. Twenty-thread IPP 40 MSPS completed in 4.84/4.82 seconds and IPP
20 MSPS in 5.17/5.15 seconds; the 4.830/5.160-second medians instead show 6.83%
more wall time and 6.40% less throughput. Thus the public switch is a
preview-quality rate selection, not a universal performance promise. Every
variant emitted exactly 200 ordered 1135-by-313 luma/chroma fields with
strictly increasing source-coordinate `fileLoc`. FFmpeg raw-plane SSIM for
40-versus-20 MSPS luma/chroma was 0.978718/0.991624 on CUDA and
0.977307/0.995722 on IPP. This is a startup-dominated short-window observation,
not a long-run, cross-capture, or cross-machine guarantee.

ABI v6 also exposes the VHS GPU preview route. Eligible default native-rate
40 MSPS PAL/NTSC VHS first performs a driver-only preflight (`cuInit`, CUDA 13,
device 0, and compute capability 7.5+) without loading cuFFT, creating a CUDA
context, or initializing NVENC. A passing device receives one complete GPU
startup attempt; an unavailable preflight or startup falls back to IPP and then
Exact. Combining `--preview-server` with explicit `--dsp-backend cuda-fast`
pins the same route and remains fail-closed. For native-rate 40 MSPS PAL/NTSC
input, one native context persists across windows. A deterministic
15-tap CUDA FIR reduces RF to 20 MSPS with anti-aliasing before the existing GPU
sync, FM, time-base, chroma, and dropout stages. A new device-side output stage
renders field-rate bob directly into a block-linear NV12 CUDA array. NVENC
registers that array and bypasses its pitch-linear conversion while producing
H.264 without downloading full decoded image planes. Each
bounded RF batch crosses once on upload; thereafter only small sync/field-order control metadata
and compressed packets cross the host/device boundary. Compressed packets enter
managed memory, where FFmpeg copy-muxes them into HLS/fMP4. The explicit path
fails closed if CUDA, cuFFT, or NVENC is unavailable
and does not fall back to IPP, Exact, QSV, AMF, or libx264. Automatic selection
uses CPU fallback only during startup and never changes a running preview
session. Native runtime tests
passed on the RTX 4070, and prefetch enabled/disabled A/B outputs had identical
init fragments, media segments, and decoded 100-frame SHA-256 values.

The default loopback listener now starts at port 8080 and retries sequentially
through 8180 only after an address-in-use bind failure. Explicit ports remain
strict, and explicit zero retains Kestrel's dynamic-port mode. A live-socket
regression occupies the requested port, verifies the next available port and
health endpoint, then verifies that a strict explicit port still fails closed.

The fixed real PAL `.ldf` exposed a duration-probe defect during this gate. Its
FLAC STREAMINFO total, 3,783,262,208 samples, represents only 94.5815552 seconds
at 40 MSPS because the capture count wrapped by five 32-bit periods. A tail
frame index recovered 25,258,098,688 samples, or 631.4524672 seconds. Preview
and CUDA sample-count routing now prefer the indexed tail, and the index accepts
the last point only from at least three exactly sequential fixed-block frame
headers so an isolated CRC8-valid false header cannot inflate duration. A
synthetic wrapped-count regression includes both a valid three-frame tail and
an isolated high false header. The real server reports 631.44 seconds and 316
windows; random W70 and final W315 both completed. On the final atomic-
cancellation build, four timed-out W80-W83 requests left the process healthy
and a following W90 request returned 200.

At the corrected coordinates, the sustained resource matrix detailed below
measured 47.032 CUDA versus 34.332 default 20-thread IPP source fps across two
20-window runs per backend, or 1.370x. Cold W5 averaged 1.158 seconds for CUDA
and 1.913 seconds for IPP. Both outputs probed as H.264 Main, 768x576,
progressive 50 fps, yuv420p with the expected PAL tags. Each backend/build
configuration produced repeatable hashes across its two launches.

The existing CUDA bob equations and field cadence remain unchanged. Preview
dropout concealment now first uses the nearest clean opposite-parity field
available inside the current bounded device batch, then retains the previous
same-field fallback at paired-dropout and batch boundaries. Chroma retains one
raw previous field and emits a non-recursive 75/25 current/previous blend; the
history flag resets on every preview-window `open`, preserving random-seek
independence. Full CUDA decode does not enter either output-only path.

The final-source quality recheck served W5/W15/W20/W25/W30/W35 in the same
order as the resource matrix. W20 was an untallied bridge so the persistent
encoder saw the same request sequence. W5/W15/W25/W30/W35 were compared after
trimming the first IPP output frame for one-field alignment. Default CUDA
preview rendered SSIM Y/U/V/All averaged
0.914657/0.957361/0.966698/0.930448. Forcing the full-decode line-phase guard
averaged 0.910581/0.954161/0.963665/0.926692; disabling cross-field dropout and
chroma stabilization averaged 0.904516/0.952275/0.963803/0.922357. Default
combined SSIM exceeded both alternatives on every tested window. This
revalidates the default guard bypass and output-quality steps at corrected IPP
coordinates; full CUDA decode still retains the guard.

The recheck used `.artifacts/publish-lumaplane/decode.exe`, 138,638,751 bytes,
SHA-256 `DF1C7FAC017CF77AA27921D8D315BA2370ED2E2B898AE410FD106C212E062056`.
Its ProductVersion records `e846379` because it was published before the luma-
plane patch was committed, but its preview data-path source is content-
equivalent to commit `23365e6`. Result media, decoded planes, logs, and SSIM CSV
are retained under
`.artifacts/cuda-preview-current-validation-20260820-203748/`. The final
default segment hashes for W5/W15/W20/W25/W30/W35 exactly matched the original
correct CUDA matrix. An earlier 0.375 previous-field chroma candidate regressed
W15 V and carried greater motion-smear risk, so 0.25 remains selected. This is
real-PAL preview evidence only; it neither establishes Exact compatibility nor
certifies real-NTSC preview quality.

The automatic preview batch cap was selected by an interleaved
16/8/12/12/8/16 real-capture sweep after a warm-up window. Twelve fields
averaged 83.64 source fps versus 76.29 at 16 fields and 80.24 at eight fields;
relative to 16, it increased throughput by 9.6%, reduced request wall time by
8.6%, and reduced `decode.exe` CPU by 7.4%. Five windows comparing 12 against
16 fields averaged 0.9716 rendered SSIM, with a 0.960934 minimum and no
one-frame cadence offset. Same-cap reruns were byte-identical; changing the cap
can change compressed output and field-boundary decisions, so this is a
preview-quality rather than hash-compatibility choice. Full CUDA decode retains
the 16-field cap, and `CUVHS_BATCH_SIZE` remains an explicit diagnostic
override.

The CUDA preview FFmpeg reader now retains a bounded 32 MiB rewind window per
session instead of the generic 2 MiB default. An isolated A-B-B-A using the
same batch-12 binary compared the default with a 64 MiB proof: adjacent W6-W9
mean wall time fell from 0.776756 to 0.542365 seconds (30.18%), throughput rose
43.22%, and process CPU fell from 0.785156 to 0.593750 seconds, with identical
segment hashes. A capacity sweep found 16 MiB insufficient and 32 MiB sufficient
for the measured preroll/batch overlap; the retained 32 MiB build served W6-W9
in a final 0.476633-second mean with the same hashes. This cache is limited to
CUDA preview and does not read ahead or generate windows by itself.

The retained preview output now writes through CUDA surface objects into a
block-linear NV12 CUDA array registered directly with NVENC. Two
stage-instrumented runs per layout provided 180 render/encode batch observations
per path: block-linear averaged 8.325 ms versus 8.970 ms for pitch-linear, a
7.2% reduction in that stage. A separate uninstrumented 40-window A-B-B-A gave
0.495435 versus 0.503680 seconds per window, while the instrumented reverse
pair favored pitch-linear by 2.2%; whole-window impact is therefore neutral at
the present noise level, not a claimed end-to-end speedup. Same-window media
bytes and all 100 decoded frames were identical (SSIM 1.0). The array path is
retained for its repeatable local-stage reduction and lower NVENC preprocessing
SM/bandwidth demand. A zero-copy one-dimensional luma texture was 2.0% slower
end to end with no stage benefit; a pitched-copy/two-dimensional-filtering
variant was 1.8% slower, used 3.4% more process CPU, and changed decoded output
(SSIM 0.968883). Both texture variants were rejected.

Asynchronous NVENC output (-0.8%), cross-batch CUDA front-end overlap (-2.7%),
a fused trim/roll/copy kernel (about -2.9% and +14% CPU), CUDA Graph replay
(+0.4%, within pair-order noise), preview-only post-FM 10 MSPS chroma (+2.1%
with an NTSC sampling-risk tradeoff), and skipping PAL's unused NTSC detector
buffers (about -3%) were all rejected. Their output checks either remained
identical or passed the stated quality comparison, but none delivered a robust
end-to-end win. No new asynchronous scheduling path was retained.

After these changes were ported onto the ABI v6 full-decode-rate branch, a
fresh current-tree real-PAL A-B-B-A again selected 12 fields by default and 16
under the diagnostic override. Excluding cold W5, the means were 0.602675 and
0.646305 seconds: 6.75% less wall time, 7.24% more throughput, and 8.16% less
`decode.exe` CPU for the retained 12-field cap. The default W5/W15/W25/W30/W35
segments matched the isolated final build 5/5 by SHA-256; disabling the three
quality steps changed all five and reproduced the earlier batch-12 baseline.
Adjacent W6-W9 averaged 0.505155 seconds, stderr confirmed batch 12, startup
confirmed 40-to-20 MSPS and the block-linear array route, and FFprobe confirmed
H.264 768x576 progressive 50 fps. This integration check does not replace the
paired quality and layout experiments above.

The Windows release workflow separately installs pinned CUDA 13.0.3 and uses
`-SkipRuntimeTests` on the GPU-less hosted runner. That gate still compiles the
bridge and native tests, audits dependencies, and stages the bridge/notices.
The managed release deliberately excludes cuFFT and enforces a 200 MiB maximum
single-file size; an explicit first `cuda-fast` use resolves an installed
compatible runtime or downloads NVIDIA's pinned package with fixed archive and
DLL SHA-256 validation. This packaging gate does not replace the preceding
real-GPU runtime evidence.

Two earlier pre-optimization same-session interleaved runs per backend used the same fixed private
local PAL 40 MHz `.ldf` request,
`--start_fileloc 320000000 --length 500`. CUDA completed in
15.605154/15.747770 seconds, while `ipp-fast --threads 20` completed in
14.108349/14.064289 seconds. The two-run medians are 15.676462 and 14.086319
seconds (31.8950 and 35.4954 output fps), respectively: CUDA takes 11.29% more
wall time and provides 0.8986x the IPP throughput on this capture and machine.
Both paths emitted exactly 1,000 ordered alternating 1135-by-313 fields with
identical 14,745.6/59,417.6 black/white metadata levels. Their first
synchronized `fileLoc` values are 322,212,917 and 320,563,200 because the
independent sync/TBC algorithms select different boundaries. This is a
same-request speed measurement, not output-equivalence evidence or a
cross-capture/GPU guarantee. This result is retained for provenance and is
superseded for current throughput by the 2026-08-20 resource matrix below.

A separate startup-inclusive A-B-B-A against the immediately preceding CUDA
executable measured old-build runs of 22.083587/21.753076 seconds and final
runs of 16.355230/15.758866 seconds. The medians, 21.918332 and 16.057048
seconds, establish 26.74% less wall time, 36.50% more throughput, and 22.812
versus 31.139 output fps. Machine throughput changed between the two benchmark
sequences, so these results are not combined with the CPU comparison above.

A second resource-sampled A-B-B-A measured old/new wall medians of
20.765240/15.313171 seconds (26.26% less wall time and 35.60% more throughput)
and CPU medians of 36.3125/33.0000 seconds (9.12% less). Median peak working
set rose from 246.34 to 256.38 MiB. Old-control peak private bytes were noisy
at 4,449.98-4,586.33 MiB; descriptive medians rose from 4,518.16 to 4,616.46
MiB, while final runs were stable at 4,617.25/4,615.67 MiB. The additional
PCM16 prefetch is limited to one batch, so this is bounded-memory evidence,
not evidence for an unbounded queue or a long-duration soak.

Two final CUDA runs of the fixed window produced byte-identical
luma/chroma/raw-JSON files, each containing 40,705 dropout segments. Their
SHA-256 values are
`647967E99822994A69DBDEB0E0B5824755FE204F650277106D2B4F234109C456`,
`CBC40C00452C3AFA8CE15CAEB97DBDD009ED2FA7803AAA3D51813B2F498E6E99`, and
`745F4F570D8EB2D480FBB38BFD4513EA17F3D28583553BB69CF120EE7D27DB3D`.
All 1,000 `fileLoc` values increase strictly from 322,212,917 to 1,121,408,422.
This establishes same-machine repeatability, not universal determinism across
NVIDIA GPU and driver versions.

An 80-frame Exact/CUDA quality comparison used the same fixed RF request. CUDA
selected a boundary approximately one frame later, so the lossless FFV1
exports were aligned by omitting the first Exact frame and comparing 79 frame
pairs. With default export-side dropout correction, SSIM Y/U/V/All was
0.954905/0.988109/0.991285/0.972301 and PSNR Y/U/V/average was
33.196867/41.243137/43.586266/35.699053 dB. Without that correction, SSIM was
0.949393/0.987529/0.990573/0.969222 and PSNR was
31.286140/41.027876/43.313528/33.944493 dB. Across all 158 aligned fields, the
active-picture dropout masks measured 97.512% precision, 99.818% recall, and
97.339% intersection-over-union against Exact; whole-field IoU was 94.186%.
Manual contact-sheet inspection retained closely matching scene content,
color, and motion and no longer showed the earlier severe diagonal/rainbow
phase failure. A bypass of refined K4 horizontal sync reduced luma SSIM from
0.949393 to 0.942450 and was rejected. Sync/TBC and pixel differences remain,
so this is a viewing-quality gate, not Exact or IPP compatibility evidence.

#### 2026-08-24 CUDA-full PAL quality and indexed-FLAC optimization

The PAL VHS CUDA full-decode and preview profiles now use the profile-correct
3.4 MHz sixth-order Butterworth post-demodulation luma low-pass response. NTSC
and MPAL retain the preceding Super-Gaussian response. On the same private PAL
40 MHz `.ldf`, `--start_fileloc 320000000 --length 80` gate above, the 79 aligned
lossless exports with default dropout correction improved Exact-relative luma
SSIM from 0.954905 to 0.970622 and all-plane SSIM from 0.972301 to 0.980161;
average PSNR rose from 35.699053 to 35.894470 dB. Per-frame luma SSIM improved
for 76 of 79 pairs with a median increase of 0.017761. With export dropout
correction disabled, all-plane SSIM improved from 0.969222 to 0.977330, although
average PSNR fell by 0.0579 dB. This remains a viewing-quality comparison rather
than Exact numerical compatibility. The production response builder is shared
with a native numerical test that checks finite coefficients, unit DC response,
and the PAL 3.4 MHz -3 dB point at both 20 and 40 MSPS.

Eligible CUDA full decodes of raw `.ldf`/`.flac` input now retain Python/PyAV
logical sample coordinates while using the existing physical FLAC frame index.
Every true stream restart maps the requested logical sample to the corresponding
physical sample before starting the indexed FFmpeg PCM16 reader; in-window
rewinds and sequential reads preserve the logical cursor. The route is enabled
only when the raw-FLAC stream layout supports that mapping and a valid frame
index opens. Otherwise it falls back to the preceding exact container stream.
Exact, IPP-fast, WAV/other inputs, short or variable-block raw FLAC, and the
preview path keep their existing readers. A hidden
`VHSDECODE_CUDA_FAST_DISABLE_MAPPED_INDEXED_FLAC=1` switch exists only as an
A/B rollback and diagnostic aid.

A frozen-build A-B-B-A used the same final managed files, native DLL, input,
`--start_fileloc 320000000 --length 500`, and output options. Legacy runs took
14.079393 and 14.236030 seconds; mapped-indexed runs took 10.941080 and
10.812677 seconds. The medians, 14.157712 versus 10.876878 seconds, establish
23.173% less wall time and 30.163% more throughput. `decode.exe` parent CPU time
fell from a 29.085938-second median to 10.195312 seconds; that CPU measurement
does not include the FFmpeg child process. Median peak working set increased by
7.219 MiB. All four runs emitted the same 1,000 fields, `fileLoc` sequence,
luma/chroma/raw-JSON SHA-256 values, and normalized diagnostics. The shared
output hashes are
`2EFEBBB68726C1844D34791174395B8ABD339CC4369812C945A64FD329CB453C`,
`03721E419200E2A42CDBF185C6834145AF079166519FA6EEC639AFA40CF1EE29`, and
`A7223C818C518445DC622E02440FF8072C86FE1B72F6F7BEF596545022234C83`.

A separate restart-heavy PCM16 trace covered 25 initial, sequential, rewind,
40 MiB threshold, 320M/640M far-seek, and randomized operations. All 1,114,140
requested samples and all 25 expected spawn/reuse/restart transitions matched
the legacy reader; the 40 tracked FFmpeg processes left no residual process.
The trace's 103.24x timing is intentionally not treated as an end-to-end decoder
speed result. Direct physical indexed seeking was rejected despite a larger
speedup because it changed Python logical time coordinates. A mapped-libsndfile
variant remained byte-identical but increased wall time by 4.154%; predictive
prefetch and persistent-workspace experiments also failed their performance
gates and were removed.

Managed regression tests additionally drive the non-identity
500,000,000-to-483,632,384 mapping through initial, sequential, rewind,
seek-threshold, and far-restart reads. A real indexed FFmpeg pump test removes
the source after its frame location is cached and verifies that the resulting
input failure propagates through output EOF instead of being hidden by a
successful or independent FFmpeg exit.

The final native Release build passed all 6 CTests on the local RTX 4070,
including the numerical response test and synthetic NTSC integration test. The
final managed Release build passed 1,600 of 1,602 tests with zero failures; the
two skips are the expected PAL/NTSC AMF encoder cases on a machine without the
AMD AMF runtime.

The native integration test feeds one 48-field synthetic NTSC source through
40 MSPS FP32 once and PCM16 twice, then through the new PCM16 40-to-20 MSPS
full-decode path. The three 40 MSPS outputs must be byte-identical, while all
four routes must emit at least 40 valid 910-by-263 fields and valid JSON metadata.
It also requires alternating parity,
increasing `fileLoc`, and a parity-consistent cyclic rotation of the `1,4,3,2`
NTSC `fieldPhaseID` sequence. The build runs this test at normal 16-field
batches and forced five-field batches, exercising phase/head-track continuity
across non-aligned boundaries. This covers NTSC geometry, lifecycle, and
determinism only; no real NTSC VHS capture was locally available for
color/quality certification.

### 2026-08-20 current-machine IPP/CUDA resource matrix

The full-decode rows and CUDA preview row used a fresh build of source commit
`41bfd923e2a47f926db3d4ea3c3ff70adbecaa48` and the locally built 2.4.0.0
`decode.exe` whose SHA-256 was
`EF07E96D224A4BBEADBDE44EAEDB439C50D1646FA173FD57479255367B9A8868`.
The IPP preview row was remeasured after its 20 MSPS coordinate fix at commit
`1fb1455ec6feceeb5c3a95f882b01ebbac61306c`, using the 2.5.0.0 executable whose
SHA-256 was
`CE054C2CD9EA1793080F39121C2AA154130FDF5F75C14F07667DD3F214435C6F`.
The host was Windows build 26220, an Intel Core Ultra 7 265K with 20 physical
and logical processors, and an RTX 4070 with 12,282 MiB on driver 581.57. The
SDK was .NET 11.0.100-preview.7.26381.103. Input was one private real 40 MSPS
PAL `.ldf` capture, 21,389,175,871 bytes and approximately 631 seconds long;
its filename is intentionally not published.

Every full run used `--pal --start_fileloc 320000000 --length 500`; IPP also
used explicit `--threads 20`, and rate-20 variants added
`--decode-at-20msps`. The symmetric order was CUDA40, IPP40, IPP20, CUDA20,
CUDA20, IPP20, IPP40, CUDA40. Every process returned zero and emitted exactly
1,000 ordered fields. The two runs of each exact backend/rate had identical
luma, chroma, and raw-JSON files. Their startup-inclusive wall times were:

| Full configuration | Run 1 | Run 2 | Mean source fps |
| --- | ---: | ---: | ---: |
| CUDA 40 MSPS | 14.173090 s | 14.152980 s | 35.303 |
| IPP 40 MSPS | 20.943246 s | 21.088140 s | 23.792 |
| CUDA 20 MSPS | 13.892451 s | 14.043603 s | 35.797 |
| IPP 20 MSPS | 19.045306 s | 18.197606 s | 26.864 |

The full-output SHA-256 triples, in luma/chroma/raw-JSON order, were:

- CUDA 40:
  `647967E99822994A69DBDEB0E0B5824755FE204F650277106D2B4F234109C456` /
  `CBC40C00452C3AFA8CE15CAEB97DBDD009ED2FA7803AAA3D51813B2F498E6E99` /
  `745F4F570D8EB2D480FBB38BFD4513EA17F3D28583553BB69CF120EE7D27DB3D`.
- IPP 40:
  `0CFC4602C3EDA6D4FADB93C5E14D9930C4F596196D360751268253279091341C` /
  `5B1B745CEB5AA5E2710FD2DA9FBD1F703887E552C441C67AE140E55CF8FA90FB` /
  `3E6CA49F5C9128F312B119AFAA8C1EB7CC72A6730B3952D2B31C2AE6C05D8AC3`.
- CUDA 20:
  `11C2C44B9453D212B6D7FC2D23B5725EAB0BC528BB775DB6DD6393E1E30F1457` /
  `E713D9C3E9B2AFFE3B420F7515D5C30FB67C821763548524A3ADC390D63BFDA2` /
  `81535AC5ED08090BD07C0286B237A71F0F375361F665C9A39FDF6515A1DEEA18`.
- IPP 20:
  `A99B6E6325117BC3E8660A66E7EF483819818728CDA1F311B92CB8E4A35FAE66` /
  `316AC709353E81277A6A0E4A3FBD9895A08DB9CEFEA6F80138770299C1922112` /
  `AF67E1B70F8F22EF452C30DF2C4AA721D8713EB4E82DB177F9EADACB55E45B67`.

Preview launched a fresh server twice per backend. A separate cold W5 was
followed by W15 through W110 in five-window increments. Timing included both
init and media requests for all 20 distinct two-second PAL windows, or 1,000
source frames per run. CUDA used `NVENC block-linear CUDA array + FFmpeg
copy-mux`; IPP used `NVENC + CUDA YADIF x2`. The CUDA runs took
21.464149/21.063888 seconds (46.589/47.475 source fps), and cold W5 took
1.152384/1.164395 seconds. Their concatenated per-window segment-hash aggregate
repeated as
`EA299713B1B8E8A44238EECAC7F4772A0BE1E3457B06D27B8D39528DA427A1E9`.

The original IPP preview numbers from that matrix are invalid: the internal
20 MSPS window coordinate was divided by two twice, so later windows sampled
the wrong time. After the fix, two equivalent IPP runs took
29.367024/28.892341 seconds (34.052/34.611 source fps), and cold W5 took
1.899294/1.926396 seconds. Their aggregate repeated as
`C1A91E1709BA857843F0790BC61B42BB7C8AACD3A95E28804AF29E2ECDAD1A30`.
This corrected evidence is under
`.artifacts/current-resource-matrix-20260820-200449/`.

Process CPU is `decode.exe` processor time divided by wall time; equivalent
cores and percent are normalized to 20 logical processors. It excludes each
preview FFmpeg child. Whole-system `Processor(_Total)` includes that child,
drivers, the harness, background work, and the decoder. GPU utilization and
frame-buffer figures are global NVML samples at 100 ms; encoder utilization is
reported separately from SM. A preliminary one-second `nvidia-smi dmon` pass
was excluded from the final GPU table because it aliased the short NVENC bursts.
Peak values below are the maximum from either final run. The 5.05% system CPU,
0% GPU SM, 0% NVENC, and 3,102.7 MiB GPU FB idle baseline applies to the first
five rows. The separately corrected IPP preview row had a 6.85% system CPU and
3,109.9 MiB GPU FB idle baseline; its parenthesized FB delta uses that baseline.

| Path | Source fps | `decode.exe` cores / machine % | System CPU avg / peak | GPU SM avg / peak | GPU memory-controller avg / peak | NVENC avg / peak | Peak GPU FB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Full CUDA 40 | 35.303 | 2.162 / 10.81% | 33.89% / 42.05% | 32.44% / 72% | 16.16% / 49% | 0% / 0% | 7,037.5 MiB |
| Full IPP 40 | 23.792 | 4.429 / 22.15% | 28.76% / 39.20% | 0.10% / 4% | 0.02% / 1% | 0% / 0% | 3,102.4 MiB |
| Full CUDA 20 | 35.797 | 2.184 / 10.92% | 34.74% / 45.42% | 27.67% / 54% | 12.02% / 24% | 0% / 0% | 5,288.3 MiB |
| Full IPP 20 | 26.864 | 4.839 / 24.19% | 48.39% / 67.84% | 0% / 0% | 0% / 0% | 0% / 0% | 3,102.4 MiB |
| Preview CUDA 20 | 47.032 | 0.810 / 4.06% | 24.75% / 31.00% | 26.91% / 61% | 9.92% / 23% | 3.12% / 8% | 4,795.0 MiB |
| Preview IPP 20 | 34.332 | 4.933 / 24.66% | 43.85% / 58.82% | 1.52% / 9% | 0.07% / 1% | 1.48% / 4% | 3,292.0 MiB |

Thus CUDA delivered 1.484x, 1.333x, and 1.370x the IPP source-frame throughput
for full 40, full 20, and preview 20 respectively. Changing full decode from 40
to 20 MSPS increased CUDA throughput by 1.40% and IPP by 12.91% on this
500-frame gate. That IPP direction differs from the earlier 100-frame quality
gate because the longer run amortizes startup and reduction setup; neither
result is a cross-capture guarantee. `Source fps` deliberately counts source
frames rather than doubling TBC fields or bob output frames. Raw result CSV,
per-run logs, hashes, typeperf data, and 100 ms NVML samples are retained locally
under `.artifacts/current-resource-matrix-20260820-192956/` and the corrected
IPP root named above; the private capture means this is auditable local evidence
rather than a public benchmark corpus.

Absolute CUDA throughput was not stable across same-day sessions. A separate
fresh-build full-40 A-B-B-A immediately before this sustained matrix measured
62.24 CUDA versus 24.51 IPP source fps, with repeatable hashes within each
backend/build configuration. Rebuilding
the original `d913457` CUDA implementation in the current toolchain measured
61.07 fps versus 62.27 fps for the current source, only a 1.98% current-code
throughput gain; equivalent old/current IPP runs were 24.81/24.50 fps. The
historical CUDA-slower result and current CUDA-faster snapshots are both valid
descriptions of their sessions, but their reversal is not attributed to later
source changes alone.

The current .NET 11 Preview 7 xUnit v3 run discovered all 1,592 tests: 1,590
passed, none failed, and two PAL/NTSC AMF encoder cases were skipped because the
AMD runtime is unavailable on the NVIDIA development machine. The CUDA-focused
coverage includes parser/backend isolation, ABI and real native probing,
unsupported-surface rejection, no-fallback behavior, managed random-read
callbacks, cancellation, output trimming, global metadata rebasing, direct
DecodeRunner routing that bypasses managed session construction, deterministic
parallel sync semantics, bounded leader scanning and exact output length, and
the synthetic NTSC full-pipeline gate. New coverage checks both public flag
spellings, Exact/format/rate rejection, IPP loader and source-coordinate mapping,
native-20 input, CUDA ABI v6 factor propagation, and the full GPU factor-two run.
Preview coverage additionally checks
the ABI v6 contract, persistent-session lifecycle, explicit VHS-only routing,
40-to-20 MSPS GPU decimation, direct NVENC/copy-mux arguments, cancellation,
wrapped FLAC duration recovery, and real FFmpeg fragment compliance. A native
24-thread stress gate exercises the monotonic atomic cancellation latch shared
by the output and overlapping RF-prefetch paths; it runs even when GPU runtime
tests are skipped on CI. Twelve
runtime-provisioning tests cover
official package pins, trusted search order, opt-out, verified cache reuse,
download progress, archive/DLL hashes, license extraction, driver preflight,
cross-process single-download semantics, cancellation, and lean publish gates.
The direct GPU dropout test additionally
covers dynamic source offsets, parity geometry, hysteresis, merging, and the
strict minimum-run contract.

### .NET 11 RC1 toolchain upgrade

The 2026-10-09 toolchain upgrade for application `2.11.0` pins SDK
`11.0.100-rc.1.26425.128` in `global.json`; all four solution projects continue
to target `net11.0`. The upgrade is based on the latest merged `main` commit
`584864c345f6ae3f882ffefa587afc1b3c880905`.
Microsoft.Data.Sqlite.Core and System.Security.Cryptography.Xml use
`11.0.0-rc.1.26425.128`, with the matching transitive Pkcs package. NetMQ is
updated to `4.0.4.4`, Microsoft.NET.Test.Sdk to `18.10.1`,
Microsoft.Testing.Extensions.CodeCoverage to `18.12.0`, and xunit.v3 to `4.0.1`.
The NuGet top-level outdated audit, including prereleases, reports no available
updates in any solution project. Current build instructions in all six READMEs,
both CI setup steps, and the localization assertions use the RC1 SDK pin.

The Windows Release solution build passed with no warnings or errors. With
the CI-pinned FFmpeg `8.1.2` archive verified against its recorded SHA-256, the
full xUnit v3 suite discovered 1,862 cases: 1,858 passed, none failed, and four
PAL/NTSC AMF and QSV preview encoder cases were skipped because those backends
were unavailable. All 35 existing focused CI checks also passed, including
AVX/AVX2-disabled and scalar fallback runs. The full-suite run uses the pinned
FFmpeg and FFprobe beside the test executable. The matching IPP native bridge
rebuild and smoke checks and the CUDA bridge's native runtime checks passed.

The Windows x64 self-contained single-file publish and `vhs --help` startup
check passed. Inspection of the extracted runtime configuration confirms that
both Microsoft.NETCore.App and Microsoft.AspNetCore.App are
`11.0.0-rc.1.26425.128`. The existing full-content extraction setting is retained
because CUDA bridge discovery uses the managed assembly directory; RC1 emits
the corresponding compatibility warning `NETSDK1244` at publish.

The Linux packaging script's 13-package managed dependency manifest matches
the restored CLI graph, and all referenced package notice files exist. Its
updated Microsoft source commit is taken from the restored RC1 package
metadata. The NetMQ source commit, archive identity, license paths, and archive
SHA-256 are updated to match the restored `4.0.4.4` package, with the exact
source archive and license downloaded and hashed. The script passes PowerShell
syntax validation. Linux native builds and the final-tar smoke are gated by
the release workflow before publication. This toolchain refresh did not repeat
the historical real-capture performance campaigns; their recorded Preview 6/7
versions remain unchanged, and no new decoder speed or quality claim is made.

### .NET 11 RC2 toolchain upgrade

The 2026-10-15 refresh moves the pinned SDK to `11.0.100-rc.2.26504.105`
and the runtime/Microsoft.Data.Sqlite.Core/System.Security.Cryptography.Xml
packages to `11.0.0-rc.2.26504.105`, with matching transitive Pkcs.
Microsoft.Extensions.ObjectPool is explicitly aligned with RC2, and
Microsoft.NET.Test.Sdk moves to `18.11.0`. NetMQ, SQLitePCLRaw, the xUnit/MTP
packages, and the native IPP pins were audited and retain their current versions.
All five managed solution projects still target `net11.0`. Both CI SDK steps,
all six localized build instructions, Linux runtime-source links, and their
existing localization assertions use the RC2 pin. The SDK retains runtime async.

The Linux release script's complete 13-package restored application graph,
notice filenames, and source provenance are synchronized with the upgrade.
The four RC2 Microsoft package nuspecs identify the same source commit,
`820230c386db5b0106c5430b3e5aee92a7826bf5`. NuGet's known-vulnerability audit,
including transitive dependencies, reports no findings at this checkpoint.

SQLite is upgraded to `3.54.0`. A controlled comparison with `3.53.4`
produced equal 69,632-byte databases with equal schemas and logical SQL contents,
but 168 bytes on four data pages changed. Integral REAL values used different
record serial types; the normalized SQLite headers were equal. Replacing only
the native engine recovered the former binary hash, isolating the engine update.

The maintainer explicitly accepts physical database differences. The current
SQLite compatibility contract is equal schema (including user_version) and equal
canonical SQL export, with a successful integrity check. The shared read-only
`tools/sqlite_compatibility.py` checker excludes root-page/page-layout details,
sorts exported INSERT statements independently of physical row order, preserves
duplicate rows and value types, and escapes binary/NUL-containing data losslessly.
The final-tar fixture freezes schema and SQL-export SHA-256 values from the released
3.53.4 database. Repeated Exact/IPP databases use the same semantic contract;
TBC/chroma/JSON and archive checksum gates retain their existing contracts.
Earlier byte-exact database results remain historical observations. Existing
SQLite header normalization and lifecycle tests are retained; they do not impose
whole-file byte equality. The direct-package audit has no remaining version
exception. Test-tool-owned transitive versions remain selected by their packages.

The RC2 Windows and local Ubuntu 26.04 WSL Release solution builds completed
with no warnings or errors. The final Windows suite discovered 1,898 cases:
1,884 passed, 14 platform/hardware cases skipped, none failed. The Linux portable
suite discovered 1,857 cases: 1,851 passed, six optional platform/hardware cases
skipped, none failed. The existing 18 method-scoped exclusions cover 41 frozen
Windows-oracle cases separately from runtime skips. All 35 focused Windows CI
checks passed on RC2, including SIMD-disabled and scalar fallback variants.
The Windows self-contained single EXE starts successfully and contains both
RC2 runtime frameworks and the verified IPP/CUDA bridges, with no bundled cuFFT.
The existing `NETSDK1244` extraction-mode warning is retained at publish.

The final Windows EXE was compared with published `v0.4.0-2.12.0` on the supplied
20 MSPS NTSC FLAC at RF time 4.25 seconds, using Exact/current and 20 workers.
Default 20-to-40 MSPS and native 20 MSPS (`--no_resample`) each decoded 320 frames
per variant. Binary outputs, raw JSON, field coordinates/order, and normalized
ordered logs matched in both modes; all four processes exited successfully
without observed remaining tool children. After enabling `--write_db` for the
SQLite 3.54 update, both 320-frame comparisons also have identical complete
schema and canonical SQL-export contents, while physical database hashes differ.
These are bounded compatibility runs. The shared semantic checker adds nine
focused positive/negative tests; all 34 Python tooling tests pass on both
Windows and Linux.

Final test reports, package checks, and exact-media comparisons are retained
under `artifacts/dotnet11-rc2-upgrade/`. Historical Preview/RC1 benchmark and
lifecycle results above and in DOTNET11_RELIABILITY.md retain their original
labels. This refresh makes no new decoder performance or quality claim.

To regenerate the embedded format parameter snapshot from the checked-out
upstream source:

```powershell
python tools\generate_format_snapshot.py --upstream upstream-vhs-decode
```

## Exact high-worker sync preprocessing gate (2026-08-24)

The retained candidate raises the VHS boxcar/sync-preprocessing limit from four
to eight workers only for Exact `current` requests with at least eight workers. Default
five-worker operation and every IPP-fast path retain the previous four-worker
limit. No DSP expression, arithmetic order, field state, ordered commit,
metadata, or diagnostic behavior changed.

A standalone sync-detector A/B moved median wall time from 651.775 to 404.724 ms
(1.610x) with identical output. Six interleaved 160-frame Exact `current
--threads 20` pairs reduced median wall time by about 2.4%. A 1,000-frame pair
moved from 33.760 to 32.946 seconds (2.41% less wall time; 1.0247x, or 2.47%
higher, throughput) while effective core use rose from 8.62 to 9.16. Luma,
chroma, raw JSON, stdout, normalized stderr/logs, and every
ordered `fileLoc` matched; peak working set increased by about 2.5 MiB and
remained bounded. An initial IPP-fast cap-eight variant was 3.2% slower and was
removed.

The final fixed-window 60-run matrix covered Exact/IPP-fast, v0.4.0/`current`,
and default, 1, 5, 10, and 20 workers with three runs per cell. Every cell
retained one hash for all seven captured surfaces. The formal Release build
completed with zero warnings and errors. With the pinned IPP runtime staged,
the xUnit v3 suite discovered 1,609 tests: 1,606 passed and 3 CUDA/AMF
environment cases were skipped as expected.

## License

This derivative port is distributed under the GNU General Public License v3.0.
See [LICENSE](LICENSE). Adapted third-party components and their notices are
listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

This project is an independent port and is not affiliated with or endorsed by
the upstream `vhs-decode` maintainers.
