function Get-RealSharedObject {
    param(
        [Parameter(Mandatory)][string]$Root,
        [Parameter(Mandatory)][string]$Stem
    )

    [System.IO.FileInfo[]]$candidates = @(
        Get-ChildItem -LiteralPath $Root -File -Recurse |
            Where-Object {
                ($_.Name -eq "$Stem.so" -or $_.Name -like "$Stem.so.*") -and
                [string]::IsNullOrEmpty($_.LinkType)
            } |
            Sort-Object Length -Descending
    )
    if ($candidates.Count -eq 0) {
        throw "No regular $Stem shared object was found under $Root."
    }

    return $candidates[0].FullName
}

function Get-MaximumGlibcSymbolVersion {
    param([Parameter(Mandatory)][string]$Path)

    [string[]]$versionOutput = Invoke-Native readelf @('--version-info', $Path) -CaptureOutput
    [Version[]]$versions = @(
        foreach ($line in $versionOutput) {
            foreach ($match in [regex]::Matches($line, 'GLIBC_(\d+\.\d+)')) {
                [Version]$match.Groups[1].Value
            }
        }
    )
    if ($versions.Count -eq 0) {
        return [Version]'0.0'
    }

    return $versions | Sort-Object -Descending | Select-Object -First 1
}

function Assert-ReleaseElf {
    param([Parameter(Mandatory)][string]$Path)

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if (
        $bytes.Length -lt 20 -or
        $bytes[0] -ne 0x7f -or
        $bytes[1] -ne 0x45 -or
        $bytes[2] -ne 0x4c -or
        $bytes[3] -ne 0x46
    ) {
        throw "Expected an ELF file: $Path"
    }

    [string[]]$header = Invoke-Native readelf @('-h', $Path) -CaptureOutput
    $headerText = $header -join "`n"
    if (
        $headerText -notmatch 'Class:\s+ELF64' -or
        $headerText -notmatch "Machine:\s+$elfMachine"
    ) {
        throw "Expected an ELF64 $architecture file: $Path"
    }
}

function Assert-DynamicDependencies {
    param(
        [Parameter(Mandatory)][string]$Path,
        [string[]]$AllowedNeeded = @()
    )

    [string[]]$dynamicSection = Invoke-Native readelf @('-d', $Path) -CaptureOutput
    [string[]]$needed = @(
        foreach ($line in $dynamicSection) {
            if ($line -match 'Shared library: \[([^\]]+)\]') {
                $Matches[1]
            }
        }
    ) | Sort-Object -Unique
    if ($AllowedNeeded.Count -gt 0) {
        [string[]]$unexpected = @($needed | Where-Object { $_ -notin $AllowedNeeded })
        if ($unexpected.Count -gt 0) {
            throw "Unexpected dynamic dependencies for ${Path}: $($unexpected -join ', ')"
        }
    }

    [string[]]$lddOutput = Invoke-Native ldd @($Path) -CaptureOutput
    if (($lddOutput -join "`n") -match 'not found') {
        $lddOutput | ForEach-Object { Write-Host $_ }
        throw "Unresolved dynamic dependency for $Path."
    }

    return $needed
}

function Assert-Exports {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string[]]$Names
    )

    [string[]]$symbols = Invoke-Native nm @('-D', '--defined-only', $Path) -CaptureOutput
    $symbolText = $symbols -join "`n"
    foreach ($name in $Names) {
        if ($symbolText -notmatch "(?m)\s$([regex]::Escape($name))(@@[^\s]+)?$") {
            throw "Required export '$name' was not found in $Path."
        }
    }
}

function Assert-NativeSidecar {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string[]]$Exports
    )

    Assert-ReleaseElf $Path
    Assert-Exports $Path $Exports
    $systemLibraries = @('libm.so.6', 'libc.so.6')
    if ($architecture -eq 'Arm64') { $systemLibraries += 'ld-linux-aarch64.so.1' }
    [string[]]$needed = Assert-DynamicDependencies $Path $systemLibraries
    $maximumGlibc = Get-MaximumGlibcSymbolVersion $Path
    if (-not $AllowNewerGlibc -and $maximumGlibc -gt $maximumReleaseGlibc) {
        throw "$Path requires GLIBC_$maximumGlibc, newer than the release ceiling GLIBC_$maximumReleaseGlibc."
    }

    Write-Host "Verified $(Split-Path -Leaf $Path): GLIBC_$maximumGlibc; NEEDED=$($needed -join ',')"
}

function Assert-PublishLayout {
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$RequireDistributionMetadata
    )

    [string[]]$required = @(
        'decode',
        'decode.dll',
        'vhs-decode',
        'cvbs-decode',
        'ld-decode',
        'hifi-decode',
        'libcoreclr.so',
        'libhostfxr.so',
        'libe_sqlite3.so',
        'libsndfile.so',
        'libsoxr.so'
    )
    if ($includeIpp) {
        $required += 'libvhsdecode_ipp.so'
    }
    if ($RequireDistributionMetadata) {
        $required += @(
            'LICENSE',
            $readmeName,
            'THIRD-PARTY-NOTICES.md',
            'BUILD-PROVENANCE.txt',
            'ELF-ABI.json'
            if ($includeIpp) {
                'licenses/intel-ipp/BUILD-MANIFEST.json'
                'licenses/intel-ipp/Intel-2026-license.htm'
                'licenses/intel-ipp/third-party-programs.txt'
            }
            'third_party/licenses/numpy-LICENSE.txt',
            'third_party/licenses/scipy-LICENSE.txt',
            'third_party/licenses/x86-simd-sort-LICENSE.md',
            'third_party/licenses/msvc-stl-LICENSE.txt',
            'licenses/dotnet-runtime/LICENSE.txt',
            'licenses/dotnet-runtime/ThirdPartyNotices.txt',
            'licenses/aspnetcore-runtime/LICENSE.txt',
            'licenses/aspnetcore-runtime/ThirdPartyNotices.txt',
            'licenses/managed-nuget/MANIFEST.txt',
            'licenses/managed-nuget/SHA256SUMS.txt',
            'licenses/managed-nuget/NetMQ-4.0.4.5-COPYING.LESSER',
            'licenses/managed-nuget/NetMQ-42ac47eb11b02cadaa77fff1c8b3c5edabfc924f-source.tar.gz',
            'licenses/managed-nuget/MPL-2.0.txt',
            'licenses/managed-nuget/SQLitePCLRaw-3.0.5-LICENSE.txt',
            'licenses/managed-nuget/SQLitePCLRaw-3.0.5-NOTICE.txt',
            'licenses/managed-nuget/SQLite-3.54.1-LICENSE.txt',
            'licenses/managed-nuget/Microsoft-dotnet-MIT.txt',
            'licenses/managed-nuget/Microsoft.Extensions.ObjectPool-11.0.0-THIRD-PARTY-NOTICES.txt',
            'licenses/managed-nuget/System.Security.Cryptography.Pkcs-11.0.0-THIRD-PARTY-NOTICES.txt',
            'licenses/managed-nuget/System.Security.Cryptography.Xml-11.0.0-THIRD-PARTY-NOTICES.txt',
            'licenses/managed-nuget/System.ServiceModel.Primitives-10.0.652802-LICENSE.txt',
            'licenses/managed-nuget/System.ServiceModel.Primitives-10.0.652802-THIRD-PARTY-NOTICES.txt'
        )
    }
    foreach ($name in $required) {
        $candidate = Join-Path $Path $name
        if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            throw "Linux publish output is missing $name."
        }
    }

    [string[]]$forbiddenNames = @(
        'sndfile.dll',
        'soxr.dll',
        'vhsdecode_ipp.dll',
        'vhsdecode_cuda_fast.dll',
        'THIRD-PARTY-NOTICES-CUDA-FAST.md'
    )
    [System.IO.FileInfo[]]$forbidden = @(
        Get-ChildItem -LiteralPath $Path -File -Recurse |
            Where-Object {
                $_.Name -in $forbiddenNames -or
                $_.Name -like 'cufft*.dll' -or
                $_.Extension -ieq '.exe' -or
                $_.FullName -match '[/\\]win-x64[/\\]'
            }
    )
    if ($forbidden.Count -gt 0) {
        throw "Linux publish output contains forbidden Windows assets: $($forbidden.FullName -join ', ')"
    }

    if ((Get-ChildItem -LiteralPath $Path -File).Count -lt 25) {
        throw 'Linux publish unexpectedly resembles a single-file build.'
    }

    foreach ($name in @(
        'decode',
        'vhs-decode',
        'cvbs-decode',
        'ld-decode',
        'hifi-decode',
        'libe_sqlite3.so',
        'libsndfile.so',
        'libsoxr.so'
        if ($includeIpp) { 'libvhsdecode_ipp.so' }
    )) {
        $candidate = Join-Path $Path $name
        Assert-ReleaseElf $candidate
        Assert-DynamicDependencies $candidate | Out-Null
    }
    $maximumPackageGlibc = if ($AllowNewerGlibc) { [string]$hostGlibc } else { '2.34' }
    Invoke-Native python3 @(
        (Join-Path $scriptDirectory 'verify-linux-native.py'), 'package', $Path,
        '--rid', $RuntimeIdentifier, '--max-glibc', $maximumPackageGlibc,
        '--output', (Join-Path $Path 'ELF-ABI.json'))
}

function Copy-DirectoryContents {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -LiteralPath $Source -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $Destination -Recurse
    }
}

function New-ReproducibleArchive {
    param(
        [Parameter(Mandatory)][string]$PackageDirectory,
        [Parameter(Mandatory)][string]$Destination
    )

    $destinationFullPath = Assert-PathUnderArtifacts $Destination
    $tarPath = $destinationFullPath -replace '\.gz$', ''
    foreach ($candidate in @($tarPath, $destinationFullPath)) {
        if (Test-Path -LiteralPath $candidate) {
            Remove-Item -LiteralPath $candidate -Force
        }
    }

    $packageParent = Split-Path -Parent $PackageDirectory
    $packageLeaf = Split-Path -Leaf $PackageDirectory
    Invoke-Native tar @(
        '--sort=name',
        '--mtime=@0',
        '--owner=0',
        '--group=0',
        '--numeric-owner',
        '--format=gnu',
        '--mode=u+rwX,go+rX,go-w',
        '-cf', $tarPath,
        '-C', $packageParent,
        $packageLeaf)
    Invoke-Native gzip @('-n', '-9', '-f', $tarPath)
    if (-not (Test-Path -LiteralPath $destinationFullPath -PathType Leaf)) {
        throw "Archive creation did not produce $destinationFullPath."
    }
}
