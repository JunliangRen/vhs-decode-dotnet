# Third-Party Notices

## Intel Integrated Performance Primitives

The `vhsdecode_ipp.dll` and Linux x64 `libvhsdecode_ipp.so` acceleration backends
statically link selected functions from Intel Integrated Performance Primitives
(Intel IPP). Windows uses NuGet package `2026.1.0.761`. Linux uses Intel's official
APT packages `2026.1.0-760`, whose library reports version `2026.1.0`, with exact
URLs and SHA-256 hashes in `tools/linux-ipp-packages.json`. Both bridges use
sequential static libraries without OpenMP, oneTBB, or shared IPP runtimes.
The Linux bridge dynamically uses the operating system's `libstdc++`.

Copyright (C) 1997 Intel Corporation

Intel IPP is redistributed under the Intel Simplified Software License
(Version October 2022). The complete license text copied from the pinned NuGet
package is in `third_party/intel-ipp/LICENSE.txt`.
The Linux archive also includes the original license and third-party notices
from its exact Intel packages under `licenses/intel-ipp/`, together with the
package hashes, binary hash, linkage description, and ELF ABI audit.

Intel macOS x64 uses `libvhsdecode_ipp.dylib` linked to the sequential static
IPP 2021.9.1 archives published by Intel for macOS. The build pins the Intel
package hashes in `tools/macos-native-packages.json`. The archive includes
the original license files from both packages under `licenses/intel-ipp/`.

## pocketfft / DUCC FFT

`VHSDecode.Core.Dsp.PocketFftReal`, `PocketFftReal32`,
`PocketFftComplex`, and `PocketFftComplex32` contain C# adaptations of
pocketfft/DUCC's float32 real and complex mixed-radix transform paths,
including radix 2, 3, 4, 5, 7, 8, and 11 passes and large-transform planning,
as used by NumPy 2.4.6 and SciPy 1.18.0.

Copyright (C) 2010-2026 Max-Planck-Society
Copyright (C) 2019 Peter Bell

Redistribution and use in source and binary forms, with or without
modification, are permitted provided that the following conditions are met:

1. Redistributions of source code must retain the above copyright notice,
   this list of conditions and the following disclaimer.
2. Redistributions in binary form must reproduce the above copyright notice,
   this list of conditions and the following disclaimer in the documentation
   and/or other materials provided with the distribution.
3. Neither the name of the copyright holder nor the names of its contributors
   may be used to endorse or promote products derived from this software
   without specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT HOLDER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

## NumPy

`VHSDecode.Core.Dsp.IirFilterDesign`, `ScipyIirCompatibility`,
`NumpyComplexMath`,
`NumpyComplex64Fft`, `NumpyReduction`, and the
NumPy-compatible magnitude path in
`VHSDecode.Core.HiFi.HiFiDropoutCompensator` contain modified C# adaptations
of numerical dispatch and SIMD behavior from NumPy 2.4.6.

Copyright (c) 2005-2025, NumPy Developers. All rights reserved.

NumPy is distributed under the BSD 3-Clause License. The complete license
text is in `third_party/licenses/numpy-LICENSE.txt`.

## SciPy

`VHSDecode.Core.Dsp.IirFilterDesign`, `ChebyshevIirDesign`,
`IirPoleZeroDesign`, `IirFrequencyResponse`, `ScipyIirCompatibility`,
`VHSDecode.Core.Dsp.ScipyCubicNotAKnotInterpolator`,
`VHSDecode.Core.HiFi.SciPyPeakFinder`, and the STFT, ISTFT, temporal-filter,
and mask-convolution paths in `HiFiSpectralNoiseReduction` contain modified
C# adaptations of filter-design, peak-finding, and signal-processing behavior
from SciPy 1.18.0.

Copyright (c) 2001-2002 Enthought, Inc. 2003, SciPy Developers.
All rights reserved.

SciPy is distributed under the BSD 3-Clause License. The complete license
text is in `third_party/licenses/scipy-LICENSE.txt`.

## x86-simd-sort

`VHSDecode.Core.HiFi.NumpyAvx2ArgSort` contains a modified scalar C#
adaptation of the partition and bitonic argsort paths from Intel
x86-simd-sort commit `5adb33411f3cea8bdbafa9d91bd75bc4bf19c7dd`, as used
by NumPy 2.4.6.

Copyright (c) 2022, Intel. All rights reserved.

x86-simd-sort is distributed under the BSD 3-Clause License. The complete
license text is in `third_party/licenses/x86-simd-sort-LICENSE.md`.

## Microsoft C++ Standard Library

The exhausted-partition fallback in
`VHSDecode.Core.HiFi.NumpyAvx2ArgSort` contains a modified C# adaptation of
the insertion-sort, median partition, introsort, and heap-sort routines from
the Microsoft C++ Standard Library shipped with Visual C++ 14.44.

Copyright (c) Microsoft Corporation.

The Microsoft C++ Standard Library is distributed under the Apache License
2.0 with LLVM Exception. The complete license and exception text is in
`third_party/licenses/msvc-stl-LICENSE.txt`.

## libsoxr

`VHSDecode.Core.Dsp.SoxrQuickResampler` contains a C# adaptation of
libsoxr's quick-quality fixed-point clock and `cubic_stage_fn` interpolation
formula. The HiFi decoder also dynamically loads an unmodified Windows x64 or
glibc Linux x64 build of libsoxr commit
`a66f3eeeeb62a32403ff143b756eed92b1ec6b62`, the
revision embedded by python-soxr 1.1.0 and used by vhs-decode v0.4.0. Build
provenance, the complete corresponding source archive, and license texts are
kept under `third_party/libsoxr`. They are embedded as resources in Windows
single-file releases and copied into the Linux multi-file tar.

Copyright (c) 2007-2018 robs@users.sourceforge.net

libsoxr is free software; you can redistribute it and/or modify it under the
terms of the GNU Lesser General Public License as published by the Free
Software Foundation; either version 2.1 of the License, or (at your option)
any later version. See `third_party/libsoxr/COPYING.LGPL` for the complete
license text.

## libsndfile

The HiFi decoder dynamically loads libsndfile 1.2.2 and uses its libFLAC-backed
PCM24 writer. Windows uses the unmodified official x64 `sndfile.dll`; glibc
Linux x64 builds the unmodified source as an app-local `libsndfile.so`, with
verified PIC static builds of libogg 1.3.5, libvorbis 1.3.7, opus 1.4, and FLAC
1.4.2 linked into it and MPEG disabled. It reproduces Python SoundFile's
clipping and compression initialization sequence and replaces the previous
FFmpeg output process. Binary/build provenance, checksums, corresponding source
links, bundled-codec notices, and the complete LGPL 2.1 text are under
`third_party/libsndfile`; the Linux tar additionally carries all corresponding
source archives and hashes.

Copyright (C) 1999-2023 Erik de Castro Lopo
Copyright (C) 2012-2023 libsndfile contributors

libsndfile is free software; you can redistribute it and/or modify it under
the terms of the GNU Lesser General Public License as published by the Free
Software Foundation; either version 2.1 of the License, or (at your option)
any later version. See `third_party/libsndfile/COPYING.LGPL` for the complete
license text.

## Microsoft .NET and ASP.NET Core runtimes

The glibc Linux x64 archive is self-contained and carries the pinned Microsoft
.NET and ASP.NET Core runtime packs used by the application. Their complete
license and third-party notice files are copied from the exact restored runtime
packs to `licenses/dotnet-runtime` and `licenses/aspnetcore-runtime` in that
archive.

## NetMQ, AsyncIO, and NaCl.Net

The GNU Radio RF AFE and HiFi transport paths use NetMQ 4.0.4.5 as a separate
managed assembly, from source commit
`42ac47eb11b02cadaa77fff1c8b3c5edabfc924f`. NetMQ is licensed under
the GNU Lesser General Public License version 3 with the NetMQ static-linking
exception. The Linux archive carries the complete license and exception text at
`licenses/managed-nuget/NetMQ-4.0.4.5-COPYING.LESSER`; the project's GPLv3
license is at the archive root. The complete corresponding source for the exact
NetMQ commit is included beside its license as
`NetMQ-42ac47eb11b02cadaa77fff1c8b3c5edabfc924f-source.tar.gz`.

NetMQ depends on AsyncIO 0.1.69 and NaCl.Net 0.1.13. Both are licensed under
the Mozilla Public License 2.0. The Linux archive records their exact source
identities in `licenses/managed-nuget/MANIFEST.txt` and provides the complete
MPL 2.0 text at `licenses/managed-nuget/MPL-2.0.txt`.

The Linux archive's SQLite provider graph also includes SQLitePCLRaw 3.0.5,
licensed under Apache-2.0, and SQLite 3.54.1, dedicated to the public domain.
Their complete license/notice files are under `licenses/managed-nuget`.

Microsoft.Data.Sqlite.Core, Microsoft.Extensions.ObjectPool,
System.Security.Cryptography.Pkcs, System.Security.Cryptography.Xml, and
System.ServiceModel.Primitives are licensed under MIT. Package-specific
third-party notices, the complete MIT text, exact versions, and source commits
are included under `licenses/managed-nuget`. The build fails if the restored
application NuGet graph drifts from that manifest, so newly introduced package
licenses cannot be omitted silently.

## FFmpeg

`VHSDecode.Core.Rf.ImaWavPcm16Stream` contains a modified C# adaptation of
FFmpeg n8.1.2's IMA WAV block decoder, including the 2-, 3-, 4-, and 5-bit
reference predictor paths and mono downmix behavior.

Copyright (c) 2000-2025 the FFmpeg developers

FFmpeg is free software; you can redistribute it and/or modify it under the
terms of the GNU Lesser General Public License as published by the Free
Software Foundation; either version 2.1 of the License, or (at your option)
any later version. A shared copy of the complete LGPL 2.1 text is available at
`third_party/libsoxr/COPYING.LGPL`; that file is not an FFmpeg-specific notice.

## Realtime VHS preview

The vendored C sources in src/VHSDecode.Preview.Native are derived from
[MISRC-GUI](https://github.com/JunliangRen/MISRC-GUI) at revision
3aba80729661176e05f1dee9aaa8eefc871e86e3 and retain the upstream GPL-3.0
license. Local changes expose owned fields through a native bridge, add NTSC
field-boundary recovery, wire the existing two-stage worker interface,
and expose the streaming RF resampler, tape HiFi audio, and LaserDisc analog
and digital audio. DTS-enabled builds statically link FFmpeg libavcodec and libavutil
for DCA core decoding. See https://ffmpeg.org/legal.html for FFmpeg licensing.
The EFM frontend, CIRC decoder and DTS packet reader come from
the same MISRC-GUI revision. The EFM symbol table is from tbc-tools
(Copyright (C) 2025 Simon Inns, GPL-3.0-or-later), as attributed in
src/VHSDecode.Preview.Native/gui_ld_rf_efm_codes.h.
The NTSC LaserDisc AC-3 RF demodulator, frame recovery and stereo wrapper
come from the same MISRC-GUI revision, with upstream ld-decode and museLD
attributions retained in source. The bundled portable liba52 0.8.0 includes
MISRC-GUI's decoder patches. Its sources and GPL-2.0-or-later license are
in src/VHSDecode.Preview.Native/liba52.
The repository LICENSE contains the GPL-3.0 text.
