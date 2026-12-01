param(
    [string]$Compiler = 'gcc',
    [string]$FfmpegPrefix = $env:VHSDECODE_PREVIEW_FFMPEG_PREFIX,
    [switch]$RunTests)
$ErrorActionPreference = 'Stop'
$compilerPath = (Get-Command $Compiler -CommandType Application -ErrorAction Stop).Source
$env:Path = (Split-Path -Parent $compilerPath) + [IO.Path]::PathSeparator + $env:Path
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'src/VHSDecode.Preview.Native'
$target = & $compilerPath '-dumpmachine'
if ($LASTEXITCODE -ne 0) { throw 'Unable to determine the native compiler target.' }
if ($target -match '^x86_64-.*mingw') {
    $rid = 'win-x64'
    $compilerOptions = @('-flto=auto', '-static-libgcc')
    $ffmpegSystemLibraries = @('-Wl,-Bstatic', '-latomic', '-lwinpthread', '-Wl,-Bdynamic')
}
elseif ($target -match '^aarch64-.*(mingw|windows-gnu)') {
    $rid = 'win-arm64'
    $compilerOptions = @('-flto=thin')
    $ffmpegSystemLibraries = @()
}
else {
    throw "Unsupported compiler target '$target'. Use MinGW-w64 GCC for Windows x64 or Clang for Windows ARM64."
}
$output = Join-Path $root "artifacts/native/Release/$rid"
$null = New-Item -ItemType Directory -Path $output -Force
$arguments = @(
    '-shared', '-std=c11', '-O3', '-ffast-math', '-funroll-loops'
) + $compilerOptions + @(
    '-o', (Join-Path $output 'vhsdecode_realtime_preview.dll'),
    (Join-Path $source 'gui_rf_preview.c'), (Join-Path $source 'gui_ld_rf_demod.c'),
    (Join-Path $source 'cvbs_frontend.c'),
    (Join-Path $source 'gui_rf_resampler.c'), (Join-Path $source 'gui_vhs_hifi.c'),
    (Join-Path $source 'gui_beta_hifi.c'), (Join-Path $source 'gui_ld_rf_analog.c'),
    (Join-Path $source 'gui_ld_efm_frontend.c'), (Join-Path $source 'gui_ld_rf_digital.c'),
    (Join-Path $source 'gui_ld_dts.c'), '-lm'
)
$a52 = Join-Path $source 'liba52'
$arguments += "-I$a52"
foreach ($name in 'gui_ld_ac3_rf.c', 'gui_ld_ac3_frames.c', 'gui_ld_ac3_codec.c', 'gui_ld_rf_ac3.c') {
    $arguments += Join-Path $source $name
}
foreach ($name in 'bit_allocate.c', 'bitstream.c', 'imdct.c', 'parse.c', 'downmix.c') {
    $arguments += Join-Path $a52 $name
}
if ($FfmpegPrefix) {
    $prefix = (Resolve-Path -LiteralPath $FfmpegPrefix).Path
    $arguments += @('-DMISRC_HAVE_LD_DTS=1', "-I$prefix/include",
        "$prefix/lib/libavcodec.a", "$prefix/lib/libavutil.a",
        '-Wl,--exclude-libs,ALL', '-lm') + $ffmpegSystemLibraries + @('-lole32', '-luser32', '-lbcrypt')
}
& $compilerPath @arguments
if ($LASTEXITCODE -ne 0) { throw "Native Realtime preview build failed for $rid." }
if ($RunTests) {
    $test = Join-Path $output 'preview_fp_state_test.exe'
    & $compilerPath '-std=c11' '-O2' '-o' $test (Join-Path $source 'tests/preview_fp_state_test.c') '-lm'
    if ($LASTEXITCODE -ne 0) { throw "Realtime floating-point state test build failed for $rid." }
    & $test
    if ($LASTEXITCODE -ne 0) { throw "Realtime floating-point state test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime floating-point state test passed on $rid."
}
