# vhs-decode-dotnet

[English](README.md) | [简体中文](README.zh-CN.md) | **[日本語](README.ja.md)**

<!-- README_SYNC: 2026-11-13.01 -->

[`oyvindln/vhs-decode`](https://github.com/oyvindln/vhs-decode) の
デコード関連部分を .NET 11 で再実装するプロジェクトです。互換性の対象は
upstream release `v0.4.0`、commit
`43155200da87c0d49eb37d8ec09b1372075ee8e4` です。

現在の .NET port release は [`v0.4.0-3.0.0`](https://github.com/JunliangRen/vhs-decode-dotnet/releases/tag/v0.4.0-3.0.0)（application version `3.0.0`）です。
x64 バイナリには SSE4.2 と POPCNT を備えた [x86-64-v2 CPU](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime#updated-minimum-hardware-requirements) が必要です。

[LD EFM バッファー再利用の測定結果と適用範囲](docs/LD_PERFORMANCE_V16.md)。

> [!IMPORTANT]
> この互換移植は現在も開発中です。トップレベルのデコード経路は実装済みで
> 多数のテストがありますが、すべての実キャプチャとまれなオプションの組み合わせで
> バイト単位の一致を保証する段階にはまだ達していません。

完全な互換性マトリクス、実装の詳細、過去の性能測定、検証根拠、残っている差異は
**[日本語の詳細リファレンス](docs/README.detailed.ja.md)** を参照してください。

## 目次

- [概要](#概要)
- [クイックスタート](#クイックスタート)
- [Behavior profile と backend](#behavior-profile-と-backend)
- [最新の性能](#最新の性能)
- [互換性の状態](#互換性の状態)
- [Build と test](#build-と-test)

<!-- SECTION: overview -->

## 概要

- 対象はデコードのみで、VHS、CVBS、LaserDisc、HiFi を実装します。
- release 4.0 のコマンド、オプション、alias、default、diagnostic、output
  lifecycle を互換性の対象とします。
- VHS family には VHS/S-VHS、Betamax、Video8/Hi8、U-matic、Type C、EIAJ、
  upstream が対応する PAL/NTSC variant が含まれます。
- TBC utility、ダブルクリック GUI、開発者向け plot window は対象外です。
- Visual Studio 2026 の `.slnx` には **2,660** 件の標準 xUnit v3 test があり、
  Test Explorer と `dotnet test` の両方で実行できます。

<!-- SECTION: start -->

## クイックスタート

[GitHub Releases](https://github.com/JunliangRen/vhs-decode-dotnet/releases)
から binary-only の Windows x64 package を入手できます。release の中心は
single-file `decode.exe` です。

```powershell
decode.exe vhs [upstream options] input.lds output
decode.exe cvbs [upstream options] input.lds output
decode.exe ld [upstream options] input.lds output
decode.exe hifi [upstream options] input.lds output.wav
```

`vhs-decode.exe`、`ld-decode.exe` などの standalone alias も使用できます。
完全な互換 option は `decode.exe <command> --help` で確認してください。

release workflow は self-contained、multi-file の glibc `linux-x64` tar も
生成します。Linux package は `ipp-fast` と `exact` をサポートし、
Linux 用 SQLite、libsndfile、libsoxr、IPP native asset を同梱して Windows DLL を除外します。
FFmpeg と文書化された OS library をインストールした後に実行できます。

```bash
tar -xzf vhs-decode-dotnet-linux-x64.tar.gz
cd vhs-decode-dotnet-linux-x64
./vhs-decode --pal --dsp-backend exact input.lds output
```

GLIBC 2.34 baseline、system C++ runtime、Ubuntu 以外の distribution gate、
checksum と provenance は [Linux x64 release](docs/LINUX_X64.md) を参照してください。
32-bit x86、ARM/ARM64、musl は対象外です。

### Seek 可能な RF preview server

VHS は `decode.exe vhs --preview-server --pal input.lds`、LaserDisc は
`decode.exe ld --preview-server --pal input.ldf` で起動できます。command は
loopback の web player URL と標準 HLS/fMP4 playlist URL を表示します。default は
`127.0.0.1:8080` から開始し、使用中なら `8180` まで 1 ずつ増やします。明示的な
`--preview-port` は指定値を厳守し、`--preview-port 0` は OS の dynamic port を使います。output
base は不要で、TBC、JSON、SQLite、EFM、audio、decode log を生成しません。

これは位置確認用の低精度 mode です。軽量な 4fSC 1D demodulator で colour を
維持し、隣接する burst line から PAL V-switch を検出して 4-field hue flicker を
防ぎ、dropout concealment を常時適用します。audio と正式 export 用の重い
comb/repair stage は省略し、2 秒 window ごとに timeline 上の連続した全 frame を
decode します。muted web player は自動再生し、2 window 分を先読みします。
top-field-first の入力 field は field rate で deinterlace され、NTSC は progressive
640x480、60000/1001 fps、PAL は progressive 768x576、50 fps で配信されます。
起動時に完全な fMP4 pipeline を CUDA YADIF + NVENC、QSV advanced VPP + QSV、
CPU YADIF + AMF、CPU YADIF + libx264 の順に実際に検証します。
`--preview-crf` は 0 から 51 を受け付け、default は 31 です。hardware encoder では
最も近い quality/QP control に対応付けるため、backend 間で bitrate は一致しません。
対象となる native-rate 40 MSPS PAL/NTSC VHS preview は、まず軽量な CUDA driver/device
preflight を行います。この段階では cuFFT の load、CUDA context の作成、NVENC の初期化を
行いません。device が通過した場合だけ CUDA/cuFFT/NVENC の完全初期化を一度試し、
preflight または完全起動が利用できなければ `ipp-fast`、portable managed backend の順に
fallback します。その他の preview input は同じ IPP→managed CPU 順序から始めます。
標準 40 MSPS VHS preview は固定 anti-alias filter を通した後、
内部 RF を 20 MSPS で decode します。native 20 MSPS VHS input は 20 MSPS のままで、
supported VHS preview route は full decode の `--decode-at-20msps` を強制した場合と
同じ behavior です。full VHS decode では `ipp-fast`、`cuda-fast`、`approx-fast` でこの option を
明示的に選べます。Exact、S-VHS、その他の tape format、LaserDisc は従来の
sample-rate behavior を維持します。
起動時には選択した video pipeline、IPP-FAST の初期化成否、
実際の decode thread 数、別々の行で更新される window ID と realtime FPS を表示します。少なくとも
1 つの pipeline が利用できる FFmpeg が必要で、`VHSDECODE_FFMPEG` と
`VHSDECODE_FFPROBE` で path を明示できます。

したがって compatible machine の native-rate 40 MSPS PAL/NTSC VHS は独立 GPU preview
path を自動選択します。次の形式で明示的に固定することもできます。

```powershell
decode.exe vhs --preview-server --dsp-backend cuda-fast --pal input.ldf
```

この path は 1 つの CUDA context を window 間で再利用し、anti-alias 付き 40→20
MSPS decimation、sync、FM/chroma/dropout processing、NV12 bob rendering、NVENC
H.264 encode を GPU 上で実行します。renderer は block-linear NV12 CUDA array へ直接
書き込み、NVENC はその array を register して pitch-linear conversion を省きます。各 bounded RF batch は一度だけ upload し、full luma/chroma/NV12 frame は host memory へ
download しません。host/device 境界を通るのは少量の sync/field-order control metadata
と圧縮済み H.264 packet だけで、FFmpeg は HLS/fMP4 への copy-mux のみを担当します。
明示的な `--dsp-backend cuda-fast` では compatible NVIDIA GPU が必須で、CPU preview や
別 encoder へ fallback しません。default の自動選択は GPU 起動失敗時だけ fallback し、
preview session 起動後に backend を途中変更しません。既存の GPU bob deinterlacer は変更していません。
preview のみ、bounded batch 内の clean な opposite-parity field で dropout を置換し、
seek window ごとに reset する 1-field 75/25 current/previous chroma blend を使います。

2026-08-20 の sustained local resource matrix は同じ real 40 MSPS PAL capture、Intel Core
Ultra 7 265K（20 logical processor）、RTX 4070 を使用しました。最初の 5 行は source
commit `41bfd92`、修正済み IPP preview 行は `1fb1455` から取得しました。各 row は独立
process launch 2 回の平均で、括弧内は 2 回の source-frame rate range です。

| Path | Source fps（range） | `decode.exe` CPU | System CPU | GPU SM avg/peak | NVENC avg/peak | Peak GPU FB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Full CUDA 40 MSPS | 35.30（35.28-35.33） | 10.81% / 2.16 cores | 33.89% | 32.44% / 72% | 0% / 0% | 7,038 MiB |
| Full IPP 40 MSPS | 23.79（23.71-23.87） | 22.15% / 4.43 cores | 28.76% | 0.10% / 4% | 0% / 0% | 3,102 MiB |
| Full CUDA 20 MSPS | 35.80（35.60-35.99） | 10.92% / 2.18 cores | 34.74% | 27.67% / 54% | 0% / 0% | 5,288 MiB |
| Full IPP 20 MSPS | 26.86（26.25-27.48） | 24.19% / 4.84 cores | 48.39% | 0% / 0% | 0% / 0% | 3,102 MiB |
| Preview CUDA 20 MSPS | 47.03（46.59-47.48） | 4.06% / 0.81 cores | 24.75% | 26.91% / 61% | 3.12% / 8% | 4,795 MiB |
| Preview IPP 20 MSPS | 34.33（34.05-34.61） | 24.66% / 4.93 cores | 43.85% | 1.52% / 9% | 1.48% / 4% | 3,292 MiB |

Full run は source frame 500 を要求し、exactly 1,000 output field を検証しました。
Preview run は別の cold W5 後に 20 個の異なる 2-second window、つまり source frame
1,000 を要求しました。fps は source-frame rate であり、2 output field/bob frame を
二重に数えません。process CPU は 20 logical processor 全体で正規化し、system CPU
には FFmpeg、driver、sampler、その他 machine work も含みます。GPU は global 100 ms
NVML sample です。最初の 5 行の idle baseline は system CPU 5.05%、GPU SM 0%、
NVENC 0%、GPU FB 3,103 MiB で、別途修正した IPP preview 行は system CPU 6.85%、
GPU FB 3,110 MiB を使用しました。CUDA の IPP 比 source throughput は full-40/full-20/
preview-20 で 1.48x/1.33x/1.37x です。詳細は
[performance reference](docs/README.detailed.ja.md#current-ippcuda-resource-matrix)を
参照してください。

final source の 5-window quality recheck は、修正済み IPP coordinate を使用しました。
1 field alignment のため IPP の最初の output frame を除くと、default CUDA preview の
SSIM Y/U/V/All 平均は 0.914657/0.957361/0.966698/0.930448 でした。強制
line-phase guard の combined 平均は 0.926692、cross-field dropout と chroma
stabilization を同時に無効化した場合は 0.922357 で、default は全 window で上回りました。
これは当該 capture/hardware に限定した preview 結果で、Exact equivalence ではありません。

<!-- SECTION: profiles -->

## Behavior profile と backend

`--compat-version` は upstream behavior を選択します。

| 値 | 意味 |
| --- | --- |
| `v0.4.0` | default。固定した Python release behavior を対象にします。 |
| `current` | upstream `a801063` を対象とする VHS sync と color-under processing を明示的に有効にします。 |

PAL と NTSC の VHS、S-VHS のファイルデコードでは、20 または 40 MSPS の RF 入力で
`cuda-fast` と `current` を組み合わせられます。RF 変換は CUDA FP64 を使い、同期、TBC、色処理は共通の managed pipeline を使います。

厳密な互換性 oracle は Python v0.4.0 commit `g4315520` の
`--threads 0` 出力です。Python upstream は worker 数によって output hash が
安定しないため、Python の multithread run は速度測定にだけ使用します。

ネイティブ macOS ARM64 の VHS ファイルデコードと CPU ファイルプレビューでは、
Accelerate が利用可能なら `vdsp-fast` を選択します。ネイティブ Linux および Windows ARM64 では、
Arm Performance Libraries が利用可能なら `armpl-fast` を選択します。x64 では、VHS と LaserDisc の
ファイルデコードおよび直交復調を使う VHS/8mm HiFi で、IPP が利用可能なら
`ipp-fast` を選択します。自動選択のフォールバックは `exact` です。
CVBS、Betamax HiFi、Hilbert 復調を使う HiFi の既定値は `exact` です。
x64 の CVBS ファイルデコードでは、実数 FFT に `ipp-fast` を明示的に選択できます。
`ipp-fast`、`vdsp-fast`、`armpl-fast` を明示した場合は対応するネイティブランタイムが必要です。VHS の `current`
プロファイルでは `--skip_vbi_dod` でドロップアウト検出をフィールドの最初の有効行から開始できます。

| 値 | 意味 |
| --- | --- |
| `exact` | managed path。互換性を重視する decode に使用します。 |
| `vdsp-fast` | ネイティブ macOS ARM64 の VHS RF 経路。Accelerate で倍精度実数 FFT を実行します。 |
| `armpl-fast` | ネイティブ Linux および Windows ARM64 の VHS RF 経路。ArmPL で倍精度実数 FFT を実行します。 |
| `ipp-fast` | Intel IPP を使う experimental Windows x64 / Linux x64/glibc VHS / LaserDisc real-RF path。浮動小数点 bit が変化する可能性があります。 |
| `cuda-fast` | NVIDIA CUDA 13 を使う実験的な Windows x64 バックエンド。PAL/NTSC VHS の `v0.4.0` は全信号 GPU 経路を使い、`--decode-at-20msps` の 40→20 変換も GPU で行います。`current` は CUDA FP64 RF 変換とマネージドのフィールド処理を使い、40→20 変換はマネージド入力経路で行います。 |
| `approx-fast` | VHS-only の experimental FP32 path。TBC resampler と precision contract を選択できます。default の `balanced` は既存の v1/v2 behavior を維持し、明示的な `aggressive` は高速化のため一部の数値精度を意図的に省く field-FP32/burst-IQ-prefix/chroma-FFT v6 contract を選択します。nonzero RF high boost は未対応です。 |

NTSC LaserDisc の完全デコードでは CUDA で EFM デジタル音声と対象の FM 復調後の映像フィルターを処理できます。

```powershell
decode.exe ld --dsp-backend cuda-fast --ntsc input.ldf output
```

ファイルへのデコードで利用できます。標準 NTSC の 40 MSPS RF 入力、ドロップアウト検出の有効化、2 本以上のデコードスレッド、対応する NVIDIA GPU と CUDA ブリッジが必要です。CUDA は対象となる 20–22 ブロックのバッチで FM 復調後の映像フィルターを処理します。`--noEFM` で長さが 0 より大きいデコードには、少なくとも 1 つの CUDA 映像バッチが必要です。RF 復調、アナログ音声、フィールド処理、対象外の映像は CPU Exact が担当します。正常終了時には映像の GPU 処理ブロック数と、有効な場合は EFM の GPU 処理ブロック数を表示します。両方の GPU 処理に FP64 cuFFT を使うため、丸め境界で値が異なる場合があります。

```powershell
decode.exe vhs --compat-version current --dsp-backend ipp-fast `
  --threads 20 input.lds output
decode.exe vhs --dsp-backend ipp-fast --decode-at-20msps `
  --pal input.lds output-20msps
decode.exe vhs --dsp-backend cuda-fast --pal `
  --decode-at-20msps --start 100 --length 20 input.ldf output
decode.exe vhs --dsp-backend approx-fast `
  --pal input.lds output-approx-balanced
decode.exe vhs --dsp-backend approx-fast `
  --approx-resampler catmull-rom4 --pal input.lds output-approx-catmull
decode.exe vhs --compat-version current --dsp-backend approx-fast `
  --approx-resampler catmull-rom4 `
  --approx-precision aggressive --pal input.lds output-approx-aggressive
```

`--approx-resampler sinc16|catmull-rom4` と
`--approx-precision balanced|aggressive` は `approx-fast` でのみ有効です。他の
backend と組み合わせると無視せず明確に拒否します。Approx は `exact` と
`ipp-fast` のどちらとも異なる numerical contract です。release 互換または
byte-sensitive な output が必要な場合は `exact` を使用してください。

`--approx-precision` を省略すると `balanced` が選択され、behavior は変わりません。
resampler の省略または明示的な `sinc16` は `vhs-rf-transform-f32-v1` を維持し、
明示的な `catmull-rom4` は `vhs-rf-transform-f32-catmull-rom4-v2` を選びます。後者は
final luma/chroma TBC resampling だけに 4-tap FP32 Catmull-Rom kernel を使用し、
sync/phase-analysis prefix は sinc のままです。

明示的な `aggressive` は
`vhs-rf-transform-field-f32-catmull-rom4-burst-iq-prefix-chroma-fft-v6` を
選択します。`--compat-version current`、`--approx-resampler catmull-rom4`、
40 MSPS decode が必須です。この route は field-sync の `VideoLowPass`、その
9-tap boxcar、edge scan を FP32 のまま処理します。また、`current`
chroma-burst Tune の 32-iteration nonlinear optimization を省略し、float32 積から導いた
I/Q の phase/amplitude/DC initial estimate を直接採用して、burst frequency を公称値に
保ち、chroma phase-analysis の各 line prefix を 16-tap sinc ではなく 4-tap
Catmull-Rom で resample します。

v6 chroma stage は resident input RFFT を再利用し、その half-spectrum に zero-phase
`ChromaBurst |H|²` response を乗算し、IRFFT で float32 chroma buffer に直接出力します。
従来の SOS forward/backward `filtfilt` path と比較して、異なる FP32 rounding と
block-edge behavior を含む意図的な lossy numerical contract です。Exact/Balanced は
変更されません。AFC/`--cafc`、chroma/video notch、`--export_raw_tbc`、
non-color-under format、standard chroma filter を持たない configuration、その他従来の chroma
path が必要な option は fail closed し、部分的に fallback しません。Aggressive
precision は CTI を自動的に無効化せず、`--cti_mix 0` は別 option です。固定 speedup
や主観的な画質等価性は保証しません。対象 thread 数で同一 input の complete
balanced/aggressive A/B decode を実行し、TBC、chroma、JSON、field order、`fileLoc`
を確認してください。

`--decode-at-20msps` は VHS preview-quality mode で、Exact equivalence は保証しません。
40 MSPS source は anti-alias filter 後に内部 20 MSPS で decode し、native 20 MSPS
input は再度 decimate しません。TBC metadata の `fileLoc` は元の input sample 座標を
維持します。
これは preview-quality の sample-rate 選択であり、常に高速化する switch ではありません。
現在の startup-inclusive 500-frame gate では CUDA throughput が 1.40%、IPP が 12.91%
上がりました。以前の 100-frame short gate では fixed startup/reduction cost が支配し、
IPP は 6.83% 遅く見えました。full decode で使う前に対象 capture と実際の run length を
benchmark してください。

default Windows release は小型 CUDA-fast bridge を保持しますが、271 MiB の cuFFT DLL
は埋め込みません。明示的な `--dsp-backend cuda-fast`、または対象 default VHS preview
が軽量 driver/device preflight を通過した場合だけ compatible CUDA 13/cuFFT 12 を検索し、
見つからない場合は NVIDIA driver を先に確認してから NVIDIA の
pinned 202.2 MiB redistributable を download します。archive と DLL を個別に
SHA-256 検証し、`%LOCALAPPDATA%\vhs-decode-dotnet\cuda\cufft` へ一度だけ install
します。軽量 preflight が失敗した場合は resolver に入らず network access しません。
Exact、IPP、および自動 CUDA support surface 外の preview input も offline のままです。
offline/system runtime は `VHSDECODE_CUDA_RUNTIME_PATH`、cache root は
`VHSDECODE_CUDA_CACHE_PATH`、automatic
download の無効化は `VHSDECODE_CUDA_AUTO_DOWNLOAD=0` で指定できます。

LaserDisc の video、EFM、analog-audio full-complex FFT stage は IPP に接続済みです。
VHS/8mm HiFi の `ipp-fast` はルックアップテーブルと IPP カーネルで FM 位相角を高速化し、搬送波フィルターはマネージド実装を使います。
互換性を重視する用途では
[backend の詳細](docs/README.detailed.ja.md#パフォーマンス)を先に確認してください。
tested RTX 4070 と 1 本の real PAL capture では、画質修正後の FP32 CUDA-full path は
Exact の見え方に大幅に近づきました。上の sustained matrix では、40 MSPS は CUDA
35.30 source fps、IPP 23.79（1.48x）、20 MSPS は 35.80 対 26.86（1.33x）でした。
同じ source を使った別の短い session では CUDA throughput が大幅に高かったため、
これは environment snapshot であり、後続 code だけが以前の CUDA/IPP 結果を逆転した証拠ではありません。各 variant の 2 回の
luma/chroma/JSON output は、その variant 内で byte-identical でした。default の
export-side dropout correction
を使い Exact と alignment した
79-frame lossless comparison の SSIM Y/U/V/All は
0.954905/0.988109/0.991285/0.972301、PSNR Y/U/V/average は
33.196867/41.243137/43.586266/35.699053 dB でした。manual inspection でも scene
content、colour、motion は非常に近く見えましたが、numerical equality は主張しません。
この結果は当該 hardware/capture に限定され、`cuda-fast` は experimental のままで CPU
numerical contract とも異なります。

<!-- SECTION: performance -->

## 最新の性能

これは同じ private local 40 MHz PAL VHS `.ldf` fixture を使う、startup cost を含む
`--start 100 --length 160` snapshot です。source filename は公開しません。
2026-08-12 の固定 Python reference 30 run を保持します。全 60 回の .NET 測定は
main commit `b893bf7` と後述する current RF chroma pass optimization を基にした同じ
self-contained .NET 11 Preview 7 candidate で 2026-08-26 にまとめて更新しました。
各 cell は 3 complete run を持ち、互換性と速度は別々に評価します。

<!-- LATEST_PERFORMANCE_BEGIN -->
| CLI mode（workers） | Python v0.4.0 | Python PR341 | Exact + v0.4.0 | Exact + current | IPP-fast + v0.4.0 | IPP-fast + current |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| default（5） | 52.811 s | 54.243 s | 11.598 s / 4.553x | 11.398 s / 4.759x | 10.230 s / 5.162x | 7.997 s / 6.783x |
| `--threads 1` | 57.067 s | 56.762 s | 32.969 s / 1.731x | 37.599 s / 1.510x | 22.629 s / 2.522x | 24.415 s / 2.325x |
| `--threads 5` | 52.920 s | 55.722 s | 11.773 s / 4.495x | 11.100 s / 5.020x | 10.101 s / 5.239x | 7.971 s / 6.991x |
| `--threads 10` | 52.965 s | 54.949 s | 9.040 s / 5.859x | 8.122 s / 6.765x | 8.391 s / 6.312x | 5.813 s / 9.453x |
| `--threads 20` | 53.555 s | 54.842 s | 7.310 s / 7.327x | 7.076 s / 7.751x | 6.919 s / 7.741x | 4.868 s / 11.265x |
<!-- LATEST_PERFORMANCE_END -->
<!-- LATEST_PERFORMANCE_PHASE159: kernel-ab-rounds=8 320-ab-pairs=3 1000-ab-pairs=3 public-cell-runs=60 tests=1615 -->
<!-- LATEST_PERFORMANCE_PHASE159_RUNS: dotnet-date=2026-08-26 dotnet-matrix-runs=60 dotnet-repeats=3 python-reference-date=2026-08-12 python-reference-runs=30 -->
<!-- LATEST_PERFORMANCE_PHASE159_EVIDENCE: kernel-old-new=28.025/16.166ms kernel-wall-gain=42.317% 1000-paired-wall-gain-median=0.5385% 1000-paired-cpu-gain-median=0.6860% compatibility-surfaces=8 -->
<!-- LATEST_PERFORMANCE_PHASE66: trace-runs=2 rejected-candidates=4 160-ab-pairs=2 500-ab-pairs=2 1000-ab-pairs=2 screening-matrix-runs=60 public-cell-runs=60 tests=1614 -->
<!-- LATEST_PERFORMANCE_PHASE66_RUNS: dotnet-date=2026-08-26 dotnet-matrix-runs=60 dotnet-repeats=3 python-reference-date=2026-08-12 python-reference-runs=30 -->
<!-- LATEST_PERFORMANCE_PHASE66_EVIDENCE: 1000-pairs=2 1000-combined-wall=60.344/58.614s 1000-wall-gain=2.87% 1000-combined-cpu=575.500/555.969s 1000-cpu-gain=3.39% low-worker-json-regression-caught=1 wrapped-sinc-tail-guard=1 linux-allocation-ci-fix=1 -->
<!-- LATEST_PERFORMANCE_PHASE63: trace-runs=1 rejected-candidates=6 short-ab-pairs=3 500-ab-pairs=3 1000-ab-pairs=3 thread-gate-runs=16 public-cell-runs=60 tests=1613 -->
<!-- LATEST_PERFORMANCE_PHASE63_RUNS: dotnet-date=2026-08-26 dotnet-matrix-runs=60 dotnet-repeats=3 python-reference-date=2026-08-12 python-reference-runs=30 -->
<!-- LATEST_PERFORMANCE_PHASE63_EVIDENCE: 1000-pairs=3 1000-independent-wall-medians=30.213/29.576s 1000-paired-wall-gain-median=1.35% 1000-independent-cpu-medians=290.719/279.297s 1000-paired-cpu-gain-median=3.93% t0-frames=160 t0-pairs=3 t0-independent-wall-medians=37.492/36.962s t0-paired-wall-gain-median=0.43% -->
<!-- LATEST_PERFORMANCE_RUNS: performance-snapshot-runs=90 dotnet-matrix-runs=60 dotnet-current-runs=30 python-reference-runs=30 dotnet-repeats=3 python-reference-date=2026-08-12 dotnet-v040-date=2026-08-26 dotnet-current-date=2026-08-26 phase22-200-ab-pairs=20 phase22-long-ab-pairs=8 phase22-thread-backend-runs=60 phase22-gc-traces=2 phase22-tests=1438 phase24-short-ab-pairs=6 phase24-long-ab-pairs=4 phase24-thread-gate-runs=12 phase24-tests=1442 phase25-public-cell-runs=15 phase25-public-ab-pairs=15 phase25-long-ab-pairs=3 phase25-thread-gate-runs=12 phase25-tests=1446 phase26-kernel-ab-pairs=8 phase26-long-ab-pairs=4 phase26-thread-backend-runs=36 phase26-public-cell-runs=30 phase26-tests=1447 phase27-kernel-ab-pairs=8 phase27-long-ab-pairs=8 phase27-thread-backend-runs=24 phase27-public-cell-runs=60 phase27-tests=1448 phase28-kernel-ab-pairs=8 phase28-long-ab-pairs=6 phase28-thread-backend-runs=24 phase28-intrinsic-runs=3 phase28-public-cell-runs=60 phase28-tests=1448 phase30-burst-kernel-runs=14 phase30-long-ab-pairs=3 phase30-thread-gate-runs=6 phase30-memory-runs=2 phase30-public-cell-runs=60 phase30-tests=1448 phase31-interleaved-ab-pairs=9 phase31-long-gate-runs=8 phase31-thread-backend-runs=24 phase31-memory-runs=4 phase31-public-cell-runs=60 phase31-tests=1459 phase32-vblank-short-ab-pairs=6 phase32-vblank-long-ab-pairs=2 phase32-thread-backend-runs=24 phase32-gc-traces=2 phase32-counter-runs=2 phase32-tests=1460 phase33-sync-list-short-ab-pairs=6 phase33-sync-list-long-ab-pairs=2 phase33-thread-backend-runs=24 phase33-gc-traces=1 phase33-memory-runs=4 phase33-public-cell-runs=60 phase33-tests=1463 phase42-public-cell-runs=60 phase42-tests=1609 phase52-current-short-ab-pairs=8 phase52-v040-short-ab-pairs=4 phase52-long-ab-pairs=2 phase52-public-cell-runs=60 phase52-intrinsic-runs=3 phase52-tests=1610 phase59-short-ab-pairs=3 phase59-500-ab-pairs=3 phase59-1000-ab-pairs=3 phase59-public-cell-runs=60 phase59-intrinsic-runs=2 phase59-tests=1610 phase60-short-ab-pairs=3 phase60-500-ab-pairs=2 phase60-1000-ab-pairs=2 phase60-thread-gate-runs=4 phase60-memory-runs=1 phase60-public-cell-runs=60 phase60-tests=1613 phase61-trace-runs=1 phase61-rejected-candidates=2 phase61-short-ab-pairs=3 phase61-500-ab-pairs=2 phase61-1000-ab-pairs=2 phase61-thread-gate-runs=6 phase61-memory-runs=1 phase61-public-cell-runs=60 phase61-intrinsic-runs=2 phase61-tests=1613 phase159-kernel-ab-rounds=8 phase159-320-ab-pairs=3 phase159-1000-ab-pairs=3 phase159-public-cell-runs=60 phase159-tests=1615 python-v040-runs=15 python-v040-hashes=15 python-pr341-runs=15 python-pr341-hashes=1 -->

各 .NET cell は wall-time median と profile が対応する Python 列に対する speedup の順で、
default は **5 workers** です。3-run range は
[詳細な性能リファレンス](docs/README.detailed.ja.md#パフォーマンス)にあります。ratio は
分子の Python time と分母の .NET time の両方で動き、別 fixture/window の過去表とも
直接比較できません。causal regression は、過去の ratio cell ではなく同時刻の .NET
revision A/B で判断します。

current candidate は最初の float32 quantization を既存の `current` RF chroma roll/DC
pass に融合し、最後の centering conversion を vectorize します。32,768-sample kernel の
1,000 call は 28.025 から 16.166 ms へ 42.317% 短縮しました。opposite-order の
1,000-frame Exact `current --threads 20` 3 pair は 8 compatibility surface をすべて維持し、
paired median の wall/CPU gain は 0.5385%/0.6860% でした。memory は bounded でしたが、
削減は主張しません。

更新した 60-run Exact/IPP-fast matrix は、各 cell と worker setting 間で luma、chroma、
raw JSON、stdout、normalized stderr/log、ordered `fileLoc` の各 hash を 1 つに維持しました。
当時の標準 xUnit v3 suite は **1,615** tests を discover し、1,612 passed、expected
environment skip は 3 でした。

更新した各 .NET profile/thread cell は 3 run 内で deterministic でした。固定 reference の
merged Python PR341 も deterministic でした。Python v0.4.0 は 15 run で 15 種類の luma、
chroma、JSON、normalized-log hash を生成したため、strict oracle は引き続き Python
v0.4.0 `g4315520 --threads 0` です。command、range、binary hash、memory bound、過去の測定は
[詳細な性能リファレンス](docs/README.detailed.ja.md#パフォーマンス)にあります。

<!-- SECTION: compatibility -->

## 互換性の状態

主要な decode pipeline、streaming output、recovery behavior、CLI surface は
実装済みです。focused test と real-RF gate は luma、chroma、JSON、ordered
`fileLoc`、stdout、normalized stderr/log、determinism、bounded memory を
検証します。まれな capture と option interaction は引き続き検証中であり、
build success や同じ file size だけを互換性の証明とはしません。

TBC、chroma、JSON、log は decode 中も concurrent read できるため、対応する
preview tool は writer を止めずに partial output を確認できます。

native-input route では、40 kHz mono PCM16 かつ total sample count が
`Int32.MaxValue` 以下の direct raw `fLaC` `.ldf`/`.flac` input に bundled
libsndfile を使います。通常の parallel VHS decode は、seek table のない厳密に
gate した oversized fixed-block raw FLAC にも libsndfile を使えます。integer mapping
は固定した FFmpeg/PyAV の frame start と rewind/restart boundary を再現し、失敗時は
同じ logical sample から一方向に FFmpeg へ fallback します。`--threads 0/1`、
debug-plot/GNU Radio AFE mode、nonzero `--sharpness`、他 command family、default VHS
`.flac`、全 CVBS、Ogg/FLAC、stereo、PCM24、他 sample rate、未完了または非 eligible
header は FFmpeg を維持します。

<!-- SECTION: build -->

## Build と test

固定 SDK は .NET `11.0.100` です。

```powershell
dotnet restore VHSDecodeDotNet.slnx
dotnet build VHSDecodeDotNet.slnx -c Release --no-restore
dotnet test --solution VHSDecodeDotNet.slnx -c Release --no-build --no-restore
```

マネージドコードのテストは、ネイティブライブラリ、FFmpeg、Preview、
子プロセス用テストホストを用意せずに単独で実行できます。

```powershell
dotnet test --project tests/VHSDecode.Managed.Tests/VHSDecode.Managed.Tests.csproj -c Release
```

Visual Studio 2026 で `VHSDecodeDotNet.slnx` を開くと、build、debug、
Test Explorer からの xUnit v3 実行ができます。

Ubuntu 22.04 x64 で native build、全 test、multi-file publish、reproducible tar、
最終展開 tar smoke を一括実行する command は次のとおりです。

```bash
pwsh ./tools/build-linux-x64-release.ps1
```

<!-- SECTION: detail -->

## 詳細情報

- [日本語の詳細リファレンス](docs/README.detailed.ja.md)
- [互換性の根拠](docs/COMPATIBILITY_EVIDENCE.md)
- [English overview](README.md)
- [简体中文概览](README.zh-CN.md)

<!-- SECTION: license -->

## ライセンス

GPL-3.0。[`LICENSE`](LICENSE) を参照してください。
