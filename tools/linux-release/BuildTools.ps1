function Invoke-Native {
    param(
        [Parameter(Mandatory)]
        [string]$FilePath,

        [string[]]$Arguments = @(),

        [switch]$CaptureOutput
    )

    Write-Host ">> $FilePath $($Arguments -join ' ')"
    if ($CaptureOutput) {
        [string[]]$commandOutput = @(& $FilePath @Arguments 2>&1 | ForEach-Object { [string]$_ })
        $exitCode = $LASTEXITCODE
        if ($exitCode -ne 0) {
            $commandOutput | ForEach-Object { Write-Host $_ }
            throw "$FilePath failed with exit code $exitCode."
        }

        return $commandOutput
    }

    & $FilePath @Arguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "$FilePath failed with exit code $exitCode."
    }
}

function Assert-Command {
    param([Parameter(Mandatory)][string]$Name)

    if ($null -eq (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required command '$Name' was not found on PATH."
    }
}

function Assert-PathUnderArtifacts {
    param([Parameter(Mandatory)][string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $fullArtifactsRoot = [System.IO.Path]::GetFullPath($artifactsRoot)
    $prefix = $fullArtifactsRoot.TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    $comparison = if ([OperatingSystem]::IsWindows()) {
        [StringComparison]::OrdinalIgnoreCase
    }
    else {
        [StringComparison]::Ordinal
    }

    if ($fullPath -eq $fullArtifactsRoot -or -not $fullPath.StartsWith($prefix, $comparison)) {
        throw "Refusing to modify a path outside an artifacts subdirectory: $fullPath"
    }

    return $fullPath
}

function Reset-Directory {
    param([Parameter(Mandatory)][string]$Path)

    $fullPath = Assert-PathUnderArtifacts $Path
    if (Test-Path -LiteralPath $fullPath) {
        Remove-Item -LiteralPath $fullPath -Recurse -Force
    }
    New-Item -ItemType Directory -Path $fullPath -Force | Out-Null
    return $fullPath
}

function Get-Sha256 {
    param([Parameter(Mandatory)][string]$Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-TextSha256 {
    param([Parameter(Mandatory)][string]$Text)

    $bytes = [System.Text.UTF8Encoding]::new($false).GetBytes($Text)
    return [Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
}

function Assert-Sha256 {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Expected
    )

    $actual = Get-Sha256 $Path
    if ($actual -cne $Expected.ToLowerInvariant()) {
        throw "SHA-256 mismatch for ${Path}: expected $Expected, got $actual."
    }
}

function Get-VerifiedDownload {
    param([Parameter(Mandatory)]$Source)

    New-Item -ItemType Directory -Path $downloadRoot -Force | Out-Null
    $destination = Join-Path $downloadRoot $Source.FileName
    if (Test-Path -LiteralPath $destination -PathType Leaf) {
        try {
            Assert-Sha256 $destination $Source.Sha256
            Write-Host "Using verified cached source: $destination"
            return $destination
        }
        catch {
            Remove-Item -LiteralPath $destination -Force
        }
    }

    $temporaryPath = "$destination.download"
    if (Test-Path -LiteralPath $temporaryPath) {
        Remove-Item -LiteralPath $temporaryPath -Force
    }

    Write-Host "Downloading $($Source.Url)"
    Invoke-WebRequest `
        -Uri $Source.Url `
        -OutFile $temporaryPath `
        -ConnectionTimeoutSeconds 30 `
        -OperationTimeoutSeconds 300 `
        -MaximumRetryCount 2 `
        -RetryIntervalSec 5
    Assert-Sha256 $temporaryPath $Source.Sha256
    Move-Item -LiteralPath $temporaryPath -Destination $destination
    return $destination
}

function Expand-TarSource {
    param(
        [Parameter(Mandatory)][string]$Archive,
        [Parameter(Mandatory)][string]$Destination
    )

    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Invoke-Native tar @('-xf', $Archive, '-C', $Destination)
}

function Expand-NormalizedZip {
    param(
        [Parameter(Mandatory)][string]$Archive,
        [Parameter(Mandatory)][string]$Destination
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    $destinationFullPath = [System.IO.Path]::GetFullPath($Destination)
    $destinationPrefix = $destinationFullPath.TrimEnd(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Archive)
    try {
        foreach ($entry in $zip.Entries) {
            $normalizedName = $entry.FullName.Replace('\', '/')
            if ([string]::IsNullOrWhiteSpace($normalizedName)) {
                continue
            }
            if (
                $normalizedName.StartsWith('/', [StringComparison]::Ordinal) -or
                $normalizedName -match '(^|/)\.\.(/|$)'
            ) {
                throw "Unsafe ZIP entry: $($entry.FullName)"
            }

            $relativePath = $normalizedName.Replace(
                '/',
                [System.IO.Path]::DirectorySeparatorChar)
            $targetPath = [System.IO.Path]::GetFullPath(
                (Join-Path $destinationFullPath $relativePath))
            if (-not $targetPath.StartsWith($destinationPrefix, [StringComparison]::Ordinal)) {
                throw "ZIP entry escapes the extraction root: $($entry.FullName)"
            }

            if ($normalizedName.EndsWith('/', [StringComparison]::Ordinal)) {
                New-Item -ItemType Directory -Path $targetPath -Force | Out-Null
                continue
            }

            $parent = Split-Path -Parent $targetPath
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
            $inputStream = $entry.Open()
            try {
                $outputStream = [System.IO.File]::Open(
                    $targetPath,
                    [System.IO.FileMode]::Create,
                    [System.IO.FileAccess]::Write,
                    [System.IO.FileShare]::None)
                try {
                    $inputStream.CopyTo($outputStream)
                }
                finally {
                    $outputStream.Dispose()
                }
            }
            finally {
                $inputStream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Invoke-CMakeConfigure {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Build,
        [string[]]$Options = @()
    )

    Invoke-Native cmake (@(
        '-S', $Source,
        '-B', $Build,
        '-G', 'Ninja',
        '-DCMAKE_POLICY_VERSION_MINIMUM=3.5',
        '-DCMAKE_BUILD_TYPE=Release'
    ) + $Options)
}

function Invoke-CMakeBuildAndInstall {
    param([Parameter(Mandatory)][string]$Build)

    Invoke-Native cmake @('--build', $Build, '--parallel', [string]$jobs)
    Invoke-Native cmake @('--install', $Build)
}
