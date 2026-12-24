# Morion.SqlClient (`1.0.0`) Benchmarks & Verification Details

**English** | [繁體中文](BENCHMARKS_AND_TESTS.zh-TW.md) | [README](../README.md) | [Documentation Website](https://henry16574.github.io/MorionSqlClient/) | [Interactive Benchmarks](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [Tutorials & Migration](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [API Reference](https://henry16574.github.io/MorionSqlClient/api.html)

![Morion SqlClient vs Official Microsoft.Data.SqlClient 7.1.2 Speedup & Memory Benchmark Chart](assets/benchmark_speedup_en.svg)

This document records the final-version build/test/benchmark CLI commands for `Morion.SqlClient`, the multi-round Latin-Square anti-bias methodology, core micro-benchmarks (`B1`–`B10b`), the 50,000 × 256×256 Mono8 grayscale tile stress benchmark (`M1`–`M3`), the 10-scenario real-world benchmark suite (`W1a`–`W9`, with `P50/P95/P99/P99.9` and zero-forced-GC steady-state telemetry), and detailed verification suite coverage.

---

## Table of Contents

- [1. Build, Test, Benchmark, and Pack Commands](#1-build-test-benchmark-and-pack-commands)
- [2. Test Environment and Latin-Square Anti-Bias Methodology](#2-test-environment-and-latin-square-anti-bias-methodology)
- [3. Core Micro-Benchmark Results (`B1`–`B10b`)](#3-core-micro-benchmark-results-b1b10b)
- [4. 50,000 x 256x256 Mono8 Grayscale Tile Stress Benchmark (`M1`–`M3`)](#4-50000-x-256x256-mono8-grayscale-tile-stress-benchmark-m1m3)
- [5. Real-World Scenario Benchmark Results (`W1a`–`W9`)](#5-real-world-scenario-benchmark-results-w1aw9)
- [6. Functional Verification Suites and Test Breakdown](#6-functional-verification-suites-and-test-breakdown)

---

## 1. Build, Test, Benchmark, and Pack Commands

```powershell
# 1. Build the entire solution (Release, including SourceGen and Trim/AOT/SingleFile analyzers, 0 warnings enforced)
dotnet build .\MorionSqlClient.sln -c Release --no-incremental

# 2. Publish and run the NativeAOT live smoke test (16 scenarios, including ORM Interceptors and Serilog 4.3.0)
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# 3. Run Micro-ORM unit, Roslyn SourceGen, and live SQL Server integration tests (498 tests)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release

# 4. Run double-blind MSTest oracle comparison against official Microsoft.Data.SqlClient 7.1.2 (19 tests)
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release

# 5. Run full-feature end-to-end demo and column-by-column comparison log (12 suites / 82 checks + Serilog 4.3.0)
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release

# 6. Run full three-way benchmark (NativeAOT vs Morion.SqlClient JIT vs Official 7.1.2 JIT, including ORM B10a/B10b)
dotnet build .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release --no-incremental
dotnet build .\bench\Morion.SqlClient.Bench.Official\Morion.SqlClient.Bench.Official.csproj -c Release --no-incremental
dotnet publish .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release -r win-x64
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1

# 7. Run 50,000 x 256x256 Mono8 tile stress benchmark and per-tile hash verification (3,125 MiB)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1

# 8. Run 10-scenario real-world benchmark suite (W1a-W9: pool saturation/burst, TCP+TLS, concurrent async tx, SqlBatch, master-detail, IN @Ids, MARS, SQL 2025 2KB JSON+VECTOR(1536), struct 100k aggregate)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# 9. Pack NuGet (.nupkg includes lib/, analyzers/dotnet/cs/, build/, and buildTransitive/Morion.SqlClient.props)
dotnet pack .\src\Morion.SqlClient\Morion.SqlClient.csproj -c Release -o .\artifacts\nupkg
```

For Linux (`linux-x64`), run `./scripts/test-linux.sh` (uses `--artifacts-path` to avoid sharing Windows `obj/project.assets.json`). Set `MORION_TEST_EXPRESS_SERVER` (and optionally `MORION_TEST_LOCALDB_SERVER`, `MORION_TEST_SQL_USER`, `MORION_TEST_SQL_PASSWORD`) to enable live SQL Server tests, or `MORION_TEST_SKIP_LIVE=1` to run only non-live tests.

For Android (`net10.0-android`, `android-x64` & `android-arm64`), run `./scripts/test-android.sh` (builds signed AOT + full-trim Release APKs and checks for 0 native SNI `.so` files; set `MORION_ANDROID_RUN_LIVE=1` with `adb` device/emulator attached to execute all 18 live scenarios).

---

## 2. Test Environment and Latin-Square Anti-Bias Methodology

- **Hardware & OS**: AMD Ryzen 7 9800X3D (8 cores / 16 logical threads), 93.4 GB RAM, Microsoft Windows 11 Pro (Build `10.0.26300`)
- **Runtime / SDK**: `.NET 10.0.16` (`.NET SDK 11.0.101`, `net10.0` TFM, `win-x64`)
- **Local Databases**: SQL Server 2022 Express (`np:\\.\pipe\sql\query` and TCP Loopback Bridge + TLS, `SIMPLE` recovery model with pre-grown data/log files) and SQL Server 2025 LocalDB (`(localdb)\MSSQLLocalDB` `17.0.4025.3`)
- **`Morion.SqlClient` (NativeAOT) Configuration**: `PublishAot=true`, `TrimMode=full`, `OptimizationPreference=Speed`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, `TreatWarningsAsErrors=true` (0 warnings, Release build, no debugger attached)
- **Anti-Bias Design**: Every workload executes a complete warmup before timing and runs in a **3x3 Latin-Square rotation** (`(Nat -> JIT -> Off)`, `(Off -> Nat -> JIT)`, `(JIT -> Off -> Nat)`): 6 rounds for `B1`–`B10b`, 9 launches × 3 targets = 27 separate OS processes for cold start, and 3 rounds × 3 targets = 9 runs for Mono8 and `W1a`–`W9`. A database `CHECKPOINT` executes before every rotation, and all results pass checksum cross-verification (preventing DCE) with 100% `[MATCH]`.
- **Steady-State Real-World Telemetry**: `W1a`–`W9` performs a single `GC.Collect()` before the measured window and **never forces GC inside the window**, recording microsecond percentiles (`P50` / `P95` / `P99` / `P99.9`), managed allocations, `Gen0/1/2` counts, `GC.GetTotalPauseDuration()`, `Peak ThreadPool Threads`, and `Peak Working Set`. Differences within cross-round min–max variance or server-dominated IPC noise (`B8`, `W6`, `W8`) are interpreted conservatively.

---

## 3. Core Micro-Benchmark Results (`B1`–`B10b`)

> Raw log: [`logs/benchmark-latest.log`](../logs/benchmark-latest.log).

### 3.1 Publish Artifact Size and Dependency Comparison

| Metric | `Morion.SqlClient` (NativeAOT `win-x64`) | `Morion.SqlClient` (JIT) | Official `7.1.2` (JIT) |
| --- | --- | --- | --- |
| Publish / Output Size | Single `.exe` **14.23 MB** (`14,925,824` bytes, incl. full `.NET` Runtime; `61.13 MB` with symbols; `AotSmoke.exe` = `14.05 MB`) | `Morion.SqlClient.dll` **1,628.50 KB** (app output **24** DLLs / **4.05 MB**) | App output **46** DLLs totaling **9.74 MB** (incl. `runtimes/`, excl. `.NET` Runtime) |
| Output File Count | **3** files (`.exe` + 2 `.pdb`) | **24** managed DLLs | **46** managed / `runtimes/` DLLs |
| Forbidden / Native SNI DLLs | **0** (pure Managed SNI, zero native DLLs) | **0** (pure Managed SNI, zero native DLLs) | **3** Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` deps |
| Trim / AOT Verification & IL Warnings | **0 warnings** (`IsAotCompatible` + `TrimMode=full` + all analyzers + `TreatWarningsAsErrors=true`) | **0 warnings** (`IsAotCompatible` + all analyzers + `TreatWarningsAsErrors=true`) | Clean `PublishAot` probe `exit=0`, emitted **4** `IL` Trim/AOT warnings |

### 3.2 Cold Start Comparison (Open Connection + `SELECT 1`, 9 interleaved Latin-Square OS processes/target, 27 launches total)

| Target | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | Speedup vs Official (Median / First) | Memory Delta vs Official |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **88.68** | **70.08** | **71.90** | `62.22–88.68` | **42.10** | **22.17** | **4.23x / 6.88x** | **-52.9%** |
| `Morion.SqlClient` (JIT) | 471.65 | 223.44 | 253.10 | `216.75–471.65` | 168.40 | 43.40 | 1.33x / 1.29x | -7.9% |
| Official `7.1.2` (JIT) | 609.76 | 296.27 | 329.49 | `276.87–609.76` | 228.45 | 47.11 | Baseline (`1.00x`) | Baseline |

### 3.3 Twelve-Workload Throughput and Allocation Comparison (6-round Latin-Square median & `GC.GetTotalAllocatedBytes`)

> Note: `B8` stores `SQLJSON` payloads as raw UTF-8 `byte[]` inside `SqlBuffer`, so callers reading `GetSqlJson(0).Value` decode on demand; see Section 5 **`W8`** for zero-copy `TryGetJsonUtf8Span` + `TryCopyVector<float>` performance.

| ID | Workload | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off Speedup | AOT-Nat Throughput | Official Throughput | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **10.34** | `9.31–12.16` | 42.54 | 69.02 | `67.67–76.98` | **6.67x** | **1,934,034 ops/s** | 289,801 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **37.86** | `25.59–46.84` | 37.87 | 66.26 | `51.65–75.19` | **1.75x** | **13,212 ops/s** | 7,562 ops/s | **325.7** | 349.5 | 2,192.8 | **-85.1%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **16.96** | `16.05–31.69` | 27.12 | 37.58 | `34.77–40.68` | **2.22x** | **29,506 q/s** | 13,313 q/s | **237.8** | 238.1 | 1,589.0 | **-85.0%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k rows) | **30.27** | `29.82–38.98` | 74.89 | 116.66 | `102.23–143.49` | **3.85x** | **3,303,834 rows/s** | 857,521 rows/s | **8,260.3** | **8,254.7** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **5.34** | `4.87–6.87` | 9.32 | 13.32 | `10.89–14.96` | **2.50x** | **187,415 cmds/s** | 75,121 cmds/s | **353.1** | 353.5 | 1,756.0 | **-79.9%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k rows (`DbDataReader`) | **34.65** | `33.48–35.59` | 35.43 | 61.55 | `54.61–69.89` | **1.78x** | **577,239 rows/s** | 324,954 rows/s | **26.2** | **21.0** | 14,420.7 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k rows (`[SqlRowSource]` vs `DataTable`) | **33.77** | `33.50–34.37` | 34.74 | 49.18 | `45.51–56.48` | **1.46x** | **592,246 rows/s** | 407,308 rows/s | **26.3** | **21.1** | 16,406.4 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k rows) | **17.22** | `16.59–17.58` | 21.18 | 21.82 | `20.90–23.29` | **1.27x** | **580,719 rows/s** | 458,428 rows/s | **34.5** | 35.1 | 885.3 | **-96.1%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **15.50** | `8.36–19.35` | 15.14 | 31.34 | `14.15–36.19` | **2.02x** | **12,906 q/s** | 6,404 q/s | **115.6** | 115.8 | 604.6 | **-80.9%** | `[MATCH]` |
| **B9** | SourceGen UDT Roundtrip (100,000x) | **6.78** | `6.63–8.01` | 16.62 | N/A | N/A | N/A | **14,738,939 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, anon params vs hand-written ADO.NET) | **23.03** | `16.74–34.94` | 24.63 | 38.98 | `27.93–48.07` | **1.69x** | **21,722 q/s** | 12,841 q/s | **179.2** | 179.4 | 1,757.3 | **-89.8%** | `[MATCH]` |
| **B10b** | ORM Stream (100k-row POCO mapping vs hand-written ADO.NET) | **31.00** | `29.00–33.68` | 35.15 | 72.91 | `65.74–112.92` | **2.35x** | **3,227,047 rows/s** | 1,378,253 rows/s | **14,459.0** | **14,459.2** | 21,093.3 | **-31.5%** | `[MATCH]` |

### 3.4 B1–B10b Peak Memory Summary (Peak Working Set, 6-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Official `7.1.2` |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.84** | `44.78–44.88` | **-57.6%** |
| `Morion.SqlClient` (JIT) | 77.62 | `74.63–80.47` | -26.5% |
| Official `7.1.2` (JIT) | 105.65 | `104.92–105.75` | Baseline |

---

## 4. 50,000 x 256x256 Mono8 Grayscale Tile Stress Benchmark (`M1`–`M3`)

> Raw log: [`logs/mono8-50k-latest.log`](../logs/mono8-50k-latest.log).
> Test methodology & anti-bias controls:
> - Database and buffer control: `SQL Server 2022 Express` (`np:\\.\pipe\sql\query`), `SIMPLE` recovery model pre-grown to `4,096 MB` data / `512 MB` log, `Packet Size = 32767`, `BatchSize = 2000`, `SqlBulkCopyOptions.TableLock`.
> - Executed **5,000 warmup tiles** prior to timing, with `DROP TABLE` + `CHECKPOINT` + 2 s background flush quiet period between target switches; **3 rounds × 3 targets = 9 independent runs** (totaling 450,000 tiles written + 450,000 sequentially read & verified + 18,000 randomly read, 100% checksum `[MATCH]`).
> - `Morion.SqlClient` uses `[SqlRowSource]` lazy streaming for `Mono8TileRow` (reusing a single `64 KiB` write buffer); reads use `CommandBehavior.SequentialAccess` + `GetBytes`, verifying `TileId`, `256x256`, `65,536` bytes length, and 64-bit pixel hash per tile.

### 4.1 3-Round Median, Range, Throughput, Per-Tile Latency, and Managed Allocations

| ID | Operation | AOT-Nat Median (s) | AOT-Nat Min–Max (s) | AOT-JIT Median (s) | AOT-JIT Min–Max (s) | Official Median (s) | Official Min–Max (s) | AOT-Nat Throughput (`img/s` / `MiB/s`) | AOT-JIT Throughput (`img/s` / `MiB/s`) | Official Throughput (`img/s` / `MiB/s`) | Latency `ms/tile` (Nat / JIT / Off) | Nat vs Off Speedup | Nat / JIT Alloc (MB) | Official Alloc (MB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **3.76** | `3.72–4.09` | **3.92** | `3.73–3.94` | 3.88 | `3.66–4.16` | **13,281** / **830.1** | **12,758** / **797.4** | 12,881 / 805.1 | `0.075 / 0.078 / 0.078` | **1.03x** | **0.3 / 0.3** | 142.0 | **-99.8%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **30.80** | `24.37–31.39` | 25.48 | `23.62–26.88` | 26.09 | `22.33–27.48` | **1,623** / **101.5** | 1,963 / 122.7 | 1,917 / 119.8 | `0.616 / 0.510 / 0.522` | **0.85x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.26** | `1.26–1.30` | 1.26 | `1.23–1.27` | 1.24 | `1.22–1.25` | **1,585** / **99.1** | 1,587 / 99.2 | 1,609 / 100.6 | `0.631 / 0.630 / 0.621` | **0.99x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 Mono8 Tiles Peak Memory Summary (Peak Working Set, 3-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Off (%) |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **24.11** | `24.07–24.15` | **-77.1%** |
| `Morion.SqlClient` (JIT) | 54.06 | `53.25–54.35` | -48.7% |
| Official `7.1.2` (JIT) | 105.46 | `104.98–105.84` | Baseline |

### 4.3 3-Round Latin-Square Interleaved Raw Timings (seconds: `Nat / JIT / Off`)

| Round | Execution Order | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `3.72 / 3.92 / 3.88` | `24.37 / 26.88 / 22.33` | `1.26 / 1.23 / 1.24` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.09 / 3.73 / 4.16` | `31.39 / 25.48 / 27.48` | `1.30 / 1.27 / 1.25` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `3.76 / 3.94 / 3.66` | `30.80 / 23.62 / 26.09` | `1.26 / 1.26 / 1.22` |

---

## 5. Real-World Scenario Benchmark Results (`W1a`–`W9`)

> Raw log: [`logs/realworld-latest.log`](../logs/realworld-latest.log).
> Protocol: 3×3 Latin Square (3 rounds × 3 targets = 9 independent runs), `SIMPLE` pre-sized DB (`128 MB` data / `64 MB` log), **zero forced GC inside measured window**, 10/10 real-world workloads **100% `[MATCH]`** across all 9 runs.

### 5.1 Throughput and Tail Latency (3-Round Median: `Total ms`, Throughput, `P50 / P95 / P99 / P99.9 µs`)

| ID | Real-World Workload | Target | Total (ms) | Throughput | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.07** | **196,676 ops/s** | **142** | **249** | **296** | **329** | **2.04x** | `[MATCH]` |
| | | AotJit | 5.35 | 149,670 ops/s | 166 | 425 | 645 | 687 | 1.55x | `[MATCH]` |
| | | OfficialJit | 8.30 | 96,393 ops/s | 285 | 633 | 952 | 1,358 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, cold burst) | **NativeAOT** | **20.41** | **78,405 ops/s** | 480 | 3,181 | **4,715** | **6,460** | **1.85x** | `[MATCH]` |
| | | AotJit | 21.87 | 73,150 ops/s | 520 | 3,394 | 5,032 | 6,797 | 1.73x | `[MATCH]` |
| | | OfficialJit | 37.75 | 42,385 ops/s | 122 | 320 | 29,616 | 34,322 | Base | `[MATCH]` |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **NativeAOT** | **5.31** | **75,280 ops/s** | **181** | **358** | **478** | **584** | **2.89x** | `[MATCH]` |
| | | AotJit | 7.03 | 56,934 ops/s | 220 | 430 | 756 | 882 | 2.19x | `[MATCH]` |
| | | OfficialJit | 15.37 | 26,026 ops/s | 222 | 475 | 6,319 | 9,316 | Base | `[MATCH]` |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **NativeAOT** | **12.78** | **37,563 tx/s** | 707 | 1,351 | **1,604** | **1,851** | **1.39x** | `[MATCH]` |
| | | AotJit | 14.70 | 32,664 tx/s | 817 | 1,654 | 1,957 | 2,492 | 1.21x | `[MATCH]` |
| | | OfficialJit | 17.77 | 27,005 tx/s | 464 | 1,206 | 10,196 | 10,341 | Base | `[MATCH]` |
| **W4** | `SqlBatch` (`50 cmds × 20 = 1,000 cmds`) | **NativeAOT** | **74.65** | **268 batch/s** | **3,561** | **4,571** | **5,014** | **5,041** | **1.23x** | `[MATCH]` |
| | | AotJit | 78.30 | 255 batch/s | 3,866 | 4,956 | 5,033 | 5,051 | 1.17x | `[MATCH]` |
| | | OfficialJit | 91.67 | 218 batch/s | 4,522 | 5,299 | 5,535 | 5,571 | Base | `[MATCH]` |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **NativeAOT** | **22.31** | **8,963 q/s** | **110** | **162** | **257** | **272** | **1.29x** | `[MATCH]` |
| | | AotJit | 27.17 | 7,360 q/s | 127 | 213 | 278 | 330 | 1.06x | `[MATCH]` |
| | | OfficialJit | 28.88 | 6,926 q/s | 128 | 215 | 298 | 347 | Base | `[MATCH]` |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **NativeAOT** | **96.89** | **1,548 q/s** | **481** | 1,451 | 1,686 | 1,863 | **1.08x** | `[MATCH]` |
| | | AotJit | 115.54 | 1,298 q/s | 594 | 1,618 | 1,914 | 2,105 | 0.90x | `[MATCH]` |
| | | OfficialJit | 104.51 | 1,435 q/s | 569 | 1,440 | 1,531 | 1,650 | Base | `[MATCH]` |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **NativeAOT** | **15.81** | **5,059 ops/s** | 731 | **1,087** | **1,249** | **1,298** | **1.10x** | `[MATCH]` |
| | | **AotJit** | **15.71** | **5,093 ops/s** | **725** | 1,235 | 1,336 | 1,347 | **1.11x** | `[MATCH]` |
| | | OfficialJit | 17.36 | 4,609 ops/s | 823 | 1,111 | 1,252 | 1,380 | Base | `[MATCH]` |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **NativeAOT** | **53.93** | **1,854 q/s** | **486** | **803** | 1,022 | 1,157 | **1.18x** | `[MATCH]` |
| | | AotJit | 62.10 | 1,610 q/s | 570 | 922 | 1,028 | 1,143 | 1.02x | `[MATCH]` |
| | | OfficialJit | 63.39 | 1,578 q/s | 588 | 939 | 972 | 1,096 | Base | `[MATCH]` |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **NativeAOT** | **17.57** | **1,138 scan/s** | **824** | **1,168** | **1,249** | **1,268** | **3.26x** | `[MATCH]` |
| | | AotJit | 45.94 | 435 scan/s | 2,270 | 2,642 | 2,650 | 2,652 | 1.25x | `[MATCH]` |
| | | OfficialJit | 57.23 | 349 scan/s | 2,657 | 3,907 | 4,089 | 4,130 | Base | `[MATCH]` |

### 5.2 Managed Allocation, GC Pause, and ThreadPool Telemetry (3-Round Median, Zero Forced GC Inside Window)

> Across all 10 real-world workloads and all 3 targets, steady-state `Gen0 / Gen1 / Gen2` collections were **`0 / 0 / 0`** and `GC Pause` was **`0.000 ms`**.

| ID | Real-World Workload | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **1,347.9** | 1,455.5 | 4,235.8 | **-68.2%** | **`10 / 16 / 16`** | **`30.08 / 56.61 / 59.97`** |
| **W1b** | Pool Burst (`64×25`, `Max=64`) | **6,773.3** | 6,966.6 | 8,573.3 | **-21.0%** | **`12 / 17 / 17`** | **`39.88 / 67.06 / 68.85`** |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **643.8** | **593.8** | 2,557.5 | **-74.8%** | **`15 / 17 / 17`** | **`47.74 / 75.77 / 72.93`** |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **1,325.5** | 1,358.4 | 2,914.6 | **-54.5%** | **`15 / 17 / 17`** | **`48.57 / 76.95 / 72.93`** |
| **W4** | `SqlBatch` (`50 cmds × 20`) | **879.8** | **863.1** | 1,599.8 | **-45.0%** | **`15 / 17 / 17`** | **`48.78 / 77.46 / 73.21`** |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **275.0** | 275.3 | 1,090.3 | **-74.8%** | **`15 / 17 / 17`** | **`48.78 / 77.46 / 73.47`** |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **2,664.1** | **2,617.0** | 7,075.1 | **-62.3%** | **`15 / 17 / 17`** | **`48.78 / 77.46 / 73.55`** |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **7,525.4** | **7,518.2** | 13,966.4 | **-46.1%** | **`15 / 17 / 17`** | **`48.78 / 77.46 / 83.89`** |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **128.3** | **118.1** | 33,482.8 | **-99.6%** | **`15 / 17 / 17`** | **`51.00 / 78.23 / 110.77`** |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **6.1** | 6.4 | 1,257.0 | **-99.5%** | **`15 / 17 / 17`** | **`51.00 / 78.89 / 110.93`** |

### 5.3 Scalability & Engineering Trade-off Notes

- **Concurrency & Lock Scaling**: Migrating all internal locks to .NET 10 `System.Threading.Lock` and converting SNI diagnostic scopes to `readonly ref struct` lifted MARS (`W7`) from `0.97x / 0.93x` to **`1.10x / 1.11x`** ahead of Official `7.1.2`, improved TCP+TLS (`W2`) JIT throughput by `+52.1%` (NativeAOT **`2.89x`**), and tightened `W1a` / `W3` P99.9 tail latencies to **`329 µs`** / **`1,851 µs`**.
- **Data-Scale Efficiency**: Enabling SourceGen compile-time interception and single-state-machine fused `AggregateRowSink` for `QueryAggregateAsync` cut `W9` (100k-row aggregation) allocations nearly in half from `11.4 KB` to **`6.1 KB`** (`~0.06 B/row`, **`-99.5%`** vs Official) while maintaining `3.26x` NativeAOT throughput.
- **Server-Dominated Noise & Footprint Trade-off**: `B8`/`W8` (LocalDB IPC) and `W6` (SQL query plan compilation) exhibit higher server-side variance; adding zero-alloc `Span`/`Memory`/`ValueTask` public overloads and SIMD `SqlVector<Half>` widening adds only `+43 KB` to `Morion.SqlClient.dll` (`+0.03 MB` / `+0.2%` to NativeAOT `.exe`) while keeping Peak Working Set `-57.6%` below Official.

---

## 6. Functional Verification Suites and Test Breakdown

| Suite | Coverage & Breakdown | Result | Entry Point |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | Published with `PublishAot=true` + `TrimMode=full` as a single native binary (0 IL warnings on both `win-x64` `.exe` `14.05 MB` and `linux-x64` ELF `15,395,864` bytes / `14.68 MiB`, `0` native SNI `.so`; `Bench.Aot` Linux ELF `15,579,768` bytes / `14.86 MiB`) covering 16 live scenarios: NP+SSPI+TLS, `SniTcpHandle` bridge, SQL 2025 LocalDB, concurrent connection pooling, CRUD+`PrepareAsync`+stored procedures, multi-result-set `SqlBatch`, local `SqlTransaction`+Savepoint, MARS, `[SqlRowSource]` `SqlBulkCopy`, TVP (`SqlDataRecord` & `DbDataReader`), `SqlXml`, SQL 2025 `JSON`+`VECTOR`, `[SqlUdt]`/`Format.Native`, Serilog 4.3.0 logging (**3,841** driver events on Windows; **3,451** on Linux NativeAOT), and two Micro-ORM Interceptor + SQL 2025 integration scenarios | **16 / 16 passed** on Windows NativeAOT (`Exit 0`)<br>**16 / 16 passed** on Linux `linux-x64` NativeAOT ELF (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | Full MSTest unit, Roslyn `CSharpGeneratorDriver`, and live integration tests (strict single-AAA pattern):<br>• **ORM materialization, parameters & SourceGen**: constructor/column/Tuple/Enum conversion, dynamic parameters, `[SqlParam]`, `IN @Ids`, TVP, output write-back, `SqlGridReader`, `SqlRowMapperRegistry`, `QueryUnbufferedAsync`, `MSQL003`–`006` diagnostics, and `SourceGeneratorIncrementalCacheTests` (16: verifies `IncrementalStepRunReason.Cached` across all 5 generators)<br>• **Pooling, zero-GC & architecture compliance**: `OrmCommandPoolingTests` (14), `OrmFastPathAndUnbufferedTests` (11), `ZeroGcDriverAndPoolTests` (12), `ZeroGcOrmAndUdtTests` (11), `LowLatencyEngineTests` (14), `BulkCopyUdtTcpJsonTests` (18), `OrmFastPathRegressionTests` (7), `ZeroAllocSql2025AndInTests` (9), `ArchitectureComplianceAndZeroAllocTests` (25: `SqlVector<Half>` 65,536-pattern SIMD bit-exactness, `SqlUdtRegistry` `Span` 0 B lookup, `SqlUdtReusableCodecs` 64 KB cap, `SqlRowMapperRegistry` O(1) cache 0 B, `SqlDynamicParameters` capacity/`Clear()`, `QueryInto(Span/Memory)`)<br>• **Fused async OUTPUT, recovery & re-entrancy**: `FusedAsyncOutputAndRecoveryTests` (11: live SQL Server open-connection fused async `QueryAsync`/`QueryFirstOrDefaultAsync`/`QueryIntoAsync`/`QueryEachAsync`/`QueryAggregateAsync` `OUTPUT`+`ReturnValue` read-back, `QueryInto`/`QueryIntoAsync` overflow recovery on the same connection, mid-stream cancellation recovery), `UdtReentrancyAndDynamicParamsTests` (17: nested re-entrant `IBinarySerialize` codecs + 0 B `GetSizeInBytes`, bracketed `[Db].[dbo].[Type]` 0 B lookup, concurrent input-only `SqlDynamicParameters`, exception safety, `null` `NVarChar`/`VarChar`/`VarBinary` 4000/8000 sizing)<br>• **TLS encryption info & protocol security**: `ConnectionEncryptionInfoTests` (27, incl. unauthenticated `SslStream` regression for Android `JavaProxy`), `UpstreamSecurityAndProtocolTests` (10)<br>• **Cross-platform & Always Encrypted**: `CrossPlatformAndAlwaysEncryptedTests` (19: Always Encrypted keyword rejection on `SqlConnectionStringBuilder` / `SqlConnection`, TLS happy path, `UserAgent`, `DbConnectionPoolIdentity`, `TdsParserStaticMethods`, `ADP.LocalMachineRegistryValue`, `LocalDB` platform contract, closed TCP port error handling, and `OrmTestFixture.ResolveServerTarget` branch coverage)<br>• **Transport layer live tests**: `OverlappedPipeTransportTests` (5: Win32 event `SyncIo`, multi-slot concurrent writes, POH buffers, and framed TCP+TLS multi-packet and BulkCopy)<br>• **High-concurrency stress tests**: `PoolConcurrencyStressTests` (9), `TransactionConcurrencyTests` (5), `MarsStressTests` (9) | **498 / 498 passed** on Windows (0 failed, 0 skipped)<br>**427 passed / 1 skipped** live on Linux `linux-x64` (prior baseline run; `NonTlsLocalDbConnectionString` skipped over TLS TCP)<br>**289 passed / 140 skipped** on Linux `linux-x64` (prior non-live baseline) | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | Uses `extern alias` within the same process for double-blind behavior comparison against official `Microsoft.Data.SqlClient 7.1.2` (connections, 19 connection string parsing/edge/quote-escaping parity checks, scalars, Reader, Batch, BulkCopy, TVP, transactions, MARS, and exception parity) | **19 / 19 passed** on Windows (0 failed)<br>**19 / 19 passed** live on Linux `linux-x64` (0 failed)<br>**11 passed / 8 skipped** on Linux `linux-x64` (`MORION_TEST_SKIP_LIVE=1`) | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12-suite live dual-driver comparison demo:<br>01 Transport/Builder Parity (10 checks), 02 All Scalar Types & Column Metadata (36 checks), 03 `PrepareAsync`/Stored Procedures (4 checks), 04 `SqlTransaction` (2 checks), 05 `SqlBatch` (3 checks), 06 MARS (1 check), 07 Connection Pooling (1 check), 08 `SqlBulkCopy` 2,000 rows (5 checks), 09 TVP (6 checks), 10 `SqlXml` (2 checks), 11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks), 12 SourceGen UDT/`InfoMessage`/Serilog (**5,010** events on Windows; **4,539** on Linux) (9 checks) | **12 / 12 suites**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`** (Windows & Linux `linux-x64`) | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | Standalone `net10.0-android` verification APK (`RunAOTCompilation=true`, `TrimMode=full`, `0` warnings, `0` native SNI `.so`): `android-x64` (`7,472,883` bytes / `7.13 MiB`) and `android-arm64` (`7,198,631` bytes / `6.86 MiB`, `libaot-Morion.SqlClient.dll.so` = `385,072` bytes). Verified live on KVM Android 16 (API 36) `x86_64` emulator covering 18 scenarios: platform contract & Always Encrypted rejection, direct TCP, Android `SslStream.JavaProxy` TLS (`Tls12`, cipher `49200`), untrusted cert rejection, SQL 2025 LocalDB, pooling, CRUD/`PrepareAsync`/proc, `SqlBatch`, `SqlTransaction`, MARS, `SqlBulkCopy`, TVP, `SqlXml`, SQL 2025 `JSON`/`VECTOR`, UDT, Serilog (**3,565** driver events), and Micro-ORM Interceptors | **18 / 18 passed** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
