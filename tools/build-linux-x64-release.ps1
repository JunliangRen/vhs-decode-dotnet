[CmdletBinding()]
param(
    [switch]$SkipNativeBuild,
    [switch]$SkipTests,
    [switch]$AllowNewerGlibc
)

& (Join-Path $PSScriptRoot 'build-linux-release.ps1') -RuntimeIdentifier linux-x64 @PSBoundParameters
