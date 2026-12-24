window.MORION_SQLCLIENT_BENCHMARKS = {
  environment: [
    "AMD Ryzen 7 9800X3D (8C/16T)",
    "93.4 GB RAM",
    "Windows 11 (10.0.26300)",
    ".NET 10.0.16 (SDK 11.0.101)",
    "SQL Server 2022 Express (np:/tcp:)",
    "SQL Server 2025 LocalDB (17.0.4025.3)",
    "Baseline: Microsoft.Data.SqlClient 7.1.2"
  ],
  micro: [
    {
      id: "ColdStart",
      cat: "startup",
      nameEn: "Cold Start: Process Launch + Open + SELECT 1 (27 runs)",
      nameZh: "冷啟動：行程啟動 + Open + SELECT 1（27 輪）",
      unit: "ms",
      aot: 70.08, jit: 215.72, official: 296.27,
      speedupAot: 4.23, speedupJit: 1.37,
      allocAot: "22.17 MB WS", allocOfficial: "47.11 MB WS", allocDelta: "-52.9% WS"
    },
    {
      id: "B1",
      cat: "startup",
      nameEn: "B1 · SqlConnectionStringBuilder.Parse (20,000x)",
      nameZh: "B1 · 連線字串解析 (20,000x)",
      unit: "ms",
      aot: 10.34, jit: 11.31, official: 69.02,
      speedupAot: 6.67, speedupJit: 6.10,
      allocAot: "5,625.4 KB", allocOfficial: "80,937.9 KB", allocDelta: "-93.0%"
    },
    {
      id: "B2",
      cat: "pooling",
      nameEn: "B2 · Pooled Open + SELECT 1 (500x)",
      nameZh: "B2 · 池化 Open + SELECT 1 (500x)",
      unit: "ms",
      aot: 37.86, jit: 42.34, official: 66.26,
      speedupAot: 1.75, speedupJit: 1.56,
      allocAot: "325.7 KB", allocOfficial: "2,192.8 KB", allocDelta: "-85.1%"
    },
    {
      id: "B3",
      cat: "pooling",
      nameEn: "B3 · Parameterized PointLookup (500x)",
      nameZh: "B3 · 參數化點查詢 (500x)",
      unit: "ms",
      aot: 16.96, jit: 19.65, official: 37.58,
      speedupAot: 2.22, speedupJit: 1.91,
      allocAot: "237.8 KB", allocOfficial: "1,589.0 KB", allocDelta: "-85.0%"
    },
    {
      id: "B4",
      cat: "streaming",
      nameEn: "B4 · SqlDataReader Stream (100,000 rows)",
      nameZh: "B4 · SqlDataReader 串流（100,000 列）",
      unit: "ms",
      aot: 30.27, jit: 33.76, official: 116.66,
      speedupAot: 3.85, speedupJit: 3.46,
      allocAot: "8,260.3 KB", allocOfficial: "14,843.0 KB", allocDelta: "-44.4%"
    },
    {
      id: "B5",
      cat: "pooling",
      nameEn: "B5 · SqlBatch 10-Cmds × 100 (1,000 cmds)",
      nameZh: "B5 · SqlBatch 十指令批次（1,000 指令）",
      unit: "ms",
      aot: 5.34, jit: 5.37, official: 13.32,
      speedupAot: 2.50, speedupJit: 2.48,
      allocAot: "353.1 KB", allocOfficial: "1,756.0 KB", allocDelta: "-79.9%"
    },
    {
      id: "B6",
      cat: "streaming",
      nameEn: "B6 · SqlBulkCopy 20,000 rows ([SqlRowSource] vs DataTable)",
      nameZh: "B6 · SqlBulkCopy 20,000 列（[SqlRowSource] vs DataTable）",
      unit: "ms",
      aot: 34.65, jit: 34.72, official: 61.55,
      speedupAot: 1.78, speedupJit: 1.77,
      allocAot: "26.2 KB", allocOfficial: "14,420.7 KB", allocDelta: "-99.8%"
    },
    {
      id: "B6b",
      cat: "streaming",
      nameEn: "B6b · SqlBulkCopy 20,000 rows (SourceGen vs DbDataReader)",
      nameZh: "B6b · SqlBulkCopy 20,000 列（SourceGen vs DbDataReader）",
      unit: "ms",
      aot: 33.77, jit: 36.11, official: 49.18,
      speedupAot: 1.46, speedupJit: 1.36,
      allocAot: "26.3 KB", allocOfficial: "16,406.4 KB", allocDelta: "-99.8%"
    },
    {
      id: "B7",
      cat: "streaming",
      nameEn: "B7 · TVP SqlDataRecord (10,000 rows)",
      nameZh: "B7 · TVP SqlDataRecord（10,000 列）",
      unit: "ms",
      aot: 17.22, jit: 17.07, official: 21.82,
      speedupAot: 1.27, speedupJit: 1.28,
      allocAot: "34.5 KB", allocOfficial: "885.3 KB", allocDelta: "-96.1%"
    },
    {
      id: "B8",
      cat: "sql2025",
      nameEn: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      nameZh: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      unit: "ms",
      aot: 15.50, jit: 15.14, official: 31.34,
      speedupAot: 2.02, speedupJit: 2.07,
      allocAot: "115.6 KB", allocOfficial: "604.6 KB", allocDelta: "-80.9%"
    },
    {
      id: "B9",
      cat: "sql2025",
      nameEn: "B9 · SourceGen UDT Roundtrip (100,000 ops · 14.74M ops/s)",
      nameZh: "B9 · SourceGen UDT 編解碼往返（100,000 次 · 14.74M ops/s）",
      unit: "ms",
      aot: 6.78, jit: 5.71, official: null,
      speedupAot: null, speedupJit: null,
      allocAot: "1.5 KB", allocOfficial: "N/A", allocDelta: "0 B steady"
    },
    {
      id: "B10a",
      cat: "orm",
      nameEn: "B10a · Micro-ORM PointLookup (500x, Interceptor vs Official)",
      nameZh: "B10a · Micro-ORM 點查詢（500x，攔截器 vs 官方）",
      unit: "ms",
      aot: 23.03, jit: 26.86, official: 38.98,
      speedupAot: 1.69, speedupJit: 1.45,
      allocAot: "179.2 KB", allocOfficial: "1,757.3 KB", allocDelta: "-89.8%"
    },
    {
      id: "B10b",
      cat: "orm",
      nameEn: "B10b · Micro-ORM 100k Stream (QueryUnbufferedAsync)",
      nameZh: "B10b · Micro-ORM 100k 串流（QueryUnbufferedAsync）",
      unit: "ms",
      aot: 31.00, jit: 36.13, official: 72.91,
      speedupAot: 2.35, speedupJit: 2.02,
      allocAot: "14,459.0 KB", allocOfficial: "21,093.3 KB", allocDelta: "-31.5%"
    }
  ],
  realworld: [
    { id: "W1a", nameEn: "W1a · Pool Saturation (32×25, MaxPool=16)", nameZh: "W1a · 連線池飽和 (32×25, MaxPool=16)", aot: "4.07 ms", jit: "4.36 ms", off: "8.30 ms", speedup: "2.04×", p99: "296 vs 952 µs (3.22×)", alloc: "-68.2%" },
    { id: "W1b", nameEn: "W1b · Pool Cold Burst (64×25, MaxPool=64)", nameZh: "W1b · 連線池冷突發 (64×25, MaxPool=64)", aot: "20.41 ms", jit: "25.43 ms", off: "37.75 ms", speedup: "1.85×", p99: "4,715 vs 29,616 µs (6.28×)", alloc: "-21.0%" },
    { id: "W2", nameEn: "W2 · TCP + TLS Mandatory (16×25)", nameZh: "W2 · TCP + TLS 強制加密 (16×25)", aot: "5.31 ms", jit: "5.31 ms", off: "15.37 ms", speedup: "2.89×", p99: "478 vs 6,319 µs (13.2×)", alloc: "-74.8%" },
    { id: "W3", nameEn: "W3 · 32-Worker Async Tx (480 tx, 80/20)", nameZh: "W3 · 32 併發非同步交易 (480 筆)", aot: "12.78 ms", jit: "14.54 ms", off: "17.77 ms", speedup: "1.39×", p99: "1,604 vs 10,196 µs (6.36×)", alloc: "-54.5%" },
    { id: "W4", nameEn: "W4 · SqlBatch 50-Cmds × 20 (1,000 cmds)", nameZh: "W4 · SqlBatch 50 指令 × 20 批次", aot: "74.65 ms", jit: "78.89 ms", off: "91.67 ms", speedup: "1.23×", p99: "P50 3,561 vs 4,522 µs", alloc: "-45.0%" },
    { id: "W5", nameEn: "W5 · Master-Detail QueryMultipleAsync (200x)", nameZh: "W5 · 主明細多結果集查詢 (200x)", aot: "22.31 ms", jit: "25.00 ms", off: "28.88 ms", speedup: "1.29×", p99: "P50 110 vs 128 µs", alloc: "-74.8%" },
    { id: "W6", nameEn: "W6 · Dynamic IN @Ids 10/100/200 (150q)", nameZh: "W6 · 動態 IN @Ids 10/100/200 (150 查詢)", aot: "96.89 ms", jit: "97.69 ms", off: "104.51 ms", speedup: "1.08×", p99: "P50 481 vs 569 µs", alloc: "-62.3%" },
    { id: "W7", nameEn: "W7 · MARS 4×Reader + Scalar (80 ops)", nameZh: "W7 · MARS 四重疊讀取 + 純量 (80 次)", aot: "15.81 ms", jit: "15.71 ms", off: "17.36 ms", speedup: "1.10×", p99: "1,249 vs 1,252 µs · WS -41.9%", alloc: "-46.1%" },
    { id: "W8", nameEn: "W8 · SQL 2025 2KB JSON + VECTOR(1536) (100x)", nameZh: "W8 · SQL 2025 2KB JSON + 1536 維向量", aot: "53.93 ms", jit: "54.48 ms", off: "63.39 ms", speedup: "1.18×", p99: "P50 486 vs 588 µs · WS -54.0%", alloc: "-99.6%" },
    { id: "W9", nameEn: "W9 · readonly record struct 100k Agg (20x)", nameZh: "W9 · 值型別 10 萬列融合聚合 (20x)", aot: "17.57 ms", jit: "23.62 ms", off: "57.23 ms", speedup: "3.26×", p99: "1,249 vs 4,089 µs · WS -54.0%", alloc: "-99.5%" }
  ],
  media: [
    { nameEn: "M1 · BulkInsert 50,000 × 64 KiB Mono8 (3,125 MiB)", nameZh: "M1 · 批次寫入 50,000 × 64 KiB Mono8 (3,125 MiB)", aot: "3.76 s", jit: "3.92 s", off: "3.88 s", speedup: "1.03×", alloc: "0.3 vs 142.0 MB", delta: "-99.8%" },
    { nameEn: "M2 · SequentialStream 50,000 × 64 KiB (3,125 MiB)", nameZh: "M2 · 循序串流讀取 50,000 × 64 KiB (3,125 MiB)", aot: "30.80 s", jit: "25.48 s", off: "26.09 s", speedup: "0.85× (JIT 1.02×)", alloc: "0.0 vs 6.1 MB", delta: "-100.0%" },
    { nameEn: "M3 · RandomPointRead 2,000 × 64 KiB (125 MiB)", nameZh: "M3 · 隨機點讀取 2,000 × 64 KiB (125 MiB)", aot: "1.26 s", jit: "1.26 s", off: "1.24 s", speedup: "0.99×", alloc: "0.8 vs 4.3 MB", delta: "-81.4%" },
    { nameEn: "Peak Working Set (M1–M3 3,125 MiB Streaming)", nameZh: "峰值工作集記憶體（M1–M3 3,125 MiB 串流）", aot: "24.11 MB", jit: "48.03 MB", off: "105.46 MB", speedup: "—", alloc: "24.11 vs 105.46 MB", delta: "-77.1% WS" }
  ],
  tradeoffs: [
    {
      titleEn: "Server-Bound Large Streaming (M2 Trade-Off)",
      titleZh: "伺服器主導大型串流（M2 權衡說明）",
      badge: "Honest Trade-Off",
      ref: "Morion JIT 25.48 s vs Official 26.09 s",
      score: "0.0 MB Alloc · -77.1% WS",
      bodyEn: "On 3,125 MiB sequential VARBINARY(MAX) reads, Morion JIT (25.48 s) slightly edges Official (26.09 s) while NativeAOT (30.80 s) trades ~15% raw throughput for 0.0 MB managed allocation and 24.11 MB Peak WS (-77.1% vs 105.46 MB) without Tiered PGO.",
      bodyZh: "在 3,125 MiB 連續 VARBINARY(MAX) 串流讀取中，Morion JIT（25.48 s）略快於官方（26.09 s）；NativeAOT（30.80 s）因未啟用動態 PGO 換取了 0.0 MB 託管配置與 24.11 MB 峰值工作集（降幅 77.1%）。"
    },
    {
      titleEn: "Concurrency & Tail-Latency Scaling (W1–W3)",
      titleZh: "高併發與尾端延遲擴展性（W1–W3）",
      badge: "3.2×–13.2× P99",
      ref: "System.Threading.Lock + Direct Handoff",
      score: "Zero Forced GC",
      bodyEn: "Under 16–64 concurrent workers (saturation, cold burst, TCP+TLS, and async transactions), Morion eliminates lock contention and GC stalls — lowering P99 latency by 3.22× (W1a), 6.28× (W1b), 13.2× (W2), and 6.36× (W3).",
      bodyZh: "在 16–64 併發工作執行緒（飽和、冷突發、TCP+TLS 與非同步交易）下，Morion 消除鎖爭用與 GC 停頓，使 P99 尾端延遲大幅降低 3.22×（W1a）、6.28×（W1b）、13.2×（W2）與 6.36×（W3）。"
    }
  ],
  verification: [
    {
      titleEn: "Morion.SqlClient.OrmTests",
      titleZh: "Morion.SqlClient.OrmTests（單元／產生器／實機）",
      standard: "MSTest + Roslyn CSharpGeneratorDriver + Live SQL",
      ref: "Windows x64 · Release",
      passed: 498, total: 498,
      detailsEn: "Covers Interceptor ORM, incremental generator cache verification (all 5 generators), MSQL003–006, QueryInto(Span/Memory), fused async OUTPUT/ReturnValue read-back, overflow & cancellation recovery, re-entrant UDT codecs & bracketed lookup, SqlVector<Half> 65,536-pattern SIMD exactness, TLS, transport, and concurrency stress.",
      detailsZh: "涵蓋 Interceptor ORM、全部 5 組 SourceGen 增量快取驗證、MSQL003–006、QueryInto(Span/Memory)、Fused 非同步 OUTPUT/ReturnValue 讀回、溢位與取消恢復、可重入 UDT 與方括號查找、SqlVector<Half> 全 65,536 位元 SIMD 等價性、TLS、傳輸層與並發壓測。"
    },
    {
      titleEn: "Morion.SqlClient.OracleTests",
      titleZh: "Morion.SqlClient.OracleTests（雙盲對照）",
      standard: "In-Process extern alias vs Microsoft.Data.SqlClient 7.1.2",
      ref: "Windows & Linux · 0 Diff",
      passed: 19, total: 19,
      detailsEn: "Double-blind side-by-side result, type, exception, and edge-case equivalence against official Microsoft.Data.SqlClient 7.1.2 in the same test process.",
      detailsZh: "於同行程內透過 extern alias 與官方 Microsoft.Data.SqlClient 7.1.2 進行雙盲結果、型別與邊界行為對照。"
    },
    {
      titleEn: "Morion.SqlClient.AotSmoke (NativeAOT)",
      titleZh: "Morion.SqlClient.AotSmoke（NativeAOT 實機）",
      standard: "PublishAot=true · TrimMode=full · 0 IL Warnings",
      ref: "win-x64 14.05 MB · linux-x64 14.68 MiB",
      passed: 16, total: 16,
      detailsEn: "Single-file NativeAOT executable passing all 16 live SQL Server scenarios (BulkCopy, TVP, SQL 2025 JSON/VECTOR, UDT, MARS, Pooling, Micro-ORM, Serilog 3,841 events).",
      detailsZh: "單一 NativeAOT 執行檔實機通過全部 16 項場景（BulkCopy、TVP、SQL 2025 JSON/VECTOR、UDT、MARS、連線池、Micro-ORM 與 Serilog 3,841 筆事件）。"
    },
    {
      titleEn: "FullFeatureDemo & Android 16 Smoke",
      titleZh: "FullFeatureDemo 與 Android 16 實機驗證",
      standard: "Dual-Driver 82 [MATCH] + net10.0-android API 36",
      ref: "android-arm64 6.86 MiB · 0 Native .so",
      passed: 100, total: 100,
      detailsEn: "FullFeatureDemo: 12/12 suites, 82/82 [MATCH] (0 [DIFF]). AndroidSmoke on KVM API 36 emulator: 18/18 passed incl. Android SslStream.JavaProxy TLS 1.2, BulkCopy, TVP, JSON/VECTOR, UDT, and Serilog (3,565 events).",
      detailsZh: "FullFeatureDemo：12/12 套件 82/82 [MATCH]（0 差異）。Android 16 API 36 模擬器實機 AndroidSmoke：18/18 全數通過（含 JavaProxy TLS 1.2、BulkCopy、TVP、JSON/VECTOR、UDT 與 Serilog 3,565 筆事件）。"
    }
  ],
  repro: [
    { label: "1. Release Build (0 Warnings)", cmd: "dotnet build .\\MorionSqlClient.sln -c Release --no-incremental --nologo" },
    { label: "2. Full Automated Test Suite (498 OrmTests + 19 OracleTests)", cmd: "dotnet test .\\MorionSqlClient.sln -c Release --no-build --nologo" },
    { label: "3. NativeAOT Publish & Live Smoke (win-x64, 0 IL Warnings)", cmd: "dotnet publish .\\samples\\Morion.SqlClient.AotSmoke\\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64; .\\samples\\Morion.SqlClient.AotSmoke\\bin\\Release\\net10.0\\win-x64\\publish\\Morion.SqlClient.AotSmoke.exe" },
    { label: "4. Micro-Benchmark Suite (B1–B10b + Cold Start, 6-Round Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-benchmark.ps1" },
    { label: "5. Real-World Scenario Suite (W1a–W9, 3×3 Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-realworld-benchmark.ps1" },
    { label: "6. 50,000 Mono8 Media Streaming Suite (M1–M3, 3,125 MiB)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-mono8-benchmark.ps1" }
  ]
};
