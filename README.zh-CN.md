# vhs-decode-dotnet

[English](README.md) | **[简体中文](README.zh-CN.md)** | [日本語](README.ja.md)

<!-- README_SYNC: 2026-11-13.01 -->

这是 [`oyvindln/vhs-decode`](https://github.com/oyvindln/vhs-decode)
中解码相关部分的 .NET 11 重写，兼容目标为上游 release `v0.4.0`、commit
`43155200da87c0d49eb37d8ec09b1372075ee8e4`。

当前 .NET 移植版发布为 [`v0.4.0-3.0.0`](https://github.com/JunliangRen/vhs-decode-dotnet/releases/tag/v0.4.0-3.0.0)（应用版本 `3.0.0`）。
x64 二进制文件需要支持 SSE4.2 和 POPCNT 的 [x86-64-v2 CPU](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime#updated-minimum-hardware-requirements)。

[LD EFM 缓冲区复用的测量与边界](docs/LD_PERFORMANCE_V16.md)。

> [!IMPORTANT]
> 这仍是持续进行中的兼容性移植。顶层解码路径已经实现并经过大量测试，但尚未声称
> 每一种真实采集和罕见参数组合都已做到逐字节一致。

完整兼容矩阵、实现细节、历次性能数据、验证证据和剩余差距请查看
**[中文详细说明](docs/README.detailed.zh-CN.md)**。

## 目录

- [项目概览](#项目概览)
- [快速开始](#快速开始)
- [行为配置与后端](#行为配置与后端)
- [最新性能](#最新性能)
- [兼容性状态](#兼容性状态)
- [构建与测试](#构建与测试)

<!-- SECTION: overview -->

## 项目概览

- 只实现解码部分：VHS、CVBS、LaserDisc 和 HiFi。
- 以 release 4.0 的命令、参数、别名、默认值、诊断和输出生命周期为兼容目标。
- VHS 家族包括 VHS/S-VHS、Betamax、Video8/Hi8、U-matic、Type C、EIAJ
  以及上游支持的 PAL/NTSC 变体。
- TBC 工具、双击启动的用户 GUI 和开发者绘图窗口明确不在范围内。
- Visual Studio 2026 `.slnx` 包含 **2,660** 项标准 xUnit v3 测试；测试可在
  Test Explorer 中查看，也可用 `dotnet test` 运行。

<!-- SECTION: start -->

## 快速开始

从 [GitHub Releases](https://github.com/JunliangRen/vhs-decode-dotnet/releases)
下载当前仅含二进制文件的 Windows x64 包。发布包以单文件 `decode.exe` 为主。

```powershell
decode.exe vhs [upstream options] input.lds output
decode.exe cvbs [upstream options] input.lds output
decode.exe ld [upstream options] input.lds output
decode.exe hifi [upstream options] input.lds output.wav
```

NTSC Betamax HiFi 使用 `decode.exe hifi --betamax --ntsc -f 40 input.flac output.flac`。
默认 48kHz 输出已启用实验频响与动态补偿；输入采样率和可选控制见
[NTSC Betamax HiFi 说明](docs/ntsc-betamax-hifi.md)。

同时支持 `vhs-decode.exe`、`ld-decode.exe` 等独立命令别名。使用
`decode.exe <command> --help` 查看完整兼容参数。

发布工作流还会生成自包含、多文件的 glibc `linux-x64` tar。Linux 包支持 `ipp-fast` 和 `exact`，并内置 Linux 版 SQLite、libsndfile、libsoxr
和 IPP 原生资产，并明确排除
Windows IPP/CUDA DLL。安装 FFmpeg 与文档列出的系统库后即可运行：

```bash
tar -xzf vhs-decode-dotnet-linux-x64.tar.gz
cd vhs-decode-dotnet-linux-x64
./vhs-decode --pal --dsp-backend exact input.lds output
```

GLIBC 2.34 基线、系统 C++ 运行库、非 Ubuntu 发行版门禁、校验值和构建来源见
[Linux x64 发布说明](docs/LINUX_X64.md)。不支持 32 位 x86、ARM/ARM64 或 musl。

### 可拖动的 RF 预览服务器

VHS 可运行 `decode.exe vhs --preview-server --pal input.lds`，LaserDisc
可运行 `decode.exe ld --preview-server --pal input.ldf`。命令会输出仅监听
loopback 的网页播放器地址，以及标准 HLS/fMP4 播放列表地址。默认从
`127.0.0.1:8080` 开始，若被占用则逐一尝试到 `8180`；显式 `--preview-port` 会严格使用
指定端口，而 `--preview-port 0` 仍表示由系统分配动态端口。不需要输出基名，
也不会生成 TBC、JSON、SQLite、EFM、音频或解码日志文件。

这是用于定位内容的低精度模式：通过轻量 4fSC 一维解调保留彩色，并从相邻 burst
行检测 PAL V-switch，以避免四场色相闪烁；默认执行快速 dropout 遮盖，跳过音频以及
正式导出使用的高成本 comb/修复阶段；每个 2 秒窗口会
连续解码完整的时间轴帧数。静音网页播放器会自动开始播放，并维持两个窗口的前瞻
缓冲。输入的 top-field-first 场会按场率反交错：NTSC 固定输出逐行 640x480、
60000/1001 fps，PAL 固定输出逐行 768x576、50 fps。启动时会依次实际验证完整的
fMP4 管线：CUDA YADIF + NVENC、QSV advanced VPP + QSV、CPU YADIF + AMF，最后
是 CPU YADIF + libx264。`--preview-crf` 接受 0 到 51，默认 31；硬件编码器会映射到
最接近的质量/QP 控制，因此不同后端的码率并不完全相同。符合条件的原生 40 MSPS
PAL/NTSC VHS 预览会先做轻量 CUDA 驱动/设备探测；这一步不会加载 cuFFT、创建 CUDA
上下文或初始化 NVENC。设备通过后才尝试一次完整 CUDA/cuFFT/NVENC 初始化。探测或完整
启动不可用时，依次回退到 `ipp-fast` 和可移植托管后端；其他预览输入直接采用同一套
IPP→托管 CPU 顺序。标准 40 MSPS VHS 预览还会先经过固定的
抗混叠滤波，再以内部 20 MSPS RF 解码；原生 20 MSPS VHS 输入保持 20 MSPS，
也就是说，受支持的 VHS preview 路径等价于强制启用完整解码的
`--decode-at-20msps`。完整 VHS 解码可在 `ipp-fast`、`cuda-fast` 或 `approx-fast` 下显式启用该参数；
Exact、S-VHS、其他磁带格式与 LaserDisc 仍维持原有采样率行为。启动输出会明确显示所选视频管线、
IPP-FAST 是否初始化成功、实际解码线程数，并分别用窗口编号行与实时 FPS 行原地刷新。
系统需要
能找到具有至少一条可用管线的 FFmpeg；也可通过 `VHSDECODE_FFMPEG` 和
`VHSDECODE_FFPROBE` 指定路径。

因此，兼容机器上的原生 40 MSPS PAL/NTSC VHS 会自动选择独立 GPU 预览路径；也可用
下面的写法显式锁定该路径：

```powershell
decode.exe vhs --preview-server --dsp-backend cuda-fast --pal input.ldf
```

这条路径会在多个窗口间复用同一个 CUDA 上下文，并在 GPU 上完成带抗混叠的
40→20 MSPS 降采样、同步、FM/色度/dropout 处理、NV12 bob 反交错和 NVENC H.264
编码。渲染器直接写入 block-linear NV12 CUDA array，NVENC 注册该 array，省去 pitch-linear
转换。每个有界 RF 批次只上传一次，整帧亮度、色度和 NV12
不会下载回主存；跨越主机/显存边界的只有少量同步/场序控制元数据和压缩 H.264 packet。
FFmpeg 仅负责将 H.264 copy-mux 为 HLS/fMP4。显式指定
`--dsp-backend cuda-fast` 时要求兼容的 NVIDIA GPU，失败不会回退到 CPU 预览或其他编码器；
默认自动选择只在 GPU 启动失败时回退，预览会话启动后不会中途切换后端。现有 GPU bob
反交错逻辑保持不变；仅预览路径会在同一有界批次内
用干净的异奇偶场替换 dropout，并使用每次 seek 窗口都会重置的一场 75/25 当前/前场色度
混合。

2026-08-20 的本机持续资源矩阵使用同一份真实 40 MSPS PAL 采集、Intel Core Ultra 7 265K
（20 个逻辑处理器）与 RTX 4070。前五行来自源提交 `41bfd92`，修正后的 IPP preview 行来自
`1fb1455`。每行是两次独立启动进程的平均值，括号内为两次实测源帧率范围。

| 路径 | 源 fps（范围） | `decode.exe` CPU | 整机 CPU | GPU SM 平均/峰值 | NVENC 平均/峰值 | GPU 显存峰值 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 完整 CUDA 40 MSPS | 35.30（35.28-35.33） | 10.81% / 2.16 核 | 33.89% | 32.44% / 72% | 0% / 0% | 7,038 MiB |
| 完整 IPP 40 MSPS | 23.79（23.71-23.87） | 22.15% / 4.43 核 | 28.76% | 0.10% / 4% | 0% / 0% | 3,102 MiB |
| 完整 CUDA 20 MSPS | 35.80（35.60-35.99） | 10.92% / 2.18 核 | 34.74% | 27.67% / 54% | 0% / 0% | 5,288 MiB |
| 完整 IPP 20 MSPS | 26.86（26.25-27.48） | 24.19% / 4.84 核 | 48.39% | 0% / 0% | 0% / 0% | 3,102 MiB |
| 预览 CUDA 20 MSPS | 47.03（46.59-47.48） | 4.06% / 0.81 核 | 24.75% | 26.91% / 61% | 3.12% / 8% | 4,795 MiB |
| 预览 IPP 20 MSPS | 34.33（34.05-34.61） | 24.66% / 4.93 核 | 43.85% | 1.52% / 9% | 1.48% / 4% | 3,292 MiB |

完整解码每轮请求 500 个源帧，并核对输出恰好 1,000 场；预览在单独冷启动 W5 后，
每轮请求 20 个不同的两秒窗口，即 1,000 个源帧。这里的 fps 是源帧率，不会把两个输出
场或 bob 帧重复计数。进程 CPU 按 20 个逻辑处理器归一化；整机 CPU 还包含 FFmpeg、
驱动、采样器与其他系统负载。GPU 数据来自全局 100 ms NVML 采样。前五行的空闲基线为
整机 CPU 5.05%、GPU SM 0%、NVENC 0%、显存 3,103 MiB；单独修正的 IPP preview 行
使用整机 CPU 6.85%、显存 3,110 MiB 的基线。CUDA 在完整
40、完整 20 与预览 20 中的源帧吞吐分别为 IPP 的 1.48x、1.33x 与 1.37x。完整方法见
[详细性能说明](docs/README.detailed.zh-CN.md#当前-ippcuda-资源矩阵)。

最终源码的五窗口画质复测使用了修正后的 IPP 坐标。为一场对齐而裁掉 IPP 的首个输出帧
后，默认 CUDA preview 的平均 SSIM Y/U/V/All 为
0.914657/0.957361/0.966698/0.930448。强制 line-phase guard 的综合平均为 0.926692，
同时关闭跨场 dropout 与色度稳定时为 0.922357；默认方案在每个测试窗口中都更高。
这些数字只适用于该采集与硬件，不代表与 Exact 等价。

<!-- SECTION: profiles -->

## 行为配置与后端

`--compat-version` 选择上游行为：

| 值 | 含义 |
| --- | --- |
| `v0.4.0` | 默认值，目标是固定的 Python release 行为。 |
| `current` | 显式启用以上游 `a801063` 为目标的 VHS 同步和 color-under 处理。 |

PAL 和 NTSC 的 VHS、S-VHS 文件解码可将 `cuda-fast` 与 `current` 一起使用，支持
20 或 40 MSPS RF 输入。RF 变换在 CUDA 上以 FP64 执行，同步、TBC 和色度共用托管管线。

严格兼容基准是 Python v0.4.0 commit `g4315520` 的 `--threads 0` 输出。
Python 原版在不同 worker 数下的输出哈希并不稳定，因此 Python 多线程结果只用于
速度比较，不作为逐字节 oracle。

原生 macOS ARM64 的 VHS 文件解码和 CPU 文件预览优先使用 `vdsp-fast`。原生 Linux 和 Windows ARM64 在
Arm Performance Libraries 可用时优先使用 `armpl-fast`。x64 上的 VHS
和 LaserDisc 文件解码，以及采用正交解调的 VHS/8mm HiFi，在 IPP 可用时优先使用
`ipp-fast`。自动选择在相应运行库不可用时回退到 `exact`。CVBS、Betamax HiFi 和
Hilbert HiFi 默认使用 `exact`。x64 的 CVBS 文件解码可显式选择 `ipp-fast` 执行实数 FFT。
显式选择 `ipp-fast`、`vdsp-fast` 或 `armpl-fast` 时需要对应的原生
运行库。VHS 的 `current` 配置可使用 `--skip_vbi_dod`，从场的第一条有效行开始检测 dropout。

| 值 | 含义 |
| --- | --- |
| `exact` | 适合兼容性敏感解码的托管路径。 |
| `vdsp-fast` | 原生 macOS ARM64 的 VHS RF 后端，通过 Accelerate 执行双精度实数 FFT。 |
| `armpl-fast` | 原生 Linux 和 Windows ARM64 的 VHS RF 后端，通过 ArmPL 执行双精度实数 FFT。自定义安装可用 `ARMPL_DIR` 或 `VHSDECODE_ARMPL_LIBRARY` 指定位置。 |
| `ipp-fast` | 实验性的 Windows x64 和 Linux x64/glibc VHS 与 LaserDisc real-RF 路径，使用 Intel IPP；可能改变浮点位。 |
| `cuda-fast` | 实验性的 Windows x64 NVIDIA CUDA 13 后端。PAL/NTSC VHS 在 `v0.4.0` 下使用全信号 GPU 路径，`--decode-at-20msps` 可在 GPU 上执行 40→20。新版 `current` 使用 CUDA FP64 RF 变换和托管场处理，40→20 由托管输入路径完成。 |
| `approx-fast` | 仅支持 VHS 的实验 FP32 路径，可选择 TBC 重采样器和精度契约。默认 `balanced` 保持既有 v1/v2 行为；显式 `aggressive` 使用更快、但有意舍弃部分数值精度的 field-FP32/burst-IQ-prefix/chroma-FFT v6 契约。暂不支持非零 RF high boost。 |

完整 NTSC LaserDisc 文件解码可用 CUDA 处理 EFM 数字音频和符合条件的 FM 解调后视频滤波。

```powershell
decode.exe ld --dsp-backend cuda-fast --ntsc input.ldf output
```

此模式要求标准 NTSC 40 MSPS RF、启用掉码检测、至少两个解码线程，以及兼容的 NVIDIA GPU 和 CUDA 桥接。CUDA 在符合条件的 20–22 块批次中执行 FM 解调后的视频滤波。使用 `--noEFM` 时，非空解码需要至少一个 CUDA 视频批次。RF 解调、模拟音频、场处理和批次以外的视频由 CPU Exact 处理。成功完成后报告视频的 GPU 块数，并在启用 EFM 时报告 EFM 的 GPU 块数。两条 GPU 路径均使用 FP64 cuFFT，舍入边界处的样本可能不同。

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

`--approx-resampler sinc16|catmull-rom4` 和
`--approx-precision balanced|aggressive` 都仅适用于 `approx-fast`；与其他后端
组合时会明确拒绝，而不是忽略。Approx 是独立于 `exact` 和 `ipp-fast` 的数值契约；
需要 release 兼容或逐字节敏感的输出时应使用 `exact`。

省略 `--approx-precision` 时默认选择 `balanced`，其行为不变：省略重采样器或显式
选择 `sinc16` 会保持 `vhs-rf-transform-f32-v1`；显式选择 `catmull-rom4` 则使用
`vhs-rf-transform-f32-catmull-rom4-v2`，仅把最终亮度/色度 TBC 重采样改为 4-tap
FP32 Catmull-Rom，同步与相位分析使用的行 prefix 仍走 sinc。

显式 `aggressive` 使用
`vhs-rf-transform-field-f32-catmull-rom4-burst-iq-prefix-chroma-fft-v6`。
它要求 `--compat-version current`、`--approx-resampler catmull-rom4` 和
40 MSPS 解码。该路径会让场同步的 `VideoLowPass`、其 9-tap
boxcar 和边缘扫描保持 FP32；同时舍弃 `current` 色度 burst Tune
的 32 次非线性迭代，直接采用由 float32 乘积导出的 I/Q 相位、幅度和
DC 初估，将 burst 频率保持在标称值，并让色度相位分析的逐行前缀使用
4-tap Catmull-Rom，而不是 16-tap sinc。

v6 色度阶段会复用已驻留的输入 RFFT，将其 half-spectrum 与零相位
`ChromaBurst |H|²` 响应相乘，再通过 IRFFT 直接写入 float32 色度缓冲区。
相对旧的 SOS 前后向 `filtfilt` 路径，这是明确的有损数值契约，包括不同的
FP32 舍入和块边界行为；Exact 与 Balanced 保持不变。AFC/`--cafc`、
色度或视频 notch、`--export_raw_tbc`、非 color-under 格式、缺少标准色度滤波器的
配置，以及其他必须走旧色度路径的选项都会 fail closed，不会局部回退。
Aggressive 精度不会自动关闭 CTI；`--cti_mix 0` 是独立选项。这里不承诺固定提速
或主观画质等价；应按目标线程数，对同一输入执行完整的 balanced/aggressive A/B，
同时检查 TBC、色度、JSON、有序场和 `fileLoc`。

`--decode-at-20msps` 是面向 VHS 预览画质的模式，不保证与 Exact 等价。40 MSPS
源会先经过抗混叠滤波，再按内部 20 MSPS 解码；原生 20 MSPS 输入不会再次降采样。
TBC 元数据的 `fileLoc` 仍使用原始输入采样点坐标。
这是预览画质级的采样率选择，不是保证提速的开关。本机当前包含启动开销的 500 帧
门禁中，20 MSPS 让 CUDA 吞吐提高 1.40%、IPP 提高 12.91%。较早的 100 帧短门禁
曾测得 IPP 变慢 6.83%，原因是固定启动与降采样开销在短请求中占主导；完整解码前仍应
按目标采集与实际任务长度做基准。

默认 Windows 发布包保留小型 CUDA-fast 桥接，但不再内嵌 271 MiB 的 cuFFT DLL。
显式使用 `--dsp-backend cuda-fast`，或符合条件的默认 VHS 预览通过轻量驱动/设备探测后，
才会查找兼容的 CUDA 13/cuFFT 12；若本机
没有，程序会先确认 NVIDIA 驱动可用，再下载 NVIDIA 固定的 202.2 MiB 可再分发包，
对压缩包和 DLL 分别做 SHA-256 校验，并只安装一次到
`%LOCALAPPDATA%\vhs-decode-dotnet\cuda\cufft`。轻量探测失败时不会进入 runtime 解析器或
访问网络；Exact、IPP 以及自动 CUDA 支持面之外的 preview 输入同样保持离线。离线/系统 runtime 可用
`VHSDECODE_CUDA_RUNTIME_PATH` 指定；
`VHSDECODE_CUDA_CACHE_PATH` 可更改缓存根目录，
`VHSDECODE_CUDA_AUTO_DOWNLOAD=0` 可关闭自动下载。

LaserDisc 的视频、EFM 与模拟音频 full-complex FFT 阶段现已接入 IPP。
VHS/8mm HiFi 的 `ipp-fast` 通过查表和 IPP 内核加速 FM 相位，载波滤波继续使用托管实现。
兼容性敏感场景启用 IPP 或 CUDA 前请阅读
[详细后端说明](docs/README.detailed.zh-CN.md#性能)。在本机 RTX 4070 和一份真实 PAL
采集上，修正画质后的 FP32 CUDA-full 路径在观感上已明显接近 Exact。上面的持续矩阵中，
40 MSPS 下 CUDA 为 35.30 源 fps、IPP 为 23.79（1.48x）；20 MSPS 下为 35.80 对
26.86（1.33x）。另一次使用相同源码的短时测试得到明显更高的 CUDA 吞吐，因此这些数字
只是环境快照，不能证明后续代码本身逆转了较早的 CUDA/IPP 结果。每个变体各自两次生成的亮度、色度和 JSON
都逐字节相同。采用默认导出侧 dropout 补偿后，与 Exact
对齐的 79 帧无损比较得到 SSIM
Y/U/V/All = 0.954905/0.988109/0.991285/0.972301，PSNR Y/U/V/平均值为
33.196867/41.243137/43.586266/35.699053 dB；人工检查确认场景内容、色彩和运动观感
非常接近，但不声明数值相等。这个结果只适用于该硬件与采集；`cuda-fast` 仍是实验后端，
也不采用 CPU 路径的数值契约。

<!-- SECTION: performance -->

## 最新性能

这是同一份私有本地 40 MHz PAL VHS `.ldf` 夹具上使用
`--start 100 --length 160` 的含启动开销快照，且不会公开源文件名。表中保留了
2026-08-12 的 30 次固定 Python 参考测量。全部 60 次 .NET 测量已在 2026-08-26
用基于 main commit `b893bf7` 并包含下述 current RF 色度 pass 优化的同一个
.NET 11 Preview 7 自包含候选二进制同时刷新。每个单元格均有三次完整运行；
兼容性结论与速度数据分开判断。

<!-- LATEST_PERFORMANCE_BEGIN -->
| CLI 模式（workers） | Python v0.4.0 | Python PR341 | Exact + v0.4.0 | Exact + current | IPP-fast + v0.4.0 | IPP-fast + current |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 默认（5） | 52.811 s | 54.243 s | 11.598 s / 4.553x | 11.398 s / 4.759x | 10.230 s / 5.162x | 7.997 s / 6.783x |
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

每个 .NET 单元格依次给出墙钟中位数和相对同 profile Python 列的倍速；默认实际
使用 **5 个 workers**。三次运行范围见[详细性能说明](docs/README.detailed.zh-CN.md#性能)。
倍数会随作为分子的 Python 时间和作为分母的 .NET 时间一起变化，使用其他夹具或窗口的历史表格
也不能直接横向比较。判断因果回退时使用同一时刻的 .NET 版本配对 A/B，而不是旧表倍数。

当前候选把第一次 float32 量化融合进既有的 `current` RF 色度 roll/DC pass，并将
最终居中转换向量化。32,768 样本内核运行 1,000 次的耗时从 28.025 ms 降至
16.166 ms（42.317%）。三组正反顺序的 1,000 帧 Exact `current --threads 20`
配对保持全部八项兼容表面一致；配对墙钟与 CPU 中位提升分别为 0.5385% 和
0.6860%。内存保持有界，但不宣称有所降低。

刷新后的 60 次 Exact/IPP-fast 矩阵在每个单元格以及跨 worker 设置都只产生一套
亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` hash。
该性能检查点的 xUnit v3 套件共发现 **1,615** 项测试，其中 1,612 项通过、3 项因环境不可用按预期跳过。

刷新后的每个 .NET profile/线程单元格在三轮内都保持确定性。固定参考集中的 Python
PR341 保持确定；Python v0.4.0 的 15 次运行产生了 15 套不同的亮度、色度、JSON 和
归一化日志 hash，因此严格 oracle 仍是 Python v0.4.0 `g4315520 --threads 0`。
命令、范围、二进制 hash、内存边界和历史测量见
[详细性能说明](docs/README.detailed.zh-CN.md#性能)。

<!-- SECTION: compatibility -->

## 兼容性状态

主要解码流水线、流式输出、恢复行为和 CLI 表面已经实现。聚焦测试和真实 RF 门禁
覆盖亮度、色度、JSON、有序 `fileLoc`、stdout、归一化 stderr/日志、确定性和
有界内存。罕见采集和少见参数组合仍在持续验证，因此构建成功或文件大小相同都不
等同于兼容性证明。

TBC、色度、JSON 和日志文件允许在解码期间并发读取，兼容的预览工具可以检查
部分输出而不会阻塞写入。

在原生输入路径上，40 kHz、单声道 PCM16 且总样本数不超过 `Int32.MaxValue` 的
直接 raw `fLaC` `.ldf`/`.flac` 使用内置 libsndfile。普通并行 VHS 解码还可对经过
严格门控、无 seek table 的超大 fixed-block raw FLAC 使用 libsndfile；纯整数映射会
复现固定 FFmpeg/PyAV 版本的帧起点与回退/重启边界，任何失败都从同一逻辑样本单向
切回 FFmpeg。`--threads 0/1`、debug-plot 和 GNU Radio AFE 模式、非零 `--sharpness`、
其他命令族、默认 VHS `.flac`、全部 CVBS、Ogg/FLAC、立体声、PCM24、其他采样率以及
未完成或不符合条件的文件头继续使用 FFmpeg。

<!-- SECTION: build -->

## 构建与测试

项目固定使用 .NET SDK `11.0.100`。

```powershell
dotnet restore VHSDecodeDotNet.slnx
dotnet build VHSDecodeDotNet.slnx -c Release --no-restore
dotnet test --solution VHSDecodeDotNet.slnx -c Release --no-build --no-restore
```

纯托管测试可以单独运行，无需准备原生后端库、FFmpeg、Preview 或子进程测试宿主。

```powershell
dotnet test --project tests/VHSDecode.Managed.Tests/VHSDecode.Managed.Tests.csproj -c Release
```

在 Visual Studio 2026 中打开 `VHSDecodeDotNet.slnx`，即可构建、调试并通过
Test Explorer 运行 xUnit v3 测试。

在 Ubuntu 22.04 x64 上，原生库构建、全量测试、多文件发布、可复现 tar 和最终解包
smoke 的完整流水线为：

```bash
pwsh ./tools/build-linux-x64-release.ps1
```

<!-- SECTION: detail -->

## 详细资料

- [中文详细说明](docs/README.detailed.zh-CN.md)
- [兼容性证据](docs/COMPATIBILITY_EVIDENCE.md)
- [English overview](README.md)
- [日本語概要](README.ja.md)

<!-- SECTION: license -->

## 许可证

GPL-3.0。参见 [`LICENSE`](LICENSE)。
