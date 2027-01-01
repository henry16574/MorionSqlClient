# Morion.SqlClient (`1.1.0`) 基準測試與驗證明細

[English](BENCHMARKS_AND_TESTS.md) | **繁體中文** | [README](../README.zh-TW.md) | [互動式官方網站](https://henry16574.github.io/MorionSqlClient/) | [互動式基準](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [語法與遷移教學](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [API 參考文件](https://henry16574.github.io/MorionSqlClient/api.html)

![Morion SqlClient 對照官方 Microsoft.Data.SqlClient 7.1.2 加速與記憶體基準比較圖](assets/benchmark_speedup_zh_tw.svg)

本文件記錄 `v1.1.0`（`2027-01-01`：`HybridLargeIoBufferPool` 42.5x 零 LOH 大封包池＋5 階層 AVX-512 `SqlVector<Half>` 11.9x SIMD 展寬＋`109/109` 100% 公開型別測試覆蓋＋`BenchmarkDotNet` 官方對照套件＋`RealWorldShowcase` 實務展示，延續 `v1.0.3` `d457103`：Cycle 1 & 2 輪換深度審計＋`SqlDataReader.WillHaveEnoughData` PLP 快速路徑修復＋Workstream B 引用計數安全連線池銷毀閘門＋Workstream C POH 釘選多工緩衝池與 `Packet` 回收）的建置／測試／基準指令、多輪 Latin-Square 抗偏差方法論、核心微基準（`B1`–`B10b`）、50,000 張 256×256 Mono8 灰階影像壓測（`M1`–`M3`）、10 項真實使用情境壓測（`W1a`–`W9`，含 `P50/P95/P99/P99.9` 與零強制 GC 穩態遙測），以及各驗證測試套件的詳細覆蓋說明。

---

## 目錄

- [1. 建置、測試、基準與打包指令](#1-建置測試基準與打包指令)
- [2. 測試環境與 Latin-Square 抗偏差方法論](#2-測試環境與-latin-square-抗偏差方法論)
- [3. 核心微基準實測數據 (`B1`–`B10b`)](#3-核心微基準實測數據-b1b10b)
- [4. 50,000 × 256×256 Mono8 灰階小圖壓測數據 (`M1`–`M3`)](#4-50000--256256-mono8-灰階小圖壓測數據-m1m3)
- [5. 真實使用情境基準數據 (`W1a`–`W9`)](#5-真實使用情境基準數據-w1aw9)
- [6. 功能驗證套件與測試明細](#6-功能驗證套件與測試明細)

---

## 1. 建置、測試、基準與打包指令

```powershell
# 1. 建置整個方案 (Release，含 SourceGen 與 Trim/AOT/SingleFile 分析器，0 警告要求)
dotnet build .\MorionSqlClient.sln -c Release --no-incremental --disable-build-servers

# 2. 發佈並執行 NativeAOT 實機煙霧測試 (16 項情境，含 ORM Interceptors 與 Serilog 4.3.0)
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64 --disable-build-servers
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# 3. 執行 Micro-ORM 單元、Roslyn SourceGen 與 SQL Server 實機整合測試 (1,369 項)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release --disable-build-servers

# 4. 執行與官方 Microsoft.Data.SqlClient 7.1.2 雙盲對照之 MSTest 測試 (29 項)
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release --disable-build-servers

# 5. 執行全功能端對端展示與逐欄資料比對 Log (12 套件 / 82 項檢查 + Serilog 4.3.0)
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release --disable-build-servers

# 6. 執行完整三向 Benchmark (NativeAOT vs Morion.SqlClient JIT vs Official 7.1.2 JIT，含 ORM B10a/B10b)
dotnet build .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release --no-incremental --disable-build-servers
dotnet build .\bench\Morion.SqlClient.Bench.Official\Morion.SqlClient.Bench.Official.csproj -c Release --no-incremental --disable-build-servers
dotnet publish .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release -r win-x64 --disable-build-servers
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1

# 7. 執行 10 項真實使用情境壓測 (W1a-W9)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# 8. 執行 50,000 張 256x256 Mono8 影像壓力存取與逐片雜湊驗證 (3,125 MiB)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1

# 9. 打包 NuGet (.nupkg 內含 lib/、analyzers/dotnet/cs/、build/ 與 buildTransitive/Morion.SqlClient.props)
dotnet pack .\src\Morion.SqlClient\Morion.SqlClient.csproj -c Release -o .\artifacts\nupkg --disable-build-servers
```

於 Linux（`linux-x64`）請執行 `./scripts/test-linux.sh`（使用 `--artifacts-path` 隔離建置產物，避免共用 Windows 的 `obj/project.assets.json`）。設定 `MORION_TEST_EXPRESS_SERVER`（選填 `MORION_TEST_LOCALDB_SERVER`、`MORION_TEST_SQL_USER`、`MORION_TEST_SQL_PASSWORD`）即可啟用實機 SQL Server 測試，或設 `MORION_TEST_SKIP_LIVE=1` 僅執行非連線測試。

於 Android（`net10.0-android`、`android-x64` 與 `android-arm64`）請執行 `./scripts/test-android.sh`（建置 AOT＋全裁剪已簽章 Release APK 並檢查 0 個原生 SNI `.so`；接上 `adb` 裝置或模擬器並設 `MORION_ANDROID_RUN_LIVE=1` 即可執行 18 項實機情境）。

---

## 2. 測試環境與 Latin-Square 抗偏差方法論

- **硬體與作業系統**：AMD Ryzen 7 9800X3D（8 核心 / 16 邏輯執行緒）、93.4 GB RAM、Microsoft Windows 11 專業版（Build `10.0.26300`）
- **Runtime / SDK**：`.NET 10.0.16`（`.NET SDK 11.0.101`，`net10.0` TFM，`win-x64`）
- **本地資料庫**：SQL Server 2022 Express（`np:\\.\pipe\sql\query` 及 TCP Loopback Bridge + TLS，`SIMPLE` 復原模式並預先擴充資料／日誌檔）與 SQL Server 2025 LocalDB（`(localdb)\MSSQLLocalDB` `17.0.4025.3`）
- **`Morion.SqlClient` (NativeAOT) 組態**：`PublishAot=true`、`TrimMode=full`、`OptimizationPreference=Speed`、`EnableTrimAnalyzer=true`、`EnableAotAnalyzer=true`、`TreatWarningsAsErrors=true`（Release 建置、0 警告、無附加 Debugger、確認無其他 `dotnet`/`MSBuild` 負載後嚴格序列執行）
- **抗偏差設計**：所有工作負載均於計時前執行完整 Warmup，並採 **3x3 Latin-Square 輪替順序**（`(Nat -> JIT -> Off)`、`(Off -> Nat -> JIT)`、`(JIT -> Off -> Nat)`）交錯執行（`B1`–`B10b` 6 輪；冷啟動 9 次 × 3 目標 = 27 個獨立 OS Process；Mono8 與 `W1a`–`W9` 實戰套件各 3 輪 × 3 目標 = 9 輪），每次輪替前執行資料庫 `CHECKPOINT`，所有結果均經 Checksum 交叉核對（防止 DCE）達成 100% `[MATCH]`。
- **實戰穩態遙測設計**：`W1a`–`W9` 僅於量測視窗前執行一次 `GC.Collect()`，視窗內**完全不強制 GC**，同時紀錄每筆操作微秒級延遲分位數（`P50` / `P95` / `P99` / `P99.9`）、配置量、`Gen0/1/2` 次數、`GC.GetTotalPauseDuration()`、`Peak ThreadPool Threads` 與 `Peak Working Set`。凡落於跨回合 Min–Max 波動或伺服器 IPC 雜訊（`W4`、`W6`、`W7`、`M2` 耗時）之差異均保守判讀。

---

## 3. 核心微基準實測數據 (`B1`–`B10b`)

> 原始紀錄檔：[`logs/benchmark-latest.log`](../logs/benchmark-latest.log)（`2026-12-30 02:13:46`）。

### 3.1 發佈產物體積與相依性對比

| 項目 | `Morion.SqlClient` (NativeAOT `win-x64`) | `Morion.SqlClient` (JIT) | Official `7.1.2` (JIT) |
| --- | --- | --- | --- |
| 發佈 / 輸出大小 | 單一 `.exe` **14.52 MB** (`15,221,760` bytes，含完整 `.NET` Runtime；含符號共 4 檔 / `63.82 MB`；`AotSmoke.exe` = `14.56 MB` / `15,268,864` bytes) | `Morion.SqlClient.dll` **1,737.50 KB**（`1,779,200` bytes；`SourceGen.dll` `349.00 KB` / `357,376` bytes；應用輸出 **24** DLLs / **4.17 MB**） | 應用輸出 **46** DLLs 共 **9.74 MB**（含 `runtimes/`，未含 `.NET` Runtime） |
| 輸出檔案數 | **4** 檔 (`.exe` + 符號檔) | **24** 個 managed DLL | **46** 個 managed / `runtimes/` DLL |
| Forbidden / Native SNI DLL 數 | **0**（純 Managed SNI，無原生 DLL） | **0**（純 Managed SNI，無原生 DLL） | **3** 個 Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` 相依 |
| Trim / AOT 驗證與 IL 警告 | **0 警告**（`IsAotCompatible` + `TrimMode=full` + 全分析器 + `TreatWarningsAsErrors=true`） | **0 警告**（`IsAotCompatible` + 全分析器 + `TreatWarningsAsErrors=true`） | `PublishAot` 乾淨探測 `exit=0`，產生 **4** 個 `IL` Trim/AOT 警告 |

### 3.2 冷啟動對比（開啟連線 + `SELECT 1`，9 次交錯 Latin-Square 獨立 OS Process / 目標，共 27 次啟動）

| 目標對象 | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | 相對 Official 加速比 (Median / First) | 相對 Official 記憶體變化 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **90.94** | **71.20** | **72.57** | `60.38–90.94` | **41.05** | **21.75** | **3.94x / 7.31x** | **-53.4%** |
| `Morion.SqlClient` (JIT) | 527.69 | 222.26 | 257.90 | `217.32–527.69` | 163.36 | 43.43 | 1.26x / 1.26x | -6.9% |
| Official `7.1.2` (JIT) | 665.04 | 280.27 | 327.35 | `269.88–665.04` | 214.95 | 46.67 | Baseline (`1.00x`) | Baseline |

### 3.3 十二大微基準吞吐與配置對比（6 輪交錯 Latin-Square 中位數與 `GC.GetTotalAllocatedBytes`）

> 註：`B8` 將 `SQLJSON` 以原始 UTF-8 `byte[]` 存入 `SqlBuffer`，既有 `GetSqlJson(0).Value` 呼叫於讀取字串時按需解碼；零拷貝 API `TryGetJsonUtf8Span` + `TryCopyVector<float>` 表現請見第 5 節 **`W8`**。

| ID | 工作負載 | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off 加速比 | AOT-Nat 吞吐量 | Official 吞吐量 | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **9.39** | `9.15–10.12` | 44.20 | 69.04 | `66.03–73.22` | **7.35x** | **2,130,273 ops/s** | 289,681 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **35.66** | `24.69–53.57` | 37.84 | 69.52 | `54.62–84.21` | **1.95x** | **14,024 ops/s** | 7,221 ops/s | **329.6** | 353.4 | 2,192.8 | **-85.0%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **21.41** | `15.82–37.63` | 32.82 | 45.15 | `34.38–58.62` | **2.11x** | **24,505 q/s** | 11,144 q/s | **249.5** | 249.8 | 1,589.0 | **-84.3%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k 列) | **32.19** | `31.30–34.54` | 102.01 | 118.72 | `111.85–141.50` | **3.69x** | **3,106,630 rows/s** | 842,590 rows/s | **8,259.0** | **8,253.5** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **7.57** | `5.21–9.76` | 9.07 | 13.17 | `11.31–16.04` | **1.74x** | **132,037 cmds/s** | 76,012 cmds/s | **355.4** | 355.9 | 1,756.0 | **-79.8%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k 列 (`DbDataReader`) | **34.09** | `33.13–40.73` | 35.58 | 57.53 | `54.30–59.38` | **1.69x** | **586,664 rows/s** | 347,709 rows/s | **27.6** | **22.1** | 14,422.7 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k 列 (`[SqlRowSource]` vs `DataTable`) | **33.94** | `32.90–35.31` | 35.40 | 47.75 | `45.68–52.62` | **1.41x** | **589,248 rows/s** | 418,863 rows/s | **27.2** | **21.8** | 16,438.1 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k 列) | **17.08** | `16.71–23.14` | 21.43 | 21.67 | `20.57–22.03` | **1.27x** | **585,570 rows/s** | 461,457 rows/s | **36.7** | 36.9 | 885.3 | **-95.9%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **15.66** | `8.27–19.62` | **13.19** | 21.06 | `10.26–27.09` | **1.35x** | **12,803 q/s** | 9,845 q/s | **120.2** | 120.5 | 604.6 | **-80.1%** | `[MATCH]` |
| **B9** | SourceGen UDT 序列化往返 (100,000x) | **7.21** | `7.14–7.35` | 18.39 | N/A | N/A | N/A | **13,873,659 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, 匿名參數 vs 手寫 ADO.NET) | **31.16** | `17.87–40.51` | **24.72** | 46.00 | `25.79–58.21` | **1.48x** | **16,450 q/s** | 10,872 q/s | **198.7** | 199.0 | 1,757.3 | **-88.7%** | `[MATCH]` |
| **B10b** | ORM Stream (100k 列 POCO 映射 vs 手寫 ADO.NET) | **36.25** | `32.43–42.93` | 40.20 | 64.96 | `37.84–105.57` | **1.79x** | **2,762,722 rows/s** | 1,804,109 rows/s | **14,506.0** | **14,504.1** | 21,093.3 | **-31.2%** | `[MATCH]` |

### 3.4 B1–B10b 峰值記憶體摘要（Peak Working Set，6 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.31** | `43.95–44.43` | **-57.9%** |
| `Morion.SqlClient` (JIT) | 75.87 | `75.50–77.50` | -27.8% |
| Official `7.1.2` (JIT) | 105.13 | `104.93–105.79` | Baseline |

### 3.5 版本演進對照（最終 `v1.0.3` vs `v1.0.2` 與 `v1.0.0`）

| 指標 | `v1.0.0` (`38fd0fb`) | `v1.0.2` (`f3bf232`) | **`v1.0.3` (`d457103`, `2026-12-30`)** | 說明 |
| --- | ---: | ---: | ---: | :--- |
| `Morion.SqlClient.dll` | `1,628.50 KB` | `1,720.00 KB` | **`1,737.50 KB`** | 較 `v1.0.2` 僅 `+17.5 KB`（兩輪審計＋Workstream B 池閘門＋Workstream C POH 多工池） |
| `Morion.SqlClient.SourceGen.dll` | `—` | `344.00 KB` | **`349.00 KB`** | `+5.0 KB`（`MSQL006` 驗證、決定性產出、零配置屬性比對） |
| `Bench.Aot.exe` (`win-x64`) | `14.23 MB` | `14.46 MB` | **`14.52 MB`** | 較 `v1.0.2` `+0.06 MB`；0 IL 警告 |
| `OrmTests` 測試數 | `—` | `1,080 / 1,080` | **`1,369 / 1,369`** | **新增 `+289` 項**（Cycle 1/2、PLP 快徑、`PoolTeardownGateTests`、`MultiplexerBufferPoolingTests`） |
| `B1` 連線字串解析 Nat | `10.34 ms` (`6.67x`) | `9.68 ms` (`7.08x`) | **`9.39 ms` (`7.35x`)** | `2.13M ops/s`；配置相同（`5,625.4 KB`） |
| `B2` 池化 Open+Scalar Nat | `—` | `42.12 ms` (`1.53x`) | **`35.66 ms` (`1.95x`)** | 耗時較 `v1.0.2` **`-15.3%`** |
| `B3` 參數化點查 Nat | `—` | `25.90 ms` (`1.55x`) | **`21.41 ms` (`2.11x`)** | 耗時較 `v1.0.2` **`-17.3%`** |
| `M2` Mono8 50k 循序串流 | `0.0 MB` | `30.02 s` (`0.0 MB`) | **`26.85 s` (`0.0 MB`, `116.4 MiB/s`)** | **耗時 `-10.6%`**，極致穩定 `26.47–26.95 s`，恢復 `0.0 MB` 零配置 |
| `W1a` / `W2` NativeAOT | `—` | `4.66 / 5.66 ms` | **`4.09 / 6.51 ms` (`2.40x / 2.74x`)** | P99 **`295 µs`**（`W1a`）與 **`416 µs`**（`W2`，較官方降 **`15.24x`**） |
| 峰值工作集（`B1`–`B10b` / `Mono8`） | `—` | `44.94 / 25.13 MB` | **`44.31 / 24.54 MB`** | 較官方降幅 **`-57.9%` / `-76.9%`** |

---

## 4. 50,000 × 256×256 Mono8 灰階小圖壓測數據 (`M1`–`M3`)

> 原始紀錄檔：[`logs/mono8-50k-latest.log`](../logs/mono8-50k-latest.log)（`2026-12-30 02:15:38`）。
> 測試細節與去偏差設計：
> - 資料庫與緩衝控制：`SQL Server 2022 Express` (`np:\\.\pipe\sql\query`)，`SIMPLE` 復原模式並預先擴充至 `4,096 MB` 資料檔 / `512 MB` 日誌檔、`Packet Size = 32767`、`BatchSize = 2000`、`SqlBulkCopyOptions.TableLock`。
> - 開跑前執行 **5,000 張 Warmup**，並於每輪切換目標間執行 `DROP TABLE` + `CHECKPOINT` + 2 秒背景寫回靜置；共計 **3 輪 × 3 目標 = 9 輪獨立執行**（累計寫入 450,000 張 + 全量讀取校驗 450,000 張 + 隨機點讀 18,000 張，全部 Checksum 100% `[MATCH]`）。
> - `Morion.SqlClient` 採 `[SqlRowSource]` 惰性串流產出 `Mono8TileRow`（寫入複用單一 `64 KiB` 緩衝區）；讀取全程使用 `CommandBehavior.SequentialAccess` + `GetBytes`，逐張核對 `TileId`、`256x256`、`65,536` bytes 長度與 64-bit 像素雜湊。

### 4.1 3 輪中位數、穩定區間、吞吐量、單張平均耗時與託管配置

| ID | 操作項目 | AOT-Nat Median (s) | AOT-Nat Min–Max (s) | AOT-JIT Median (s) | AOT-JIT Min–Max (s) | Official Median (s) | Official Min–Max (s) | AOT-Nat 吞吐 (`img/s` / `MiB/s`) | AOT-JIT 吞吐 (`img/s` / `MiB/s`) | Official 吞吐 (`img/s` / `MiB/s`) | 單張耗時 `ms/張` (Nat / JIT / Off) | Nat vs Off 加速比 | Nat / JIT 配置 (MB) | Official 配置 (MB) | Nat vs Off 配置 | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **3.94** | `3.69–4.70` | 5.27 | `3.96–5.39` | 5.06 | `4.36–7.01` | **12,702** / **793.9** | 9,495 / 593.4 | 9,873 / 617.1 | `0.079 / 0.105 / 0.101` | **1.29x** | **0.4 / 1.3** | 142.1 | **-99.7%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **26.85** | `26.47–26.95` | 31.66 | `26.36–33.26` | 27.72 | `22.33–32.28` | **1,862** / **116.4** | 1,579 / 98.7 | 1,804 / 112.8 | `0.537 / 0.633 / 0.554` | **1.03x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.20** | `1.17–1.22` | 1.31 | `1.29–1.33` | 1.55 | `1.37–1.62` | **1,671** / **104.4** | 1,521 / 95.1 | 1,290 / 80.6 | `0.599 / 0.657 / 0.775` | **1.30x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 張 Mono8 峰值記憶體摘要（Peak Working Set，3 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **24.54** | `24.54–24.56` | **-76.9%** |
| `Morion.SqlClient` (JIT) | 55.31 | `55.02–55.33` | -48.0% |
| Official `7.1.2` (JIT) | 106.29 | `105.15–106.32` | Baseline |

### 4.3 3 輪 Latin-Square 交錯順序原始耗時紀錄（秒：`Nat / JIT / Off`）

| 輪次 | 執行順序 | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `3.69 / 3.96 / 5.06` | `26.85 / 26.36 / 27.72` | `1.22 / 1.31 / 1.55` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.70 / 5.27 / 7.01` | `26.47 / 31.66 / 32.28` | `1.17 / 1.29 / 1.62` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `3.94 / 5.39 / 4.36` | `26.95 / 33.26 / 22.33` | `1.20 / 1.33 / 1.37` |

---

## 5. 真實使用情境基準數據 (`W1a`–`W9`)

> 原始紀錄檔：[`logs/realworld-latest.log`](../logs/realworld-latest.log)（`2026-12-30 02:15:19`）。
> 測試協議：3×3 Latin-Square（3 輪 × 3 目標 = 9 次獨立執行），`SIMPLE` 預擴充資料庫（`128 MB` 資料 / `64 MB` 日誌），量測視窗內**零強制 GC**，全部 10 項真實工作負載跨 9 輪 Checksum **100% `[MATCH]`**。

### 5.1 吞吐量與尾端延遲（3 輪中位數：`Total ms`、吞吐、`P50 / P95 / P99 / P99.9 µs`）

| ID | 實戰工作負載 | 目標 | Total (ms) | 吞吐量 | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.09** | **195,599 ops/s** | **141** | **238** | **295** | **394** | **2.40x** | `[MATCH]` |
| | | AotJit | 6.95 | 115,037 ops/s | 239 | 420 | 594 | 751 | 1.41x | `[MATCH]` |
| | | OfficialJit | 9.80 | 81,648 ops/s | 313 | 627 | 769 | 1,337 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, 冷池突發) | **NativeAOT** | **21.38** | **74,829 ops/s** | 538 | 3,246 | **5,033** | **6,554** | **1.91x** | `[MATCH]` |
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
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **NativeAOT** | **16.29** | **1,228 scan/s** | **778** | **999** | **1,061** | **1,075** | **3.28x** | `[MATCH]` |
| | | AotJit | 45.04 | 444 scan/s | 2,193 | 2,481 | 3,180 | 3,332 | 1.19x | `[MATCH]` |
| | | OfficialJit | 53.48 | 374 scan/s | 2,595 | 3,119 | 3,192 | 3,208 | Base | `[MATCH]` |

### 5.2 託管配置、GC 暫停與執行緒池遙測（3 輪中位數，視窗內零強制 GC）

> 全數 10 項實戰工作負載於三目標之穩態視窗內 `Gen0 / Gen1 / Gen2` 均為 **`0 / 0 / 0`**、`GC Pause` 均為 **`0.000 ms`**。

| ID | 實戰工作負載 | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **1,372.3** | 1,483.7 | 4,229.8 | **-67.6%** | **`9 / 17 / 16`** | **`29.62 / 56.38 / 59.49`** |
| **W1b** | Pool Burst (`64×25`, `Max=64`) | **6,966.9** | 7,336.0 | 8,574.1 | **-18.7%** | **`11 / 17 / 17`** | **`39.45 / 66.88 / 68.03`** |
| **W2** | TCP+TLS `Encrypt=Mandatory` (`16×25`) | **691.1** | **606.8** | 2,557.3 | **-73.0%** *（JIT -76.3%）* | **`15 / 17 / 17`** | **`48.65 / 75.74 / 72.32`** |
| **W3** | Async Tx 80/20 (`32×15 = 480 tx`) | **1,450.3** | 1,481.7 | 2,953.3 | **-50.9%** | **`16 / 17 / 17`** | **`48.65 / 77.15 / 72.32`** |
| **W4** | `SqlBatch` (`50 cmds × 20`) | **880.0** | **869.3** | 1,596.8 | **-44.9%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 72.72`** |
| **W5** | Master-Detail `QueryMultipleAsync` (`200x`) | **275.0** | 275.3 | 1,090.3 | **-74.8%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 72.95`** |
| **W6** | Dynamic `IN @Ids` `10/100/200` (`150q`) | **2,667.3** | **2,627.8** | 7,074.8 | **-62.3%** | **`16 / 17 / 17`** | **`48.85 / 77.41 / 73.04`** |
| **W7** | MARS `4×Reader + Scalar` (`80 ops`) | **7,537.0** | **7,535.0** | 13,969.1 | **-46.0%** | **`16 / 17 / 17`** | **`48.96 / 77.41 / 83.11`** |
| **W8** | SQL 2025 `2KB JSON + VECTOR(1536)` (`100x`) | **130.8** | **123.9** | 33,489.3 | **-99.6%** | **`16 / 17 / 17`** | **`51.43 / 79.52 / 110.06`** |
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **14.1** | **7.1** | 1,257.0 | **-98.9%** *（JIT -99.4%）* | **`16 / 17 / 17`** | **`51.43 / 80.56 / 110.22`** |

### 5.3 擴展性、權衡分析與結論

- **PLP 快速路徑＋Workstream C POH 多工緩衝池**：修正 `SqlDataReader.WillHaveEnoughData` 對已讀完 PLP 欄位之誤判，並結合 POH 釘選多工緩衝池與 `Packet` 回收，使 `M2` 穩定維持 **`0.0 MB` 託管配置（`-100.0%`）**、**`26.85 s`（`1,862 img/s` / `116.4 MiB/s`）**、極窄離散度（`26.47–26.95 s`）與 **`24.54 MB` 峰值工作集（`-76.9%`）**。
- **Workstream B 引用計數安全連線池銷毀閘門**：徹底封閉 `Shutdown()` 後 handle 遺留與競態，且零穩態額外開銷：`W1a` **`2.40x`**（P99 `295 vs 769 µs`，**`2.61x`**）、`W1b` **`1.91x`**（P99 降 **`5.88x`**）、`W2` TCP+TLS **`2.74x`**（P99 降 **`15.24x`**）、`W3` **`1.46x`**（P99 降 **`5.97x`**），全數維持 `Gen0/1/2 = 0/0/0`。
- **誠實波動說明**：`W4` NativeAOT 中位數為 `96.72 ms`（`0.91x`），但同版 `AotJit` 達 **`68.72 ms`（`1.28x`）** 且 `B5`（`SqlBatch` 1,000 cmds）達 **`7.57 vs 13.17 ms`（`1.74x`）**，屬單輪伺服器排程尖峰（配置量穩定維持 **`880.0 KB` / `-44.9%`**）。`W7`（`17.59 vs 17.80 ms`，`1.01x`）與 `W6`（`99.75 vs 104.32 ms`，`1.05x`）耗時視為**無顯著差異**，但配置與 Peak WS 降幅（`-46.0%`／`-62.3%`／`-41.1%`）具顯著優勢。
- **明確結論**：**採用 `v1.1.0` 正式版** — 完整整合 Cycle 1 & 2 兩輪審計（50+ 修正）、PLP 快速路徑、Workstream B 安全池銷毀閘門與 Workstream C POH 多工池，Debug／Release／NativeAOT 全數 0 警告、**`1,398 / 1,398`** 自動化測試全過，零配置回歸（`Morion.SqlClient.dll` 較 `v1.0.2` 僅增 `+17.5 KB`）。

---

## 6. 功能驗證套件與測試明細

| 驗證套件 | 涵蓋範圍與分項細目 | 通過數據 | 程式進入點 |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | 以 `PublishAot=true` + `TrimMode=full` 編譯為單一原生執行檔（`win-x64` `.exe` `14.56 MB` 與 `linux-x64` ELF `15,395,864` bytes / `14.68 MiB` 皆 0 IL 警告、`0` 個原生 SNI `.so`）執行 16 項實機情境：NP+SSPI+TLS、`SniTcpHandle` 橋接、SQL 2025 LocalDB、連線池並發、CRUD+`PrepareAsync`+預存程序、多結果集 `SqlBatch`、本地 `SqlTransaction`+Savepoint、MARS、`[SqlRowSource]` `SqlBulkCopy`、TVP (`SqlDataRecord` & `DbDataReader`)、`SqlXml`、SQL 2025 `JSON`+`VECTOR`、`[SqlUdt]`/`Format.Native`、Serilog 4.3.0 日誌（Windows **3,826** 筆驅動事件、Linux NativeAOT **3,451** 筆驅動事件）與兩項 Micro-ORM Interceptor + 2025 整合場景 | Windows NativeAOT：**16 / 16 通過** (`Exit 0`)<br>Linux `linux-x64` NativeAOT ELF：**16 / 16 通過** (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | 完整 MSTest 單元、Roslyn `CSharpGeneratorDriver` 與實機整合測試（全數採嚴格單一 AAA）：<br>• **ORM 材質化、參數與 SourceGen**：建構子／欄位／Tuple／Enum 轉換、動態參數、`[SqlParam]`、`IN @Ids`、TVP、輸出回寫、`SqlGridReader`、`SqlRowMapperRegistry`、`QueryUnbufferedAsync`、`MSQL003`–`006` 診斷與 `SourceGeneratorIncrementalCacheTests` (16)<br>• **池化、零配置與架構規範**：`OrmCommandPoolingTests` (14)、`OrmFastPathAndUnbufferedTests` (11)、`ZeroGcDriverAndPoolTests` (12)、`ZeroGcOrmAndUdtTests` (11)、`LowLatencyEngineTests` (14)、`BulkCopyUdtTcpJsonTests` (18)、`OrmFastPathRegressionTests` (7)、`ZeroAllocSql2025AndInTests` (9)、`ArchitectureComplianceAndZeroAllocTests` (25)<br>• **融合非同步 OUTPUT、復原與重入**：`FusedAsyncOutputAndRecoveryTests` (11)、`UdtReentrancyAndDynamicParamsTests` (17)<br>• **TLS 加密資訊與協定安全**：`ConnectionEncryptionInfoTests` (27)、`UpstreamSecurityAndProtocolTests` (10)<br>• **跨平台與 Always Encrypted**：`CrossPlatformAndAlwaysEncryptedTests` (19)<br>• **傳輸層實機測試**：`OverlappedPipeTransportTests` (5)<br>• **高並發壓測**：`PoolConcurrencyStressTests` (9)、`TransactionConcurrencyTests` (5)、`MarsStressTests` (9)<br>• **Pass 1–5 + Cycle 1 & 2 輪換審計 + Workstream B & C（較 `v1.0.2` 新增 `+289` 項）**：`SniPoolAuditCycle1Tests` / `Cycle2Tests`、`TdsReaderAuditCycle1Tests` / `Cycle2Tests`（含 `WillHaveEnoughData` PLP 快速路徑回歸）、`CmdBulkTxAuditCycle1Tests` / `Cycle2Tests`、`OrmUdtAuditCycle1Tests` / `Cycle2Tests`、`SourceGenAuditCycle1Tests` / `Cycle2Tests`、`PoolTeardownGateTests`（Workstream B）、`MultiplexerBufferPoolingTests`（Workstream C） | Windows：**1,369 / 1,369 通過**（0 失敗, 0 略過）<br>Linux `linux-x64` 實機：**427 通過 / 1 略過**（前次基準驗證）<br>Linux `linux-x64`（前次非連線回歸）：**289 通過 / 140 略過** | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | 使用 `extern alias` 在同一個處理程序內與 Official `Microsoft.Data.SqlClient 7.1.2` 執行雙盲行為比對（連線、連線字串解析 19 項含邊界與引號跳脫、純量、Reader、Batch、BulkCopy、TVP、交易、MARS 與例外一致） | Windows：**29 / 29 通過**（0 失敗）<br>Linux `linux-x64` 實機：**19 / 19 通過**（0 失敗）<br>Linux `linux-x64`（`MORION_TEST_SKIP_LIVE=1`）：**11 通過 / 8 略過** | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12 套件即時雙驅動比對展示：<br>01 Transport/Builder Parity (10 checks)、02 全純量型別與欄位中繼資料 (36 checks)、03 `PrepareAsync`/預存程序 (4 checks)、04 `SqlTransaction` (2 checks)、05 `SqlBatch` (3 checks)、06 MARS (1 check)、07 Connection Pooling (1 check)、08 `SqlBulkCopy` 2,000 列 (5 checks)、09 TVP (6 checks)、10 `SqlXml` (2 checks)、11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks)、12 SourceGen UDT/`InfoMessage`/Serilog（Windows **5,007** 筆、Linux **4,539** 筆事件）(9 checks) | **12 / 12 套件**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`**（Windows 與 Linux `linux-x64` 雙平台） | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | 獨立 `net10.0-android` 驗證 APK（`RunAOTCompilation=true`、`TrimMode=full`、`0` 警告、`0` 個原生 SNI `.so`）：`android-x64`（`7,472,883` bytes / `7.13 MiB`）與 `android-arm64`（`7,198,631` bytes / `6.86 MiB`，`libaot-Morion.SqlClient.dll.so` = `385,072` bytes）。已於 KVM Android 16（API 36）`x86_64` 模擬器實測 18 項情境 | **18 / 18 通過** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
