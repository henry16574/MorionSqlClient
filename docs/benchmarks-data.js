window.MORION_SQLCLIENT_BENCHMARKS = {
  environment: [
    "AMD Ryzen 7 9800X3D (8C/16T)",
    "93.4 GB RAM",
    "Windows 11 (10.0.26300)",
    ".NET 10.0.16 (SDK 11.0.101)",
    "SQL Server 2022 Express (np:/tcp:)",
    "SQL Server 2025 LocalDB (17.0.4025.3)",
    "Baseline: Microsoft.Data.SqlClient 7.1.2",
    "Measured: 2026-12-25 (Pass 5 + DisposeAsync Fast Path)"
  ],
  micro: [
    {
      id: "ColdStart",
      cat: "startup",
      nameEn: "Cold Start: Process Launch + Open + SELECT 1 (27 runs)",
      nameZh: "冷啟動：行程啟動 + Open + SELECT 1（27 輪）",
      unit: "ms",
      aot: 68.06, jit: 226.44, official: 278.45,
      speedupAot: 4.09, speedupJit: 1.23,
      allocAot: "22.41 MB WS", allocOfficial: "47.23 MB WS", allocDelta: "-52.6% WS"
    },
    {
      id: "B1",
      cat: "startup",
      nameEn: "B1 · SqlConnectionStringBuilder.Parse (20,000x)",
      nameZh: "B1 · 連線字串解析 (20,000x)",
      unit: "ms",
      aot: 9.68, jit: 43.65, official: 68.60,
      speedupAot: 7.08, speedupJit: 1.57,
      allocAot: "5,625.4 KB", allocOfficial: "80,937.9 KB", allocDelta: "-93.0%"
    },
    {
      id: "B2",
      cat: "pooling",
      nameEn: "B2 · Pooled Open + SELECT 1 (500x)",
      nameZh: "B2 · 池化 Open + SELECT 1 (500x)",
      unit: "ms",
      aot: 42.12, jit: 46.14, official: 64.57,
      speedupAot: 1.53, speedupJit: 1.40,
      allocAot: "325.7 KB", allocOfficial: "2,192.8 KB", allocDelta: "-85.1%"
    },
    {
      id: "B3",
      cat: "pooling",
      nameEn: "B3 · Parameterized PointLookup (500x)",
      nameZh: "B3 · 參數化點查詢 (500x)",
      unit: "ms",
      aot: 25.90, jit: 26.45, official: 40.04,
      speedupAot: 1.55, speedupJit: 1.51,
      allocAot: "241.7 KB", allocOfficial: "1,589.0 KB", allocDelta: "-84.8%"
    },
    {
      id: "B4",
      cat: "streaming",
      nameEn: "B4 · SqlDataReader Stream (100,000 rows)",
      nameZh: "B4 · SqlDataReader 串流（100,000 列）",
      unit: "ms",
      aot: 33.00, jit: 89.36, official: 132.15,
      speedupAot: 4.00, speedupJit: 1.48,
      allocAot: "8,257.7 KB", allocOfficial: "14,843.0 KB", allocDelta: "-44.4%"
    },
    {
      id: "B5",
      cat: "pooling",
      nameEn: "B5 · SqlBatch 10-Cmds × 100 (1,000 cmds)",
      nameZh: "B5 · SqlBatch 十指令批次（1,000 指令）",
      unit: "ms",
      aot: 6.79, jit: 10.23, official: 11.36,
      speedupAot: 1.67, speedupJit: 1.11,
      allocAot: "353.8 KB", allocOfficial: "1,756.0 KB", allocDelta: "-79.9%"
    },
    {
      id: "B6a",
      cat: "streaming",
      nameEn: "B6a · SqlBulkCopy 20,000 rows (DbDataReader)",
      nameZh: "B6a · SqlBulkCopy 20,000 列（DbDataReader）",
      unit: "ms",
      aot: 34.52, jit: 35.60, official: 62.75,
      speedupAot: 1.82, speedupJit: 1.76,
      allocAot: "26.9 KB", allocOfficial: "14,419.2 KB", allocDelta: "-99.8%"
    },
    {
      id: "B6b",
      cat: "streaming",
      nameEn: "B6b · SqlBulkCopy 20,000 rows ([SqlRowSource] vs DataTable)",
      nameZh: "B6b · SqlBulkCopy 20,000 列（[SqlRowSource] vs DataTable）",
      unit: "ms",
      aot: 34.28, jit: 35.12, official: 47.40,
      speedupAot: 1.38, speedupJit: 1.35,
      allocAot: "27.0 KB", allocOfficial: "16,425.0 KB", allocDelta: "-99.8%"
    },
    {
      id: "B7",
      cat: "streaming",
      nameEn: "B7 · TVP SqlDataRecord (10,000 rows)",
      nameZh: "B7 · TVP SqlDataRecord（10,000 列）",
      unit: "ms",
      aot: 17.02, jit: 21.95, official: 21.92,
      speedupAot: 1.29, speedupJit: 1.00,
      allocAot: "36.2 KB", allocOfficial: "885.3 KB", allocDelta: "-95.9%"
    },
    {
      id: "B8",
      cat: "sql2025",
      nameEn: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      nameZh: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      unit: "ms",
      aot: 19.82, jit: 28.96, official: 32.39,
      speedupAot: 1.63, speedupJit: 1.12,
      allocAot: "117.1 KB", allocOfficial: "604.6 KB", allocDelta: "-80.6%"
    },
    {
      id: "B9",
      cat: "sql2025",
      nameEn: "B9 · SourceGen UDT Roundtrip (100,000 ops · 14.04M ops/s)",
      nameZh: "B9 · SourceGen UDT 編解碼往返（100,000 次 · 14.04M ops/s）",
      unit: "ms",
      aot: 7.12, jit: 18.78, official: null,
      speedupAot: null, speedupJit: null,
      allocAot: "1.5 KB", allocOfficial: "N/A", allocDelta: "0 B steady"
    },
    {
      id: "B10a",
      cat: "orm",
      nameEn: "B10a · Micro-ORM PointLookup (500x, Interceptor vs Official)",
      nameZh: "B10a · Micro-ORM 點查詢（500x，攔截器 vs 官方）",
      unit: "ms",
      aot: 19.16, jit: 23.84, official: 40.79,
      speedupAot: 2.13, speedupJit: 1.71,
      allocAot: "198.7 KB", allocOfficial: "1,757.3 KB", allocDelta: "-88.7%"
    },
    {
      id: "B10b",
      cat: "orm",
      nameEn: "B10b · Micro-ORM 100k Stream (QueryUnbufferedAsync)",
      nameZh: "B10b · Micro-ORM 100k 串流（QueryUnbufferedAsync）",
      unit: "ms",
      aot: 33.65, jit: 41.72, official: 59.36,
      speedupAot: 1.76, speedupJit: 1.42,
      allocAot: "14,504.9 KB", allocOfficial: "21,093.3 KB", allocDelta: "-31.2%"
    }
  ],
  realworld: [
    { id: "W1a", nameEn: "W1a · Pool Saturation (32×25, MaxPool=16)", nameZh: "W1a · 連線池飽和 (32×25, MaxPool=16)", aot: "4.66 ms", jit: "5.15 ms", off: "10.27 ms", speedup: "2.21×", p99: "319 vs 892 µs (2.80×)", alloc: "-68.0%" },
    { id: "W1b", nameEn: "W1b · Pool Cold Burst (64×25, MaxPool=64)", nameZh: "W1b · 連線池冷突發 (64×25, MaxPool=64)", aot: "21.85 ms", jit: "23.56 ms", off: "38.51 ms", speedup: "1.76×", p99: "5,150 vs 30,105 µs (5.85×)", alloc: "-21.4%" },
    { id: "W2", nameEn: "W2 · TCP + TLS Mandatory (16×25)", nameZh: "W2 · TCP + TLS 強制加密 (16×25)", aot: "5.66 ms", jit: "6.45 ms", off: "14.28 ms", speedup: "2.52×", p99: "488 vs 6,002 µs (12.30×)", alloc: "-74.7%" },
    { id: "W3", nameEn: "W3 · 32-Worker Async Tx (480 tx, 80/20)", nameZh: "W3 · 32 併發非同步交易 (480 筆)", aot: "13.69 ms", jit: "30.06 ms", off: "29.69 ms", speedup: "2.17×", p99: "2,068 vs 13,378 µs (6.47×)", alloc: "-50.3%" },
    { id: "W4", nameEn: "W4 · SqlBatch 50-Cmds × 20 (1,000 cmds)", nameZh: "W4 · SqlBatch 50 指令 × 20 批次", aot: "69.31 ms", jit: "90.71 ms", off: "90.75 ms", speedup: "1.31×", p99: "P50 3,520 vs 4,624 µs", alloc: "-44.9%" },
    { id: "W5", nameEn: "W5 · Master-Detail QueryMultipleAsync (200x)", nameZh: "W5 · 主明細多結果集查詢 (200x)", aot: "23.52 ms", jit: "28.22 ms", off: "30.37 ms", speedup: "1.29×", p99: "P50 115 vs 139 µs", alloc: "-74.6%" },
    { id: "W6", nameEn: "W6 · Dynamic IN @Ids 10/100/200 (150q)", nameZh: "W6 · 動態 IN @Ids 10/100/200 (150 查詢)", aot: "97.17 ms", jit: "118.70 ms", off: "105.47 ms", speedup: "1.09×", p99: "P50 485 vs 547 µs", alloc: "-62.4%" },
    { id: "W7", nameEn: "W7 · MARS 4×Reader + Scalar (80 ops)", nameZh: "W7 · MARS 四重疊讀取 + 純量 (80 次)", aot: "15.80 ms", jit: "16.36 ms", off: "15.24 ms", speedup: "0.96×", p99: "1,187 vs 1,112 µs · WS -41.6%", alloc: "-46.2%" },
    { id: "W8", nameEn: "W8 · SQL 2025 2KB JSON + VECTOR(1536) (100x)", nameZh: "W8 · SQL 2025 2KB JSON + 1536 維向量", aot: "52.32 ms", jit: "63.80 ms", off: "79.12 ms", speedup: "1.51×", p99: "P50 486 vs 742 µs · WS -53.0%", alloc: "-99.6%" },
    { id: "W9", nameEn: "W9 · readonly record struct 100k Agg (20x)", nameZh: "W9 · 值型別 10 萬列融合聚合 (20x)", aot: "19.15 ms", jit: "47.88 ms", off: "61.79 ms", speedup: "3.23×", p99: "1,356 vs 3,949 µs · WS -53.0%", alloc: "-99.1%" }
  ],
  media: [
    { nameEn: "M1 · BulkInsert 50,000 × 64 KiB Mono8 (3,125 MiB)", nameZh: "M1 · 批次寫入 50,000 × 64 KiB Mono8 (3,125 MiB)", aot: "4.15 s", jit: "4.06 s", off: "4.27 s", speedup: "1.03× (JIT 1.05×)", alloc: "0.4 vs 139.7 MB", delta: "-99.7%" },
    { nameEn: "M2 · SequentialStream 50,000 × 64 KiB (3,125 MiB)", nameZh: "M2 · 循序串流讀取 50,000 × 64 KiB (3,125 MiB)", aot: "30.02 s", jit: "28.12 s", off: "27.72 s", speedup: "0.92× (JIT 0.99×)", alloc: "0.0 vs 6.1 MB", delta: "-100.0%" },
    { nameEn: "M3 · RandomPointRead 2,000 × 64 KiB (125 MiB)", nameZh: "M3 · 隨機點讀取 2,000 × 64 KiB (125 MiB)", aot: "1.23 s", jit: "1.31 s", off: "1.25 s", speedup: "1.02× (JIT 0.95×)", alloc: "0.8 vs 4.3 MB", delta: "-81.4%" },
    { nameEn: "Peak Working Set (M1–M3 3,125 MiB Streaming)", nameZh: "峰值工作集記憶體（M1–M3 3,125 MiB 串流）", aot: "25.13 MB", jit: "56.05 MB", off: "106.79 MB", speedup: "—", alloc: "25.13 vs 106.79 MB", delta: "-76.5% WS" }
  ],
  tradeoffs: [
    {
      titleEn: "Server-Bound Large Streaming (M2 Trade-Off)",
      titleZh: "伺服器主導大型串流（M2 權衡說明）",
      badge: "Honest Trade-Off",
      ref: "Morion JIT 28.12 s vs Official 27.72 s",
      score: "0.0 MB Alloc · -76.5% WS",
      bodyEn: "On 3,125 MiB sequential VARBINARY(MAX) reads, Morion JIT (28.12 s) matches Official (27.72 s) within min–max variance (25.36–28.20 vs 21.71–29.47 s) while NativeAOT (30.02 s) trades ~8% median throughput for 0.0 MB managed allocation and 25.13 MB Peak WS (-76.5% vs 106.79 MB).",
      bodyZh: "在 3,125 MiB 連續 VARBINARY(MAX) 串流讀取中，Morion JIT（28.12 s）與官方（27.72 s）處於誤差範圍內（無顯著差異）；NativeAOT（30.02 s）因無動態 PGO 換取了 0.0 MB 託管配置與 25.13 MB 峰值工作集（降幅 76.5%）。"
    },
    {
      titleEn: "Concurrency & Tail-Latency Scaling (W1–W3)",
      titleZh: "高併發與尾端延遲擴展性（W1–W3）",
      badge: "2.8×–12.3× P99",
      ref: "System.Threading.Lock + Zero-Alloc DisposeAsync",
      score: "Zero Forced GC",
      bodyEn: "Under 16–64 concurrent workers (saturation, cold burst, TCP+TLS, and async transactions), Morion eliminates lock contention and GC stalls — lowering P99 latency by 2.80× (W1a), 5.85× (W1b), 12.30× (W2), and 6.47× (W3).",
      bodyZh: "在 16–64 併發工作執行緒（飽和、冷突發、TCP+TLS 與非同步交易）下，Morion 消除鎖爭用與 GC 停頓，使 P99 尾端延遲大幅降低 2.80×（W1a）、5.85×（W1b）、12.30×（W2）與 6.47×（W3）。"
    }
  ],
  verification: [
    {
      titleEn: "Morion.SqlClient.OrmTests",
      titleZh: "Morion.SqlClient.OrmTests（單元／產生器／實機）",
      standard: "MSTest + Roslyn CSharpGeneratorDriver + Live SQL",
      ref: "Windows x64 · Release",
      passed: 946, total: 946,
      detailsEn: "Covers Interceptor ORM, incremental generator cache verification (all 5 generators), MSQL003–006, QueryInto(Span/Memory), fused async OUTPUT/ReturnValue read-back, overflow & cancellation recovery, zero-alloc buffered DisposeAsync fast path, re-entrant UDT codecs & bracketed lookup, SqlVector<Half> 65,536-pattern SIMD exactness, TLS, transport, and concurrency stress.",
      detailsZh: "涵蓋 Interceptor ORM、全部 5 組 SourceGen 增量快取驗證、MSQL003–006、QueryInto(Span/Memory)、Fused 非同步 OUTPUT/ReturnValue 讀回、溢位與取消恢復、零配置緩衝 DisposeAsync 快路徑、可重入 UDT 與方括號查找、SqlVector<Half> 全 65,536 位元 SIMD 等價性、TLS、傳輸層與並發壓測。"
    },
    {
      titleEn: "Morion.SqlClient.OracleTests",
      titleZh: "Morion.SqlClient.OracleTests（雙盲對照）",
      standard: "In-Process extern alias vs Microsoft.Data.SqlClient 7.1.2",
      ref: "Windows & Linux · 0 Diff",
      passed: 29, total: 29,
      detailsEn: "Double-blind side-by-side result, type, exception, and edge-case equivalence against official Microsoft.Data.SqlClient 7.1.2 in the same test process.",
      detailsZh: "於同行程內透過 extern alias 與官方 Microsoft.Data.SqlClient 7.1.2 進行雙盲結果、型別與邊界行為對照。"
    },
    {
      titleEn: "Morion.SqlClient.AotSmoke (NativeAOT)",
      titleZh: "Morion.SqlClient.AotSmoke（NativeAOT 實機）",
      standard: "PublishAot=true · TrimMode=full · 0 IL Warnings",
      ref: "win-x64 14.50 MB · linux-x64 14.68 MiB",
      passed: 16, total: 16,
      detailsEn: "Single-file NativeAOT executable passing all 16 live SQL Server scenarios (BulkCopy, TVP, SQL 2025 JSON/VECTOR, UDT, MARS, Pooling, Micro-ORM, Serilog 3,833 driver events).",
      detailsZh: "單一 NativeAOT 執行檔實機通過全部 16 項場景（BulkCopy、TVP、SQL 2025 JSON/VECTOR、UDT、MARS、連線池、Micro-ORM 與 Serilog 3,833 筆驅動事件）。"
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
    { label: "2. Full Automated Test Suite (946 OrmTests + 29 OracleTests)", cmd: "dotnet test .\\MorionSqlClient.sln -c Release --no-build --nologo" },
    { label: "3. NativeAOT Publish & Live Smoke (win-x64, 0 IL Warnings)", cmd: "dotnet publish .\\samples\\Morion.SqlClient.AotSmoke\\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64; .\\samples\\Morion.SqlClient.AotSmoke\\bin\\Release\\net10.0\\win-x64\\publish\\Morion.SqlClient.AotSmoke.exe" },
    { label: "4. Micro-Benchmark Suite (B1–B10b + Cold Start, 6-Round Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-benchmark.ps1" },
    { label: "5. Real-World Scenario Suite (W1a–W9, 3×3 Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-realworld-benchmark.ps1" },
    { label: "6. 50,000 Mono8 Media Streaming Suite (M1–M3, 3,125 MiB)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-mono8-benchmark.ps1" }
  ]
};
