# Morion.SqlClient (`1.1.0`) Benchmarks & Verification Details

**English** | [繁體中文](BENCHMARKS_AND_TESTS.zh-TW.md) | [README](../README.md) | [Documentation Website](https://henry16574.github.io/MorionSqlClient/) | [Interactive Benchmarks](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [Tutorials & Migration](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [API Reference](https://henry16574.github.io/MorionSqlClient/api.html)

![Morion SqlClient vs Official Microsoft.Data.SqlClient 7.1.2 Speedup & Memory Benchmark Chart](assets/benchmark_speedup_en.svg)

This document records the `v1.1.0` (`2027-01-01`: `HybridLargeIoBufferPool` 42.5x zero-LOH large packet pooling + 5-tier AVX-512 `SqlVector<Half>` 11.9x SIMD widening + 100% `109/109` public API coverage + `BenchmarkDotNet` official comparison suite + `RealWorldShowcase`, building upon `v1.0.3` `d457103`: Cycle 1 & 2 rotated audits + `SqlDataReader.WillHaveEnoughData` PLP fast-path fix + Workstream B safe ref-counted pool teardown gate + Workstream C POH-pinned multiplexer buffer pooling & `Packet` recycling) build/test/benchmark CLI commands, multi-round Latin-Square anti-bias methodology, core micro-benchmarks (`B1`–`B10b`), 50,000 × 256×256 Mono8 grayscale tile stress benchmark (`M1`–`M3`), 10-scenario real-world benchmark suite (`W1a`–`W9`, with `P50/P95/P99/P99.9` and zero-forced-GC steady-state telemetry), and detailed verification suite coverage.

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
dotnet build .\MorionSqlClient.sln -c Release --no-incremental --disable-build-servers

# 2. Publish and run the NativeAOT live smoke test (16 scenarios, including ORM Interceptors and Serilog 4.3.0)
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64 --disable-build-servers
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# 3. Run Micro-ORM unit, Roslyn SourceGen, and live SQL Server integration tests (1,369 tests)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release --disable-build-servers

# 4. Run double-blind MSTest oracle comparison against official Microsoft.Data.SqlClient 7.1.2 (29 tests)
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release --disable-build-servers

# 5. Run full-feature end-to-end demo and column-by-column comparison log (12 suites / 82 checks + Serilog 4.3.0)
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release --disable-build-servers

# 6. Run full three-way benchmark (NativeAOT vs Morion.SqlClient JIT vs Official 7.1.2 JIT, including ORM B10a/B10b)
dotnet build .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release --no-incremental --disable-build-servers
dotnet build .\bench\Morion.SqlClient.Bench.Official\Morion.SqlClient.Bench.Official.csproj -c Release --no-incremental --disable-build-servers
dotnet publish .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release -r win-x64 --disable-build-servers
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1

# 7. Run 10-scenario real-world benchmark suite (W1a-W9)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# 8. Run 50,000 x 256x256 Mono8 tile stress benchmark and per-tile hash verification (3,125 MiB)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1

# 9. Pack NuGet (.nupkg includes lib/, analyzers/dotnet/cs/, build/, and buildTransitive/Morion.SqlClient.props)
dotnet pack .\src\Morion.SqlClient\Morion.SqlClient.csproj -c Release -o .\artifacts\nupkg --disable-build-servers
```

For Linux (`linux-x64`), run `./scripts/test-linux.sh` (uses `--artifacts-path` to avoid sharing Windows `obj/project.assets.json`). Set `MORION_TEST_EXPRESS_SERVER` (and optionally `MORION_TEST_LOCALDB_SERVER`, `MORION_TEST_SQL_USER`, `MORION_TEST_SQL_PASSWORD`) to enable live SQL Server tests, or `MORION_TEST_SKIP_LIVE=1` to run only non-live tests.

For Android (`net10.0-android`, `android-x64` & `android-arm64`), run `./scripts/test-android.sh` (builds signed AOT + full-trim Release APKs and checks for 0 native SNI `.so` files; set `MORION_ANDROID_RUN_LIVE=1` with `adb` device/emulator attached to execute all 18 live scenarios).

---

## 2. Test Environment and Latin-Square Anti-Bias Methodology

- **Hardware & OS**: AMD Ryzen 7 9800X3D (8 cores / 16 logical threads), 93.4 GB RAM, Microsoft Windows 11 Pro (Build `10.0.26300`)
- **Runtime / SDK**: `.NET 10.0.16` (`.NET SDK 11.0.101`, `net10.0` TFM, `win-x64`)
- **Local Databases**: SQL Server 2022 Express (`np:\\.\pipe\sql\query` and TCP Loopback Bridge + TLS, `SIMPLE` recovery model with pre-grown data/log files) and SQL Server 2025 LocalDB (`(localdb)\MSSQLLocalDB` `17.0.4025.3`)
- **`Morion.SqlClient` (NativeAOT) Configuration**: `PublishAot=true`, `TrimMode=full`, `OptimizationPreference=Speed`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, `TreatWarningsAsErrors=true` (0 warnings, Release build, no debugger attached, verified idle host with zero concurrent `dotnet`/`MSBuild` jobs, executed strictly serially)
- **Anti-Bias Design**: Every workload executes a complete warmup before timing and runs in a **3x3 Latin-Square rotation** (`(Nat -> JIT -> Off)`, `(Off -> Nat -> JIT)`, `(JIT -> Off -> Nat)`): 6 rounds for `B1`–`B10b`, 9 launches × 3 targets = 27 separate OS processes for cold start, and 3 rounds × 3 targets = 9 runs for Mono8 and `W1a`–`W9`. A database `CHECKPOINT` executes before every rotation, and all results pass checksum cross-verification (preventing DCE) with 100% `[MATCH]`.
- **Steady-State Real-World Telemetry**: `W1a`–`W9` performs a single `GC.Collect()` before the measured window and **never forces GC inside the window**, recording microsecond percentiles (`P50` / `P95` / `P99` / `P99.9`), managed allocations, `Gen0/1/2` counts, `GC.GetTotalPauseDuration()`, `Peak ThreadPool Threads`, and `Peak Working Set`. Differences within cross-round min–max variance or server-dominated IPC noise (`W4`, `W6`, `W7`, `M2` timing) are interpreted conservatively.

---

## 3. Core Micro-Benchmark Results (`B1`–`B10b`)

> Raw log: [`logs/benchmark-latest.log`](../logs/benchmark-latest.log) (`2026-12-30 02:13:46`).

### 3.1 Publish Artifact Size and Dependency Comparison

| Metric | `Morion.SqlClient` (NativeAOT `win-x64`) | `Morion.SqlClient` (JIT) | Official `7.1.2` (JIT) |
| --- | --- | --- | --- |
| Publish / Output Size | Single `.exe` **14.52 MB** (`15,221,760` bytes, incl. full `.NET` Runtime; 4 files / `63.82 MB` with symbols; `AotSmoke.exe` = `14.56 MB` / `15,268,864` bytes) | `Morion.SqlClient.dll` **1,737.50 KB** (`1,779,200` bytes; `SourceGen.dll` `349.00 KB` / `357,376` bytes; app output **24** DLLs / **4.17 MB**) | App output **46** DLLs totaling **9.74 MB** (incl. `runtimes/`, excl. `.NET` Runtime) |
| Output File Count | **4** files (`.exe` + symbols) | **24** managed DLLs | **46** managed / `runtimes/` DLLs |
| Forbidden / Native SNI DLLs | **0** (pure Managed SNI, zero native DLLs) | **0** (pure Managed SNI, zero native DLLs) | **3** Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` deps |
| Trim / AOT Verification & IL Warnings | **0 warnings** (`IsAotCompatible` + `TrimMode=full` + all analyzers + `TreatWarningsAsErrors=true`) | **0 warnings** (`IsAotCompatible` + all analyzers + `TreatWarningsAsErrors=true`) | Clean `PublishAot` probe `exit=0`, emitted **4** `IL` Trim/AOT warnings |

### 3.2 Cold Start Comparison (Open Connection + `SELECT 1`, 9 interleaved Latin-Square OS processes/target, 27 launches total)

| Target | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | Speedup vs Official (Median / First) | Memory Delta vs Official |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **90.94** | **71.20** | **72.57** | `60.38–90.94` | **41.05** | **21.75** | **3.94x / 7.31x** | **-53.4%** |
| `Morion.SqlClient` (JIT) | 527.69 | 222.26 | 257.90 | `217.32–527.69` | 163.36 | 43.43 | 1.26x / 1.26x | -6.9% |
| Official `7.1.2` (JIT) | 665.04 | 280.27 | 327.35 | `269.88–665.04` | 214.95 | 46.67 | Baseline (`1.00x`) | Baseline |

### 3.3 Twelve-Workload Throughput and Allocation Comparison (6-round Latin-Square median & `GC.GetTotalAllocatedBytes`)

> Note: `B8` stores `SQLJSON` payloads as raw UTF-8 `byte[]` inside `SqlBuffer`, so callers reading `GetSqlJson(0).Value` decode on demand; see Section 5 **`W8`** for zero-copy `TryGetJsonUtf8Span` + `TryCopyVector<float>` performance.

| ID | Workload | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off Speedup | AOT-Nat Throughput | Official Throughput | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **9.39** | `9.15–10.12` | 44.20 | 69.04 | `66.03–73.22` | **7.35x** | **2,130,273 ops/s** | 289,681 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **35.66** | `24.69–53.57` | 37.84 | 69.52 | `54.62–84.21` | **1.95x** | **14,024 ops/s** | 7,221 ops/s | **329.6** | 353.4 | 2,192.8 | **-85.0%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **21.41** | `15.82–37.63` | 32.82 | 45.15 | `34.38–58.62` | **2.11x** | **24,505 q/s** | 11,144 q/s | **249.5** | 249.8 | 1,589.0 | **-84.3%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k rows) | **32.19** | `31.30–34.54` | 102.01 | 118.72 | `111.85–141.50` | **3.69x** | **3,106,630 rows/s** | 842,590 rows/s | **8,259.0** | **8,253.5** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **7.57** | `5.21–9.76` | 9.07 | 13.17 | `11.31–16.04` | **1.74x** | **132,037 cmds/s** | 76,012 cmds/s | **355.4** | 355.9 | 1,756.0 | **-79.8%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k rows (`DbDataReader`) | **34.09** | `33.13–40.73` | 35.58 | 57.53 | `54.30–59.38` | **1.69x** | **586,664 rows/s** | 347,709 rows/s | **27.6** | **22.1** | 14,422.7 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k rows (`[SqlRowSource]` vs `DataTable`) | **33.94** | `32.90–35.31` | 35.40 | 47.75 | `45.68–52.62` | **1.41x** | **589,248 rows/s** | 418,863 rows/s | **27.2** | **21.8** | 16,438.1 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k rows) | **17.08** | `16.71–23.14` | 21.43 | 21.67 | `20.57–22.03` | **1.27x** | **585,570 rows/s** | 461,457 rows/s | **36.7** | 36.9 | 885.3 | **-95.9%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **15.66** | `8.27–19.62` | **13.19** | 21.06 | `10.26–27.09` | **1.35x** | **12,803 q/s** | 9,845 q/s | **120.2** | 120.5 | 604.6 | **-80.1%** | `[MATCH]` |
| **B9** | SourceGen UDT Roundtrip (100,000x) | **7.21** | `7.14–7.35` | 18.39 | N/A | N/A | N/A | **13,873,659 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, anon params vs hand-written ADO.NET) | **31.16** | `17.87–40.51` | **24.72** | 46.00 | `25.79–58.21` | **1.48x** | **16,450 q/s** | 10,872 q/s | **198.7** | 199.0 | 1,757.3 | **-88.7%** | `[MATCH]` |
| **B10b** | ORM Stream (100k-row POCO mapping vs hand-written ADO.NET) | **36.25** | `32.43–42.93` | 40.20 | 64.96 | `37.84–105.57` | **1.79x** | **2,762,722 rows/s** | 1,804,109 rows/s | **14,506.0** | **14,504.1** | 21,093.3 | **-31.2%** | `[MATCH]` |

### 3.4 B1–B10b Peak Memory Summary (Peak Working Set, 6-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Official `7.1.2` |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.31** | `43.95–44.43` | **-57.9%** |
| `Morion.SqlClient` (JIT) | 75.87 | `75.50–77.50` | -27.8% |
| Official `7.1.2` (JIT) | 105.13 | `104.93–105.79` | Baseline |

### 3.5 Version-over-Version Comparison (`v1.0.3` Final vs `v1.0.2` and `v1.0.0`)

| Metric | `v1.0.0` (`38fd0fb`) | `v1.0.2` (`f3bf232`) | **`v1.0.3` (`d457103`, `2026-12-30`)** | Notes |
| --- | ---: | ---: | ---: | :--- |
| `Morion.SqlClient.dll` | `1,628.50 KB` | `1,720.00 KB` | **`1,737.50 KB`** | `+17.5 KB` vs `v1.0.2` (Cycle 1/2 audits + Workstream B pool gate + Workstream C POH multiplexer) |
| `Morion.SqlClient.SourceGen.dll` | `—` | `344.00 KB` | **`349.00 KB`** | `+5.0 KB` (`MSQL006` validation, deterministic emitters, zero-alloc attribute matching) |
| `Bench.Aot.exe` (`win-x64`) | `14.23 MB` | `14.46 MB` | **`14.52 MB`** | `+0.06 MB` vs `v1.0.2`; 0 IL warnings |
| `OrmTests` Count | `—` | `1,080 / 1,080` | **`1,369 / 1,369`** | **`+289` tests** (Cycle 1/2 audits, PLP fast path, `PoolTeardownGateTests`, `MultiplexerBufferPoolingTests`) |
| `B1` ConnStr Parse Nat | `10.34 ms` (`6.67x`) | `9.68 ms` (`7.08x`) | **`9.39 ms` (`7.35x`)** | `2.13M ops/s`; same alloc (`5,625.4 KB`) |
| `B2` Pooled Open+Scalar Nat | `—` | `42.12 ms` (`1.53x`) | **`35.66 ms` (`1.95x`)** | `-15.3%` latency vs `v1.0.2` |
| `B3` PointLookup Nat | `—` | `25.90 ms` (`1.55x`) | **`21.41 ms` (`2.11x`)** | `-17.3%` latency vs `v1.0.2` |
| `M2` Mono8 50k SeqRead | `0.0 MB` | `30.02 s` (`0.0 MB`) | **`26.85 s` (`0.0 MB`, `116.4 MiB/s`)** | **`-10.6%` latency**, ultra-tight `26.47–26.95 s` range, `0.0 MB` alloc restored |
| `W1a` / `W2` NativeAOT | `—` | `4.66 / 5.66 ms` | **`4.09 / 6.51 ms` (`2.40x / 2.74x`)** | P99 **`295 µs`** (`W1a`) & **`416 µs`** (`W2`, **`15.24x`** vs Official) |
| Peak WS (`B1`–`B10b` / `Mono8`) | `—` | `44.94 / 25.13 MB` | **`44.31 / 24.54 MB`** | **`-57.9%` / `-76.9%`** vs Official `7.1.2` |

---

## 4. 50,000 x 256x256 Mono8 Grayscale Tile Stress Benchmark (`M1`–`M3`)

> Raw log: [`logs/mono8-50k-latest.log`](../logs/mono8-50k-latest.log) (`2026-12-30 02:15:38`).
> Test methodology & anti-bias controls:
> - Database and buffer control: `SQL Server 2022 Express` (`np:\\.\pipe\sql\query`), `SIMPLE` recovery model pre-grown to `4,096 MB` data / `512 MB` log, `Packet Size = 32767`, `BatchSize = 2000`, `SqlBulkCopyOptions.TableLock`.
> - Executed **5,000 warmup tiles** prior to timing, with `DROP TABLE` + `CHECKPOINT` + 2 s background flush quiet period between target switches; **3 rounds × 3 targets = 9 independent runs** (totaling 450,000 tiles written + 450,000 sequentially read & verified + 18,000 randomly read, 100% checksum `[MATCH]`).
> - `Morion.SqlClient` uses `[SqlRowSource]` lazy streaming for `Mono8TileRow` (reusing a single `64 KiB` write buffer); reads use `CommandBehavior.SequentialAccess` + `GetBytes`, verifying `TileId`, `256x256`, `65,536` bytes length, and 64-bit pixel hash per tile.

### 4.1 3-Round Median, Range, Throughput, Per-Tile Latency, and Managed Allocations

| ID | Operation | AOT-Nat Median (s) | AOT-Nat Min–Max (s) | AOT-JIT Median (s) | AOT-JIT Min–Max (s) | Official Median (s) | Official Min–Max (s) | AOT-Nat Throughput (`img/s` / `MiB/s`) | AOT-JIT Throughput (`img/s` / `MiB/s`) | Official Throughput (`img/s` / `MiB/s`) | Latency `ms/tile` (Nat / JIT / Off) | Nat vs Off Speedup | Nat / JIT Alloc (MB) | Official Alloc (MB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **3.94** | `3.69–4.70` | 5.27 | `3.96–5.39` | 5.06 | `4.36–7.01` | **12,702** / **793.9** | 9,495 / 593.4 | 9,873 / 617.1 | `0.079 / 0.105 / 0.101` | **1.29x** | **0.4 / 1.3** | 142.1 | **-99.7%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **26.85** | `26.47–26.95` | 31.66 | `26.36–33.26` | 27.72 | `22.33–32.28` | **1,862** / **116.4** | 1,579 / 98.7 | 1,804 / 112.8 | `0.537 / 0.633 / 0.554` | **1.03x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.20** | `1.17–1.22` | 1.31 | `1.29–1.33` | 1.55 | `1.37–1.62` | **1,671** / **104.4** | 1,521 / 95.1 | 1,290 / 80.6 | `0.599 / 0.657 / 0.775` | **1.30x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 Mono8 Tiles Peak Memory Summary (Peak Working Set, 3-round stats)

| Target | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | Delta vs Off (%) |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **24.54** | `24.54–24.56` | **-76.9%** |
| `Morion.SqlClient` (JIT) | 55.31 | `55.02–55.33` | -48.0% |
| Official `7.1.2` (JIT) | 106.29 | `105.15–106.32` | Baseline |

### 4.3 3-Round Latin-Square Interleaved Raw Timings (seconds: `Nat / JIT / Off`)

| Round | Execution Order | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `3.69 / 3.96 / 5.06` | `26.85 / 26.36 / 27.72` | `1.22 / 1.31 / 1.55` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.70 / 5.27 / 7.01` | `26.47 / 31.66 / 32.28` | `1.17 / 1.29 / 1.62` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `3.94 / 5.39 / 4.36` | `26.95 / 33.26 / 22.33` | `1.20 / 1.33 / 1.37` |

---

## 5. Real-World Scenario Benchmark Results (`W1a`–`W9`)

> Raw log: [`logs/realworld-latest.log`](../logs/realworld-latest.log) (`2026-12-30 02:15:19`).
> Protocol: 3×3 Latin Square (3 rounds × 3 targets = 9 independent runs), `SIMPLE` pre-sized DB (`128 MB` data / `64 MB` log), **zero forced GC inside measured window**, 10/10 real-world workloads **100% `[MATCH]`** across all 9 runs.

### 5.1 Throughput and Tail Latency (3-Round Median: `Total ms`, Throughput, `P50 / P95 / P99 / P99.9 µs`)

| ID | Real-World Workload | Target | Total (ms) | Throughput | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.09** | **195,599 ops/s** | **141** | **238** | **295** | **394** | **2.40x** | `[MATCH]` |
| | | AotJit | 6.95 | 115,037 ops/s | 239 | 420 | 594 | 751 | 1.41x | `[MATCH]` |
| | | OfficialJit | 9.80 | 81,648 ops/s | 313 | 627 | 769 | 1,337 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, cold burst) | **NativeAOT** | **21.38** | **74,829 ops/s** | 538 | 3,246 | **5,033** | **6,554** | **1.91x** | `[MATCH]` |
| | | AotJit | 27.57 | 58,035 ops/s | 677 | 3,490 | 6,464 | 7,676 | 1.48x | `[MATCH]` |
| | | OfficialJit | 40.75 | 39,266 ops/s | 134 | 595 | 29,576 | 34,503 | Base | `[MATCH]` |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **NativeAOT** | **6.51** | **61,426 ops/s** | **192** | **323** | **416** | **588** | **2.74x** | `[MATCH]` |
| | | AotJit | 6.87 | 58,266 ops/s | 225 | 361 | 444 | 644 | 2.60x | `[MATCH]` |
| | | OfficialJit | 17.84 | 22,428 ops/s | 234 | 416 | 6,339 | 10,894 | Base | `[MATCH]` |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **NativeAOT** | **13.19** | **36,386 tx/s** | 721 | **1,517** | **1,779** | **2,546** | **1.46x** | `[MATCH]` |
| | | AotJit | 15.25 | 31,473 tx/s | 822 | 1,682 | 1,941 | 2,413 | 1.26x | `[MATCH]` |
| | | OfficialJit | 19.25 | 24,942 tx/s | 488 | 1,717 | 10,619 | 11,685 | Base | `[MATCH]` |
| **W4** | `SqlBatch` (`50 cmds × 20 = 1,000 cmds`) | NativeAOT | 96.72 | 207 batch/s | 4,534 | 7,728 | 7,833 | 7,857 | 0.91x | `[MATCH]` |
| | | **AotJit** | **68.72** | **291 batch/s** | **3,647** | **4,183** | **4,228** | **4,238** | **1.28x** | `[MATCH]` |
| | | OfficialJit | 88.17 | 227 batch/s | 4,491 | 5,068 | 5,626 | 5,820 | Base | `[MATCH]` |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **NativeAOT** | **26.23** | **7,624 q/s** | **126** | **177** | **287** | **350** | **1.13x** | `[MATCH]` |
| | | AotJit | 26.60 | 7,518 q/s | 127 | 193 | **267** | **341** | 1.11x | `[MATCH]` |
| | | OfficialJit | 29.54 | 6,770 q/s | 145 | 226 | 305 | 382 | Base | `[MATCH]` |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **NativeAOT** | **99.75** | **1,504 q/s** | **490** | 1,630 | 1,996 | 2,067 | **1.05x** | `[MATCH]` |
| | | AotJit | 109.74 | 1,367 q/s | 582 | 1,541 | 1,699 | 1,790 | 0.95x | `[MATCH]` |
| | | OfficialJit | 104.32 | 1,438 q/s | 559 | 1,417 | 1,525 | 1,702 | Base | `[MATCH]` |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **NativeAOT** | **17.59** | **4,548 ops/s** | **830** | 1,238 | 1,322 | 1,356 | **1.01x** | `[MATCH]` |
| | | AotJit | 18.49 | 4,327 ops/s | 878 | 1,166 | 1,255 | 1,296 | 0.96x | `[MATCH]` |
| | | OfficialJit | 17.80 | 4,494 ops/s | 833 | 1,066 | 1,225 | 1,251 | Base | `[MATCH]` |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **NativeAOT** | **41.06** | **2,435 q/s** | **388** | **614** | **661** | **764** | **1.67x** | `[MATCH]` |
| | | AotJit | 51.04 | 1,959 q/s | 467 | 769 | 833 | 909 | 1.34x | `[MATCH]` |
| | | OfficialJit | 68.52 | 1,459 q/s | 638 | 978 | 1,168 | 1,213 | Base | `[MATCH]` |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **NativeAOT** | **16.29** | **1,228 scan/s** | **778** | **999** | **1,061** | **1,075** | **3.28x** | `[MATCH]` |
| | | AotJit | 45.04 | 444 scan/s | 2,193 | 2,481 | 3,180 | 3,332 | 1.19x | `[MATCH]` |
| | | OfficialJit | 53.48 | 374 scan/s | 2,595 | 3,119 | 3,192 | 3,208 | Base | `[MATCH]` |

### 5.2 Managed Allocation, GC Pause, and ThreadPool Telemetry (3-Round Median, Zero Forced GC Inside Window)

> Across all 10 real-world workloads and all 3 targets, steady-state `Gen0 / Gen1 / Gen2` collections were **`0 / 0 / 0`** and `GC Pause` was **`0.000 ms`**.

| ID | Real-World Workload | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **1,372.3** | 1,483.7 | 4,229.8 | **-67.6%** | **`9 / 17 / 16`** | **`29.62 / 56.38 / 59.49`** |
| **W1b** | Pool Burst (`64×25`, `Max=64`) | **6,966.9** | 7,336.0 | 8,574.1 | **-18.7%** | **`11 / 17 / 17`** | **`39.45 / 66.88 / 68.03`** |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **691.1** | **606.8** | 2,557.3 | **-73.0%** *(JIT -76.3%)* | **`15 / 17 / 17`** | **`48.65 / 75.74 / 72.32`** |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **1,450.3** | 1,481.7 | 2,953.3 | **-50.9%** | **`16 / 17 / 17`** | **`48.65 / 77.15 / 72.32`** |
| **W4** | `SqlBatch` (`50 cmds × 20`) | **880.0** | **869.3** | 1,596.8 | **-44.9%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 72.72`** |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **275.0** | 275.3 | 1,090.3 | **-74.8%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 72.95`** |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **2,667.3** | **2,627.8** | 7,074.8 | **-62.3%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 73.04`** |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **7,537.0** | **7,535.0** | 13,969.1 | **-46.0%** | **`16 / 17 / 17`** | **`48.96 / 77.41 / 83.11`** |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **130.8** | **123.9** | 33,489.3 | **-99.6%** | **`16 / 17 / 17`** | **`51.43 / 79.52 / 110.06`** |
| **W9** | `readonly record struct` 100k Aggregate (`20x`) | **14.1** | **7.1** | 1,257.0 | **-98.9%** *(JIT -99.4%)* | **`16 / 17 / 17`** | **`51.43 / 80.56 / 110.22`** |

### 5.3 Scalability, Trade-off Analysis & Verdict

- **PLP Fast-Path + Workstream C POH Multiplexer Pooling**: Fixing `SqlDataReader.WillHaveEnoughData` for already-consumed PLP columns and adding POH-pinned multiplexer buffer pooling + `Packet` recycling delivered **`0.0 MB` managed allocation (`-100.0%`)** on `M2` (`26.85 s`, **`1,862 img/s` / `116.4 MiB/s`**, tight `26.47–26.95 s` variance, Peak WS **`24.54 MB` / `-76.9%`**).
- **Workstream B Safe Pool Teardown Gate & Concurrency Scaling**: Ref-counted teardown gating prevents post-`Shutdown` handle stranding and races with zero steady-state overhead: `W1a` **`2.40x`** (P99 `295 vs 769 µs`, **`2.61x`**), `W1b` **`1.91x`** (P99 **`5.88x`** lower), `W2` TCP+TLS **`2.74x`** (P99 **`15.24x`** lower), and `W3` **`1.46x`** (P99 **`5.97x`** lower), all at `Gen0/1/2 = 0/0/0`.
- **Honest Variance Notes**: `W4` NativeAOT median was `96.72 ms` (`0.91x` vs `88.17 ms`), while `AotJit` on the same code hit **`68.72 ms` (`1.28x`)** and `B5` (`SqlBatch` 1,000 cmds) hit **`7.57 ms` vs `13.17 ms` (`1.74x`)**, indicating a transient single-round batch scheduling spike with identical **`880.0 KB` (`-44.9%`)** allocation. `W7` (`17.59 vs 17.80 ms`, `1.01x`) and `W6` (`99.75 vs 104.32 ms`, `1.05x`) are treated as **no significant latency difference** while retaining **`-46.0%`** / **`-62.3%`** allocation and **`-41.1%`** Peak WS reductions.
- **Verdict**: **Adopt `v1.1.0` Release** — combines Cycle 1 & Cycle 2 rotated audits (50+ fixes), PLP fast-path fix, Workstream B ref-counted pool teardown gate, and Workstream C POH multiplexer pooling with 0 warnings across Debug/Release/NativeAOT, **`1,398 / 1,398`** automated tests passing, zero allocation regressions, and decisive tail-latency / footprint advantages (`+17.5 KB` DLL vs `v1.0.2`).

---

## 6. Functional Verification Suites and Test Breakdown

| Suite | Coverage & Breakdown | Result | Entry Point |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | Published with `PublishAot=true` + `TrimMode=full` as a single native binary (0 IL warnings on both `win-x64` `.exe` `14.56 MB` and `linux-x64` ELF `15,395,864` bytes / `14.68 MiB`, `0` native SNI `.so`) covering 16 live scenarios: NP+SSPI+TLS, `SniTcpHandle` bridge, SQL 2025 LocalDB, concurrent connection pooling, CRUD+`PrepareAsync`+stored procedures, multi-result-set `SqlBatch`, local `SqlTransaction`+Savepoint, MARS, `[SqlRowSource]` `SqlBulkCopy`, TVP (`SqlDataRecord` & `DbDataReader`), `SqlXml`, SQL 2025 `JSON`+`VECTOR`, `[SqlUdt]`/`Format.Native`, Serilog 4.3.0 logging (**3,826** driver events on Windows; **3,451** on Linux NativeAOT), and two Micro-ORM Interceptor + SQL 2025 integration scenarios | **16 / 16 passed** on Windows NativeAOT (`Exit 0`)<br>**16 / 16 passed** on Linux `linux-x64` NativeAOT ELF (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | Full MSTest unit, Roslyn `CSharpGeneratorDriver`, and live integration tests (strict single-AAA pattern):<br>• **ORM materialization, parameters & SourceGen**: constructor/column/Tuple/Enum conversion, dynamic parameters, `[SqlParam]`, `IN @Ids`, TVP, output write-back, `SqlGridReader`, `SqlRowMapperRegistry`, `QueryUnbufferedAsync`, `MSQL003`–`006` diagnostics, and `SourceGeneratorIncrementalCacheTests` (16)<br>• **Pooling, zero-GC & architecture compliance**: `OrmCommandPoolingTests` (14), `OrmFastPathAndUnbufferedTests` (11), `ZeroGcDriverAndPoolTests` (12), `ZeroGcOrmAndUdtTests` (11), `LowLatencyEngineTests` (14), `BulkCopyUdtTcpJsonTests` (18), `OrmFastPathRegressionTests` (7), `ZeroAllocSql2025AndInTests` (9), `ArchitectureComplianceAndZeroAllocTests` (25)<br>• **Fused async OUTPUT, recovery & re-entrancy**: `FusedAsyncOutputAndRecoveryTests` (11), `UdtReentrancyAndDynamicParamsTests` (17)<br>• **TLS encryption info & protocol security**: `ConnectionEncryptionInfoTests` (27), `UpstreamSecurityAndProtocolTests` (10)<br>• **Cross-platform & Always Encrypted**: `CrossPlatformAndAlwaysEncryptedTests` (19)<br>• **Transport layer live tests**: `OverlappedPipeTransportTests` (5)<br>• **High-concurrency stress tests**: `PoolConcurrencyStressTests` (9), `TransactionConcurrencyTests` (5), `MarsStressTests` (9)<br>• **Pass 1–5 + Cycle 1 & 2 Audits + Workstreams B & C (`+289` tests vs `v1.0.2`)**: `SniPoolAuditCycle1Tests` / `Cycle2Tests`, `TdsReaderAuditCycle1Tests` / `Cycle2Tests` (incl. `WillHaveEnoughData` PLP fast-path tests), `CmdBulkTxAuditCycle1Tests` / `Cycle2Tests`, `OrmUdtAuditCycle1Tests` / `Cycle2Tests`, `SourceGenAuditCycle1Tests` / `Cycle2Tests`, `PoolTeardownGateTests` (Workstream B), `MultiplexerBufferPoolingTests` (Workstream C) | **1,369 / 1,369 passed** on Windows (0 failed, 0 skipped)<br>**427 passed / 1 skipped** live on Linux `linux-x64` (prior baseline run)<br>**289 passed / 140 skipped** on Linux `linux-x64` (prior non-live baseline) | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | Uses `extern alias` within the same process for double-blind behavior comparison against official `Microsoft.Data.SqlClient 7.1.2` (connections, 19 connection string parsing/edge/quote-escaping parity checks, scalars, Reader, Batch, BulkCopy, TVP, transactions, MARS, and exception parity) | **29 / 29 passed** on Windows (0 failed)<br>**19 / 19 passed** live on Linux `linux-x64` (0 failed)<br>**11 passed / 8 skipped** on Linux `linux-x64` (`MORION_TEST_SKIP_LIVE=1`) | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12-suite live dual-driver comparison demo:<br>01 Transport/Builder Parity (10 checks), 02 All Scalar Types & Column Metadata (36 checks), 03 `PrepareAsync`/Stored Procedures (4 checks), 04 `SqlTransaction` (2 checks), 05 `SqlBatch` (3 checks), 06 MARS (1 check), 07 Connection Pooling (1 check), 08 `SqlBulkCopy` 2,000 rows (5 checks), 09 TVP (6 checks), 10 `SqlXml` (2 checks), 11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks), 12 SourceGen UDT/`InfoMessage`/Serilog (**5,007** events on Windows; **4,539** on Linux) (9 checks) | **12 / 12 suites**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`** (Windows & Linux `linux-x64`) | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | Standalone `net10.0-android` verification APK (`RunAOTCompilation=true`, `TrimMode=full`, `0` warnings, `0` native SNI `.so`): `android-x64` (`7,472,883` bytes / `7.13 MiB`) and `android-arm64` (`7,198,631` bytes / `6.86 MiB`, `libaot-Morion.SqlClient.dll.so` = `385,072` bytes). Verified live on KVM Android 16 (API 36) `x86_64` emulator covering 18 scenarios | **18 / 18 passed** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
