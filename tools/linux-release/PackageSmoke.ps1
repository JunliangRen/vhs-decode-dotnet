$expectedSmokeHashes = [ordered]@{
    Input = 'b92d1a345f7807850b0a6a45478275f5d6cb2fd9fd1062f2e49cc7ac7e677c98'
    Tbc = 'e2a6d06c5814946f756e3edb25aca0c8d4ae5d08bf0f451aa644edad6f0005b1'
    # Schema and canonical SQL are frozen from the released 3.53.4 fixture.
    DatabaseSchema = '1029f249952c8aaf1ecec69aeb35df90ed4a1725864f8a708d102fccd8d590b7'
    DatabaseSql = 'ae57400c2d87e46da8cac8d50a81b6b3d3995381444132da43b3eedae863532c'
    PortableJson = '44fe0da6b5ea1a0254c9807517c95f35610ef894af84fac6db73b439c574a784'
}

function Write-PalCvbsSmokeSignal {
    param([Parameter(Mandatory)][string]$Path)

    if ($null -eq ('VhsDecodeLinuxRelease.PalCvbsSmokeSignal' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.IO;

namespace VhsDecodeLinuxRelease
{
    public static class PalCvbsSmokeSignal
    {
        private const int LineLength = 2560;
        private const int TotalLines = 2003;
        private const short Sync = 2000;
        private const short Blank = 10000;
        private static readonly short[] BurstOffsets =
        {
            0, 547, 837, 735, 286, -297, -741, -835, -538
        };

        public static void Write(string path)
        {
            var samples = new short[LineLength];
            var bytes = new byte[LineLength * sizeof(short)];
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            for (int lineNumber = 0; lineNumber < TotalLines; lineNumber++)
            {
                int relative = lineNumber - 10;
                int fieldLine = relative >= 0 ? relative % 313 : -1;
                if (fieldLine >= 0 && fieldLine <= 7)
                {
                    FillVerticalLine(samples, fieldLine);
                }
                else
                {
                    FillRegularLine(samples, lineNumber);
                }

                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        private static void FillRegularLine(short[] line, int lineNumber)
        {
            Array.Fill(line, Blank);
            Fill(line, 0, 188, Sync);

            for (int i = 224; i < 324; i++)
            {
                line[i] = (short)(Blank + BurstOffsets[(i - 224) % BurstOffsets.Length]);
            }

            for (int i = 400; i < LineLength; i++)
            {
                int horizontalPhase = (i - 400) % 320;
                int horizontal = horizontalPhase < 160
                    ? -900 + ((horizontalPhase * 1800) / 160)
                    : 900 - (((horizontalPhase - 160) * 1800) / 160);
                int vertical = -300 + (((lineNumber % 47) * 600) / 46);
                line[i] = (short)(13500 + horizontal + vertical);
            }
        }

        private static void FillVerticalLine(short[] line, int fieldLine)
        {
            Array.Fill(line, Blank);
            switch (fieldLine)
            {
                case 0:
                case 1:
                case 2:
                case 6:
                case 7:
                    Fill(line, 0, 94, Sync);
                    Fill(line, 1280, 94, Sync);
                    break;
                case 3:
                case 4:
                    Fill(line, 0, 1092, Sync);
                    Fill(line, 1280, 1092, Sync);
                    break;
                case 5:
                    Fill(line, 0, 1092, Sync);
                    Fill(line, 1280, 94, Sync);
                    break;
            }
        }

        private static void Fill(short[] line, int start, int length, short value)
        {
            Array.Fill(line, value, start, length);
        }
    }
}
'@
    }

    [VhsDecodeLinuxRelease.PalCvbsSmokeSignal]::Write($Path)
}

function Get-NormalizedRuntimeText {
    param([Parameter(Mandatory)][string[]]$Lines)

    return (($Lines | ForEach-Object {
        $_ `
            -replace '^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},\d{3} - ', '' `
            -replace 'Took \d+(?:\.\d+)? seconds', 'Took <elapsed> seconds' `
            -replace '\(\d+(?:\.\d+)? FPS post-setup\)', '(<fps> FPS post-setup)'
    }) -join "`n").Trim()
}

function Invoke-FinalTarSmoke {
    param([Parameter(Mandatory)][string]$Archive)

    $smokeRoot = Reset-Directory (Join-Path $workRoot 'final-tar-smoke')
    Invoke-Native tar @('-xzf', $Archive, '-C', $smokeRoot)
    $packageRoot = Join-Path $smokeRoot $packageName
    Assert-PublishLayout $packageRoot -RequireDistributionMetadata
    $rfVerifier = if ($includeIpp) { 'verify-linux-release.py' } else { 'verify-linux-arm64-release.py' }
    Invoke-Native python3 @(
        (Join-Path $scriptDirectory $rfVerifier), $packageRoot,
        (Join-Path $smokeRoot 'rf-smoke'))

    foreach ($alias in @('vhs-decode', 'cvbs-decode', 'ld-decode', 'hifi-decode')) {
        Invoke-Native (Join-Path $packageRoot $alias) @('--help')
    }
    Invoke-Native (Join-Path $packageRoot 'decode') @('--help')

    $inputPath = Join-Path $smokeRoot 'synthetic-pal-cvbs.s16'
    Write-PalCvbsSmokeSignal $inputPath
    Assert-Sha256 $inputPath $expectedSmokeHashes.Input
    [hashtable]$hashesByRun = @{}
    [hashtable]$normalizedTextByRun = @{}
    foreach ($run in 1, 2) {
        $outputBase = Join-Path $smokeRoot "exact-sqlite-$run"
        [string[]]$console = @(
            & (Join-Path $packageRoot 'cvbs-decode') `
                '--pal' `
                '--length' '1' `
                '--overwrite' `
                '--write_db' `
                '--dsp-backend' 'exact' `
                $inputPath `
                $outputBase 2>&1 |
                ForEach-Object { [string]$_ }
        )
        $exitCode = $LASTEXITCODE
        $console | ForEach-Object { Write-Host $_ }
        if ($exitCode -ne 0) {
            throw "Final tar Exact+SQLite smoke run $run failed with exit code $exitCode."
        }

        [string[]]$requiredOutputs = @('.tbc', '.tbc.db', '.tbc.json', '.log')
        foreach ($suffix in $requiredOutputs) {
            $outputPath = "$outputBase$suffix"
            if (
                -not (Test-Path -LiteralPath $outputPath -PathType Leaf) -or
                (Get-Item -LiteralPath $outputPath).Length -eq 0
            ) {
                throw "Final tar smoke did not create a non-empty $outputPath."
            }
        }

        $databaseBytes = [System.IO.File]::ReadAllBytes("$outputBase.tbc.db")
        $databaseMagic = [System.Text.Encoding]::ASCII.GetString($databaseBytes, 0, 16)
        if ($databaseMagic -cne "SQLite format 3`0") {
            throw 'Final tar smoke database does not have a SQLite 3 header.'
        }

        $snapshotPath = "$outputBase.sqlite-snapshot.json"
        Invoke-Native python3 @(
            (Join-Path $scriptDirectory 'sqlite_compatibility.py'),
            "$outputBase.tbc.db", '--output', $snapshotPath)
        $databaseSnapshot = Get-Content -LiteralPath $snapshotPath -Raw | ConvertFrom-Json
        $jsonText = [System.IO.File]::ReadAllText("$outputBase.tbc.json")
        $portableJson = [System.Text.RegularExpressions.Regex]::Replace(
            $jsonText,
            '"osInfo":"[^"]*"',
            '"osInfo":"<os>"').TrimEnd([char[]]"`r`n")
        $hashesByRun[$run] = [ordered]@{
            Tbc = Get-Sha256 "$outputBase.tbc"
            DatabaseSchema = $databaseSnapshot.schema_sha256
            DatabaseSql = $databaseSnapshot.sql_dump_sha256
            Json = Get-Sha256 "$outputBase.tbc.json"
            PortableJson = Get-TextSha256 $portableJson
        }
        [string[]]$runtimeText = @($console) + @(Get-Content -LiteralPath "$outputBase.log")
        $normalizedTextByRun[$run] = Get-NormalizedRuntimeText $runtimeText
    }

    foreach ($key in @('Tbc', 'DatabaseSchema', 'DatabaseSql', 'Json', 'PortableJson')) {
        if ($hashesByRun[1][$key] -cne $hashesByRun[2][$key]) {
            throw "Final tar smoke is non-deterministic for $key."
        }
    }
    if ($normalizedTextByRun[1] -cne $normalizedTextByRun[2]) {
        throw 'Final tar smoke console/log output differs after normalization.'
    }

    foreach ($key in @('Tbc', 'DatabaseSchema', 'DatabaseSql', 'PortableJson')) {
        if ($hashesByRun[1][$key] -cne $expectedSmokeHashes[$key]) {
            throw (
                "Final tar smoke $key oracle mismatch: expected " +
                "$($expectedSmokeHashes[$key]), got $($hashesByRun[1][$key]).")
        }
    }

    if ($includeIpp) {
        $ippOutputBase = Join-Path $smokeRoot 'cvbs-ipp-smoke'
        Invoke-Native (Join-Path $packageRoot 'cvbs-decode') @(
            '--pal', '--length', '1', '--overwrite', '--dsp-backend', 'ipp-fast',
            $inputPath, $ippOutputBase)
        Assert-Sha256 "$ippOutputBase.tbc" $expectedSmokeHashes.Tbc
    }

    Write-Host (
        "Final tar smoke hashes: TBC=$($hashesByRun[1].Tbc); " +
        "SQLite schema=$($hashesByRun[1].DatabaseSchema); " +
        "SQLite SQL=$($hashesByRun[1].DatabaseSql); " +
        "portable JSON=$($hashesByRun[1].PortableJson); " +
        "raw JSON=$($hashesByRun[1].Json)")
}
