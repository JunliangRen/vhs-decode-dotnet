[CmdletBinding()]
param(
    [string]$RuntimeIdentifier = 'linux-x64',
    [switch]$SkipNativeBuild,
    [switch]$SkipTests,
    [switch]$AllowNewerGlibc
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptDirectory = Split-Path -Parent $PSCommandPath
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $scriptDirectory '..'))
$artifactsRoot = Join-Path $repositoryRoot 'artifacts'
. (Join-Path $scriptDirectory 'ReleasePlatforms.ps1')
$platform = Get-ReleasePlatform -RuntimeIdentifier $RuntimeIdentifier -Product CliPackage
if (-not $RuntimeIdentifier.StartsWith('linux-', [StringComparison]::Ordinal)) {
    throw "This builder supports only glibc Linux release platforms."
}
$includeIpp = $RuntimeIdentifier -eq 'linux-x64'
$architecture = if ($includeIpp) { 'X64' } else { 'Arm64' }
$elfMachine = if ($includeIpp) { 'Advanced Micro Devices X86-64' } else { 'AArch64' }
$readmeName = "README-$($RuntimeIdentifier.ToUpperInvariant()).md"
$workRoot = Join-Path $artifactsRoot "$RuntimeIdentifier-release-build"
$downloadRoot = Join-Path $artifactsRoot "downloads\$RuntimeIdentifier"
$nativeStage = Join-Path $artifactsRoot "native\Release\$RuntimeIdentifier"
$publishRoot = Join-Path $artifactsRoot "publish\$RuntimeIdentifier"
$releaseRoot = Join-Path $artifactsRoot 'release'
$packageName = "vhs-decode-dotnet-$RuntimeIdentifier"
$archivePath = Join-Path $releaseRoot "$packageName.tar.gz"
$archiveHashPath = "$archivePath.sha256"
$solutionPath = Join-Path $repositoryRoot 'VHSDecodeDotNet.slnx'
$cliProjectPath = Join-Path $repositoryRoot 'src\VHSDecode.Cli\VHSDecode.Cli.csproj'
$linuxReadmePath = Join-Path $repositoryRoot "docs\$($RuntimeIdentifier.ToUpperInvariant().Replace('-', '_')).md"
$maximumReleaseGlibc = [Version]$platform.GetAttribute('LinuxGlibc')
$jobs = [Math]::Max(1, [Environment]::ProcessorCount)
Set-Location -LiteralPath $repositoryRoot

# The stages run in order in the builder's scope and share the paths above.
. (Join-Path $scriptDirectory 'linux-release/PinnedSources.ps1')
. (Join-Path $scriptDirectory 'linux-release/BuildTools.ps1')
. (Join-Path $scriptDirectory 'linux-release/PackageAudit.ps1')
. (Join-Path $scriptDirectory 'linux-release/PackageSmoke.ps1')
. (Join-Path $scriptDirectory 'linux-release/PrepareBuild.ps1')
. (Join-Path $scriptDirectory 'linux-release/BuildNative.ps1')
. (Join-Path $scriptDirectory 'linux-release/PublishCli.ps1')
. (Join-Path $scriptDirectory 'linux-release/StageDistribution.ps1')

Assert-PublishLayout $packageDirectory -RequireDistributionMetadata

New-ReproducibleArchive $packageDirectory $archivePath
$firstArchiveHash = Get-Sha256 $archivePath
New-ReproducibleArchive $packageDirectory $archivePath
$secondArchiveHash = Get-Sha256 $archivePath
if ($firstArchiveHash -cne $secondArchiveHash) {
    throw "Repeated tar creation was not deterministic: $firstArchiveHash versus $secondArchiveHash."
}
[System.IO.File]::WriteAllText(
    $archiveHashPath,
    "$secondArchiveHash  $(Split-Path -Leaf $archivePath)`n",
    [System.Text.UTF8Encoding]::new($false))

Invoke-FinalTarSmoke $archivePath

$archive = Get-Item -LiteralPath $archivePath
Write-Host "$RuntimeIdentifier release archive verified: $($archive.FullName) ($($archive.Length) bytes)"
Write-Host "SHA-256: $secondArchiveHash"
