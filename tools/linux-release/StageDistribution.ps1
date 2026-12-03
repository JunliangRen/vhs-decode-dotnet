$packageStagingParent = Join-Path $workRoot 'package'
$packageDirectory = Join-Path $packageStagingParent $packageName
New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
Copy-DirectoryContents $publishRoot $packageDirectory
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'LICENSE') -Destination $packageDirectory
Copy-Item -LiteralPath $linuxReadmePath -Destination (Join-Path $packageDirectory $readmeName)
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'THIRD-PARTY-NOTICES.md') -Destination $packageDirectory

$referencedLicenseRoot = Join-Path $packageDirectory 'third_party\licenses'
New-Item -ItemType Directory -Path $referencedLicenseRoot -Force | Out-Null
Copy-DirectoryContents (Join-Path $repositoryRoot 'third_party\licenses') $referencedLicenseRoot

$licenseRoot = Join-Path $packageDirectory 'licenses'
$sndfileLicenseRoot = Join-Path $licenseRoot 'libsndfile'
$soxrLicenseRoot = Join-Path $licenseRoot 'libsoxr'
$codecSourceRoot = Join-Path $licenseRoot 'codec-sources'
$dotnetRuntimeLicenseRoot = Join-Path $licenseRoot 'dotnet-runtime'
$aspnetCoreRuntimeLicenseRoot = Join-Path $licenseRoot 'aspnetcore-runtime'
$managedNugetLicenseRoot = Join-Path $licenseRoot 'managed-nuget'
if ($includeIpp) {
    Copy-DirectoryContents $ippLicenseRoot (Join-Path $licenseRoot 'intel-ipp')
}
New-Item -ItemType Directory -Path $sndfileLicenseRoot, $soxrLicenseRoot, $codecSourceRoot, $dotnetRuntimeLicenseRoot, $aspnetCoreRuntimeLicenseRoot, $managedNugetLicenseRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'third_party\libsndfile\COPYING.LGPL') -Destination $sndfileLicenseRoot
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'third_party\libsndfile\README.md') -Destination $sndfileLicenseRoot
Copy-Item -LiteralPath $sourceArchives.libsndfile -Destination $sndfileLicenseRoot
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'third_party\libsoxr\COPYING.LGPL') -Destination $soxrLicenseRoot
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'third_party\libsoxr\LICENCE') -Destination $soxrLicenseRoot
Copy-Item -LiteralPath (Join-Path $repositoryRoot 'third_party\libsoxr\README.md') -Destination $soxrLicenseRoot
Copy-Item -LiteralPath $soxrSourcePath -Destination $soxrLicenseRoot
foreach ($key in @('libogg', 'libvorbis', 'opus', 'flac')) {
    Copy-Item -LiteralPath $sourceArchives[$key] -Destination $codecSourceRoot
}

$cliAssetsPath = Join-Path $dotnetArtifactsRoot 'obj\VHSDecode.Cli\project.assets.json'
if (-not (Test-Path -LiteralPath $cliAssetsPath -PathType Leaf)) {
    throw "The CLI restore assets file is missing at $cliAssetsPath."
}

$cliAssets = Get-Content -LiteralPath $cliAssetsPath -Raw | ConvertFrom-Json -AsHashtable
$nugetPackageRoot = [string]$cliAssets['project']['restore']['packagesPath']
[string[]]$targetFrameworks = @($cliAssets['project']['frameworks'].Keys)
if ($targetFrameworks.Count -ne 1) {
    throw "Expected one CLI target framework, found $($targetFrameworks.Count)."
}

[string[]]$expectedManagedPackages = @(
    'AsyncIO/0.1.69',
    'Microsoft.Data.Sqlite.Core/11.0.0',
    'Microsoft.Extensions.ObjectPool/11.0.0',
    'NaCl.Net/0.1.13',
    'NetMQ/4.0.4.5',
    'SQLite/3.54.1',
    'SQLitePCLRaw.bundle_e_sqlite3/3.0.5',
    'SQLitePCLRaw.config.e_sqlite3/3.0.5',
    'SQLitePCLRaw.core/3.0.5',
    'SQLitePCLRaw.provider.e_sqlite3/3.0.5',
    'System.Security.Cryptography.Pkcs/11.0.0',
    'System.Security.Cryptography.Xml/11.0.0',
    'System.ServiceModel.Primitives/10.0.652802')
[string[]]$actualManagedPackages = @(
    $cliAssets['libraries'].GetEnumerator() |
        Where-Object { $_.Value['type'] -ceq 'package' } |
        ForEach-Object { $_.Key } |
        Sort-Object)
[object[]]$managedPackageDrift = @(
    Compare-Object `
        -ReferenceObject ($expectedManagedPackages | Sort-Object) `
        -DifferenceObject $actualManagedPackages `
        -CaseSensitive)
if ($managedPackageDrift.Count -ne 0) {
    throw "The restored CLI NuGet graph drifted from the licensed package manifest: $($managedPackageDrift | Out-String)"
}

foreach ($entry in $managedLicenseSources.GetEnumerator()) {
    $downloadedLicense = Get-VerifiedDownload $entry.Value
    Copy-Item -LiteralPath $downloadedLicense -Destination $managedNugetLicenseRoot
}

[object[]]$restoredManagedNoticeFiles = @(
    [pscustomobject]@{
        Identity = 'SQLite/3.54.1'
        Source = 'LICENSE.txt'
        Destination = 'SQLite-3.54.1-LICENSE.txt'
    },
    [pscustomobject]@{
        Identity = 'Microsoft.Extensions.ObjectPool/11.0.0'
        Source = 'THIRD-PARTY-NOTICES.TXT'
        Destination = 'Microsoft.Extensions.ObjectPool-11.0.0-THIRD-PARTY-NOTICES.txt'
    },
    [pscustomobject]@{
        Identity = 'System.Security.Cryptography.Pkcs/11.0.0'
        Source = 'THIRD-PARTY-NOTICES.TXT'
        Destination = 'System.Security.Cryptography.Pkcs-11.0.0-THIRD-PARTY-NOTICES.txt'
    },
    [pscustomobject]@{
        Identity = 'System.Security.Cryptography.Xml/11.0.0'
        Source = 'THIRD-PARTY-NOTICES.TXT'
        Destination = 'System.Security.Cryptography.Xml-11.0.0-THIRD-PARTY-NOTICES.txt'
    },
    [pscustomobject]@{
        Identity = 'System.ServiceModel.Primitives/10.0.652802'
        Source = 'LICENSE.TXT'
        Destination = 'Microsoft-dotnet-MIT.txt'
    },
    [pscustomobject]@{
        Identity = 'System.ServiceModel.Primitives/10.0.652802'
        Source = 'LICENSE.TXT'
        Destination = 'System.ServiceModel.Primitives-10.0.652802-LICENSE.txt'
    },
    [pscustomobject]@{
        Identity = 'System.ServiceModel.Primitives/10.0.652802'
        Source = 'THIRD-PARTY-NOTICES.TXT'
        Destination = 'System.ServiceModel.Primitives-10.0.652802-THIRD-PARTY-NOTICES.txt'
    })
foreach ($file in $restoredManagedNoticeFiles) {
    $separator = $file.Identity.LastIndexOf('/')
    $packageId = $file.Identity.Substring(0, $separator).ToLowerInvariant()
    $packageVersion = $file.Identity.Substring($separator + 1)
    $packageRoot = Join-Path $nugetPackageRoot (Join-Path $packageId $packageVersion)
    $sourcePath = Join-Path $packageRoot $file.Source
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
        throw "Restored package $($file.Identity) is missing $($file.Source)."
    }

    Copy-Item `
        -LiteralPath $sourcePath `
        -Destination (Join-Path $managedNugetLicenseRoot $file.Destination)
}

[string[]]$managedLicenseManifest = @(
    'Managed NuGet dependency license manifest',
    "This is the complete package graph restored for the $RuntimeIdentifier CLI publish.",
    '',
    'NetMQ 4.0.4.5',
    'License: LGPL-3.0 with the NetMQ static-linking exception',
    'Source commit: 42ac47eb11b02cadaa77fff1c8b3c5edabfc924f',
    'Source: https://github.com/zeromq/netmq/tree/42ac47eb11b02cadaa77fff1c8b3c5edabfc924f',
    'License file: NetMQ-4.0.4.5-COPYING.LESSER',
    'Corresponding source: NetMQ-42ac47eb11b02cadaa77fff1c8b3c5edabfc924f-source.tar.gz',
    'The archive keeps NetMQ.dll as a separate managed assembly.',
    '',
    'AsyncIO 0.1.69',
    'License: MPL-2.0',
    'Source commit from the package portable PDB SourceLink: 0b0cf4c65b049b2e483b172e530f4db970db25e4',
    'Source: https://github.com/somdoron/AsyncIO/tree/0b0cf4c65b049b2e483b172e530f4db970db25e4',
    'License file: MPL-2.0.txt',
    '',
    'NaCl.Net 0.1.13',
    'License: MPL-2.0',
    'Source tag commit: aee0c42faf09e7c4f4eea66a395aa77b2c30ce6d',
    'Source: https://github.com/somdoron/NaCl.net/tree/aee0c42faf09e7c4f4eea66a395aa77b2c30ce6d',
    'License file: MPL-2.0.txt',
    '',
    'Microsoft.Data.Sqlite.Core 11.0.0',
    'System.Security.Cryptography.Pkcs 11.0.0',
    'System.Security.Cryptography.Xml 11.0.0',
    'License: MIT',
    'Source commit: 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f',
    'Source: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f',
    'License file: Microsoft-dotnet-MIT.txt',
    'Package notices: System.Security.Cryptography.Pkcs-11.0.0-THIRD-PARTY-NOTICES.txt',
    '                 System.Security.Cryptography.Xml-11.0.0-THIRD-PARTY-NOTICES.txt',
    '',
    'Microsoft.Extensions.ObjectPool 11.0.0',
    'License: MIT',
    'Source commit: 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f',
    'Source: https://github.com/dotnet/dotnet/tree/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f',
    'License file: Microsoft-dotnet-MIT.txt',
    'Package notice: Microsoft.Extensions.ObjectPool-11.0.0-THIRD-PARTY-NOTICES.txt',
    '',
    'System.ServiceModel.Primitives 10.0.652802',
    'License: MIT',
    'Source commit: e9d8c1c2a051618689bc22ab263f6ff0f2493d64',
    'Source: https://github.com/dotnet/wcf/tree/e9d8c1c2a051618689bc22ab263f6ff0f2493d64',
    'License file: System.ServiceModel.Primitives-10.0.652802-LICENSE.txt',
    'Package notice: System.ServiceModel.Primitives-10.0.652802-THIRD-PARTY-NOTICES.txt',
    '',
    'SQLitePCLRaw.bundle_e_sqlite3 3.0.5',
    'SQLitePCLRaw.config.e_sqlite3 3.0.5',
    'SQLitePCLRaw.core 3.0.5',
    'SQLitePCLRaw.provider.e_sqlite3 3.0.5',
    'License: Apache-2.0',
    'Config source commit: 96043b8cff323f21919df86a431c136655d81b4a',
    'Core/provider source commit: ed046114d5a30534e13294d94d78eb73de896ad4',
    'Source: https://github.com/ericsink/SQLitePCL.raw',
    'License file: SQLitePCLRaw-3.0.5-LICENSE.txt',
    'Notice file: SQLitePCLRaw-3.0.5-NOTICE.txt',
    '',
    'SQLite 3.54.1',
    'License: Public Domain',
    'Source: https://sqlite.org/',
    'License file from the restored package: SQLite-3.54.1-LICENSE.txt')
[System.IO.File]::WriteAllLines(
    (Join-Path $managedNugetLicenseRoot 'MANIFEST.txt'),
    $managedLicenseManifest,
    [System.Text.UTF8Encoding]::new($false))
[string[]]$managedLicenseHashLines = @(
    Get-ChildItem -LiteralPath $managedNugetLicenseRoot -File |
        Sort-Object Name |
        ForEach-Object { "$(Get-Sha256 $_.FullName)  $($_.Name)" })
[System.IO.File]::WriteAllLines(
    (Join-Path $managedNugetLicenseRoot 'SHA256SUMS.txt'),
    $managedLicenseHashLines,
    [System.Text.UTF8Encoding]::new($false))

$runtimePackDestinations = [ordered]@{
    "Microsoft.NETCore.App.Runtime.$RuntimeIdentifier" = $dotnetRuntimeLicenseRoot
    "Microsoft.AspNetCore.App.Runtime.$RuntimeIdentifier" = $aspnetCoreRuntimeLicenseRoot
}
foreach ($entry in $runtimePackDestinations.GetEnumerator()) {
    [object[]]$matches = @(
        $cliAssets['project']['frameworks'][$targetFrameworks[0]]['downloadDependencies'] |
            Where-Object { $_['name'] -ceq $entry.Key }
    )
    if ($matches.Count -ne 1) {
        throw "Expected one restored runtime pack named $($entry.Key), found $($matches.Count)."
    }

    [string[]]$versionBounds = ([string]$matches[0]['version']).Trim('[', ']').Split(',')
    if ($versionBounds.Count -ne 2 -or
        $versionBounds[0].Trim() -cne $versionBounds[1].Trim()) {
        throw "Runtime pack $($entry.Key) is not pinned to one exact version."
    }

    $runtimePackRoot = Join-Path $nugetPackageRoot (
        Join-Path $entry.Key.ToLowerInvariant() $versionBounds[0].Trim())
    [System.IO.FileInfo[]]$runtimePackFiles = @(Get-ChildItem -LiteralPath $runtimePackRoot -File)
    $runtimePackNoticeNames = [ordered]@{
        'LICENSE.TXT' = 'LICENSE.txt'
        'THIRD-PARTY-NOTICES.TXT' = 'ThirdPartyNotices.txt'
    }
    foreach ($name in $runtimePackNoticeNames.GetEnumerator()) {
        [System.IO.FileInfo[]]$source = @(
            $runtimePackFiles | Where-Object { $_.Name -ieq $name.Key }
        )
        if ($source.Count -ne 1) {
            throw "Runtime pack $($entry.Key) is missing $($name.Key)."
        }

        Copy-Item -LiteralPath $source[0].FullName -Destination (Join-Path $entry.Value $name.Value)
    }
}

[string[]]$sourceHashLines = @(
    foreach ($entry in $sources.GetEnumerator()) {
        "$($entry.Value.Sha256)  $($entry.Value.FileName)"
    }
    foreach ($entry in $managedLicenseSources.GetEnumerator()) {
        "$($entry.Value.Sha256)  $($entry.Value.FileName)"
    }
    "$soxrSourceSha256  $(Split-Path -Leaf $soxrSourcePath)"
    if ($includeIpp) {
        foreach ($package in $ippConfiguration.packages) {
            "$($package.sha256)  $($package.fileName)"
        }
    }
)
[System.IO.File]::WriteAllLines(
    (Join-Path $licenseRoot 'SOURCE-SHA256SUMS.txt'),
    $sourceHashLines,
    [System.Text.UTF8Encoding]::new($false))

$maximumSndfileGlibc = Get-MaximumGlibcSymbolVersion $sndfileStagePath
$maximumSoxrGlibc = Get-MaximumGlibcSymbolVersion $soxrStagePath
$fullTestSuiteRun = -not $SkipTests.IsPresent
$nativeSidecarsRebuilt = -not $SkipNativeBuild.IsPresent
$glibcCeilingEnforced = -not $AllowNewerGlibc.IsPresent
[string[]]$provenance = @(
    "vhs-decode-dotnet $RuntimeIdentifier build provenance",
    'Repository: https://github.com/JunliangRen/vhs-decode-dotnet',
    "Source commit: $sourceCommit",
    "Working tree dirty: $($workingTreeDirty.ToString().ToLowerInvariant())",
    "Full test suite run: $($fullTestSuiteRun.ToString().ToLowerInvariant())",
    "Native sidecars rebuilt: $($nativeSidecarsRebuilt.ToString().ToLowerInvariant())",
    "Release glibc ceiling enforced: $($glibcCeilingEnforced.ToString().ToLowerInvariant())",
    "Host glibc: $hostGlibc",
    "Release glibc ceiling: $maximumReleaseGlibc",
    "libsndfile maximum GLIBC symbol version: $maximumSndfileGlibc",
    "libsoxr maximum GLIBC symbol version: $maximumSoxrGlibc",
    "Pinned .NET SDK: $expectedSdk",
    "Runtime identifier: $RuntimeIdentifier",
    'Self-contained: true',
    'Single-file: false',
    'ReadyToRun: false',
    'Trimmed: false',
    'DSP release contract: exact',
    "Every shipped ELF audited: GLIBC <= $maximumPackageGlibc, GLIBCXX <= 3.4.29, CXXABI <= 1.3.13, GCC <= 4.2.0",
    'Native codecs linked into libsndfile: libogg 1.3.5, libvorbis 1.3.7, opus 1.4, FLAC 1.4.2',
    'libsoxr source commit: a66f3eeeeb62a32403ff143b756eed92b1ec6b62')
if ($includeIpp) {
    $provenance += @(
        'Default VHS/LD DSP backend: ipp-fast when available (static PIC sequential IPP, system libstdc++)'
        "IPP package version: $($ippManifest.packageVersion); library version: $($ippManifest.runtimeVersion)"
        "IPP bridge SHA256: $($ippManifest.bridgeSha256)")
}
else {
    $provenance += 'Default VHS DSP backend: armpl-fast with an external ArmPL runtime, exact otherwise'
}
[System.IO.File]::WriteAllLines(
    (Join-Path $packageDirectory 'BUILD-PROVENANCE.txt'),
    $provenance,
    [System.Text.UTF8Encoding]::new($false))

foreach ($name in @('decode', 'vhs-decode', 'cvbs-decode', 'ld-decode', 'hifi-decode')) {
    Invoke-Native chmod @('0755', (Join-Path $packageDirectory $name))
}
