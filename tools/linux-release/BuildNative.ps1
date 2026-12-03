[hashtable]$sourceArchives = @{}
foreach ($entry in $sources.GetEnumerator()) {
    $sourceArchives[$entry.Key] = Get-VerifiedDownload $entry.Value
    Expand-TarSource $sourceArchives[$entry.Key] $sourceRoot
}
Expand-NormalizedZip $soxrSourcePath $sourceRoot

if (-not $SkipNativeBuild) {
    $commonStaticOptions = @(
        "-DCMAKE_INSTALL_PREFIX=$prefixRoot",
        '-DCMAKE_INSTALL_LIBDIR=lib',
        '-DCMAKE_POSITION_INDEPENDENT_CODE=ON',
        '-DBUILD_SHARED_LIBS=OFF'
    )

    $oggBuild = Join-Path $buildRoot 'libogg'
    Invoke-CMakeConfigure `
        (Join-Path $sourceRoot $sources.libogg.SourceDirectory) `
        $oggBuild `
        ($commonStaticOptions + @('-DBUILD_TESTING=OFF', '-DINSTALL_DOCS=OFF'))
    Invoke-CMakeBuildAndInstall $oggBuild

    $savedPkgConfigPath = $env:PKG_CONFIG_PATH
    $savedPkgConfigLibdir = $env:PKG_CONFIG_LIBDIR
    $savedCmakePrefixPath = $env:CMAKE_PREFIX_PATH
    $savedCmakeLibraryPath = $env:CMAKE_LIBRARY_PATH
    $savedCmakeIncludePath = $env:CMAKE_INCLUDE_PATH
    try {
        $env:PKG_CONFIG_PATH = Join-Path $prefixRoot 'lib\pkgconfig'
        $env:PKG_CONFIG_LIBDIR = $env:PKG_CONFIG_PATH
        $env:CMAKE_PREFIX_PATH = $prefixRoot
        $env:CMAKE_LIBRARY_PATH = Join-Path $prefixRoot 'lib'
        $env:CMAKE_INCLUDE_PATH = Join-Path $prefixRoot 'include'

        $vorbisBuild = Join-Path $buildRoot 'libvorbis'
        Invoke-CMakeConfigure `
            (Join-Path $sourceRoot $sources.libvorbis.SourceDirectory) `
            $vorbisBuild `
            ($commonStaticOptions + @('-DBUILD_TESTING=OFF', '-DBUILD_EXAMPLES=OFF'))
        Invoke-CMakeBuildAndInstall $vorbisBuild

        $opusBuild = Join-Path $buildRoot 'opus'
        Invoke-CMakeConfigure `
            (Join-Path $sourceRoot $sources.opus.SourceDirectory) `
            $opusBuild `
            ($commonStaticOptions + @(
                '-DOPUS_BUILD_TESTING=OFF',
                '-DOPUS_BUILD_PROGRAMS=OFF',
                '-DOPUS_BUILD_EXAMPLES=OFF'))
        Invoke-CMakeBuildAndInstall $opusBuild

        $flacBuild = Join-Path $buildRoot 'flac'
        Invoke-CMakeConfigure `
            (Join-Path $sourceRoot $sources.flac.SourceDirectory) `
            $flacBuild `
            ($commonStaticOptions + @(
                '-DBUILD_CXXLIBS=OFF',
                '-DBUILD_PROGRAMS=OFF',
                '-DBUILD_EXAMPLES=OFF',
                '-DBUILD_TESTING=OFF',
                '-DBUILD_DOCS=OFF',
                '-DINSTALL_MANPAGES=OFF',
                '-DWITH_OGG=ON'))
        Invoke-CMakeBuildAndInstall $flacBuild

        $sndfileBuild = Join-Path $buildRoot 'libsndfile'
        Invoke-CMakeConfigure `
            (Join-Path $sourceRoot $sources.libsndfile.SourceDirectory) `
            $sndfileBuild `
            @(
                "-DCMAKE_INSTALL_PREFIX=$prefixRoot",
                '-DCMAKE_INSTALL_LIBDIR=lib',
                '-DBUILD_SHARED_LIBS=ON',
                '-DBUILD_PROGRAMS=OFF',
                '-DBUILD_EXAMPLES=OFF',
                '-DBUILD_TESTING=OFF',
                '-DBUILD_REGTEST=OFF',
                '-DENABLE_EXTERNAL_LIBS=ON',
                '-DENABLE_MPEG=OFF',
                '-DENABLE_CPACK=OFF',
                '-DINSTALL_PKGCONFIG_MODULE=OFF',
                '-DINSTALL_CMAKE_CONFIG_MODULE=OFF')
        Invoke-CMakeBuildAndInstall $sndfileBuild
    }
    finally {
        $env:PKG_CONFIG_PATH = $savedPkgConfigPath
        $env:PKG_CONFIG_LIBDIR = $savedPkgConfigLibdir
        $env:CMAKE_PREFIX_PATH = $savedCmakePrefixPath
        $env:CMAKE_LIBRARY_PATH = $savedCmakeLibraryPath
        $env:CMAKE_INCLUDE_PATH = $savedCmakeIncludePath
    }

    $soxrBuild = Join-Path $buildRoot 'libsoxr'
    Invoke-CMakeConfigure `
        (Join-Path $sourceRoot 'soxr-a66f3ee') `
        $soxrBuild `
        @(
            '-DBUILD_SHARED_LIBS=ON',
            '-DBUILD_TESTS=OFF',
            '-DBUILD_LSR_TESTS=OFF',
            '-DWITH_OPENMP=OFF')
    Invoke-Native cmake @('--build', $soxrBuild, '--parallel', [string]$jobs)

    $nativeStage = Reset-Directory $nativeStage
    $sndfileRealPath = Get-RealSharedObject $sndfileBuild 'libsndfile'
    $soxrRealPath = Get-RealSharedObject $soxrBuild 'libsoxr'
    [System.IO.File]::Copy($sndfileRealPath, (Join-Path $nativeStage 'libsndfile.so'), $true)
    [System.IO.File]::Copy($soxrRealPath, (Join-Path $nativeStage 'libsoxr.so'), $true)
    Invoke-Native strip @('--strip-unneeded', (Join-Path $nativeStage 'libsndfile.so'))
    Invoke-Native strip @('--strip-unneeded', (Join-Path $nativeStage 'libsoxr.so'))
}

$maximumPackageGlibc = if ($AllowNewerGlibc) { [string]$hostGlibc } else { '2.34' }
if ($includeIpp) {
    if (-not $SkipNativeBuild) {
        # The codec build resets nativeStage. Stage IPP only after that reset.
        & (Join-Path $scriptDirectory 'build-ipp-native-linux.ps1') -AllowNewerGlibc:$AllowNewerGlibc
    }
    $ippStagePath = Join-Path $nativeStage 'libvhsdecode_ipp.so'
    $ippLicenseRoot = Join-Path $nativeStage 'intel-ipp'
    $ippManifestPath = Join-Path $ippLicenseRoot 'BUILD-MANIFEST.json'
    if (-not (Test-Path -LiteralPath $ippManifestPath -PathType Leaf)) {
        throw 'Staged IPP build manifest is missing. Build IPP before using -SkipNativeBuild.'
    }
    $ippManifest = Get-Content -LiteralPath $ippManifestPath -Raw | ConvertFrom-Json
    $ippConfiguration = Get-Content -LiteralPath (Join-Path $scriptDirectory 'linux-ipp-packages.json') -Raw | ConvertFrom-Json
    if ($ippManifest.bridgeSha256 -cne (Get-Sha256 $ippStagePath) -or
        $ippManifest.packageVersion -cne $ippConfiguration.ippVersion -or
        $ippManifest.runtimeVersion -cne $ippConfiguration.runtimeVersion -or
        ($ippManifest.packages | ConvertTo-Json -Depth 8 -Compress) -cne
            ($ippConfiguration.packages | ConvertTo-Json -Depth 8 -Compress)) {
        throw 'Staged IPP binary or package provenance does not match the pinned build.'
    }
    if (-not $AllowNewerGlibc -and -not $ippManifest.releaseBuildHost) {
        throw 'Staged IPP was not built on the release baseline. Rebuild without -AllowNewerGlibc.'
    }
    Invoke-Native python3 @(
        (Join-Path $scriptDirectory 'verify-linux-native.py'), 'ipp', $ippStagePath,
        '--max-glibc', $maximumPackageGlibc)
}

$sndfileStagePath = Join-Path $nativeStage 'libsndfile.so'
$soxrStagePath = Join-Path $nativeStage 'libsoxr.so'
foreach ($candidate in @($sndfileStagePath, $soxrStagePath)) {
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
        throw "Missing staged Linux native sidecar: $candidate"
    }
}
Assert-NativeSidecar $sndfileStagePath @(
    'sf_open',
    'sf_command',
    'sf_writef_float',
    'sf_write_short',
    'sf_write_sync',
    'sf_seek',
    'sf_readf_short',
    'sf_readf_int',
    'sf_error',
    'sf_close',
    'sf_strerror')
Assert-NativeSidecar $soxrStagePath @(
    'soxr_version',
    'soxr_io_spec',
    'soxr_quality_spec',
    'soxr_create',
    'soxr_process',
    'soxr_delay',
    'soxr_clear',
    'soxr_delete')
