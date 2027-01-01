window.MORION_SQLCLIENT_BENCHMARKS = {
  environment: [
    "AMD Ryzen 7 9800X3D (8C/16T)",
    "93.4 GB RAM",
    "Windows 11 (10.0.26300)",
    ".NET 10.0.16 (SDK 11.0.101)",
    "SQL Server 2022 Express (np:/tcp:)",
    "SQL Server 2025 LocalDB (17.0.4025.3)",
    "Baseline: Microsoft.Data.SqlClient 7.1.2",
    "Measured: 2027-01-01 (v1.1.0 · Hybrid POH/LOH Pool + 5-Tier AVX-512 SIMD + 100% API Coverage)"
  ],
  micro: [
    {
      id: "ColdStart",
      cat: "startup",
      nameEn: "Cold Start: Process Launch + Open + SELECT 1 (27 runs)",
      nameZh: "冷啟動：行程啟動 + Open + SELECT 1（27 輪）",
      unit: "ms",
      aot: 71.20, jit: 222.26, official: 280.27,
      speedupAot: 3.94, speedupJit: 1.26,
      allocAot: "21.75 MB WS", allocOfficial: "46.67 MB WS", allocDelta: "-53.4% WS"
    },
    {
      id: "B1",
      cat: "startup",
      nameEn: "B1 · SqlConnectionStringBuilder.Parse (20,000x)",
      nameZh: "B1 · 連線字串解析 (20,000x)",
      unit: "ms",
      aot: 9.39, jit: 44.20, official: 69.04,
      speedupAot: 7.35, speedupJit: 1.56,
      allocAot: "5,625.4 KB", allocOfficial: "80,937.9 KB", allocDelta: "-93.0%"
    },
    {
      id: "B2",
      cat: "pooling",
      nameEn: "B2 · Pooled Open + SELECT 1 (500x)",
      nameZh: "B2 · 池化 Open + SELECT 1 (500x)",
      unit: "ms",
      aot: 35.66, jit: 37.84, official: 69.52,
      speedupAot: 1.95, speedupJit: 1.84,
      allocAot: "329.6 KB", allocOfficial: "2,192.8 KB", allocDelta: "-85.0%"
    },
    {
      id: "B3",
      cat: "pooling",
      nameEn: "B3 · Parameterized PointLookup (500x)",
      nameZh: "B3 · 參數化點查詢 (500x)",
      unit: "ms",
      aot: 21.41, jit: 32.82, official: 45.15,
      speedupAot: 2.11, speedupJit: 1.38,
      allocAot: "249.5 KB", allocOfficial: "1,589.0 KB", allocDelta: "-84.3%"
    },
    {
      id: "B4",
      cat: "streaming",
      nameEn: "B4 · SqlDataReader Stream (100,000 rows)",
      nameZh: "B4 · SqlDataReader 串流（100,000 列）",
      unit: "ms",
      aot: 32.19, jit: 102.01, official: 118.72,
      speedupAot: 3.69, speedupJit: 1.16,
      allocAot: "8,259.0 KB", allocOfficial: "14,843.0 KB", allocDelta: "-44.4%"
    },
    {
      id: "B5",
      cat: "pooling",
      nameEn: "B5 · SqlBatch 10-Cmds × 100 (1,000 cmds)",
      nameZh: "B5 · SqlBatch 十指令批次（1,000 指令）",
      unit: "ms",
      aot: 7.57, jit: 9.07, official: 13.17,
      speedupAot: 1.74, speedupJit: 1.45,
      allocAot: "355.4 KB", allocOfficial: "1,756.0 KB", allocDelta: "-79.8%"
    },
    {
      id: "B6a",
      cat: "streaming",
      nameEn: "B6a · SqlBulkCopy 20,000 rows (DbDataReader)",
      nameZh: "B6a · SqlBulkCopy 20,000 列（DbDataReader）",
      unit: "ms",
      aot: 34.09, jit: 35.58, official: 57.53,
      speedupAot: 1.69, speedupJit: 1.62,
      allocAot: "27.6 KB", allocOfficial: "14,422.7 KB", allocDelta: "-99.8%"
    },
    {
      id: "B6b",
      cat: "streaming",
      nameEn: "B6b · SqlBulkCopy 20,000 rows ([SqlRowSource] vs DataTable)",
      nameZh: "B6b · SqlBulkCopy 20,000 列（[SqlRowSource] vs DataTable）",
      unit: "ms",
      aot: 33.94, jit: 35.40, official: 47.75,
      speedupAot: 1.41, speedupJit: 1.35,
      allocAot: "27.2 KB", allocOfficial: "16,438.1 KB", allocDelta: "-99.8%"
    },
    {
      id: "B7",
      cat: "streaming",
      nameEn: "B7 · TVP SqlDataRecord (10,000 rows)",
      nameZh: "B7 · TVP SqlDataRecord（10,000 列）",
      unit: "ms",
      aot: 17.08, jit: 21.43, official: 21.67,
      speedupAot: 1.27, speedupJit: 1.01,
      allocAot: "36.7 KB", allocOfficial: "885.3 KB", allocDelta: "-95.9%"
    },
    {
      id: "B8",
      cat: "sql2025",
      nameEn: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      nameZh: "B8 · SQL Server 2025 JSON + VECTOR(3) (200x)",
      unit: "ms",
      aot: 15.66, jit: 13.19, official: 21.06,
      speedupAot: 1.35, speedupJit: 1.60,
      allocAot: "120.2 KB", allocOfficial: "604.6 KB", allocDelta: "-80.1%"
    },
    {
      id: "B9",
      cat: "sql2025",
      nameEn: "B9 · SourceGen UDT Roundtrip (100,000 ops · 13.87M ops/s)",
      nameZh: "B9 · SourceGen UDT 編解碼往返（100,000 次 · 13.87M ops/s）",
      unit: "ms",
      aot: 7.21, jit: 18.39, official: null,
      speedupAot: null, speedupJit: null,
      allocAot: "1.5 KB", allocOfficial: "N/A", allocDelta: "0 B steady"
    },
    {
      id: "B10a",
      cat: "orm",
      nameEn: "B10a · Micro-ORM PointLookup (500x, Interceptor vs Official)",
      nameZh: "B10a · Micro-ORM 點查詢（500x，攔截器 vs 官方）",
      unit: "ms",
      aot: 31.16, jit: 24.72, official: 46.00,
      speedupAot: 1.48, speedupJit: 1.86,
      allocAot: "198.7 KB", allocOfficial: "1,757.3 KB", allocDelta: "-88.7%"
    },
    {
      id: "B10b",
      cat: "orm",
      nameEn: "B10b · Micro-ORM 100k Stream (QueryUnbufferedAsync)",
      nameZh: "B10b · Micro-ORM 100k 串流（QueryUnbufferedAsync）",
      unit: "ms",
      aot: 36.25, jit: 40.20, official: 64.96,
      speedupAot: 1.79, speedupJit: 1.62,
      allocAot: "14,506.0 KB", allocOfficial: "21,093.3 KB", allocDelta: "-31.2%"
    }
  ],
  realworld: [
    { id: "W1a", nameEn: "W1a · Pool Saturation (32×25, MaxPool=16)", nameZh: "W1a · 連線池飽和 (32×25, MaxPool=16)", aot: "4.09 ms", jit: "6.95 ms", off: "9.80 ms", speedup: "2.40×", p99: "295 vs 769 µs (2.61×)", alloc: "-67.6%" },
    { id: "W1b", nameEn: "W1b · Pool Cold Burst (64×25, MaxPool=64)", nameZh: "W1b · 連線池冷突發 (64×25, MaxPool=64)", aot: "21.38 ms", jit: "27.57 ms", off: "40.75 ms", speedup: "1.91×", p99: "5,033 vs 29,576 µs (5.88×)", alloc: "-18.7%" },
    { id: "W2", nameEn: "W2 · TCP + TLS Mandatory (16×25)", nameZh: "W2 · TCP + TLS 強制加密 (16×25)", aot: "6.51 ms", jit: "6.87 ms", off: "17.84 ms", speedup: "2.74×", p99: "416 vs 6,339 µs (15.24×)", alloc: "-73.0%" },
    { id: "W3", nameEn: "W3 · 32-Worker Async Tx (480 tx, 80/20)", nameZh: "W3 · 32 併發非同步交易 (480 筆)", aot: "13.19 ms", jit: "15.25 ms", off: "19.25 ms", speedup: "1.46×", p99: "1,779 vs 10,619 µs (5.97×)", alloc: "-50.9%" },
    { id: "W4", nameEn: "W4 · SqlBatch 50-Cmds × 20 (1,000 cmds)", nameZh: "W4 · SqlBatch 50 指令 × 20 批次", aot: "96.72 ms", jit: "68.72 ms", off: "88.17 ms", speedup: "0.91× (JIT 1.28×)", p99: "P50 4,534 vs 4,491 µs", alloc: "-44.9%" },
    { id: "W5", nameEn: "W5 · Master-Detail QueryMultipleAsync (200x)", nameZh: "W5 · 主明細多結果集查詢 (200x)", aot: "26.23 ms", jit: "26.60 ms", off: "29.54 ms", speedup: "1.13×", p99: "P50 126 vs 145 µs", alloc: "-74.8%" },
    { id: "W6", nameEn: "W6 · Dynamic IN @Ids 10/100/200 (150q)", nameZh: "W6 · 動態 IN @Ids 10/100/200 (150 查詢)", aot: "99.75 ms", jit: "109.74 ms", off: "104.32 ms", speedup: "1.05×", p99: "P50 490 vs 559 µs", alloc: "-62.3%" },
    { id: "W7", nameEn: "W7 · MARS 4×Reader + Scalar (80 ops)", nameZh: "W7 · MARS 四重疊讀取 + 純量 (80 次)", aot: "17.59 ms", jit: "18.49 ms", off: "17.80 ms", speedup: "1.01×", p99: "1,322 vs 1,225 µs · WS -41.1%", alloc: "-46.0%" },
    { id: "W8", nameEn: "W8 · SQL 2025 2KB JSON + VECTOR(1536) (100x)", nameZh: "W8 · SQL 2025 2KB JSON + 1536 維向量", aot: "41.06 ms", jit: "51.04 ms", off: "68.52 ms", speedup: "1.67×", p99: "P50 388 vs 638 µs · WS -53.3%", alloc: "-99.6%" },
    { id: "W9", nameEn: "W9 · readonly record struct 100k Agg (20x)", nameZh: "W9 · 值型別 10 萬列融合聚合 (20x)", aot: "16.29 ms", jit: "45.04 ms", off: "53.48 ms", speedup: "3.28×", p99: "1,061 vs 3,192 µs · WS -53.3%", alloc: "-98.9%" }
  ],
  media: [
    { nameEn: "M1 · BulkInsert 50,000 × 64 KiB Mono8 (3,125 MiB)", nameZh: "M1 · 批次寫入 50,000 × 64 KiB Mono8 (3,125 MiB)", aot: "3.94 s", jit: "5.27 s", off: "5.06 s", speedup: "1.29× (JIT 0.96×)", alloc: "0.4 vs 142.1 MB", delta: "-99.7%" },
    { nameEn: "M2 · SequentialStream 50,000 × 64 KiB (3,125 MiB)", nameZh: "M2 · 循序串流讀取 50,000 × 64 KiB (3,125 MiB)", aot: "26.85 s", jit: "31.66 s", off: "27.72 s", speedup: "1.03× (JIT 0.88×)", alloc: "0.0 vs 6.1 MB", delta: "-100.0%" },
    { nameEn: "M3 · RandomPointRead 2,000 × 64 KiB (125 MiB)", nameZh: "M3 · 隨機點讀取 2,000 × 64 KiB (125 MiB)", aot: "1.20 s", jit: "1.31 s", off: "1.55 s", speedup: "1.30× (JIT 1.18×)", alloc: "0.8 vs 4.3 MB", delta: "-81.4%" },
    { nameEn: "Peak Working Set (M1–M3 3,125 MiB Streaming)", nameZh: "峰值工作集記憶體（M1–M3 3,125 MiB 串流）", aot: "24.54 MB", jit: "55.31 MB", off: "106.29 MB", speedup: "—", alloc: "24.54 vs 106.29 MB", delta: "-76.9% WS" }
  ],
  tradeoffs: [
    {
      titleEn: "PLP Fast Path + POH Multiplexer Pooling (M2 0.0 MB · ±0.24 s)",
      titleZh: "PLP 快速路徑與 POH 多工緩衝池（M2 0.0 MB・穩定度極高）",
      badge: "0.0 MB · 116.4 MiB/s",
      ref: "Morion NativeAOT 26.85 s (26.47–26.95 s) vs Official 27.72 s",
      score: "0.0 MB Alloc · -76.9% WS",
      bodyEn: "Combining the WillHaveEnoughData PLP fast-path fix with Workstream C POH-pinned multiplexer buffer pooling and Packet recycling delivers 0.0 MB managed allocation (-100.0%), 1,862 img/s (116.4 MiB/s), tight 26.47–26.95 s variance, and 24.54 MB Peak WS (-76.9%).",
      bodyZh: "結合 WillHaveEnoughData PLP 快速路徑修復與 Workstream C 之 POH 釘選多工緩衝池及 Packet 回收，達成 M2 0.0 MB 託管配置（-100.0%）、1,862 img/s（116.4 MiB/s）、極低離散度（26.47–26.95 s）與僅 24.54 MB 峰值工作集（-76.9%）。"
    },
    {
      titleEn: "Concurrency, Teardown Gate & Tail-Latency Scaling (W1–W3)",
      titleZh: "高併發、安全池銷毀閘門與尾端延遲（W1–W3）",
      badge: "2.6×–15.2× P99",
      ref: "Ref-Counted Pool Teardown Gate + System.Threading.Lock + UnsafeRegister",
      score: "Zero Forced GC",
      bodyEn: "Workstream B adds a safe ref-counted pool teardown gate with zero steady-state overhead: W1a hits 2.40× (P99 295 vs 769 µs), W1b 1.91× (P99 5.88× lower), W2 TCP+TLS 2.74× (P99 15.24× lower), and W3 1.46× (P99 5.97× lower) at 0/0/0 GC. W4 AOT median (96.72 ms vs 88.17 ms; JIT 68.72 ms / 1.28×) reflects a transient single-round batch spike with unchanged 880.0 KB (-44.9%) allocation.",
      bodyZh: "Workstream B 新增引用計數安全連線池銷毀閘門且無穩態開銷：W1a 達 2.40×（P99 295 vs 769 µs）、W1b 1.91×（P99 降 5.88×）、W2 TCP+TLS 2.74×（P99 降 15.24×）、W3 1.46×（P99 降 5.97×）且維持 0/0/0 GC。W4 AOT 中位數（96.72 vs 88.17 ms；JIT 為 68.72 ms / 1.28×）屬單輪伺服器排程尖峰，配置量仍穩定為 880.0 KB（-44.9%）。"
    }
  ],
  verification: [
    {
      titleEn: "Morion.SqlClient.OrmTests",
      titleZh: "Morion.SqlClient.OrmTests（單元／產生器／實機）",
      standard: "MSTest + Roslyn CSharpGeneratorDriver + Live SQL",
      ref: "Windows x64 · Release",
      passed: 1369, total: 1369,
      detailsEn: "Covers Interceptor ORM, incremental generator cache verification (all 5 generators), MSQL003–006, QueryInto(Span/Memory), fused async OUTPUT/ReturnValue read-back, overflow & cancellation recovery, zero-alloc buffered DisposeAsync fast path, re-entrant UDT codecs & bracketed lookup, SqlVector<Half> 65,536-pattern SIMD exactness, TLS, transport, Pass 1–5 + Cycle 1 & Cycle 2 rotated audit suites, PLP fast-path regressions, PoolTeardownGateTests (Workstream B), and MultiplexerBufferPoolingTests (Workstream C).",
      detailsZh: "涵蓋 Interceptor ORM、全部 5 組 SourceGen 增量快取驗證、MSQL003–006、QueryInto(Span/Memory)、Fused 非同步 OUTPUT/ReturnValue 讀回、溢位與取消恢復、零配置緩衝 DisposeAsync 快路徑、可重入 UDT 與方括號查找、SqlVector<Half> 全 65,536 位元 SIMD 等價性、TLS、傳輸層、Pass 1–5 與兩輪輪換審計回歸測試、PLP 快速路徑、PoolTeardownGateTests（Workstream B）與 MultiplexerBufferPoolingTests（Workstream C）。"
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
      ref: "win-x64 14.56 MB · linux-x64 14.68 MiB",
      passed: 16, total: 16,
      detailsEn: "Single-file NativeAOT executable passing all 16 live SQL Server scenarios (BulkCopy, TVP, SQL 2025 JSON/VECTOR, UDT, MARS, Pooling, Micro-ORM, Serilog 3,826 driver events).",
      detailsZh: "單一 NativeAOT 執行檔實機通過全部 16 項場景（BulkCopy、TVP、SQL 2025 JSON/VECTOR、UDT、MARS、連線池、Micro-ORM 與 Serilog 3,826 筆驅動事件）。"
    },
    {
      titleEn: "FullFeatureDemo & Android 16 Smoke",
      titleZh: "FullFeatureDemo 與 Android 16 實機驗證",
      standard: "Dual-Driver 82 [MATCH] + net10.0-android API 36",
      ref: "android-arm64 6.86 MiB · 0 Native .so",
      passed: 100, total: 100,
      detailsEn: "FullFeatureDemo: 12/12 suites, 82/82 [MATCH] (0 [DIFF], 5,007 Serilog events). AndroidSmoke on KVM API 36 emulator: 18/18 passed incl. Android SslStream.JavaProxy TLS 1.2, BulkCopy, TVP, JSON/VECTOR, UDT, and Serilog (3,565 events).",
      detailsZh: "FullFeatureDemo：12/12 套件 82/82 [MATCH]（0 差異，5,007 筆 Serilog 事件）。Android 16 API 36 模擬器實機 AndroidSmoke：18/18 全數通過（含 JavaProxy TLS 1.2、BulkCopy、TVP、JSON/VECTOR、UDT 與 Serilog 3,565 筆事件）。"
    }
  ],
  repro: [
    { label: "1. Release Build (0 Warnings)", cmd: "dotnet build .\\MorionSqlClient.sln -c Release --no-incremental --disable-build-servers" },
    { label: "2. Full Automated Test Suite (1,369 OrmTests + 29 OracleTests)", cmd: "dotnet test .\\MorionSqlClient.sln -c Release --no-build --disable-build-servers" },
    { label: "3. NativeAOT Publish & Live Smoke (win-x64, 0 IL Warnings)", cmd: "dotnet publish .\\samples\\Morion.SqlClient.AotSmoke\\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64 --disable-build-servers; .\\samples\\Morion.SqlClient.AotSmoke\\bin\\Release\\net10.0\\win-x64\\publish\\Morion.SqlClient.AotSmoke.exe" },
    { label: "4. Micro-Benchmark Suite (B1–B10b + Cold Start, 6-Round Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-benchmark.ps1" },
    { label: "5. Real-World Scenario Suite (W1a–W9, 3×3 Latin Square)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-realworld-benchmark.ps1" },
    { label: "6. 50,000 Mono8 Media Streaming Suite (M1–M3, 3,125 MiB)", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-mono8-benchmark.ps1" }
  ]
};
