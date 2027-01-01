<#
.SYNOPSIS
    Generates EN and zh-TW benchmark speedup & memory-reduction SVG charts for README / GitHub Pages.
.DESCRIPTION
    Outputs docs\assets\benchmark_speedup_en.svg and docs\assets\benchmark_speedup_zh_tw.svg
    from verified Latin-Square median measurements against Microsoft.Data.SqlClient 7.1.2.
#>
[CmdletBinding()]
param(
    [string]$AssetsDir = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($AssetsDir)) {
    $AssetsDir = Join-Path $PSScriptRoot "assets"
}
if (-not (Test-Path $AssetsDir)) {
    New-Item -ItemType Directory -Path $AssetsDir -Force | Out-Null
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$inv = [System.Globalization.CultureInfo]::InvariantCulture

function Escape-Xml {
    param([string]$Text)
    return $Text.Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;')
}

# Verified Latin-Square Median measurements (Morion.SqlClient v1.1.0 NativeAOT vs Microsoft.Data.SqlClient 7.1.2, 2026-12-30)
$speedItems = @(
    @{ en = 'ConnStr Parse (20k)';         zh = '連線字串解析 (20k)';      speedup = 7.35; detail = '9.39 ms vs 69.04 ms' }
    @{ en = 'Cold Start (27 runs)';        zh = '冷啟動 Open+SELECT 1';    speedup = 3.94; detail = '71.20 ms vs 280.27 ms' }
    @{ en = 'Reader Stream (100k)';        zh = 'DataReader 100k 串流';    speedup = 3.69; detail = '32.19 ms vs 118.72 ms' }
    @{ en = 'W9 Struct 100k Agg';          zh = 'W9 值型別 100k 聚合';     speedup = 3.28; detail = '16.29 ms vs 53.48 ms' }
    @{ en = 'W2 TCP+TLS (16×25)';          zh = 'W2 TCP+TLS 併發';         speedup = 2.74; detail = '6.51 ms vs 17.84 ms' }
    @{ en = 'W1a Pool Sat (32×25)';        zh = 'W1a 連線池飽和';          speedup = 2.40; detail = '4.09 ms vs 9.80 ms' }
    @{ en = 'PointLookup (500x)';          zh = '參數化點查詢 (500x)';     speedup = 2.11; detail = '21.41 ms vs 45.15 ms' }
    @{ en = 'Pooled SELECT 1 (500x)';      zh = '池化 SELECT 1 (500x)';    speedup = 1.95; detail = '35.66 ms vs 69.52 ms' }
    @{ en = 'W1b Pool Cold Burst';         zh = 'W1b 連線池冷突發';        speedup = 1.91; detail = '21.38 ms vs 40.75 ms' }
    @{ en = 'ORM Stream (100k)';           zh = 'ORM 100k 串流';           speedup = 1.79; detail = '36.25 ms vs 64.96 ms' }
    @{ en = 'SqlBatch (1,000 cmds)';       zh = 'SqlBatch 千指令批次';     speedup = 1.74; detail = '7.57 ms vs 13.17 ms' }
    @{ en = 'SqlBulkCopy (20k)';           zh = 'SqlBulkCopy 20k 寫入';    speedup = 1.69; detail = '34.09 ms vs 57.53 ms' }
    @{ en = 'W8 JSON+VECTOR(1536)';        zh = 'W8 JSON+1536 維向量';     speedup = 1.67; detail = '41.06 ms vs 68.52 ms' }
)

$memItems = @(
    @{ en = 'M2 Mono8 Stream (50k)';       zh = 'M2 Mono8 50k 串流配置';   savedPct = 100.0; detail = '0.0 MB vs 6.1 MB' }
    @{ en = 'SqlBulkCopy 20k Alloc';       zh = 'SqlBulkCopy 20k 配置';    savedPct = 99.8;  detail = '27.6 KB vs 14.4 MB' }
    @{ en = 'W8 JSON+VECTOR(1536)';        zh = 'W8 JSON+1536 維向量';     savedPct = 99.6;  detail = '130.8 KB vs 33.5 MB' }
    @{ en = 'W9 Struct 100k Agg';          zh = 'W9 值型別 100k 聚合';     savedPct = 98.9;  detail = '14.1 KB vs 1,257 KB' }
    @{ en = 'TVP 10k Rows Alloc';          zh = 'TVP 10k 資料列配置';      savedPct = 95.9;  detail = '36.7 KB vs 885.3 KB' }
    @{ en = 'ConnStr Parse (20k)';         zh = '連線字串解析 (20k)';      savedPct = 93.0;  detail = '5.6 MB vs 80.9 MB' }
    @{ en = 'ORM PointLookup (500x)';      zh = 'ORM 點查詢配置';          savedPct = 88.7;  detail = '199 KB vs 1,757 KB' }
    @{ en = 'Pooled SELECT 1 (500x)';      zh = '池化 SELECT 1 配置';      savedPct = 85.0;  detail = '330 KB vs 2,193 KB' }
    @{ en = 'SQL 2025 JSON+VEC';           zh = 'SQL 2025 JSON+向量';      savedPct = 80.1;  detail = '120 KB vs 605 KB' }
    @{ en = 'Peak WS (Mono8 50k)';         zh = '峰值記憶體 (Mono8 50k)';  savedPct = 76.9;  detail = '24.5 MB vs 106.3 MB' }
    @{ en = 'Peak WS (B1–B10b)';           zh = '峰值記憶體 (B1–B10b)';    savedPct = 57.9;  detail = '44.3 MB vs 105.1 MB' }
    @{ en = 'Cold Start Working Set';      zh = '冷啟動工作集記憶體';       savedPct = 53.4;  detail = '21.8 MB vs 46.7 MB' }
)

function Build-ChartSvg {
    param([string]$Lang)
    $isZh = ($Lang -eq 'zh-TW')
    $W = 980
    $H = 810

    $title = if ($isZh) {
        'Morion SqlClient v1.1.0（NativeAOT）對比官方 Microsoft.Data.SqlClient 7.1.2'
    } else {
        'Morion SqlClient v1.1.0 (NativeAOT) vs Official Microsoft.Data.SqlClient 7.1.2'
    }
    $subtitle = if ($isZh) {
        'AMD Ryzen 7 9800X3D · Windows 11 · .NET 10.0.16 · SQL Server 2022 Express / 2025 LocalDB · 拉丁方陣交叉中位數'
    } else {
        'AMD Ryzen 7 9800X3D · Windows 11 · .NET 10.0.16 · SQL Server 2022 Express / 2025 LocalDB · Latin-Square Medians'
    }
    $p1Title = if ($isZh) {
        '1. 執行加速倍數（相對於官方 7.1.2 = 1.00×，越高越快）'
    } else {
        '1. Execution Speedup vs Official 7.1.2 Baseline (1.00×, Higher = Faster)'
    }
    $p2Title = if ($isZh) {
        '2. 託管配置與記憶體工作集降幅（相對於官方 7.1.2，越高代表節省越多 GC 與記憶體）'
    } else {
        '2. Managed Allocation & Working Set Reduction vs Official 7.1.2 (Higher = More Saved)'
    }
    $legSpeed = if ($isZh) { 'Morion NativeAOT 加速倍數' } else { 'Morion NativeAOT Speedup' }
    $legBase  = if ($isZh) { '官方 7.1.2 基準線 (1.0×)' } else { 'Official 7.1.2 Baseline (1.0×)' }
    $legMem   = if ($isZh) { '託管配置 / 記憶體降幅 (%)' } else { 'Allocation / Memory Reduction (%)' }
    $colP1Hdr = if ($isZh) { '中位數耗時 (Morion vs 官方)' } else { 'Median Latency (Morion vs Official)' }
    $colP2Hdr = if ($isZh) { '實測配置 / 工作集對照' } else { 'Measured Alloc / Working Set' }
    $footer1  = if ($isZh) {
        '註：所有數據均來自同機同庫拉丁方陣交叉量測（Cold Start 27 輪、Micro 6 輪、Real-World 3×3 輪）；完整 P50/P95/P99/P99.9 報表詳見 docs/BENCHMARKS_AND_TESTS.zh-TW.md。'
    } else {
        'Note: All metrics from same-host, same-instance Latin-Square interleaved runs (Cold Start 27 runs, Micro 6 rounds, Real-World 3×3). Full percentiles in docs/BENCHMARKS_AND_TESTS.md.'
    }

    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine("<svg xmlns=""http://www.w3.org/2000/svg"" viewBox=""0 0 $W $H"" width=""$W"" height=""$H"" role=""img"" aria-label=""$(Escape-Xml $title)"">")
    [void]$sb.AppendLine("  <defs>")
    [void]$sb.AppendLine("    <linearGradient id=""bgGrad"" x1=""0"" y1=""0"" x2=""1"" y2=""1"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#0B1120"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#0F172A"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""speedGrad"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#0891B2"" />")
    [void]$sb.AppendLine("      <stop offset=""55%"" stop-color=""#22D3EE"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#2DD4BF"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <linearGradient id=""memGrad"" x1=""0"" y1=""0"" x2=""1"" y2=""0"">")
    [void]$sb.AppendLine("      <stop offset=""0%"" stop-color=""#D97706"" />")
    [void]$sb.AppendLine("      <stop offset=""60%"" stop-color=""#F59E0B"" />")
    [void]$sb.AppendLine("      <stop offset=""100%"" stop-color=""#FDE68A"" />")
    [void]$sb.AppendLine("    </linearGradient>")
    [void]$sb.AppendLine("    <style>")
    [void]$sb.AppendLine("      text { font-family: 'Segoe UI', 'Microsoft JhengHei UI', 'Inter', system-ui, -apple-system, sans-serif; }")
    [void]$sb.AppendLine("      .title { fill: #F8FAFC; font-size: 18px; font-weight: 700; }")
    [void]$sb.AppendLine("      .subtitle { fill: #94A3B8; font-size: 11.5px; }")
    [void]$sb.AppendLine("      .sec-title { fill: #E2E8F0; font-size: 13.5px; font-weight: 700; }")
    [void]$sb.AppendLine("      .legend { fill: #CBD5E1; font-size: 11px; }")
    [void]$sb.AppendLine("      .axis-lbl { fill: #64748B; font-size: 10.5px; font-family: 'Cascadia Code', Consolas, monospace; }")
    [void]$sb.AppendLine("      .base-tag { fill: #F59E0B; font-size: 10.5px; font-weight: 700; font-family: 'Cascadia Code', Consolas, monospace; }")
    [void]$sb.AppendLine("      .row-lbl { fill: #E2E8F0; font-size: 11.5px; font-weight: 600; }")
    [void]$sb.AppendLine("      .val-speed { fill: #67E8F9; font-size: 11.5px; font-weight: 700; font-family: 'Cascadia Code', Consolas, monospace; }")
    [void]$sb.AppendLine("      .val-mem { fill: #FDE68A; font-size: 11.5px; font-weight: 700; font-family: 'Cascadia Code', Consolas, monospace; }")
    [void]$sb.AppendLine("      .detail-col { fill: #94A3B8; font-size: 10.5px; font-family: 'Cascadia Code', Consolas, monospace; }")
    [void]$sb.AppendLine("      .footer { fill: #64748B; font-size: 10.5px; }")
    [void]$sb.AppendLine("    </style>")
    [void]$sb.AppendLine("  </defs>")

    # Card frame
    [void]$sb.AppendLine("  <rect x=""1"" y=""1"" width=""$($W - 2)"" height=""$($H - 2)"" rx=""16"" fill=""url(#bgGrad)"" stroke=""#1E293B"" stroke-width=""1.5"" />")

    # Header
    [void]$sb.AppendLine("  <text x=""28"" y=""34"" class=""title"">$(Escape-Xml $title)</text>")
    [void]$sb.AppendLine("  <text x=""28"" y=""54"" class=""subtitle"">$(Escape-Xml $subtitle)</text>")

    # ==================== PANEL 1: SPEEDUP ====================
    [void]$sb.AppendLine("  <text x=""28"" y=""82"" class=""sec-title"">$(Escape-Xml $p1Title)</text>")
    [void]$sb.AppendLine("  <rect x=""28"" y=""92"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#speedGrad)"" />")
    [void]$sb.AppendLine("  <text x=""47"" y=""100.5"" class=""legend"">$(Escape-Xml $legSpeed)</text>")
    [void]$sb.AppendLine("  <line x1=""236"" y1=""96.5"" x2=""252"" y2=""96.5"" stroke=""#F59E0B"" stroke-width=""2"" stroke-dasharray=""4,3"" />")
    [void]$sb.AppendLine("  <text x=""258"" y=""100.5"" class=""legend"">$(Escape-Xml $legBase)</text>")

    $barLeft = 224.0
    $barMaxW = 500.0
    $maxSp = 8.0
    $p1Top = 122.0
    $p1Pitch = 22.0
    $p1Bot = $p1Top + ($speedItems.Count * $p1Pitch) + 4.0

    foreach ($xt in @(0, 1, 2, 3, 4, 5, 6, 7, 8)) {
        $xx = $barLeft + ($xt / $maxSp) * $barMaxW
        $xxStr = [string]::Format($inv, "{0:0.0}", $xx)
        if ($xt -eq 1) {
            [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$($p1Top - 6)"" x2=""$xxStr"" y2=""$p1Bot"" stroke=""#F59E0B"" stroke-width=""1.5"" stroke-dasharray=""5,3"" opacity=""0.9"" />")
            [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$($p1Top - 11)"" text-anchor=""middle"" class=""base-tag"">1.0×</text>")
        } else {
            $col = if ($xt -eq 0) { "#334155" } else { "#1E293B" }
            [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$($p1Top - 6)"" x2=""$xxStr"" y2=""$p1Bot"" stroke=""$col"" stroke-width=""1"" />")
            [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$($p1Top - 11)"" text-anchor=""middle"" class=""axis-lbl"">${xt}×</text>")
        }
    }
    [void]$sb.AppendLine("  <text x=""952"" y=""$($p1Top - 11)"" text-anchor=""end"" class=""axis-lbl"">$(Escape-Xml $colP1Hdr)</text>")

    for ($i = 0; $i -lt $speedItems.Count; $i++) {
        $it = $speedItems[$i]
        $ry = $p1Top + ($i * $p1Pitch)
        $lbl = if ($isZh) { $it.zh } else { $it.en }
        $bw = [Math]::Max(4.0, ($it.speedup / $maxSp) * $barMaxW)
        $valStr = [string]::Format($inv, "{0:0.00}×", $it.speedup)

        [void]$sb.AppendLine("  <text x=""214"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" text-anchor=""end"" class=""row-lbl"">$(Escape-Xml $lbl)</text>")
        [void]$sb.AppendLine("  <rect x=""$barLeft"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 2.0))"" width=""$([string]::Format($inv, '{0:0.0}', $bw))"" height=""13"" rx=""3.5"" fill=""url(#speedGrad)"" />")
        [void]$sb.AppendLine("  <text x=""$([string]::Format($inv, '{0:0.0}', $barLeft + $bw + 7.0))"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" class=""val-speed"">$valStr</text>")
        [void]$sb.AppendLine("  <text x=""952"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" text-anchor=""end"" class=""detail-col"">$(Escape-Xml $it.detail)</text>")
    }

    # Re-draw crisp 1.0x dashed line over bars
    $x1 = [string]::Format($inv, "{0:0.0}", ($barLeft + (1.0 / $maxSp) * $barMaxW))
    [void]$sb.AppendLine("  <line x1=""$x1"" y1=""$($p1Top - 6)"" x2=""$x1"" y2=""$p1Bot"" stroke=""#F59E0B"" stroke-width=""1.4"" stroke-dasharray=""5,3"" opacity=""0.85"" />")

    # Section divider
    [void]$sb.AppendLine("  <line x1=""28"" y1=""428"" x2=""952"" y2=""428"" stroke=""#1E293B"" stroke-width=""1.2"" />")

    # ==================== PANEL 2: ALLOCATION & MEMORY REDUCTION ====================
    [void]$sb.AppendLine("  <text x=""28"" y=""454"" class=""sec-title"">$(Escape-Xml $p2Title)</text>")
    [void]$sb.AppendLine("  <rect x=""28"" y=""464"" width=""13"" height=""9"" rx=""2.5"" fill=""url(#memGrad)"" />")
    [void]$sb.AppendLine("  <text x=""47"" y=""472.5"" class=""legend"">$(Escape-Xml $legMem)</text>")

    $p2Top = 496.0
    $p2Pitch = 22.0
    $p2Bot = $p2Top + ($memItems.Count * $p2Pitch) + 4.0

    foreach ($pt in @(0, 20, 40, 60, 80, 100)) {
        $xx = $barLeft + ($pt / 100.0) * $barMaxW
        $xxStr = [string]::Format($inv, "{0:0.0}", $xx)
        $col = if ($pt -eq 0) { "#334155" } else { "#1E293B" }
        [void]$sb.AppendLine("  <line x1=""$xxStr"" y1=""$($p2Top - 6)"" x2=""$xxStr"" y2=""$p2Bot"" stroke=""$col"" stroke-width=""1"" />")
        [void]$sb.AppendLine("  <text x=""$xxStr"" y=""$($p2Top - 11)"" text-anchor=""middle"" class=""axis-lbl"">-${pt}%</text>")
    }
    [void]$sb.AppendLine("  <text x=""952"" y=""$($p2Top - 11)"" text-anchor=""end"" class=""axis-lbl"">$(Escape-Xml $colP2Hdr)</text>")

    for ($j = 0; $j -lt $memItems.Count; $j++) {
        $it = $memItems[$j]
        $ry = $p2Top + ($j * $p2Pitch)
        $lbl = if ($isZh) { $it.zh } else { $it.en }
        $bw = [Math]::Max(4.0, ($it.savedPct / 100.0) * $barMaxW)
        $valStr = [string]::Format($inv, "-{0:0.0}%", $it.savedPct)

        [void]$sb.AppendLine("  <text x=""214"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" text-anchor=""end"" class=""row-lbl"">$(Escape-Xml $lbl)</text>")
        [void]$sb.AppendLine("  <rect x=""$barLeft"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 2.0))"" width=""$([string]::Format($inv, '{0:0.0}', $bw))"" height=""13"" rx=""3.5"" fill=""url(#memGrad)"" />")
        [void]$sb.AppendLine("  <text x=""$([string]::Format($inv, '{0:0.0}', $barLeft + $bw + 7.0))"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" class=""val-mem"">$valStr</text>")
        [void]$sb.AppendLine("  <text x=""952"" y=""$([string]::Format($inv, '{0:0.0}', $ry + 12.5))"" text-anchor=""end"" class=""detail-col"">$(Escape-Xml $it.detail)</text>")
    }

    # Footer
    [void]$sb.AppendLine("  <text x=""28"" y=""792"" class=""footer"">$(Escape-Xml $footer1)</text>")
    [void]$sb.AppendLine("</svg>")
    return $sb.ToString()
}

$enPath = Join-Path $AssetsDir "benchmark_speedup_en.svg"
$zhPath = Join-Path $AssetsDir "benchmark_speedup_zh_tw.svg"

[System.IO.File]::WriteAllText($enPath, (Build-ChartSvg -Lang 'en'), $utf8NoBom)
[System.IO.File]::WriteAllText($zhPath, (Build-ChartSvg -Lang 'zh-TW'), $utf8NoBom)

Write-Host "Generated README benchmark SVG charts:"
Write-Host "  EN:    $enPath"
Write-Host "  zh-TW: $zhPath"
