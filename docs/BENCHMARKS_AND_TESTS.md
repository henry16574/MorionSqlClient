# Morion.SqlClient (`1.0.2`) Benchmarks & Verification Details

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

# 3. Run Micro-ORM unit, Roslyn SourceGen, and live SQL Server integration tests (1,080 tests)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release

# 4. Run double-blind MSTest oracle comparison against official Microsoft.Data.SqlClient 7.1.2 (29 tests)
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
| Publish / Output Size | Single `.exe` **14.46 MB** (`15,158,272` bytes, incl. full `.NET` Runtime; 4 files / `63.44 MB` with symbols; `AotSmoke.exe` = `14.50 MB` / `15,204,352` bytes) | `Morion.SqlClient.dll` **1,720.00 KB** (`1,761,280` bytes; `SourceGen.dll` `344.00 KB` / `352,256` bytes; app output **24** DLLs / **4.15 MB**) | App output **46** DLLs totaling **9.74 MB** (incl. `runtimes/`, excl. `.NET` Runtime) |
| Output File Count | **4** files (`.exe` + symbols) | **24** managed DLLs | **46** managed / `runtimes/` DLLs |
| Forbidden / Native SNI DLLs | **0** (pure Managed SNI, zero native DLLs) | **0** (pure Managed SNI, zero native DLLs) | **3** Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` deps |
| Trim / AOT Verification & IL Warnings | **0 warnings** (`IsAotCompatible` + `TrimMode=full` + all analyzers + `TreatWarningsAsErrors=true`) | **0 warnings** (`IsAotCompatible` + all analyzers + `TreatWarningsAsErrors=true`) | Clean `PublishAot` probe `exit=0`, emitted **4** `IL` Trim/AOT warnings |

### 3.2 Cold Start Comparison (Open Connection + `SELECT 1`, 9 interleaved Latin-Square OS processes/target, 27 launches total)

| Target | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | Speedup vs Official (Median / First) | Memory Delta vs Official |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **82.82** | **68.06** | **71.70** | `64.08–82.82` | **41.05** | **22.41** | **4.09x / 7.80x** | **-52.6%** |
| `Morion.SqlClient` (JIT) | 531.96 | 226.44 | 259.03 | `216.20–531.96` | 165.63 | 43.95 | 1.23x / 1.21x | -6.9% |
| Official `7.1.2` (JIT) | 645.99 | 278.45 | 317.44 | `269.47–645.99` | 207.80 | 47.23 | Baseline (`1.00x`) | Baseline |

### 3.3 Twelve-Workload Throughput and Allocation Comparison (6-round Latin-Square median & `GC.GetTotalAllocatedBytes`)

> Note: `B8` stores `SQLJSON` payloads as raw UTF-8 `byte[]` inside `SqlBuffer`, so callers reading `GetSqlJson(0).Value` decode on demand; see Section 5 **`W8`** for zero-copy `TryGetJsonUtf8Span` + `TryCopyVector<float>` performance.

| ID | Workload | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off Speedup | AOT-Nat Throughput | Official Throughput | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **9.68** | `9.15–13.69` | 43.65 | 68.60 | `64.46–75.14` | **7.08x** | **2,065,768 ops/s** | 291,650 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **42.12** | `36.55–47.94` | 46.14 | 64.57 | `48.34–82.98` | **1.53x** | **11,873 ops/s** | 7,744 ops/s | **325.7** | 349.5 | 2,192.8 | **-85.1%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **25.90** | `16.24–31.03` | 26.45 | 40.04 | `31.43–43.68` | **1.55x** | **19,372 q/s** | 12,488 q/s | **241.7** | 242.0 | 1,589.0 | **-84.8%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k rows) | **33.00** | `32.72–37.77` | 89.36 | 132.15 | `78.68–147.48` | **4.00x** | **3,030,280 rows/s** | 757,466 rows/s | **8,257.7** | **8,254.0** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **6.79** | `5.04–7.93` | 10.23 | 11.36 | `9.30–12.16` | **1.67x** | **147,616 cmds/s** | 88,043 cmds/s | **353.8** | 354.3 | 1,756.0 | **-79.9%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k rows (`DbDataReader`) | **34.52** | `33.91–34.80` | 35.60 | 62.75 | `56.41–66.01` | **1.82x** | **579,353 rows/s** | 318,834 rows/s | **26.9** | **21.9** | 14,419.2 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k rows (`[SqlRowSource]` vs `DataTable`) | **34.28** | `33.58–39.76` | 35.12 | 47.40 | `45.73–48.18` | **1.38x** | **583,436 rows/s** | 421,955 rows/s | **27.0** | **21.7** | 16,425.0 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k rows) | **17.02** | `16.58–19.40` | 21.95 | 21.92 | `21.32–22.67` | **1.29x** | **587,645 rows/s** | 456,257 rows/s | **36.2** | 36.6 | 885.3 | **-95.9%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **19.82** | `18.53–21.94` | 28.96 | 32.39 | `31.09–36.90` | **1.63x** | **10,091 q/s** | 6,176 q/s | **117.1** | 117.4 | 604.6 | **-80.6%** | `[MATCH]` |
| **B9** | SourceGen UDT Roundtrip (100,000x) | **7.12** | `7.09–9.18` | 18.78 | N/A | N/A | N/A | **14,038,511 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, anon params vs hand-written ADO.NET) | **19.16** | `15.98–33.27` | 23.84 | 40.79 | `29.98–47.88` | **2.13x** | **26,667 q/s** | 12,366 q/s | **198.7** | 198.9 | 1,757.3 | **-88.7%** | `[MATCH]` |
| **B10b** | ORM Stream (100k-row POCO mapping vs hand-written ADO.NET) | **33.65** | `31.43–38.53` | 41.72 | 59.36 | `42.12–107.48` | **1.76x** | **2,974,607 rows/s** | 1,810,065 rows/s | **14,504.9** | **14,501.7** | 21,093.3 | **-31.2%** | `[MATCH]` |

### 3.4 B1–B10b Peak Memory Summary (Peak Working Set, 6-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Official `7.1.2` |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.94** | `44.89–44.96` | **-57.5%** |
| `Morion.SqlClient` (JIT) | 76.61 | `75.34–78.10` | -27.5% |
| Official `7.1.2` (JIT) | 105.67 | `104.87–106.20` | Baseline |

### 3.5 Version-over-Version Comparison (Pass 5 + Zero-Alloc `DisposeAsync` vs Prior Runs)

| Metric | `v1.0.0` (`38fd0fb`) | Prior (`2026-12-25 00:03`) | Pass 5 Pre-Fix (`18:50`) | **Pass 5 Final (`19:03`)** | Notes |
| --- | ---: | ---: | ---: | ---: | :--- |
| `Morion.SqlClient.dll` | `1,628.50 KB` | `1,647.00 KB` | `1,716.50 KB` | **`1,720.00 KB`** | `+91.5 KB` vs `v1.0.0` (Pass 1–5 safety/correctness fixes + `DisposeAsync` fast path) |
| `Bench.Aot.exe` (`win-x64`) | `14.23 MB` | `14.31 MB` | `14.45 MB` | **`14.46 MB`** | `+0.22 MB` vs `v1.0.0`; 0 IL warnings |
| Cold Start Nat (vs Off) | `70.08 ms` (`4.23x`) | `66.15 ms` (`4.40x`) | `67.17 ms` (`4.19x`) | **`68.06 ms` (`4.09x`)** | Within min–max (`64.08–82.82 ms`) — no significant change |
| `B1` ConnStr Parse Nat | `10.34 ms` (`6.67x`) | `9.31 ms` (`7.35x`) | `9.41 ms` (`7.67x`) | **`9.68 ms` (`7.08x`)** | Same alloc (`5,625.4 KB`) |
| `B3` PointLookup Alloc | `237.8 KB` | `237.8 KB` | `284.7 KB` *(regression)* | **`241.7 KB`** | `-43.0 KB` recovered via zero-alloc `SqlDataReader.DisposeAsync` fast path |
| `B8` JSON+VEC(3) Alloc | `115.6 KB` | `115.6 KB` | `134.3 KB` *(regression)* | **`117.1 KB`** | `-17.2 KB` recovered |
| `B10a` ORM PointLookup Alloc | `179.2 KB` | `179.2 KB` | `241.7 KB` *(regression)* | **`198.7 KB`** | `-43.0 KB` recovered; latency `19.16 ms` (`2.13x`) |
| `W5` QueryMultiple Alloc | `275.0 KB` | `274.8 KB` | `293.8 KB` *(regression)* | **`276.6 KB`** | `-17.2 KB` recovered |
| `M3` Mono8 RandRead Alloc | `0.8 MB` | `0.8 MB` | `1.0 MB` *(regression)* | **`0.8 MB`** | Fully recovered |
| `W9` 100k Struct Agg Alloc | `6.1 KB` *(pre-Pass 5)* | `6.1 KB` | `13.2 KB` | **`11.9 KB`** | `-99.1%` vs Off (`1,257.0 KB`); intentional `_fastReadPendingRowBuffer` true-async handoff |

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
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **4.15** | `4.03–4.18` | **4.06** | `4.01–7.96` | 4.27 | `4.00–4.51` | **12,056** / **753.5** | **12,318** / **769.9** | 11,696 / 731.0 | `0.083 / 0.081 / 0.085` | **1.03x** | **0.4 / 1.5** | 139.7 | **-99.7%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **30.02** | `23.61–31.43` | 28.12 | `25.36–28.20` | 27.72 | `21.71–29.47` | **1,666** / **104.1** | 1,778 / 111.1 | 1,804 / 112.7 | `0.600 / 0.562 / 0.554` | **0.92x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.23** | `1.19–1.29` | 1.31 | `1.24–1.31` | 1.25 | `1.23–1.83` | **1,624** / **101.5** | 1,530 / 95.6 | 1,594 / 99.6 | `0.616 / 0.653 / 0.627` | **1.02x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 Mono8 Tiles Peak Memory Summary (Peak Working Set, 3-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Off (%) |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **25.13** | `24.68–25.17` | **-76.5%** |
| `Morion.SqlClient` (JIT) | 56.05 | `55.86–56.07` | -47.5% |
| Official `7.1.2` (JIT) | 106.79 | `106.74–106.86` | Baseline |

### 4.3 3-Round Latin-Square Interleaved Raw Timings (seconds: `Nat / JIT / Off`)

| Round | Execution Order | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `4.03 / 7.96 / 4.00` | `31.43 / 28.20 / 27.72` | `1.29 / 1.31 / 1.83` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.18 / 4.06 / 4.51` | `23.61 / 25.36 / 29.47` | `1.19 / 1.31 / 1.23` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `4.15 / 4.01 / 4.27` | `30.02 / 28.12 / 21.71` | `1.23 / 1.24 / 1.25` |

---

## 5. Real-World Scenario Benchmark Results (`W1a`–`W9`)

> Raw log: [`logs/realworld-latest.log`](../logs/realworld-latest.log).
> Protocol: 3×3 Latin Square (3 rounds × 3 targets = 9 independent runs), `SIMPLE` pre-sized DB (`128 MB` data / `64 MB` log), **zero forced GC inside measured window**, 10/10 real-world workloads **100% `[MATCH]`** across all 9 runs.

### 5.1 Throughput and Tail Latency (3-Round Median: `Total ms`, Throughput, `P50 / P95 / P99 / P99.9 µs`)

| ID | Real-World Workload | Target | Total (ms) | Throughput | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.66** | **171,777 ops/s** | **160** | **272** | **319** | **389** | **2.21x** | `[MATCH]` |
| | | AotJit | 5.15 | 155,228 ops/s | 169 | 340 | 436 | 544 | 1.99x | `[MATCH]` |
| | | OfficialJit | 10.27 | 77,906 ops/s | 288 | 601 | 892 | 1,602 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, cold burst) | **NativeAOT** | **21.85** | **73,216 ops/s** | 594 | 3,218 | **5,150** | **6,861** | **1.76x** | `[MATCH]` |
| | | AotJit | 23.56 | 67,905 ops/s | 555 | 3,460 | 5,381 | 6,849 | 1.63x | `[MATCH]` |
| | | OfficialJit | 38.51 | 41,553 ops/s | 125 | 398 | 30,105 | 33,273 | Base | `[MATCH]` |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **NativeAOT** | **5.66** | **70,659 ops/s** | **171** | **329** | **488** | **619** | **2.52x** | `[MATCH]` |
| | | AotJit | 6.45 | 62,000 ops/s | 212 | 407 | 624 | 675 | 2.21x | `[MATCH]` |
| | | OfficialJit | 14.28 | 28,018 ops/s | 232 | 486 | 6,002 | 8,676 | Base | `[MATCH]` |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **NativeAOT** | **13.69** | **35,069 tx/s** | 757 | **1,620** | **2,068** | **2,206** | **2.17x** | `[MATCH]` |
| | | AotJit | 30.06 | 15,966 tx/s | 806 | 1,613 | 1,860 | 10,427 | 0.99x | `[MATCH]` |
| | | OfficialJit | 29.69 | 16,170 tx/s | 504 | 8,285 | 13,378 | 13,425 | Base | `[MATCH]` |
| **W4** | `SqlBatch` (`50 cmds × 20 = 1,000 cmds`) | **NativeAOT** | **69.31** | **289 batch/s** | **3,520** | **4,421** | **4,697** | **4,759** | **1.31x** | `[MATCH]` |
| | | AotJit | 90.71 | 220 batch/s | 4,766 | 5,538 | 6,180 | 6,325 | 1.00x | `[MATCH]` |
| | | OfficialJit | 90.75 | 220 batch/s | 4,624 | 5,273 | 5,541 | 5,601 | Base | `[MATCH]` |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **NativeAOT** | **23.52** | **8,502 q/s** | **115** | **182** | **293** | **321** | **1.29x** | `[MATCH]` |
| | | AotJit | 28.22 | 7,087 q/s | 127 | 226 | 273 | 436 | 1.08x | `[MATCH]` |
| | | OfficialJit | 30.37 | 6,586 q/s | 139 | 256 | 350 | 437 | Base | `[MATCH]` |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **NativeAOT** | **97.17** | **1,544 q/s** | **485** | **1,417** | 1,933 | 2,142 | **1.09x** | `[MATCH]` |
| | | AotJit | 118.70 | 1,264 q/s | 609 | 1,807 | 2,039 | 2,303 | 0.89x | `[MATCH]` |
| | | OfficialJit | 105.47 | 1,422 q/s | 547 | 1,470 | 1,686 | 1,863 | Base | `[MATCH]` |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **NativeAOT** | **15.80** | **5,065 ops/s** | 747 | 1,072 | 1,187 | 1,235 | **0.96x** | `[MATCH]` |
| | | AotJit | 16.36 | 4,889 ops/s | 758 | 1,163 | 1,262 | 1,266 | 0.93x | `[MATCH]` |
| | | OfficialJit | 15.24 | 5,249 ops/s | 719 | 1,038 | 1,112 | 1,157 | Base | `[MATCH]` |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **NativeAOT** | **52.32** | **1,911 q/s** | **486** | **800** | **872** | **957** | **1.51x** | `[MATCH]` |
| | | AotJit | 63.80 | 1,567 q/s | 580 | 937 | 1,019 | 1,077 | 1.24x | `[MATCH]` |
| | | OfficialJit | 79.12 | 1,264 q/s | 742 | 1,118 | 1,330 | 1,393 | Base | `[MATCH]` |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **NativeAOT** | **19.15** | **1,044 scan/s** | **947** | **1,209** | **1,356** | **1,428** | **3.23x** | `[MATCH]` |
| | | AotJit | 47.88 | 418 scan/s | 2,281 | 2,857 | 2,879 | 2,884 | 1.29x | `[MATCH]` |
| | | OfficialJit | 61.79 | 324 scan/s | 3,013 | 3,717 | 3,949 | 4,001 | Base | `[MATCH]` |

### 5.2 Managed Allocation, GC Pause, and ThreadPool Telemetry (3-Round Median, Zero Forced GC Inside Window)

> Across all 10 real-world workloads and all 3 targets, steady-state `Gen0 / Gen1 / Gen2` collections were **`0 / 0 / 0`** and `GC Pause` was **`0.000 ms`**.

| ID | Real-World Workload | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **1,351.4** | 1,465.2 | 4,228.3 | **-68.0%** | **`10 / 16 / 16`** | **`30.71 / 57.56 / 61.25`** |
| **W1b** | Pool Burst (`64×25`, `Max=64`) | **6,740.8** | 6,969.7 | 8,575.2 | **-21.4%** | **`12 / 17 / 17`** | **`40.54 / 67.77 / 70.31`** |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **647.5** | **596.4** | 2,557.1 | **-74.7%** | **`15 / 17 / 17`** | **`48.50 / 76.49 / 74.23`** |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **1,427.6** | 1,465.9 | 2,874.2 | **-50.3%** | **`15 / 17 / 17`** | **`49.32 / 77.87 / 74.23`** |
| **W4** | `SqlBatch` (`50 cmds × 20`) | **880.0** | **860.8** | 1,596.8 | **-44.9%** | **`15 / 17 / 17`** | **`49.45 / 78.03 / 74.46`** |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **276.6** | 276.9 | 1,090.3 | **-74.6%** | **`15 / 17 / 17`** | **`49.45 / 78.03 / 74.64`** |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **2,657.1** | **2,618.5** | 7,075.1 | **-62.4%** | **`15 / 17 / 17`** | **`49.54 / 78.03 / 74.75`** |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **7,520.9** | **7,520.2** | 13,974.3 | **-46.2%** | **`15 / 17 / 17`** | **`49.81 / 78.03 / 85.36`** |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **132.3** | **118.0** | 33,489.2 | **-99.6%** | **`15 / 17 / 17`** | **`52.28 / 79.09 / 111.15`** |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **11.9** | **7.1** | 1,257.0 | **-99.1%** | **`15 / 17 / 17`** | **`52.28 / 80.66 / 111.15`** |

### 5.3 Scalability & Engineering Trade-off Notes

- **Concurrency & Lock Scaling**: Migrating all internal locks to .NET 10 `System.Threading.Lock`, converting SNI diagnostic scopes to `readonly ref struct`, and adding the zero-alloc buffered `SqlDataReader.DisposeAsync` fast path keep `W1a` / `W1b` / `W2` / `W3` ahead of Official `7.1.2` by **`2.21x` / `1.76x` / `2.52x` / `2.17x`** with P99 latencies cut **`2.80x`–`12.30x`**.
- **Data-Scale Efficiency**: On 100k-row struct aggregation (`W9`), `QueryAggregateAsync` allocates **`11.9 KB`** NativeAOT / **`7.1 KB`** JIT (`~0.06–0.12 B/row`, **`-99.1%` / `-99.4%`** vs Official `1,257.0 KB`) while running **`3.23x`** faster on NativeAOT.
- **Zero-Alloc `DisposeAsync` Regression Fix**: Extracting `SqlDataReader.DisposeAsync.cs` to drain locally buffered trailing `DONE` tokens before allocating a `TaskCompletionSource` and shrinking fused `NoCancel` state machines recovered `-43.0 KB` on `B3`, `-17.2 KB` on `B8`, `-43.0 KB` on `B10a`, `-17.2 KB` on `W5`, and `-0.2 MB` on `M3` (verified `0 B` by `Given_SingleRowWithBufferedDone_When_ReaderDisposeAsyncCalled_Then_CompletesSyncWithZeroAlloc`).
- **Server-Dominated Noise & Footprint Trade-off**: `B8`/`W8` (LocalDB IPC), `W6` (SQL plan compilation), and `W7` (`0.96x` vs `1.10x` across runs) fluctuate with server-side scheduling; Pass 1–5 correctness fixes plus `_fastReadPendingRowBuffer` true-async handoff add `+91.5 KB` to `Morion.SqlClient.dll` (`+0.22 MB` to NativeAOT `.exe`) while keeping Peak Working Set `-57.5%` below Official (`44.94 MB` vs `105.67 MB`).

---

## 6. Functional Verification Suites and Test Breakdown

| Suite | Coverage & Breakdown | Result | Entry Point |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | Published with `PublishAot=true` + `TrimMode=full` as a single native binary (0 IL warnings on both `win-x64` `.exe` `14.50 MB` and `linux-x64` ELF `15,395,864` bytes / `14.68 MiB`, `0` native SNI `.so`; `Bench.Aot` Linux ELF `15,579,768` bytes / `14.86 MiB`) covering 16 live scenarios: NP+SSPI+TLS, `SniTcpHandle` bridge, SQL 2025 LocalDB, concurrent connection pooling, CRUD+`PrepareAsync`+stored procedures, multi-result-set `SqlBatch`, local `SqlTransaction`+Savepoint, MARS, `[SqlRowSource]` `SqlBulkCopy`, TVP (`SqlDataRecord` & `DbDataReader`), `SqlXml`, SQL 2025 `JSON`+`VECTOR`, `[SqlUdt]`/`Format.Native`, Serilog 4.3.0 logging (**3,833** driver events on Windows; **3,451** on Linux NativeAOT), and two Micro-ORM Interceptor + SQL 2025 integration scenarios | **16 / 16 passed** on Windows NativeAOT (`Exit 0`)<br>**16 / 16 passed** on Linux `linux-x64` NativeAOT ELF (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | Full MSTest unit, Roslyn `CSharpGeneratorDriver`, and live integration tests (strict single-AAA pattern):<br>• **ORM materialization, parameters & SourceGen**: constructor/column/Tuple/Enum conversion, dynamic parameters, `[SqlParam]`, `IN @Ids`, TVP, output write-back, `SqlGridReader`, `SqlRowMapperRegistry`, `QueryUnbufferedAsync`, `MSQL003`–`006` diagnostics, and `SourceGeneratorIncrementalCacheTests` (16: verifies `IncrementalStepRunReason.Cached` across all 5 generators)<br>• **Pooling, zero-GC & architecture compliance**: `OrmCommandPoolingTests` (14), `OrmFastPathAndUnbufferedTests` (11), `ZeroGcDriverAndPoolTests` (12), `ZeroGcOrmAndUdtTests` (11), `LowLatencyEngineTests` (14), `BulkCopyUdtTcpJsonTests` (18), `OrmFastPathRegressionTests` (7), `ZeroAllocSql2025AndInTests` (9), `ArchitectureComplianceAndZeroAllocTests` (25: `SqlVector<Half>` 65,536-pattern SIMD bit-exactness, `SqlUdtRegistry` `Span` 0 B lookup, `SqlUdtReusableCodecs` 64 KB cap, `SqlRowMapperRegistry` O(1) cache 0 B, `SqlDynamicParameters` capacity/`Clear()`, `QueryInto(Span/Memory)`)<br>• **Fused async OUTPUT, recovery & re-entrancy**: `FusedAsyncOutputAndRecoveryTests` (11: live SQL Server open-connection fused async `QueryAsync`/`QueryFirstOrDefaultAsync`/`QueryIntoAsync`/`QueryEachAsync`/`QueryAggregateAsync` `OUTPUT`+`ReturnValue` read-back, `QueryInto`/`QueryIntoAsync` overflow recovery on the same connection, mid-stream cancellation recovery), `UdtReentrancyAndDynamicParamsTests` (17: nested re-entrant `IBinarySerialize` codecs + 0 B `GetSizeInBytes`, bracketed `[Db].[dbo].[Type]` 0 B lookup, concurrent input-only `SqlDynamicParameters`, exception safety, `null` `NVarChar`/`VarChar`/`VarBinary` 4000/8000 sizing)<br>• **TLS encryption info & protocol security**: `ConnectionEncryptionInfoTests` (27, incl. unauthenticated `SslStream` regression for Android `JavaProxy`), `UpstreamSecurityAndProtocolTests` (10)<br>• **Cross-platform & Always Encrypted**: `CrossPlatformAndAlwaysEncryptedTests` (19: Always Encrypted keyword rejection on `SqlConnectionStringBuilder` / `SqlConnection`, TLS happy path, `UserAgent`, `DbConnectionPoolIdentity`, `TdsParserStaticMethods`, `ADP.LocalMachineRegistryValue`, `LocalDB` platform contract, closed TCP port error handling, and `OrmTestFixture.ResolveServerTarget` branch coverage)<br>• **Transport layer live tests**: `OverlappedPipeTransportTests` (5: Win32 event `SyncIo`, multi-slot concurrent writes, POH buffers, and framed TCP+TLS multi-packet and BulkCopy)<br>• **High-concurrency stress tests**: `PoolConcurrencyStressTests` (9), `TransactionConcurrencyTests` (5), `MarsStressTests` (9) | **1,080 / 1,080 passed** on Windows (0 failed, 0 skipped; incl. zero-alloc buffered `DisposeAsync` fast path & Pass 1–5 regression suites)<br>**427 passed / 1 skipped** live on Linux `linux-x64` (prior baseline run; `NonTlsLocalDbConnectionString` skipped over TLS TCP)<br>**289 passed / 140 skipped** on Linux `linux-x64` (prior non-live baseline) | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | Uses `extern alias` within the same process for double-blind behavior comparison against official `Microsoft.Data.SqlClient 7.1.2` (connections, 19 connection string parsing/edge/quote-escaping parity checks, scalars, Reader, Batch, BulkCopy, TVP, transactions, MARS, and exception parity) | **29 / 29 passed** on Windows (0 failed)<br>**19 / 19 passed** live on Linux `linux-x64` (0 failed)<br>**11 passed / 8 skipped** on Linux `linux-x64` (`MORION_TEST_SKIP_LIVE=1`) | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12-suite live dual-driver comparison demo:<br>01 Transport/Builder Parity (10 checks), 02 All Scalar Types & Column Metadata (36 checks), 03 `PrepareAsync`/Stored Procedures (4 checks), 04 `SqlTransaction` (2 checks), 05 `SqlBatch` (3 checks), 06 MARS (1 check), 07 Connection Pooling (1 check), 08 `SqlBulkCopy` 2,000 rows (5 checks), 09 TVP (6 checks), 10 `SqlXml` (2 checks), 11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks), 12 SourceGen UDT/`InfoMessage`/Serilog (**5,010** events on Windows; **4,539** on Linux) (9 checks) | **12 / 12 suites**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`** (Windows & Linux `linux-x64`) | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | Standalone `net10.0-android` verification APK (`RunAOTCompilation=true`, `TrimMode=full`, `0` warnings, `0` native SNI `.so`): `android-x64` (`7,472,883` bytes / `7.13 MiB`) and `android-arm64` (`7,198,631` bytes / `6.86 MiB`, `libaot-Morion.SqlClient.dll.so` = `385,072` bytes). Verified live on KVM Android 16 (API 36) `x86_64` emulator covering 18 scenarios: platform contract & Always Encrypted rejection, direct TCP, Android `SslStream.JavaProxy` TLS (`Tls12`, cipher `49200`), untrusted cert rejection, SQL 2025 LocalDB, pooling, CRUD/`PrepareAsync`/proc, `SqlBatch`, `SqlTransaction`, MARS, `SqlBulkCopy`, TVP, `SqlXml`, SQL 2025 `JSON`/`VECTOR`, UDT, Serilog (**3,565** driver events), and Micro-ORM Interceptors | **18 / 18 passed** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
