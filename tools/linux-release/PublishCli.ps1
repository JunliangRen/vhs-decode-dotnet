$expectedSdk = (Get-Content -LiteralPath (Join-Path $repositoryRoot 'global.json') -Raw |
    ConvertFrom-Json).sdk.version
$actualSdk = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0 -or $actualSdk -cne $expectedSdk) {
    throw "Expected .NET SDK $expectedSdk, but dotnet resolved $actualSdk."
}
Invoke-Native dotnet @('--info')

$previousIppRequirement = $env:VHSDECODE_REQUIRE_IPP
$env:VHSDECODE_REQUIRE_IPP = if ($includeIpp) { '1' } else { $null }
$testTargets = @($solutionPath)
$testRuntime = @()
if (-not $includeIpp) {
    $testTargets = @(
        (Join-Path $repositoryRoot 'tests/VHSDecode.Managed.Tests/VHSDecode.Managed.Tests.csproj'),
        (Join-Path $repositoryRoot 'tests/VHSDecode.Tests/VHSDecode.Tests.csproj'))
    $testRuntime = @('--runtime', $RuntimeIdentifier)
}
try {
    foreach ($testTarget in $testTargets) {
        Invoke-Native dotnet (@('restore', $testTarget, '--artifacts-path', $dotnetArtifactsRoot) + $testRuntime)
        Invoke-Native dotnet (@(
            'build', $testTarget,
            '--configuration', 'Release',
            '--no-restore',
            '--artifacts-path', $dotnetArtifactsRoot) + $testRuntime)
    }
    if (-not $SkipTests) {
        $suiteParameters = @{
            Suite = 'Linux'
            ResultsDirectory = Join-Path $artifactsRoot "test-results\$RuntimeIdentifier"
            ArtifactsPath = $dotnetArtifactsRoot
        }
        if ($testRuntime.Count -gt 0) {
            $suiteParameters.RuntimeIdentifier = $RuntimeIdentifier
        }
        & (Join-Path $scriptDirectory 'run-verification-suite.ps1') @suiteParameters
    }
    else {
        Write-Warning 'Skipping the full test suite. This output is not release-certified.'
    }
}
finally {
    $env:VHSDECODE_REQUIRE_IPP = $previousIppRequirement
}

Invoke-Native dotnet @(
    'restore', $cliProjectPath,
    '--runtime', $RuntimeIdentifier,
    '-p:SelfContained=true',
    '--artifacts-path', $dotnetArtifactsRoot)
$publishRoot = Reset-Directory $publishRoot
Invoke-Native dotnet @(
    'publish', $cliProjectPath,
    '--configuration', 'Release',
    '--runtime', $RuntimeIdentifier,
    '--self-contained', 'true',
    '--no-restore',
    '--artifacts-path', $dotnetArtifactsRoot,
    '-p:PublishSingleFile=false', '-p:PublishReadyToRun=false', '-p:PublishTrimmed=false',
    '-p:DebugType=None', '-p:DebugSymbols=false',
    '--output', $publishRoot)

foreach ($name in @('decode', 'vhs-decode', 'cvbs-decode', 'ld-decode', 'hifi-decode')) {
    Invoke-Native chmod @('0755', (Join-Path $publishRoot $name))
}
Assert-PublishLayout $publishRoot
