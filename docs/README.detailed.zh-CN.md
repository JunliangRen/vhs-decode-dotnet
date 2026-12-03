# vhs-decode-dotnet 详细说明

[项目首页](../README.zh-CN.md)

[English](README.detailed.md) | **[简体中文](README.detailed.zh-CN.md)** | [日本語](README.detailed.ja.md)

<!-- README_SYNC: 2026-11-13.01 -->

这是 [`oyvindln/vhs-decode`](https://github.com/oyvindln/vhs-decode)
中解码相关部分的 .NET 11 重写，当前以 release `v0.4.0`、commit
`43155200da87c0d49eb37d8ec09b1372075ee8e4` 为兼容基线。

当前 .NET 移植版发布为 [`v0.4.0-3.0.0`](https://github.com/JunliangRen/vhs-decode-dotnet/releases/tag/v0.4.0-3.0.0)（应用版本 `3.0.0`）。

[LD EFM 缓冲区复用的测量与边界](LD_PERFORMANCE_V16.md)。

> [!IMPORTANT]
> 这是仍在进行中的兼容性移植。顶层解码路径已经实现并经过大量测试，
> 但项目目前还不声称每一种真实采集和罕见参数组合都已做到逐字节一致。

> [!NOTE]
> `--dsp-backend ipp-fast` 是本 .NET 移植相对上游新增的实验参数，上游
> `oyvindln/vhs-decode` v0.4.0 中没有该参数。在两个 400 帧 VHS 实拍样本、
> `--threads 5` 的测试中，端到端速度约提升 5%。NTSC-J 的亮度、色度、JSON、
> `fileLoc`、stdout 和归一化日志均为 0 差异；PAL 的 JSON 和全部 800 个
> `fileLoc` 也为 0 差异，但亮度有 0.000794%、色度有 0.003226% 的样本不同
> （合计约 0.00201%），且所有差异都集中在 800 个场中的一个严重损坏场。
> 兼容性敏感的解码可显式使用 `--dsp-backend exact`。

## 目录

- [范围](#范围)
- [当前状态](#当前状态)
- [兼容性覆盖](#兼容性覆盖)
- [上游行为配置](#上游行为配置)
- [性能](#性能)
- [构建和测试](#构建和测试)
- [使用方法](#使用方法)
- [输出和实时预览](#输出和实时预览)
- [验证](#验证)
- [剩余工作](#剩余工作)
- [详细证据](#详细证据)
- [许可证](#许可证)

<!-- SECTION: scope -->

## 范围

本项目只实现以下解码程序：

- `decode.py vhs`
- `decode.py cvbs`
- `decode.py ld`
- `decode.py hifi`
- 与 `vhs-decode`、`cvbs-decode`、`ld-decode` 和
  `hifi-decode` 等价的独立命令别名

以下内容明确不在当前范围内：

- TBC 工具以及无关的辅助程序
- 双击原版 decode 后出现的用户操作 GUI
- Matplotlib `--debug_plot` 窗口和 line-profiler 的界面/报告渲染
- 解码流水线本身不需要的滤波器调节界面

如果上游命令行兼容性需要，引用这些工具的解码参数仍会被正确解析。

<!-- SECTION: status -->

## 当前状态

| 区域 | 状态 | 当前边界 |
| --- | --- | --- |
| 解决方案和测试 | 已实现 | .NET 11 `.slnx`；标准 xUnit v3 测试可在 Visual Studio Test Explorer 和 `dotnet test` 中使用。 |
| CLI 和参数 | 已实现并做快照测试 | facade 与独立命令的帮助、别名、默认值、校验、诊断和退出行为以 v0.4.0 为目标。 |
| 上游行为配置 | 分阶段实现 | `v0.4.0` 仍是默认值。显式启用的 `current` 配置以上游 `a801063` 的 VHS 同步和 color-under 处理为目标。 |
| VHS 与磁带格式 | 已实现；仍有罕见采集差距 | VHS、S-VHS、Betamax、Video8/Hi8、U-matic、Type C、EIAJ 及支持的 PAL/NTSC 变体共用 release 兼容解码路径。 |
| CVBS | 已实现 release 支持的系统 | PAL 和 NTSC 路径可运行；少见的 vblank 与跨参数组合仍需更多真实采集夹具。 |
| LaserDisc | 已实现；仍有罕见采集差距 | 视频、VBI、EFM、模拟音频、AC3、RF-TBC、元数据、恢复和 PAL/NTSC 路径均已连接。 |
| HiFi | 已实现；仍需更多真实采集验证 | 类型化 v0.4.0 CLI、有界并行解码、后处理、WAV/FLAC 输出、预览和 GNU Radio 模式均已连接；一个有界的 4 秒 NTSC Betamax 显式载波门禁已匹配 Python 的 WAV 字节及 FLAC 解码 PCM。 |
| 输入 | 已广泛实现 | 已覆盖原始输入、由内置 libsndfile 严格门控的直接 raw FLAC，以及常见的 FFmpeg/PyAV 等价容器路径；罕见 codec 和时间戳情况仍有差距。 |
| 输出与恢复 | 已实现；仍有边缘情况 | 已覆盖流式 TBC/音频输出、JSON 快照、SQLite、日志、磁盘空间处理和恢复顺序。 |
| 交互式 UI | 不在范围内 | 解码用户界面和开发者绘图/报告窗口不会实现。 |

“已实现”表示运行路径存在且有针对性的兼容性测试，并不表示所有可能的
采集都已经证明完全一致。

<!-- SECTION: coverage -->

## 兼容性覆盖

### 命令和参数

- 传统 `Program.Main` 入口和 `decode.py` 风格的分发。
- `decode.exe`、`vhs-decode.exe`、`cvbs-decode.exe`、
  `ld-decode.exe` 和 `hifi-decode.exe` apphost。
- Release 4.0 的参数名称、别名、默认值、位置参数、帮助文本、校验顺序、
  Python 风格数值行为和错误格式。
- 支持的磁带格式和颜色系统对应的 VHS 格式目录及参数文件。
- 标准输入/输出行为和与上游兼容的文件校验。

### 解码流水线

- RF 滤波、FM 解调、同步和电平检测、line-zero 恢复、场奇偶性、
  HSync 精修、TBC 重采样、掉点检测、色度、wow 校正、AGC 和元数据生成。
- `--use_saved_levels` 会复用上一场同步电平、在复用失败时重新检测，
  并在当前 VHS 场至少出现 30 个行定位错误时强制下一场执行完整检测，
  与 v0.4.0 的状态行为一致。
- VHS/S-VHS/Betamax/Video8/Hi8/U-matic/Type C/EIAJ 路由，以及上游
  release 4.0 所支持的 PAL、NTSC、PAL-M、PAL-N、MESECAM、NTSC-J、
  405-line 和 819-line 兼容路径。
- LaserDisc VBI、CAV/CLV 解释、模拟音频、EFM/pre-EFM、AC3、自动 MTF、
  AGC、VITS、播放器跳跃检测和恢复状态。
- HiFi 载波解码、掉点补偿、磁头切换插值、归一化、预览、GNU Radio
  传输和有序输出。

### 运行期与输出行为

- 对已覆盖分支保留精确或归一化后的上游诊断，包括恢复偏移、场顺序动作、
  参数文件日志和部分输出收尾。
- 按需支持流式 `.tbc`、`_chroma.tbc`、JSON、SQLite、PCM、EFM、
  pre-EFM、RF-TBC、AC3、WAV 和 FLAC 路径。
- 周期性恢复 JSON 快照以及上游风格的部分文件生命周期。
- 解码进行时，活动的 TBC、色度、JSON 和原始音频 sidecar 可被并发读取，
  预览工具无需等待解码结束。

<!-- SECTION: upstream-behavior -->

## 上游行为配置

VHS 解码支持 `--compat-version v0.4.0|current`：

| 配置 | 默认 | 固定的上游来源 | 当前启用的行为 |
| --- | --- | --- | --- |
| `v0.4.0` | 是 | release v0.4.0，commit `43155200da87c0d49eb37d8ec09b1372075ee8e4` | 现有 release 兼容解码路径。 |
| `current` | 否 | 上游提交 `a80106300e175387124634e21e833aa4e57c0738` | PR 341 的同步和 color-under 处理，加上后续的 HSync 时序、VSync 消隐电平、场状态、块色度滤波、PAL 换头和色度 AGC 修正，也包含按输入采样率计算的 NTSC 色度群延迟以及可选的 VBI dropout 跳过。 |

`current` 仍按阶段推进且必须显式启用。对 color-under 格式，它现在采用 PR 341
的正式 CTI 默认值：`--cti_mix 1`、`--cti_width 2`。`--cti_mix 0`
会关闭 CTI。与上游一致，width 为零并不表示关闭：此时仍使用最小四样本扫描
半径和零噪声阈值。嵌入的基线目录会明确记录这一阶段。

HSync、VSync 电平和群延迟阶段都会直接对照上游原函数，并使用确定性合成
夹具。色度阶段保持 burst 与 track-phase 分析不移位，只在最终 16-tap 色度
重采样时加入固定的 float64 源坐标 shift；测试覆盖 Numba 输出位、零 shift
旧路径、实际并行阈值及上游全部为正的 phase-truthiness 行为。Super-Gaussian
阶段会替换最终的 color-under SOS 滤波器；其确定性 SciPy 1.18 oracle 覆盖
对称 reflect padding、`next_fast_len`、与 DUCC 兼容的 float32 mixed-radix
rFFT/irFFT、float64 响应和 complex64 乘法，以及实际 NTSC、PAL、
PAL-M/NLINE 和 MESECAM 场长度。current 色度阶段还加入固定的四参数
Gauss-Newton burst 拟合、逐行频率/DC 相位补偿、MAD 限幅插值增益、sync-tip
噪声估计和 CTI。组件测试会对照 PR 341 的 Numba 输出；可能受 BLAS 影响的
拟合中间值采用精确的下游 float32 门禁及严格 float64 误差范围，而不宣称
可移植的 float64 逐位一致。HSync 还保留上游 PAL 夹具门禁。固定的 VSync
行为会有意保留上游的 back-porch 赋值问题；修正它需要单独变更行为配置。
独立的端到端门禁同时保证默认 `v0.4.0` 配置在 `--threads 0`、默认线程和
`--threads 20` 下保持完全一致。

一个私有本地 PAL VHS RF 样本还完成了自然起点 20 帧门禁。已合并的
Python PR 341 与 Exact `current` 在全部 40 个 field 上一致，包括亮度/色度
字节、顺序 `fileLoc`、stdout、归一化耗时后的 stderr、754 行时间戳归一化
日志，以及仅统一来源身份后的 JSON。Exact `current` 在 `--threads 0`、
默认线程和 `--threads 20` 下也保持确定性。

### 1,000 帧发版门禁

同一个私有本地 NTSC `.ldf` 文件分别在两种行为配置下使用 Exact 后端和默认
5 worker 解码两次：

| 配置 | Python oracle | 本项目，两次运行 | 工作集峰值 | 结果 |
| --- | ---: | ---: | ---: | --- |
| 默认 `v0.4.0` | 499.80 s | 95.37 / 93.17 s | 1.14 / 1.11 GiB | 六项比较完全一致且结果确定 |
| `current` | 459.34 s | 141.85 / 143.13 s | 923 / 942 MiB | 六项比较完全一致且结果确定 |

每次运行的亮度 TBC、色度 TBC、JSON/`fileLoc` 和 stdout SHA-256 都完全一致；
stderr 只去除耗时行后逐行一致，日志去除时间戳后逐行一致。所有运行均连续完成
1,000 帧。默认 oracle 是上游 v0.4.0 的 `--threads 0`。固定的 PR 341
`current` 源码会在 438 帧后因浮点切片触发自身的 `TypeError`，因此剩余范围使用
一份仅将六个切片边界转换为 `int`、其他源码完全相同的延伸 oracle。本次发版
门禁不包含 IPP。

<!-- SECTION: performance -->

## 性能

性能优化是实现的一部分，但确定性输出和 release 兼容性始终是首要约束。

DSP 后端通过 `--dsp-backend exact|ipp-fast|cuda-fast|approx-fast` 显式选择。该参数是本 .NET 移植
新增的实验扩展，不属于上游 `oyvindln/vhs-decode` v0.4.0 CLI。VHS 和 LaserDisc 文件解码，
以及采用正交解调的 VHS/8mm HiFi，在运行库支持对应路径时优先使用 `ipp-fast`，否则回退到
`exact`。CVBS、Betamax HiFi 和 Hilbert HiFi 默认使用 `exact`。
显式选择 `exact` 会使用托管兼容路径。`ipp-fast` 支持 Windows x64 和 Linux x64/glibc。
Intel CPU 是官方支持目标，兼容的非 Intel x64 CPU 则是本项目的
best-effort 实验路径。只有 IPP 返回的特征掩码包含 SSE4.2 时，才会接受其正值
non-Intel vendor warning。后端会加载静态链接的 `vhsdecode_ipp.dll`，报告 IPP
版本和实际选择的 ISA。显式选择 `ipp-fast` 时，桥接库、ABI 或 CPU 不可用会报错。
当前 IPP 路由包括 VHS real-RF FFT、`current` profile 下的
color-under Super-Gaussian DFT，以及 LaserDisc 视频、EFM 和模拟音频所用的
2 的幂长度 double-precision full-complex FFT；LD 路径使用 native bridge ABI v1.4。
采用正交解调的 VHS/8mm HiFi 利用查表加速 FM 相位。表项相同时可用 AVX2，本振周期较长时使用
双精度 IPP 内核。载波滤波继续使用托管实现。旧版桥接库
即使缺少相位角导出，也能继续加速 VHS 和 LaserDisc 视频解码。

`approx-fast` 是另一个仅支持 VHS 的实验 FP32 数值路径，其变换与频谱乘法有意
使用 FP32。公开控制项包括最终 TBC 重采样器
`--approx-resampler sinc16|catmull-rom4`，以及数值精度契约
`--approx-precision balanced|aggressive`。两项都只允许与 `approx-fast` 搭配；
若与其他后端组合会明确 fail-closed，不会忽略。Approx 是独立于 `exact` 和
`ipp-fast` 的数值契约，不是 release 兼容模式，也不保证与 Exact 逐字节相同。

省略 `--approx-precision` 时默认选择 `balanced`，既有行为不变：省略重采样器或
显式选择 `sinc16` 时，最终 TBC 重采样继续采用 16-tap sinc，并保持
`vhs-rf-transform-f32-v1`；显式选择 `catmull-rom4` 时，仅最终亮度/色度 TBC
重采样改用 4-tap FP32 Catmull-Rom，并选择
`vhs-rf-transform-f32-catmull-rom4-v2`。同步与相位分析使用的行 prefix 仍采用 sinc，
因此不会静默替换这些判定输入。

显式 `aggressive` 选择独立的
`vhs-rf-transform-field-f32-catmull-rom4-burst-iq-prefix-chroma-fft-v6`
契约。它要求 `--compat-version current`、
`--approx-resampler catmull-rom4` 和 40 MSPS 解码。场同步路径会让
`VideoLowPass`、其 9-tap boxcar 和边缘扫描保持 FP32。它还会舍弃
`current` 色度 burst Tune 的 32 次非线性迭代，直接采用由 float32 乘积导出的
I/Q 相位、幅度和 DC 初估，将 burst 频率保持在标称值，并让色度相位分析的逐行前缀
使用 4-tap Catmull-Rom，而不是 16-tap sinc。

v6 色度阶段会复用已驻留的输入 RFFT，将其 half-spectrum 与零相位
`ChromaBurst |H|²` 响应相乘，再通过 IRFFT 直接写入 float32 色度缓冲区。
相对旧的 SOS 前后向 `filtfilt` 路径，这是明确的有损数值契约，包括不同的
FP32 舍入和块边界行为；Exact 与 Balanced 保持不变。AFC/`--cafc`、
色度或视频 notch、`--export_raw_tbc`、非 color-under 格式、缺少标准色度滤波器的
配置，以及其他必须走旧色度路径的选项都会 fail closed，不会局部回退。
Aggressive 精度不会改变 CTI 设置；`--cti_mix 0` 仍是独立的显式选项。Approx
路径仅支持 VHS，并会拒绝非零 RF high boost。这里不承诺 v6 的固定提速或主观
画质等价；应按目标线程数对同一输入执行完整的 balanced/aggressive A/B，同时
检查 TBC、色度、JSON、有序场和 `fileLoc`。

```text
decode.exe vhs --dsp-backend approx-fast --pal input.lds output-balanced
decode.exe vhs --dsp-backend approx-fast --approx-resampler catmull-rom4 --pal input.lds output-catmull-rom4
decode.exe vhs --compat-version current --dsp-backend approx-fast --approx-resampler catmull-rom4 --approx-precision aggressive --pal input.lds output-aggressive
```

对于 PAL/NTSC VHS，完整 `ipp-fast`、`cuda-fast` 与 `approx-fast` 解码还接受
`--decode-at-20msps`（别名 `--decode_at_20msps`）。40 MSPS 输入会先经过固定的
抗混叠 2:1 滤波，再让后续 DSP 以 20 MSPS 工作；原生 20 MSPS 输入则直接进入该
DSP 速率。Approx 和 `current` 的 CUDA 路径在输入 loader 中降采样。`v0.4.0` 的 CUDA
路径在 GPU 上降采样，再进入完整信号图。
Exact 完整解码会拒绝该参数；受支持的 VHS preview 路径会自动强制同一模式。
输出元数据中的 `fileLoc` 仍保留原始输入采样点坐标。

### 当前 IPP/CUDA 资源矩阵

此矩阵中的 CUDA 数据对应 `v0.4.0` 配置。测试于 2026-08-20 使用源提交
`41bfd923e2a47f926db3d4ea3c3ff70adbecaa48` 的全新构建测得。被测 `decode.exe` 的文件版本为
2.4.0.0，SHA-256 为
`EF07E96D224A4BBEADBDE44EAEDB439C50D1646FA173FD57479255367B9A8868`。
测试机为 Windows build 26220、Intel Core Ultra 7 265K（20 个物理核、20 个逻辑
处理器）与 NVIDIA GeForce RTX 4070（12,282 MiB，驱动 581.57），SDK 为
.NET 11.0.100-preview.7.26381.103。输入是同一份私有的真实 PAL 40 MSPS `.ldf`
（21,389,175,871 字节，约 631 秒），且不会公开其文件名。

完整解码门禁包含启动时间，请求 `--start_fileloc 320000000 --length 500`；IPP 还显式
使用 `--threads 20`。每轮必须恰好输出 1,000 场，并要求相同后端/速率的两轮亮度、
色度与 raw JSON SHA-256 一致。运行顺序为 CUDA40、IPP40、IPP20、CUDA20、CUDA20、
IPP20、IPP40、CUDA40。Preview 则按 CUDA、IPP、IPP、CUDA 顺序为每个后端启动两个
新服务器；先单独请求冷启动 W5，再计时请求 W15、W20、...、W110 的 init 和 media。
这 20 个不同的两秒 PAL 窗口每轮代表 1,000 个源帧；两个 preview 后端都强制内部
20 MSPS。

下表 `源 fps` 统计输入视频帧，不会把两个输出 TBC 场或场率 bob 帧重复计算。
`decode.exe` CPU 是进程 CPU 时间除以墙钟时间，并按 20 个逻辑处理器归一化；它不含
preview 的 FFmpeg 子进程。整机 CPU 包含该子进程、驱动、测量脚本、后台负载与解码
进程。GPU SM、显存控制器、NVENC 和 frame-buffer 使用量来自每 100 ms 一次的全局
NVML 采样，其平均窗口与引擎名称不等同于 Windows 任务管理器。表中为两轮平均，括号
内 fps 是实测范围，峰值则取两轮中的最大值。

| 路径 | 源 fps（范围） | `decode.exe` CPU | 整机 CPU 平均/峰值 | GPU SM 平均/峰值 | GPU 显存控制器平均/峰值 | NVENC 平均/峰值 | GPU 显存峰值（高于空闲） |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 完整 CUDA 40 MSPS | 35.30（35.28-35.33） | 2.16 核 / 10.81% | 33.89% / 42.05% | 32.44% / 72% | 16.16% / 49% | 0% / 0% | 7,037.5 MiB（+3,934.8） |
| 完整 IPP 40 MSPS | 23.79（23.71-23.87） | 4.43 核 / 22.15% | 28.76% / 39.20% | 0.10% / 4% | 0.02% / 1% | 0% / 0% | 3,102.4 MiB（+0） |
| 完整 CUDA 20 MSPS | 35.80（35.60-35.99） | 2.18 核 / 10.92% | 34.74% / 45.42% | 27.67% / 54% | 12.02% / 24% | 0% / 0% | 5,288.3 MiB（+2,185.6） |
| 完整 IPP 20 MSPS | 26.86（26.25-27.48） | 4.84 核 / 24.19% | 48.39% / 67.84% | 0% / 0% | 0% / 0% | 0% / 0% | 3,102.4 MiB（+0） |
| 预览 CUDA 20 MSPS | 47.03（46.59-47.48） | 0.81 核 / 4.06% | 24.75% / 31.00% | 26.91% / 61% | 9.92% / 23% | 3.12% / 8% | 4,795.0 MiB（+1,692.3） |
| 预览 IPP 20 MSPS | 34.33（34.05-34.61） | 4.93 核 / 24.66% | 43.85% / 58.82% | 1.52% / 9% | 0.07% / 1% | 1.48% / 4% | 3,292.0 MiB（+182.1） |

前五行紧邻测试前的 10 秒空闲基线平均为整机 CPU 5.05%、GPU SM 0%、NVENC 0%、
GPU 显存 3,102.7 MiB。单独修正的 IPP preview 行使用整机 CPU 6.85%、GPU 显存
3,109.9 MiB 的基线，表中 +182.1 MiB 以此计算；整机均值均为未减基线的原始值。CUDA 在
完整 40 MSPS、完整 20 MSPS 与 20 MSPS preview 中的源帧吞吐分别为 IPP 的
1.484x、1.333x、1.370x。在这份较长门禁中，完整解码从 40 降到 20 MSPS 后，CUDA
吞吐提高 1.40%，IPP 提高 12.91%。冷启动 W5 平均为 CUDA 1.158 秒、IPP 1.913 秒。
完整解码不编码视频，所以 NVENC 为零；CUDA preview 使用 block-linear NV12/NVENC，
IPP preview 则选择 `NVENC + CUDA YADIF x2`。每种配置都在各自后端与构建内产生可重复
哈希。这些结果只对应本采集、本机、当前驱动与实测构建，不是跨硬件或画质等价保证。

五条完整解码/CUDA 数据来自提交
`41bfd923e2a47f926db3d4ea3c3ff70adbecaa48`，可执行文件 SHA-256 为
`EF07E96D224A4BBEADBDE44EAEDB439C50D1646FA173FD57479255367B9A8868`；原始 CSV、日志、
哈希与 100 ms 采样保存在
`.artifacts/current-resource-matrix-20260820-192956/`。其中原 IPP preview 行因 20 MSPS
窗口坐标被重复除以二而失效。修正后的 IPP 行在提交
`1fb1455ec6feceeb5c3a95f882b01ebbac61306c` 重新测量，可执行文件 SHA-256 为
`CE054C2CD9EA1793080F39121C2AA154130FDF5F75C14F07667DD3F214435C6F`，证据位于
`.artifacts/current-resource-matrix-20260820-200449/`；两轮各 20 窗口的聚合哈希均为
`C1A91E1709BA857843F0790BC61B42BB7C8AACD3A95E28804AF29E2ECDAD1A30`。

同一天不同测试序列的 CUDA 绝对吞吐并不稳定。紧邻这份持续矩阵之前，另一组全新构建的
完整 40 MSPS A-B-B-A 测得 CUDA 62.24、IPP 24.51 源 fps；哈希只在各自后端/构建配置
内部保持可重复。
用当前工具链重建最初的 `d913457` CUDA 实现后，它为 61.07 fps，当前源码为 62.27 fps，
当前源码吞吐只高 1.98%；对应的旧版/当前 IPP 为 24.81/24.50 fps。因此历史上的 CUDA
较慢结果与当前 CUDA 较快快照都会保留，但不会把反转归因于后续代码本身。

这个开关选择的是预览画质级采样率，并不保证每个后端都会提速。在较早的优化前画质
门禁中，同一段 100 帧真实
PAL 窗口上做包含启动时间、每种变体两次的门禁后，CUDA 40/20 MSPS 中位数为
2.880/2.685 秒（20 MSPS 墙钟时间减少 6.77%），20 线程 IPP 中位数为
4.830/5.160 秒（墙钟时间增加 6.83%）。同一后端 40 与 20 MSPS 原始亮度/色度 TBC
SSIM：CUDA 为 0.978718/0.991624，IPP 为 0.977307/0.995722。四组输出都包含
200 个严格递增的场，`fileLoc` 保持源采样点坐标。这只是本机短片段的方向性结果，
不是跨采集保证。

标准 NTSC 40 MSPS LaserDisc 文件解码可用 `cuda-fast` 通过 FP64 CUDA 处理
EFM 数字音频和符合条件的 FM 解调后视频滤波。RF 解调、模拟音频和场处理使用 CPU Exact。[LD 命令示例](../README.zh-CN.md)

在 Windows x64 上，PAL 和 NTSC 的 VHS、S-VHS 文件解码可组合使用
`--compat-version current` 和 `--dsp-backend cuda-fast`，支持 20 或 40 MSPS RF 输入。
RF 变换使用 CUDA FP64 实数 FFT，同步、TBC 和色度使用共用的托管 Current 管线。
用 `--frequency 20 --no_resample` 可保留原生 20 MSPS 输入速率。Current 的 CUDA
路径仅支持文件解码，显式请求 CUDA 的 Current 预览会报错。

对于默认 `v0.4.0` 配置的 VHS，`cuda-fast` 使用独立的 Windows x64 NVIDIA CUDA 13
全信号后端。它加载
`vhsdecode_cuda_fast.dll` 与 cuFFT，并运行固定在 cuVHS commit
`c55e72073f44b27e8839efb842e4345af39887f7` 的 RF 解调、同步/行定位、时基校正、
color-under 和 dropout 图。CPU 仍负责输入回调、少量控制/元数据工作与输出发布，
但不会运行 Exact 或 IPP 场解码引擎。RF 样本、cuFFT R2C/C2C/C2R 存储、解调、
几何、色彩以及 dropout 图像数据均使用 FP32。只有一次性的高阶 host 滤波器设计
保留 double precision，因为直接用 FP32 构造系数会数值不稳定；完成后的系数会在
上传 GPU 前显式量化。原生桥接 ABI v6 会优先让 raw signed-16、符合条件的 libsndfile
以及 FFmpeg PCM16 输入使用直接 PCM16 回调；上传量只有 FP32 的一半，随后由确定性的
GPU 内核把每个可在 FP32 中精确表示的 signed-16 值转换进 FP32 信号面，并保留托管
FP32 回调作为回退。桥接还采用持久色度工作区、完整解码的 16 场批次上限、实测的
direct-device-preview 12 场上限，以及并行且确定性的同步脉冲扫描。ABI v6 将请求的
输出场数上限与可供扫描的 RF 长度分开，因此原生
管线可越过弱信号或无信号片头，仅在水平同步节奏连续稳定后建立备用场序，丢弃无效场和
开头不完整的第二场，并在恰好输出请求数量的完整交替场后停止。cuVHS 可选的 host-side
K4 source reconstruction 已在编译期关闭，因此该路径始终使用 GPU source。不支持的
参数、profile 或缺失的 CUDA 组件都会明确失败，绝不会切换到其他 DSP 后端。完整解码
契约为 Windows x64 上默认按原生 40 MSPS 解码的 PAL/NTSC VHS SP/LP/EP，或通过
显式参数从 40/原生 20 MSPS 输入按内部 20 MSPS 解码；CVBS、
LaserDisc、HiFi、S-VHS、其他制式和 packed `.lds` 均不属于此全信号路径的支持范围。

`v0.4.0` 的原生 40 MSPS PAL/NTSC VHS 预览会先做轻量探测：只加载 NVIDIA driver API，调用
`cuInit`，并检查 CUDA 13、设备 0 与 compute capability 7.5+；不会加载 cuFFT、创建
CUDA 上下文或初始化 NVENC。设备通过后才尝试一次 ABI v6 GPU 预览完整启动；探测或完整
启动不可用时依次回退 IPP、Exact。将 `--preview-server` 与显式
`--dsp-backend cuda-fast` 组合会锁定同一 GPU 路径，并继续保持失败即报错。一个原生解码上下文会跨请求窗口持久复用；
确定性的 15-tap CUDA FIR 先完成带抗混叠的 2:1 降采样至 20 MSPS，再进入持久 GPU
同步、FM、时基、色度和 dropout 图。CUDA 输出阶段直接向 block-linear NV12 CUDA array
按场率执行 bob；NVENC 注册该 array
并绕过 pitch-linear 转换后输出 H.264，不会下载整帧亮度、色度或 NV12。每个有界
RF 批次只上传一次；此后跨越主机/显存边界的只有少量同步/场序控制元数据和压缩 packet。压缩 packet
进入托管内存，FFmpeg 仅使用 `-c:v copy` 组成 HLS/fMP4 时间轴。显式路径
要求 NVENC，失败时不会尝试 QSV、AMF、libx264、IPP 或 Exact；默认自动选择只在启动期
使用 CPU 回退，运行中的预览会话不会切换后端。这就是 preview
强制启用 `--decode-at-20msps` 的形式；完整解码只有显式传入该参数才会改变速率。

loopback HTTP 监听默认使用 8080；仅在地址已占用时才依次尝试 8081 至 8180。显式
`--preview-port` 会关闭递增，值为 0 时仍由操作系统分配动态端口。

只有这条 CUDA 预览路径会把 FFmpeg PCM16 回读窗口从通用默认的 2 MiB 增至每会话固定
32 MiB，用来保留相邻两秒窗口共享的 preroll 与批次重叠，避免正常顺播时重启容器读取器。
它不是无限预读队列，也不改变 Exact、IPP 或普通 CUDA 全量解码。

现有 CUDA bob 算式与场 cadence 有意保持不变。仅在预览中，dropout 像素可以借用当前
有界显存批次内最近的干净异奇偶场；如果配对场同样 dropout 或位于批次边界，则回退现有
同场补偿。色度采用非递归的 75/25 当前场/前场混合，并在每次 seek 窗口 `open` 时重置
历史，因此随机跳转不会继承另一个窗口的色彩。普通 CUDA 全量解码不受影响。五窗口
弱信号扫测还发现全量解码的 line-phase snap 会持续降低预览对齐度，所以显存预览默认
跳过该 guard，而全量解码仍保留；诊断时可用
`CUVHS_FORCE_PREVIEW_LINE_PHASE_GUARD=1` 恢复。

在本机 RTX 4070 和一份真实的 631.452 秒 PAL 40 MSPS 采集上，修正后的持续矩阵在每个
后端各两轮、每轮 20 个窗口中测得 CUDA 47.032、IPP 34.332 源 fps，即 1.370x。冷启动
W5 平均为 CUDA 1.158 秒、IPP 1.913 秒。两边输出均为 H.264 Main、768x576、逐行
50 fps，并带预期 PAL 色彩标记。

最终源码的画质复测按矩阵顺序请求 W5/W15/W20/W25/W30/W35；W20 只作为不计分的桥接
窗口，以便持久化编码器看到相同请求序列。为一场对齐而裁掉 IPP 的首个输出帧后，比较
W5/W15/W25/W30/W35。默认 CUDA preview 的平均渲染 SSIM Y/U/V/All 为
0.914657/0.957361/0.966698/0.930448。强制采用完整解码的 line-phase guard 时为
0.910581/0.954161/0.963665/0.926692，同时关闭跨场 dropout 与色度稳定时为
0.904516/0.952275/0.963803/0.922357。默认方案的综合 SSIM 在每个测试窗口中都高于这两种
替代方案，因此在修正坐标后重新验证了两项 preview 专用选择。证据保存在
`.artifacts/cuda-preview-current-validation-20260820-203748/`。

另一组五窗口 CUDA 12 场对 16 场比较的平均 SSIM 为 0.9716，最低为 0.960934，且没有
一帧 cadence 偏移。这是预览画质证据，不代表 Exact 一致或跨 GPU 保证；虽然合成 NTSC
原生管线已通过，真实 NTSC 采集画质仍未认证。

二进制发布仍包含约 1.2 MiB 的 CUDA-fast 桥接，但不再内嵌 271 MiB 的
`cufft64_12.dll`。首次显式选择 `cuda-fast`，或符合条件的默认预览通过轻量探测后，
程序才会依次检查指定的 runtime
目录、桥接同目录、CUDA 13 Toolkit、进程 `PATH` 和带版本号的用户缓存。如果没有找到
兼容的 cuFFT 12，程序会先确认 CUDA 13 驱动和设备可用，再下载 NVIDIA 固定版本
12.0.0.15 的 Windows 可再分发包（202.2 MiB），对压缩包和解出的 DLL 分别执行固定
SHA-256 校验，并原子安装到
`%LOCALAPPDATA%\vhs-decode-dotnet\cuda\cufft\12.0.0.15`。跨进程文件锁保证多个解码
进程首次启动时只下载一次。轻量探测失败时不会进入解析器或访问网络；Exact、IPP 以及
自动 CUDA 支持面之外的 preview 输入也保持离线。离线部署可设置 `VHSDECODE_CUDA_RUNTIME_PATH`；
`VHSDECODE_CUDA_CACHE_PATH` 可更改缓存根目录，
`VHSDECODE_CUDA_AUTO_DOWNLOAD=0` 可禁止自动下载。显式 CUDA 请求的下载或加载失败会明确
报错且不回退；默认自动预览会报告启动失败，再回退到 IPP 或 Exact。

该后端采用独立数值契约，不声明兼容 `v0.4.0` 或 `current` 的哈希。较早的
交错对照在本地 RTX 4070 12 GiB 开发机上使用同一固定私有 40 MHz 真实 PAL `.ldf`
请求：`--start_fileloc 320000000 --length 500`。CUDA 分别用时 15.605154 和
15.747770 秒；`ipp-fast --threads 20` 分别为 14.108349 和 14.064289 秒。中位数为
15.676462 对 14.086319 秒（31.8950 对 35.4954 输出 fps）：这个窄范围对比中 CUDA
墙钟时间长 11.29%，吞吐为 IPP 的 0.8986x。两条路径都输出恰好 1,000 个有序交替的
1135x313 场，并具有相同的 14,745.6/59,417.6 黑白电平元数据。首个同步 `fileLoc`
分别为 322,212,917 和 320,563,200，因为独立的同步/TBC 算法会选择不同场边界；因此
这是同请求性能对比，而不是输出相等声明，也不构成跨磁带、制式、驱动或 NVIDIA 型号的
普遍速度保证。保留这组数据是为了追溯历史；上面的资源矩阵是较新的环境快照，而不是
后续源码本身逆转这一结果的证明。

另一组包含启动开销的 A-B-B-A 对照以紧邻的上一版 CUDA 可执行文件为基线：旧版为
22.083587/21.753076 秒，最终版为 16.355230/15.758866 秒；中位数为 21.918332 和
16.057048 秒，即墙钟减少 26.74%、吞吐提高 36.50%，输出速度从 22.812 提高到
31.139 fps。由于两组测量之间本机整体吞吐发生变化，这些数字与 CPU 对照分开记录。

第二组带进程资源采样的 A-B-B-A 再次确认了同一方向：旧/新墙钟中位数为
20.765240/15.313171 秒（减少 26.26%，吞吐提高 35.60%），CPU 中位数为
36.3125/33.0000 秒（减少 9.12%）。峰值工作集中位数从 246.34 增至 256.38 MiB。
旧版对照自身的峰值 private bytes 就在 4,449.98-4,586.33 MiB 间波动；描述性中位数
从 4,518.16 增至 4,616.46 MiB，而两次最终运行稳定在 4,617.25/4,615.67 MiB。保留的
预取严格限制为一个 PCM16 批次；这是已测得的有界内存代价，不是无限向前读取的队列。

最终固定窗口的两次 CUDA 运行生成了逐字节相同的亮度、色度和 JSON，并且各有 40,705
个 dropout 段；SHA-256 分别为
`647967E99822994A69DBDEB0E0B5824755FE204F650277106D2B4F234109C456`、
`CBC40C00452C3AFA8CE15CAEB97DBDD009ED2FA7803AAA3D51813B2F498E6E99` 与
`745F4F570D8EB2D480FBB38BFD4513EA17F3D28583553BB69CF120EE7D27DB3D`。
全局 `fileLoc` 从 322,212,917 严格递增到 1,121,408,422。这只能证明同一 GPU/驱动上的
重复性，不能保证跨设备普遍确定。

80 帧 Exact/CUDA 对比使用同一固定 RF 请求。CUDA 选择的边界约晚一帧，因此 FFV1
无损导出跳过 Exact 的第一帧后对齐比较 79 对帧。启用默认导出侧 dropout 补偿时，SSIM
Y/U/V/All 为 0.954905/0.988109/0.991285/0.972301，PSNR Y/U/V/平均值为
33.196867/41.243137/43.586266/35.699053 dB；不使用导出侧补偿时，SSIM 为
0.949393/0.987529/0.990573/0.969222，PSNR 为
31.286140/41.027876/43.313528/33.944493 dB。全部 158 个对齐场的活动画面 dropout
掩码相对 Exact 达到 97.512% precision、99.818% recall 和 97.339% IoU；全场 IoU 为
94.186%。人工检查联系表确认场景内容、色彩和运动观感非常接近，且此前严重的对角彩虹/
相位错误已经消失。同步、TBC 几何和像素仍有差异，因此这是观感质量门禁，不是 Exact
兼容证明。跳过精细 K4 水平同步阶段的低成本试验让亮度 SSIM 从 0.949393 降至
0.942450，因此没有保留。

构建时会对固定版本的 CUDA 图应用受源码匹配保护的补丁，消除上游顺序与生命周期隐患：
FM 解析信号差分改用独立目标缓冲区，色度 burst 累加按固定顺序归约，而 writer 场序属于
各自 pipeline 实例，不会泄漏到下一次解码。上游解码内 dropout 补偿被替换成维护于本项目
且遵循 Exact 状态机的元数据检测器：它使用每场动态源 offset 和场均值，采用 0.18 阈值、
1.25 滞回、30 样本合并间隔、严格大于 10 的最短长度，并按 Exact 规则映射 PAL 奇偶场
几何。解码器只记录元数据；可选修复仍由导出侧执行。GPU 现在用 ballot 操作并行分类
32 样本 warp 掩码，再由串行 Exact 状态机只消费状态转换位，保留阈值优先级、合并距离、
最短长度和样本位置。真实 500 帧窗口的独立 A-B-B-A 对照把墙钟中位数缩短 13.64%、
吞吐提高 15.79%；16 场批次的 dropout 阶段本身从约 43.22 降至 7.41 ms。该变化的
亮度、色度和 JSON 保持逐字节相同。

burst-source DC 均值也改为确定性的固定树 FP64 归约，再执行样本并行滚动。相对旧串行
累加顺序，这会有意改变 CUDA 原始色度位模式，但最终两次运行互相逐字节相同；新旧无损
渲染输出的 SSIM 为 1.000000，与 Exact 对齐后显示精度的各项 SSIM 不变，平均 PSNR
从 35.699052 微升到 35.699053 dB。有界的普通分页主机缓冲区只预取下一批 PCM16 RF，
使其与当前 GPU/输出尾部重叠；第一次读取也与 CUDA/cuFFT 初始化重叠。内部 A-B-B-A
控制把 500 帧中位数从 11.649328 降至 9.175967 秒（墙钟减少 21.24%、吞吐提高
26.96%），最终文件完全相同。JSON 恢复检查点现在约每秒最多写一次，而最终发布始终
写入完整文档；配对的 500 帧中位数因此改善 2.96%，代价是崩溃时的快照可能滞后约一秒。
亮度/色度各 4 MiB 的 stdio 缓冲又带来 1.68% 的墙钟中位数提升。共享 burst FFT 存储
慢 0.48%，16M 样本托管读块处于噪声范围，页锁定输入慢 0.84%，异步 dropout 分配慢约
12%，因此这些试验均未保留。

并行脉冲内核具有覆盖边界、NaN、可变 offset 和溢出语义的真实 GPU 测试；直接 GPU
dropout 测试覆盖动态 offset、场序、滞回、合并和最短长度语义。完整的进程内合成 NTSC
管线会把同一份 48 场 RF 分别通过一次 FP32 与两次 PCM16 路径解码，并要求全部 45 个
910x263 输出场的亮度、色度和 JSON 逐字节相同。测试还逐场验证奇偶交替、严格递增的
`fileLoc`，以及与奇偶场一致的 `1,4,3,2` NTSC `fieldPhaseID` 循环旋转。原生构建会
分别以正常 16 场批次和强制 5 场批次运行该契约，让相位/磁头轨道状态跨过非对齐批次
边界。这部分 NTSC 证据仅覆盖几何、生命周期和确定性；本机没有真实 NTSC VHS 采集可
用于色彩/画质认证。以上结果也不保证不同 GPU/驱动版本之间普遍确定。

`ipp-fast` 是数值接近的性能模式，不是逐字节兼容模式。FFT 和向量数学求值差异
可能改变浮点位模式，并进一步影响阈值决策、元数据、恢复、日志和输出文件。
需要 release 兼容 hash 或行为时必须使用 `exact`。

每个真实采集都先执行一组预热，再以交错和反向顺序完成五组 A/B；测试长度为
400 帧，使用 `--threads 5`：

| 采集 | 端到端墙钟时间中位提升 | 兼容性结果 |
| --- | ---: | --- |
| 本地 NTSC-J VHS 采集 | 4.73% | 亮度、色度、JSON、全部 800 个 `fileLoc`、stdout 和归一化日志完全一致。 |
| 本地 PAL VHS 采集 | 5.00% | JSON 和全部 800 个 `fileLoc` 完全一致。亮度有 0.000794%、色度有 0.003226% 的样本不同（合计约 0.00201%），全部位于一个严重损坏场；归一化日志也不同。 |

以上数字只描述已测试的采集和机器，不是通用的速度或兼容性保证。PAL 的零输出差异
实验必须回退到 Exact 逆向 FFT，配对中位提升随即降至 -1.05%，因此没有启用该回退。

- `-t` / `--threads` 驱动有界并行 RF 解调和滤波；stream、FFmpeg
  与 GNU Radio 读取保持有序。
- 对频率严格为 40.0 MHz 的 `.s16` 输入，直接使用原生有符号 16 位 loader，
  跳过无实际转换的 FFmpeg 透传；其他格式与真正的重采样仍走原有 FFmpeg 路径。
- packed `.lds` 输入会直接解包到请求的结果数组，并兼容 Python 的末尾部分组语义，
  不再分配完整解包数组后进行第二次复制。loader 会复用一块不超过 1,048,576 bytes
  的私有 packed byte buffer；并发调用不会共享已借出的 buffer，更大的读取不会被保留。
- 以 stream 为作用域的已解码 RF 缓存避免在重叠场读取之间重复 FFT，
  同时限制内存占用。
- VHS 使用有界连续 RF 流水线：一个 producer 独占有序输入读取，最多保留 32 个
  前瞻槽位，同时最多解调 8 个 block。每个完成的 block 会独立发布，因此当前场只等待
  自己需要的 block，不再等待整批任务。seek、输入流切换或释放会先取消并收拢 producer，
  再允许其他读取者接触 FFmpeg/GNU Radio stream。完成的 block 会在同一 worker 上限内，
  并行写入最终 RF span 中互不重叠的裁剪区间；串行与有状态 block 路径仍按顺序组装。
- VSync 包络/极小值计算与谐波功率比搜索会在同一个只读 padded 输入上并发执行；
  两个分支完成后，候选仲裁和 detector 状态更新仍按顺序进行。兼容 NumPy 的 float64
  median 对少于 4K 的输入保留完整排序，从 4K 样本起使用位精确 introselect。
- VSync 私有的正向/反向包络与谐波 BA-IIR 链会在各自拥有的数组上原地滤波；包络分支
  会直接写入降采样后的最终结果，不再生成组合 padded 数组。公开 IIR 结果仍独立拥有，
  并保持位精确一致。有状态 detector 会在 padded 输入不超过 1,048,576 个样本时保留
  最近使用的两份精确尺寸六数组分析工作区（每项达到上限时约 48 MiB，总上限约 96 MiB）；
  精确形状命中时会提升条目，第三种形状会淘汰最久未使用项，更大的输入则使用不保留的
  临时工作区。
- VSync 锯齿脉冲测量通过只读 span 访问候选窗口，并使用兼容 `Enumerable.Min` 的
  float64 扫描，不再额外复制整个窗口；median 暂存所有权以及 NaN/正负零位语义不变。
- 脉冲检测只使用 AVX 比较跳过没有阈值跳变的连续样本；每次状态切换、脉冲长度验证和
  结果追加仍由有序标量代码完成。不支持 AVX 的 CPU 保留原标量路径。
- 启用 worker 时，VHS 场解码会并发执行亮度 TBC 渲染与色度场解码。任何时刻最多只有
  一个色度任务在运行，并且会在推进下一场前回到调用线程按顺序提交状态。Exact 模式的
  磁带包络 dropout 检测也加入同一有界场内重叠：最多只有一个只读检测任务，并在当前场
  返回前等待完成。
- 较长的 TBC sinc 重采样任务共享 worker 配额并保持输出顺序；
  `--threads 0` 和 `--threads 1` 保留确定性的串行路径。
- 线性 wow 调整每行只计算一次恒定导数，在 median/MAD 修复后再展开；启用 worker 时，
  源位置与电平准备仅以固定两路并发执行。
- 在 `current` color-under 路径中，相位分析只重采样 burst probe 实际可能读取的每行
  前 `BurstStart + BurstEnd` 个样本。线性插值使用紧凑的池化 source-position 和
  level-adjust 数组；wow 平滑仍按原 FMA 递推逐点跨过所有省略样本，非线性插值继续
  使用完整计划回退。
- VHS heterodyne 与 carrier 表使用有界并行构造和 session 自有的单条目缓存。key 完全
  一致时复用原数组；样本形状、载波、相位或 AFC 变化时替换旧条目，不会累积保留状态。
  相位分析直接只读场自有的重采样数组；没有配置色度预滤波时，解码也会借用同一个
  只读数组。配置了滤波时仍返回自有结果，公开预滤波 API 也继续遵守独立副本契约。
- 内部 VHS 色度 comb 与自动增益共用一条行大小的栈工作区，解码专用路径会把缩放后的
  样本直接映射到最终 `ushort[]`。饱和转换主体使用 AVX2/SSE4.1；不支持相关指令集的
  CPU 和最后几个尾样本仍走精确标量回退。公开 comb、增益和转换 API 保持独立输出契约。
- HiFi 使用有界并行 block 解码，之后按顺序进行后处理和写入。
- 托管 real FFT 复用池化的 packing 与 scratch 缓冲区。float32 SOS 前后向滤波租用
  一块扩展缓冲并原地运行，调用结束时同步归还；返回的输出数组仍保持正常所有权。
- double 精度 BA IIR 前后向滤波也会在一块 padded workspace 上原地运行。其私有池只在
  4M 样本以内、每个 bucket 最多保留三块数组，调用结束时同步归还；每个结果仍是独立
  拥有、精确长度的数组。
- RF span 直接写入请求的最终输出窗口，不再先分配整块边界场数组再做第二次切片复制。
- 默认 linear TBC 重采样会租用每场的 source-position 与 level-adjust 工作区，按精确 span
  使用，并在每次同步串行或并行重采样结束后归还两者。
- 有状态的 VHS CLI 顺序路径会分别保留一个精确长度的亮度场 workspace 和色度场
  workspace，因为亮度渲染可能与色度解码重叠。公共 `Decode()` 和保留结果的
  `DecodeFields()` 仍为每个结果提供独立的 `ChromaBurstSamples`，只有 CLI 内部
  非保留路径省略它。直接 UInt16 路径不需要 double 场缓冲，公共重采样 API
  继续遵守独立输出所有权。
- VHS diff-demod 尖峰修复复用现有 16 槽 real-FFT 工作区池中的一块全长复数暂存数组；
  返回的 analytic 数组仍保持独立所有权，非 VHS 路径保留原有的分配回退。
- 在小端主机上，TBC 与 chroma 样本直接从 `ushort` span 写入，不再分配整场 byte 副本；
  大端回退路径使用一块会归还的池化缓冲，因此重复写入的内存占用仍然有界。
- 真实的多 worker VHS session 使用容量为一的专用 payload writer。它会并发写入亮度与
  色度，同时让 producer 解码下一场，并独占 payload、metadata snapshot 与完成顺序。
  关闭时会 drain 队列；串行路径和公开自定义 reader 仍保留同步有序写入。
- 标准 VHS 场解码最多复用两套精确长度的 RF span 缓冲，对应固定读取窗口只可能覆盖的
  两种 block 数。同步场解码结束后立即归还缓冲；公开 `Read` 结果、CVBS 延迟渲染和
  LD VITS 保留源仍拥有独立数组。
- VHS 同步电平的 DC 偏移调整最多复用两块精确长度的低通工作区。这些私有缓冲由有状态
  流水线持有；原始视频、公开结果和延迟渲染输入保持不变并继续拥有独立数组。
- VHS 会在最后一个 block 内消费者完成后丢弃原始输入、原始解调、analytic 和 RF 高通
  结果。紧凑 real-FFT block 会把分离的实部/虚部 workspace 直接送入 FM unwrap，从而省去
  未使用的 RF 高通逆 FFT、三条 RF-span 复制和一个全长 `Complex[]`；LD、CVBS 与直接构造
  的 decoder 仍保留完整通道行为。
- 紧凑 VHS stream block 还会把已经量化的 SOS 色度保持为 `float[]`。RF span 组装时仅用
  AVX 或精确标量回退扩宽一次并写入复用的场缓冲；完整/直接 block 仍保留公开的
  `double[] Chroma` 契约。
- AVX/FMA 内核加速精确 float32 转换、VHS RF envelope 准备、VHS Rust 风格
  FM 角度近似、LD 量化、VHS 色度移位和复数频域滤波。forward/inverse radix-4 FFT
  使用固定指针索引。16-tap TBC sinc 内部窗口以 AVX/FMA 并行计算独立的 float 权重与
  乘积，再按原 tap 顺序累加；边缘、短输入和不支持的硬件保留标量路径。差分测试保证
  变换位模式与输出 hash 不变。
- 恢复元数据以磁盘流式写入，snapshot 队列容量为 1，场顺序历史和 RF 缓存均有
  硬上限；长时间解码不会保留所有已解码场，也不会无限排入未来工作。
- CUDA/OpenCL 不是运行时依赖。当前 trace 不支持把孤立的 32K FFT 在主机与设备间
  往返；未来可选 GPU 后端必须批量处理常驻显存的 DSP 阶段，并保留精确 CPU 回退。

dropout 重叠的严格 Exact 模式 benchmark 使用同一个合成 packed PAL RF 夹具，请求
160 帧；每种模式先预热一对，再交错运行四对 Release A/B。相对改动前的 main，
`--threads 5` 端到端墙钟中位数降低 2.8%，`--threads 20` 降低 4.5%，候选在全部
八对中都更快。亮度 TBC、色度 TBC、JSON、stdout、归一化 stderr/日志以及全部
320 个有序 `fileLoc` 完全一致。`--threads 0` 的未改串行路径也通过同一门禁。
默认 worker 的 200 帧持续运行没有后半程变慢；每场最多存在一个 dropout 任务，
采样内存在最后四分之一阶段再次回落。

后续的 VHS 色度 SOS 独占缓冲区优化只在当前阶段独占 `double[]` 时，原地执行同一套
float32 前后向滤波；转换点、奇延拓 padding、section 顺序和公共所有权均未改变。
同条件 40 帧 trace 将采样托管分配从 3.143 GiB 降至 2.865 GiB（8.9%），
`Double[]` 分配从 2637.6 MiB 降至 2351.7 MiB（10.8%），Gen2 回收从 18 次降至
17 次。四对交错的 160 帧测试中，`--threads 5` 墙钟中位数降低 2.2%，
`--threads 20` 降低 3.5%；两对串行测试降低 1.0%，候选在全部十对中都更快。
亮度 TBC、色度 TBC、JSON、有序 `fileLoc`、stdout、归一化 stderr/日志及跨线程
hash 完全一致。监控的 200 帧默认 worker 运行也没有后半程变慢或内存单调增长。

VSync serration detector 现在会在最多两块精确形状的 workspace 中，各保留一块固定
60 行的中位数 scratch；公开静态测量 API 仍保留独立分配的结果路径。同条件 40 帧、
默认 5 worker 的 `gc-verbose` trace 消除了归因于该中位数的全部 213 次
`ReadOnlySpan<double>.ToArray()` 采样（77.234 MiB），总采样分配从
2.863362 GiB 降至 2.790004 GiB（2.6%），Gen2 回收从 16 次降至 15 次。
160 帧实测中位数在默认 5 worker、20 worker 和一次干净的串行重试中分别改善
0.2%、1.5% 和 1.4%，但 20 worker 的逐对胜负有波动，因此这里确认的结果是分配
下降，而不是固定的吞吐提升百分比。`--threads 0`、默认 5 worker 与
`--threads 20` 的亮度、色度、JSON、全部 320 个有序 `fileLoc`、stdout、
归一化 stderr/日志及跨线程 hash 完全一致。默认 worker 的 200 帧配对中，候选为
15.303 s，main 为 15.385 s；候选前后半程分别为 77.22/70.87 ms 每帧，峰值为
0.993 GiB；每个 detector 最多只保留两块 60 行中位数缓冲。

### VHS 同步分析 workspace 复用

每个独占的 VHS 同步检测 workspace 现在会保留 5 块不会逃逸的 scratch 数组：同步电平
候选、后沿平台电平候选、一块依次用于排序/MAD/斜率的共享统计缓冲、网格支持计数以及
最终 mask。每次排序都只处理当前逻辑长度，网格计数会完整初始化，mask 也会在复用前
清零。运算顺序、阈值、脉冲所有权以及结果数组的独立所有权均未改变。

有效脉冲分配基准从每次调用 46,362.2 字节降到 28,642.2 字节，减少 38.2%。在配对的
200 帧 `gc-verbose` trace 中，main 在 `DetectFiltered` 内持续采样到 76 次、合计
7.71 MiB 的 `double[]` 分配，以及 2 次、合计 0.20 MiB 的 `bool[]` 分配；候选消除了
这两类持续调用点。保留的 workspace 数组只在第 0 秒首次扩容。会逃逸的边缘和脉冲
结果数组仍保持独立所有权。

三组交错 200 帧 Exact `current --threads 20` 配对和两组正反顺序 1000 帧配对，在
亮度、色度、原始 JSON、stdout、归一化 stderr/日志、场数及全部有序 `fileLoc` 上
一致。两组长配对合计的 main/候选墙钟为 67.258/67.004 秒，减少 0.38%，属于中性；
CPU 时间为 569.563/578.985 秒，因此不宣称 CPU 或固定吞吐提升。两次候选长运行的
工作集峰值都保持在 355.1 至 357.0 MiB。

另有 24 次配置门禁覆盖 Exact/IPP-fast、v0.4.0/`current` 以及 `--threads 0`、默认 5、
`--threads 20`。每个候选都在同配置下与 main 的亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和有序 `fileLoc` 一致；Exact 的三种线程模式还都与各 profile 的
main `--threads 0` oracle 一致。完整 xUnit v3 测试集现在暴露 1437 项测试，包括脏的
大-小-大 workspace 复用、共享 detector 并发以及有效脉冲预热后分配测试。本轮存在
无关前台 CPU 负载，且配对长运行吞吐中性，因此不使用本轮时间刷新公开六路径表格。

### 并行收集 current VHS radix 最终桶

紧凑的三阶段 `current` VHS 电平选择器现在会复用最终的 worker-local histogram，
并行收集选中的两个 radix 桶。固定 worker 顺序的前缀和会把最终桶计数转换为稳定的
scratch 偏移；每个 worker 只扫描一段连续源数据，并只写入两段互不重叠的目标范围。
因此按 worker 拼接后的 scratch 顺序与串行源顺序完全一致。sortable-prefix 转换、
float64 数值、桶和 rank 选择、最终 quickselect 表达式，以及全部 v0.4.0、串行、dense
和异常值路径均未改变。

聚焦回归会在 2、3、4、5、10、20 workers 和两种数据分布下，同时比较两个选择结果
以及收集后完整 scratch 的逐位内容。带 IPP runtime 的标准 xUnit v3 全量测试为
1437/1437。关闭全部硬件 Intrinsic 后，36 项 current VHS sync 测试也通过；其中一项
仅适用于 AVX 的用例按设计跳过。另有 24 次真实 RF 门禁覆盖 Exact/IPP-fast、
v0.4.0/`current` 和 `--threads 0`/默认 5/`--threads 20`。亮度、色度、原始 JSON、
stdout、归一化 stderr/日志及全部有序 `fileLoc` 都与 main 一致，每个候选 profile 在
三种线程模式之间也保持确定。

三组交错 200 帧 Exact `current --threads 20` 配对的墙钟变化为 -4.54%、-3.51% 和
+0.36%，配对缩短中位数为 3.51%。两组正反顺序 1000 帧配对分别从 34.911 降至
33.184 秒、从 34.461 降至 33.263 秒，缩短 4.95% 和 3.48%。两组长配对的平均有效
核心数从 8.34 提升至 8.87，CPU 合计增加 1.9%；全部采集的输出和诊断表面保持一致。

另一次 2000 帧基线/候选资源门禁完整写出 4000 个场，并匹配亮度、色度、原始 JSON
和 stdout。墙钟从 60.097 降至 59.450 秒（缩短 1.08%），CPU 从 501.750 变为
503.234 秒，平均有效核心从 8.349 变为 8.465。候选四段私有内存中位数为
370/621/796/691 MiB，main 为 364/364/364/413 MiB；峰值分别为 890.5 和 425.8 MiB。
候选内存并非单调增长，结束时低于峰值且没有 OOM，因此这只是有界运行证据，不是
内存降低或无限时长保证。

### 池化 IPP VHS envelope SOS

IPP-fast 现在通过有界的 `IppSos32FilterPool` 处理完整的一阶 VHS RF envelope SOS；
Exact 继续使用原有的托管 float32 表达式与运算顺序。该池最多保留 12 个 native
context，并随 RF pipeline 一起释放。专用 xUnit v3 集成测试覆盖 pipeline 路由、
context 创建、保留上限与释放。

在固定私有 PAL VHS 200 帧 trace 中，原先归属于 RF envelope 滤波的约 1.50 秒托管
SOS CPU 已消失，剩余约 0.44 秒托管 SOS 来自色度处理。两组正反顺序的 1000 帧
IPP-fast 配对在全部已采集产物和日志表面上保持一致。v0.4.0 profile 的墙钟为
46.282/46.331 秒，属于中性；平均 CPU 从 199.695 降到 198.227 秒（减少 0.74%）。
`current` 从 34.463 降到 34.224 秒（快 0.69%），CPU 从 216.430 降到
210.336 秒（减少 2.82%）。

另一次 1000 帧 runtime-counter 运行采集了 34 个工作集样本。首段/末段三分之一
中位数为 386.8/387.6 MiB，峰值 390.8 MiB，总分配 677.1 MiB，GC 暂停合计
35 ms。12 次确定性门禁覆盖 Exact/IPP-fast、v0.4.0/`current` 以及
`--threads 0`、默认 5、`--threads 20`；每个 profile 内的亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和有序 `fileLoc` 全部一致。

### 无堆分配的内部 VHS burst-probe 结果

Phase 22 候选保留公开 `ChromaBurstDemodulationResult` 原有的 sealed record class。
审查否决了直接公开 class-to-struct 的原型，因为它会改变 CLR 签名、二进制绑定、
`null`/`default`、对象身份、装箱和泛型行为。最终路径为 11 个标量字段使用独立的内部
readonly record struct，仅在真正的公开 API 边界转换回公开 class。聚焦 xUnit 测试锁定
两种类型类别、正负零、NaN payload、无穷值、init-only 字段、精确转换和非破坏性的
`with` 行为。

七组反向聚焦配对保持精确 checksum，同时把串行分配量中位数从 114,244,800 降到
67,256,448 bytes（41.13%），四 worker 从 183,595,176 降到 137,502,920 bytes
（25.11%）。匹配的 200 帧 Exact `current --threads 20` GC trace 把总分配 tick 从
2,099 降到 1,998（4.81%），采样到的 `ChromaBurstDemodulationResult` tick 从 108
降为零；该 trace 的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序
`fileLoc` 也全部一致。

20 组反向 200 帧配对、8 组正反顺序 1000 帧配对和下方 60 次矩阵的所有已采集表面
均完全一致。长跑配对墙钟变化范围为快 0.37% 到慢 1.01%，因此保留它作为分配和
GC 压力优化，不宣称端到端吞吐或峰值内存提升。

### 有界 libsndfile PCM16 重叠回退环

并行 VHS block 批次会读取互相重叠的 32,768-sample RF 窗口。直接 libsndfile 路径
此前会为每个可复用 block 向后 seek，并再次解码重叠部分。Phase 24 为每个
libsndfile loader 加入一块懒分配的 1,048,576-frame PCM16 环形回退窗口，固定为
2 MiB。`ReadReusable` 复制缓存前缀，仅向 libsndfile 请求新尾部。普通 `Read`
保留原 seek 行为；映射重启、真实原生 seek、fallback 和 dispose 都会清空该环。
PCM16 转换仍使用同一 short-to-double 表达式和 AVX2 转换路径。

Exact 与 IPP-fast 共六组交错 200 帧配对在亮度、色度、原始 JSON、stdout、归一化
stderr/日志和全部有序 `fileLoc` 上一致。Exact 墙钟中位数从 9.231 变为 9.223 秒，
CPU 中位数从 88.141 降到 84.906 秒；IPP-fast 墙钟中位数从 7.749 变为 7.757 秒，
CPU 中位数从 45.953 降到 45.406 秒。短程墙钟变化只作为吞吐中性的筛选证据。

四组相反顺序的 1000 帧配对继续保持全部表面严格一致。Exact 基线/候选平均墙钟为
35.383/35.027 秒，降低 1.00%；平均 CPU 时间为 293.797/290.023 秒，降低 1.28%。
IPP-fast 平均墙钟为 33.112/32.830 秒，降低 0.85%；平均 CPU 时间为
197.367/196.844 秒，降低 0.27%。候选峰值工作集保持在 353.0-357.5 MiB，峰值
private memory 保持在 366.9-371.5 MiB。回退环尺寸固定，fallback/dispose 时释放，
不会随解码长度增长。

另一个 12 次基线/候选门禁覆盖 Exact v0.4.0 和 `current` 的 `--threads 0`、省略参数的
默认五 worker 以及 `--threads 20`。全部采集表面与 main 一致，每个 profile 在各线程数
之间也保持确定。零警告 Release build、全部 1442 项标准 xUnit v3 测试、64 项
libsndfile 专项测试和 15 项原生 IPP smoke 门禁均通过。

### 提前执行严格 analytic 准备

对于超过现有 12-worker 门槛的 Exact VHS `current`，解码器会在主 worker 开始真实
RF FFT 前，将严格兼容 NumPy 的 full-complex analytic 准备放入有界 companion。
companion 与主路径使用互不重叠的 workspace 数组，并保留原有 FFT plan、数据类型、
表达式、padding 和转换点。join 仍保持真实 inverse 的异常优先级与 block 有序提交。
v0.4.0、默认五 worker、`--threads 1/5/10`、GNRC、sharpness 和 IPP-fast 均保持原路径。

三组交错的 1000 帧 Exact `current --threads 20` 配对在退出状态、亮度、色度、原始
JSON、stdout、归一化 stderr/日志、每个有序 `fileLoc` 及其他保存的元数据上均一致。
基线/候选墙钟中位数为 37.876/37.403 秒，降低 1.25%。CPU 时间中位数从
301.375 增至 319.250 秒，即增加 5.93%，同时有效核心占用从 7.96 增至 8.54。
峰值工作集中位数从 402.34 降至 392.10 MiB，峰值 private bytes 中位数从
414.81 降至 403.58 MiB。候选内存保持有界，未加入逐 block 分配。

含启动开销较高的公开 160 帧窗口仍有较大噪声：三组交错配对的基线/候选中位数为
6.930/7.437 秒，候选慢 7.30%，但两者 6.598-7.618 与 6.635-7.467 秒的范围重叠，
各配对方向也不一致。另一次仅候选三轮刷新范围为 6.710-7.900 秒，中位数 6.782 秒，
七类采集兼容面各自只有一个 hash。表格使用这次刷新，但跨日期主机状态不作为因果证据；
同一时刻的长窗口 A/B 才是候选门禁。
另一个 12 次门禁覆盖 Exact v0.4.0/current 的 `--threads 0`、默认五 worker 和
`--threads 20`，全部表面一致且每个 profile 保持确定。零警告 Release build 和 1443 项
标准 xUnit v3 套件门禁通过：1439 项通过、0 项失败，4 项仅 IPP 测试因该测试输出未携带
原生运行库而跳过。

### 并行准备托管 real-FFT inverse

最新 Exact VHS `current` 路径会按请求的 workers 并行准备大型托管 real-FFT inverse
中彼此独立的共轭配对。每个配对仍使用与串行循环相同的 float32 输入、twiddle 查询、
算术表达式、写入位置和中心 bin 覆盖。FFT、归一化、packet 调度和有界 worker 私有
workspace 均不变；小型变换和单 worker 调用仍走串行路径。

三组交错的 1000 帧 Exact `current --threads 20` release 二进制配对在退出状态、
亮度、色度、原始 JSON、stdout、归一化 stderr/日志和每个有序 `fileLoc` 上均一致。
三组候选分别快 6.25%、5.29% 和 1.04%。基线/候选中位数为 35.822/33.715 秒，
墙钟降低 5.88%，吞吐提升 1.063x。CPU 时间中位数从 298.891 降至 284.063 秒
（降低 4.96%），有效核心占用从 8.34 增至 8.43。峰值工作集中位数从
359.28 降至 348.45 MiB（降低 3.01%），峰值 private bytes 中位数从
373.59 降至 359.74 MiB（降低 3.71%）。

含启动开销较高的 160 帧 apphost 矩阵被保留为反例，而不是包装成普遍提速。在 15 组
同一时刻的基线/候选配对中，默认、1、5、10 workers 的候选中位数分别快 0.08%、
0.44%、1.85%、2.59%，20 workers 则慢 4.14%；七类采集面全部保持严格一致。
另一个单 worker 三组配对核对中，旧 `bdccd58` 二进制为 41.77 秒，当前 main 为
41.04 秒。因此相较上一次跨日期快照下降的倍数来自主机状态漂移，而不是 Phase 24
或 Phase 25 版本回退。另一个 12 次门禁覆盖 Exact v0.4.0/current 的 `--threads 0`、
省略参数的默认五 worker 和 `--threads 20`，全部表面与 main 一致且每个 profile 保持确定。

新增的三用例 xUnit v3 理论测试使用合法的 real-FFT 长度 32256、32768、33600，
分别覆盖 8192 个 pair 并行门槛的下方、门槛点和上方；20-worker workspace inverse
在三种长度下都与串行结果逐字节一致。完整本地套件发现 1446 项测试：1442 项通过、
0 项失败，4 项仅 IPP 测试因缺少原生运行库而跳过。

### 有界的跨场 VHS wavefront

2.1.0 版在生产 VHS 序列解码中加入容量为 2 的 wavefront。同步与有序状态规划仍在
序列线程执行；亮度渲染、已准备色度的完成阶段和磁带 dropout 映射可以并行，但只有
仍引用当前 RF span 的任务全部结束后才会开始下一场 RF 读取。输出、JSON、`fileLoc`、
恢复和诊断始终按输入顺序提交；逐场诊断捕获也会在下一次有序提交前恢复。

大型租赁 RF span 会在 lookahead 前归还，跨越场边界的只有独立拥有的色度尾部和小型
池化场输出。色度、渲染和输出池的容量均为 2。500 帧内存配对中，基线/候选峰值工作集
为 354.4/473.2 MiB，private bytes 为 365.7/525.0 MiB；1000 帧时分别为
353.6/468.9 MiB 和 367.2/502.8 MiB，证明这是固定窗口而非逐场增长。首版原型曾同时
保留两个完整 RF span，峰值接近 884 MiB；该版本在发布前已被淘汰。

Exact `current` 被明确排除在此 wavefront 外：门控后的三对交错 500 帧运行中位数为
19.74/19.86 秒，没有有效收益。保留路径则有稳定提升：Exact v0.4.0 从 33.55 降至
32.31 秒（墙钟缩短 3.7%）；IPP-fast `current` 从 19.77 降至 17.26 秒（缩短 12.7%），
后者有效核心数从 5.66 升到 6.58，而 CPU 时间仅增加约 1.5%。

最终 1000 帧 `--threads 20` release 二进制门禁在四种 Exact/IPP-fast 与
v0.4.0/`current` 组合中均匹配亮度、色度、原始 JSON、有序 `fileLoc`、stdout、归一化
stderr 和归一化日志。Exact v0.4.0 从 46.047 降至 42.575 秒，IPP-fast v0.4.0 从
44.980 降至 42.084 秒，IPP-fast `current` 从 31.009 降至 25.260 秒。最后一条路径的
CPU 时间从 188.20 变为 197.34 秒，有效核心数从 6.07 升到 7.81。另有 24 次门禁覆盖
`--threads 0`、省略参数的默认五 worker 和 20 workers；标准 xUnit v3 的 1459 项测试
全部通过。

### Exact-current 同步候选临时存储审计

诊断版完整跨场 Exact-current wavefront 在技术上可以运行，但没有启用。两组顺序互换的
1000 帧 `--threads 20` 配对中，基线/候选中位数为 33.91/35.96 秒：候选慢 6.05%，
CPU 时间增加 6.13%，有效核心数则几乎不变（8.51/8.52）。这说明新增并发带来的是竞争，
不是有效并行度，因此生产环境继续保留 Exact-current 门控。

最终保留的修改把每次 VBlank 候选扫描的临时 `List<ClassifiedSyncPulse>` 换成最多
26 项的有界栈 span，并且只在状态机成功结束后复制有效项。同一份 500 帧运行时计数器
对照把托管分配从 1,058,682,656 降到 572,202,104 bytes（46.0%），Gen0 从 60 次
降到 30 次，GC 暂停从 44.4 降到 24.2 ms；峰值工作集从 415.3 变为 411.9 MiB，
CPU 时间从 161.5 变为 158.9 秒。六组交错 160 帧和两组顺序互换的 1000 帧配对把
墙钟吞吐归类为持平，因此没有改写公开 Python/.NET 速度表。

24 次 release 二进制门禁覆盖 Exact/IPP-fast、v0.4.0/`current`，以及
`--threads 0`、省略参数的默认五 worker、20 workers。每次运行的亮度、色度、原始
JSON、有序 `fileLoc`、stdout、归一化 stderr 和日志均一致。新增的 10000 个失败候选
分配测试及全部 1460 项标准 xUnit v3 测试均通过。

### 场内同步脉冲 workspace 复用

下一轮 Exact-current 优化在 `TbcFieldDecodePipeline` 中保留调用方拥有的分类与
精修脉冲列表。公共 `SyncAnalyzer` 方法仍返回独立拥有的结果；只有内部串行场路径
会清空并复用这两个列表。脉冲顺序和值、rescue 修改、VBlank 状态、诊断以及全部
跨场状态转换均保持不变。
如果损坏场曾让 backing array 超过 65536 项，后续恢复到正常大小的场会在复用前
释放这份过大的历史保留。

在此之前测试过一个 worker-local PocketFFT scratch 原型；它保持逐位一致，但两组
顺序互换的 1000 帧配对中，基线/候选墙钟组中位数为 32.62/32.64 秒，CPU 时间为
297.09/299.14 秒，没有稳定的端到端价值，因此已完整回退。

最终保留的脉冲列表修改在同一份 160 帧 `gc-verbose` trace 中把采样托管分配从
680,536,552 降到 621,643,144 bytes（降低 8.65%），并消除了采样值为
65,614,400 bytes 的 `ClassifiedSyncPulse[]` 热点。六组短配对受调度噪声影响；两组
顺序互换的 1000 帧 `--threads 20` 配对则把墙钟中位数从 32.95 降到 32.11 秒
（降低 2.55%），CPU 时间从 298.40 降到 288.02 秒（降低 3.48%），有效核心数
从 9.06 变为 8.97。

两组顺序互换的内存配对中，候选峰值都更低。保守采用反序结果时，峰值工作集的
基线/候选为 390.8/360.5 MiB，private bytes 为 409.9/374.4 MiB。基线先跑的
一组出现 628.7 MiB 的基线 GC 峰值，因此只把它标为离群点，不据此宣称更大比例。
另有 24 次 release 二进制门禁覆盖四种 backend/profile 组合以及 `--threads 0`、
默认五 worker、20 workers，全部采集面均一致；刷新的 Preview 7 候选 60 次公开矩阵每格也只有
一套 hash，1,613 项标准 xUnit v3 测试套件通过。

### 最新六路径线程矩阵

最新首页摘要是包含启动开销的 `--start 100 --length 160` 快照，在同一个私有本地
40 MHz PAL VHS `.ldf` 夹具上比较 Python v0.4.0、已合并的 Python PR341、Exact
v0.4.0、Exact `current`、IPP-fast v0.4.0 和 IPP-fast `current`。文件名不会公开。
当前表格保留了 2026-08-12 的 30 次固定 Python 参考测量。全部 60 次 .NET 测量已在
2026-08-26 用基于 main commit `b893bf7` 并包含 current RF 色度 pass 优化的
同一个 .NET 11 Preview 7 自包含候选二进制同时刷新。
每个 .NET 单元格依次给出墙钟中位数、
相对同 profile Python 列的倍速和墙钟缩短比例；使用其他批次、格式或夹具
的历史矩阵不能直接横向比较：

<!-- LATEST_PERFORMANCE_BEGIN -->
| CLI 模式（workers） | Python v0.4.0 | Python PR341 | Exact + v0.4.0 | Exact + current | IPP-fast + v0.4.0 | IPP-fast + current |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 默认（5） | 52.811 s | 54.243 s | 11.598 s / 4.553x / 78.04% | 11.398 s / 4.759x / 78.99% | 10.230 s / 5.162x / 80.63% | 7.997 s / 6.783x / 85.26% |
| `--threads 1` | 57.067 s | 56.762 s | 32.969 s / 1.731x / 42.23% | 37.599 s / 1.510x / 33.76% | 22.629 s / 2.522x / 60.35% | 24.415 s / 2.325x / 56.99% |
| `--threads 5` | 52.920 s | 55.722 s | 11.773 s / 4.495x / 77.75% | 11.100 s / 5.020x / 80.08% | 10.101 s / 5.239x / 80.91% | 7.971 s / 6.991x / 85.70% |
| `--threads 10` | 52.965 s | 54.949 s | 9.040 s / 5.859x / 82.93% | 8.122 s / 6.765x / 85.22% | 8.391 s / 6.312x / 84.16% | 5.813 s / 9.453x / 89.42% |
| `--threads 20` | 53.555 s | 54.842 s | 7.310 s / 7.327x / 86.35% | 7.076 s / 7.751x / 87.10% | 6.919 s / 7.741x / 87.08% | 4.868 s / 11.265x / 91.12% |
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

三次运行的墙钟范围如下：

<!-- LATEST_PERFORMANCE_RANGES_BEGIN -->
| CLI 模式 | Python v0.4.0 | Python PR341 | Exact + v0.4.0 | Exact + current | IPP-fast + v0.4.0 | IPP-fast + current |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 默认（5） | 52.583-62.222 s | 53.893-58.195 s | 11.495-11.834 s | 10.811-11.412 s | 10.217-10.272 s | 7.899-8.057 s |
| `--threads 1` | 56.709-60.521 s | 56.335-58.991 s | 32.305-33.199 s | 37.596-37.621 s | 22.597-22.647 s | 24.266-24.460 s |
| `--threads 5` | 52.845-53.977 s | 53.696-58.437 s | 11.744-11.909 s | 11.090-11.226 s | 10.096-10.284 s | 7.944-8.053 s |
| `--threads 10` | 51.797-53.088 s | 52.649-56.775 s | 8.869-9.055 s | 7.717-8.239 s | 8.115-8.557 s | 5.769-5.889 s |
| `--threads 20` | 52.967-55.987 s | 53.005-55.618 s | 7.201-7.322 s | 6.711-7.348 s | 6.880-7.078 s | 4.828-4.970 s |
<!-- LATEST_PERFORMANCE_RANGES_END -->

保留的 30 次 Python 测量来自 2026-08-12 固定条件活动。全部二十个 .NET 单元格来自
同一个 .NET 11 Preview 7 候选二进制在 2026-08-26 完成的 60 次运行。每个三次运行
单元格内都只有一套亮度、色度、原始 JSON、stdout、归一化 stderr、归一化日志和
有序 `fileLoc` hash。Python v0.4.0 的 15 次运行产生了 15 套不同的亮度、色度、JSON 和
归一化日志 hash，因此严格 oracle 仍为 `g4315520 --threads 0`。

全部刷新的 .NET 单元格都使用基于 main commit `b893bf7` 并包含 current RF 色度 pass 优化的
Preview 7 自包含候选二进制；其 product version 为
`2.10.0+b893bf7d39edf574609a7abc40237a4db32eaf9f`，137,284,417 字节单文件
`decode.exe` 的 SHA-256 为
`92481E633B4CD5C80DDD1CD6C26AD5D045B9046763CD8B1F84083F8EFBD73303`。
测试机为 Intel Core Ultra 7 265K（20 个逻辑处理器）、Windows 11 build 26220；仓库固定
SDK 和主机 CLI .NET SDK 均为 `11.0.100-preview.7.26381.103`。原始目录含私有夹具路径，只保留在本地；
这些是如实报告的本地测量，不是可公开独立复现的 benchmark corpus。

三轮范围展示了正常的启动、温度、调度和系统波动。倍数会同时随 Python 分子和 .NET
分母变化，不能用于判断版本因果回退或提升；下方同一时刻交错执行的版本 A/B 才是
本候选的因果门禁。

### Current RF 色度量化/移位融合

`current` 路径过去先把完整 double 缓冲区量化为 float32，再在 roll 时按源索引降序
累加 DC 均值，最后减去均值并进行第二次 float32 转换。保留候选把第一次量化融合进
roll 与累加。AVX 循环仍按原来的 `3, 2, 1, 0` lane 顺序相加，最终居中循环只向量化
彼此独立的减法和转换；不会使用 FMA，也不会重结合 reduction。禁用 AVX 或均值不是
有限数时仍走标量路径。

冻结旧实现的测试覆盖 13 种缓冲区长度、九种正/负/超范围 move、堆分配 wrapped 缓冲区、
不同 NaN payload、正负无穷、有限均值下的有符号零，以及 AVX-required 与禁用 AVX 两条
路径，所有输出 double 位均一致。八轮交错微基准中，
32,768 样本缓冲区运行 1,000 次从 28.025 ms 降至 16.166 ms（42.317%）。三组
正反顺序的 1,000 帧 Exact `current --threads 20` 配对在退出状态、亮度、色度、原始
JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 上全部一致；配对墙钟和 CPU 提升
中位数为 0.5385% 和 0.6860%。60 次公开矩阵也在五个 worker 设置的每个
profile/backend 中只产生一套 hash。内存波动处于正常运行噪声内，因此不声明降低。
Release 构建为 0 warning/0 error；标准 xUnit v3 共发现 1,615 项，其中 1,612 项通过，
3 项按预期因环境不可用跳过。

### Staged VHS payload 前缀 materialization

copy attribution trace 将 Exact 约 40.8% 的采样时间归到 VHS payload materializer。
在已有的 20-worker 分段 envelope 路径中，候选最初只复制由场请求与既有 line lookahead
估算出的 Video/Chroma 前缀；若实际有限行位置需要更多数据，再按完整源 block 扩展所有权。
数组、复制表达式、padding 与逐样本顺序不变；公开的完整 materialization、raw metric 和
DC-adjust 路径仍处理完整 span。

第一轮筛选矩阵发现了一个无效的低 worker 版本：部分复制连续 envelope 会改变磁带 dropout
阈值依赖的整段均值，因此即使亮度、色度和 `fileLoc` 一致，原始 JSON 仍会偏离。该结果已
拒绝。最终候选只允许分段 envelope 路径使用前缀 materialization；默认/1/5/10-worker
路径继续完整复制 envelope 与 payload。审查还发现 Python 风格负坐标会让 16-tap sinc 从
数组尾部绕回读取；最终保护在初始或最终坐标触及该 halo、以及非线性 wow 插值时强制完整
materialization。最终 60 次矩阵在五个 worker 档的每个 backend/profile
中都只有一套亮度、色度、原始 JSON、stdout、归一化 stderr、归一化日志、有序 `fileLoc`
与字段数。

160、500 和 1,000 帧 Exact `current --threads 20` 各完成两组正反顺序配对，全部兼容面
一致。审查后 1,000 帧两组的基线/候选合计墙钟为 60.344/58.614 秒（缩短 2.87%），CPU
时间为 575.500/555.969 秒（缩短 3.39%）。两条候选峰值工作集为 407.0 和 381.7 MiB，且
没有渐进增长，因此本轮只声明内存有界，不声明内存降低。Linux CI 还暴露了接口枚举器分配；
改用索引迭代后，脉冲分类顺序和阈值保持不变。Release 构建为 0 warning、
0 error；标准 xUnit v3 共发现 1,614 项，其中 1,611 项通过，3 项按预期因环境不可用跳过。

### 之前保留：标量 PocketFFT pair 内联

clean Exact `current --threads 20` trace 把 1.10% 的独占采样时间归到标量
`PocketFftComplex.Pair` helper，且直接父调用全部是 `Pass8FirstIndex`。相邻的向量重载和
原地 helper 已有 `AggressiveInlining`，本候选只为遗漏的标量 helper 补上同一提示。
加减法及其顺序、数据类型、FFT plan、缓冲区所有权、worker 策略和异常行为均不改变。

Exact `current --threads 20` 在 160、500、1,000 帧各完成三组交错配对；每次的退出码、
亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 均一致。1,000 帧
基线/候选各自的独立中位数为墙钟 30.213/29.576 秒、进程 CPU 290.719/279.297 秒；
三组逐对改善率的中位数分别为墙钟 1.35%、CPU 3.93%，基线/候选峰值工作集为
425.4/388.6 MiB。另行三组显式零线程配对的基线/候选独立墙钟中位数为
37.492/36.962 秒，逐对改善率中位数为 0.43%；高线程收益没有引入可测的低线程回退。

profile/thread 门禁覆盖 `v0.4.0` 和 `current` 的省略 `--threads`、显式零与 20 workers。
刷新的 60 次 Exact/IPP-fast 矩阵在每个单元格内部以及默认/1/5/10/20 workers 之间均
保持确定。Release solution 以 0 warning、0 error 构建；标准 xUnit v3 共发现 1,613 项，
其中 1,610 项通过，3 项按预期因环境不可用跳过。

### 线性 TBC level-adjust 单遍处理

本轮保留候选把线性 TBC level-adjust 数组的构建和指数平滑合并为一次按索引递增的
写入，不再先填满完整的原始因子数组再进行第二次扫描。中位数/MAD 异常值 clamp、
精确的 `Math.FusedMultiplyAdd` 表达式、逐样本求值顺序、double 转换点、行边界和
worker 所有权均不变；禁用 smoothing 的调用继续使用原来的 `Array.Fill` 路径。

递进门禁包括三组交错的 160 帧配对、两组 500 帧配对，以及两组正反顺序的 1,000 帧
Exact `current --threads 20` 配对。每次运行的退出状态、亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和全部有序 `fileLoc` 都完全一致。在 1,000 帧门禁中，两组
均由候选获胜：墙钟中位数从 29.758 降至 28.799 秒（缩短 3.22%），进程 CPU 时间
中位数从 287.672 降至 281.703 秒（缩短 2.05%）。

一次仅候选的 2,000 帧运行用时 54.408 秒，平均使用 9.82 个有效核。峰值 private
memory 为 588.6 MiB，低于 1,000 帧候选门禁观察到的 637.7 MiB 最大值，采样时间线
还包含 4 次超过 1 MiB 的回落。这证明了本次测量窗口内的有界行为，但不声明普遍的
常驻内存下降。

显式零线程和省略参数的默认五 worker 运行均在自身内部保持确定，并在七项采集表面上
与 20-worker 候选输出一致。刷新的 60 次 Exact/IPP-fast、v0.4.0/`current`、
default/1/5/10/20 矩阵也在每个单元格内和跨 worker 设置保持一套 hash。TBC、转换和
current 色度聚焦套件在正常模式以及适用的禁用 AVX2/全部硬件 Intrinsic 模式下均通过。
标准 xUnit v3 发现 1,613 项测试：1,610 项通过，3 项依赖环境的测试按预期跳过。

### 复数解析信号逆 FFT 的缓冲区所有权复用

本轮保留的 Exact 候选去掉了复数解析信号逆 FFT 前的保留式复制。Hilbert 和 RF
滤波器完成原地处理后，已准备频谱不再需要保留，因此
`PocketFftComplex.InverseOwned` 直接把该数组和第二个 worker 私有数组作为交替 pass
存储。它返回最终 pass 所在的数组；VHS workspace 随后把该数组继续视为
`FullAnalytic`，另一个数组则成为可复用的 `DiffedAnalytic` scratch。整个过程不增加或
额外保留数组，PocketFFT factorization、蝶形、twiddle、归一化、AVX 适用条件、
浮点类型和求值顺序均不变。

递进门禁包括三组交错的 160 帧配对、两组 500 帧配对，以及两组正反顺序的
1,000 帧 Exact `current --threads 20` 配对。每组的退出状态、亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和全部有序 `fileLoc` 都一致。1,000 帧两组均由候选获胜：
墙钟中位数从 28.804 降至 28.549 秒（缩短 0.89%）；进程 CPU 时间基本不变，为
283.367 对 283.320 秒（缩短 0.02%），符合“减少关键路径内存复制而不减少算术量”的预期。

最初一次基线先跑的 `--threads 0` 探针噪声较大，因此固定确认只追加两组正反顺序
配对后即停止。确认中位数为 34.305/34.269 秒，属于中性；七个表面全部一致，候选
峰值 private memory 略低。聚焦的存储与并行 RF 测试在正常模式、禁用 AVX 和禁用
全部硬件 Intrinsic 时均通过。

一次仅候选的 2,000 帧运行用时 54.184 秒，平均使用 9.80 个有效核。峰值 private
memory 为 643.3 MiB，时间线有 4 次超过 1 MiB 的回落，最后 6 秒稳定在
634.4-634.7 MiB。这只是有界测量窗口的观察，不宣称普遍降低内存。刷新的 60 次
Exact/IPP-fast、v0.4.0/`current`、default/1/5/10/20 矩阵在每个单元格和跨 worker
设置都保持一套 hash。标准 xUnit v3 共发现 1,613 项测试：1,610 项通过，3 项依赖
环境的测试按预期跳过。

### AVX 实数到复数 FFT 输入 staging

本轮保留候选把复数 PocketFFT 路径中的标量实数输入 staging 循环改为每次四个样本的
AVX 交错写入。load、unpack 和 128-bit lane permutation 仍写出完全相同的
`[real, +0.0]` 分量顺序。这里没有改变浮点运算、FMA、归约、FFT factor、蝶形、
twiddle、归一化或求值顺序；长度为二和尾部样本仍使用原标量表达式，非 AVX 机器
完整走标量路径。调用方输入输出重叠时，也仍先使用既有 plan scratch 再做 staging。

八轮 32,768 点完整 FFT 探针得到相同 SHA-256，耗时中位数从 219.493 降至
216.729 ms（缩短 1.26%）。真实 RF 门禁随后使用三组交错 160 帧配对、两组正反
顺序 500 帧配对，以及两组正反顺序 1,000 帧 Exact `current --threads 20` 配对；
每个长度上的七个兼容面都一致。两组 1,000 帧的基线/候选合并墙钟中位数为
34.711/33.171 秒（缩短 4.44%），CPU 中位数为 294.758/290.016 秒（缩短 1.61%）。
其中一组墙钟由基线快 1.27%，因此结论仅为正常调度波动下的总体小幅提升。

候选在显式零线程、省略参数的默认五 worker 和 20 workers 下，各自重复运行以及
跨模式都产生同一套七项 hash。一次 2,000 帧运行用时 60.957 秒，平均使用 8.94 个
有效核；峰值 private memory 为 367.7 MiB，后半程范围为 365.8-367.5 MiB，并有
3 次超过 1 MiB 的回落。刷新的 60 次 Exact/IPP-fast 矩阵在每个单元格内和跨 worker
设置都保持确定。单独的 AVX-required 调用保证原生 staging 检查不能静默回退到标量；
五项聚焦存储测试在禁用 AVX 和禁用全部硬件 Intrinsic 时也均通过。标准 xUnit v3
共发现 1,613 项测试，其中 1,610 项通过，3 项依赖环境的测试按预期跳过。

### 四 section 托管 SOS 直接输出

本轮保留候选针对常见的四 section 托管 float32 SOS 路径：中心样本直接写入调用方
目标，只把奇延拓的两侧边缘保留为 scratch。系数转换、初始条件、正反向 section
顺序、逐样本表达式顺序、padding 和 IPP 路由均不变；其他 section 数继续使用原来的
扩展缓冲路径。

因果门禁使用同一提交、SDK、机器和 `FolderProfile` 构建的本机干净 main 与候选二进制。
三组交错的 1,000 帧 Exact `current --threads 20` 配对在亮度、色度、原始 JSON、
stdout、归一化 stderr/log 和全部有序 `fileLoc` 上一致。墙钟中位数从 29.63 降至
28.96 秒（缩短 2.3%），CPU 时间从 281.06 降至 276.69 秒（缩短 1.6%）。三组
候选的 CPU 时间都更低，墙钟则赢两组、输一组。直接热调用的托管分配低于 64 字节，
且没有队列或随输入长度保留的 workspace。

刷新的 default/1/5/10/20 Exact/IPP-fast 60-run 矩阵在每个单元格、每个记录表面都
只有一个 hash。聚焦的 46 项 DSP 测试在启用 Intrinsic 和禁用全部硬件 Intrinsic 时
均通过；标准 xUnit v3 套件为 1,607 项通过、3 项环境跳过。

### 重新平衡 current VHS 逆变换调度

新的 320 帧 Exact `current --threads 20` CPU trace 显示，活跃 RF block 工作约为
36.6 CPU 秒，inverse companion lane 约为 14.2 CPU 秒；原来的 12 个 outer worker
加 8 个专用 companion 会让 companion lane 偏空。本轮保留的策略在请求 20 workers
时改用 14 个 outer worker 和 6 个 companion。28-block lookahead 以及既有 cache、输出、
workspace 上限均不变；v0.4.0、少于 20 workers、GNRC 和 sharpness 保持原调度。

这只改变已经相互独立的 inverse 由哪个有界 worker 承担。FFT plan、buffer、运算、
异常优先级、跨场状态、输出、元数据和诊断均未改变。两组反转先后顺序的 1,000 帧
Exact `current` 配对在亮度、色度、原始 JSON、stdout、归一化 stderr/log 和全部有序
`fileLoc` 上一致。合并中位数从 32.962 降至 32.699 秒（墙钟缩短 0.80%），CPU 时间
从 305.711 降至 296.094 秒（缩短 3.15%）。由于 CPU 工作量下降快于墙钟时间，
有效核心数从 9.27 变为 9.06；峰值工作集保持有界，约为 395-397 MiB。

四组交错的 160 帧 IPP-fast `current` 配对也在同七项表面上一致，墙钟中位数从
8.752 降至 8.584 秒（缩短 1.92%）；CPU 时间基本不变，有效核心数从 5.85 提高到
5.95。独立的 v0.4.0 Exact 与 IPP-fast 配对均为中性。刷新的 60 次
default/1/5/10/20 矩阵中，每个单元格的每项表面都只有一个 hash。Release 测试在原生
Intrinsic 下为 1,607 通过、3 个环境跳过；禁用 AVX2 时为 1,607/3；禁用全部硬件
Intrinsic 时为 1,606/4。

### Exact 高 worker 同步预处理

保留的候选仅对请求至少 8 个 worker 的 Exact `current` 路径，把 VHS boxcar/同步预处理上限从
4 提高到 8。默认 5-worker 与全部 IPP-fast 路径继续使用原来的 4-worker 上限。DSP
表达式、运算顺序、场状态、有序提交、元数据和诊断均未改变。

独立同步检测器 A/B 的墙钟中位数从 651.775 降到 404.724 ms（1.610x），输出完全
一致。六组交错的 160 帧 Exact `current --threads 20` 配对把墙钟中位数缩短约 2.4%；
一组 1,000 帧配对从 33.760 降到 32.946 秒（墙钟缩短 2.41%；吞吐 1.0247x，即提升
2.47%），有效核心数从 8.62 增至 9.16。亮度、色度、原始 JSON、stdout、归一化
stderr/日志及有序 `fileLoc` 全部一致；
峰值工作集约增加 2.5 MiB，仍保持有界。最初让 IPP-fast 也使用 8-worker 的版本慢了
3.2%，因此已撤回，IPP-fast 继续保持 4-worker 上限。

最终 60 次矩阵覆盖 Exact/IPP-fast、v0.4.0/`current` 以及默认、1、5、10、20 workers，
每格三次运行；每个单元格的七项采集表面都只产生一套 hash。Release 构建为零警告、
零错误；暂存固定 IPP runtime 后，标准 xUnit v3 共发现 1,609 项测试，其中 1,606 项
通过，3 项因 CUDA/AMF 环境不可用而按预期跳过。

### 托管 AVX Super-Gaussian 频谱掩码

托管 Exact 色度最终滤波器现在使用 AVX，每次把 Super-Gaussian 频谱掩码应用到四个
`Complex32` 值。每个 float 分量先扩展为 double，并逐 lane 保留原标量乘法、减法/加法
以及最终 double 到 float 的转换点。循环不使用 FMA 或归约。任何向量写回前都会检查
两个 double 结果；只要一个 lane 为 NaN 或无穷，该向量及剩余尾部就交给原来的标量
JIT 形态。未对齐 Span，以及 1、2、3 个值的尾部也保持相同标量行为。IPP 掩码路径未改动。

8 对交错的进程级内核测试各自对 178,201 点掩码执行 2,000 次，全部 16 次运行产生同一个
SHA-256。标量墙钟中位数为 1,210.850 ms，AVX 为 167.083 ms，即缩短 86.20%、吞吐
提升 7.247x；CPU 时间中位数降低 86.18%。release 反汇编只出现 `vmulpd`、`vsubpd`
和 `vaddpd`，没有融合乘加。聚焦测试覆盖 539 组有限值、全部向量尾部长度、未对齐切片
和前后哨兵，以及完整的 12 x 12 x 12 异常值交叉组合。默认 JIT、
`TieredCompilation=0`、强制禁用 AVX 和禁用全部硬件 Intrinsic 的证据，均与各自基线的
标量结果一致。

6 对交错的 1,000 帧 Exact `current --threads 20` release 二进制运行，在退出状态、亮度、
色度、原始 JSON、stdout、归一化 stderr/日志和全部有序 `fileLoc` 上一致。候选赢得 5 对，
另 1 对仅慢 0.03%。独立中位数的墙钟从 35.879 秒降到 35.608 秒（0.76%，1.008x），
CPU 时间从 298.148 秒降到 295.141 秒（1.01%），有效核心数从 8.18 升到 8.38
（2.43%）。峰值工作集中位数从 352.5 降到 345.9 MiB，private bytes 从 364.8 降到
357.9 MiB。

最终 release 二进制通过 12 个 Exact、12 个 IPP-fast 配置/线程门禁，以及原生、禁用 AVX、
禁用全部 Intrinsic 的 Exact 门禁；全部七项产物/日志表面与有序 `fileLoc` 均一致。新的
60 次首页矩阵为每个 backend/profile/thread 单元格执行三次完整运行，每个单元格只产生
一套 hash。先前一批测量因出现无关高 CPU 进程而被丢弃；最终接受的批次在每次解码前
都要求外部 CPU 采样足够低。完整 xUnit v3 套件的 1,448 项测试全部通过。

### 实数逆 FFT 最终 radix-4 向量化与解析缓冲区去复制

解析信号的差分修复不再先把完整缓冲区复制到第二个数组再覆盖。改为降序原地处理后，
每次减法读取的源值不变，分配、padding 与后续所有权语义也保持不变。4 对交错的
1,000 帧 Exact `current --threads 20` 运行在全部兼容性表面上一致；墙钟中位数从
39.174 秒变为 39.152 秒，基本中性（0.06%），CPU 时间中位数从 315.130 秒降到
310.140 秒（1.58%）。

32K 实数逆 FFT 中常见的最终 `ido == 1` 阶段现在用 AVX 同时处理四个彼此独立的
radix-4 蝶形。加载值先转置为原来的蝶形布局，每个 lane 保留标量版本的操作数及乘法
顺序；不使用 FMA 或水平归约，标量尾部和禁用 AVX 时的回退保持不变。专用 xUnit v3
oracle 用带符号零、subnormal、最大有限数、无穷以及 signaling/quiet NaN 对完整逆变换
结果与标量实现逐 bit 比较。

8 对交错的进程级内核测试每次执行 4,000 个预热后的 32K inverse，全部产生同一个
SHA-256。墙钟中位数从 697.821 ms 降到 676.900 ms（3.00%）。之后 4 对交错的
1,000 帧 Exact `current --threads 20` release 二进制运行在亮度、色度、原始 JSON、
stdout、归一化 stderr/日志以及全部有序 `fileLoc` 上一致，候选胜出 4/4。墙钟中位数
从 32.971 秒降到 32.323 秒（1.96%，1.020x），CPU 时间从 278.195 秒降到
267.500 秒（3.84%）。

独立的 1,000 帧采样运行峰值工作集为 394.2 MiB，private bytes 为 404.5 MiB；首三分之一
和末三分之一中位数不升反降，没有观察到缓冲区滞留或 OOM 趋势。Exact/IPP-fast、
v0.4.0/`current`、`--threads 0`/默认 5/`--threads 20` 随后通过 24 次 release 二进制
兼容门禁，覆盖原生及标量 FFT 路径。刷新的 60 次首页矩阵在五种 worker 模式下每个
profile 都只保留一套 hash。完整 xUnit v3 套件的 1,448 项测试全部通过。

### AVX2 CTI 倒数查表 gather

`current` CTI 距离阶段继续使用固定的 2048 项倒数尾数表和相同的 float32 位构造。
在支持 AVX2 的主机上，八个彼此独立的 bucket 索引现在通过一次 `GatherVector256`
读取；符号位、指数位、零/subnormal 到无穷、高指数到带符号零，以及 NaN payload
quiet 化都用逐 lane 整数位运算重建。没有 FMA、归约、重结合、共享 scratch 或新的
逐样本分配；原标量查询继续作为回退。

聚焦 xUnit v3 测试覆盖全部 2048 个表 bucket、正负符号、零、subnormal、指数边界、
无穷、signaling/quiet NaN payload 和标量尾部；原生 AVX2 与强制禁用 AVX2 两种运行
均通过。八组交错、每次 40 轮的内核配对在全部 16 次运行中只有一套 SHA-256。
墙钟中位数从 1763.352 降至 912.073 ms（减少 48.28%，吞吐 1.933x），CPU 时间
中位数从 1710.938 降至 906.250 ms（减少 47.03%）。

四组交错 1000 帧 Exact `current --threads 20` release 二进制配对在退出状态、2000 个
fields、亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序 `fileLoc` 上
一致，候选胜出 4/4。墙钟中位数从 34.068 降至 33.462 秒（减少 1.78%，吞吐
1.018x），CPU 时间从 291.781 降至 286.734 秒（减少 1.73%），有效核心从 8.56
增至 8.57。峰值工作集中位数从 345.9 增至 347.4 MiB，private bytes 从 358.1
增至 359.1 MiB；四次独立运行中观测到的峰值保持有界。

最终 release 二进制矩阵覆盖 Exact/IPP-fast、v0.4.0/`current`、`--threads 0`、默认
5 和 `--threads 20`，并分别验证原生及强制禁用 AVX2 的候选路径。全部 36 次运行
在九项兼容面及跨线程确定性上完全一致。刷新的 30 次 `current` 首页矩阵在五种
worker 模式下每个 profile 都只有一套 hash。加载原生 IPP runtime 后，完整 xUnit v3
套件的 1447 项测试全部通过。

### 有界 current VHS companion inverse 调度

高 worker VHS `current` 原先会从每个 RF block worker 通过 `Task.Run` 启动 analytic
companion inverse，随后同步等待。采样显示存在嵌套 ThreadPool 调度和被阻塞的外层
workers。本次隔离改动改用解码器自有的有界队列及固定后台 workers，同时保持两种
inverse FFT 实现、表达式、缓冲区、异常优先级和有序提交不变。它只在没有 input
processor 且 worker 数超过现有 12-block 预取上限时启用，因此 `--threads 20` 使用
8 个 companion workers；它们在第一次符合条件的 inverse 时才启动，而有状态
sharpness 会把串行 block 路径限制为 1 个。队列或 worker 创建失败时仍按原来的
real-then-companion 串行顺序执行。

三组交错 200 帧 Exact `current --threads 20` A/B 在退出状态、亮度、色度、原始
JSON、stdout、归一化 stderr/日志和全部有序 `fileLoc` 上一致；配对墙钟变化中位数
减少 1.61%。另一次 1000 帧配对在同样表面上全部一致，墙钟从 34.732 降至
34.000 秒（减少 2.11%，吞吐 1.022x）；CPU 时间从 284.766 降至 279.500 秒，
有效核心从 8.199 增至 8.221。候选前半/后半工作集峰值为 352.2/351.4 MiB，
有界调度器没有逐步增长或 OOM。

默认 5 workers 和 `--threads 0` Exact 运行也在全部表面上一致。200 帧 IPP-fast
配对全部一致，墙钟从 7.137 降至 7.102 秒；该 0.49% 筛查差异视为噪声，不归因
为 IPP 提速。加载原生 IPP runtime 后，全部 1435 项 xUnit v3 测试通过。

最终审阅补丁把 worker 改为延迟创建，将有状态 sharpness 限制为 1 个 companion，
并在销毁每个完成信号前等待 `Set` 完全返回。与表格候选交错执行的三组 200 帧配对
再次在全部表面上一致，墙钟变化为 -4.47%、+2.53%、-2.31%。由于当时另一个前台
负载正在运行，这些时间只用于排除回退，不计入表格。最终一次 1000 帧运行与保存的
全部产物和归一化诊断一致；前/后半程工作集峰值为 355.2/353.8 MiB，末尾样本为
353.6 MiB。

### 有序 AVX TBC sinc 累加

16-tap 内部 TBC sinc 路径原本已使用 AVX/FMA 计算插值权重和乘积。本次隔离改动
保持这些指令、float32 乘积、double 累加、cast 点和从左到右的加法顺序不变。
16 次加法通过标量 SSE2 intrinsic 直接展开，每个新 tap 固定为左操作数，与基线的
NaN payload 顺序一致；同时省去对随后会被完全覆盖的栈缓冲区做冗余清零。标量和
边界路径完全不变。

八组交错单线程内核配对保持相同 SHA-256，批次中位数从 259.624 降至 233.064 ms
（减少 10.23%，吞吐 1.114x），候选胜出 8/8。产品决策仍以完整解码器为准：三组交错执行的 1000 帧
Exact `current --threads 20` 配对在退出状态、field 数、亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和有序 `fileLoc` 上全部一致，候选胜出 3/3。平均墙钟从
35.242 降至 35.179 秒（减少 0.18%，吞吐 1.002x）；平均 CPU 时间从 281.84 增至
286.22 秒（增加 1.55%），平均活跃核心从 8.00 增至 8.14。

24 次确定性门禁覆盖 Exact/IPP-fast、v0.4.0/`current` 以及 `--threads 0`、默认 5、
`--threads 20`；每个产品表面都与基线一致，各线程模式之间也一致。默认、禁 FMA、
禁 AVX 和完全标量的真实 RF 运行同样逐项一致。不同正负 NaN payload、无穷和
有符号零也与保存的 main 二进制逐 bit 一致。34 项 TBC 聚焦测试分别在正常
intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下通过。完整 xUnit v3 套件通过
1429 项，另有四项本地 IPP runtime 测试按预期跳过。

另一次 2000 帧计数器门禁精确完成全部 4000 个 fields，墙钟从 68.724 降至
68.473 秒（减少 0.37%，吞吐 1.004x）。候选工作集中位数 353.1 MiB、最大
359.6 MiB，首段/末段三分之一中位数为 352.0/357.2 MiB。九个启动后的
200 帧区间保持在 6.446-6.699 秒，因此吞吐没有逐段衰减。总分配 1302.4 MiB，
GC 暂停合计 73 ms。

### 托管 AVX CTI 行快照

CTI 在四个 pass 的每一次开始前，都会把 float64 色度行刷新为 float32 快照。这个隔离
改动复用已经验证的托管 AVX 转换 helper，每轮同时把八个 double 转成八个 float；原有
cast、padding、标量尾部、目标 buffer、pass 边界和不支持 AVX 的行为保持不变，也没有
改变 CTI 运算、状态、调度或分配。

18 项 CTI 聚焦测试在正常 intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下全部通过。
转换 special-value 测试也在原生和禁用 AVX 路径通过，逐 bit 比较正负零、subnormal、
无穷、NaN、未对齐目标和标量尾部。完整 xUnit v3 套件通过 1,428 项，另有四项本地
IPP runtime 测试按预期跳过。

八组交错执行的长 CTI 内核配对保持一套输出 hash 和相同分配量，候选 8/8 胜出：墙钟
中位数从 2,522.737 降到 2,396.830 ms（减少 4.99%，吞吐 1.053x），CPU 中位数从
2,515.625 降到 2,390.625 ms（减少 4.97%）。

三组逆序执行的 1000 帧 Exact `current --threads 20` 配对在退出状态、field 数、亮度、
色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 上全部一致，候选 3/3
胜出；平均墙钟从 36.603 降到 35.631 秒（减少 2.66%，吞吐 1.027x），进程 CPU 从
297.333 降到 283.583 秒（减少 4.62%）。另 24 次运行覆盖 Exact/IPP-fast、
v0.4.0/`current`、`--threads 0`/默认 5/`--threads 20`；每组基线与候选以及每个
profile 的线程模式都在全部兼容表面上一致。

另一次 2000 帧候选运行在 69.119 秒内完成全部 4000 个 fields。峰值工作集为
355.75 MiB，最终为 353.52 MiB，首段/末段四分之一均值为 341.80/350.72 MiB，
未出现持续增长的峰值或 OOM。这是局部计算量下降，不作为多核利用率提升的结论。

### 之前的托管 AVX double-complex 逆 FFT 归一化

这个保留的历史候选基于已合并 main `ea1bb8e`。

逆变换会把每个实部和虚部乘以同一个双精度归一化因子。候选使用一个
`Vector256<double>` 同时处理两个相互独立的复数值，并保持标量操作数顺序。它不使用
FMA、归约、重结合、共享状态或新分配；原来的标量循环仍负责尾部与不支持 AVX 的路径。
JIT 汇编包含一条 `vmulpd`，没有 FMA 指令。

专用逐位等价测试覆盖长度 2、4、8、32 和 512 的变换，并包含正负零、subnormal、最小
normal、正负一、最大有限值、无穷以及不同 NaN payload。五项存储测试在正常 intrinsic、
禁用 AVX 和禁用全部硬件 intrinsic 下均通过。完整 xUnit v3 套件通过 1,426 项，另有四项
因 IPP runtime 不可用而按预期跳过。

八组顺序相反的长度 32,768 逆变换内核配对，每次测量执行 3,000 次变换。墙钟中位数从
986.10 降到 727.61 ms（减少 26.2%），CPU 中位数从 1,000 降到 750 ms（减少 25.0%）。
输出 hash 完全一致，两个版本都分配 616 bytes。

三组顺序相反的 1000 帧 Exact `current --threads 20` 配对在九个兼容表面上全部一致：
亮度、色度、JSON、stdout、归一化 stderr 与日志、有序 `fileLoc`、帧数和元数据。平均墙钟
从 39.867 降到 39.515 秒（减少 0.88%），CPU 从 315.260 降到 305.969 秒（减少 2.95%）。
三组墙钟方向都对候选有利，分别为 -2.10%、-0.20% 和 -0.35%。平均活跃核心数从 7.91
变为 7.74；这是局部计算量下降，不作为多核扩展能力提升的结论。峰值工作集保持有界，
基线和候选观察到的最大值分别为 650.6 MiB 与 396.2 MiB，未发生 OOM。

### 托管 AVX/AVX2 radix-11 PocketFFT butterfly

托管 float32 PocketFFT 的 radix-11 pass 现在用 AVX 同时计算四个连续频率索引；当
radix 11 是最终 stage 时，则使用 AVX2 gather 同时读取四个独立 packet，并连续写出结果。
每个 lane 都保持原标量 pair、系数乘法、加减、复数 twiddle 和转换顺序。超过保守溢出
界限的有限输入、非有限输入、标量尾部以及不支持所需 ISA 的主机继续执行原标量路径。
没有引入 FMA、归约、重结合、共享状态或新的样本级分配；unsafe 仅用于固定数组后的
packet gather/store。

61 项 mixed-radix 兼容测试在正常 intrinsic、禁用 AVX2、禁用 AVX 和禁用全部硬件
intrinsic 下均通过。专用直接 plan 测试在 forward/backward 两个方向覆盖长度 55、121
和 363，并包含正负零、subnormal、最小 normal、最大有限值、无穷和不同 NaN payload。
两次独立的长度 363、每次 10 组配对内核测试保持输出 bit 完全一致，中位数的中位数从
103.415 降到 34.925 ms（减少 66.23%）。这是隔离内核证据，不是端到端提升结论。

与 main `dbc617e` 顺序相反的三组 1000 帧 Exact `current --threads 20` 配对在九个兼容
表面上全部一致，候选 3/3 胜出。平均墙钟从 37.328 降到 36.734 秒（减少 1.59%，
吞吐 1.016x），进程 CPU 从 295.823 降到 293.208 秒（减少 0.88%），平均活跃核心数
从 7.925 变为 7.982。另一次候选 2000 帧运行在 70.139 秒内完成全部 4000 个 field，
并得到 4000 个唯一有序 `fileLoc`。峰值工作集为 647.43 MiB，结束时为 604.34 MiB，
三个三分区间的工作集均值为 590.37/598.75/601.05 MiB，跳过前 20% 后的线性斜率为
-24.81 MiB/min；未观察到持续增长或 OOM。

### 之前的托管 AVX radix-3 PocketFFT butterfly

托管 float32 PocketFFT 的 radix-3 pass 现在用一个 `Vector256<float>` 同时计算四个相互
独立的复数索引。每个 lane 保留原标量 pair、系数乘法、加减和复数 twiddle 顺序。包含
非有限值或超过保守溢出界限的数据包继续执行原来的四个标量索引；尾部和禁用 AVX 的
主机也保留标量路径。向量路径没有引入 FMA、归约、重结合、共享 scratch 状态、分配或
跨 transform 状态。

60 项 mixed-radix 兼容测试在正常 intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下均
通过。专用直接 plan 测试在 forward/backward 两个方向覆盖长度 33、726 和 990，并分别
验证会进入 AVX 的正负零、subnormal、最小 normal、正负一，以及触发标量回退的最大
有限值、无穷和不同 NaN payload。优化后的 JIT 汇编只包含分离的 `vmulps`、`vaddps` 和
`vsubps` 蝶形与 twiddle 运算，没有 FMA 指令。

六组顺序相反的内核配对中，长度 726 的平均用时从 712.391 降到 705.693 ms（减少
0.94%），长度 990 从 740.479 降到 709.507 ms（减少 4.18%），输出 hash 完全一致。
三组顺序相反的 1000 帧 Exact `current --threads 20` 配对在九个兼容表面上全部一致：
平均墙钟从 37.288 降到 36.909 秒（减少 1.02%），CPU 从 301.984 降到 292.766 秒
（减少 3.05%），平均活跃核心数从 8.10 变为 7.93。三组墙钟方向为 -0.79%、+0.21%
和 -2.46%；基线和候选的有界最大工作集分别为 443.4 MiB 与 355.6 MiB。三组
`--threads 0` 配对也在全部兼容表面上一致，平均墙钟从 41.030 降到 40.219 秒。
v0.4.0 与 IPP-fast profile 不会调用这条托管 current-profile FFT 路径。

### 之前的托管 AVX radix-5 PocketFFT butterfly

托管 float32 PocketFFT 的 radix-5 pass 现在使用一个 `Vector256<float>` 同时计算四个
相互独立的复数索引。每个 lane 都保留标量加减、系数乘法、复数 twiddle 和转换顺序。
包含非有限值或超过保守溢出界限的数据包改走四个标量索引；尾部和不支持 AVX 的主机
也保留标量路径。没有 FMA、归约、重结合、共享 scratch 状态、新分配或跨 transform 状态。

59 项 mixed-radix 兼容测试在正常 intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下均
通过。专用标量参考测试使用直接长度 55 方案，分别覆盖会进入 AVX 的正负零、subnormal、
最小 normal 和正负一，以及触发标量回退的最大有限值、无穷和不同 NaN payload；forward
和 backward 均逐位比较。现有 double radix-8 AVX 路径还会按 plan 特定溢出界限预检，
并对极值/非有限值回退；四项存储/重叠测试在三种 intrinsic 模式下覆盖其向量和回退路径。
radix-5 存储蝶形的 JIT 汇编包含四条 `vmulps`、四条 `vaddps`、一条 `vsubps`，且没有
FMA 指令。

生产尺寸的正反变换内核循环 128 次，墙钟从 757.745 降到 600.026 ms（减少 20.8%），
CPU 从 765.625 降到 671.875 ms（减少 12.2%），hash 一致且没有 GC。两组顺序相反的
1000 帧 Exact `current --threads 20` 配对在九个兼容表面上全部一致。平均墙钟从
38.483 降到 37.800 秒（减少 1.78%），CPU 基本持平，为 308.664 与 308.188 秒，平均
活跃核心数从 8.02 增至 8.15，平均峰值工作集从 361.6 降至 353.1 MiB。两组配对的墙钟
方向分别为 -0.54% 和 -3.01%，因此保守的端到端结论采用合并后的 1.78%；内存保持有界，
未发生 OOM。

### 之前的托管 AVX radix-8 PocketFFT butterfly

托管 float32 PocketFFT 的 radix-8 pass 现在使用一个 `Vector256<float>` 同时计算四个
相互独立的复数索引。每个 lane 都保留标量加、减、乘、旋转和 twiddle 的运算顺序；
尾部和不支持 AVX 的主机继续执行未改动的标量循环。向量路径不包含 FMA、归约、重结合、
共享 scratch 状态、分配或跨 transform 状态。

58 项 mixed-radix 兼容测试在正常 intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下均通过。
新增的固定标量 oracle 测试使用长度 3,840 的 transform，覆盖正负零、正负最小 subnormal、
正负最小 normal、正负三分之一和正负一。forward 与 backward SHA-256 在三种 intrinsic
模式下完全一致。

两组顺序相反的 1000 帧 Exact `current --threads 20` 配对合并后，平均墙钟从 36.800
降到 36.149 秒（低 1.77%），CPU 从 308.508 降到 298.828 秒（低 3.14%）。两组交错的
160 帧 Exact 配对也由候选获胜；两组 IPP-fast 配对的墙钟保持中性。顺序相反的
`--threads 0` 和 `--threads 1` 检查输出完全一致，合并后的单 worker CPU 基本持平，
因此不宣称串行加速。

刷新矩阵的 30 次运行在每个后端的默认、1、5、10、20 workers 之间，亮度、色度、原始
JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 全部一致。候选两次 1000 帧峰值为
352.1 和 450.5 MiB，基线为 370.6 和 370.2 MiB；矩阵最大值是单 worker 下两版本共同的
817.0 MiB，未见渐进增长或 OOM。

### AVX current 色度 ACC 分段缩放

`current` VHS 自动色度增益路径现在用托管 AVX 同时缩放四个相互独立的样本。gain 递推
继续以标量方式按原顺序执行，再构造四值向量。所有有限值组保持原有 double 到 float32、
double 乘法以及结果到 float32 的转换点；非有限值组和不支持 AVX 的主机执行原标量表达式。
没有 FMA、归约、重结合、状态边界移动、新数组或额外的池化生命周期。

15 项聚焦 xUnit v3 测试在正常 intrinsic、禁用 AVX 和禁用全部硬件 intrinsic 下均通过。
逐位测试覆盖向量尾部、正负零、subnormal、最大有限值、无穷和不同 NaN payload。JIT 检查
确认 gain 加法仍为标量，只使用 AVX 转换与乘法指令，且没有 FMA 指令。

两次独立会话中的五组交错 1000 帧 Exact `current --threads 20` 配对有四组由候选获胜。
两组会话把墙钟中位数从 34.782 降到 34.446 秒（低 0.97%），CPU 从 295.266 降到
291.602 秒（低 1.24%）。三组会话把墙钟从 35.255 降到 35.052 秒（低 0.57%）；CPU
中位数受噪声影响高 2.20%，因此不宣称 Exact CPU 效率提升。两组 IPP-fast 配对把墙钟
从 31.764 降到 31.247 秒（低 1.63%），CPU 从 202.539 降到 195.578 秒（低 3.44%）。

所有配对的退出状态、亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc`
均一致。额外门禁在 Exact 和 IPP-fast 下覆盖 `--threads 1`、显式零、默认 5 和
`--threads 20`。候选和基线峰值内存都保持在已有约 715 MiB 的观察进程窗口内，未见
渐进增长或 OOM。

### Worker-local current VHS radix 扫描

三级 `current` VHS 电平分位数路径现在通过固定的源指针与直方图指针扫描每个 worker 的
私有 radix 直方图。worker 分区、sortable-prefix 转换、异常值回退、bucket 选择和整数递增
都不改变；候选只移除重复的托管数组边界检查和地址计算。

对 1,048,576 个值、4 个 workers 的 6 组长进程微基准，把扫描中位数从 1.2953 降到
1.1646 ms（低 10.1%），结果位一致。四组交错的 320 帧 Exact
`current --threads 20` 配对全部由候选获胜：墙钟中位数从 16.4905 降到 16.2279 秒
（低 1.59%），CPU 从 132.99 降到 127.28 秒（低 4.29%），峰值工作集中位数从
403.6 降到 401.4 MiB。两组反序 1000 帧配对也都由候选获胜：墙钟从 40.321 降到
39.842 秒（低 1.19%），CPU 从 325.28 降到 317.73 秒（低 2.32%），候选峰值工作集
保持在约 406 MiB。默认 5 workers 的一组 320 帧配对墙钟为 31.483/31.506 秒，视为持平，
同时 CPU 时间降低 2.50%。

所有配对的退出状态、亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc`
均一致。启用硬件 intrinsic 时 34 项聚焦 xUnit v3 测试全部通过；禁用后 33 项通过，另有
一项 AVX 专用 edge-scan 测试按设计跳过。baseline/candidate 门禁覆盖 `--threads 0`、默认 5 和
`--threads 20`，高 worker 的重复运行在该模式内保持确定。不同请求 worker 模式不视为
共享同一 hash oracle。

### 直接分段扫描 VHS Envelope

请求 20 个及以上 workers 时，分阶段 VHS payload 组装不再先把完整 RF Envelope 复制到
span workspace；materializer 保持已有 decoder blocks 存活，并直接读取其 Envelope 分段。
均值仍采用原有 128-sample 递归切分、8-lane float32 叶节点求和、转换点和加法顺序；
dropout 扫描仍保持索引顺序、阈值、迟滞、合并距离、最小长度和最终范围顺序。低线程
保留原有连续复制与扫描；现有调用者仍可显式触发完整 materialization。共享的
idle/ordinary/staged 原子状态会阻止普通缓存操作与 staged 获取同时进入。staged lease 释放前
拒绝普通读取和显式缓存失效，避免仍被分段分析引用的池化 block 被驱逐并提前归还。

高线程测试跨越 block 边界，在 payload 组装期间保持目标 Envelope 未初始化，逐位比较均值，
并用多个窗口和阈值与连续 detector 对照，最后验证延迟完整 materialization。它还验证活动
lease 期间普通读取与缓存失效会被拒绝，并在释放后恢复。另一个阻塞 loader 回归先启动普通
读取，再确认 staged 获取被拒绝、loader 最大并发保持 1，直到普通操作结束。低边界测试
使用门槛下一个 worker，固定原连续行为。完整 1,425 项测试通过；禁用全部 .NET hardware
intrinsic 后，13 项 reduction 和 34 项 block-cache 测试也全部通过。

两组正反顺序 1000 帧 Exact `current --threads 20` 配对各产生 2000 个有序 field，退出状态、
亮度、色度、原始 JSON、stdout、归一化 stderr/log 和有序 `fileLoc` 全部一致。墙钟中位数
从 43.001 降到 42.880 秒，CPU 从 342.50 降到 324.50 秒（低 5.26%），峰值工作集从
753.0 降到 721.2 MiB。两组墙钟变化均为负，但只宣称 0.28% 的中位数提升。两组 160 帧
v0.4.0 配对把墙钟中位数从 10.893 降到 10.670 秒（低 2.05%），CPU 从 78.44 降到
77.49 秒，峰值工作集从 795.1 降到 752.9 MiB。

本地只读审查在发布前发现了缓存所有权竞态。四组正反顺序 1000 帧原子门前后配对的九类
兼容表面全部一致。baseline/candidate 墙钟中位数为 39.770/39.932 秒，各组变化为
+0.94%、+1.15%、-1.04%、-0.03%，各胜两组。CPU 中位数从 320.23 降到 314.67 秒
（低 1.74%），峰值工作集中位数从 405.25 降到 399.84 MiB。因此最终原子门归类为性能
中性，不宣称墙钟加速或回退。

另一个正式打包方式的 160 帧 Exact `current` 四组 A/B 各胜两组。baseline/candidate 的
墙钟中位数为 7.691/7.909 秒，CPU 为 67.50/68.02 秒，各组变化方向互相矛盾，因此归类为
不确定，不宣称短窗口加速或回退。公开矩阵如实列出其 Exact `current --threads 20` 中位数，
但不把跨批单元格当作因果证据。60 次 .NET 与 15 次 Python PR341 测量均在各 profile 内
只有一套 hash；Python v0.4.0 的 15 次运行产生 15 套不同的亮度、色度、JSON 和归一化日志
hash，因此严格 oracle 仍是 `g4315520 --threads 0`。

### 直接输出的托管 double PocketFFT

托管 double 精度 complex FFT plan 现在根据 factor pass 的奇偶，把调用者输出或 worker-local
scratch 选为初始 source。每一遍仍在相同两个 span 之间交替，但最后一遍必定落到调用者输出，
从而移除原来的最终整数组复制和第二个 worker-local `Value[]` buffer。因子分解、twiddle、
radix 顺序、数据类型、归一化和每个浮点表达式均未改变，也没有引入 FMA 或重结合。
complex 输入/输出重叠继续采用等价于 memmove 的 span copy；real 输入存储与 complex 输出
重叠时走原来的双 buffer 结果路径，并在全部输入消费后才复制。

3 项标准 xUnit v3 测试冻结长度 2、4、8、64、512、32768 和 131072 的 forward、inverse、
real-forward hash，并覆盖长度 8、64、512 的完全重叠及前后偏移重叠。特殊值路径一致性用例
把正负零、subnormal、最大有限值、无穷和不同 NaN payload 在重复执行、caller-output 与原地
存储路径间逐位比较，real 用例还会经过受保护的双 buffer 重叠 fallback。由于 NaN payload
选择可能因 CPU 而异，该用例明确不是依赖机器的特殊值绝对 oracle。测试在原生硬件、禁用
AVX 和禁用全部 .NET hardware intrinsic 三种模式均通过。

默认 32768-sample RF block 的 10 组生产形状微基准把 real-forward 加 complex-inverse
中位数从 1768.90 降到 1515.88 ms（低 14.30%，吞吐 1.167x），候选 10 组全胜且 hash
一致。之后带重叠保护的最终 build 测得 1498.46、1516.92、1560.97 ms，覆盖此前候选
中位数，确认正常非重叠热路径保留了收益。

最终候选的 4 组 160 帧 Exact `current` 5-workers 配对在退出状态、field 数、亮度、色度、
原始 JSON、stdout、归一化 stderr/log 和有序 `fileLoc` 上全部一致，候选赢 3 组。墙钟
中位数从 20.72 降至 20.36 秒（低 1.73%），进程 CPU 时间从 84.20 降至 83.51 秒
（低 0.83%），峰值工作集中位数从 370.5 降至 364.2 MiB。该同一时刻 A/B 是 5-workers
路径的因果门禁；刷新后的公开表中倍率较低来自跨批分母/计时变化，不是候选回退。

正常生产路径的两组正反顺序 1000 帧 Exact `current --threads 20` 配对各产生 2000 个
有序 field。墙钟中位数从 41.10 降至 40.12 秒（低 2.38%），CPU 时间从 336.77 降至
328.91 秒（低 2.33%），峰值工作集从约 439.8 降至 416.7 MiB；九类兼容表面全部一致。
公开 90-run 矩阵中，每种 .NET profile/mode 和 Python PR341 profile/mode 也都只有一套
hash。Python v0.4.0 的 15 次运行每次都产生不同的亮度、色度、JSON 和归一化日志 hash，
因此严格 oracle 仍是 `g4315520 --threads 0`。

### 无边界检查的托管 float32 SOS 状态访问

托管 Exact float32 SOS 通用内核保留已经验证的每节两个 float 状态布局，但通过受 GC 跟踪的
span 引用访问递归状态。JIT 反汇编确认，正向和反向内层循环中的两个状态边界分支均已消失，
标量乘法、加法和减法顺序保持不变；没有引入 FMA、SIMD 重结合、转换、padding、生命周期或
所有权变化。

6 组交错的 160 帧 Exact `current --threads 20` 配对在九类产物、元数据、控制台和归一化日志
表面上全部一致，候选赢得 5 组。墙钟中位数从 11.499 降至 11.373 秒，低 1.10%；吞吐提升
1.12%，CPU 时间从 92.133 降至 90.695 秒，低 1.56%。4 组默认 5 workers 配对从 21.651
降至 21.555 秒，低 0.44%，候选赢得 3 组；0.74% 的 CPU 增幅和工作集变化均在短跑噪声内。
这些 A/B 脚本未传入 `--start`，因此使用 CLI 默认值 `--start 0`；其 160 帧时间不能与从
第 100 帧开始的矩阵直接比较。

1000 帧 Exact `current --threads 20` 配对从 42.463 降至 42.221 秒，墙钟减少 0.57%；CPU
时间从 351.297 降至 347.672 秒，低 1.03%，峰值工作集从 439.2 降至 437.7 MiB。这仅证明
本门禁内存有界，不构成普遍内存降低声明。6 次基线/候选线程门禁覆盖 `--threads 0`、默认 5
和 `--threads 32`，九类表面全部一致。

独立的受检查索引 float32 参考测试使用固定位模式，覆盖 5、8、10、31、32、33 和 64 个
sections；其聚合 SHA-256 为
`61A8966C55B1331509E0A60D6B731FA125F9406185C2C4AAF4E4CBC42F16C80D`，并在正常模式及禁用
全部 .NET hardware intrinsics 时通过。

### 无整段反转的托管 float32 SOS 第二遍

托管 Exact float32 前后向 SOS 路径原先依次执行正向滤波、整段反转、再次正向滤波，
最后再反转回来。现在第二遍从原 span 的最后一个样本走到第一个样本，并把结果写回同一
索引；它看到的样本顺序和端点初始条件完全相同，同时移除了两次完整缓冲区反转。1、2、
4 节及通用节数内核仍保持相同的逐样本节顺序、表达式、转换点和递归状态更新；没有引入
FMA、SIMD 重结合或精度变化。
该较早候选基于已合并的 main `73dd014`；被测源码 blob 为
`c3aac76922ad525884cf26779b2035db76248547`，基线 blob 为
`766e0926fec7c07bb2bc0a20c0c39824b8f05996`。

21 组正反顺序的 32K 微基准配对覆盖 2、4、5 个 SOS sections。基线/候选中位数分别为
154.540/151.793 微秒（低 1.78%）、195.178/190.025 微秒（低 2.64%）和
278.516/275.540 微秒（低 1.07%），所有输出 SHA-256 均一致。40 项 DSP 聚焦测试在正常
模式及禁用全部 .NET hardware intrinsics 时各通过一次，共 80 次标准 xUnit v3 执行。

8 组交错的 160 帧 Exact `current` 配对中，候选赢 6 组；配对中位墙钟时间下降 2.43%，
吞吐提升 2.49%，CPU 时间下降 2.69%。另一次 Exact v0.4.0 的 160 帧配对也完全匹配。
每组的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 都一致。

1000 帧 Exact `current` 配对从 39.242 降到 37.908 秒，墙钟减少 3.40%；CPU 时间从
330.656 降到 310.141 秒，减少 6.20%。基线首段/末段三分之一工作集中位数为
385.7/387.7 MiB，峰值 391.3 MiB；候选为 380.9/384.2 MiB，峰值 387.8 MiB。这证明
本门禁内存有界，不构成普遍内存降低声明。6 次线程门禁覆盖 `--threads 0`、默认 5、
`1`、`5`、`10` 和 `20`，所有模式的七类兼容表面完全一致。

### 保留输入的 real FFT 首遍

保留输入的 real FFT 路径原先会先把完整输入复制到池化 packed 数组，再由首个 radix pass
复制并变换到第二个池化数组。现在会预先租用两个工作数组，并直接从调用者的只读 span
执行首遍。后续 radix pass、packed spectrum 输出、binary64 表达式和运算顺序均未改变；
owned-input 路径也未改变。最终 packed 数组最后归还到池，以保持旧路径的热 buffer 复用顺序。

最终两组正反顺序配对中，每个进程执行 20,000 次已预热的 32K forward+inverse。保留输入的
forward 平均从 111.773 微秒降到 107.062 微秒，时间减少 4.22%；完整 forward+inverse 从
250.744 微秒降到 248.181 微秒，减少 1.02%。每次运行的 forward 与 inverse SHA-256 均完全
相同。聚焦逐位测试还覆盖长度 2、4、4096 和 32768，逐字节验证调用者输入、检查输出尾部
哨兵，并把保留输入路径与现有 owned-input 路径比较。

最终 v0.4.0 两组 160 帧 A/B 的基线中位数从 8.282 降到 8.237 秒，低 0.54%；最终一组
`current` 400 帧从 16.184 降到 16.010 秒，低 1.08%。每组的亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和有序 `fileLoc` 均一致。另一次 1000 帧 `current` 运行同样匹配七个表面，
且内存保持有界：基线首段/末段三分之一工作集中位数为 649.1/643.9 MiB，峰值 681.9 MiB；
候选为 644.3/641.5 MiB，峰值 686.2 MiB。这不构成普遍内存降低声明。

12-run 确定性矩阵覆盖 Exact v0.4.0 与 `current` 的 `--threads 0`、默认 5、`1`、`5`、`10`、
`20`，每个 profile 内全部表面稳定。禁用 AVX 与 AVX2 后的 4 项固定 hash 测试也通过。
完整 Release 套件通过全部 1416 项 xUnit v3 测试。

### 融合 Exact VHS 解析频谱遍历

Exact VHS 解析路径原先会完整遍历 complex 频谱三次，依次应用 RF video filter、MTF filter
和 real Hilbert 缩放。现在按同一顺序在一次遍历中完成三阶段。两次 complex 乘法仍使用原有
binary64 FMA 表达式和舍入点，之后仍是同一个 real 乘法。非有限值 pair 使用旧的标量顺序，
发生 Span 别名时则回退到原来的三遍实现。

12 组交替配对在 1,048,576 个元素上把预热后的内核中位数从 4.280 ms 缩短到 2.976 ms，
时间减少 30.47%，吞吐为 1.438x；输出逐位一致且稳态零分配。4 组 400 帧交错配对的全部
采集表面一致，端到端墙钟中位数从 16.50 降到 16.33 秒，约改善 1.0%。
别名保护审阅后，对最终源码只补跑一次 12 组配对复查，测得 4.246 对 2.833 ms（1.4984x）。
这确认正常非别名内核保持完整，但不替代上面固定记录的完整批次测量。

长兼容性观察对两种 Exact 行为 profile 各执行一组基线/候选 1000 帧 `--threads 20` 配对。
`current` 测得 38.198 对 37.951 秒（低 0.65%），v0.4.0 测得 48.146 对 47.135 秒
（低 2.10%）。这些只是单组配对观察，不作为持续吞吐声明。候选首段/末段三分之一
工作集中位数在 `current` 为 462.4/462.9 MiB，在 v0.4.0 为 434.5/437.5 MiB：保持有界且
接近稳定，但实测有小幅上升。CPU 和单次峰值内存会随运行波动，因此不作普遍 CPU 或
内存降低声明。

每次 A/B 的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 均一致。
另一次 12-run 候选矩阵覆盖两个 Exact profile，以及 `--threads 0`、默认 5、`1`、`5`、
`10`、`20`；另两次运行禁用全部硬件 intrinsic，并与正常 `--threads 1` 产物一致。刷新的
六路径表中 60 次 .NET 运行在每个 profile/thread 组的全部采集表面也都只有一套 hash。
Release 构建通过全部 1416 项标准 xUnit v3 测试；聚焦的 28 项测试在完全标量进程中再次通过。

### 托管 complex real-input 直接暂存

caller-buffer 托管 complex FFT 原先会先用 real double 填满整条 `Complex` 目标，再把该目标
复制到 plan 的线程本地工作值。real-input 入口现在会把 double 直接写入同一组工作值，然后
调用未改变的 FFT execute 路径。因子分解、蝶形运算及其顺序、归一化、scratch 选择和最后的
`Complex` 输出转换均未改变。

8 组正反顺序微基准每次测量运行 512 次已预热的 32K 变换，稳态分配为零。基线中位数为
437.804 us/次，候选为 424.065 us/次，缩短 3.14%；checksum 与抽样输出位完全一致。4 组
200 帧交错配对的全部采集表面一致，墙钟中位数从 9.93 降至 9.52 秒；因果结论仍采用更长门禁。

两组正反顺序的 1000 帧 Exact `current --threads 20` 配对每次均产生 2000 个有序 field。
墙钟中位数从 40.030 降至 39.448 秒（缩短 1.45%），CPU 时间中位数从 323.492 降至
317.922 秒（减少 1.72%）。基线与候选的采样峰值工作集中位数分别为 444.3 MiB 和 406.0 MiB；
单次峰值会随进程放置变化，因此这里只视为内存有界证据，不作普遍内存降低声明。

所有长短运行的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 均一致。
另一次 24-run 门禁覆盖 Exact/IPP-fast、两个行为 profile、`--threads 0`、默认 5 和
`--threads 20`；另外 4 次运行覆盖默认、禁 FMA、禁 AVX 和完全标量硬件 intrinsic 配置。
全部表面一致。原生桥接 smoke 仅依赖系统 DLL，全部 1403 项标准 xUnit v3 测试均通过。

### 托管 real-FFT 原地输入

紧凑 VHS block 不会向外暴露原始解调输出。在 sharpness、chroma trap 和可选视频裁剪选定
最终输入后，托管 Exact real FFT 现在会原地消费这条由当前阶段独占的数组。运算、打包、
频谱写入顺序、滤波器和逆变换均未改变。诊断/原始输出调用仍使用复制 API，IPP-fast 仍
调用同一个原生前向 FFT。

12 组交替微基准每个测量 batch 都只对 512 条独立 32K 输入各变换一次；原地路径赢下
11 组，中位数从 54.953 降至 53.732 ms（缩短 2.22%）。4 组 160 帧端到端配对在吞吐上
保持中性。持续门禁采用两组正反顺序的 1000 帧 Exact `current --threads 20` 配对：合计
墙钟从 79.259 降至 78.562 秒（缩短 0.88%，吞吐 1.0089x），两组都由候选获胜。合计
CPU 时间增加 0.63%，因此不声明 CPU 效率提升。

四次长跑均产生 2000 个有序 field；亮度、色度、原始 JSON、stdout、归一化 stderr/日志和
有序 `fileLoc` 全部一致。候选两次运行的首段/末段三分之一工作集中位数分别为
441.6/443.7 MiB 与 579.7/563.4 MiB。峰值会随进程放置明显波动，因此不声明内存降低；
两次运行都没有持续增长。另一次 24-run 门禁覆盖 Exact/IPP-fast、两个行为 profile 以及
`--threads 0`、默认 5 和 `--threads 20`，所有采集表面与基线一致，并且跨线程保持确定。
原生桥接 smoke 仅依赖系统 DLL；全部 1402 项 xUnit v3 测试均通过，IPP 用例实际执行而非
跳过。

### 托管 AVX real radix-4 FFT

Exact real-FFT 的前向和逆向 radix-4 阶段现在每个 AVX 块处理两个彼此独立的复数点。
每个 lane 仍保持原标量乘、加、减顺序，不使用 FMA；标量尾部和原有无 AVX 路径均保留。
覆盖长度 4 至 131072 的 96 组前向/逆向位模式与基线逐字节一致。JIT 反汇编包含独立的
`vmulpd`、`vaddpd` 和 `vsubpd`，没有融合乘加指令。

6 组正反顺序微基准在长度 131072、每次 3000 组前向/逆向变换下，把墙钟中位数从
3.7935 降到 3.6182 秒（缩短 4.62%，吞吐 1.0485x）。4 组 160 帧 Exact
`current --threads 20` 配对把墙钟中位数缩短 4.27%、CPU 时间减少 12.49%；对应的
v0.4.0 与 IPP-fast 检查保持中性或略快。每次运行的九项兼容表面全部一致。上方独立的
30 次矩阵用于公开绝对时间，不会把因果 A/B 的百分比直接套到每一个单元格。

两组正反顺序 1000 帧配对更接近中性：合计墙钟从 80.222 降到 79.549 秒（缩短 0.84%），
合计 CPU 时间从 651.172 增到 658.203 秒（增加 1.08%）。因此 160 帧结果是短窗口热点
证据，不能理解成持续吞吐也会提高相同百分比。

一次 1000 帧采样运行完成了 2000 个 field，亮度、色度与 JSON hash 均一致。峰值工作集
为 415.3 MiB；末三分之一中位数为 409.9 MiB，仅比首三分之一高 2.3 MiB，因此没有引入
随时间增长的内存占用。标准 xUnit v3 套件共有 1401 项通过测试，其中 4 项固定了
radix-4 hash，并且在禁用 AVX 后同样通过。

上一版 40 帧表让固定启动成本占比过大，尤其会放大 Python 的启动成本。例如默认
IPP-fast `current` 在窗口扩到 160 帧后从 6.351x 变为 5.450x：Python 只从 19.791
增至 53.288 秒，而 .NET 从 3.116 增至 9.778 秒。这是启动成本被摊薄，不是候选发生
性能回退。更早的 NTSC Betamax HiFi 表使用另一份私有夹具，完全不能直接比较。后续
刷新将固定使用 160 帧、三轮重排方法；性能因果结论仍以更长的匹配 A/B 为准。

全部 60 次 .NET 矩阵运行在所有采集面上保持确定；已合并 Python PR341 的 15 次运行
也保持确定。Python v0.4.0 的 15 次运行产生了 15 套不同的亮度、色度、
原始 JSON 和归一化日志 hash，但 stdout、归一化 stderr 与有序 `fileLoc` 保持稳定。
因此严格 oracle 仍是 Python v0.4.0 `g4315520 --threads 0`，而不是任意多 worker 运行。

### split-input VHS Rust 相位差 AVX

使用 caller buffer 的 real/imaginary VHS Rust FM 路径现在每个 AVX 块计算 8 个有限的
float32 lane。double 到 float 转换、带符号最小正规数调整、atan 多项式乘加顺序、基于
floor 的 tau 回绕、频率缩放以及 float 到 double 输出转换均保持不变。只要块内存在
非有限 lane，就回退到原来的标量路径；具备 AVX 时，余数继续使用已有的 4-lane 循环，
不具备 AVX 的主机使用标量路径。interleaved `Complex` 路径特意保持 4-lane：结构相同
的 8-lane 实验虽然
降低了 CPU 时间，却让 Exact `current --threads 20` 的墙钟中位数回退 6.83%。

关闭 tiered compilation 后，6 组交替进程的微基准在 32768 个样本、30000 次调用下，
把 split 内核中位数从 1.675 降到 1.131 秒（缩短 32.5%，吞吐 1.481x），checksum
一致。最终 split-only 的 6 组 160 帧 IPP-fast `current --threads 20` 配对接近中性：
候选四胜二负，常规中位数从 6.541 降到 6.504 秒（缩短 0.57%），CPU 时间中位数增加
0.89%。

更稳定的两组正反顺序 1000 帧配对把合计墙钟从 71.280 降到 70.645 秒（缩短 0.89%，
吞吐 1.0090x），CPU 时间从 416.906 降到 415.891 秒（减少 0.24%），分配量从 1.326
降到 1.319 GiB。候选最大采样工作集为 383.5 MiB，main 为 384.6 MiB；首段和末段
三分之一未见持续增长。24 次 Exact/IPP-fast 线程门禁覆盖两个行为 profile 的
`--threads 0`、默认 5 和 `--threads 20`；所有已采集的亮度、色度、原始 JSON、stdout、
归一化 stderr/log 和有序 `fileLoc` 均一致。13 项聚焦 xUnit v3 用例在原生硬件、禁用
AVX2 和禁用全部硬件 intrinsic 三种模式下均通过；完整 1385 项测试和零警告 Release
构建也通过。

### 紧凑的 Exact VSync radix 分阶段

Exact `current` 的并行 VSync 分位数选择器现在通过 11+11+10 位 radix 阶段确定相同的
32 位 sortable prefix，不再使用两段 16 位阶段。最终候选 prefix、按源顺序过滤、
Quickselect 输入、浮点表达式和 detector 状态都不变；串行路径也不变。每个 worker 私有
histogram 的最大存储量从 512 KiB 降至 16 KiB；在 detector 内部 4-worker 上限下，
总量从 2 MiB 降至 64 KiB。

IPP-fast 明确保留原来的 16+16 位路径。最初让两个后端都走紧凑路径时，IPP 四组配对的
墙钟反而增加 1.6%，CPU 时间增加 1.8%。最终只把 Exact 路由到紧凑阶段后，IPP 四组
配对为中性结果：墙钟缩短 1.31%，CPU 时间约增加 0.4%；IPP 合同内的基线/候选产物
完全一致。

固定生产尺寸的选择 probe 中，紧凑实现八组配对全部获胜，中位墙钟从 0.966511 降至
0.891624 秒（缩短 7.75%，吞吐约 1.084x），checksum
`000000002704317B` 不变。这是热点证据，不作为端到端结论。四组交错的 160 帧 Exact
配对将平衡后的总墙钟从 34.113 降至 33.114 秒（缩短 2.93%），CPU 时间从 303.11
降至 278.11 秒（减少 8.25%）；逐组只有两组获胜，所以短测仍有噪声。

端到端因果门禁为两组正反顺序的 1000 帧 Exact `current --threads 20` 配对。合计墙钟
从 82.260 降至 80.387 秒（缩短 2.28%，吞吐为 1.0233x），CPU 时间从 644.594
降至 640.391 秒（减少 0.65%）。候选在每次运行中的工作集采样保持有界；受进程放置
波动影响，观测峰值为 387.5 至 418.7 MiB，未见持续增长或 OOM 行为。

最终严格门禁共 44 次基线/候选运行：八组短交错配对、两组正反顺序长配对，以及 24 次
Exact/IPP-fast 线程运行，覆盖两个行为 profile 的 `--threads 0`、默认 5 和
`--threads 20`。亮度、色度、原始 JSON、有序 `fileLoc`、stdout、归一化 stderr 和
归一化日志全部一致。detector 聚焦测试 25/25 通过；全部 1382 项 xUnit v3 测试在原生
硬件、禁用 AVX2 和禁用全部硬件 intrinsic 三种模式下均通过。Release solution build
为零 warning、零 error。

### 连续 AVX2 VSync radix histogram 合并

这个已合并的历史候选基于 main `845d8d1`，其可执行文件 SHA-256 为
`7BAC056495F42BF4327F6E9D99AF4168F0FA585319BC9CF9F9D09E84B4A3E632`。
`current` VSync 分位数路径现在按连续 span 合并每个 worker 私有的 radix histogram。
先把第一个 worker 复制到目标，再按原 worker 顺序累加其余 worker；AVX2 每次处理八个
完全精确的整数 bucket，尾部以及不支持 AVX2 的 CPU 保留相同顺序的标量路径。浮点
表达式、分位数目标、detector 状态和有序提交边界均未改变。

在生产尺寸的独立 radix probe 中，cache-local 合并八组全部胜过旧 bucket-major 合并，
墙钟中位数从 1.169541 降到 1.034975 秒（缩短 11.51%）。显式 AVX2 整数循环随后又在
八组中全部胜过 cache-local 标量形式，从 1.043777 降到 0.971152 秒（缩短 6.96%），
checksum 完全一致。这些内核结果用于确认热点，不作为端到端倍速声明。

稳定的端到端结果来自两组正反顺序的 1000 帧 IPP-fast `current --threads 20` 配对。
合计墙钟从 72.913607 降到 71.789921 秒（缩短 1.54%，吞吐为 1.0157x），CPU 时间从
426.328125 降到 422.593750 秒（减少 0.88%）。峰值工作集约 373 MiB，前后 1/3 采样
未见持续增长。四次长跑只有一套亮度、色度、原始 JSON、有序 `fileLoc`、归一化 stderr
和归一化日志 hash。

完整严格门禁共 48 次基线/候选运行：十组短交错配对、两组正反顺序长配对，以及 24 次
Exact/IPP-fast 线程矩阵，覆盖两个行为 profile 的 `--threads 0`、默认 5 和
`--threads 20`。亮度、色度、原始 JSON、有序 `fileLoc`、归一化 stderr 和归一化日志
全部一致；在有采集 stdout 的短配对和线程矩阵中，stdout 也一致。30 次刷新后的
`current` 矩阵运行保持跨线程确定性。全部 1382 项 xUnit v3 测试在原生硬件、禁用
AVX2 和禁用全部硬件 intrinsic 三种模式下均通过。

### 确定性的 PAL VSync 中位数选择

这个历史候选基于已合并的 main `ae3722d`，其可执行文件 SHA-256 为
`AAAB4B0A884D0F22B361E369A55A2C475DD2D042806043B25EAFB5DF188B7860`。
`NumpyReduction` 现在从 4,096 个值开始使用既有的确定性 introselect，而不是等到
32,768 个值。这让约 6K 和 15K 样本的 PAL VSync MAD 分组不再执行完整排序。低于阈值
的输入以及同时包含正零和负零的数组仍然完整排序；NaN 仍会在选择前原样返回，偶数
长度仍选择上中位数、扫描下分区最大值，并按原顺序计算 `(lower + upper) / 2.0`。
聚焦测试通过分配式和调用方 scratch 两个 API 覆盖 4,095、4,096、4,097 三个边界。

固定 160 帧 IPP-fast `current --threads 20` 的四组交错基线/候选配对，把墙钟中位数
从 7.253 降到 6.542 秒（缩短 9.80%，吞吐提升 10.87%），四组均由候选获胜；CPU
中位数基本不变，为 39.453 对 39.469 秒。固定 1000 帧门禁从 38.478 降到 35.487 秒
（缩短 7.77%），CPU 从 215.016 降到 212.422 秒（减少 1.21%），峰值工作集保持
有界：368.3 对 368.1 MiB。候选前后 1/3 的工作集中位数为 361.6/366.3 MiB，未见
持续增长。

Exact 和 IPP-fast 的基线/候选矩阵覆盖两个兼容 profile 的 `--threads 0`、默认 5 和
`--threads 20`。这些 24 次运行、8 次短 A/B 和 2 次长跑的亮度、色度、原始 JSON、
有序 `fileLoc`、stdout、归一化 stderr 与日志全部一致。60 次 .NET 性能矩阵运行在
所有线程模式下每个 profile 都只有一套 hash。已合并的 Python PR341 在本轮保持确定；
Python v0.4.0 的 15 次运行产生了 15 套不同的亮度、色度和 JSON hash，其中 12 次显式
非默认 worker 运行也是 12 套。因此严格 oracle 仍是 Python v0.4.0
`g4315520 --threads 0`。

过去用于 1000 帧 `--fallback_vsync` 门禁的私有 NTSC VHS 夹具在本轮不可用，因此没有
重跑该门禁，也没有用旧的 fallback 证据推导本轮结论。

### 超大 raw-FLAC 映射定位

raw-FLAC 解析器只会对超过有符号 32 位样本范围、metadata 链完整、使用单一固定
block size 与 fixed blocking strategy、且没有 seektable 的 40 MHz 单声道 PCM16
流启用映射 libsndfile 读取；其首帧头部必须与 STREAMINFO 一致并通过 CRC-8。映射器用
整数运算重现固定 FFmpeg/PyAV 路径的首帧 PTS 与 RF 位置舍入。该路径只用于普通并行
VHS 解码；`--threads 0/1`、debug plot、GNU Radio AFE 输入、非零 `--sharpness`、重采样、
variable-block 流、有 seektable 的流以及所有未知布局都继续使用 FFmpeg。映射、seek、
读取或长度边界失败都会在相同逻辑样本处单向切换到
FFmpeg。文件开头、中部、有符号 32 位边界和接近 EOF 的直接探针均与 FFmpeg 及参考
FLAC 解码器一致。

36 次交错的基线/候选真实 RF 运行全部匹配亮度、色度、原始 JSON、有序 `fileLoc`、
stdout、耗时归一化 stderr 和时间戳归一化日志。Exact
`current --threads 20` 的 200 帧从 14.876 降至 11.135 秒（缩短 25.15%），有效
核心数从 6.99 升至 8.06，峰值工作集从 803.4 降至 407.0 MiB。两组反序 1000 帧
配对从 53.230 降至 44.055 秒（缩短 17.24%），有效核心数从 6.76 升至 7.41，峰值
工作集从 773.2 降至 402.4 MiB。32 workers 的 100 帧从 10.030 降至 6.679 秒
（缩短 33.41%），有效核心数从 6.80 升至 8.88。未改动的单 worker 路径保持中性：
13.901 对 13.877 秒。

另行执行的 200 帧门禁中，Exact v0.4.0 缩短 22.24%，IPP-fast `current` 缩短
24.64%。该映射定位改动已经随 `v0.4.0-1.5.3` 发布；这些历史计时均未沿用到上面的
最新表格。

### 托管 current CTI 商值与收尾 AVX

既有 8-lane AVX/FMA CTI 距离路径现在会把同一批 lane 继续带过固定倒数修正、阈值
门控、上下半程权重、目标差值构造和舍入输出。每条 lane 都保留原有 float 减法与 FMA
顺序、float 到 double 的转换点、double 精度权重与 FMA 顺序，以及存为 double 前的
最终 float 舍入。标量尾部以及不支持 AVX、FMA 或 SSE4.1 的主机继续执行此前路径。
JIT 反汇编确认两个 4-lane 收尾组会以内联的 `vfmadd*`、`vblendv*` 和转换指令进入
热循环，而不是调用 8 次标量 `FinishSample`。

八组交错的生产尺寸内核配对保持同一个 SHA-256，墙钟中位数从 416.746 降至
336.922 ms（缩短 19.16%），进程 CPU 中位数从 2578.125 降至 1742.188 ms
（减少 32.42%）。六组 160 帧 Exact `current --threads 20` 配对保持所有比较表面
一致，墙钟中位数从 14.08 降至 13.78 秒（缩短 2.1%），候选五胜一负。两组反序
1000 帧 Exact 配对的合并中位数从 54.42 降至 52.76 秒（缩短 3.05%），CPU 时间
从 377.59 降至 373.18 秒，有效核心数从 6.94 升至 7.07。候选采样峰值工作集的
中位数高 17.3 MiB，但始终低于 799 MiB，且没有持续增长。

六组相同规格的 160 帧 IPP-fast 配对为三胜三负，配对平均墙钟变化为 +0.13%，因此
把 IPP 路径归类为吞吐中性，不声称因本补丁获得 IPP 提速。表中更新后的 IPP 单元格
是当前构建的新快照，不能把它们相对上一张表的全部差值归因于本补丁。

24 次基线/候选真实 RF 门禁覆盖 Exact 与 IPP-fast、v0.4.0 与 `current`，以及
`--threads 0`、默认 5 和 `--threads 20`。亮度、色度、原始 JSON、stdout、耗时
归一化 stderr、时间戳归一化日志、有序 `fileLoc` 和跨线程确定性全部一致。全部
1349 项 xUnit v3 测试通过；18 项固定 CTI 用例还分别在禁用 AVX 和禁用 SSE4.1 时
通过。Release solution 零警告、零错误。

### 托管 radix-8 PocketFFT AVX 双蝶形

double 精度 radix-8 内核现在用托管 AVX 每次计算两个互相独立的蝶形。每个 lane 保留
原有加法、减法、乘法与转换顺序，不使用 FMA，也不重结合归约；奇数尾部以及不支持
AVX 的主机继续执行原标量路径。

两组反序 1000 帧 Exact 配对将 v0.4.0 从 64.106 降至 63.742 秒（缩短 0.57%），
CPU 时间从 342.547 降至 336.578 秒（减少 1.74%）；`current` 从 52.405 降至
52.259 秒（缩短 0.28%），CPU 时间从 392.438 降至 374.859 秒（减少 4.48%）。
两个 profile 的候选采样峰值工作集都约为 778 MiB。短窗口矩阵用于报告当前吞吐快照；
这些直接比较 main/候选的长配对才是本次改动的因果性能证据。

全部 1349 项 xUnit v3 测试在正常模式和禁用 AVX 时均通过。另有 24 次严格基线/候选
运行覆盖 Exact、IPP-fast、两个 profile，以及 `--threads 0`、默认 5 和
`--threads 20`；亮度、色度、原始 JSON、stdout、耗时归一化 stderr、时间戳归一化
日志、有序 `fileLoc` 和跨线程确定性全部一致。60 次矩阵所用可执行文件的 SHA-256 为
`33F39E01AD16CB2053AB6A4AF1F27064D90981AD1661F315C51B86E99E9F6E79`。

最新紧凑 VHS 路径会先完整装配低通同步参考，再在仅使用低通的字段同步工作继续时
补齐 `Video`、`Envelope` 和 `Chroma`。每个 stream decoder 同时只能有一个 staged
span 持有解码块和池化目标缓冲；串行、单块、诊断及有状态 sharpness 路径仍使用
eager 实现。复制表达式、float32 色度拓宽点、DC offset 顺序、字段状态边界和有序
提交路径均未改变。

两对反序 1000 帧 Exact A/B 将 v0.4.0 从 49.195 秒降至 47.886 秒（缩短
2.66%，吞吐 1.027x），将 `current` 从 43.986 秒降至 42.862 秒（缩短 2.55%，
吞吐 1.026x）；平均活跃核心数分别从 5.70 升至 5.82、从 7.38 升至 7.81。
两对反序 600 帧 IPP-fast A/B 将 v0.4.0 从 28.758 秒降至 28.226 秒（缩短
1.85%）；`current` 为 23.415 对 23.422 秒，基本中性（-0.03%）。长配对中候选
峰值工作集保持在与 main 相同的 0.38-0.71 GB 观测范围内，并且只有一个 active
staged span，不存在常驻增长路径。

所有长配对均匹配亮度、色度、原始 JSON、stdout、耗时归一化 stderr、时间戳归一化
日志和有序 `fileLoc`。另一个 100 帧矩阵在 Exact/IPP-fast、两个行为 profile 下，
于 `--threads 0`、默认 5 和 `--threads 20` 得到相同结果；60 次最新 40 帧矩阵
全部保持确定性。聚焦 sequence 测试还覆盖 eager/staged `current`、fallback VSync、
saved levels、clamp/DC offset、重试所有权和释放。

托管 `current` CTI 距离阶段现在用 AVX/FMA 一次计算 8 个独立 float32 lane。每条 lane
仍保留原有减法、乘法、融合乘加、平方根、阈值、倒数、权重和写入顺序；向量尾部以及
不支持 AVX/FMA 的主机继续执行原标量表达式。18 项固定 PR341 xUnit v3 用例在硬件
路径及单独禁用 AVX 的进程中都通过。六对交错的实际尺寸内核测试保持同一个 SHA-256，
墙钟中位数从 4969.497 降至 4387.421 ms（缩短 11.71%），CPU 中位数从 4812.500
降至 4289.063 ms（减少 10.88%）。

两组反序 1000 帧 Exact `current --threads 20` 配对基本中性：基线/候选墙钟中位数为
50.687/50.793 秒（-0.21%），CPU 为 378.680/381.266 秒，因此不声称 Exact 端到端
提速。两组相同规格的 IPP-fast 配对都由候选胜出，墙钟中位数从 43.730 降至
42.872 秒（缩短 1.96%），CPU 从 255.273 降至 251.797 秒（减少 1.36%）；最大采样
工作集在这些 IPP 配对中为 736.8/734.6 MiB。8 次测量的亮度、色度、原始 JSON、
有序 `fileLoc`、stdout、
归一化 stderr 和时间戳归一化日志全部匹配。刷新后的 60 次矩阵全部确定，并在默认 5、
`--threads 1/5/10/20` 下为每个 backend/profile 只产生一套 hash。

当前 Super-Gaussian staging 路径用 AVX 加速构建 reflect padding 时中央区的
float64 到 float32 转换、现有 IPP 频谱 mask，以及 float32 到 float64 的输出展开。每条 lane 都保留
原有转换点，以及 mask 中乘法、显式乘零、加法和减法的顺序；不使用 FMA、不重结合，
也不增加分配或常驻缓冲。不完整向量尾部及不支持 AVX 的主机继续执行原标量表达式。
聚焦测试使用独立标量参考覆盖 NaN payload、无穷、次正规数、有符号零、非对齐目标和
非向量长度。

七对交错的实际尺寸 filter 微基准保持同一个输出 SHA-256，中位数从 1.95 降至
1.18 ms（缩短 39.5%，吞吐 1.653x）。固定 200 帧
`ipp-fast + current --threads 20` 三对交错 A/B 的墙钟中位数从 9.064 降至
8.503 秒（缩短 6.19%），进程 CPU 中位数从 48.312 降至 46.609 秒（下降
3.52%），有效核心数从 5.33 增至 5.48。每次配对的退出状态、field 数、亮度、色度、
原始 JSON、stdout、耗时归一化 stderr、时间戳归一化日志和有序 `fileLoc` 都一致。
30 次刷新矩阵在每个后端内均保持确定性，并匹配此前审计矩阵的 hash。Release solution
零警告、零错误，1,324 项 xUnit v3 测试全部通过。

`current` VHS 的 9-tap 同步 boxcar 现在每个 AVX 向量计算相邻的 4 个输出样本。
每条 lane 仍按原有递增 source 顺序完成相同的 9 次乘法和加法；没有引入 FMA、
重结合、worker 上限变化、分配或常驻缓冲。向量尾部和不支持 AVX 的主机继续使用
原标量循环。标准 xUnit v3 测试使用独立标量参考，在 2、3、4 workers 下分别检查
长度 9、10 和 10,003 的逐 bit 结果，并覆盖 NaN payload、正负无穷、次正规数、
最小正规数和有符号零。CI 还会在独立进程中设置 `DOTNET_EnableHWIntrinsic=0`，
重新运行全部 25 项聚焦同步测试以验证标量回退。

固定 40 帧 `ipp-fast + current --threads 20` 五对交错 A/B 的墙钟中位数从 2.452
降至 2.359 秒（缩短 3.81%，吞吐 1.040x），进程 CPU 中位数从 12.063 降至
11.031 秒（下降 8.55%）。候选四胜一负；采样峰值工作集的中位数基本不变，为
356.4 与 355.6 MiB。最终一次 200 帧配对的墙钟从 8.904 降至 8.777 秒（缩短
1.43%），CPU 从 47.219 降至 44.891 秒（下降 4.93%），两边峰值工作集均为
363.8 MiB。每次配对的退出状态、field 数、亮度、色度、原始 JSON、stdout、耗时
归一化 stderr、时间戳归一化日志和有序 `fileLoc` 都一致。30 次刷新矩阵在默认、
1、5、10、20 workers 下分别只产生一套后端内 hash。Release solution 零警告、
零错误，1,319 项 xUnit v3 测试全部通过。

此前已合并的 IPP 逆变换并行优化在请求 worker 数大于 12 时启用。每个池化 IPP VHS
workspace 独占一个 companion IPP
实数 FFT plan，让实数 RF 逆变换和独立的 Hilbert 虚部逆变换可以并发执行，不会共享
有状态的原生 plan。DSP 表达式、变换输入、输出顺序及 16 个 workspace 的保留上限
均未改变；较低 worker 数、v0.4.0、GNRC 和非零 RF high boost 仍走串行阶段。固定
100 帧的五对交错测试把平均墙钟从 9.347 降至 9.035 秒（缩短 3.33%，吞吐
1.034x），配对缩短中位数为 4.22%，候选四胜一负。平均有效核心数从 4.74 增至
4.88；平均峰值工作集从 402.1 增至 414.7 MiB，companion plan 的有界代价为
12.5 MiB。

在当时的检查点，正式 40 帧三对测试全部更快：解码器报告的中位数从 2.290 降至
2.180 秒（缩短 4.80%）。该历史单元格达到对应 Python PR341 的 8.438x，墙钟
缩短 88.15%。
另一次无起始偏移的 1000 帧候选长测在 46.359 秒完成，有效核心数 5.27。采样工作集
峰值 414.9 MiB，早期平均 400.8 MiB，最后四分之一平均 387.9 MiB，没有持续增长。

此前的归约内核加速 VHS RF 处理所用的 NumPy 兼容 float32 均值。每个叶节点仍使用原有
128 项 pairwise 边界、递归切分点、8 个独立累加器和最终加法树；AVX 只负责每次转换
8 个 float64 输入，并同步推进相同的 8 条 lane。不使用 FMA、不重结合、不分配，也不
新增常驻缓冲区。8 次交错的实际尺寸微基准中位数从 82.23 降至 42.30 ms（缩短
48.6%，吞吐 1.944x）。固定 160 帧 `ipp-fast + current --threads 20` 三对交错 A/B
的墙钟中位数从 11.855 降至 11.620 秒（缩短 1.98%，吞吐 1.020x）；候选两胜一负。
进程 CPU 中位数从 55.297 增至 57.422 秒，有效核心数中位数从 4.66 增至 4.94，
因此墙钟收益伴随着可测量但有效的更高 CPU 占用。全部配对运行的亮度、色度、原始
JSON、stdout、耗时归一化 stderr、时间戳归一化日志和有序 `fileLoc` 均一致。

六个候选真实 RF 门禁覆盖 IPP-fast v0.4.0 与 `current` 的显式零、默认 5 和
20 workers。每个 profile 内的亮度、色度、原始 JSON、stdout、耗时归一化 stderr、
时间戳归一化日志及有序 `fileLoc` 均跨 worker 数一致。全部 100 帧和正式 40 帧
基线/候选配对也匹配这些表面。Release solution 零警告、零错误，**1,319** 项
xUnit v3 测试全部通过。

此前已合并的并行 `current` VHS 同步内核为固定 9-tap boxcar 提供专用实现。九条乘加语句
保持原有递增 source 顺序和 float64 转换点；没有引入 SIMD、FMA、重结合、worker
上限变化或新的常驻缓冲区。固定 160 帧
`ipp-fast + current --threads 20` 三对交错 A/B 的墙钟中位数从 12.667 降至
12.512 秒（缩短 1.22%，吞吐 1.012x），三次候选均更快。CPU 中位数从 58.438
降至 58.141 秒，有效核心数中位数从 4.61 增至 4.65。所有运行的亮度、色度、
原始 JSON、stdout、耗时归一化 stderr、时间戳归一化日志和有序 `fileLoc` 均一致。
24 个受影响单元格在两个 current 后端内都保持确定性。Exact v0.4.0 的
zero/default/20 基线候选门禁仍完全一致；current/default 通过配对门禁，current/20
通过更长的 A/B 门禁，而 `--threads 0` 不会分派此内核。Release solution 为零警告、
零错误，1,302 项 xUnit v3 测试全部通过；3 项聚焦逐位测试在禁用 AVX2 和禁用全部
硬件 Intrinsic 时也通过。

此前已合并的 PCM16 候选使用 AVX2 将原生 libsndfile 输入每 8 个样本转换为
`double`。标量
尾部和非 AVX2 回退完全保留原有有符号整数转换；没有增加缓冲区，也没有乘法、归约、
FMA 或样本重排。聚焦 xUnit v3 测试覆盖全部 65,536 个 PCM16 值和每种向量尾部；
31 项加载器测试在原生、禁用 AVX2 和禁用全部 Intrinsic 时均全部通过。八对转换
微基准的中位数从 72.241 降至 44.311 ms（缩短 38.66%，吞吐 1.630x）。
固定 100 帧 `ipp-fast + current --threads 20` 三对交错 A/B 的基线分别为
5.02/5.00/5.01 秒，候选分别为 4.91/5.22/4.96 秒。候选两胜一负；中位数从 5.01
变为 4.96 秒，但算术均值从 5.01 变为 5.03 秒。因此这组有噪声的端到端结果归类为
近似持平，不作为普遍提速声明。全部六次运行的亮度、色度、原始
JSON、stdout、耗时归一化 stderr、时间戳归一化日志和有序 `fileLoc` 均一致。
另有 12 个严格 Exact 基线/候选门禁覆盖两个 profile 的零、默认和 20 workers，
包括跨线程确定性也完全一致。在该检查点，IPP-fast/current 20-worker 表格
单元格为 2.378 秒，在该固定窗口上是对应 Python PR341 测量的 7.735x。

前一轮 `current` CTI 优化把固定 RCPSS 尾数近似预计算为一张进程级 2,048 项只读表
（8 KiB 数据），在不改变转换点和任何算术结果的前提下，消除了逐样本整数除法与
取模。21 对实际场尺寸 CTI 微基准从 1.590 降至 1.401 ms（缩短 11.88%，吞吐
1.135x）。固定 100 帧 `current --dsp-backend ipp-fast --threads 20` 窗口上，每个
构建各交错运行三次，解码器报告的中位数从 5.14 降至 5.07 秒（缩短 1.36%，吞吐
1.014x）。亮度、色度、原始 JSON、stdout、耗时归一化 stderr 和时间戳归一化日志
全部一致。Exact 矩阵 hash 与先前严格 `current` 门禁一致，IPP 矩阵 hash 与已合并
SOS32 基线一致。

SOS32 候选为 VHS 长块色度 burst 提供 worker-local IPP 单精度 biquad 上下文，
最多保留 12 个空闲上下文。固定 200 帧
`current --dsp-backend ipp-fast --threads 20` 窗口上，每个构建各交错运行三次，
墙钟中位数从 9.740 降到 9.480 秒（缩短 2.67%，吞吐 1.027x），进程 CPU 时间
从 52.160 降到 48.590 秒（降低 6.84%）。v0.4.0 与 `current` 的 40 帧门禁在
零/默认/20 workers 下各自只产生一套产物、stdout 和 `fileLoc` hash；采样峰值
工作集有界于 281.2-707.4 MiB。另有六组 Exact main/候选配对覆盖两个 profile 的
1/默认/20 workers，亮度、色度、原始 JSON、stdout、耗时归一化 stderr、时间戳
归一化日志和全部有序 `fileLoc` 均逐字节一致。

IPP BiQuad 与旧托管 SOS 循环采用不同的 float32 求值顺序，因此这是有意限定在
`ipp-fast` 的数值变化。在 200 帧窗口上相对 main，142,102,000 个亮度样本中有
245,115 个（0.172492%）不同，平均绝对误差 0.031664、RMS 误差 11.216850，
最大值 26,666 来自一个场中的 dropout 判定变化。色度有 18,467,547 个样本
（12.995980%）不同，平均绝对误差 0.154614、RMS 误差 1.817706，最大值 1,661。
field 数、`seqNo`、stdout、归一化 stderr 和有序 `fileLoc` 一致；原始 JSON 只在
该场的 `dropOuts` 不同，对应的数值 IRE 日志行也发生变化。这些数据不是 Exact
兼容声明。

DFT32 候选还与上一发布版做了一组固定 200 帧
`current --dsp-backend ipp-fast --threads 20` 配对。墙钟从 10.815 降到 9.470 秒
（缩短 12.43%，吞吐 1.142x），进程 CPU 时间从 65.797 降到 51.047 秒
（降低 22.42%），峰值工作集从 352.9 降到 351.2 MiB。field 数、stdout、归一化
ABI 后的 stderr/日志和有序 `fileLoc` 一致，亮度与原始 JSON hash 也一致。
对 142,102,000 个无符号色度样本的数值比较中，0.1627% 有位差，全部样本的
99.99987% 误差不超过 1，RMSE 为 0.063，仅 124 个样本误差大于 4。这是
`ipp-fast` 的数值结果，不是 Exact 逐字节兼容声明。另行执行的 40 帧 Exact
v0.4.0 与 `current` 发布版/候选配对均通过全部九项字节、元数据、console、日志和
`fileLoc` 门禁。

Python v0.4.0 commit 为
`43155200da87c0d49eb37d8ec09b1372075ee8e4`，已合并 PR341 commit 为
`2f21e8ed6018b14561396cc95f1f6828054470b8`（`v0.4.0-40-g2f21e8ed`）。
Python 3.14.0 使用 NumPy
2.4.6、SciPy 1.18.0、Numba 0.66.0 和 python-soxr 1.1.0。公共参数为：

```text
--system pal --detect_chroma_track_phase --ire0_adjust
--tape_format VHS --frequency 40 --length 40 --start 100 --overwrite
```

共享的 `--start 100` 为每个 profile 选择同一个有界帧窗口；没有使用
`--start_fileloc`。两种实现的默认值都是 **5 个 workers**。

同步扫描候选还在短公开矩阵之外，以 Exact `current`、20 workers、无起始偏移完成
长测门禁。160 帧和 400 帧交错中位数分别从 17.23 降到 16.80 秒、从 33.14 降到
32.57 秒；有效核心中位数分别从 5.27 增至 5.60、从 5.25 增至 5.51。两次正反顺序
的 1,000 帧运行从 72.01/72.03 秒降到 70.57/70.59 秒。最大工作集保持在
435.8-437.4 MiB，分配量保持在 3.02-3.04 GiB；亮度、色度、JSON、stdout/stderr、
归一化日志和全部 2,000 个有序 `fileLoc` 均匹配改动前构建。

后续仅 Exact 启用的精确扫描阶段，把第二次串行百万采样阈值扫描改成并行提取交叉
事件，再按输入顺序重建原状态机与网格判断。两次正反顺序的 1,000 帧运行从
70.06/69.32 秒降到 68.26/68.67 秒，降幅为 0.9-2.6%；分配量保持在
3.02-3.05 GiB，最大工作集保持在 435.5-437.2 MiB。40 帧配对结果有快有慢，
因此不宣称固定短运行收益。IPP-fast 在六组 160 帧配对中为 11.64/11.67 秒，属于
中性结果，所以继续使用原串行第二次扫描。

另行执行的 40 帧 `--threads 0` 门禁中，Exact v0.4.0 与 Python `g4315520`
在亮度、色度、原始 JSON、全部 80 个有序 `fileLoc`、stdout、归一化 stderr 和
去时间戳日志上完全一致。Exact `current` 与 Python PR341 在排除预期的构建身份
JSON 字段后，也在相同表面全部一致。v0.4.0 严格 oracle 产物为：

| 基准产物 | SHA-256 |
| --- | --- |
| 亮度 TBC | `37B799282A82770461AD9DB8EC2E471AB86F9C05F145D411C2FCA5A6D695CACE` |
| 色度 TBC | `DC2E3C6FAC3323F05080F22CBEB1236A9EBFB3F0A8CB58B6D498F42EA1AFD794` |
| JSON | `9FB6DC1FAE18024B63B93E1165C5C3F7858AC6A01A786043F7A0E4BF5EAEC30C` |

每个 .NET profile 和 Python PR341 在各模式下都只产生一套确定性 hash。Python
v0.4.0 的每个默认/非零线程模式在三次重复中都产生三套不同的亮度、色度、JSON
和日志 hash，但有序 `fileLoc`、stdout 与归一化 stderr 保持稳定。因此这些 Python
行只用于吞吐比较，严格 oracle 仍是 Python v0.4.0
`g4315520 --threads 0`。在上文所述 SOS32 优化之前，IPP-fast 曾在此夹具上匹配
相应 Exact 的亮度和色度 hash；这个历史样本结果不构成通用逐字节兼容承诺。

上一份仅 Exact 的线程矩阵使用 Intel Core Ultra 7 265K（20 个逻辑处理器）、Windows 11 build
26220、.NET SDK/runtime `11.0.100-preview.6.26359.118`，以及 Python v0.4.0
commit `43155200da87c0d49eb37d8ec09b1372075ee8e4`（程序报告为
`g4315520`）。隔离的 Python 环境使用 NumPy 2.4.6、SciPy 1.18.0、Numba 0.66.0 和
python-soxr 1.1.0。每项都是三次交错 Release 运行的中位数：

| CLI 模式 | 实际 worker | 本项目 | Python | 加速倍数 | 墙钟降幅 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 默认 | 5 | 3.861 s | 12.021 s | 3.114x | 67.9% |
| `--threads 1` | 1 | 8.052 s | 13.700 s | 1.701x | 41.2% |
| `--threads 5` | 5 | 3.964 s | 11.924 s | 3.008x | 66.8% |
| `--threads 10` | 10 | 3.379 s | 12.344 s | 3.653x | 72.6% |
| `--threads 20` | 20 | 3.152 s | 12.649 s | 4.013x | 75.1% |

默认值最终保持为 **5 个 worker**，与 Release 4.0 CLI 语义一致；在这台 20 逻辑处理器
机器上，显式 20 worker 最快。矩阵使用同一个本地 PAL `.lds` 文件，
公共参数为 `--system pal --detect_chroma_track_phase --ire0_adjust --tape_format VHS
--frequency 40 --start_fileloc 620000000 -l 40 --overwrite`，再附加表中线程选项。

本项目 15 次运行在所有 worker 数下都得到同一组亮度 TBC、色度 TBC 和 JSON hash。
另加的三次 Python `--threads 0` 控制组彼此完全一致，并精确匹配本项目全部运行。
上游 Python 的默认/非零线程模式不能作为可靠的逐字节基准：矩阵中的 15 次运行得到
14 组不同的亮度/色度配对和 10 个不同的 JSON hash，只有两次匹配串行亮度/色度基准。
因此线程矩阵只比较实测吞吐；hash、元数据、控制台输出和归一化日志的严格兼容性均以
Python `--threads 0` 为基准。

这份 40 帧夹具的兼容性基准是 Python v0.4.0 `g4315520` 的 `--threads 0` 输出：

| 基准产物 | SHA-256 |
| --- | --- |
| 亮度 TBC | `6F4DD4ABE1D05A5030846DEA550758A79E7737D680A2B06024CFA06C83BF5185` |
| 色度 TBC | `BB91833B7575C003AEC9853ED75D4CFF82C1125690B226E0A79D539B6594169C` |
| JSON | `2F4C27FB9F3A9F4E8467BB49E89D660132DA5A2DCCC99AE897A072B1DD099EE5` |

一次更长的精确输出检查使用 Intel Core Ultra 7 265K（20 个逻辑处理器）、
Windows 11 build 26220 和 .NET SDK/runtime
`11.0.100-preview.6.26359.118`：

| PAL VHS，1,000 帧 / 2,000 场 | 墙钟时间 | CPU 时间 | 工作集峰值 | 相对 Python 加速 |
| --- | ---: | ---: | ---: | ---: |
| Python v0.4.0（`g4315520`，`--threads 0`） | 405.63 s | 402.88 s | 0.74 GiB | 1.00x |
| 本项目，默认（5 worker） | 76.78 s | 215.66 s | 1.11 GiB | 5.28x |
| 本项目，`--threads 20` | 60.58 s | 244.95 s | 1.45 GiB | 6.70x |

三次运行都使用同一个本地 PAL `.lds` 文件，公共参数为
`--system pal --detect_chroma_track_phase --ire0_adjust --tape_format VHS
--frequency 40 --start_fileloc 620000000 -l 1000 --overwrite`，再附加表中线程选项。
本项目两种模式都与 Python `--threads 0` 的亮度、色度、JSON 和 stdout SHA-256
完全一致；按 `fileLoc` 对齐的全部元数据及 5,132 行去除时间戳后的日志也完全一致。
所有运行输出的首尾 `fileLoc` 都是 `620421120` 和 `2219612160`。

长测也没有出现越跑越慢：默认模式前后各 500 帧分别用时 38.03 秒和 37.72 秒，
`--threads 20` 分别为 30.42 秒和 29.37 秒；两种模式的工作集峰值在整个运行期间均
保持有界。

另一个独立的原生容器检查点，在同一个本地 NTSC-J `.ldf` 文件中从较大的非零位置
开始解码 1,000 帧 / 2,000 场：

| NTSC-J VHS 模式 | 墙钟时间 | 相对 Python 加速 |
| --- | ---: | ---: |
| Python v0.4.0（`g4315520`，`--threads 0`） | 397.158 s | 1.00x |
| 本项目，`--threads 0` | 175.531 s | 2.26x |
| 本项目，默认（5 worker） | 80.761 s | 4.92x |
| 本项目，`--threads 20` | 58.527 s | 6.79x |

本项目三种模式都与严格 Python 基准的亮度、色度、JSON、stdout SHA-256，全部
2,000 个有序 `fileLoc`，以及 3,473 行去除时间戳后的日志完全一致。该检查点也验证了
原生 `.ldf` loader 在大幅 seek 后与上游 PyAV 相同的首帧 PTS 行为。

针对 AVX 脉冲跳变扫描进行了一次新的严格复核，仍使用同一个本地 NTSC-J `.ldf`
文件。当前 Python v0.4.0 `--threads 0` 用时 390.077 秒，本项目 `--threads 20` 用时
57.609 秒（加速 6.77 倍，墙钟时间减少 85.2%）。亮度、色度、JSON、stdout、全部
2,000 个有序 `fileLoc` 和 3,413 行去除时间戳后的日志完全一致；本项目工作集峰值为
1.323 GiB。直接重跑的 Python 与干净的已合并 main 都得到当前这份 3,413 行日志，因此
上方的 3,473 行记录保留为历史检查点。Python launcher 会把工作交给子进程，所以不列出
其 CPU 和内存数据。

另一个独立的无 seek 启动检查点使用另一个本地 PAL `.lds` 文件，保持相同
PAL VHS 参数，并使用 `--threads 0 -l 1000`。Python 与本项目得到逐字节一致的亮度
SHA-256 `E6616B63BD7DD1DB6C093FC6D1DCA7D23AABEF34EFD52089338D992F2DDCD0CD`
和色度 SHA-256
`A292BD77A8EB3373B6C631CE4552F77B6D4E5AF2228A85F01C63EDBBBFB4C0EF`。
2,000 个场记录、135 次启动恢复步骤，以及 1,000 项文件帧序列（`22..1021`）也全部
一致。打包的 Python 基准写入 8 字符身份 `g43155200`，本项目使用 `g4315520`；对应
`gitCommit`/`version` 程序身份字符串是 JSON 中仅有的差异。该正确性运行期间还有另一
个解码进程并发执行，因此它的耗时不作为 benchmark 结果。

这些数字只对应特定夹具，不是通用 benchmark。在同一二进制、`--threads 20` 的三轮
160-frame NTSC-J 标量/AVX A/B 中，墙钟中位数为 12.029/11.854 秒（快 1.5%），CPU
中位数为 46.984/46.250 秒（低 1.6%）；亮度、色度、JSON、stdout、归一化日志 hash
以及 `fileLoc` 范围全部一致。下述 40-frame 调优 A/B 使用 .NET SDK/runtime
`11.0.100-preview.6.26359.118`、`--threads 20`、默认色度和默认重采样。
在可重复的 40-frame PAL probe 上，保存的连续流水线改造前基线中位数为 11.60 秒，
最新中位数为 4.228 秒，累计提升 63.6%。最新的精确内核检查点本身将配对的
墙钟/CPU/工作集峰值中位数从 4.434 秒/16.516 秒/1.314 GiB 降至
4.228 秒/15.328 秒/1.069 GiB（4.6%/7.2%/18.6%）。进程 CPU 时间除以墙钟时间约等于
3.63 个活跃核心，因此后续仍优先推进不破坏状态的场级并行。14 次运行的配对 TBC、
JSON 和 chroma SHA-256 全部一致。

此前的 40/160/320-frame 持续运行分别用时 7.65/26.58/52.51 秒，工作集峰值为
1.76/1.88/1.67 GiB，后半程中位数为 1.42/1.30/1.28 GiB。320 帧全部写完，
内存没有随解码长度增长。此前的分配优化还将 PAL LD 四场 probe 从 5.12 GiB
降至 1.96 GiB。

有界 VHS 场内重叠把一次 160-frame 运行从 20.13 秒降到 18.55 秒（7.8%）。
TBC、chroma 与 JSON SHA-256 完全一致；任务会在当前场内等待完成，因此内存不会随
解码长度增长。

小端 TBC writer 的零拷贝写入在同一份 160-frame 输出中消除了约 455 MB 的整场临时
byte-array payload。xUnit v3 分配 probe 在预热后写入 400,000 个样本时，线程本地分配量
低于 1 KiB。新的 160-frame 运行仍保持完全一致的 luma/chroma SHA-256；墙钟时间处于
多次运行的正常波动范围内。

### Complex32 第二阶段 packet 原地变换

Exact float32 PocketFFT 的大变换布局在第二阶段已经独占互不重叠且连续的 source packet。
现在直接原地变换各 source packet，再把结果 scatter 到独立 destination buffer；不再从
堆上分配或从 `ArrayPool<Complex32>` 租用临时 packet，也不再先完整复制 source packet。并行 packet 不会
重叠。因子分解、根表、twiddle、变换算术、归一化、scatter 顺序、数据类型和最终 buffer
所有权均不变。

三组冻结的正向/反向基线分别覆盖长度 11,025、119,790 和 131,072，并在请求 1 与
20 workers 时校验。第四项测试把旧 main 的正负零、subnormal 和最小 normal 正反向 hash
固定下来，并在 1/20 workers 下覆盖 preserving、owned 与 owned+scratch 三种存储路径；
最大有限值、无穷和不同 NaN payload 则在同一进程内对三种路径做逐位比较，不把非有限值
payload 选择固定成依赖机器的绝对 hash。这 4 个可独立发现的 xUnit v3 用例在正常硬件及
禁用全部 .NET hardware intrinsics 时均通过。

相对已合并 main `a059580` 的 6 组交错 160 帧 Exact
`current --threads 20` 配对，在亮度、色度、原始 JSON、stdout、归一化 stderr/日志、
有序 `fileLoc`、场数和退出行为上全部一致。墙钟中位数从 11.59 降至 11.27 秒
（低 2.8%），吞吐提升 2.8%，CPU 时间下降 1.9%，候选赢得 5 组。4 组单 worker 配对
从 69.56 降至 68.98 秒（低 0.8%），CPU 时间和峰值内存基本持平。

3 组 1000 帧、20 workers 配对继续完全一致，但胜负随主机调度顺序变化。其配对墙钟
中位变化为 +0.14%，配对 CPU 中位变化为 +1.18%，因此明确将长跑吞吐和 CPU 效率归类
为持平。候选峰值工作集保持在约 443 MiB，没有随进度增长。

辅助采样 trace 将 `MemmoveNative` 归因从 8.391 降至 5.454 CPU 秒（低 35.0%），平均
有效核心从 7.72 升至 8.43，P90 从 9.83 升至 11.22。该 trace 的较旧基线早于
`a059580`，所以它只用于确认热点消失和多核形态；上面的精确 main 交错 A/B 才是因果
性能门禁。刷新后的 90 次矩阵覆盖全部 6 种 Python/.NET profile 以及默认、1、5、10、
20 workers。60 次 .NET 和 15 次 Python PR341 运行均保持确定性。Python v0.4.0 的
15 次运行各自产生不同的亮度、色度、JSON 和归一化日志 hash，因此严格 oracle 仍是
`g4315520 --threads 0`。

<details>
<summary>内核与分配 benchmark 历史</summary>

固定指针 PAL 尺寸 TBC sinc 隔离 A/B 将每场中位数从 3.929 ms 降到 3.727 ms，
内核提升 5.1%，后续内部窗口路径再提升 1.6%。AVX/FMA 优化仍保留标量 clamp 和有序
double 累加。五组交错 PAL-field A/B 中，串行/20-worker 中位数从 21.588/5.579 ms
降到 18.741/5.330 ms（13.2%/4.5%）。五组 40-frame 完整路径的墙钟/CPU 中位数从
5.511/19.297 秒降到 5.478/17.922 秒（0.6%/7.1%）。两组反向顺序的 204-frame 配对
快 1.1-1.3%，内存保持有界；TBC、chroma、JSON 和隔离场 hash 均完全一致。

session 自有的 VHS chroma 表缓存只保留一组精确 key 的 heterodyne 和一组 burst-carrier
表。相同的 40-frame GC trace 将总采样分配量从 13.854 GiB 降到 12.579 GiB，`Double[]`
从 12,611.83 MiB 降到 11,311.73 MiB，Gen2 从 38 次降到 31 次。五组交错 A/B 的墙钟/CPU
中位数从 5.49/19.23 秒降到 5.30/18.05 秒（3.5%/6.1%）。两组反向顺序的 204-frame
配对分别快 4.4% 和 4.8%；内存非单调且峰值不超过 2.0 GiB，409 场和全部输出 hash
均完全一致。继续移除剩余两次只读整场拷贝后，匹配 trace 的总采样分配量/`Double[]`
又从 12.580 GiB/11,309.71 MiB 降到 12.147 GiB/10,871.59 MiB。五组交错运行的墙钟/CPU
中位数从 5.209/18.188 秒降到 5.175/17.094 秒（0.7%/6.0%）；两组反向顺序的
204-frame 配对快 1.8% 和 1.9%，内存非单调、峰值不超过 2.05 GiB，`--length 204` 的
408 场输出精确一致。

并行 RF span 组装只读取已经完成的不可变 block，并写入最终窗口中互不重叠的区间；模拟
音频相位处理仍保持有序。五组交错 40-frame 运行的墙钟中位数从 5.165 秒降到 4.878 秒
（5.6%），CPU 时间从 18.172 秒升到 18.875 秒（3.9%），把更多核心占用转化为吞吐。
两组反向顺序的 `--length 204` 配对分别从 21.31 降到 20.35 秒、从 21.84 降到
20.18 秒（快 4.5% 和 7.6%）。当前内存非单调，峰值为 1.93/2.06 GiB；408 场和全部
hash 均精确一致。

并行 VHS payload 输出会重叠同一场的独立亮度与色度 stream 写入，并在下一场前等待两路
完成。五组交错 40-frame 运行的墙钟中位数从 4.98 秒降到 4.87 秒（快 2.2%）；CPU
中位数从 18.20 秒升到 19.50 秒，利用了原本空闲的容量。两组反向顺序的
`--length 204` 配对分别从 20.451 降到 20.181 秒、从 20.483 降到 20.353 秒
（快 1.3% 和 0.6%）。当前内存非单调，峰值为 2.03/2.06 GiB；408 场和全部 hash
均精确一致。

紧凑 VHS RF 通道路径会在缓存前释放原始输入、原始解调和 RF 高通 block 数组，跳过对应
的场组装，并且不执行未使用的 RF 高通逆 FFT。五组交错 40-frame A/B 的墙钟/CPU 中位数
从 6.01/18.86 秒降到 5.02/17.45 秒（快 16.5%/7.5%）。两组反向顺序的 204-frame
配对分别以 baseline/current 20.48/20.28 秒和 20.61/19.87 秒完成；CPU 时间为
79.88/68.91 秒和 77.17/72.44 秒。工作集峰值从 2.05-2.08 GiB 降到
1.58-1.67 GiB，四分段采样非单调；408 场以及亮度、色度、JSON hash 均精确一致。

后续紧凑 analytic 优化会把池化的实部和虚部数组直接送入 VHS FM unwrap，每次用 SIMD
归一化四个频差，并且只为完整直接 API 实体化 `Analytic`。五组交错 40-frame 配对的墙钟
在 5.02/5.03 秒范围内持平；CPU 中位数从 17.73 秒降到 17.28 秒，工作集峰值中位数从
1.47 GiB 降到 1.26 GiB。两组反向顺序的 204-frame 配对仍处于墙钟噪声范围；当前峰值为
1.32-1.41 GiB，四分段采样非单调，三份 hash 全部精确一致。

后续紧凑色度优化会把 float32 SOS 输出保持到 RF 场组装阶段。配对的 10-frame 分配 trace
中，采样托管分配从 2.95 GiB 降到 2.89 GiB，`Double[]` 从 2.75 GiB 降到 2.60 GiB，
`Single[]` 从 0.03 GiB 增到 0.11 GiB。五组交错 40-frame 配对的墙钟/CPU 中位数从
4.831/16.50 秒降到 4.769/15.75 秒（快 1.3%/4.5%）。两组反向顺序的 204-frame 配对
在 baseline/current 19.73/19.83 秒和 19.87/19.73 秒范围内墙钟持平；当前峰值为
1.46/1.39 GiB，仍处于既有的有界工作集范围内；亮度、色度与 JSON hash 全部精确一致。

后续有界 payload-writer 优化通过容量为一的队列，让下一 VHS 场解码与当前场的亮度/色度
写入重叠。payload 始终先于对应的 recovery JSON snapshot，完成阶段会 drain writer，
worker 异常也会返回解码线程。五组交错 40-frame 配对的墙钟/CPU 中位数从 4.90/16.09 秒
降到 4.79/15.47 秒（快 2.2%/3.9%）。两组反向顺序的 204-frame 配对分别以
baseline/current 20.23/19.54 秒和 20.05/19.19 秒完成（快 3.4%/4.3%）。当前四分段峰值为
1.35/0.74/0.96/1.14 和 1.27/0.95/0.97/1.09 GiB，没有单调增长；408 场及亮度、色度、
JSON hash 均精确一致。

原生采样率 `.s16` 输入现在只在声明频率严格为 40.0 MHz 时绕过 FFmpeg。新的 trace 在
前 300 个 inclusive 方法中没有出现 FFmpeg 透传或输入泵。五组交错 40-frame 配对将
墙钟/CPU 中位数从 5.33/17.11 秒降至 4.97/15.94 秒（6.8%/6.8%），工作集峰值中位数
从 1.23 GiB 降至 1.13 GiB。两组反向顺序的 204-frame 配对分别为 baseline/current
21.50/20.86 秒和 21.67/21.54 秒；候选峰值为 1.39/1.35 GiB，全部输出 hash 精确一致。

AVX RF envelope 准备将隔离的 32K-block 中位数从 57.5 us 降到 13.3 us，
内核提升 76.9%。40-frame 中位数从 7.55 秒降到 7.39 秒，160-frame 运行从
26.95 秒降到 25.70 秒；私有内存四分位中位数为 1.34/1.48/1.50/1.45 GiB，
峰值为 1.72 GiB，三项 hash 仍完全一致。

四路 AVX/SSE VHS Rust 风格 FM unwrap 将隔离的 32K-block 中位数从 610.1 us
降到 130.7 us，内核提升 78.6%。五对交错的 40-frame 完整路径 A/B 中，墙钟时间
中位数从 7.43 秒变为 7.41 秒，CPU 时间中位数从 27.88 秒降到 26.36 秒，减少
5.5%；TBC、JSON 与 chroma hash 保持完全一致。一次 160-frame 运行用时
26.48 秒，私有内存四分段中位数为 1.45/1.47/1.40/1.23 GiB，峰值 1.79 GiB。

最新的 FFmpeg stream 优化把每次读取都重建 16 MiB rewind buffer 改成了一个有界
环形缓冲。384 次隔离读取的中位数从 695.4 ms 降到 48.7 ms，分配量从 4.31 GB
降到 142.6 MB。三次 40-frame A/B 的墙钟/CPU 时间中位数从 8.98/28.47 秒降到
7.40/22.33 秒，三项输出 hash 均完全一致；采样到的 `byte[]` 分配从 36.3 GB
降到 209 MB。一次 160-frame 运行用时 25.86 秒，私有内存四分段中位数为
0.76/1.15/1.42/1.14 GiB，峰值 1.67 GiB。

最新的 VHS real-FFT 优化通过解码器自有、最多保留 16 份的 workspace 池，复用精确
长度的半频谱、Hilbert 缓冲、raw envelope 和旋转输入。五次隔离的 384-block A/B 中，
中位耗时从 1140.6 ms 降到 1054.0 ms（7.6%），分配量从 2.216 GB 降到 906.8 MB
（59.1%），Gen2 次数中位数从 168 降到 56。160-frame 完整路径 A/B 的墙钟时间基本
持平于 24.54/24.57 秒，CPU 时间从 78.03 秒降到 70.13 秒（10.1%）。当前运行峰值
为 1.68 GiB，私有内存四分段中位数为 0.88/1.55/0.78/1.51 GiB，并非单调增长；
TBC、JSON、chroma 和隔离 block 的 hash 均保持完全一致。

forward radix-4 内核现在与 inverse 一样使用固定指针索引；32768 点隔离中位数从
204.7 us 降到 195.9 us（4.3%），位模式完全一致。384-block RF 组合结果为
841.96/841.19 ms，实质持平，因此这里不宣称整块 RF 加速。

随后进行的 float32 SOS 优化保持样本主序算术顺序不变，并把 1、2、4-section 级联的
状态放入局部变量；其他 section 数使用扁平有界状态，32 section 以内使用栈空间，超过
该上限时回退到堆。五次隔离的 32K 两级/四级中位数从 110.2/155.4 ms 降到
75.3/83.3 ms（31.7%/46.4%），5/8/10-section 中位数分别降低
38.8%/40.2%/42.7%。两对 160-frame A/B 中，墙钟时间中位数从 21.22 秒降到
20.57 秒（3.1%），CPU 时间从 73.31 秒降到 68.73 秒（6.3%）；TBC、JSON 和
chroma hash 均完全一致。当前两次运行的私有内存峰值中位数为 1.71 GiB，四分段内存
并非单调增长。

后续优化将 float32 SOS 的 padded workspace 改为池化复用。相同的 40-frame GC trace
中，总采样分配量从 16.772 GiB 降到 16.178 GiB，`Single[]` 分配量从 651.68 MiB 降到
47.25 MiB。五组交错完整路径 A/B 的墙钟中位数基本持平于 5.541/5.537 秒，CPU 时间
中位数从 20.000 秒降到 19.438 秒；三项输出 hash 均完全一致。当前受夹具长度限制的
204-frame 运行用时 23.39 秒，私有内存四分段中位数为 1.147/0.886/0.888/0.917 GiB，
峰值为 1.755 GiB。

下一步将默认 linear TBC resampler 的两块每场 double 工作区改为池化。相同的 40-frame
GC trace 中，总采样分配量从 16.178 GiB 降到 14.892 GiB，`Double[]` 分配量从
13.601 GiB 降到 12.316 GiB。五组交错 A/B 的墙钟中位数从 5.684 秒降到 5.571 秒
（2.0%），CPU 时间从 19.031 秒降到 18.891 秒；三项 hash 仍完全一致。重复的
204-frame 运行中，私有内存四分段中位数稳定在 1.025/1.047/1.007/1.042 GiB，
峰值为 1.869 GiB。

VHS diff-demod 修复现在把临时全长 `Complex[]` 保存在现有的有上限 FFT 工作区中。
相同的 10-frame GC trace 将总采样分配量从 4.134 GiB 降到 3.861 GiB，`Complex[]`
分配量从 622.63 MiB 降到 340.02 MiB。十组交错的 40-frame 配对和两组反向顺序的
204-frame 配对，其墙钟时间都处于运行波动范围内，因此不宣称加速；长跑内存保持有界，
全部 409-field hash 仍完全一致。

当前 double SOS 与 BA IIR 优化会融合常见的 2/4-section double cascade，并通过私有
有界池复用 BA 滤波的 padded workspace。隔离的 2/4-section SOS 中位数分别提升
37.5%/58.9%。在 32K 样本的 4/9/20 阶高通中，当前 IIR 路径比旧分配式参考实现快
23.7%/30.3%/26.6%，预热后的线程分配量从约 1.05 MB 降至 262 KB。七组交错的
40-frame 完整路径配对得到上方 4.6% 墙钟、7.2% CPU 与 18.6% 工作集峰值改善。
一次受夹具长度限制的 409-field 运行用时 17.431 秒；25-50%、50-75% 和 75-100%
输出区间分别为 4.06/4.02/4.27 秒，后半程工作集/私有内存中位数只比前半程高
10.8/7.4 MiB。记录的亮度、色度和 JSON hash 均保持精确一致。

packed `.lds` loader 现在会把解码样本直接写入请求的输出，并保留 Python 的末尾部分组
行为。五组交错的 40-frame 真实采集配对中，默认模式的墙钟/CPU 中位数从
4.687/12.422 秒降至 4.610/12.188 秒，20-worker 模式从 3.813/14.469 秒降至
3.743/13.109 秒。三组 160-frame 默认模式配对的墙钟从 15.281 秒降至 14.993 秒；
另一次五组 20-worker 配对将墙钟/CPU 中位数从 12.655/46.297 秒降至
12.601/46.156 秒，工作集峰值从 1.319 GiB 降至 1.198 GiB。42 次真实采集运行在各自
夹具上都只产生一组完全一致的亮度、色度和 JSON hash。

后续 packed 输入优化会复用一块 loader 自有的读取 buffer。1,024-block、32K 独立 probe
的每 block 中位耗时从 68.20 us 降至 65.17 us（快 4.4%），托管分配量从 310.49 MB
降至 268.52 MB（减少 13.5%）。相同的 160-frame runtime counters 将总分配量从
22.248 GiB 降至 22.113 GiB，约减少 139 MiB（0.61%）。五组 40-frame 配对将默认
墙钟/CPU 中位数从 4.380/12.016 秒降至 4.325/11.594 秒，20-worker 从
3.645/14.813 秒降至 3.586/14.188 秒。三组 160-frame 配对的默认/20-worker 墙钟
分别为 14.173/11.692 秒与 14.231/11.701 秒，处于中性范围。两组反向顺序的
400-frame 配对分别以候选/基线 26.229/26.403 秒、基线/候选 26.395/26.540 秒完成。
该优化因降低长跑分配而保留；160/400-frame 结果不构成稳定的完整路径 CPU 加速结论。
记录的所有亮度、色度和 JSON hash 均精确一致。

VHS 同步参考的 DC 偏移处理现在最多复用两块精确长度的低通工作区。相同的 10-field
GC trace 将托管采样分配量从 2.639 GiB 降至 2.466 GiB，`Double[]` 分配量从
2,469.42 MiB 降至 2,291.86 MiB，Gen2 回收次数从 17 降至 15。五组交错的 40-field
配对在运行波动范围内墙钟持平（默认 4.473/4.522 秒；20-worker 3.736/3.778 秒），
CPU 中位数则从 12.719 降至 11.969 秒、从 14.375 降至 13.859 秒。三组 160-field
配对的默认/20-worker 墙钟中位数从 15.272/12.560 秒降至 15.113/12.378 秒。
一次 400-field、20-worker A/B 将墙钟/CPU 从 28.937/106.984 秒降至
28.296/105.344 秒；候选版本的私有内存四分段中位数为
1.076/0.766/1.025/0.726 GiB，峰值 1.463 GiB，没有单调增长。记录的所有亮度、色度和
JSON A/B hash 均保持精确一致。

VSync 锯齿脉冲窗口优化移除了电平测量前的整窗口复制。相同的 10-field GC trace 将
托管采样分配量从 2.465 GiB 降至 2.434 GiB，`Double[]` 分配量从 2,291.20 MiB
降至 2,266.54 MiB，减少 24.7 MiB，且没有新增保留缓冲。五组交错的 40-field
配对在运行波动范围内墙钟/CPU 持平（默认从 4.508/12.188 秒到
4.556/12.422 秒；20-worker 从 3.719/14.203 秒到 3.696/14.531 秒）。三组
160-field 配对同样持平（默认从 14.847/40.484 秒到 14.904/40.406 秒；
20-worker 从 12.319/45.172 秒到 12.361/45.391 秒）。一次候选先跑的保守
400-field、20-worker A/B 将墙钟/CPU 从 28.015/107.828 秒变为
27.865/108.547 秒，工作集峰值从 1.481 GiB 降至 1.465 GiB。保留此改动是为了
降低长跑分配压力，并不宣称 CPU 加速；记录的所有亮度、色度和 JSON hash 均精确一致。

VHS 色度预滤波所有权优化会在没有配置预滤波器时借用不可变的场输入；配置的滤波器和
公开 `ApplyChromaPreFilter` API 仍返回独立自有数组。相同的 10-field GC trace 将托管
采样分配量从 2.440 GiB 降至 2.384 GiB，`Double[]` 分配量从 2,267.10 MiB 降至
2,207.39 MiB，完整移除了 59.629 MiB 的 `ApplyChromaPreFilter` 分配栈；两次运行的
Gen2 回收次数均为 15。五组交错的 40-field 配对将默认模式的墙钟/CPU 中位数从
4.475/12.312 秒降至 4.433/12.219 秒，20-worker 模式从 3.694/14.531 秒变为
3.638/14.531 秒。三组 160-field 配对将默认模式从 15.104/41.297 秒降至
14.732/40.344 秒；20-worker 墙钟在 12.179/12.206 秒基本持平，CPU 时间从
49.312 秒降至 46.094 秒。两组反向顺序的 400-field 配对分别以候选/基线
28.039/28.553 秒、基线/候选 28.224/28.308 秒完成；候选峰值为
1.474/1.475 GiB。记录的所有亮度、色度和 JSON hash 均精确一致。

VHS 色度 comb/增益优化以一条行大小的栈工作区融合两个内部阶段，三个公开阶段 API
保持不变。相同的 10-field GC trace 将托管采样分配量从 2.360 GiB 降至 2.322 GiB，
`Double[]` 分配量从 2,197.06 MiB 降至 2,147.33 MiB。59.629 MiB 的 `ApplyComb`
分配栈已经消失，最终增益阶段自有的 59.629 MiB 输出仍保留，两次运行的 Gen2 回收次数
均为 14。五组交错的 40-field 配对将默认墙钟/CPU 中位数从 4.455/12.250 秒降至
4.366/12.125 秒，20-worker 模式从 3.721/15.719 秒降至 3.657/14.094 秒。
另一组五对 160-field、20-worker 测试将墙钟/CPU 中位数从 12.180/47.922 秒降至
12.064/44.031 秒。两组反向顺序的 400-field 配对分别以候选/基线
26.916/27.468 秒、基线/候选 27.398/27.664 秒完成；候选峰值为
1.484/1.481 GiB。记录的所有亮度、色度和 JSON hash 均精确一致。此前的行历史原地
原型已经完整撤回，因为其 160-field 墙钟中位数在默认模式下从 15.20 秒回退到
15.53 秒，在 20-worker 模式下从 12.45 秒回退到 12.68 秒。

后续的 VHS 色度 gain-to-U16 优化会在内部解码中移除剩余的增益阶段自有 double 场，
公开增益与转换 API 保持不变。最终实现的相同 10-field GC trace 将托管采样分配量从
2.320069 GiB 降至 2.266559 GiB，`Double[]` 分配量从 2,147.315 MiB 降至
2,086.828 MiB。59.629 MiB 的 `ApplyAutomaticChromaGainWithComb` 分配栈已经消失，
`UInt16[]` 分配量保持 29.815 MiB，Gen2 回收次数从 15 降至 14。五组交错的 40-field
配对将默认模式的墙钟/CPU 中位数从 4.461/12.781 秒降至 4.403/12.047 秒，20-worker
模式从 3.706/14.406 秒降至 3.665/12.906 秒。另一组五对 160-field、20-worker 测试
将墙钟/CPU 中位数从 12.196/46.047 秒降至 11.985/45.625 秒。两组反向顺序的
400-field 配对先以候选/基线墙钟 27.566/27.877 秒、CPU 107.531/105.828 秒完成，
再以基线/候选墙钟 28.120/27.263 秒、CPU 105.422/107.594 秒完成；候选峰值为
1.355/1.474 GiB。因此长跑使用了更多总 CPU，但更早完成；记录的所有亮度、色度和
JSON hash 仍精确一致。最初的整场中性值预填充版本已经重做，因为其 160-field 墙钟
中位数在默认模式下从 14.71 秒回退到 14.76 秒，在 20-worker 模式下从 12.05 秒回退到
12.26 秒。纯标量 line-span 版本也没有作为最终实现保留，因为第一组 400-field
候选/基线为 28.353/27.647 秒；只有 AVX2/SSE4.1 版本通过了最终长跑门槛。

VSync 原地 BA-IIR 优化保持滤波运算顺序不变，在每条私有链拥有的数组上复用存储，
并把包络混合结果直接写入最终降采样输出。固定 PAL field fixture 上的独立测试中位数
从每场 6.610 ms 降至 5.080 ms（快 23.1%），托管分配量从每场 15.60 MiB 降至
8.50 MiB（减少 45.5%）。相同的 10-frame GC trace 将采样分配量从 2.264 GiB 降至
1.947 GiB（减少 14.0%），Gen2 回收次数从 15 降至 11。五组交错的 40-frame 配对
将默认模式的墙钟/CPU 中位数从 4.455/12.547 秒降至 4.319/12.156 秒，20-worker
模式从 3.819/14.094 秒变为 3.606/14.625 秒。五组 160-frame、20-worker 配对将
墙钟/CPU/峰值工作集的中位数从 12.059 秒/45.406 秒/1.475 GiB 变为
11.796 秒/45.922 秒/1.058 GiB。两组 400-frame 配对分别以候选/基线
26.776/27.438 秒、基线/候选 27.214/26.785 秒完成，候选峰值为
1.448/1.439 GiB。400-frame 候选多使用 1.4-5.0% CPU，但提前 1.6-2.4% 完成；
记录的所有亮度、色度和 JSON hash 均保持精确一致。

后续的 detector 自有 VSync 工作区优化会跨场复用六个精确尺寸的分析数组。相同独立
fixture 的每场中位耗时从 5.080 ms 降至 4.325 ms（快 14.9%），预热后的每场分配量
从 8.50 MiB 降至约 3.8 KiB。相同的 10-frame trace 将采样分配量从 1.947 GiB 降至
1.720 GiB，采样 `Double[]` 分配量从 1,760.85 MiB 降至 1,524.33 MiB。三组
160-frame 默认 worker 配对的墙钟/CPU/峰值中位数从 14.44 秒/40.94 秒/1.03 GiB
变为 14.21 秒/39.56 秒/0.77 GiB；五组 20-worker 配对基本中性，分别为
11.63 秒/45.17 秒/1.19 GiB 与 11.67 秒/44.77 秒/1.21 GiB。两组 400-frame、
20-worker 配对提前 0.8-1.7% 完成，候选峰值为 1.508/1.534 GiB，基线为
1.451/1.404 GiB，均保持有界；所有亮度、色度和 JSON hash 均精确一致。

最终字段的共享 TBC 重采样计划现在只计算一次源位置和 wow 电平修正，同一份只读计划
同时供色度与亮度使用，并在渲染结束后立即将有界缓冲归还 `ArrayPool`。两组反向顺序的
400-frame 默认 worker 配对将墙钟/CPU 中位数从 33.690/97.734 秒降至
32.805/93.609 秒（墙钟减少 2.6%，CPU 减少 4.2%）。两组 20-worker 配对的墙钟基本
中性，为 26.713 秒与 26.760 秒，同时 CPU 中位数从 106.563 秒降至 105.266 秒；
候选峰值保持在有界的 1.411/1.445 GiB。所有记录的亮度、色度和 JSON hash 均精确一致。

回退锯齿脉冲电平搜索现在每场只下采样一次，将结果放入一个有界 `ArrayPool` 缓冲，并在
按顺序执行的 30 步、每步 5 IRE 搜索中复用同一脉冲列表。最终全分辨率重试、阈值序列、
标量比较和脉冲顺序均保持不变。以 main `4a67ae9` 为基线，在同一个本地 PAL `.lds`
文件（`--start_fileloc 620000000 -l 160`）上，两组交错的默认 worker 配对将平均墙钟/CPU
从 13.991/41.492 秒降至 13.595/39.773 秒（分别减少 2.8%/4.1%）；两组 20-worker
配对从 11.152/48.508 秒降至 10.838/47.180 秒（分别减少 2.8%/2.7%）。计入这些配对和
最终的干净源码复验后，候选峰值工作集始终有界且不超过 1.14 GiB，全部十次运行得到
同一组精确的亮度、色度和 JSON hash。一个 AVX 脉冲状态机原型因未通过 160-frame
门槛而被移除。

默认 linear TBC 的源位置现在按输出行批量填充。实现会缓存每行的两个位置值，同时保留
原有的逐样本除法、减法、乘法和加法顺序；随机测试会把每个生成的 double 与旧标量插值
逐位比较。以 `c51f059` 为基线，在同一个本地 PAL `.lds` 文件的 160-frame 窗口上，
两组交错的默认 worker 配对将平均墙钟/CPU 从 14.060/40.164 秒变为 13.598/40.438 秒（墙钟减少 3.3%；
CPU 在运行噪声内高 0.7%）。两组 20-worker 配对从 10.907/45.039 秒变为
10.771/43.414 秒（墙钟减少 1.2%，CPU 减少 3.6%）。对应的默认线程 trace 将
`BuildSourcePositions` 的采样自耗时从 711.35 ms 降至 257.61 ms（减少 63.8%）。
候选峰值工作集始终不超过 1.13 GiB，全部八次运行得到同一组精确的亮度、色度和 JSON
hash。

VSync 分析现在保留两条目的精确形状 LRU，不再在正常场长度交替时反复替换唯一工作区。
数组类型、实际填充范围、padding、滤波运算和 detector 状态提交顺序均未改变，每个条目
继续遵守原有的 1,048,576 样本上限。匹配的真实 PAL 10-frame GC trace 将采样托管分配量
从 1.633 GiB
降至 1.463 GiB（减少 10.4%），采样 `Double[]` 分配量从 1,464.83 MiB 降至
1,295.74 MiB（减少 11.5%），`AnalysisWorkspace` 分配量从 205.69 MiB 降至
34.28 MiB（减少 83.3%）。五组交错的 160-frame `--threads 20` 配对将墙钟中位数从
10.188 秒降至 10.029 秒（快 1.6%），均值从 10.217 秒降至 10.030 秒（快 1.8%）；
五组均快 0.9-3.7%，CPU 中位数高 2.1%，峰值工作集中位数则从 1.375 GiB 降至
0.936 GiB。400-frame 门禁将墙钟/CPU/峰值从 24.032 秒/101.969 秒/1.455 GiB 降至
23.722 秒/97.828 秒/0.958 GiB；候选四段工作集中位数为
0.705/0.752/0.776/0.654 GiB，没有随进度增长。PAL 串行、默认、20 和 64 worker
运行的六类输出及归一化诊断 hash 全部一致；既有的 NTSC-J 大幅 seek 1,000-frame 门禁
也与 Python v0.4.0 `--threads 0` 的亮度、色度、JSON、stdout、归一化 stderr/log、
全部 2,000 个 `fileLoc` 和 52 条启动恢复诊断完全一致。

常用的 3 阶、4 阶和 5 阶 BA-IIR 路径现在使用固定阶数标量内核。系数类型、逐样本表达式、
运算顺序、状态更新和公开缓冲区所有权均未改变，其他滤波形状继续使用通用实现。独立内核
中位耗时提升 1.77-1.88 倍，托管分配量不变。在同一个本地 PAL RF 文件上，五组交错的
160-frame `--threads 20` 配对将墙钟中位数从 14.116 秒降至 12.897 秒（减少 8.6%），
CPU 中位数从 53.156 秒降至 49.813 秒（减少 6.3%），每次候选运行都更快。全部十次运行的
亮度、色度、JSON、stdout、归一化 stderr 和时间戳归一化日志 hash 均完全一致。两组反向
排序的 400-frame 配对快 7.0-7.7%，峰值工作集不超过 1.551 GiB，六类产物仍全部一致。
候选的串行、默认 5、20 和 64 worker 运行在六类产物上也完全一致。同一个本地 NTSC-J RF
文件的新 160-frame 大幅 seek 门禁中，main 基线 20 worker 与候选的串行、默认 5、20、64
worker 运行在六类产物上同样全部一致。PAL 与 NTSC-J 会构造相同的三种专用滤波阶数，独立
标量 xUnit oracle 覆盖全部三条路径，848 个测试全部通过，且上面的既有 1,000-frame
NTSC-J 门禁保持不变。

原生 `.ldf` PCM16 加载器现在使用一个固定的 2 MiB 环形缓冲区保存回退历史，把新读取的
字节直接写入请求块，并复用向前丢弃缓冲区。FFmpeg 启动、seek、padding、字节序、回退
边界、部分 EOF 后的位置推进和样本转换语义均未改变。在同一个私有本地 NTSC `.ldf`
文件上，一组机器空闲时受控的 400-frame `--threads 20` 配对将基线/候选墙钟时间从
26.242 秒降至 24.741 秒（减少 5.7%），CPU 时间从 145.516 秒降至 136.484 秒
（减少 6.2%），峰值工作集从 1,204.5 MiB 降至 1,190.6 MiB。亮度、色度、JSON、
stdout、归一化 stderr 和时间戳归一化日志全部一致。候选还在默认 `v0.4.0` 和显式
`current` 两种配置下均不中断地完成 1,000 帧 / 2,000 fields；两者在相同六项比较中
都与各自保存的 Python oracle 完全一致。IPP 未纳入门禁。

在原生输入路径上，直接 raw `fLaC` `.ldf`/`.flac` 会在第一个元数据块是完整
34 字节 STREAMINFO、声明 40 kHz 单声道 PCM16，且已知非零样本总数不超过
`Int32.MaxValue` 时使用内置 libsndfile。文件句柄按需打开；连续读取不做 seek，随机
读取使用精确 frame seek，一个池化 PCM16 workspace 继续执行不变的 `short` 到
`double` 转换。

只有普通并行 VHS 解码还能使用一项超大输入门禁：元数据链必须完整，STREAMINFO
必须声明同一个非零固定 block size，第一个音频帧必须使用 fixed-blocking strategy，
不能包含 SEEKTABLE，且样本数必须大于 `Int32.MaxValue`。每次 decoder 重启时，纯整数
time-base 与 block 运算会把逻辑 RF 样本映射到固定 FFmpeg/PyAV 路径相同的首个原生
FLAC 样本，并保留既有 2 MiB 回退窗口和 40 MiB 字节距离重启阈值。
`--threads 0/1`、debug-plot 与 GNU Radio AFE 模式、非零 `--sharpness`、LD、CVBS 和
门禁外输入继续走 FFmpeg。原生后端不可用或不支持、seek/decode 错误、映射或长度边界
失败时，会从同一逻辑样本单向切回既有 FFmpeg/PyAV 兼容加载器。若未安装 FFmpeg，正常报告的 EOF 仍按
EOF 结束。默认 VHS `.flac`、Ogg/FLAC、立体声、PCM24、其他采样率、未知总数、被拒绝
的文件头、`.vhs`、`.wav` 和 `raw.oga` 也继续走 FFmpeg。

在同一个私有本地 RF 窗口上，Release 1.4.4 的 FFmpeg 路径与候选的 libsndfile
路径在默认、`--threads 0` 和 `--threads 20` 下均匹配亮度、色度、原始 JSON、
stdout、归一化 stderr/日志以及全部有序 `fileLoc`。三组交错的 20 帧、20-worker
配对将墙钟中位数从 3.88 秒降至 2.99 秒；默认 worker 的中位数为 4.36 和
4.30 秒，范围有重叠。更长的一组 100 帧 / 200 fields、20-worker 配对把墙钟从
8.319 s 降至 7.345 s（缩短 11.71%，吞吐为 1.133x），采样到的 `decode` 加
FFmpeg 合计峰值工作集从 797.0 降至 724.9 MiB。长窗口结果只是范围明确的单组
观测，不是通用的性能百分比。

RF nonlinear 和 sub-deemphasis 现在会在每个 `RfDemodulator` 中各保留一份精确 key 的
只读 high-pass 响应。key 由 block 长度和不可变 high-pass 参数组成；miss 时会在锁内
替换唯一条目，因此并发 block 会共享已经完成的响应，也不会累积任意数量的 block 形状。在
同一份私有本地 40 MHz NTSC `BETAMAX_HIFI` `.lds` 文件上，相对基线 `846ad28` 的五组
交错、反向 160-frame `--threads 20` 配对，将墙钟中位数从 16.294 秒降至 16.220 秒
（减少 0.5%），均值从 16.603 秒降至 16.257 秒（减少 2.1%）；候选赢得五组中的四组。
CPU 中位数从 116.641 秒降至 114.234 秒（减少 2.1%），均值从 117.633 秒降至
113.417 秒（减少 3.6%），五组均由候选胜出。工作集峰值中位数从 1.868 GiB 降至
1.753 GiB，但各次峰值仍有明显噪声。

同一夹具的单次串行和默认 worker 检查，墙钟/CPU 分别从 94.518/96.641 秒降至
83.767/86.547 秒，以及从 26.180/108.828 秒降至 24.063/99.781 秒；这些只是单组观测，
不是通用百分比。十次 20-worker 运行及串行/默认候选均得到同一组亮度、色度、JSON、
stdout、归一化 stderr 和时间戳归一化日志。另一个显式 `current` 配对在该 profile 内的
同六项比较也完全一致，CPU 时间从 122.750 秒降至 115.141 秒。两次 400-frame 候选运行
保持确定性；正式采样的一次用时 37.012 秒，工作集峰值 1.949 GiB，四等分工作集中位数为
0.879/1.208/1.266/1.187 GiB，结束阶段没有持续增长。

显式 `current` VHS HSync boxcar 现在会把较大的独立输出区间分给最多四个 worker，同时保留
每个样本原有的从左到右 float64 乘加顺序。在同一份私有本地 40 MHz NTSC
`BETAMAX_HIFI` 文件上，两组反向排序的 160-frame 默认 worker 配对分别快 0.5% 和 0.9%，
平均从 26.260 秒降至 26.075 秒；CPU 平均从 102.290 秒增至 104.045 秒，说明空闲容量开始
参与计算。两组 `--threads 20` 配对分别快 10.1% 和 5.6%，平均从 17.655 秒降至
16.255 秒，CPU 平均从 120.745 秒降至 114.130 秒。候选工作集始终不超过 1.344 GiB。
覆盖 `--threads 0`、`1`、默认 5 和 `20` 的 16 次短运行与 8 次长运行中，亮度、色度、
JSON、stdout、归一化 stderr 和时间戳归一化日志均保持完全一致。

显式 `current` 的 Super-Gaussian float32 实数 FFT 路径现在会把刚创建的
`Complex32[]` 所有权转交给大型多遍变换，每场避免三次多余的整缓冲区克隆。保留输入的
API、FFT plan、float32 转换点、packet 布局和运算顺序均未改变。在同一份私有本地
40 MHz NTSC `BETAMAX_HIFI` `.lds` 样本上，四组交错的 160-frame
`--threads 20` 配对平均为候选 16.30 秒、基线 16.52 秒；配对增益依次为
2.85%、-0.63%、0.89% 和 2.38%，中位数为 1.64%。一组候选先跑的 400-frame
配对为候选/基线 35.84/39.54 秒、CPU 260.45/269.59 秒；这只是受运行顺序影响的
单组观测，不是通用百分比。候选四等分工作集峰值为
1.459/1.231/0.820/1.422 GiB，没有持续增长。两项门禁的亮度、色度、JSON、stdout、
归一化 stderr 和时间戳归一化日志完全一致，320/800 个有序 `fileLoc` 也全部匹配。
`current` 在 `--threads 0`、`1`、默认 5 和 `20` 下保持确定性，另一个 `v0.4.0`
profile 回归也匹配同六项内容。

高 worker 数下的 RF 预取现在最多允许 12 个活跃 block worker，同时保留原有的有界
前瞻计算：`min(effectiveWorkers + min(effectiveWorkers, 8), 32)`，其中
`effectiveWorkers = min(requestedThreads, logicalProcessorCount)`。在这台拥有
20 个逻辑处理器的测试机上，
`--threads 20` 因此仍然只保留 28 个预取槽位，不会扩大缓存。在同一份私有本地
40 MHz NTSC `BETAMAX_HIFI` 样本上，四组交错的 160-frame
`current --threads 20` 配对全部由候选胜出。平均墙钟从 16.401 秒降至
15.650 秒（减少 4.57%），配对增益中位数为 3.47%，平均 CPU 时间从
117.664 秒降至 116.902 秒（减少 0.65%）。两组反向顺序的 400-frame 配对分别快
0.63% 和 3.11%，基线/候选平均为 37.053/36.362 秒；随着有效占用从
7.03 核提高到 7.78 核，平均 CPU 时间从 260.422 秒增至 283.047 秒。
候选工作集峰值保持在 1.542-1.572 GiB，四等分采样没有单调增长。亮度、色度、
JSON、stdout、归一化 stderr、时间戳归一化日志，以及 320/800 个有序 `fileLoc`
全部一致。候选 `current` 输出在 `--threads 0`、`1`、默认 5 和 `20` 下保持
确定性；另一个 160-frame `v0.4.0` 基线回归也匹配同六项内容及全部 320 个
`fileLoc`。

VHS 全频谱解析信号路径现在会按 FFT 长度缓存只读 Hilbert multiplier，不再为每个
RF block 重建同一个数组；multiplier 数值、float64 类型、使用方和逐元素求值顺序
都没有改变。在同一份私有本地 40 MHz NTSC `BETAMAX_HIFI` 样本上，两次独立的
80-frame `gc-verbose` trace 显示，采样托管分配从 43.073 GiB 降至
42.195 GiB（减少 0.878 GiB，即 2.04%），Gen2 回收从 134 次降至 126 次。
六组 40-frame 配对噪声较大，其中四组由基线胜出，因此不宣称短运行收益。四组交错的
160-frame `current --threads 20` 配对全部由候选胜出：配对墙钟增益中位数为
4.85%，平均增益为 5.24%，平均 CPU 时间减少 3.59%，峰值工作集中位数从
1.520 GiB 降至 1.479 GiB。两组反向顺序的 400-frame 配对分别快 3.82% 和
3.80%，平均 CPU 时间减少 1.50%，峰值工作集中位数从 1.555 GiB 降至
1.502 GiB。所有 A/B 门禁的亮度、色度、JSON、stdout、归一化 stderr、时间戳
归一化日志及全部有序 `fileLoc` 都一致。候选 `current` 输出在 `--threads 0`、
`1`、默认 5 和 `20` 下同样保持确定性，另一个 160-frame `v0.4.0` 回归也匹配
相同内容。

两处 VHS 全频谱 `ForwardReal` 现在会写入 RF block 生命周期中当时处于空闲状态的
worker 自有全长数组。FFT plan、float64 转换、逐元素求值顺序和输出所有权都没有
改变。在同一份私有本地 40 MHz NTSC `BETAMAX_HIFI` 样本上，匹配的 80-frame
`gc-verbose` trace 将采样托管分配从 42.1717 GiB 降至 35.1848 GiB
（减少 6.9869 GiB，即 16.57%）；Gen2 回收分别为 116 次和 115 次。六组
40-frame 配对噪声较大，候选仅胜出三组，配对吞吐中位数反而低 1.63%，因此不宣称
短运行收益。四组交错的 160-frame `current --threads 20` 配对全部由候选胜出，
配对吞吐增益中位数为 2.99%，平均增益为 2.57%，平均 CPU 时间减少 2.15%，
峰值工作集中位数从 1.510 GiB 降至 1.484 GiB。两组反向顺序的 400-frame
配对受运行顺序影响明显，分别为 -5.20% 和 +8.94%；平衡两种顺序后，合计吞吐
提高 1.37%，平均 CPU 时间减少 2.95%，峰值工作集中位数从 1.550 GiB 降至
1.529 GiB。所有 A/B 门禁的亮度、色度、JSON、stdout、归一化 stderr、时间戳
归一化日志及全部有序 `fileLoc` 都一致。候选 `current` 输出在 `--threads 0`、
`1`、默认 5 和 `20` 下保持确定性，另一个 160-frame `v0.4.0` 回归也匹配相同内容。

VHS complex high-boost 路径现在会在互不重叠的阶段复用两块 worker 自有的全长
analytic FFT buffer，不再为每次 analytic signal 构造分配频谱副本和 inverse 输出。
FFT plan、float64 运算、表达式顺序、padding 和返回结果所有权均未改变。在同一份私有
本地 40 MHz NTSC `BETAMAX_HIFI` 样本上，匹配的 80-frame `gc-verbose` trace
将采样托管分配从 35.1777 GiB 降至 28.1943 GiB（减少 6.9834 GiB，即
19.85%），`Complex[]` 分配从 17,135.251 MiB 降至 9,974.767 MiB（减少
41.79%），Gen2 回收从 108 次降至 88 次。六组 40-frame 配对中候选五组胜出，
配对吞吐中位数提高 1.67%，平均提高 1.75%。四组交错的 160-frame
`current --threads 20` 配对中候选胜出三组，配对吞吐中位数提高 3.06%，平均提高
2.73%，平衡合计提高 2.71%；合计 CPU 时间减少 2.16%，峰值工作集中位数从
1.491 GiB 降至 1.457 GiB。两组反向顺序的 400-frame 配对均由候选胜出，分别
提高 1.96% 和 1.86%；平衡合计吞吐提高 1.91%，合计 CPU 时间减少 3.19%，峰值
工作集中位数从 1.529 GiB 降至 1.445 GiB。所有 A/B 门禁的亮度、色度、JSON、
stdout、归一化 stderr、时间戳归一化日志及全部有序 `fileLoc` 都一致。候选
`current` 输出在 `--threads 0`、`1`、默认 5 和 `20` 下各重复两次仍完全相同，
另一个 160-frame `v0.4.0` 回归也匹配相同内容。

RF deemphasis 现在会把最终的逐样本减法直接写入解码器自有的 video 数组，而公开 helper
仍返回独立数组。VHS RF high-band scaling 也会在旧样本不再使用后复用滤波器输出。
数据类型、FFT/滤波工作、逐样本表达式顺序和公开所有权均未改变。在同一份私有本地
40 MHz NTSC `BETAMAX_HIFI` 样本上，匹配的 80-frame `gc-verbose` trace 将采样
托管分配从 28.183423 GiB 降至 26.445196 GiB（减少 1.738227 GiB，即
6.17%），`Double[]` 分配从 14,999.178 MiB 降至 13,209.475 MiB（减少
11.93%），Gen2 回收从 86 次降至 66 次。四组 40-frame 配对噪声较大，候选胜出
两组，配对吞吐中位数和配平合计分别为 -1.49% 与 -3.82%，因此不宣称短运行收益。
四组 160-frame 配对也各胜两组，中位数和配平合计吞吐分别为 +0.15% 与 +0.82%，
合计 CPU 时间增加 0.27%。两组反向顺序的 400-frame 配对分别为 -0.77% 和
+1.89%，配平合计吞吐提高 0.54%，合计 CPU 时间减少 0.32%。采样峰值工作集没有
改善，因此不宣称常驻内存下降。所有 A/B 门禁的亮度、色度、JSON、stdout、归一化
stderr、时间戳归一化日志和全部有序 `fileLoc` 均一致。候选 `current` 输出在
`--threads 0`、`1`、默认 5 和 `20` 下各重复两次仍完全相同；另一个 160-frame
`v0.4.0` 回归也匹配相同内容。

复杂 VHS high-boost 路径现在会在较早阶段完成后，将未 boost 的 analytic 实部和
filtered-real 中间结果写入三块已有的 worker 自有 workspace 数组。它仍使用相同的
out-of-place `PocketFftComplex.Inverse(input, output)` 实现；数据类型、FFT 运算、
表达式顺序、返回 block 的所有权和 workspace pool 上限均未改变。在同一份私有本地
40 MHz NTSC `BETAMAX_HIFI` 样本上，匹配的 80-frame `gc-verbose` trace 将采样
托管分配从 26.446234 GiB 降至 22.918228 GiB（减少 3.528006 GiB，即
13.34%），`Double[]` 分配减少 1,791.025 MiB（13.56%），`Complex[]` 分配减少
1,793.958 MiB（17.98%），Gen2 回收从 82 次降至 80 次。一组 40-frame 冒烟配对
中基线快 9.16%，因此不宣称短运行收益。四组交错的 160-frame 配对中候选胜出三组，
配对吞吐中位数提高 2.44%，配平合计提高 2.43%；合计 CPU 时间减少 0.27%，峰值
工作集中位数从 1.429 GiB 降至 1.303 GiB。两组反向顺序的 400-frame 配对均由候选
胜出，分别提高 1.98% 和 1.55%；配平合计吞吐提高 1.77%，合计 CPU 时间减少
0.22%，峰值工作集中位数从 1.423 GiB 降至 1.350 GiB。一组候选先运行的
1,000-frame 配对在墙钟上基本持平但略慢 0.32%，候选 CPU 时间减少 0.31%，峰值
工作集从 1.437 GiB 降至 1.381 GiB。候选四个 250-frame 区间分别耗时
28.44/26.40/25.83/26.22 秒，没有随进度持续变慢或内存增长。所有 A/B 门禁的亮度、
色度、JSON、stdout、归一化 stderr、时间戳归一化日志和全部有序 `fileLoc` 均一致。
候选 `current` 输出在 `--threads 0`、`1`、默认 5 和 `20` 下各重复两次仍完全相同；
另一个 160-frame `v0.4.0` 回归也匹配相同内容。

VHS real-FFT 子去加重现在会在旧值生命周期结束后，把高频频谱、逆变换后的高频部分
和解析幅度写入三块 worker 私有 workspace 数组。公开 helper 仍返回独立数组，并
继续使用相同的 PocketFFT 变换、SOS 滤波器、数据类型和逐样本表达式顺序。配对的
80-frame `gc-verbose` trace 将采样托管分配从 22.934976 GiB 降至
20.311490 GiB（减少 2.623486 GiB，即 11.44%），`Double[]` 从
11,420.375 MiB 降至 9,629.972 MiB（减少 15.68%），`Complex[]` 从
8,179.967 MiB 降至 7,285.327 MiB（减少 10.94%）。Gen2 回收从 79 次变为
81 次，因此不宣称 GC 次数改善。

四组交错的 160-frame `current --threads 20` 配对噪声较大（-4.44% 到
+7.97%）：配对吞吐中位数为 +0.02%，配平合计吞吐为 +0.92%，合计 CPU 时间高
0.12%，峰值工作集中位数从 1.201 GiB 降至 1.122 GiB。四组 400-frame 配对的
配对中位数为 -0.78%，配平合计为 -1.08%，CPU 基本持平但高 0.03%，峰值工作集
中位数从 1.414 GiB 降至 1.134 GiB。一组候选先运行的 1,000-frame `current`
配对将墙钟吞吐提高 0.78%、CPU 时间减少 0.91%，峰值工作集从 1.318 GiB 降至
1.127 GiB。候选四个 250-frame 区间为 20.53/18.39/17.78/17.77 秒，采样工作集
为 0.597/0.761/0.621/0.788 GiB，没有随进度持续变慢或增长。

短的 160-frame v0.4.0 配对对运行顺序敏感，因此不宣称短运行收益。两组顺序相反的
1,000-frame v0.4.0 配对都由候选胜出，分别提高 4.28% 和 9.78%；配平吞吐提高
7.03%，合计 CPU 时间减少 2.90%，候选峰值工作集为 1.14-1.34 GiB，而基线为
1.75-1.78 GiB。全部 A/B 门禁的亮度、色度、JSON、stdout、归一化 stderr/日志
和全部有序 `fileLoc` 均一致。最终五路径矩阵也保持 Exact v0.4.0 与 Python
`--threads 0` 完全一致，并证明四种 .NET profile/backend 组合在默认、1、5、
10 和 20 workers 下各自确定。

线性 TBC plan 准备现在租用三块逐行 MAD scratch，复用中位数 scratch，并把修正
后的因子直接写入池化的 level-adjust 缓冲。导数、中位数/MAD、阈值、平滑、位置、
转换、16-tap sinc 和所有权语义均未改变。200 次、每次 273 行的 plan 分配探针从
2,240,768 字节降至 30,400 字节（下降 98.64%）。以已发布 v1.3.3 为基线的三组
交错并反转顺序的 160 帧 Exact v0.4.0 `--threads 20` A/B 配对，将墙钟中位数从
12.084 秒降至 11.766 秒（下降 2.63%，吞吐提高 2.71%），平均 CPU 时间从
102.385 秒降至 100.432 秒（下降 1.91%）；峰值内存噪声不足以宣称内存下降。
亮度、色度、JSON、stdout、归一化 stderr/日志和全部 320 个有序 `fileLoc`
完全一致；另行执行的 40 帧 `--threads 0`、默认及 `--threads 20` 门禁也完全
一致，并保持跨线程确定性。

current 模式的 VHS 多网格支持计数现在只计算每个无序脉冲对一次，并同时递增两端
计数，不再分别测试两个对称的有序脉冲对。脉冲位置顺序、容差比较、整数计数、
候选选择、浮点阶段和检测器状态顺序均未改变。以已发布 v1.3.4 为基线，五组交错
并反转顺序的 160 帧 Exact current `--threads 20` 配对将墙钟中位数从 15.012 秒
降至 14.755 秒（下降 1.71%），配平合计吞吐提高 1.06%；候选在五组中胜出四组。
合计 CPU 时间增加 0.63%，因此不宣称 CPU 时间下降。匹配的 80 帧采样 trace 将
`VhsSyncDetector.Detect` 的 inclusive 时间从 2,493 ms 降至 2,346 ms
（下降 5.89%）；这用于确认热点变化，不作为第二项端到端收益。全部 A/B 的亮度、
色度、JSON、stdout、归一化 stderr/日志和所有有序 `fileLoc` 均一致。另行执行的
current 与 v0.4.0 `--threads 0`、默认及 `--threads 20` 门禁也保持确定且完全
一致；v0.4.0 串行结果在所有输出面上同样匹配 Python oracle。

current 模式的 Super-Gaussian 色度末级滤波器现在保留一份可复用的实例内 FFT
workspace。并发调用者会得到彼此独立的 workspace，调用结束后最多只保留一份。
反射 padding、float32 转换点、DUCC/PocketFFT packet 顺序、mask 算术、逆变换
归一化和输出所有权均未改变。52 项聚焦 FFT/滤波器 xUnit v3 测试全部通过，其中
包括脏缓冲复用和并发调用门禁。

在同一个私有本地样本上，匹配的 80-frame runtime-counter 运行将采样托管分配从
20.241 GiB 降至 17.580 GiB，Gen2 回收从 75 次降至 73 次；采样峰值工作集没有
稳定改善，因此不宣称常驻内存下降。五组交错 160-frame 配对属于短运行噪声，且
略偏向基线，因此不宣称短运行加速。两组顺序相反的 400-frame 配对均由候选胜出，
分别提高 2.82% 和 3.00%；配平合计吞吐提高 3.00%，合计 CPU 时间减少 1.66%。
400-frame counter 序列随进度上下波动，没有持续增长。全部 A/B 的亮度、色度、
JSON、stdout、归一化 stderr/日志和每个有序 `fileLoc` 均一致。另行执行的
`current` 与 `v0.4.0` `--threads 0`、默认 5 和 `--threads 20` 门禁在七个输出面
上全部匹配；Exact v0.4.0 也匹配 Python 串行 oracle。

混合基数 float32 PocketFFT Plan 现在会保留一块线程本地 value workspace 和
一块 scratch workspace，仅在遇到更大的 Plan 时增长。变换输出仍由调用方持有；
输入转换、因子分解、packet 顺序、逐样本算术、逆变换归一化和复制边界均未改变。
生产长度 239,580 点的 xUnit v3 探针将预热后的单次分配从 11,594,232 字节降至
3,878,568 字节（下降 66.55%），同时保持输出 SHA-256 完全一致。

相对已发布的 v1.3.6，六组交错并反转顺序的 160 帧 Exact `current`
`--threads 20` 配对将墙钟中位数从 15.009 秒降至 14.553 秒（下降 3.04%，
吞吐提高 3.13%），CPU 时间中位数从 110.820 秒降至 107.227 秒（下降 3.24%）。
匹配的 400 帧 runtime-counter 运行将采样托管分配从 91.712 GiB 降至
85.902 GiB（下降 6.34%），GC pause 从 1.066 秒降至 0.760 秒，Gen0 回收从
765 次降至 306 次，Gen2 回收从 327 次降至 313 次。保留 worker 本地缓冲使采样
工作集中位数从 674 MiB 升至 742 MiB，因此不宣称常驻内存下降；候选首个三分之
一区间的中位数为 757 MiB，最后三分之一区间为 699 MiB，没有随进度持续增长。
启动后的四个连续 100 帧区间分别为 8.350、7.628、7.495 和 7.599 秒。

每次 160 帧 A/B 的亮度、色度、JSON、stdout、归一化 stderr/日志和全部有序
`fileLoc` 均一致。400 帧配对的亮度、色度、JSON、归一化日志和全部 800 个有序
`fileLoc` 也一致。另行执行的 Exact `current` 与 v0.4.0 `--threads 0`、默认
5 和 `--threads 20` 门禁在七个输出面上全部匹配，并保持确定性。

Betamax FSC 陷波现在会在旧内容已失效后直接处理解码器持有的 video 数组；公共
helper 仍返回独立数组。陷波设计、padding 选择、池化奇延拓缓冲、正反向 IIR
算术、反转顺序和最终复制均未改变。相对已发布的 v1.3.7，候选在六组反转顺序并
交错执行的 160 帧 Exact `current --threads 20` 配对中赢了五组。墙钟中位数从
14.667 秒降至 14.495 秒（下降 1.17%，吞吐提高 1.19%），CPU 时间中位数从
107.227 秒降至 106.398 秒（下降 0.77%），平衡后的总吞吐提高 1.02%。

匹配的 80 帧 `gc-verbose` trace 将采样托管分配从 18.245 GiB 降至
17.388 GiB（下降 4.70%），采样 `Double[]` 分配从 9.690 GiB 降至
8.820 GiB（下降 8.98%），Gen2 回收从 73 次降至 64 次。匹配的 400 帧
runtime-counter 运行将总分配从 84.082 GiB 降至 79.278 GiB（下降 5.71%），
Gen2 回收从 325 次降至 294 次。基线/候选墙钟分别为 33.179/33.382 秒，工作集
中位数为 647.4/649.1 MiB；候选还出现过一次 1.392 GiB 的瞬时采样，因此不根据
该配对宣称长跑加速或常驻内存下降。候选四个 100 帧区间（含启动）为
10.365/7.632/7.594/7.638 秒，没有随进度变慢或增长。

每次 160 帧 A/B 的亮度、色度、JSON、stdout、归一化 stderr/日志和全部 320 个
有序 `fileLoc` 均一致；400 帧输出的亮度、色度、JSON、归一化日志和全部 800 个
有序 `fileLoc` 也一致。另有 12 次 Exact 门禁覆盖 `current` 与 v0.4.0 的
`--threads 0`、默认 5 和 `--threads 20`，七个输出面全部匹配且保持跨线程确定性。
重新测量的 60 次 Exact/IPP 首页矩阵运行也全部通过已记录的兼容参考。

VHS real-FFT sub-deemphasis 的解析阶段现在会在旧内容生命周期结束后，复用两块
worker 自有的全长复数缓冲区。新增的预分配 DUCC 实数到全频谱重载保留相同的输入
打包、Plan/packetized 变换选择、根乘法、共轭镜像、负零处理、Hilbert mask、逆变换、
数据类型和逐样本幅度表达式；公开 helper 仍返回独立数组。聚焦 xUnit v3 测试同时
覆盖 1,024 点 Plan 与 32,768 点 packetized 分支、无效或重叠缓冲区、SciPy 位级
hash 和预热后分配。

相对已发布的 v1.3.8，匹配的 80-frame `gc-verbose` trace 将采样托管分配从
17.388 GiB 降至 13.900 GiB（下降 20.06%），采样 `Complex[]` 分配从
7.122 GiB 降至 3.622 GiB（下降 49.14%），Gen2 回收从 64 次降至 57 次
（下降 10.94%）。六组反转顺序并交错执行的 160-frame Exact `current
--threads 20` 配对，基线/候选墙钟中位数为 13.523/13.654 秒；平衡后的总墙钟和
CPU 时间仅变化 +0.14% 与 +0.08%。候选赢得六组中的四组，因此不宣称存在可重复的
吞吐提升。

两组顺序相反的 400-frame runtime-counter 配对将总分配从 161.302 GiB 降至
125.900 GiB（下降 21.95%），Gen2 回收从 656 次降至 487 次（下降 25.76%）。
候选合计墙钟高 1.52%，因此也不宣称长跑加速。其中一次候选出现 1,381 MiB 的瞬时
工作集采样，反序复测没有重现，候选峰值为 731 MiB。另一组 1,000-frame 候选运行
在 73.267 秒内完成全部 2,000 fields，工作集采样中位数为 648 MiB、最大值为
1,032 MiB；首/末三分之一区间中位数为 664/642 MiB。包含启动的首个 100-frame
区间为 9.247 秒，之后九个区间稳定在 7.038 至 7.152 秒。这证明内存有界且没有
随进度减速，但不用于宣称常驻内存下降。

全部 A/B 的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和所有有序
`fileLoc` 都一致。另有 12 次 Exact 门禁覆盖 v0.4.0 与 `current` 的
`--threads 0`、默认 5 和 `--threads 20`；七个输出面全部匹配基线并保持跨线程
确定。重新测量的 60 次 Exact/IPP 矩阵运行也全部通过已记录的兼容参考。

后续 VHS complex-RF 过滤频谱工作区优化会把完整过滤频谱保存在现有的有上限
worker 工作区中，并原地执行可选的 RF MTF 乘法。它最多移除每 block 两个
`Complex[]` 输出，同时保持复数乘法表达式与回退、全复数 FFT/Hilbert 生命周期、
系数、数据类型和有序输出状态不变。通用与特殊值原地测试覆盖
0、1、2、3 和 32,769 点；预热后的 PAL RF block 实测分配 2,098,184 字节，
并以 2,400,000 字节为新门禁上限。

相对正式版 v0.4.0-1.3.9，匹配的 80-frame `gc-verbose` trace 将采样托管分配从
13.900 GiB 降至 10.415 GiB（下降 25.1%），采样 `Complex[]` 分配从
3.622 GiB 降至 135 MiB（下降 96.4%），Gen2 回收从 57 次降至 44 次
（下降 22.8%）。六组反序 160-frame 配对的七个兼容面全部匹配，基线/候选墙钟
中位数为 14.069/14.167 秒，CPU 中位数变化为 -0.44%，因此本轮仍按吞吐中性处理。

两组顺序相反的 400-frame runtime-counter 配对把合计分配从 127.255 GiB 降至
93.795 GiB（下降 26.29%），Gen2 回收从 496 次降至 261 次（下降 47.38%）。
带 counters 的合计墙钟高 3.57%，所以不宣称长跑加速。候选最高工作集采样为
1.23 GiB；反序运行的首/末三分之一区间中位数为 905/908 MiB。另一组
1,000-frame 候选运行在亮度、色度、原始 JSON、归一化日志和全部 2,000 个有序
`fileLoc` 上匹配上一正式版检查点，同时把分配从 160.525 GiB 降至
119.650 GiB（下降 25.46%），Gen2 从 628 次降至 353 次（下降 43.79%）。
其首/末三分之一区间工作集中位数为 747/782 MiB，最大值为 1,198 MiB，启动后的
九个 100-frame 区间稳定在 7.239 至 7.493 秒。工作区因此保持有界且没有随进度
减速；较低 GC 压力会带来更高的周期性常驻内存采样，所以这里不宣称常驻内存下降。

下一轮 Exact 优化会池化复用 double 精度 SOS 的 padded odd-extension 工作区。
使用前会完整初始化有效范围；padding、double 精度运算、section/sample 顺序、
前后向顺序和独立精确长度结果都保持不变。临时数组在 `finally` 中归还，
无 padding 路径仍保留原先的自有副本。现有 section-major 位级一致测试还要求
预热后的 4,096-sample 调用分配少于 40,000 字节。

相对正式版 v0.4.0-1.4.0，匹配的 Exact `current --threads 20` 80-frame
`gc-verbose` trace 把采样托管分配从 10.415 GiB 降至 8.659 GiB
（下降 16.9%），采样 `Double[]` 从 8.837 GiB 降至 7.083 GiB
（下降 19.8%），Gen2 从 44 次降至 26 次；原先 1.054 GiB 的
`OddExtension` 分配入口已经消失。六组反序 160-frame 配对在亮度、色度、
原始 JSON、stdout、归一化 stderr/日志和全部有序 `fileLoc` 上一致；
基线/候选墙钟中位数 13.682/13.602 秒按吞吐中性处理。另有 12 次门禁覆盖
v0.4.0 与 `current` 的 `--threads 0`、默认 5 和 `--threads 20`。

另一组 1,000-frame 候选运行在亮度、色度、原始 JSON、归一化 stderr/日志
和全部 2,000 个有序 `fileLoc` 上匹配正式版检查点。总分配从 119.650 GiB
降至 98.679 GiB（下降 17.5%），GC pause 从 1.124 秒降至 1.029 秒，
Gen2 从 353 次降至 319 次。首/末三分之一区间工作集中位数为 680/727 MiB；
中途 1,420 MiB 的瞬时峰值随后回落到 900 MiB 以下。启动后的九个
100-frame 区间稳定在 6.800 至 6.989 秒。这证明内存有界且没有渐进减速，
不代表常驻内存下降或稳定吞吐提升。

后续 Exact 优化为 double SOS 前后向滤波新增了仅内部使用的 destination 形式，
公开 API 仍返回独立自有结果。在 VHS RF high-boost 路径中，worker 自有的
`RawEnvelope` 已完成包络输入用途，并且要到稍后的 demod 阶段才会再次使用；
因此 SOS 结果和表达式不变的 float32 包络缩放会先写入该 buffer，再送入原有 FFT。
padding、double 运算、section/sample 顺序、反转顺序、FFT 输入和输出所有权均不变，
也没有新增保留数组。destination 路径与 section-major 参考逐 bit 一致，预热后的
4,096-sample 调用以低于 4,096 字节为分配门禁。

相对 main `a184450`，匹配的 Exact `current --threads 20` 80-frame
`gc-verbose` trace 把采样托管分配从 8.667 GiB 降至 7.797 GiB
（下降 10.0%），采样 `Double[]` 从 7.091 GiB 降至 6.221 GiB
（下降 12.3%），Gen2 从 36 次降至 33 次；约 0.9 GiB 的 high-boost SOS
结果分配链已经消失。六组反序 160-frame 配对的七个兼容面全部一致；
基线/候选墙钟中位数 13.297/13.375 秒、CPU 中位数 101.750/101.273 秒按
吞吐中性处理。另有 12 次门禁覆盖 v0.4.0 与 `current` 的 `--threads 0`、
默认 5 和 `--threads 20`。

匹配的 1,000-frame counters 运行在亮度、色度、原始 JSON、归一化
stderr/日志和全部 2,000 个有序 `fileLoc` 上也完全一致。总分配从
98.021 GiB 降至 88.428 GiB（下降 9.8%）；GC pause 为 0.994/0.998 秒，
Gen2 为 289/286 次。基线/候选墙钟为 72.129/71.352 秒，但单组顺序运行不足以
证明加速。候选首/末三分之一区间工作集中位数为 676/874 MiB，末段
1,484 MiB 峰值受回收时机影响，因此不宣称常驻内存下降。启动后的九个
100-frame 区间保持在 6.787 至 7.035 秒，证明内存有界且没有渐进减速。

最新一轮 Exact 优化在不改变数值语义的前提下再复用一个 worker 本地 buffer。
sub-deemphasis 先把高通结果保存在 `Real`、解析幅度保存在 `Imaginary`，FFT 临时量
继续使用现有 complex 工作区。demod 输入转换成 `demodSpectrum` 后，旧的
`RawEnvelope`/紧凑 demod 内容已经失效，因此不再分配整块 `Double[]`，而是通过
现有 destination API 把 double 精度幅度 SOS 结果写入 `RawEnvelope`。非工作区的
公开 API、padding 选择、section/sample 与反转顺序、SOS 后表达式和返回值所有权
均保持不变。新增 xUnit v3 预热分配测试覆盖该生命周期和确定性输出。

相对 main `583d062`，匹配的 Exact `current --threads 20` 80-frame
`gc-verbose` trace 把采样托管分配从 7.797 GiB 降至 6.926 GiB
（下降 11.2%），采样 `Double[]` 从 6.221 GiB 降至 5.342 GiB
（下降 14.1%），Gen2 从 33 次降至 29 次；sub-deemphasis SOS 结果分配入口
已经消失。六组反序 160-frame 配对在亮度、色度、原始 JSON、stdout、归一化
stderr/日志和全部有序 `fileLoc` 上一致；基线/候选墙钟中位数为
13.845/13.404 秒，CPU 中位数为 103.258/100.133 秒，但后面的长跑没有复现
稳定吞吐提升。另有 12 次门禁覆盖 v0.4.0 与 `current` 的 `--threads 0`、
默认 5 和 `--threads 20`。

两组相反顺序的 1,000-frame counters 配对也在亮度、色度、原始 JSON、
归一化 stderr/日志和全部 2,000 个有序 `fileLoc` 上一致。分配下降
11.87-12.12%，GC pause 下降 1.28-7.44%，Gen2 下降 21.50-24.35%。
候选墙钟分别高 0.13% 和 1.35%，所以本轮按吞吐中性处理。候选首/末三分之一
工作集中位数分别为 679/773 MiB 和 804/659 MiB，峰值为 1,517/1,516 MiB；
采样常驻内存没有改善。合并观察的启动后 100-frame 区间保持在
6.924 至 7.195 秒，两次运行都没有渐进增长，因此这里只证明内存有界，
不宣称常驻内存下降。

随后一轮 Exact PocketFFT 优化移除了每次 complex transform 末尾的一次整块
buffer 复制。混合基数 plan 现在返回最后一次 radix pass 实际写入的 worker 本地
value buffer，现有的逐样本 `Complex` 转换会立即使用它。radix 选择、packet
顺序、算术表达式、归一化顺序、数据类型和线程本地所有权均保持不变。新增确定性的
32,768 点奇数 pass xUnit 用例，将正向和逆向 bit hash 分别锁定为
`950264D00BFBB9E577539DD1CD8BAE660B3EA9EAC82DD131794CAA108341061B`
和
`3CC982F0D601FD7B484FECAF26FC912F0DDF77593B378E1E45ED9B9EBB1EF5B5`。

12 次真实门禁覆盖 v0.4.0 与 `current` 的 1、默认 5 和 20 workers；六组交错
160 帧配对也在亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序
`fileLoc` 上一致。CPU trace 中原来归属于末尾复制的 374.725 ms `Memmove`
入口已经消失。两组相反顺序的 1000 帧 counters 配对合计把进程 CPU 时间从
1,122.171 秒降至 1,111.078 秒（下降 0.99%），合计墙钟则基本不变，为
151.782/151.650 秒。采样分配也基本不变，为 7.437/7.420 GiB，且没有出现新的
分配类型。因此本轮作为 CPU 和内存带宽优化保留，并按吞吐中性处理。

下一轮 Exact PocketFFT 优化只改变 radix-8 零频 butterfly 的整数索引。
`Pass8FirstIndex` 现在接收调用方一次算好的输入/输出 base 和 stride，再通过加法
遍历八个位置，不再为每次读写重复计算 `InputIndex` 和 `OutputIndex`。`i > 0`
的带 twiddle 循环、全部浮点表达式、butterfly 与旋转顺序、归一化、数据类型和
buffer 所有权均保持不变。现有 64 点与 32,768 点正向/逆向 bit-hash 测试覆盖
偶数和奇数 pass 的混合基数 plan。

八组反序独立进程微基准各执行 2,000 次预分配的 32,768 点变换，候选八组全部
更快；基线/候选中位数为 1,445.939/1,296.320 ms（下降 10.35%），checksum
一致且计时开销均为 40 bytes。12 次真实门禁覆盖 v0.4.0 与 `current` 的 1、
默认 5 和 20 workers。六组反序 160 帧配对在亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和全部有序 `fileLoc` 上一致；墙钟中位数为
15.613/15.586 秒，CPU 中位数从 107.594 降至 103.797 秒（下降 3.53%）。
CPU trace 在 `Execute` 与 `Pass8` 之间发生归因迁移，因此采用稳定的汇总值：
混合基数 Plan self-time 从 22.338 降至 20.553 秒（下降 8.0%），double 精度
PocketFFT 总 self-time 下降 5.0%。

两组相反顺序的 1000 帧 counters 配对也在亮度、色度、原始 JSON、归一化
stderr/日志和全部 2,000 个有序 `fileLoc` 上一致。合计进程 CPU 时间从
1,056.06 降至 1,017.89 秒（下降 3.61%），合计墙钟从 138.962 降至
138.308 秒（下降 0.47%）。采样分配在 154.186/153.769 GiB 间基本不变；
GC 和常驻内存采样随回收时机波动，因此不宣称分配或常驻内存下降。候选两种
顺序下启动后的 100 帧区间都保持在 6.607 至 6.794 秒，没有渐进增长。本轮
作为可重复的 CPU 优化保留，并按整条流水线吞吐中性处理。

随后一轮 Exact 分配优化使用两个扁平 span 保存 float32 SOS 初始状态。最多
32 个 sections 时，稳态与缩放状态 span 由栈支持；更大的少见滤波器仍使用有界
堆回退。反向 pass 会覆写并复用缩放 span，不再分配第二个缩放矩阵。SOS 系数、
float32 转换点、稳态表达式、缩放运算、sample-major section 顺序、反转顺序和
输出所有权均保持不变。现有 1、2、4 和通用 section 数的 bit-hash 测试仍精确
一致，热 in-place 分配门槛从 4,096 收紧到 512 bytes。

八组反序独立进程微基准各执行 10,000 次预分配的 4,096-sample 双 section
滤波，候选有六组更快；基线/候选中位数为 238.658/234.193 ms（下降 1.87%），
分配从 2,400,040 降至 720,040 bytes，即每次约从 240 降至 72 bytes。12 次
真实门禁覆盖 v0.4.0 与 `current` 的 1、默认 5 和 20 workers。六组反序
160 帧配对在亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序
`fileLoc` 上一致；墙钟中位数为 13.134/13.257 秒，CPU 中位数为
98.500/100.969 秒，因此不宣称整条流水线加速。

在匹配的 80 帧分配 trace 中，原有 182 个 `System.Single[,]` 采样事件、
合计 18.511 MiB 已经消失。其他大数组占主导，因此总采样分配在
6.918/6.920 GiB 间保持中性，Gen2 启动次数为 27/28。两组相反顺序的 1000 帧
counters 配对也在全部适用的产物/日志表面和 2,000 个有序 `fileLoc` 上一致。
合计 counter 分配从 155.200 降至 154.364 GiB（下降 0.54%）；Gen0/Gen2
回收从 1,515/492 变为 1,491/486，GC pause 从 1.857 降至 1.777 秒。合计 CPU
时间基本不变，为 1,078.188/1,077.734 秒。合计墙钟从 145.978 变为
144.539 秒，但短配对没有确认稳定吞吐提升。候选两种顺序下启动后的 100 帧区间
都保持在 6.877 至 7.121 秒。工作集采样随回收时机波动，因此不宣称常驻内存
下降。本轮作为有界小对象和 GC 优化保留，并按整条流水线吞吐中性处理。

下一轮 Exact 分配优化把 float32 SOS 系数直接转换到目标 span。最多 32 个
sections 时，系数 span 由栈支持；更大的少见滤波器保留原有堆分配作为有界回退。
六次系数转换、稳态表达式、缩放运算、sample-major section 顺序、反转顺序、
输出所有权和滤波器对象生命周期均不变。聚焦测试覆盖原有 1、2、4 和通用
section 数的 bit hash，并新增 33-section 回退路径；热 in-place 分配门槛从
512 收紧到 64 bytes。

八组反序独立进程微基准各执行 10,000 次预分配的 4,096-sample 双 section
滤波。基线/候选分配为 720,040/40 bytes，即每次约 72/0 bytes；中位数为
231.419/231.810 ms，且只有两组候选更快，因此耗时按中性处理。12 次真实门禁
覆盖 v0.4.0 与 `current` 的 1、默认 5 和 20 workers。六组交错 160 帧配对
在亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序 `fileLoc`
上保持一致；基线/候选墙钟中位数为 13.390/13.410 秒，CPU 中位数为
101.609/101.477 秒。

匹配的 40 帧/80 fields 分配 trace 中，基线 25 个合计 2.538 MiB 的
`FloatSosSection[]` 采样事件在候选中消失。总采样分配从 3.723 变为
3.714 GiB，Gen0/Gen1/Gen2 启动次数同为 30/1/18，但其他大数组主导该采样。
两组相反顺序的 1000 帧 counters 配对也在全部适用的产物/日志表面和
2,000 个有序 `fileLoc` 上一致，合计墙钟为 145.840/145.455 秒。
counter 报告的分配为 154.112/154.379 GiB，其波动远大于被消除的小数组，
因此不宣称整条流水线分配、常驻内存或速度提升。候选启动后的 100 帧区间保持
在 6.905 至 7.159 秒，没有渐进减速。本轮作为有界小对象消除保留，并按整条
流水线吞吐中性处理。

下一轮 Exact PocketFFT 优化把每个 mixed-radix packet 的变换结果写回现有
worker-local `Complex32` packet span。plan 仍把输入复制到 thread-static
`Value[]` workspace，执行同一个 `Execute`，再把结果写回 packet。root、twiddle、
算术、packet 顺序、归一化、数据类型和所有权均不变。现有 SciPy 夹具、
串行/并行及 owned-output hash 继续精确一致，热态大型多阶段 FFT 的分配门槛
从 4 MiB 收紧到 64 KiB。

八组反序独立进程微基准各以 20 workers 执行 200 次 239,580 点 FFT。基线/候选
分配中位数为 776,701,680/5,062,408 bytes，下降 99.35%，输出 hash 一致。
墙钟中位数为 649.18/631.10 ms，但双方各胜四组，因此隔离耗时按中性处理。
12 次真实门禁覆盖 v0.4.0/current 的 1、默认 5 和 20 workers。六组交错
160 帧配对在亮度、色度、原始 JSON、stdout、归一化 stderr/日志及全部有序
`fileLoc` 上一致。短配对墙钟中位数为 14.03/13.66 秒，双方各胜三组；CPU
中位数为 102.97/103.95 秒，因此短配对耗时也按中性处理。

匹配的 40 帧/80 fields 分配 trace 中，采样总分配从 3.706 降至 3.366 GiB，
事件数从 15,543 降至 12,026，Gen0 启动次数从 30 降至 6。采样
`Complex32[]` 从 3,559 个事件共 364.328 MiB 降至三个事件共 2.747 MiB；
基线中 `Plan.Transform` caller 的 1,606 个事件共 163.263 MiB 已经消失。
Gen1 为 1/1，Gen2 为 14/17；由于回收时机不同，不宣称 Gen2 改善。该 trace
在全部输出、JSON、有序 `fileLoc` 及归一化日志表面也保持一致。

两组相反顺序的 1000 帧配对把合计墙钟从 144.526 降至 136.988 秒，
下降 5.22%，吞吐为 1.055x；counter 分配从 154.553 降至 140.373 GiB
（下降 9.17%），GC pause 从 1.688 降至 0.920 秒（下降 45.49%），Gen0
回收从 1,483 次降至 304 次（下降 79.5%）。全部产物/日志表面及 2,000 个
有序 `fileLoc` 均精确一致。候选启动后的 100 帧区间保持在 6.500 至
6.860 秒，采样工作集保持有界，也没有渐进减速。不宣称 Gen2 时序或常驻内存
下降。本轮作为分配/GC 和稳定长跑吞吐改进保留。上方五路径 overview 已用
60 次 .NET 运行刷新，全部运行都通过同一兼容门禁。

下一轮 Exact `current` 色度分配优化保留 NTSC burst deemphasis 返回的独占
`double[]`，并把该缓冲直接交给 `current` 相位补偿。原路径只以只读 span 暴露
同一数组，随后在原地上变频前完整复制一次场数据；被删除的操作因此只是所有权
复制。滤波、float32 转换点、相位算术、样本顺序和调用者输入均保持不变。
PAL、v0.4.0、禁用相位校正和缺少场奇偶信息的路径继续保持原行为。新增的生产
尺寸 xUnit v3 分配门禁只允许两份场级 `double[]` 输出加最终 `ushort[]`；
旧实现的第三份场复制会明确超过该上限。

本地 Release 解决方案以零警告、零错误构建，1,118 项测试全部通过。最终
GitHub Actions 同样发现 1,118 项测试：1,117 项通过，一项需要可选 AC3 依赖
的测试跳过，失败为零。12 次真实门禁覆盖 v0.4.0/current 的 1、默认 5 和
20 workers。六组空闲交错 160 帧配对在亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和全部有序 `fileLoc` 上保持一致；基线/候选墙钟中位数为
13.513/13.224 秒，CPU 中位数为 103.375/101.617 秒。候选在六组中赢四组，
但短跑耗时不作为整链提速结论。

两组空闲、相反顺序的 1000 帧 counter 配对也在全部产物/日志表面和 2,000 个
有序 `fileLoc` 上保持一致。counter 合计分配从 140.055 降至 132.532 GiB，
减少 7.523 GiB（5.37%）。合计墙钟为 142.323/142.893 秒，GC pause 为
1.100/1.116 秒，均按中性处理；采样工作集保持有界。候选启动后的每 100 帧
区间稳定在 6.794 至 6.981 秒，没有渐进减速。本轮作为确定性的整场分配消除
保留，并归类为整链吞吐中性，因此五路径 overview 继续使用上一份有效的空闲
60-run 矩阵。

随后一轮 Exact/current 优化把 1H 或 2H 色度 comb 直接应用到解码器独占的
整场缓冲。公共 `ApplyNtscComb` 和 `ApplyPalComb` API 仍会复制调用者输入；
内部路径只在 `ArrayPool<double>` 中保留一行 NTSC 或两行 PAL 延迟数据，以便
正向覆盖整场时仍能读取原始延迟行。float32 转换点以及 PAL/NTSC 的减法顺序
均不改变。新增逐位 xUnit v3 测试覆盖两个制式和两种精度模式；生产尺寸分配
门禁现在只允许一份场级 `double[]` 加最终 `ushort[]`，旧 comb 的额外整场
输出会超过该上限。

本地 Release 解决方案以零警告、零错误构建，1,119 项测试全部通过。12 次真实
门禁覆盖 v0.4.0/current 的 1、默认 5 和 20 workers，并在基线/候选以及各线程
之间匹配亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序
`fileLoc`。六组交错 160 帧 current 配对也全部精确一致；基线/候选墙钟中位数
为 13.299/13.318 秒，CPU 中位数为 101.664/103.000 秒，候选赢两组，因此短跑
耗时按中性处理。

两组相反顺序的 1000 帧 current counter 配对在四次运行中都匹配全部检查的
产物/日志表面和 2,000 个有序 `fileLoc`。counter 合计分配从 132.089 降至
125.320 GiB，减少 6.769 GiB（5.12%）；合计墙钟从 142.414 降至
140.016 秒，下降 1.68%、吞吐为 1.017x；GC pause 从 1.067 降至
1.000 秒。候选启动后的每 100 帧区间稳定在 6.68 至 6.89 秒。最大采样工作集
为 1,481.6 MiB，基线为 1,467.4 MiB，因此不宣称常驻内存下降，但两者均保持
有界且没有渐进减速。刷新后的五路径 overview 使用 60 次交错 .NET 运行，
全部 60 次均通过既有兼容参考。

最新一轮 Exact 场重采样分配优化增加了 destination-buffer 形式，但不改变
16-tap sinc 表达式、float32 转换点、样本顺序或重采样计划。有状态的 VHS CLI
顺序解码器持有一块精确长度的亮度 workspace 和一块独立色度 workspace，因为
有界色度任务可能与亮度渲染重叠。公共 `Decode()` 和保留结果的 `DecodeFields()`
仍分配并返回独立的 `ChromaBurstSamples`；只有 CLI 内部非保留顺序结果省略它。
直接 UInt16 路径仍不分配 double 场，公共重采样 API 继续遵守独立输出契约。
每个角色只保留一块缓冲，形状变化时替换，因此保留内存有界且不会随解码长度增长。

Release 解决方案以零警告、零错误构建，全部 1,120 项 xUnit v3 测试通过。
六组真实 profile/thread 门禁覆盖 Exact v0.4.0 和 `current` 的
`--threads 0`、默认 5 与 `--threads 20`。候选在亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和全部有序 `fileLoc` 上匹配基线；连续公共
`Decode()` 与保留结果的 `DecodeFields()` 也保留不同的色度 burst 数组。刷新后的
五路径矩阵对四种
Exact/IPP profile 组合分别以默认、1、5、10、20 workers 各运行三次，
全部 60 次都匹配既有兼容参考。

两组相反顺序的 Exact-current/20-worker 1000 帧配对把 counter 合计分配从
126.226 降至 110.873 GiB（12.16%），GC pause 从 1.015 降至 0.885 秒
（12.83%），墙钟从 141.015 降至 140.405 秒（减少 0.43%，吞吐 1.004x）。
两组相反顺序的 current/默认 500 帧配对把分配从 62.638 降至 55.606 GiB
（11.23%），GC pause 减少 11.91%，墙钟减少 1.05%。对应的
v0.4.0/默认配对分别减少分配 10.80%、GC pause 22.65%、墙钟 0.88%；
v0.4.0/20-worker 1000 帧配对减少分配 10.40%、墙钟 2.11%。

候选单独运行的 v0.4.0/20-worker 3000 帧长跑耗时 164.593 秒。四个工作集
四分位中位数为 793.94、799.89、747.98 和 772.25 MiB；峰值为
1,400.8 MiB，最后一个样本为 957.3 MiB。最初与最后十个稳定的 100 帧区间
中位数分别为 5.492 和 5.440 秒。这支持保留内存有界且没有渐进减速；
不把由回收时机造成的峰值描述为常驻内存下降。

下一轮 Exact complex-demodulation workspace 优化把紧凑路径中不会逃逸的原始 FM
结果写入 worker 的定长 `RawEnvelope`，并把可选 diff-demod repair 结果写入此时
已经无用的 `Real` 缓冲。保留的 `DemodRaw` 和 analytic 诊断仍拥有独立数组。
数据类型、atan 近似、逐样本表达式、SIMD lane 顺序、FFT 行为、修复顺序、pool
上限以及串行状态/输出提交都没有改变。两项聚焦 xUnit v3 测试用独立重建的分配式
oracle 校验 destination-buffer repair，并在多次重新租用 workspace 后逐位检查保留
数组。完整 Release 套件全部 1,122 项测试通过。

六组短真实 profile/thread 门禁覆盖 Exact v0.4.0 与 `current` 的
`--threads 0`、默认 5 和 `--threads 20`。八次 current/20-worker 500 帧、
四次 current/20-worker 1000 帧，以及 v0.4.0/20-worker、current/default、
v0.4.0/default 各四次 500 帧运行，都在亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和全部有序 `fileLoc` 上匹配基线。刷新后的五路径矩阵也完成
60/60 次兼容运行，20 个单元格各有三次结果。由同一生产代码构建的自包含验证版
`decode.exe` SHA-256 为
`333D051E361FE425EA893EE819129BB1CFC9249CF77E29746C94252F263D19D0`；
它与被测的 `98ADB0...7A1` 可执行文件之间进行的 100 帧严格门禁，在全部七项
artifact/日志表面和有序 `fileLoc` 上一致。

四组相反顺序的 current/20-worker 500 帧配对把中位墙钟从 37.905 变为
38.002 秒（+0.26%），中位 CPU 则从 294.055 降至 288.711 秒（-1.82%）。
更长的 v0.4.0/20-worker、current/default 和 v0.4.0/default 配对中位数分别为
30.834/31.169、67.850/67.632 和 59.756/59.871 秒。墙钟变化范围为
-0.32% 到 +1.10%，因此本轮按吞吐中性而不是加速处理。

两组相反顺序的 current/20-worker 1000 帧 counters 配对把分配从 111.461
降至 88.022 GiB（减少 21.03%），GC pause 从 0.994 降至 0.791 秒
（减少 20.43%）。带采样器的墙钟从 147.734 变为 150.428 秒（+1.82%），
最大采样工作集为 1,472.19/1,507.75 MiB，因此不宣称常驻内存或墙钟改善。
候选单独运行的 current/20-worker 3000 帧长跑耗时 209.767 秒，分配
133.2 GiB，GC pause 1.146 秒。前/中/后 1000 帧总耗时为
72.00/69.11/68.50 秒；四段工作集中位数为
721.87/1,304.73/601.61/864.18 MiB，峰值 1,462.11 MiB。工作集没有单调
增长，最后一段反而更快，支持内存有界且没有渐进减速。

最新一轮 Exact NTSC 色度所有权优化把内部无需保留的 sequence-resampling
缓冲直接交给 burst deemphasis。公共 decode API 和保留诊断路径仍会复制输入并返回
独立数组；只有明确由内部独占的缓冲才会原地执行 deemphasis 及后续 phase/comb
阶段。数据类型、乘法表达式、循环顺序、phase/comb 顺序和有序 field 提交均未改变。

候选 commit `0270f101aa21d2f2a3c5679365eb4a4e9655d77c` 构建出的自包含
`decode.exe` SHA-256 为
`2626A0F82B89D7F4025F41600C034048E61F89F399B08746071968B6E3E619B5`；
被测基线可执行文件为
`FFCB821C0E46885B7735A9ADCA1AA1ACD6454DC43C84ED671EC7B2EB31DA261C`。
Release 构建零警告、零错误，1,126 项标准 xUnit v3 测试全部通过。Exact v0.4.0
和 `current` 均通过 `--threads 0`、省略参数/默认 5、`--threads 20` 的严格门禁；
跨线程的亮度、色度、原始 JSON、stdout、归一化 stderr/日志和全部有序
`fileLoc` 完全一致。首页刷新后的五路径矩阵也在 60 次候选运行中全部匹配兼容性
参考结果。

同条件 100 帧 allocation trace 把 sampled allocation 总量从
4,994,031,752 降至 4,611,843,896 bytes（减少 7.65%），其中 sampled
`Double[]` 从 4,061,498,384 降至 3,679,431,952 bytes（减少 9.41%）。
基线 trace 在两个 burst-deemphasis 调用位置记录了 202 次完整 field
`double[]` 分配，每次约 1.9 MiB；候选 trace 中这两处均已消失。100 帧输出
本身包含 200 个 fields。

六组相反顺序的 current/20-worker 160 帧配对把中位墙钟从 13.398 变为
13.451 秒（+0.40%），CPU 时间从 103.133 降至 101.398 秒（-1.68%），因此
短跑吞吐按中性处理。对应的 v0.4.0 配对把墙钟从 10.672 降至 10.563 秒
（改善 1.02%，1.010x），CPU 时间从 97.453 降至 95.141 秒（改善 2.37%）。
两个 profile 各两组相反顺序的 1000 帧配对均完全一致且未中断：`current`
从 72.151 改善到 70.557 秒（2.21%，1.023x），CPU 时间基本中性；
v0.4.0 从 55.700 改善到 55.200 秒（0.90%，1.009x），CPU 时间减少
2.00%。本轮主要因为显著减少分配而保留，并带来小幅长跑吞吐收益。首页刷新后的
矩阵包含 60 次新候选运行；Python 列沿用已有固定样本 oracle 实测。

最新一轮 Exact PocketFFT cache 优化消除了 cold key 的重复 plan 构建。
`ConcurrentDictionary.GetOrAdd` 在多个 worker 同时遇到缺失 key 时，可能多次调用
昂贵的 value factory，尽管最终只发布一个值。四个 PocketFFT 实现现在共用
single-creation cache：已有值仍走并发快速路径，cold miss 通过彼此独立的
per-key gate 协调，因此不同长度仍可并行构建；同 key factory 重入会被拒绝，
factory 异常不会被缓存，后续可以重试。cache key、最终保留的 plan 数量、
FFT 数据类型、系数、运算顺序和 thread-local scratch 均未改变。

同条件 100 帧 allocation trace 中，complex plan 构建从 30 次、
9,746,000 sampled bytes 降至 1 次、458,672 bytes；real plan 构建从 30 次、
3,031,704 sampled bytes 降至 1 次、131,120 bytes。共消除 12,187,912 bytes
（12.19 MB）重复 sampled 构建，总 sampled allocation 从 4,611,843,896
降至 4,598,751,544 bytes。float-real 的两次 plan 构建对应两个真实长度，
因此保持不变。

候选通过标准 Release 构建和全部 1,130 项 xUnit v3 测试，包括并发 factory、
异常后重试、mixed-radix、workspace 和 FFT 聚焦测试。12 次严格 main/candidate
运行覆盖 Exact v0.4.0 与 `current` 的 `--threads 0`、省略参数/默认 5 workers
及 `--threads 20`；每个 profile 内的亮度、色度、原始 JSON、stdout、归一化
stderr/日志和有序 `fileLoc` 均一致。刷新后的 60 次 Exact/IPP-fast、
v0.4.0/`current`、默认/1/5/10/20-worker 矩阵运行也全部匹配各自的
backend/profile 参考。本轮以当前 main 二进制作为逐字节 oracle，没有重新运行
Python；main 已有的 Python v0.4.0 `g4315520 --threads 0` 直接证据仍作为传递的
上游参考。

5 组交错顺序的 100 帧 Exact `current`/20-worker 配对把解码时间中位数从
9.12 降至 8.58 秒（减少 5.9%）。运行间仍有可见波动，平均值从 9.150
降至 8.756 秒（减少 4.3%），因此按小幅冷启动和端到端收益处理。另一次候选
1000 帧运行在 69.862 秒内完成全部 2000 fields，并匹配当前 main 的亮度、
色度、原始 JSON、归一化 stderr/日志及有序 `fileLoc`。采样工作集峰值
1,479.6 MiB，首段/末段三分位中位数为 659.9/593.2 MiB，支持内存有界且没有
渐进增长。

### RF 流式输出缓冲复用

当前 Exact 候选让 VHS 流式解码器管理四个 block-sized 输出的所有权：解调视频、
RF 包络、低通视频和 float32 色度。块仍在缓存中或仍参与当前 span 拼装时，
始终独占这些数组；两种用途都结束后，缓冲组才可归还并发池。公开
`DecodePreparedBlock` 的结果仍独立分配。worker 失败、预取取消、缓存失效、
替换、淘汰、输入流切换和释放都会归还符合条件的缓冲；若本次并行拼装仍需要
被淘汰块，则延迟到复制结束后再归还。串行拼装中，若低编号块在满缓存内淘汰
自身，也同样延迟归还。延迟诊断回调抛异常时会先归还已接管的块；in-flight
预取取消测试还会阻塞后续输入读取，并验证所有已完成输出均被回收。空闲池最多
保留 48 组，对应 decoded
cache 的最大配置容量：16 个基础条目加最多 32 个预取额度条目。活动的已解码块、
预取块和当前 span 的 lease 不计入这个保留数，因此活动缓冲总数可以暂时超过
48。DSP 类型、系数、表达式、运算顺序、padding 和 field 提交顺序均未改变。

同一个 100 帧 Exact `current`/20-worker trace 中，总 sampled allocation 从
4,598,751,544 降至 566,944,304 bytes，共减少 4,031,807,240 bytes，
即 87.67%。最终 trace 在初始并发阶段创建 60 组输出，此后稳定复用；保留子集
始终不超过 48 组。对应的 1000 帧 counter 运行将累计分配从 40.641 降至
3.844 GiB。本优化减少的是 GC 压力，而不是改变解码器数值路径。

10 组相反顺序的 100 帧 Exact `current`/20-worker 配对把解码时间中位数从
8.72 降至 8.58 秒（减少 1.61%），平均值从 8.710 降至 8.617 秒
（减少 1.07%）；墙钟中位数减少 1.72%。运行间仍有可见波动，因此吞吐收益
明确归类为小幅，主要结果是分配量下降。

复审后的候选在本机通过零警告 Release 构建和全部 1,169 项 xUnit v3 测试。
GitHub Actions 命令要求至少发现 1,169 项测试；干净 runner 缺少外部 AC3 工具时，
可以跳过可选的 LD AC3 参考管线测试。12 次严格 main/candidate
运行覆盖 Exact v0.4.0 与 `current` 的 `--threads 0`、默认 5
workers 和 `--threads 20`；亮度、色度、原始 JSON、stdout、归一化
stderr/日志及有序 `fileLoc` 全部一致。刷新后的 60 次 Exact/IPP-fast、
v0.4.0/`current`、默认/1/5/10/20-worker 矩阵运行也全部匹配各自的
profile/backend 参考。

最终 1000 帧 Exact `current`/20-worker 运行在 69.475 秒内完成 2000 fields，
并匹配当前 main 的产物、归一化诊断和有序 `fileLoc`。工作集峰值为
711.6 MiB，首段/末段三分位中位数为 627.5/703.7 MiB，因此有界内存门禁通过，
没有渐进式无界增长。与上一轮相同，当前 main 是直接 A/B oracle，其已验证的
Python v0.4.0 `g4315520 --threads 0` 证据继续作为传递的上游参考。

### 保留的 Exact 热点专用优化

下一轮保留的 Exact 候选由四项独立门禁的改动组成。PocketFFT radix-8 内核把正向/
反向选择移出热点循环；VHS 色度 UInt16 转换使用 AVX2/SSE4.1，同时保持 `+32767`、
有限值检查、饱和、截断和标量尾部规则；`current` burst fitter 使用固定的 16-lane
AVX/FMA dot-product 形状，并保持已验证标量版本的 lane 表达式和 reduction tree；
`current` sync 分位数复用 partition，通过确定性的 16+16 radix 筛选缩小 32-bit
sortable prefix，再进入原有最终 Quickselect。signed zero、infinity 和 NaN 仍走原始
顺序路径。每个 workspace 的 worker-local histogram 固定约 768 KiB。跨 field 状态、
输出顺序、数据类型和数值运算顺序均未移动。

这些性能提交在原生硬件、禁用 AVX2、禁用全部硬件 intrinsic 三种环境下都通过
1,169 项 xUnit v3 测试。12 次原生和 12 次标量严格 profile/thread 运行覆盖 Exact
v0.4.0 与 `current` 的 `--threads 0`、默认 5 和 `--threads 20`；亮度、色度、原始
JSON、stdout、归一化 stderr/日志及有序 `fileLoc` 全部一致，并包含 84 项原生/标量
交叉比较。最终复审源码也通过零警告 Release 构建和全部 1,169 项测试。

相对 release `v0.4.0-1.4.2`，6 组平衡顺序的 100 帧 Exact
`current`/20-worker 配对把墙钟中位数从 9.637 降至 8.627 秒（缩短 10.48%，
吞吐提高 11.71%），候选 6 次全胜。4 组单线程配对把中位数从 50.377 降至
37.300 秒（缩短 25.96%，吞吐提高 35.06%），候选 4 次全胜。所有比较的产物和
诊断表面都完全一致。

两组相反顺序的 1000 帧配对各自完成 2000 fields，并匹配亮度、色度、原始 JSON、
归一化日志和全部有序 `fileLoc`。平均墙钟从 72.405 降至 62.752 秒（缩短 13.33%，
吞吐提高 15.38%）。平均累计分配从 3.799 变为 3.806 GiB（+0.18%），GC pause
基本中性，候选工作集保持低于 706 MiB。两种运行顺序中，候选后 5 个 100 帧区间
都快于前 5 个，因此有界内存门禁没有发现渐进减速。

最终六路径表使用从 `d526ef5` 构建的可执行文件
`7F3434744E2120282C9888CF66AF730A184A103465561DE5A2B3F63B0022202F`。
最终 60 次运行全部匹配完整 profile/backend 参考。Python 列沿用同一固定主机的
实测。v0.4.0 的严格对照是 `g4315520 --threads 0`，这份快照中 `current` 的参考
版本是已合并的 Python PR341。

### Double PocketFFT packet buffer 复用

double-precision DUCC packet 路径现在按 worker thread 复用第一遍和第二遍
`Complex[]` packet。每块 buffer 只增长到该 worker 请求过的最大 packet，并在每次
调用中切成精确活动长度。gather、transform、twiddle、scatter、归一化、数据类型和
运算顺序均未改变；decoder 或 field 状态也没有跨 worker 边界。

基于最新 main 的候选通过零警告 Release 构建，以及原生硬件和禁用 AVX2 环境下的
全部 1,224 项 xUnit v3 测试。12 次私有本地 PAL VHS RF 运行覆盖 Exact v0.4.0 与
`current` 的 `--threads 0`、默认和 `--threads 20`；baseline、candidate 和各 worker
数量的亮度、色度、原始 JSON、stdout、归一化 stderr/日志及有序 `fileLoc` 全部一致。

两组相反顺序的 1000 帧 Exact `current`/20-worker 配对让每个 build 共完成 4000
fields，所有比较表面都一致。合并累计分配下降 0.18%，GC pause 下降 7.94%；合并墙钟
从 156.090 变为 156.173 秒（+0.05%），因此吞吐明确归类为中性。候选工作集保持在
834 MiB 以下，前半和后半的每 100 帧中位数都在 7.07 到 7.09 秒之间，没有渐进减速、
OOM 或无界增长。

### 有界 libsndfile RF 输入复用

紧凑 streaming pipeline 现在为 packed LDS 和直接 raw-FLAC loader 提供同一个内部
可复用输入所有权协议。libsndfile 最多保留 48 个精确长度为 32768 samples 的
`double[]` block，约 12 MiB；这足以覆盖一个 PAL field 的并行 block batch 和
prefetch，同时不会接收超长数组。每个原生 PCM16 sample 仍使用完全相同的
`output[i] = samples[i]` 赋值进行转换。fallback 输出在进入池之前会复制到 loader
自有存储；公开读取和诊断读取仍返回独立数组。

最初候选也在串行 decode 中复用 libsndfile block；四组默认 worker 配对显示约 6%
回归，因此该路径已被否决。保留实现只在并行 block decode 和 prefetch 中启用
libsndfile 复用。加入保护后，四组默认 worker 配对方向混合，中位墙钟从 61.43 变为
61.61 秒（+0.29%），归类为中性。packed LDS 保留原有的串行复用策略。

在同一个私有本地 PAL VHS RF 样本上，完全相同参数的 100 帧 allocation trace 从
3,561,003,024 降到 986,114,768 sampled bytes（72.31%）；亮度、色度、原始 JSON、
归一化日志和有序 `fileLoc` 一致。两组相反顺序的 1000 帧
`current`/Exact/20-worker 配对随后让每个 build 完成 4000 fields，所有比较表面都
一致。合并分配从 43.96 降到 16.63 GiB（62.18%），GC pause 从 0.380 降到
0.253 秒（33.46%），Gen2 collection 从 151 降到 40。合并墙钟从 155.74 变为
155.31 秒（0.28%），因此吞吐仍归类为中性。候选工作集保持在 772 MiB 以下，
稳定阶段每 100 帧约 7.0 秒，没有渐进减速、OOM 或无界增长。

12 组 baseline/candidate 门禁覆盖 Exact v0.4.0 和 `current` 的显式
`--threads 0`、省略参数的默认线程和 `--threads 20`。亮度、色度、原始 JSON、
stdout、归一化 stderr/日志及有序 `fileLoc` 与修改前 build 和各 worker 数基准全部
一致。

### 确定性并行 current VHS 同步分位数

Exact `current` VHS 检测器现在会在 field 至少包含 524,288 samples 时，使用最多
4 个 worker-local slab 并行扫描高位和中位 radix histogram；归并始终按固定 worker
顺序执行。异常值回退、最终按源顺序收集 prefix、Quickselect、浮点表达式和全部跨
field 状态仍保持原样并串行执行。每个同时活动或被保留的并行 workspace 最多新增约
2 MiB，复用前会清零；产品并发数仍受现有 field-worker 调度限制。较小 field 和单
worker 仍走原串行路径。

3 项新聚焦测试覆盖脏 workspace 在单桶/双桶场景间连续复用时的逐位一致结果、worker
边界上的异常值、活动长度之外被忽略的有毒尾部值，以及预热后的调用线程分配。零警告
Release build 和全部 1,234 项 xUnit v3 测试在原生硬件、禁用 AVX2、禁用全部硬件
Intrinsics 三种环境下通过；每套测试摘要都另存于本地日志。12 次真实 RF 门禁
覆盖 Exact v0.4.0 与 `current` 的显式 `--threads 0`、省略参数的默认线程和
`--threads 20`；亮度、色度、原始 JSON、stdout、归一化 stderr/日志、有序
`fileLoc` 和跨线程确定性均与修改前 build 一致。

在同一份私有本地 PAL VHS RF 样本上，单 worker 短门禁和 4 组 160 帧默认 5 worker
配对为吞吐中性。4 组 10 worker 配对中候选胜出 3 组，墙钟中位数从 20.029 降至
19.766 秒（缩短 1.31%）。6 组 20 worker 配对全部由候选胜出，中位数从 18.622
降至 17.739 秒（缩短 4.74%，吞吐提高 4.97%）。采样 trace 显示原串行 selector
工作已拆分到两个 worker-local histogram loop，最终筛选仍保持串行。

两组相反顺序的 1000 帧/2000 field 配对中，亮度、色度、原始 JSON、归一化
stderr/日志和全部有序 `fileLoc` 一致，平均墙钟从 78.559 降至 76.495 秒（缩短
2.63%，吞吐提高 2.70%）；另行执行的线程门禁还匹配 stdout 和跨线程确定性。合并
采样分配从 16.570 变为 16.661 GiB，GC pause 从 0.247 变为 0.259 秒，因此不宣称
分配或 GC 改善。候选每秒一次工作集采样的最高值为 779.98 MiB，Gen2 collection
从 42 变为 40；两次运行均完成，没有渐进采样增长或 OOM。

### 复用解码器拥有的 PAL 色度上变频缓冲区

最新的 Exact `current` PAL 路径直接在解码器拥有的重采样色度 field 上执行
heterodyne 乘法。公开只读 API 仍分配独立输出。内部路径在第一次写入前会验证 phase
table 长度，并证明归一化后的 NumPy 风格行区间互不重叠，且要么有序、要么只包含
一次合法的尾部到头部回绕；不支持的序列会在修改输入前回退。乘法、
`(double)(float)` 转换点、行顺序、空洞清零、后续 filter、comb、gain 和跨 field
状态均保持不变。

新增的 xUnit v3 聚焦测试对有序区间、空洞和真实 PAL 单次回绕布局逐个比较
`double` 位模式；重复区间还验证回退不会修改输入。production-size 的完整 PAL
解码与复制路径一致，并在预热且由调用方提供 UInt16 输出时分配少于 256 KiB。
零警告 Release build 和全部 1,236 项测试在原生硬件、禁用 AVX2、禁用全部硬件
Intrinsic 三种环境下通过。

在同一份私有本地 PAL VHS RF 样本上，一组匹配的 80 帧 allocation trace 把 sampled
object bytes 从 872,958,736 降到 415,617,272（减少 52.39%），sampled allocation
amount 从 2,065,610,264 降到 1,606,599,696（减少 22.22%）。基线中的
235,891,312-byte `UpconvertChroma` 和 221,894,168-byte field-copy 分配栈消失。
6 组平衡顺序的 80 帧 Exact `current`/20-worker 配对中候选 4 胜 2 负，平均墙钟从
11.942 变为 11.776 秒（缩短 1.39%），因此短跑吞吐归类为近似中性。

一组匹配的 1000 帧/2000 field counters 配对把托管分配从 8.254 降到 3.009 GiB
（减少 63.54%），GC pause 从 0.134 降到 0.113 秒（减少 15.63%），Gen2 回收从
20 次降到 2 次，最大采样工作集从 773.29 降到 439.86 MiB（减少 43.12%）。候选
首末四分之一区间的工作集中位数为 405.84/406.51 MiB，没有渐进增长或 OOM。墙钟
从 74.130 降到 73.217 秒（缩短 1.23%，吞吐提高 1.25%），这仍然只是范围明确的
单组观测。亮度、色度、原始 JSON、归一化 stderr/日志及全部 2000 个有序 `fileLoc`
一致。另行执行的 12 次门禁覆盖 Exact v0.4.0/current 的显式零线程、默认省略参数和
20 workers，并匹配 stdout 与跨线程确定性。

### 有界并行的 current burst 前缀分析

`current` 色度相位阶段现在会把无状态依赖的行前缀按固定连续区间分给最多 4 个
worker。最后 16 行的轨道旋转检查、相位序列组装、color-killer 汇总、全部归约和所有
跨 field 状态转换仍由解码线程按输入顺序执行。worker 异常时会丢弃预计算前缀并重跑
原串行路径，从而保持此前的异常与恢复行为。v0.4.0 和单 worker 解码继续走串行路径。

早期 20 路原型虽然提高了短运行 CPU 占用，却让 40 帧墙钟回退，因此被淘汰。4 路与
8 路直接进行 10 组配对后吞吐持平，最终保留 4 路内部上限，让 `--threads 20` 下的
RF 与 FFT 工作仍有运行空间。6 组交错的 160 帧 Exact `current`/20-worker 配对全部
由候选胜出；墙钟中位数从 11.94 降至 10.68 秒（缩短 10.6%），有效核心中位数从
6.11 增至 6.69，进程 CPU 时间中位数还从 72.98 降至 71.43 秒。

两次正反顺序的 1000 帧/2000 field Exact `current`/20-worker 对比把墙钟从
64.36/65.15 降至 56.31/56.05 秒，缩短 12.5-14.0%。亮度、色度、原始 JSON、
stdout、归一化 stderr/日志和全部有序 `fileLoc` 在基线、候选、显式零线程/默认/20
worker 门禁及刷新的 Exact/IPP-fast 矩阵中一致。最终矩阵的 default、5、10、20
worker 在每个 current 后端也都只产生一套确定性 hash。全部 1,244 项 xUnit v3/
Microsoft.Testing.Platform 测试通过。

这里不宣称分配改善：基线采样分配为 2.079/2.085 GiB，候选为 2.125/2.237 GiB。
候选最大工作集采样为 393.8/515.0 MiB，但首末三分之一区间的中位数分别保持在
386.4/390.1 和 490.0/493.6 MiB。两次长跑都没有渐进增长或 OOM；额外的并行结果与
调度开销按 field 保持有界。

### 有界并行的 current ACC 分段

`current` 自动色度增益现在把相互独立、单调递增的色度分段切成固定连续区间，最多由
八个 worker 处理。原始增益构造、离群限制、平滑、最终噪声 FMA 归约、平均幅度、跨
field 状态与输出提交仍按输入顺序执行。只有每个 sync-tip 窗口完全位于自身分段内，
且 scratch 不超过 4,096 个样本时才启用并行；异常或重叠输入、v0.4.0 及单 worker
调用继续走串行路径。原有公开 CLR 方法签名保持不变。worker 异常会被捕获，并按输入
分区顺序重新抛出。每个 worker 独占的 float/double 中位数 scratch 会在修改输出前
租用，并在所有退出路径归还。

六组交错的 160 帧 Exact `current`/20-worker 对比把墙钟中位数从 11.15 秒降至
10.47 秒（缩短 6.1%），有效核心数中位数从 6.67 增至 7.58。另一个 1,000 帧/
2,000 field 对比把 55.851 秒降至 53.003 秒（缩短 5.1%）；亮度、色度、原始 JSON、
stdout、适用的归一化 stderr/日志及全部有序 `fileLoc` 均一致。候选累计分配为
1.918 GiB，首末三分之一区间的工作集中位数为 382.9/383.0 MiB，最大值为
386.7 MiB，没有渐进增长或 OOM。

cap-8 审计当时的 `current` 矩阵覆盖 Exact 与 IPP-fast 的默认、1、5、10、20 worker，
每个单元格交错运行六次，共 60 次 Release 运行。所有兼容性 hash set 都只有一个值。零警告的
Release build 与全部 1,262 项 xUnit v3/Microsoft.Testing.Platform 测试通过。

### 有界的 current Super-Gaussian FFT 并行化

`current` Super-Gaussian 色度末级滤波器中原有的 PocketFFT 独立 packet 阶段，
现在会在请求 worker 数允许时使用最多 12 个内部 worker。packet 分解、padding、mask、
算术、变换顺序、输出顺序和串行路径均未改变。滤波器仍保留一份有界的实例内
workspace；并发调用使用彼此隔离的临时 workspace。

十二组匹配的 cap-4/cap-8 短测合并中位数从 14.67 降至 14.29 秒（缩短 2.57%），
有效核心数中位数从 6.50 增至 6.88。两次正反顺序的 1,000 帧/2,000 field 对比，
合并中位数从 54.345 降至 52.408 秒（缩短 3.56%）。亮度、色度、原始 JSON、
stdout、归一化 stderr/日志及全部有序 `fileLoc` 均一致。两次候选运行首末三分之一区间
的工作集中位数分别为 428.6/433.1 MiB 和 382.4/382.7 MiB，最大值为 435.9 与
386.5 MiB，没有渐进增长或 OOM。

早期针对旧流水线的 cap-12 实验曾被淘汰。在之后的有界流水线与输出缓冲改动完成后，
使用最新 HEAD 重新进行 cap-8/cap-12 审计，最终保留 cap 12：6 组交错 160 帧配对中
候选赢了 5 组，墙钟中位数从 14.43 降至 13.88 秒（缩短 3.8%），进程 CPU 时间中位数
也从 109.33 降至 103.95 秒；峰值工作集中位数基本不变，为 787.95 与 787.69 MiB。
每次运行的亮度、色度、原始 JSON、stdout、归一化 stderr/日志及有序 `fileLoc` 都一致。
刷新的 30 次 `current` 矩阵中，每个单元格的每项兼容性表面也都只产生一个 hash。

### Decoder-local current burst-probe 缓冲

`current` 色度相位分析现在从 4 个 decoder-local、无锁槽位复用精确长度的 padded-burst
数组。4 槽上限与现有 burst-probe worker 上限一致。每次使用前都会覆盖全部有效样本，
之后仍执行相同的 SOS 滤波和拟合；算术、滤波顺序、worker 数、跨 field 状态及异常顺序
均未改变。所有退出路径都会归还缓冲，最多只保留 4 个数组。

一组 80 帧 Exact `current --threads 20` 基线/候选短筛的墙钟基本持平，为
9.393/9.371 秒；进程 CPU 时间从 74.406 降至 67.922 秒，峰值工作集从 435.1 降至
430.5 MiB。这一组只作为 CPU/分配证据，不作为吞吐提升声明，因此上面的完整性能矩阵
保持不变。亮度 TBC、色度 TBC、原始 JSON、stdout、归一化 stderr/日志及
零线程/默认/20 worker 确定性全部一致。

### 值类型分类同步脉冲

`ClassifiedSyncPulse` 现在是不可变 record struct。脉冲种类、几何位置、顺序标志、
列表顺序和所有下游数值表达式均保持不变；脉冲分类与 VBlank 细化不再为每个接受的
脉冲分配单独的托管对象。新增的 xUnit v3 测试锁定值类型契约和保存的字段值。

一组匹配的 80 帧 Exact `current --threads 20` 基线/候选短筛把墙钟从 10.309 降至
10.003 秒（快 2.97%）。进程 CPU 时间从 69.453 增至 70.797 秒（增加 1.93%），
峰值工作集基本不变，为 435.3/435.0 MiB。亮度 TBC、色度 TBC、原始 JSON、stdout、
归一化 stderr/日志和全部有序 `fileLoc` 均一致。这一单组数据只作为近期优化证据，
不替代上面的完整矩阵中位数。

### 高 worker VHS 逆变换并行阶段

当 Exact VHS `current` 请求超过现有 12-worker 外层预取上限时，解码器仍按原顺序串行
准备 NumPy 兼容 analytic 频谱，随后让其复数逆 FFT 与彼此独立的实数逆 FFT 重叠执行。
两项操作读取不同的源频谱，并写入不同的 worker-local 目标。默认、1 到 12 worker、
v0.4.0、非 VHS、`--gnrc` 和 `ipp-fast` 路径继续使用串行阶段。实现没有增加样本长度
级别的缓冲，外层 block 并发仍受 12 限制，同时保留串行路径中实数逆变换异常优先的
行为；如果任务同步调度失败，则回退到原串行顺序。

同一份私有本地 PAL VHS 夹具上，一组固定 200 帧 Exact `current --threads 20` 配对
比较了 main `eec3658` 与分支候选：

| 指标 | main `eec3658` | 分支候选 | 变化 |
| --- | ---: | ---: | ---: |
| 墙钟时间 | 11.945 s | 11.480 s | 缩短 3.89% / 吞吐 1.041x |
| 进程 CPU 时间 | 95.359 s | 90.828 s | 降低 4.75% |
| 有效核心数 | 7.98 | 7.91 | 基本不变 |

退出状态、field 数、亮度 TBC SHA-256、色度 TBC SHA-256、原始 JSON SHA-256、
stdout SHA-256、归一化 stderr、归一化日志和全部有序 `fileLoc` 均一致。测量脚本没有
返回可用的峰值工作集，因此本次审计不声明实测内存数字。这组 200 帧数据与重复运行的
40 帧矩阵范围不同，二者分开保留。

### 复用 float32 FFT 根表

`PocketFftReal32.Plan` 现在会保留不可变的单位根表，供因子构造及每次复数化的
正向/逆向重组复用。`PocketFftComplex32` 则按 root length 共享不可变的
`SinCos2PiByN` 表，覆盖大型多阶段变换和带根表的 packet plan。该缓存使用 32 项
FIFO 上限；淘汰只移除缓存引用，正在运行的变换仍会安全持有其不可变表。scratch
数组、变换状态、数据类型、运算顺序和 float 转换点均未改变，root key 也与原有
plan 维度一致。

匹配的最终 200 帧 Exact `current --threads 20` trace 将 sampled allocation amount
从 579,283,536 降至 541,701,824 bytes（减少 6.49%），sampled object bytes 从
391,712,736 降至 373,960,808（减少 4.53%）。最终 bounded-cache 候选与 main
`ced6afb` 的三对 1000 帧比较结果有涨有跌，因此按吞吐中性处理：只有 1/3 对更快，
main/候选墙钟中位数为 44.924/44.985 秒（候选增加 0.14%，吞吐 0.999x），CPU 时间
中位数为 332.672/333.734 秒（增加 0.32%）。峰值工作集的中位数为 391.9/396.5 MiB；
其中一次候选采样达到 614.3 MiB，因此不根据这些短进程采样声明内存下降。每次运行的
九项兼容面均一致；最终 60 次性能矩阵和 12 次确定性矩阵也全部通过。聚焦的 16 KiB
单元测试阈值只测量热态调用线程的分配；上面的进程级分配结论来自匹配 trace，
不来自这些单元测试。

### 托管精确 VHS 阈值扫描 AVX

current VHS 的第二遍标量精确阈值扫描现在使用 ordered non-signaling 比较，在每个 AVX
步骤中分类四组相邻 double。falling/rising mask 仍按递增的标量索引顺序提交；未修改的
有效网格判断继续保持候选顺序、取模表达式、阈值和提前退出。标量尾部及无 AVX 回退
继续使用原表达式，没有引入 FMA、reduction 重排、新 worker 或常驻样本缓冲区。

聚焦的标量/AVX oracle 覆盖八种长度，并增加一组固定的 vector/tail 用例，包含
quiet/signaling NaN、无穷值、有符号零及精确 crossing 索引。34 项 detector 用例在
普通硬件上全部通过；禁用全部硬件 intrinsic 时 33 项通过，AVX-only 用例明确跳过。
在匹配的 400 帧
IPP-fast trace 中，`VhsSyncDetector.DetectFiltered` 的 sampled CPU 从 1263.307 降至
1173.588 ms（减少 7.1%）。四组正反顺序的 400 帧配对，基线/候选墙钟中位数为
16.98/16.47 秒；保守的配对差值收益为 1.3%，因此不把更大的未配对差距当作因果收益。

两组正反顺序的 1000 帧 IPP-fast `current --threads 20` 配对将墙钟中位数从 36.341
降至 35.822 秒（缩短 1.43%，吞吐 1.0145x），进程 CPU 时间中位数从 222.078 降至
220.789 秒（减少 0.58%），有效核心数中位数从 6.11 变为 6.16。四次 2000-field
运行的亮度、色度、原始 JSON、stdout、归一化 stderr/日志及全部有序 `fileLoc` 均一致；
没有渐进内存增长或 OOM，但两组配对不足以声明内存下降。刷新的 30 次 current 矩阵
在每个后端和 worker 设置下，也都只产生一套上述七项兼容面 hash。

### 直接返回 Complex32 最终 workspace

float32 混合基 packet 计划会在两块 worker-local `Value[]` 数组之间交替执行各 radix
pass。最后一遍落在 scratch 时，`Execute` 现在直接返回该数组，不再先把完整结果复制回
输入 workspace，再执行原样不变的 `Complex32` 写回。输入装载、factor/packet 顺序、
root、twiddle、每个算术表达式、float32 转换点、输出所有权和 thread-static workspace
边界均未改变。一份 1000 帧 CPU trace 把 6432 个采样归因于被移除的
`Plan.Execute` memmove，约占全部采样的 1.0%。

53 项混合基 xUnit v3 用例在普通模式和禁用全部硬件 intrinsic 时均通过，覆盖 SciPy
夹具 hash、奇偶 radix 数、串行/并行 transform、owned buffer、可重复的热态 workspace
和 239580 点 field transform。八组正反顺序、每次 200 个 transform 的微基准只产生一套
输出 hash，但调度噪声较大，因此判为吞吐中性，不用于端到端收益声明。

四组交错的 160 帧 Exact `current --threads 20` 配对在亮度、色度、原始 JSON、stdout、
归一化 stderr/日志和全部有序 `fileLoc` 上一致；基线和候选各赢两组，候选墙钟中位数
缩短 1.93%，CPU 中位数减少 12.85%。最终判定使用两组正反顺序的 1000 帧配对，候选
两组均获胜。合计墙钟从 79.767 降到 78.634 秒（缩短 1.42%，吞吐 1.0144x），合计
进程 CPU 时间从 650.047 降到 629.078 秒（减少 3.23%）。候选峰值工作集为
387.8-393.7 MiB，main 为 391.8-395.3 MiB，未见渐进增长或 OOM；这是内存有界证据，
不声明常驻内存下降。

24 次短门禁覆盖 Exact/IPP-fast、v0.4.0/`current` 的显式零、默认 5 和 20 workers；
全部基线/候选以及跨线程产物和日志面均一致。刷新的 30 次 current 矩阵按三种重排顺序
覆盖默认、1、5、10、20 workers，每个后端只产生一套确定性 hash。未改变的 Python 和
.NET v0.4.0 列继续沿用此前同主机测量；该检查点上方两个 current 列使用当时候选的
单文件可执行文件。

### AVX2 Hilbert 实数频谱缩放

VHS/LD 解析信号准备阶段会让每个 double 精度复数频谱值乘以一个实数 Hilbert 乘数。
新的托管 AVX2 路径一次载入 4 个乘数，把它们复制到对应的实部/虚部 lane，再执行两次
彼此独立的 4-double 乘法。这里没有 FMA、归约或表达式重排。只要组内任一复数分量或
实数乘数为 `NaN`/无穷，完整的 4-value 组就执行原来的 `Complex * double` 表达式，
从而保留 .NET 的异常值语义；不支持 AVX2 的主机和尾部样本也使用同一表达式。

最终提交版隔离 32768-value 内核在八组正反顺序试验中的中位数从 711.718 降到
47.936 ms（14.847x），输出逐位一致且热态无分配；运行范围受调度影响较大，因此这只
属于内核证据。两组正反顺序的 1000 帧 Exact `current --threads 20` 配对各赢一组；
合计墙钟从 83.678 变为 83.419 秒（缩短 0.31%，吞吐 1.0031x），合计进程 CPU 时间
从 661.375 变为 660.375 秒（减少 0.15%），因此端到端吞吐按中性处理。候选峰值
工作集最高 393.6 MiB，未见渐进增长或 OOM；这些数据不构成驻留内存下降声明。

15 项聚焦 xUnit v3 用例在原生 AVX2、禁用 AVX2、禁用全部硬件 Intrinsics 下均通过。
三次最终真实输入 Intrinsics 门禁让原生候选分别与两种禁用模式比较并全部一致。24 次
Exact/IPP-fast 门禁覆盖 v0.4.0/current 的显式零、默认 5 和 20 workers；全部基线/候选
与跨线程亮度、色度、原始 JSON、stdout、归一化 stderr/日志和有序 `fileLoc` 均一致。
45 次候选矩阵按三种重排顺序刷新 Exact v0.4.0、Exact `current` 和 IPP-fast
`current` 的默认、1、5、10、20 workers，每个 profile/backend 组合只产生一套确定性
hash；未受影响的 IPP-fast v0.4.0 保留此前测量。最终单文件可执行程序由基于
`8409b1f` 的提交 `3740bf1` 构建，其 SHA-256 为
`0F119B82507E8ACB5FF0CF8EE4C407436671828B1981CC9FCDC824B2F34ACD19`。

### current 色度 burst 拟合器循环融合

显式启用的 `current` 色度 burst 最小二乘拟合器现在用一个按索引递增的循环准备
cosine、sine、residual 和 Jacobian，不再分成五遍；四个非向量 dot sum 也按原先完全
相同的递增顺序在该循环中累加，同时移除了临时 theta 和 sine buffer。数据类型、逐样本表达式、
转换点、兼容 OpenBLAS 的 dot 归约、求解器顺序、worker 边界和状态转换均未改变，
也没有引入 FMA 或重结合。

九组交替进程测试各执行 100,000 次完整 `Fit`，中位数从 1,625.603 降到
1,489.642 ms（缩短 8.36%，吞吐 1.091x）。每次运行都保持同一 checksum 和
2,080-byte 进程级分配计数；这是隔离内核证据，不是端到端结论。

在同一个本地私有 40 MHz PAL VHS 样本上，三组交错的 1,000 帧 Exact
`current --threads 20` 配对数值上都由候选获胜。平均墙钟从 39.572 降到 39.416 秒
（缩短 0.39%），但配对差值的 95% 区间为 -0.011 至 0.322 秒，仍包含零；平均进程
CPU 时间也从 322.464 增至 326.474 秒（增加 1.24%）。因此端到端吞吐按中性处理，
也不声明 CPU 效率提升。
采样峰值工作集保持在此前确认的 741 MiB 边界以内，也没有新增无界分配路径；受噪声
影响的样本不支持常驻内存下降结论。

六次配对长运行和一次最终源码确认运行的亮度、色度、原始 JSON、stdout、耗时归一化
stderr、时间戳归一化日志和全部 2,000 个有序 `fileLoc` 完全一致。另有 12 次短门禁覆盖 Exact v0.4.0/`current`
的显式零、默认 5 和 20 workers，全部基线/候选及跨线程兼容面均精确一致。三个固定的
拟合器测试在普通模式和禁用 AVX 时都通过；完整 Release 套件为 1,397 项通过，另有
4 项仅因本机构建目录没有 IPP runtime 而跳过。首页表格仍保留上一次完整五路径矩阵，
因为把这组不同的 1,000 帧窗口直接代入会让包含启动时间的倍率失去可比性。

### 有界同步与色度相位容器

同步分析器现在按已经明确的输入或切片上限，为四个
`List<ClassifiedSyncPulse>`/`List<double>` 预设容量；脉冲顺序、筛选、VBlank 状态和
全部数值表达式均未改变。初始容量最多为 65,536 项，因此异常高噪声输入不会按全部
原始脉冲数预留无界的 classified-pulse backing array；确实需要更多有效结果时仍可正常
增长。现有聚焦 xUnit v3 用例加入一百万个被拒绝脉冲，将分类分配限制在 2 MiB 以内，
并将含必要原始脉冲副本的 refine 分配限制在 12 MiB 以内。`current` 色度相位构建器只分配一次最终
`ChromaPhaseLine[]`，并行前缀直接写入该数组，随后原有有序状态机继续写同一数组。
此前的前缀数组、List backing array 与最终 `ToArray()` 复制均被移除。并行 probe 的
异常槽仅在真正发生异常时创建，并仍按最低输入行号重新抛出。

七组交错、每组 10,000 次的同步微基准中，中位墙钟从 264.306 ms 降至
251.985 ms（4.66%），分配从 739,600,040 降至 401,680,040 bytes（45.69%），
所有运行只有一个 checksum。三组重排顺序的 1,000 帧 Exact
`current --threads 20` 配对受调度噪声影响，因此端到端吞吐按中性处理。色度相位的
五组 100,000 次微基准将分配中位数从 6,547,233,136 降至 5,881,975,184 bytes
（10.16%）；候选五组中胜三组，配对差值中位数的墙钟下降 1.23%。

两组顺序相反的 1,000 帧色度配对均由候选胜出，合计墙钟从 79.645 降至
79.056 秒（下降 0.74%），合计 CPU 时间上升 0.43%，因此不宣称 CPU 效率提升。
每次长跑的亮度、色度、原始 JSON、stdout、归一化 stderr/日志以及全部 2,000 个有序
`fileLoc` 均一致。一段支持性的 12 秒固定时长稳态 trace 将采样分配量从
247,776,232 降至 228,539,336 bytes（7.76%），原有的 classified-pulse
`AddWithResize` leaf 也从主要热点中消失；但 trace 窗口并未按完全相同的 field 数归一化，
所以该百分比不作为完整流水线分配结论。

更大范围的同步 scratch workspace 实验虽然让微基准分配下降 36.62%，但两组反向顺序
真实配对分别慢 1.02% 和 1.74%，因此已完整回退，没有用吞吐换取更漂亮的单项分配数字。
这些同版本小幅结果不足以替代完整五档 profile 刷新，所以首页 Python 对比矩阵保持不变。

最终 Release 构建为 0 warning、0 error。标准 xUnit v3/Microsoft.Testing.Platform 运行发现
全部 1,401 项测试：1,397 项通过、0 项失败，4 项仅因缺少 IPP runtime 而明确跳过。

### 八路 current burst 探测与 double 路径 Exact SOS 复用

最新的 `current` 色度相位前缀最多可使用八个相互独立的 burst worker，不再限制为四个。
decoder 私有的精确长度 burst 缓存同样有八槽硬上限；每次使用前会覆盖全部有效样本，
所有退出路径都会归还 buffer，保留空间不会随文件长度增长。下方 CLI 实测提升来自这项
有界 worker 上限变化；生产 CLI 在本阶段之前已经会在自有 float32 burst buffer 上原地
滤波。另有一项独立优化：公开的 double 精度 Exact `AnalyzeFieldPhase` 路径通过现有
destination API，把最终 burst SOS 写回这块独占 buffer，从而在该 API 路径上避免一份
临时结果分配；本次不把任何 CLI 速度或内存结论归因于 double 路径改动。系数、奇数
延拓、正反向顺序、浮点表达式、拟合器顺序、异常优先级和全部跨场状态转换均未改变。

两个 build 各进行了七次进程级 burst-prefix 测试，全部保留同一 checksum。墙钟中位数
从 197.780 降至 153.813 ms，缩短 22.2%。一轮早期八 worker 内存测量达到 617.3 MiB
峰值工作集；该结果在受控的最终源码下未能复现，因此作为非代表性数据丢弃。接受的
基线/候选采样配对峰值工作集为 382.6/400.7 MiB，峰值 private bytes 为
398.9/405.9 MiB，墙钟从 30.169 降至 28.426 秒。约 7 MiB 的 private-byte 增量是
有界调度权衡，不声明为内存下降。

三组交错的 1,000 帧 Exact `current --threads 20` release 二进制配对全部由候选胜出。
独立中位数的墙钟从 29.576 降至 28.673 秒（3.05%，吞吐 1.031x），进程 CPU 时间从
273.375 变为 275.297 秒（+0.70%），有效核心数从 9.24 增至 9.60（+3.87%）。六次
长运行的亮度 TBC、色度 TBC、原始 JSON、stdout、耗时归一化 stderr、时间戳归一化
日志和全部有序 `fileLoc` 均完全一致。

另一组六次门禁覆盖未改变的 `--threads 0` 路径、省略参数的默认五 worker，以及
`--threads 20`。基线和候选 hash 一致，三个 worker 模式也都保持确定性。刷新的
60 次 Exact/IPP-fast、v0.4.0/`current`、默认/1/5/10/20-worker 矩阵，在每个单元格的
七项采集表面上都只产生一套 hash。SOS workspace 聚焦测试通过 45/45，current 色度
并行测试通过 10/10；标准 xUnit v3 套件的 1,448 项测试全部通过。

</details>

<!-- SECTION: build -->

## 构建和测试

要求：

- `.NET SDK 11.0.100`（由 `global.json` 锁定）
- 使用 IDE 时需要 Visual Studio 2026
- 构建可选 Intel IPP 桥接 DLL 时需要 Visual Studio C++ Build Tools 和 Windows SDK
- 对不属于严格门控的直接 40 kHz 单声道 PCM16 raw-FLAC 原生输入路径的容器
  （包括总样本数超过 `Int32.MaxValue` 的流），
  以及该路径发生原生打开/seek/decode 错误或到达报告长度边界后的恢复回退，
  需要 `ffmpeg` 和 `ffprobe` 位于 `PATH`
- 原生输入路径上正常且大小符合条件的 raw-FLAC RF、默认 HiFi FLAC 输出和 LD
  `--write-test-ldf` 可直接使用内置 libsndfile；各路径仍保留文档所述的回退或
  兼容边界

```powershell
.\tools\build-ipp-native.ps1
.\tools\build-cuda-fast-native.ps1
dotnet restore VHSDecodeDotNet.slnx
dotnet build VHSDecodeDotNet.slnx -c Release --no-restore
dotnet test --solution VHSDecodeDotNet.slnx -c Release --no-build --no-restore
dotnet test --project tests\VHSDecode.Tests\VHSDecode.Tests.csproj -c Release --no-build --no-restore --coverage --coverage-output coverage.integration.cobertura.xml --coverage-output-format cobertura
dotnet test --project tests\VHSDecode.Managed.Tests\VHSDecode.Managed.Tests.csproj -c Release --no-build --no-restore --coverage --coverage-output coverage.managed.cobertura.xml --coverage-output-format cobertura
```

第一条命令用于包含可选的 `ipp-fast` 原生产物。该脚本通过 `vswhere` 定位
MSBuild，还原锁定版本的
`intelipp.static.win-x64` NuGet 包，构建顺序执行的静态桥接，并拒绝任何外部 IPP、
OpenMP、oneTBB 或 Visual C++ runtime DLL 依赖。开发机和部署电脑都不需要安装
Intel oneAPI。只含二进制的单文件发布会嵌入 `vhsdecode_ipp.dll` 和适用的第三方
notice，不会额外生成许可证 sidecar 文件。

第二条命令构建可选的 `cuda-fast` 桥接，需要 CUDA 13 Toolkit、NVIDIA GPU/driver、
CMake/Ninja 以及 MSVC 14.44 或更早的 host toolset。传入本地 checkout 时，脚本会
验证其为干净且固定的 cuVHS commit，然后编译并执行 smoke test，最后暂存
`vhsdecode_cuda_fast.dll` 与第三方 notice。原生测试仍使用构建机上的 cuFFT，但不会
再把它暂存进托管发布包。不需要某一后端时可省略
对应原生命令；只构建 Exact 时两条都可省略。桥接会静态链接 MSVC 与 CUDA runtime，
依赖审计会拒绝意外出现的动态 CRT 或 cudart 依赖；运行时解析器会使用已安装的兼容
cuFFT，或采用固定且经过校验的首次下载；兼容的 NVIDIA 驱动仍然必需。
默认命令会运行全部原生 GPU 测试。没有 GPU 的 CI 可传入 `-SkipRuntimeTests`；该模式
仍会编译、审计并暂存桥接，但不能算作 GPU runtime 验证。

当前正式 Release 构建为零警告、零错误。xUnit v3 项目向
`dotnet test` 和 Visual Studio Test Explorer 暴露 **2,660** 个可独立发现的测试。

<!-- SECTION: usage -->

## 使用方法

查看 facade 或独立命令帮助：

```powershell
dotnet run --project src/VHSDecode.Cli -- vhs --help
dotnet run --project src/VHSDecode.Cli -- cvbs --help
dotnet run --project src/VHSDecode.Cli -- ld --help
dotnet run --project src/VHSDecode.Cli -- hifi --help
```

Release 构建后，可以使用 facade 分发或 apphost 别名：

```powershell
src\VHSDecode.Cli\bin\Release\net11.0\decode.exe vhs [upstream options] input output
src\VHSDecode.Cli\bin\Release\net11.0\vhs-decode.exe [upstream options] input output
decode.exe vhs --dsp-backend ipp-fast [--decode-at-20msps] [upstream options] input output
decode.exe vhs --dsp-backend cuda-fast --pal [--decode-at-20msps] [supported options] input.ldf output
decode.exe vhs --preview-server --dsp-backend cuda-fast --pal input.ldf
```

最后三种形式会显式选择采用独立数值契约的可选后端。`cuda-fast` 只接受文档列出的
参数子集；遇到不支持的参数会失败，而不是忽略。

将命令替换为对应的 `cvbs`、`ld` 或 `hifi`，并使用上游 v0.4.0
参数。运行 `--help` 可查看精确的可接受参数面。

<!-- SECTION: preview -->

## 输出和实时预览

视频解码输出文件使用与上游 Python 行为兼容的读写共享方式打开。
解码活动期间：

- `.tbc` 和 `_chroma.tbc` 可以在增长过程中被打开和读取。
- 另一个进程可以解析已经发布的 `.tbc.json` 恢复快照。
- LD `.pcm`、`.efm` 和 `.prefm` sidecar 可以被并发读取。
- 允许 reader 不会在写入热点路径上增加复制或锁；实际性能影响主要取决于
  预览工具带来的竞争性存储 I/O。

writer 仍然是文件长度和快照发布时间的权威。reader 必须能够处理持续增长的
TBC 文件，并在 JSON 快照被替换后重新打开。

快照发布遇到临时共享或访问冲突时，会在 100 ms、500 ms 和 2 秒后重试。
一次 checkpoint 失败不会再终止后续快照。如果最终仍无法替换规范 JSON，
解码会以非零退出码和 `OUTPUT INCOMPLETE` 明确失败，保留只追加的
`.tbc.json.fields.tmp` journal；如果已经生成完整快照，还会将其保存为
`.tbc.json.final`（或带编号的 `.final.N`）。此前发布的规范快照保持不变。
成功路径的最终 JSON 字节以及 v0.4.0 完成生命周期不变。

<!-- SECTION: verification -->

## 验证

测试套件是标准 xUnit v3，并非自制测试程序。覆盖范围包括：

- CLI/帮助/错误快照和格式/参数矩阵
- 确定性 DSP 与浮点兼容性夹具
- 串行/worker 输出和状态转换比较
- TBC、色度、JSON、SQLite、音频及 sidecar 生命周期测试
- 恢复、seek、奇偶性、场顺序和诊断顺序
- 活动输出共享和部分文件可读性
- 与上游 release 4.0 对比生成的差分夹具

已验证夹具包括逐字节一致输出和稳定的 SHA-256 基线。完整的逐算法清单及
hash 保存在下方链接的共享证据文档中。

<!-- SECTION: remaining -->

## 剩余工作

以下是有边界的兼容性和验证差距，不是缺失的顶层命令：

- 当前夹具以外的罕见容器 codec 与时间戳行为
- 更多 HiFi 真实采集端到端基线
- PAL LaserDisc、AC3 和 verbose VITS 的真实采集边缘情况
- 少见 VHS/CVBS vblank、色度 track-phase 和跨参数组合
- 在提升为默认配置前，继续用其他格式和参数组合对完整的 opt-in `current`
  配置做采集级认证
- 罕见 first-HSync/vblank 恢复以及完整 JSON/SQLite 场元数据
- 剩余 TBC writer 位兼容边缘，以及所有格式、参数组合和真实采集的输出一致性
- 在兼容性受到夹具保护后，继续分析 CPU 利用率、分配、SIMD 和 worker 调度

交互式解码 UI 和 TBC 工具不在本目标内，也不会作为剩余解码兼容工作跟踪。

<!-- SECTION: evidence -->

## 详细证据

此前较长的实现与差分验证清单保存在
[`COMPATIBILITY_EVIDENCE.md`](COMPATIBILITY_EVIDENCE.md)。
该共享文档包含三种 README 共同引用的详细算法说明、数值边界、输出 hash
和夹具结果。

<!-- SECTION: license -->

## 许可证

GPL-3.0。参见 [`LICENSE`](../LICENSE)。
