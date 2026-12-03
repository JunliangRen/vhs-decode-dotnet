param(
    [string]$Compiler = 'gcc',
    [string]$FfmpegPrefix = $env:VHSDECODE_PREVIEW_FFMPEG_PREFIX,
    [switch]$RunTests,
    [string]$ExpectedRuntimeIdentifier)
$ErrorActionPreference = 'Stop'
$compilerPath = (Get-Command $Compiler -CommandType Application -TotalCount 1 -ErrorAction Stop).Source
$env:Path = (Split-Path -Parent $compilerPath) + [IO.Path]::PathSeparator + $env:Path
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'src/VHSDecode.Preview.Native'
$target = & $compilerPath '-dumpmachine'
if ($LASTEXITCODE -ne 0) { throw 'Unable to determine the native compiler target.' }
$testName = 'preview_fp_state_test.exe'
$systemLinkOptions = @()
$testThreadOptions = @()
$sharedLinkOptions = @()
$sharedLibraryOption = '-shared'
$splitCompileAndLink = $false
if ($target -match '^x86_64-.*mingw') {
    $rid = 'win-x64'
    $compilerOptions = @('-flto=auto', '-static-libgcc')
    $ffmpegLinkOptions = @('-Wl,--exclude-libs,ALL', '-Wl,-Bstatic', '-latomic', '-lwinpthread', '-Wl,-Bdynamic')
    $systemLinkOptions = @('-lole32', '-luser32', '-lbcrypt')
}
elseif ($target -match '^aarch64-.*(mingw|windows-gnu)') {
    $rid = 'win-arm64'
    $compilerOptions = @('-flto=thin')
    $ffmpegLinkOptions = @()
    $systemLinkOptions = @('-lole32', '-luser32', '-lbcrypt')
}
elseif ($target -match '^(x86_64|aarch64)-.*linux-gnu$') {
    $rid = if ($Matches[1] -eq 'x86_64') { 'linux-x64' } else { 'linux-arm64' }
    $testName = 'preview_fp_state_test'
    $compilerOptions = @('-flto=auto', '-fPIC', '-fvisibility=hidden', '-pthread')
    $sharedLinkOptions = @('-Wl,-z,defs')
    $ffmpegLinkOptions = @('-Wl,--exclude-libs,ALL')
    $testThreadOptions = @('-pthread')
    $splitCompileAndLink = $true
}
elseif ($target -match '^(arm64|aarch64|x86_64)-apple-darwin') {
    $rid = if ($Matches[1] -eq 'x86_64') { 'osx-x64' } else { 'osx-arm64' }
    $testName = 'preview_fp_state_test'
    # Intel Realtime benefits from full LTO across the RF decoder modules.
    $lto = if ($rid -eq 'osx-x64') { '-flto=full' } else { '-flto=thin' }
    $compilerOptions = @($lto, '-fPIC', '-fvisibility=hidden', '-pthread', '-mmacosx-version-min=15.0')
    $sharedLibraryOption = '-dynamiclib'
    $sharedLinkOptions = @('-Wl,-exported_symbol,_realtime_*')
    $ffmpegLinkOptions = @()
    $testThreadOptions = @('-pthread', '-mmacosx-version-min=15.0')
    $splitCompileAndLink = $true
}
else {
    throw "Unsupported compiler target '$target'. Use MinGW-w64 GCC for Windows x64, Clang for Windows ARM64, GCC for Linux x64 or ARM64 (glibc), or Apple Clang for macOS."
}
if ($ExpectedRuntimeIdentifier -and $rid -cne $ExpectedRuntimeIdentifier) {
    throw "Compiler target '$target' maps to $rid, expected $ExpectedRuntimeIdentifier."
}
. (Join-Path $PSScriptRoot 'ReleasePlatforms.ps1')
$platform = Get-ReleasePlatform -RuntimeIdentifier $rid -Product RealtimeLibrary
$libraryName = $platform.GetAttribute('RealtimeLibrary')
if ($rid.StartsWith('osx-', [StringComparison]::Ordinal)) {
    $sharedLinkOptions = @("-Wl,-install_name,@rpath/$libraryName") + $sharedLinkOptions
}
$output = Join-Path $root "artifacts/native/Release/$rid"
$null = New-Item -ItemType Directory -Path $output -Force
$library = Join-Path $output $libraryName
$compileOptions = @('-std=c11', '-O3', '-ffast-math', '-funroll-loops') + $compilerOptions
$coreSources = @(
    (Join-Path $source 'gui_rf_preview.c'),
    (Join-Path $source 'gui_rf_preview_frontend.c'),
    (Join-Path $source 'gui_rf_preview_tape.c'),
    (Join-Path $source 'gui_rf_preview_composite.c'),
    (Join-Path $source 'gui_rf_preview_profiles.c'),
    (Join-Path $source 'gui_rf_preview_sync.c'),
    (Join-Path $source 'gui_rf_preview_vertical.c'),
    (Join-Path $source 'gui_rf_preview_levels.c'),
    (Join-Path $source 'gui_rf_preview_render.c'),
    (Join-Path $source 'gui_rf_preview_raster.c'),
    (Join-Path $source 'gui_rf_preview_lines.c'),
    (Join-Path $source 'gui_rf_preview_render_secam.c'),
    (Join-Path $source 'gui_rf_preview_render_svhs.c'),
    (Join-Path $source 'gui_ld_rf_demod.c'),
    (Join-Path $source 'cvbs_frontend.c')
)
$hifiSources = @(
    (Join-Path $source 'gui_vhs_hifi.c'),
    (Join-Path $source 'gui_vhs_hifi_pcm.c'),
    (Join-Path $source 'gui_beta_hifi.c'),
    (Join-Path $source 'gui_beta_hifi_recovery.c'),
    (Join-Path $source 'gui_beta_hifi_pcm.c')
)
$sources = @(
    (Join-Path $source 'preview_worker.c'),
    (Join-Path $source 'realtime_preview_session.c'),
    (Join-Path $source 'realtime_preview_audio.c'),
    (Join-Path $source 'realtime_preview_process.c'),
    (Join-Path $source 'realtime_preview_pcm.c')
) + $coreSources + $hifiSources + @(
    (Join-Path $source 'gui_rf_resampler.c'), (Join-Path $source 'gui_ld_rf_analog.c'),
    (Join-Path $source 'gui_ld_efm_frontend.c'), (Join-Path $source 'gui_ld_rf_digital.c'),
    (Join-Path $source 'gui_ld_dts.c')
)
$a52 = Join-Path $source 'liba52'
$compileOptions += "-I$a52"
foreach ($name in 'gui_ld_ac3_rf.c', 'gui_ld_ac3_frames.c', 'gui_ld_ac3_codec.c', 'gui_ld_rf_ac3.c') {
    $sources += Join-Path $source $name
}
foreach ($name in 'bit_allocate.c', 'bitstream.c', 'imdct.c', 'parse.c', 'downmix.c') {
    $sources += Join-Path $a52 $name
}
$libraries = @()
if ($FfmpegPrefix) {
    $prefix = (Resolve-Path -LiteralPath $FfmpegPrefix).Path
    $compileOptions += @('-DMISRC_HAVE_LD_DTS=1', "-I$prefix/include")
    $libraries += @("$prefix/lib/libavcodec.a", "$prefix/lib/libavutil.a") +
        $ffmpegLinkOptions + $systemLinkOptions
}
$libraries += '-lm'
if ($splitCompileAndLink) {
    # Keep fast-math in the DSP objects. At link time it can add a constructor that changes the caller's MXCSR.
    $objectDirectory = Join-Path $output 'obj'
    $null = New-Item -ItemType Directory -Path $objectDirectory -Force
    $objects = foreach ($file in $sources) {
        $object = Join-Path $objectDirectory ([IO.Path]::GetFileNameWithoutExtension($file) + '.o')
        & $compilerPath @compileOptions '-c' $file '-o' $object
        if ($LASTEXITCODE -ne 0) { throw "Native Realtime preview compilation failed for $file." }
        $object
    }
    & $compilerPath $sharedLibraryOption '-O3' '-funroll-loops' @compilerOptions @sharedLinkOptions '-o' $library @objects @libraries
}
else {
    & $compilerPath $sharedLibraryOption @compileOptions '-o' $library @sources @libraries
}
if ($LASTEXITCODE -ne 0) { throw "Native Realtime preview build failed for $rid." }
if ($RunTests) {
    $test = Join-Path $output $testName
    $testLibraries = @('-lm')
    $testArguments = @()
    if ($rid.StartsWith('linux-', [StringComparison]::Ordinal)) {
        $testLibraries += '-ldl'
    }
    if ($splitCompileAndLink) {
        $testArguments += $library
    }
    & $compilerPath '-std=c11' '-O2' @testThreadOptions '-o' $test (Join-Path $source 'tests/preview_fp_state_test.c') (Join-Path $source 'preview_worker.c') @testLibraries
    if ($LASTEXITCODE -ne 0) { throw "Realtime floating-point state test build failed for $rid." }
    & $test @testArguments
    if ($LASTEXITCODE -ne 0) { throw "Realtime floating-point state test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime floating-point state test passed on $rid."

    $coreTest = Join-Path $output ('gui_rf_preview_core_test' + [IO.Path]::GetExtension($testName))
    & $compilerPath @compileOptions "-I$source" '-o' $coreTest (Join-Path $source 'tests/gui_rf_preview_core_test.c') @coreSources '-lm'
    if ($LASTEXITCODE -ne 0) { throw "Realtime RF core test build failed for $rid." }
    & $coreTest
    if ($LASTEXITCODE -ne 0) { throw "Realtime RF core test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime RF core test passed on $rid."

    $frontTest = Join-Path $output ('gui_rf_preview_front_test' + [IO.Path]::GetExtension($testName))
    & $compilerPath @compileOptions "-I$source" '-o' $frontTest (Join-Path $source 'tests/gui_rf_preview_front_test.c') @coreSources '-lm'
    if ($LASTEXITCODE -ne 0) { throw "Realtime RF front-end test build failed for $rid." }
    & $frontTest
    if ($LASTEXITCODE -ne 0) { throw "Realtime RF front-end test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime RF front-end test passed on $rid."

    $hifiTest = Join-Path $output ('gui_realtime_hifi_test' + [IO.Path]::GetExtension($testName))
    & $compilerPath @compileOptions "-I$source" '-o' $hifiTest (Join-Path $source 'tests/gui_realtime_hifi_test.c') @hifiSources '-lm'
    if ($LASTEXITCODE -ne 0) { throw "Realtime Hi-Fi test build failed for $rid." }
    & $hifiTest
    if ($LASTEXITCODE -ne 0) { throw "Realtime Hi-Fi test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime Hi-Fi test passed on $rid."

    $pcmTest = Join-Path $output ('realtime_preview_pcm_test' + [IO.Path]::GetExtension($testName))
    & $compilerPath '-std=c11' '-O2' @testThreadOptions "-I$source" '-o' $pcmTest (Join-Path $source 'tests/realtime_preview_pcm_test.c') (Join-Path $source 'realtime_preview_pcm.c') (Join-Path $source 'preview_worker.c') '-lm'
    if ($LASTEXITCODE -ne 0) { throw "Realtime PCM ownership test build failed for $rid." }
    & $pcmTest
    if ($LASTEXITCODE -ne 0) { throw "Realtime PCM ownership test failed for $rid with status $LASTEXITCODE." }
    Write-Host "Realtime PCM ownership test passed on $rid."
}
