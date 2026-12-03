if (-not [OperatingSystem]::IsLinux()) {
    throw 'This release builder must run on glibc Linux.'
}
if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne $architecture) {
    throw "Run the $RuntimeIdentifier release builder on native $architecture Linux."
}

foreach ($command in @(
    'cmake',
    'ninja',
    'gcc',
    'g++',
    'pkg-config',
    'python3',
    'tar',
    'gzip',
    'getconf',
    'readelf',
    'nm',
    'strip',
    'ldd',
    'chmod',
    'git',
    'ffmpeg',
    'ffprobe',
    'dotnet')) {
    Assert-Command $command
}

[string[]]$glibcOutput = Invoke-Native getconf @('GNU_LIBC_VERSION') -CaptureOutput
if ($glibcOutput.Count -ne 1) {
    throw "This release builder requires glibc; getconf returned '$($glibcOutput -join ' ')'."
}
$glibcMatch = [System.Text.RegularExpressions.Regex]::Match(
    $glibcOutput[0],
    '^glibc\s+(\d+\.\d+)$',
    [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
if (-not $glibcMatch.Success) {
    throw "This release builder requires glibc; getconf returned '$($glibcOutput -join ' ')'."
}
$hostGlibc = [Version]$glibcMatch.Groups[1].Value
if (-not $AllowNewerGlibc -and $hostGlibc -gt $maximumReleaseGlibc) {
    throw "Host glibc $hostGlibc is newer than the release ceiling $maximumReleaseGlibc. Use Ubuntu 22.04, or -AllowNewerGlibc only for non-release validation."
}
if ($AllowNewerGlibc -and $hostGlibc -gt $maximumReleaseGlibc) {
    Write-Warning "Building on glibc $hostGlibc. This output is for validation and is not certified for the Ubuntu 22.04 / glibc 2.35 release baseline."
}

if (-not (Test-Path -LiteralPath $linuxReadmePath -PathType Leaf)) {
    throw "Linux release documentation is missing: $linuxReadmePath"
}
if (-not (Test-Path -LiteralPath $soxrSourcePath -PathType Leaf)) {
    throw "Bundled libsoxr source archive is missing: $soxrSourcePath"
}
Assert-Sha256 $soxrSourcePath $soxrSourceSha256

Invoke-Native ffmpeg @('-version')
Invoke-Native ffprobe @('-version')

[string[]]$sourceCommitOutput = Invoke-Native git @(
    '-c', "safe.directory=$repositoryRoot",
    '-C', $repositoryRoot, 'rev-parse', 'HEAD') -CaptureOutput
if ($sourceCommitOutput.Count -ne 1 -or
    $sourceCommitOutput[0] -notmatch '^[0-9a-f]{40}$') {
    throw "Could not resolve one full source commit from $repositoryRoot."
}
$sourceCommit = $sourceCommitOutput[0]
[string[]]$workingTreeStatus = @(
    Invoke-Native git @(
        '-c', "safe.directory=$repositoryRoot",
        '-C', $repositoryRoot, 'status', '--porcelain', '--untracked-files=normal') -CaptureOutput
)
$workingTreeDirty = $workingTreeStatus.Count -ne 0

$workRoot = Reset-Directory $workRoot
New-Item -ItemType Directory -Path $downloadRoot -Force | Out-Null
New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null
$sourceRoot = Join-Path $workRoot 'sources'
$buildRoot = Join-Path $workRoot 'build'
$prefixRoot = Join-Path $workRoot 'prefix'
$dotnetArtifactsRoot = Join-Path $workRoot 'dotnet-artifacts'
New-Item -ItemType Directory -Path $sourceRoot, $buildRoot, $prefixRoot -Force | Out-Null
