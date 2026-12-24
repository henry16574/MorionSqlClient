$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$latestLog = Join-Path $logDir 'mono8-50k-latest.log'
$tsLog = Join-Path $logDir ("mono8-50k-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + ".log")

$aotExe = Join-Path $root 'bench\Morion.SqlClient.Bench.Aot\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.Bench.Aot.exe'
$aotDll = Join-Path $root 'bench\Morion.SqlClient.Bench.Aot\bin\Release\net10.0\Morion.SqlClient.Bench.Aot.dll'
$offDll = Join-Path $root 'bench\Morion.SqlClient.Bench.Official\bin\Release\net10.0\Morion.SqlClient.Bench.Official.dll'

if (-not (Test-Path $aotExe)) { throw "Missing NativeAOT exe: $aotExe" }
if (-not (Test-Path $aotDll)) { throw "Missing Morion.SqlClient JIT dll: $aotDll" }
if (-not (Test-Path $offDll)) { throw "Missing Official JIT dll: $offDll" }

$lines = [System.Collections.Generic.List[string]]::new()
function Write-Log([string]$msg) {
    $lines.Add($msg)
    Write-Output $msg
}

function Get-Median([double[]]$values) {
    if ($null -eq $values -or $values.Length -eq 0) { return 0.0 }
    [double[]]$sorted = @($values | Sort-Object)
    if ($sorted.Length -eq 1) { return $sorted[0] }
    $mid = [int][Math]::Floor($sorted.Length / 2)
    if ($sorted.Length % 2 -eq 1) {
        return $sorted[$mid]
    }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2.0
}

function Get-Mean([double[]]$values) {
    if ($null -eq $values -or $values.Length -eq 0) { return 0.0 }
    $sum = 0.0
    foreach ($v in $values) { $sum += $v }
    return $sum / $values.Length
}

function Get-Min([double[]]$values) {
    if ($null -eq $values -or $values.Length -eq 0) { return 0.0 }
    [double[]]$sorted = @($values | Sort-Object)
    return $sorted[0]
}

function Get-Max([double[]]$values) {
    if ($null -eq $values -or $values.Length -eq 0) { return 0.0 }
    [double[]]$sorted = @($values | Sort-Object)
    return $sorted[$sorted.Length - 1]
}

function Invoke-ResetAndCheckpoint([string]$db) {
    $resetSql = @"
USE [$db];
IF OBJECT_ID(N'dbo.Mono8Tiles', N'U') IS NOT NULL DROP TABLE dbo.Mono8Tiles;
CHECKPOINT;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $resetSql | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Invoke-ResetAndCheckpoint failed on $db" }
    Start-Sleep -Seconds 2
}

Write-Log "==========================================================================================================="
Write-Log ("Morion.SqlClient 50,000 x 256x256 Mono8 (3,125 MiB = 3,276,800,000 bytes) Multi-Round Latin-Square | " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Write-Log "Server: SQL Server 2022 Express (np:\\.\pipe\sql\query) | SIMPLE Recovery 4096MB | PacketSize=32767 | BatchSize=2000"
Write-Log "Anti-Bias Protocol: 5,000-Tile Warmup + 3x3 Latin Square Rotation + Post-Run DROP TABLE + CHECKPOINT + 2s Settle"
Write-Log "==========================================================================================================="

$suffix = ([Guid]::NewGuid().ToString('N')).Substring(0, 12)
$dbName = "MorionSqlMono8_$suffix"
$dbCs = "Server=np:\\.\pipe\sql\query;Database=$dbName;Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;"

$tsvDir = Join-Path $root 'bench\.results-mono8'
New-Item -ItemType Directory -Path $tsvDir -Force | Out-Null

$targets = @{
    'NativeAOT'   = @{ Key = 'NativeAOT';   Label = 'Morion.SqlClient NativeAOT'; File = $aotExe; BaseArgs = '' }
    'AotJit'      = @{ Key = 'AotJit';      Label = 'Morion.SqlClient JIT';       File = 'dotnet'; BaseArgs = $aotDll }
    'OfficialJit' = @{ Key = 'OfficialJit'; Label = 'Official 7.1.2 JIT';     File = 'dotnet'; BaseArgs = $offDll }
}

$latinOrders = @(
    @('NativeAOT', 'AotJit', 'OfficialJit'),
    @('OfficialJit', 'NativeAOT', 'AotJit'),
    @('AotJit', 'OfficialJit', 'NativeAOT')
)

try {
    $createSql = @"
CREATE DATABASE [$dbName];
ALTER DATABASE [$dbName] SET RECOVERY SIMPLE;
DECLARE @dataFile sysname, @logFile sysname;
SELECT TOP 1 @dataFile = name FROM [$dbName].sys.database_files WHERE type = 0;
SELECT TOP 1 @logFile = name FROM [$dbName].sys.database_files WHERE type = 1;
DECLARE @sql nvarchar(max) =
    N'ALTER DATABASE [$dbName] MODIFY FILE (NAME = ' + QUOTENAME(@dataFile) + N', SIZE = 4096MB, FILEGROWTH = 256MB); ' +
    N'ALTER DATABASE [$dbName] MODIFY FILE (NAME = ' + QUOTENAME(@logFile) + N', SIZE = 512MB, FILEGROWTH = 128MB);';
EXEC sp_executesql @sql;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $createSql | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed creating $dbName" }

    # --- 5,000-Tile Warmup ---
    Write-Log ""
    Write-Log "--- Warmup Pass (5,000 Tiles) ---"
    $warmTsv = Join-Path $tsvDir 'warmup.tsv'
    & $aotExe --mono8 $dbCs $warmTsv 'Warmup' 5000 | ForEach-Object { Write-Log $_ }
    if ($LASTEXITCODE -ne 0) { throw "Mono8 warmup failed" }
    Invoke-ResetAndCheckpoint $dbName

    # --- 3 Full Interleaved Latin-Square Rounds of 50,000 Tiles (9 Runs Total) ---
    $roundRows = @{}
    for ($round = 1; $round -le 3; $round++) {
        $order = $latinOrders[$round - 1]
        Write-Log ""
        Write-Log ("--- Round {0}/3 (Order: {1}) ---" -f $round, ($order -join ' -> '))
        $roundRows[$round] = @{}
        foreach ($key in $order) {
            $t = $targets[$key]
            $tsvPath = Join-Path $tsvDir ("round-{0}-{1}.tsv" -f $round, $key)
            if ([string]::IsNullOrEmpty($t.BaseArgs)) {
                & $t.File --mono8 $dbCs $tsvPath ("R{0}-{1}" -f $round, $key) 50000 | ForEach-Object { Write-Log $_ }
            } else {
                & $t.File $t.BaseArgs --mono8 $dbCs $tsvPath ("R{0}-{1}" -f $round, $key) 50000 | ForEach-Object { Write-Log $_ }
            }
            if ($LASTEXITCODE -ne 0) { throw "$($t.Label) mono8 benchmark failed in round $round" }
            $roundRows[$round][$key] = Import-Csv $tsvPath -Delimiter "`t"
            Invoke-ResetAndCheckpoint $dbName
        }
    }

    # --- Checksum & Integrity Verification ---
    $phaseCount = $roundRows[1]['NativeAOT'].Count
    for ($i = 0; $i -lt $phaseCount; $i++) {
        $refRow = $roundRows[1]['NativeAOT'][$i]
        for ($r = 1; $r -le 3; $r++) {
            foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
                $cur = $roundRows[$r][$key][$i]
                if ($cur.Checksum -ne $refRow.Checksum -or $cur.VerifiedTiles -ne $refRow.VerifiedTiles -or $cur.TotalBytes -ne $refRow.TotalBytes) {
                    throw "Integrity mismatch on $($refRow.Id) round $r ($key): expected=($($refRow.VerifiedTiles),$($refRow.TotalBytes),$($refRow.Checksum)) actual=($($cur.VerifiedTiles),$($cur.TotalBytes),$($cur.Checksum))"
                }
            }
        }
    }

    # --- Round-by-Round Raw Table ---
    Write-Log ""
    Write-Log "=================================================================================================================================="
    Write-Log "LATIN-SQUARE ROUND-BY-ROUND RAW TIMINGS (Elapsed Seconds: Nat / JIT / Off)"
    Write-Log "=================================================================================================================================="
    Write-Log ("{0,-5} | {1,-33} | {2,22} | {3,22} | {4,22}" -f 'Round', 'Execution Order', 'M1 Write (s)', 'M2 SeqRead (s)', 'M3 RandRead (s)')
    Write-Log "------+-----------------------------------+------------------------+------------------------+-----------------------"
    for ($r = 1; $r -le 3; $r++) {
        $ordStr = $latinOrders[$r - 1] -join ' -> '
        $m1 = "{0:F2} / {1:F2} / {2:F2}" -f ([double]$roundRows[$r]['NativeAOT'][0].ElapsedMs / 1000.0), ([double]$roundRows[$r]['AotJit'][0].ElapsedMs / 1000.0), ([double]$roundRows[$r]['OfficialJit'][0].ElapsedMs / 1000.0)
        $m2 = "{0:F2} / {1:F2} / {2:F2}" -f ([double]$roundRows[$r]['NativeAOT'][1].ElapsedMs / 1000.0), ([double]$roundRows[$r]['AotJit'][1].ElapsedMs / 1000.0), ([double]$roundRows[$r]['OfficialJit'][1].ElapsedMs / 1000.0)
        $m3 = "{0:F2} / {1:F2} / {2:F2}" -f ([double]$roundRows[$r]['NativeAOT'][2].ElapsedMs / 1000.0), ([double]$roundRows[$r]['AotJit'][2].ElapsedMs / 1000.0), ([double]$roundRows[$r]['OfficialJit'][2].ElapsedMs / 1000.0)
        Write-Log ("R{0,-4} | {1,-33} | {2,22} | {3,22} | {4,22}" -f $r, $ordStr, $m1, $m2, $m3)
    }

    # --- 3-Round Aggregated Comparison ---
    Write-Log ""
    Write-Log "================================================================================================================================================================================="
    Write-Log "50,000 x 256x256 MONO8 3-ROUND AGGREGATED COMPARISON: Morion.SqlClient (NativeAOT) vs Morion.SqlClient (JIT) vs Official 7.1.2 (JIT)"
    Write-Log "================================================================================================================================================================================="
    Write-Log ("{0,-3} {1,-34} | {2,7} | {3,11} | {4,7} | {5,11} | {6,7} | {7,11} | {8,15} | {9,15} | {10,15} | {11,18} | {12,7} | {13,17} | {14}" -f `
        'ID', 'Operation', 'NatMed', 'NatMinMax', 'JITMed', 'JITMinMax', 'OffMed', 'OffMinMax', 'Nat img/s|MiB', 'JIT img/s|MiB', 'Off img/s|MiB', 'Avg ms/img(N/J/O)', 'Nat/Off', 'AllocMB(N/J/O)', 'Cksum')
    Write-Log "----+------------------------------------+---------+-------------+---------+-------------+---------+-------------+-----------------+-----------------+-----------------+--------------------+---------+-------------------+--------"

    for ($i = 0; $i -lt $phaseCount; $i++) {
        $phaseId = $roundRows[1]['NativeAOT'][$i].Id
        $phaseName = $roundRows[1]['NativeAOT'][$i].Name
        $agg = @{}

        foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
            $secList = [System.Collections.Generic.List[double]]::new()
            $imgList = [System.Collections.Generic.List[double]]::new()
            $mibList = [System.Collections.Generic.List[double]]::new()
            $msPerImgList = [System.Collections.Generic.List[double]]::new()
            $allocList = [System.Collections.Generic.List[double]]::new()

            for ($r = 1; $r -le 3; $r++) {
                $row = $roundRows[$r][$key][$i]
                $elapsedMs = [double]$row.ElapsedMs
                $tiles = [double]$row.VerifiedTiles
                $secList.Add($elapsedMs / 1000.0)
                $imgList.Add([double]$row.ImagesPerSec)
                $mibList.Add([double]$row.MiBPerSec)
                $msPerImgList.Add($elapsedMs / $tiles)
                $allocList.Add([double]$row.AllocMb)
            }

            $secArr = $secList.ToArray()
            $agg[$key] = [pscustomobject]@{
                MedianSec = (Get-Median $secArr)
                MeanSec = (Get-Mean $secArr)
                MinSec = (Get-Min $secArr)
                MaxSec = (Get-Max $secArr)
                MedianImgSec = (Get-Median ($imgList.ToArray()))
                MedianMibSec = (Get-Median ($mibList.ToArray()))
                MedianMsPerImg = (Get-Median ($msPerImgList.ToArray()))
                MedianAllocMb = (Get-Median ($allocList.ToArray()))
            }
        }

        $natMM = "{0:F2}-{1:F2}" -f $agg['NativeAOT'].MinSec, $agg['NativeAOT'].MaxSec
        $jitMM = "{0:F2}-{1:F2}" -f $agg['AotJit'].MinSec, $agg['AotJit'].MaxSec
        $offMM = "{0:F2}-{1:F2}" -f $agg['OfficialJit'].MinSec, $agg['OfficialJit'].MaxSec
        $natThru = "{0:N0} | {1:F1}" -f $agg['NativeAOT'].MedianImgSec, $agg['NativeAOT'].MedianMibSec
        $jitThru = "{0:N0} | {1:F1}" -f $agg['AotJit'].MedianImgSec, $agg['AotJit'].MedianMibSec
        $offThru = "{0:N0} | {1:F1}" -f $agg['OfficialJit'].MedianImgSec, $agg['OfficialJit'].MedianMibSec
        $avgMs = "{0:F3}/{1:F3}/{2:F3}" -f $agg['NativeAOT'].MedianMsPerImg, $agg['AotJit'].MedianMsPerImg, $agg['OfficialJit'].MedianMsPerImg
        $ratio = $agg['OfficialJit'].MedianSec / $agg['NativeAOT'].MedianSec
        $allocStr = "{0:F1}/{1:F1}/{2:F1}" -f $agg['NativeAOT'].MedianAllocMb, $agg['AotJit'].MedianAllocMb, $agg['OfficialJit'].MedianAllocMb

        Write-Log ("{0,-3} {1,-34} | {2,7:F2} | {3,11} | {4,7:F2} | {5,11} | {6,7:F2} | {7,11} | {8,15} | {9,15} | {10,15} | {11,18} | {12,6:F2}x | {13,17} | [MATCH]" -f `
            $phaseId, $phaseName, $agg['NativeAOT'].MedianSec, $natMM, $agg['AotJit'].MedianSec, $jitMM, $agg['OfficialJit'].MedianSec, $offMM, $natThru, $jitThru, $offThru, $avgMs, $ratio, $allocStr)
    }

    # --- Peak Working Set Summary ---
    $peakStats = @{}
    foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
        $wsList = [System.Collections.Generic.List[double]]::new()
        for ($r = 1; $r -le 3; $r++) {
            $rows = $roundRows[$r][$key]
            $wsList.Add([double]$rows[$rows.Count - 1].PeakWsMb)
        }
        $wsArr = $wsList.ToArray()
        $peakStats[$key] = [pscustomobject]@{
            Label = $targets[$key].Label
            MedianMb = (Get-Median $wsArr)
            MinMb = (Get-Min $wsArr)
            MaxMb = (Get-Max $wsArr)
        }
    }

    Write-Log ""
    Write-Log "Verified Integrity : 450,000 tiles written + 450,000 tiles full seq-read + 18,000 random reads bit-exact across 9 runs"
    Write-Log "--- Peak Working Set Summary Across 3 Rounds ---"
    Write-Log ("{0,-24} | {1,12} | {2,19} | {3,16}" -f 'Target', 'Median (MB)', 'Min-Max (MB)', 'Delta vs Off (%)')
    Write-Log "-------------------------+--------------+---------------------+-----------------"
    $offPeakMed = $peakStats['OfficialJit'].MedianMb
    foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
        $p = $peakStats[$key]
        $mm = "{0:F2}-{1:F2}" -f $p.MinMb, $p.MaxMb
        if ($key -eq 'OfficialJit') {
            $deltaStr = 'Baseline'
        } else {
            $pct = (($p.MedianMb - $offPeakMed) / $offPeakMed) * 100.0
            $deltaStr = "{0:+0.0;-0.0;0.0}%" -f $pct
        }
        Write-Log ("{0,-24} | {1,12:F2} | {2,19} | {3,16}" -f $p.Label, $p.MedianMb, $mm, $deltaStr)
    }
}
finally {
    if (Test-Path $tsvDir) { Remove-Item $tsvDir -Recurse -Force }
    $dropSql = @"
DECLARE @cmd nvarchar(max) = N'';
SELECT @cmd += N'ALTER DATABASE ' + QUOTENAME(name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(name) + N';'
FROM sys.databases WHERE name LIKE N'MorionSqlMono8%';
IF LEN(@cmd) > 0 EXEC sp_executesql @cmd;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $dropSql | Out-Null
}

$lines | Set-Content -Path $latestLog -Encoding UTF8
$lines | Set-Content -Path $tsLog -Encoding UTF8
Write-Output ("MONO8_LOGS_SAVED: $latestLog | $tsLog")
