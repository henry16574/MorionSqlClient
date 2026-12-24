$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$latestLog = Join-Path $logDir 'realworld-latest.log'
$tsLog = Join-Path $logDir ("realworld-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + ".log")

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
    if ($sorted.Length % 2 -eq 1) { return $sorted[$mid] }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2.0
}

function Invoke-DbCheckpoint([string]$server, [string]$dbName) {
    sqlcmd -S $server -E -C -Q "USE [$dbName]; CHECKPOINT;" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "CHECKPOINT failed on $server / $dbName" }
}

Write-Log "================================================================================"
Write-Log ("Morion.SqlClient Real-World Benchmark Suite (3x3 Latin Square) | " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Write-Log "Targets: (1) Morion.SqlClient NativeAOT (win-x64) | (2) Morion.SqlClient JIT | (3) Official 7.1.2 JIT"
Write-Log "Protocol: Warmup + Pre-Sized SIMPLE DB (128MB/64MB) + 3x3 Latin Square + Inter-Run CHECKPOINT + Steady-State Zero-GC Window"
Write-Log "================================================================================"

$suffix = ([Guid]::NewGuid().ToString('N')).Substring(0, 12)
$expDb = "MorionSqlRwExp_$suffix"
$ldbDb = "MorionSqlRwLdb_$suffix"
$expCs = "Server=np:\\.\pipe\sql\query;Database=$expDb;Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;"
$ldbCs = "Server=(localdb)\MSSQLLocalDB;Database=$ldbDb;Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;"

$tsvDir = Join-Path $root 'bench\.rw-results'
New-Item -ItemType Directory -Path $tsvDir -Force | Out-Null

$targets = @{
    'NativeAOT'   = @{ Key = 'NativeAOT';   Label = 'Morion.SqlClient NativeAOT'; File = $aotExe;   BaseArgs = '' }
    'AotJit'      = @{ Key = 'AotJit';      Label = 'Morion.SqlClient JIT';       File = 'dotnet';  BaseArgs = $aotDll }
    'OfficialJit' = @{ Key = 'OfficialJit'; Label = 'Official 7.1.2 JIT';         File = 'dotnet';  BaseArgs = $offDll }
}

$latinPatterns = @(
    @('NativeAOT', 'AotJit', 'OfficialJit'),
    @('OfficialJit', 'NativeAOT', 'AotJit'),
    @('AotJit', 'OfficialJit', 'NativeAOT')
)

try {
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q "CREATE DATABASE [$expDb];" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed creating $expDb" }
    sqlcmd -S '(localdb)\MSSQLLocalDB' -E -C -Q "CREATE DATABASE [$ldbDb];" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed creating $ldbDb" }

    $prepExpSql = @"
ALTER DATABASE [$expDb] SET RECOVERY SIMPLE;
DECLARE @dataFile sysname, @logFile sysname, @dataMb int, @logMb int;
SELECT TOP 1 @dataFile = name, @dataMb = size * 8 / 1024 FROM [$expDb].sys.database_files WHERE type = 0;
SELECT TOP 1 @logFile = name, @logMb = size * 8 / 1024 FROM [$expDb].sys.database_files WHERE type = 1;
DECLARE @sql nvarchar(max) = N'';
IF @dataMb < 128
    SET @sql += N'ALTER DATABASE [$expDb] MODIFY FILE (NAME = ' + QUOTENAME(@dataFile) + N', SIZE = 128MB, FILEGROWTH = 64MB); ';
IF @logMb < 64
    SET @sql += N'ALTER DATABASE [$expDb] MODIFY FILE (NAME = ' + QUOTENAME(@logFile) + N', SIZE = 64MB, FILEGROWTH = 32MB);';
IF LEN(@sql) > 0 EXEC sp_executesql @sql;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $prepExpSql | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed pre-sizing $expDb" }

    & $aotExe --setup $expCs $ldbCs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Base setup failed" }
    & $aotExe --realworld-setup $expCs $ldbCs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Real-world setup failed" }

    Write-Log ""
    Write-Log "--- Pre-Benchmark Warmup ---"
    $warmTsv = Join-Path $tsvDir 'warmup.tsv'
    & $aotExe --realworld $expCs $ldbCs $warmTsv 'Warmup' | ForEach-Object { Write-Log $_ }
    if ($LASTEXITCODE -ne 0) { throw "Warmup failed" }
    Invoke-DbCheckpoint 'np:\\.\pipe\sql\query' $expDb
    Invoke-DbCheckpoint '(localdb)\MSSQLLocalDB' $ldbDb
    Start-Sleep -Milliseconds 500

    Write-Log ""
    Write-Log "--- Executing W1a-W9 Real-World Benchmarks (3x3 Latin Square = 9 runs) ---"
    $roundRows = @{}
    for ($round = 1; $round -le 3; $round++) {
        $order = $latinPatterns[$round - 1]
        Write-Log ("[Round {0}/3 Order: {1}]" -f $round, ($order -join ' -> '))
        $roundRows[$round] = @{}
        foreach ($key in $order) {
            Invoke-DbCheckpoint 'np:\\.\pipe\sql\query' $expDb
            Invoke-DbCheckpoint '(localdb)\MSSQLLocalDB' $ldbDb
            Start-Sleep -Milliseconds 300

            $t = $targets[$key]
            $tsvPath = Join-Path $tsvDir ("rw-round-{0}-{1}.tsv" -f $round, $key)
            if ([string]::IsNullOrEmpty($t.BaseArgs)) {
                & $t.File --realworld $expCs $ldbCs $tsvPath ("R{0}-{1}" -f $round, $key) | ForEach-Object { Write-Log $_ }
            } else {
                & $t.File $t.BaseArgs --realworld $expCs $ldbCs $tsvPath ("R{0}-{1}" -f $round, $key) | ForEach-Object { Write-Log $_ }
            }
            if ($LASTEXITCODE -ne 0) { throw "$($t.Label) real-world bench failed in round $round" }
            $roundRows[$round][$key] = Import-Csv $tsvPath -Delimiter "`t"
        }
    }

    $workloadCount = $roundRows[1]['NativeAOT'].Count
    $agg = [System.Collections.Generic.List[pscustomobject]]::new()

    for ($idx = 0; $idx -lt $workloadCount; $idx++) {
        $wId = $roundRows[1]['NativeAOT'][$idx].Id
        $wName = $roundRows[1]['NativeAOT'][$idx].Name
        $wUnit = $roundRows[1]['NativeAOT'][$idx].Unit

        $perTarget = @{}
        foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
            $totalMs = @(); $thru = @(); $p50 = @(); $p95 = @(); $p99 = @(); $p999 = @()
            $alloc = @(); $g0 = @(); $g1 = @(); $g2 = @(); $pause = @(); $tp = @(); $ws = @()
            $expectedCk = $roundRows[1][$key][$idx].Checksum

            for ($r = 1; $r -le 3; $r++) {
                $row = $roundRows[$r][$key][$idx]
                if ($row.Checksum -ne $expectedCk) {
                    throw "Checksum drift across rounds on $wId ($key) round $r : $($row.Checksum) != $expectedCk"
                }
                $totalMs += [double]$row.TotalMs
                $thru += [double]$row.Throughput
                $p50 += [double]$row.P50Us
                $p95 += [double]$row.P95Us
                $p99 += [double]$row.P99Us
                $p999 += [double]$row.P999Us
                $alloc += [double]$row.AllocKb
                $g0 += [double]$row.Gen0
                $g1 += [double]$row.Gen1
                $g2 += [double]$row.Gen2
                $pause += [double]$row.GcPauseMs
                $tp += [double]$row.PeakTpThreads
                $ws += [double]$row.PeakWorkingSetMb
            }

            $perTarget[$key] = [pscustomobject]@{
                TotalMs = (Get-Median $totalMs)
                Thru = (Get-Median $thru)
                P50Us = (Get-Median $p50)
                P95Us = (Get-Median $p95)
                P99Us = (Get-Median $p99)
                P999Us = (Get-Median $p999)
                AllocKb = (Get-Median $alloc)
                Gen0 = (Get-Median $g0)
                Gen1 = (Get-Median $g1)
                Gen2 = (Get-Median $g2)
                GcPauseMs = (Get-Median $pause)
                PeakTp = (Get-Median $tp)
                PeakWs = (Get-Median $ws)
                Checksum = $expectedCk
            }
        }

        $offCk = $perTarget['OfficialJit'].Checksum
        if ($perTarget['NativeAOT'].Checksum -ne $offCk -or $perTarget['AotJit'].Checksum -ne $offCk) {
            throw "Checksum mismatch on $wId : Nat=$($perTarget['NativeAOT'].Checksum), Jit=$($perTarget['AotJit'].Checksum), Off=$offCk"
        }

        $agg.Add([pscustomobject]@{
            Id = $wId; Name = $wName; Unit = $wUnit
            Nat = $perTarget['NativeAOT']; Jit = $perTarget['AotJit']; Off = $perTarget['OfficialJit']
        })
    }

    Write-Log ""
    Write-Log "============================================================================================================================================================"
    Write-Log "REAL-WORLD LATENCY & THROUGHPUT (Median of 3x3 Latin Square | Total ms, Throughput, P50/P95/P99/P99.9 us)"
    Write-Log "============================================================================================================================================================"
    Write-Log ("{0,-4} {1,-32} | {2,-11} | {3,8} | {4,9} | {5,8} | {6,8} | {7,8} | {8,9} | {9,7} | {10}" -f `
        'ID', 'Workload', 'Target', 'TotalMs', 'Thru', 'P50(us)', 'P95(us)', 'P99(us)', 'P99.9(us)', 'vs Off', 'Cksum')
    Write-Log "-----+----------------------------------+-------------+----------+-----------+----------+----------+----------+-----------+---------+--------"
    foreach ($w in $agg) {
        foreach ($pair in @(@('NativeAOT', $w.Nat), @('AotJit', $w.Jit), @('OfficialJit', $w.Off))) {
            $tKey = $pair[0]; $m = $pair[1]
            $ratioStr = if ($tKey -eq 'OfficialJit') { 'Base' } else { "{0:F2}x" -f ($w.Off.TotalMs / $m.TotalMs) }
            $thruStr = "{0:N0} {1}" -f $m.Thru, $w.Unit
            Write-Log ("{0,-4} {1,-32} | {2,-11} | {3,8:F2} | {4,11} | {5,8:F0} | {6,8:F0} | {7,8:F0} | {8,9:F0} | {9,7} | [MATCH]" -f `
                $w.Id, $w.Name, $tKey, $m.TotalMs, $thruStr, $m.P50Us, $m.P95Us, $m.P99Us, $m.P999Us, $ratioStr)
        }
        Write-Log "-----+----------------------------------+-------------+----------+-----------+----------+----------+----------+-----------+---------+--------"
    }

    Write-Log ""
    Write-Log "============================================================================================================================================================"
    Write-Log "REAL-WORLD ALLOCATION, GC & CONCURRENCY TELEMETRY (Median of 3x3 Latin Square | Zero GC forced inside window)"
    Write-Log "============================================================================================================================================================"
    Write-Log ("{0,-4} {1,-32} | {2,-11} | {3,10} | {4,9} | {5,4} | {6,4} | {7,4} | {8,10} | {9,7} | {10,8}" -f `
        'ID', 'Workload', 'Target', 'Alloc(KB)', 'AllocVsOff', 'G0', 'G1', 'G2', 'Pause(ms)', 'PeakTP', 'PeakWS')
    Write-Log "-----+----------------------------------+-------------+------------+------------+------+------+------+------------+---------+---------"
    foreach ($w in $agg) {
        foreach ($pair in @(@('NativeAOT', $w.Nat), @('AotJit', $w.Jit), @('OfficialJit', $w.Off))) {
            $tKey = $pair[0]; $m = $pair[1]
            $aDelta = if ($tKey -eq 'OfficialJit' -or $w.Off.AllocKb -le 0) {
                'Base'
            } else {
                "{0:+0.0;-0.0;0.0}%" -f ((($m.AllocKb - $w.Off.AllocKb) / $w.Off.AllocKb) * 100.0)
            }
            Write-Log ("{0,-4} {1,-32} | {2,-11} | {3,10:F1} | {4,10} | {5,4:F0} | {6,4:F0} | {7,4:F0} | {8,10:F3} | {9,7:F0} | {10,8:F2}" -f `
                $w.Id, $w.Name, $tKey, $m.AllocKb, $aDelta, $m.Gen0, $m.Gen1, $m.Gen2, $m.GcPauseMs, $m.PeakTp, $m.PeakWs)
        }
        Write-Log "-----+----------------------------------+-------------+------------+------------+------+------+------+------------+---------+---------"
    }
}
finally {
    if (Test-Path $tsvDir) { Remove-Item $tsvDir -Recurse -Force }
    $dropSql = @"
DECLARE @cmd nvarchar(max) = N'';
SELECT @cmd += N'ALTER DATABASE ' + QUOTENAME(name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(name) + N';'
FROM sys.databases WHERE name LIKE N'MorionSqlRw%';
IF LEN(@cmd) > 0 EXEC sp_executesql @cmd;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $dropSql | Out-Null
    sqlcmd -S '(localdb)\MSSQLLocalDB' -E -C -Q $dropSql | Out-Null
}

$lines | Set-Content -Path $latestLog -Encoding UTF8
$lines | Set-Content -Path $tsLog -Encoding UTF8
Write-Output ("RW_LOGS_SAVED: $latestLog | $tsLog")
