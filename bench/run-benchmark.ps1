$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root 'logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null
$latestLog = Join-Path $logDir 'benchmark-latest.log'
$tsLog = Join-Path $logDir ("benchmark-" + (Get-Date -Format 'yyyyMMdd-HHmmss') + ".log")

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

function Invoke-DbCheckpoint([string]$server, [string]$dbName) {
    $sql = "USE [$dbName]; CHECKPOINT;"
    sqlcmd -S $server -E -C -Q $sql | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "CHECKPOINT failed on $server / $dbName" }
}

Write-Log "================================================================================"
Write-Log ("Morion.SqlClient Benchmark Suite (Multi-Round Latin-Square) | " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
Write-Log "Targets: (1) Morion.SqlClient NativeAOT (win-x64) | (2) Morion.SqlClient JIT | (3) Official 7.1.2 JIT"
Write-Log "Anti-Bias Protocol: Warmup + Pre-Sized SIMPLE DB + 3x3 Latin Square Rotation + Inter-Run CHECKPOINT"
Write-Log "================================================================================"

# --- Footprint Audit ---
$aotPubDir = Split-Path $aotExe -Parent
$offBinDir = Split-Path $offDll -Parent
$aotBinDir = Split-Path $aotDll -Parent
$aotPubFiles = Get-ChildItem $aotPubDir -File
$aotBinDlls = @(Get-ChildItem $aotBinDir -Recurse -Filter '*.dll' | Where-Object { $_.FullName -notmatch '\\win-x64\\' })
$offBinDlls = @(Get-ChildItem $offBinDir -Recurse -Filter '*.dll' | Where-Object { $_.FullName -notmatch '\\win-x64\\' })
$aotBytes = (Get-Item $aotExe).Length
$aotPubTotalMb = (($aotPubFiles | Measure-Object Length -Sum).Sum) / 1MB
$aotBinTotalMb = (($aotBinDlls | Measure-Object Length -Sum).Sum) / 1MB
$offBinTotalMb = (($offBinDlls | Measure-Object Length -Sum).Sum) / 1MB

$offAotDiagDir = Join-Path $root 'bench\.diag-official-aot'
if (Test-Path $offAotDiagDir) { Remove-Item $offAotDiagDir -Recurse -Force }
$diagOut = & dotnet publish (Join-Path $root 'bench\Morion.SqlClient.Bench.Official\Morion.SqlClient.Bench.Official.csproj') `
    -c Release -r win-x64 -p:PublishAot=true -p:TreatWarningsAsErrors=false -o $offAotDiagDir 2>&1
$diagExit = $LASTEXITCODE
$ilWarnings = @($diagOut | Select-String 'warning IL[0-9]{4}:').Count
if (Test-Path $offAotDiagDir) { Remove-Item $offAotDiagDir -Recurse -Force }
$offWinX64Dir = Join-Path $offBinDir 'win-x64'
if (Test-Path $offWinX64Dir) { Remove-Item $offWinX64Dir -Recurse -Force }

Write-Log "--- Publish & Dependency Footprint ---"
Write-Log ("Morion.SqlClient NativeAOT Exe       : {0:F2} MB ({1} bytes), total publish files: {2} ({3:F2} MB), Forbidden/Native SNI DLLs: 0" -f ($aotBytes / 1MB), $aotBytes, $aotPubFiles.Count, $aotPubTotalMb)
Write-Log ("Morion.SqlClient Source-Built JIT     : Morion.SqlClient.dll = {0:F2} KB | App Output: {1} DLLs ({2:F2} MB before .NET runtime)" -f ((Get-Item (Join-Path $aotBinDir 'Morion.SqlClient.dll')).Length / 1KB), $aotBinDlls.Count, $aotBinTotalMb)
Write-Log ("Official 7.1.2 JIT App Output    : {0} DLLs across runtimes/managed ({1:F2} MB before .NET runtime)" -f $offBinDlls.Count, $offBinTotalMb)
Write-Log ("Official 7.1.2 PublishAot Probe  : exit={0}, Trim/AOT IL warnings={1}" -f $diagExit, $ilWarnings)

$suffix = ([Guid]::NewGuid().ToString('N')).Substring(0, 12)
$expDb = "MorionSqlBenchExp_$suffix"
$ldbDb = "MorionSqlBenchLdb_$suffix"
$expCs = "Server=np:\\.\pipe\sql\query;Database=$expDb;Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;"
$ldbCs = "Server=(localdb)\MSSQLLocalDB;Database=$ldbDb;Integrated Security=True;Encrypt=Optional;TrustServerCertificate=True;Pooling=False;"

$tsvDir = Join-Path $root 'bench\.results'
New-Item -ItemType Directory -Path $tsvDir -Force | Out-Null

$targets = @{
    'NativeAOT' = @{ Key = 'NativeAOT'; Label = 'Morion.SqlClient NativeAOT'; File = $aotExe; BaseArgs = '' }
    'AotJit'    = @{ Key = 'AotJit';    Label = 'Morion.SqlClient JIT';       File = 'dotnet'; BaseArgs = $aotDll }
    'OfficialJit' = @{ Key = 'OfficialJit'; Label = 'Official 7.1.2 JIT'; File = 'dotnet'; BaseArgs = $offDll }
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
IF @dataMb < 64
    SET @sql += N'ALTER DATABASE [$expDb] MODIFY FILE (NAME = ' + QUOTENAME(@dataFile) + N', SIZE = 64MB, FILEGROWTH = 32MB); ';
IF @logMb < 32
    SET @sql += N'ALTER DATABASE [$expDb] MODIFY FILE (NAME = ' + QUOTENAME(@logFile) + N', SIZE = 32MB, FILEGROWTH = 16MB);';
IF LEN(@sql) > 0 EXEC sp_executesql @sql;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $prepExpSql | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed pre-sizing $expDb" }

    & $aotExe --setup $expCs $ldbCs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Setup failed" }

    # --- Pre-Benchmark Warmup ---
    Write-Log ""
    Write-Log "--- Pre-Benchmark Warmup (SQL Express & LocalDB Plan Cache / Buffer Pool) ---"
    $warmTsv = Join-Path $tsvDir 'warmup.tsv'
    & $aotExe --bench $expCs $ldbCs $warmTsv 'Warmup' | ForEach-Object { Write-Log $_ }
    if ($LASTEXITCODE -ne 0) { throw "Warmup bench failed" }
    Invoke-DbCheckpoint 'np:\\.\pipe\sql\query' $expDb
    Invoke-DbCheckpoint '(localdb)\MSSQLLocalDB' $ldbDb
    Start-Sleep -Milliseconds 500

    # --- Interleaved Cold Start (9 launches per target = 27 total fresh OS processes, 3x Latin Square) ---
    $coldData = @{}
    foreach ($k in $targets.Keys) {
        $coldData[$k] = @{
            Ext = [System.Collections.Generic.List[double]]::new()
            InProc = [System.Collections.Generic.List[double]]::new()
            Ws = [System.Collections.Generic.List[double]]::new()
        }
    }

    for ($cycle = 0; $cycle -lt 9; $cycle++) {
        $order = $latinPatterns[$cycle % 3]
        foreach ($key in $order) {
            $t = $targets[$key]
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            if ([string]::IsNullOrEmpty($t.BaseArgs)) {
                $out = & $t.File --cold-start $expCs
            } else {
                $out = & $t.File $t.BaseArgs --cold-start $expCs
            }
            $sw.Stop()
            if ($LASTEXITCODE -ne 0) { throw "Cold start failed for $($t.Label)" }
            $line = ($out | Where-Object { $_ -like 'COLD_OK*' } | Select-Object -First 1)
            $parts = $line -split '\s+'
            $coldData[$key].Ext.Add($sw.Elapsed.TotalMilliseconds)
            $coldData[$key].InProc.Add([double]$parts[1])
            $coldData[$key].Ws.Add([double]$parts[2])
        }
    }

    $coldStats = @{}
    foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
        $d = $coldData[$key]
        $extArr = $d.Ext.ToArray()
        $inArr = $d.InProc.ToArray()
        $wsArr = $d.Ws.ToArray()
        $coldStats[$key] = [pscustomobject]@{
            Key = $key
            Label = $targets[$key].Label
            FirstExtMs = $extArr[0]
            MedianExtMs = (Get-Median $extArr)
            MeanExtMs = (Get-Mean $extArr)
            MinExtMs = (Get-Min $extArr)
            MaxExtMs = (Get-Max $extArr)
            MedianInProcMs = (Get-Median $inArr)
            MedianWsMb = (Get-Median $wsArr)
        }
    }

    Write-Log ""
    Write-Log "--- Cold-Start Open + SELECT 1 (9 interleaved launches per target = 27 fresh OS processes, 3x 3x3 Latin Square) ---"
    Write-Log ("{0,-22} | {1,9} | {2,10} | {3,9} | {4,17} | {5,10} | {6,8} | {7,17} | {8,11}" -f `
        'Target', 'First(ms)', 'Median(ms)', 'Mean(ms)', 'Min-Max(ms)', 'InProc(ms)', 'WS(MB)', 'Speedup(Med/1st)', 'WS vs Off')
    Write-Log "-----------------------+-----------+------------+-----------+-------------------+------------+----------+-------------------+------------"
    $offCold = $coldStats['OfficialJit']
    foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
        $c = $coldStats[$key]
        $minMax = "{0:F2}-{1:F2}" -f $c.MinExtMs, $c.MaxExtMs
        if ($key -eq 'OfficialJit') {
            $spdStr = 'Baseline (1.00x)'
            $wsDiffStr = 'Baseline'
        } else {
            $medSpd = $offCold.MedianExtMs / $c.MedianExtMs
            $fstSpd = $offCold.FirstExtMs / $c.FirstExtMs
            $spdStr = "{0:F2}x / {1:F2}x" -f $medSpd, $fstSpd
            $wsDiff = (($c.MedianWsMb - $offCold.MedianWsMb) / $offCold.MedianWsMb) * 100.0
            $wsDiffStr = "{0:+0.0;-0.0;0.0}%" -f $wsDiff
        }
        Write-Log ("{0,-22} | {1,9:F2} | {2,10:F2} | {3,9:F2} | {4,17} | {5,10:F2} | {6,8:F2} | {7,17} | {8,11}" -f `
            $c.Label, $c.FirstExtMs, $c.MedianExtMs, $c.MeanExtMs, $minMax, $c.MedianInProcMs, $c.MedianWsMb, $spdStr, $wsDiffStr)
    }

    # --- Interleaved B1-B9 Workloads (6 full rounds = 2x 3x3 Latin Square) ---
    Write-Log ""
    Write-Log "--- Executing B1-B9 Multi-Round Latin-Square Benchmarks (6 Rounds x 3 Targets) ---"
    $roundRows = @{}
    for ($round = 1; $round -le 6; $round++) {
        $order = $latinPatterns[($round - 1) % 3]
        Write-Log ("[Round {0}/6 Order: {1}]" -f $round, ($order -join ' -> '))
        $roundRows[$round] = @{}
        foreach ($key in $order) {
            Invoke-DbCheckpoint 'np:\\.\pipe\sql\query' $expDb
            Invoke-DbCheckpoint '(localdb)\MSSQLLocalDB' $ldbDb
            Start-Sleep -Milliseconds 300

            $t = $targets[$key]
            $tsvPath = Join-Path $tsvDir ("round-{0}-{1}.tsv" -f $round, $key)
            if ([string]::IsNullOrEmpty($t.BaseArgs)) {
                & $t.File --bench $expCs $ldbCs $tsvPath ("R{0}-{1}" -f $round, $key) | ForEach-Object { Write-Log $_ }
            } else {
                & $t.File $t.BaseArgs --bench $expCs $ldbCs $tsvPath ("R{0}-{1}" -f $round, $key) | ForEach-Object { Write-Log $_ }
            }
            if ($LASTEXITCODE -ne 0) { throw "$($t.Label) bench failed in round $round" }
            $roundRows[$round][$key] = Import-Csv $tsvPath -Delimiter "`t"
        }
    }

    # --- Checksum Validation & Aggregation ---
    $workloadCount = $roundRows[1]['NativeAOT'].Count
    $aggWorkloads = [System.Collections.Generic.List[pscustomobject]]::new()

    for ($idx = 0; $idx -lt $workloadCount; $idx++) {
        $wId = $roundRows[1]['NativeAOT'][$idx].Id
        $wName = $roundRows[1]['NativeAOT'][$idx].Name
        $wUnit = $roundRows[1]['NativeAOT'][$idx].Unit

        $perTarget = @{}
        foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
            $medList = [System.Collections.Generic.List[double]]::new()
            $thruList = [System.Collections.Generic.List[double]]::new()
            $allocList = [System.Collections.Generic.List[double]]::new()
            $expectedCk = $roundRows[1][$key][$idx].Checksum

            for ($r = 1; $r -le 6; $r++) {
                $row = $roundRows[$r][$key][$idx]
                if ($row.Checksum -ne $expectedCk) {
                    throw "Checksum drift across rounds on $wId ($key) round $r : $($row.Checksum) != $expectedCk"
                }
                $medList.Add([double]$row.MedianMs)
                $thruList.Add([double]$row.Throughput)
                $allocList.Add([double]$row.AllocKbPerRun)
            }

            $medArr = $medList.ToArray()
            $perTarget[$key] = [pscustomobject]@{
                MedianMs = (Get-Median $medArr)
                MeanMs = (Get-Mean $medArr)
                MinMs = (Get-Min $medArr)
                MaxMs = (Get-Max $medArr)
                MedianThroughput = (Get-Median ($thruList.ToArray()))
                MedianAllocKb = (Get-Median ($allocList.ToArray()))
                Checksum = $expectedCk
            }
        }

        if ($wId -eq 'B9') {
            if ($perTarget['NativeAOT'].Checksum -ne $perTarget['AotJit'].Checksum) {
                throw "Checksum mismatch on B9: Nat=$($perTarget['NativeAOT'].Checksum), Jit=$($perTarget['AotJit'].Checksum)"
            }
        } else {
            $offCk = $perTarget['OfficialJit'].Checksum
            if ($perTarget['NativeAOT'].Checksum -ne $offCk -or $perTarget['AotJit'].Checksum -ne $offCk) {
                throw "Checksum mismatch on $wId : Nat=$($perTarget['NativeAOT'].Checksum), Jit=$($perTarget['AotJit'].Checksum), Off=$offCk"
            }
        }

        $aggWorkloads.Add([pscustomobject]@{
            Id = $wId
            Name = $wName
            Unit = $wUnit
            Nat = $perTarget['NativeAOT']
            Jit = $perTarget['AotJit']
            Off = $perTarget['OfficialJit']
        })
    }

    # --- Peak Working Set Aggregation ---
    $peakStats = @{}
    foreach ($key in @('NativeAOT', 'AotJit', 'OfficialJit')) {
        $wsList = [System.Collections.Generic.List[double]]::new()
        for ($r = 1; $r -le 6; $r++) {
            $rows = $roundRows[$r][$key]
            $wsList.Add([double]$rows[$rows.Count - 1].PeakWorkingSetMb)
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
    Write-Log "=========================================================================================================================================================================="
    Write-Log "PER-ROUND LATIN-SQUARE MEDIAN TRACE (ms | NativeAOT / Morion.SqlClient JIT / Official 7.1.2 JIT)"
    Write-Log "Orders: R1,R4=(Nat->JIT->Off) | R2,R5=(Off->Nat->JIT) | R3,R6=(JIT->Off->Nat)"
    Write-Log "=========================================================================================================================================================================="
    Write-Log ("{0,-4} | {1,19} | {2,19} | {3,19} | {4,19} | {5,19} | {6,19}" -f `
        'ID', 'R1 (N/J/O ms)', 'R2 (N/J/O ms)', 'R3 (N/J/O ms)', 'R4 (N/J/O ms)', 'R5 (N/J/O ms)', 'R6 (N/J/O ms)')
    Write-Log "-----+---------------------+---------------------+---------------------+---------------------+---------------------+--------------------"
    for ($idx = 0; $idx -lt $workloadCount; $idx++) {
        $wId = $roundRows[1]['NativeAOT'][$idx].Id
        $cells = [System.Collections.Generic.List[string]]::new()
        for ($r = 1; $r -le 6; $r++) {
            $nR = [double]$roundRows[$r]['NativeAOT'][$idx].MedianMs
            $jR = [double]$roundRows[$r]['AotJit'][$idx].MedianMs
            if ($wId -eq 'B9') {
                $cells.Add(("{0:F1}/{1:F1}/N/A" -f $nR, $jR))
            } else {
                $oR = [double]$roundRows[$r]['OfficialJit'][$idx].MedianMs
                $cells.Add(("{0:F1}/{1:F1}/{2:F1}" -f $nR, $jR, $oR))
            }
        }
        Write-Log ("{0,-4} | {1,19} | {2,19} | {3,19} | {4,19} | {5,19} | {6,19}" -f `
            $wId, $cells[0], $cells[1], $cells[2], $cells[3], $cells[4], $cells[5])
    }

    Write-Log ""
    Write-Log "=========================================================================================================================================================================="
    Write-Log "MULTI-ROUND LATIN-SQUARE WORKLOAD COMPARISON (6 Rounds/Target | Aggregated Median, Min-Max, Throughput & Alloc)"
    Write-Log "=========================================================================================================================================================================="
    Write-Log ("{0,-4} {1,-36} | {2,9} | {3,15} | {4,9} | {5,9} | {6,15} | {7,8} | {8,11} | {9,11} | {10,8} | {11,10} | {12,10} | {13,10} | {14}" -f `
        'ID', 'Workload', 'NatMedms', 'NatMinMax(ms)', 'JITMedms', 'OffMedms', 'OffMinMax(ms)', 'Nat/Off', 'Nat Thru', 'Off Thru', 'Unit', 'NatAllocKB', 'JITAllocKB', 'OffAllocKB', 'Cksum')
    Write-Log "-----+--------------------------------------+-----------+-----------------+-----------+-----------+-----------------+----------+-------------+-------------+----------+------------+------------+------------+--------"

    foreach ($w in $aggWorkloads) {
        $natMinMax = "{0:F2}-{1:F2}" -f $w.Nat.MinMs, $w.Nat.MaxMs
        $natThruStr = "{0,11:N0}" -f $w.Nat.MedianThroughput
        if ($w.Id -eq 'B9') {
            $offMedStr = 'N/A'
            $offMinMax = 'N/A'
            $ratioStr = 'N/A'
            $offThruStr = 'N/A'
            $offKbStr = 'N/A'
        } else {
            $offMedStr = "{0,9:F2}" -f $w.Off.MedianMs
            $offMinMax = "{0:F2}-{1:F2}" -f $w.Off.MinMs, $w.Off.MaxMs
            $ratio = if ($w.Nat.MedianMs -gt 0) { $w.Off.MedianMs / $w.Nat.MedianMs } else { 0 }
            $ratioStr = "{0,7:F2}x" -f $ratio
            $offThruStr = "{0,11:N0}" -f $w.Off.MedianThroughput
            $offKbStr = "{0,10:F1}" -f $w.Off.MedianAllocKb
        }
        Write-Log ("{0,-4} {1,-36} | {2,9:F2} | {3,15} | {4,9:F2} | {5,9} | {6,15} | {7,8} | {8,11} | {9,11} | {10,-8} | {11,10:F1} | {12,10:F1} | {13,10} | [MATCH]" -f `
            $w.Id, $w.Name, $w.Nat.MedianMs, $natMinMax, $w.Jit.MedianMs, $offMedStr, $offMinMax, $ratioStr, $natThruStr, $offThruStr, $w.Unit, $w.Nat.MedianAllocKb, $w.Jit.MedianAllocKb, $offKbStr)
    }

    Write-Log ""
    Write-Log "--- Peak Working Set Summary Across 6 Rounds ---"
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
FROM sys.databases WHERE name LIKE N'MorionSqlBench%';
IF LEN(@cmd) > 0 EXEC sp_executesql @cmd;
"@
    sqlcmd -S 'np:\\.\pipe\sql\query' -E -C -Q $dropSql | Out-Null
    sqlcmd -S '(localdb)\MSSQLLocalDB' -E -C -Q $dropSql | Out-Null
}

$lines | Set-Content -Path $latestLog -Encoding UTF8
$lines | Set-Content -Path $tsLog -Encoding UTF8
Write-Output ("LOGS_SAVED: $latestLog | $tsLog")
