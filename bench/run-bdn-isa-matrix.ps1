[CmdletBinding()]
param(
    [ValidateSet("short", "default")]
    [string]$Job = "short",

    [string]$Filter = "*",

    [double]$MaxPreRunCpuPercent = 35.0,

    [int]$MaxPoliteWaitSeconds = 60
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$benchProj = Join-Path $repoRoot "bench\Morion.SqlClient.Benchmarks\Morion.SqlClient.Benchmarks.csproj"
$benchExe = Join-Path $repoRoot "bench\Morion.SqlClient.Benchmarks\bin\Release\net10.0\Morion.SqlClient.Benchmarks.exe"
$artifactsRoot = Join-Path $repoRoot "artifacts\benchmarks\isa-matrix"

$isaEnvKeys = @(
    "DOTNET_EnableAVX512F",
    "DOTNET_EnableAVX2",
    "DOTNET_EnableAVX",
    "DOTNET_EnableSSE42",
    "DOTNET_EnableSSE41",
    "DOTNET_EnableSSSE3",
    "DOTNET_EnableSSE3",
    "DOTNET_EnableHWIntrinsic"
)

function Clear-IsaOverrides {
    foreach ($k in $isaEnvKeys) {
        Remove-Item "Env:$k" -ErrorAction SilentlyContinue
    }
}

function Wait-PolitelyForIdleCpu {
    $elapsed = 0
    while ($elapsed -lt $MaxPoliteWaitSeconds) {
        $sample = (Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 1 -MaxSamples 1 -ErrorAction SilentlyContinue).CounterSamples.CookedValue
        if ($null -eq $sample -or $sample -le $MaxPreRunCpuPercent) {
            if ($null -ne $sample) {
                Write-Host ("[IdleGate] Total CPU load {0:F1}% <= {1:F1}% threshold." -f $sample, $MaxPreRunCpuPercent)
            }
            return
        }
        Write-Host ("[IdleGate] External CPU load {0:F1}% > {1:F1}%; politely waiting 5s without terminating external processes..." -f $sample, $MaxPreRunCpuPercent)
        Start-Sleep -Seconds 5
        $elapsed += 5
    }
}

Write-Host "=== Building Morion.SqlClient.Benchmarks (-c Release) ==="
dotnet build $benchProj -c Release -v minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$tiers = @(
    @{ Name = "x86-64-v4-default"; Vars = @{} },
    @{ Name = "x86-64-v2-no-avx2"; Vars = @{ DOTNET_EnableAVX512F = "0"; DOTNET_EnableAVX2 = "0" } },
    @{ Name = "x86-64-v1-sse2-only"; Vars = @{ DOTNET_EnableAVX512F = "0"; DOTNET_EnableAVX2 = "0"; DOTNET_EnableAVX = "0"; DOTNET_EnableSSE42 = "0"; DOTNET_EnableSSE41 = "0"; DOTNET_EnableSSSE3 = "0"; DOTNET_EnableSSE3 = "0" } },
    @{ Name = "scalar-no-hwintrinsic"; Vars = @{ DOTNET_EnableHWIntrinsic = "0" } }
)

try {
    foreach ($tier in $tiers) {
        Clear-IsaOverrides
        foreach ($kv in $tier.Vars.GetEnumerator()) {
            Set-Item "Env:$($kv.Key)" $kv.Value
        }

        Write-Host "=== Pre-Flight Self-Verify [$($tier.Name)] ==="
        & $benchExe --self-verify
        if ($LASTEXITCODE -ne 0) {
            throw "Self-verify failed on ISA tier $($tier.Name)."
        }

        Wait-PolitelyForIdleCpu

        $tierOut = Join-Path $artifactsRoot $tier.Name
        New-Item -ItemType Directory -Force -Path $tierOut | Out-Null

        Write-Host "=== Running BenchmarkDotNet [$($tier.Name)] (Job=$Job, Filter=$Filter) ==="
        $bdnArgs = @("--filter", $Filter, "--inProcess", "--artifacts", $tierOut)
        if ($Job -eq "short") {
            $bdnArgs += @("--job", "short")
        }
        & $benchExe @bdnArgs
        if ($LASTEXITCODE -ne 0) {
            throw "BenchmarkDotNet failed on ISA tier $($tier.Name)."
        }
    }
}
finally {
    Clear-IsaOverrides
}

Write-Host "=== Zero-Override Final Self-Verify ==="
& $benchExe --self-verify
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "ALL_ISA_BENCHMARK_TIERS_OK -> $artifactsRoot"
