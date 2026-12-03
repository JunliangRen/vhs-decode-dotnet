Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$runner = Join-Path $PSScriptRoot '../run-verification-suite.ps1'
$windowsResults = 'artifacts/test-results/windows'
$linuxResults = 'artifacts/test-results/linux-arm64'
$realtimeResults = 'realtime-results'
$windows = @(& $runner -Suite Windows -ResultsDirectory $windowsResults -PlanOnly)
$linux = @(& $runner -Suite Linux -RuntimeIdentifier linux-arm64 -ResultsDirectory $linuxResults -PlanOnly)
$windowsIsa = @(& $runner -Suite WindowsIsa -PlanOnly)
$realtime = @(& $runner -Suite RealtimeNative -RuntimeIdentifier linux-arm64 -ResultsDirectory $realtimeResults -PlanOnly)

if ($windows.Count -ne 2 -or $linux.Count -ne 2 -or $realtime.Count -ne 1) {
    throw 'Full suites must select both test projects and the Realtime gate must select just integration.'
}
function Test-ArgumentPair($case, [string]$argument, [string]$value) {
    $index = [Array]::IndexOf($case.Arguments, $argument)
    return $index -ge 0 -and $index + 1 -lt $case.Arguments.Count -and $case.Arguments[$index + 1] -eq $value
}
function Assert-FullTestPlan($case, [string]$results) {
    foreach ($flag in @('--no-build', '--no-restore', '--report-trx')) {
        if ($case.Arguments -notcontains $flag) {
            throw "'$($case.Name)' is missing $flag."
        }
    }

    if (-not (Test-ArgumentPair $case '--configuration' 'Release') -or
        -not (Test-ArgumentPair $case '--timeout' '15m') -or
        -not (Test-ArgumentPair $case '--results-directory' $results) -or
        -not (Test-ArgumentPair $case '--results-directory-layout' 'per-module')) {
        throw "'$($case.Name)' must run in Release with a 15m timeout and write per-module reports under '$results'."
    }
}
foreach ($case in $windows) {
    Assert-FullTestPlan $case $windowsResults
}
foreach ($case in $linux) {
    Assert-FullTestPlan $case $linuxResults
}
foreach ($case in @($windows[0], $linux[0])) {
    $project = [IO.Path]::GetFileName($case.Arguments[2])
    if ($project -ne 'VHSDecode.Managed.Tests.csproj' -or $case.Environment.Count -ne 0 -or
        @($case.Arguments -like '--filter*').Count -ne 0) {
        throw 'The standalone managed gates must run the entire project without a native capability requirement.'
    }
}
if (-not (Test-ArgumentPair $linux[0] '--runtime' 'linux-arm64') -or
    -not (Test-ArgumentPair $linux[1] '--runtime' 'linux-arm64') -or
    @($linux[1].Arguments -eq '--filter-not-method').Count -ne 18) {
    throw 'Both full Linux test projects need the requested target, with method-only frozen-bit exclusions in integration.'
}
if ($windowsIsa.Count -lt 37 -or ($windowsIsa | Where-Object { -not $_.Environment.Count })) {
    throw 'Each Windows ISA case must preserve its explicit feature toggle or requirement.'
}
$ippScalar = $windowsIsa | Where-Object Name -eq 'IPP Super-Gaussian scalar fallback tests'
if ($null -eq $ippScalar -or $ippScalar.Environment.VHSDECODE_REQUIRE_IPP -ne '1' -or
    $ippScalar.Environment.DOTNET_EnableHWIntrinsic -ne '0') {
    throw 'The IPP scalar test must require the native bridge while managed hardware intrinsics are disabled.'
}
if (-not (Test-ArgumentPair $realtime[0] '--runtime' 'linux-arm64') -or
    -not (Test-ArgumentPair $realtime[0] '--minimum-expected-tests' '70') -or
    $realtime[0].Arguments -contains '--no-build') {
    throw 'The required Realtime gate must build and exercise the requested native RID.'
}

# Record the environment visible to dotnet without launching a real subprocess.
$calls = [Collections.Generic.List[object]]::new()
$exitCode = 0
function dotnet {
    $calls.Add([pscustomobject]@{
        Ipp = [Environment]::GetEnvironmentVariable('VHSDECODE_REQUIRE_IPP')
        Realtime = [Environment]::GetEnvironmentVariable('VHSDECODE_REQUIRE_REALTIME')
    })
    $global:LASTEXITCODE = $exitCode
}
$priorIpp = [Environment]::GetEnvironmentVariable('VHSDECODE_REQUIRE_IPP')
$priorRealtime = [Environment]::GetEnvironmentVariable('VHSDECODE_REQUIRE_REALTIME')
try {
    [Environment]::SetEnvironmentVariable('VHSDECODE_REQUIRE_IPP', 'caller')
    [Environment]::SetEnvironmentVariable('VHSDECODE_REQUIRE_REALTIME', [NullString]::Value)
    & $runner -Suite Windows -ResultsDirectory $windowsResults

    if ($calls.Count -ne 2 -or $calls[0].Ipp -ne 'caller' -or $null -ne $calls[0].Realtime -or
        $calls[1].Ipp -ne '1' -or $calls[1].Realtime -ne '1' -or
        $env:VHSDECODE_REQUIRE_IPP -ne 'caller' -or $null -ne $env:VHSDECODE_REQUIRE_REALTIME) {
        throw 'Required capabilities must be scoped to the test invocation and caller values must be restored.'
    }

    $exitCode = 23
    $failure = $null
    try {
        & $runner -Suite RealtimeNative -RuntimeIdentifier linux-arm64 -ResultsDirectory $realtimeResults
    }
    catch {
        $failure = $_
    }
    if ($null -eq $failure -or $failure.Exception.Message -notlike '*dotnet exit 23*' -or
        $calls.Count -ne 3 -or $calls[2].Ipp -ne 'caller' -or $calls[2].Realtime -ne '1' -or
        $env:VHSDECODE_REQUIRE_IPP -ne 'caller' -or $null -ne $env:VHSDECODE_REQUIRE_REALTIME) {
        throw 'A failing native test invocation must propagate the failure and restore the caller environment.'
    }
}
finally {
    [Environment]::SetEnvironmentVariable('VHSDECODE_REQUIRE_IPP', ($priorIpp ?? [NullString]::Value))
    [Environment]::SetEnvironmentVariable('VHSDECODE_REQUIRE_REALTIME', ($priorRealtime ?? [NullString]::Value))
    $global:LASTEXITCODE = 0
}
Write-Host 'Verification suite selection and capability scoping passed.'
