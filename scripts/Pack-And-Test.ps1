#requires -Version 5.1
param(
    [string]$Configuration = "Release",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$feedDir = if (-not [string]::IsNullOrWhiteSpace($env:MORION_LOCAL_NUPKG_FEED)) {
    [System.IO.Path]::GetFullPath($env:MORION_LOCAL_NUPKG_FEED)
}
else {
    [System.IO.Path]::GetFullPath((Join-Path $repoRoot "..\MorionData\local-nupkgs"))
}
New-Item -ItemType Directory -Force -Path $feedDir | Out-Null

function Clear-NuGetPackageCache {
    param([string]$PackageId, [string]$Version)
    $cacheDir = Join-Path $env:USERPROFILE ".nuget\packages\$($PackageId.ToLowerInvariant())\$Version"
    if (Test-Path $cacheDir) {
        Remove-Item -LiteralPath $cacheDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "==> Packing Morion.SqlClient ($Configuration) -> $feedDir" -ForegroundColor Cyan
& dotnet pack (Join-Path $repoRoot "src\Morion.SqlClient\Morion.SqlClient.csproj") -c $Configuration -p:PackageOutputPath="$feedDir" --disable-build-servers
if ($LASTEXITCODE -ne 0) {
    throw "dotnet pack failed for Morion.SqlClient (exit=$LASTEXITCODE)"
}
Clear-NuGetPackageCache -PackageId "Morion.SqlClient" -Version "1.0.1"

if (-not $SkipTests) {
    $testProjs = @(
        (Join-Path $repoRoot "tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj"),
        (Join-Path $repoRoot "tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj")
    )
    foreach ($tp in $testProjs) {
        Write-Host "==> Testing $(Split-Path -Leaf $tp) ($Configuration)..." -ForegroundColor Cyan
        & dotnet test $tp -c $Configuration --disable-build-servers
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet test failed for $tp (exit=$LASTEXITCODE)"
        }
    }
}

Write-Host "Morion SqlClient Pack-And-Test complete." -ForegroundColor Green
