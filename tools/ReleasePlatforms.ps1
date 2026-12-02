function Get-ReleasePlatform {
    param(
        [Parameter(Mandatory)][string]$RuntimeIdentifier,
        [Parameter(Mandatory)][ValidateSet('CliPackage', 'RealtimeLibrary')][string]$Product)

    $path = Join-Path $PSScriptRoot 'ReleasePlatforms.props'
    $manifest = [xml](Get-Content -LiteralPath $path -Raw)
    $platform = @($manifest.Project.ItemGroup.ReleasePlatform | Where-Object {
        $value = $_.GetAttribute($Product)
        $_.GetAttribute('Include') -ceq $RuntimeIdentifier -and $value -and
            ($Product -cne 'CliPackage' -or $value -ceq 'true')
    })
    if ($platform.Count -ne 1) {
        throw "Expected one ${Product} platform for $RuntimeIdentifier in $path."
    }

    return $platform[0]
}
