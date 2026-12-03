[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Windows', 'Linux', 'WindowsIsa', 'RealtimeNative')]
    [string]$Suite,
    [string]$RuntimeIdentifier,
    [string]$ResultsDirectory,
    [string]$ArtifactsPath,
    [switch]$PlanOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projects = @{
    Managed = Join-Path $repo 'tests/VHSDecode.Managed.Tests/VHSDecode.Managed.Tests.csproj'
    Integration = Join-Path $repo 'tests/VHSDecode.Tests/VHSDecode.Tests.csproj'
}
$selections = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'verification-suites.json') |
    ConvertFrom-Json -AsHashtable
$timeout = switch ($Suite) {
    WindowsIsa { '5m' }
    RealtimeNative { '10m' }
    default { '15m' }
}
if ($Suite -ne 'WindowsIsa' -and -not $ResultsDirectory) {
    throw "Set -ResultsDirectory to collect the $Suite TRX reports."
}
if ($Suite -eq 'RealtimeNative' -and -not $RuntimeIdentifier) {
    throw 'Set -RuntimeIdentifier to select and verify the native Realtime library.'
}

foreach ($test in $selections[$Suite]) {
    [string[]]$arguments = @(
        'test', '--project', $projects[$test.project], '--configuration', 'Release',
        '--timeout', $timeout, '--minimum-expected-tests', [string]$test.minimumTests)
    if ($Suite -ne 'RealtimeNative') {
        $arguments += @('--no-build', '--no-restore')
    }
    if ($RuntimeIdentifier) {
        $arguments += @('--runtime', $RuntimeIdentifier)
    }
    if ($ArtifactsPath) {
        $arguments += @('--artifacts-path', $ArtifactsPath)
    }
    if ($ResultsDirectory) {
        $arguments += @('--results-directory', $ResultsDirectory, '--report-trx',
            '--results-directory-layout', 'per-module')
    }
    if ($test.ContainsKey('selection')) {
        $arguments += $test.selection
    }

    $environment = @{}
    if ($test.ContainsKey('environment')) {
        $environment = $test.environment
    }
    if ($PlanOnly) {
        [pscustomobject]@{ Name = $test.name; Arguments = $arguments; Environment = $environment }
        continue
    }

    $previous = @{}
    Write-Host "Running $($test.name)"
    try {
        foreach ($variable in $environment.Keys) {
            $previous[$variable] = [Environment]::GetEnvironmentVariable($variable)
            [Environment]::SetEnvironmentVariable($variable, $environment[$variable])
        }
        & dotnet @arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Verification failed in '$($test.name)' (dotnet exit $LASTEXITCODE)."
        }
    }
    finally {
        foreach ($variable in $previous.Keys) {
            [Environment]::SetEnvironmentVariable($variable, ($previous[$variable] ?? [NullString]::Value))
        }
    }
}
