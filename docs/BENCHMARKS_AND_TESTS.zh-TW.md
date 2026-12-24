# Morion.SqlClient (`1.0.0`) 基準測試與驗證明細

[English](BENCHMARKS_AND_TESTS.md) | **繁體中文** | [README](../README.zh-TW.md) | [互動式官方網站](https://henry16574.github.io/MorionSqlClient/) | [互動式基準](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [語法與遷移教學](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [API 參考文件](https://henry16574.github.io/MorionSqlClient/api.html)

![Morion SqlClient 對照官方 Microsoft.Data.SqlClient 7.1.2 加速與記憶體基準比較圖](assets/benchmark_speedup_zh_tw.svg)

本文件記錄 `Morion.SqlClient` 最終版本的建置／測試／基準指令、多輪 Latin-Square 抗偏差方法論、核心微基準（`B1`–`B10b`）、50,000 張 256×256 Mono8 灰階影像壓測（`M1`–`M3`）、10 項真實使用情境壓測（`W1a`–`W9`，含 `P50/P95/P99/P99.9` 與零強制 GC 穩態遙測），以及各驗證測試套件的詳細覆蓋說明。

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
dotnet build .\MorionSqlClient.sln -c Release --no-incremental

# 2. 發佈並執行 NativeAOT 實機煙霧測試 (16 項情境，含 ORM Interceptors 與 Serilog 4.3.0)
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# 3. 執行 Micro-ORM 單元、Roslyn SourceGen 與 SQL Server 實機整合測試 (498 項)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release

# 4. 執行與官方 Microsoft.Data.SqlClient 7.1.2 雙盲對照之 MSTest 測試 (19 項)
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release

# 5. 執行全功能端對端展示與逐欄資料比對 Log (12 套件 / 82 項檢查 + Serilog 4.3.0)
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release

# 6. 執行完整三向 Benchmark (NativeAOT vs Morion.SqlClient JIT vs Official 7.1.2 JIT，含 ORM B10a/B10b)
dotnet build .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release --no-incremental
dotnet build .\bench\Morion.SqlClient.Bench.Official\Morion.SqlClient.Bench.Official.csproj -c Release --no-incremental
dotnet publish .\bench\Morion.SqlClient.Bench.Aot\Morion.SqlClient.Bench.Aot.csproj -c Release -r win-x64
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1

# 7. 執行 50,000 張 256x256 Mono8 影像壓力存取與逐片雜湊驗證 (3,125 MiB)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1

# 8. 執行 10 項真實使用情境壓測 (W1a-W9：連線池飽和/突發、TCP+TLS、非同步交易、SqlBatch、主從多結果集、IN @Ids、MARS、SQL 2025 2KB JSON+VECTOR(1536)、Struct 100k 聚合)
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# 9. 打包 NuGet (.nupkg 內含 lib/、analyzers/dotnet/cs/、build/ 與 buildTransitive/Morion.SqlClient.props)
dotnet pack .\src\Morion.SqlClient\Morion.SqlClient.csproj -c Release -o .\artifacts\nupkg
```

於 Linux（`linux-x64`）請執行 `./scripts/test-linux.sh`（使用 `--artifacts-path` 隔離建置產物，避免共用 Windows 的 `obj/project.assets.json`）。設定 `MORION_TEST_EXPRESS_SERVER`（選填 `MORION_TEST_LOCALDB_SERVER`、`MORION_TEST_SQL_USER`、`MORION_TEST_SQL_PASSWORD`）即可啟用實機 SQL Server 測試，或設 `MORION_TEST_SKIP_LIVE=1` 僅執行非連線測試。

於 Android（`net10.0-android`、`android-x64` 與 `android-arm64`）請執行 `./scripts/test-android.sh`（建置 AOT＋全裁剪已簽章 Release APK 並檢查 0 個原生 SNI `.so`；接上 `adb` 裝置或模擬器並設 `MORION_ANDROID_RUN_LIVE=1` 即可執行 18 項實機情境）。

---

## 2. 測試環境與 Latin-Square 抗偏差方法論

- **硬體與作業系統**：AMD Ryzen 7 9800X3D（8 核心 / 16 邏輯執行緒）、93.4 GB RAM、Microsoft Windows 11 專業版（Build `10.0.26300`）
- **Runtime / SDK**：`.NET 10.0.16`（`.NET SDK 11.0.101`，`net10.0` TFM，`win-x64`）
- **本地資料庫**：SQL Server 2022 Express（`np:\\.\pipe\sql\query` 及 TCP Loopback Bridge + TLS，`SIMPLE` 復原模式並預先擴充資料／日誌檔）與 SQL Server 2025 LocalDB（`(localdb)\MSSQLLocalDB` `17.0.4025.3`）
- **`Morion.SqlClient` (NativeAOT) 組態**：`PublishAot=true`、`TrimMode=full`、`OptimizationPreference=Speed`、`EnableTrimAnalyzer=true`、`EnableAotAnalyzer=true`、`TreatWarningsAsErrors=true`（Release 建置、0 警告、無附加 Debugger）
- **抗偏差設計**：所有工作負載均於計時前執行完整 Warmup，並採 **3x3 Latin-Square 輪替順序**（`(Nat -> JIT -> Off)`、`(Off -> Nat -> JIT)`、`(JIT -> Off -> Nat)`）交錯執行（`B1`–`B10b` 6 輪；冷啟動 9 次 × 3 目標 = 27 個獨立 OS Process；Mono8 與 `W1a`–`W9` 實戰套件各 3 輪 × 3 目標 = 9 輪），每次輪替前執行資料庫 `CHECKPOINT`，所有結果均經 Checksum 交叉核對（防止 DCE）達成 100% `[MATCH]`。
- **實戰穩態遙測設計**：`W1a`–`W9` 僅於量測視窗前執行一次 `GC.Collect()`，視窗內**完全不強制 GC**，同時紀錄每筆操作微秒級延遲分位數（`P50` / `P95` / `P99` / `P99.9`）、配置量、`Gen0/1/2` 次數、`GC.GetTotalPauseDuration()`、`Peak ThreadPool Threads` 與 `Peak Working Set`。凡落於跨回合 Min–Max 波動或伺服器 IPC 雜訊（`B8`、`W6`、`W8`）之微幅差異均保守判讀。

---

## 3. 核心微基準實測數據 (`B1`–`B10b`)

> 原始紀錄檔：[`logs/benchmark-latest.log`](../logs/benchmark-latest.log)。

### 3.1 發佈產物體積與相依性對比

| 項目 | `Morion.SqlClient` (NativeAOT `win-x64`) | `Morion.SqlClient` (JIT) | Official `7.1.2` (JIT) |
| --- | --- | --- | --- |
| 發佈 / 輸出大小 | 單一 `.exe` **14.23 MB** (`14,925,824` bytes，含完整 `.NET` Runtime；含符號共 `61.13 MB`；`AotSmoke.exe` = `14.05 MB`) | `Morion.SqlClient.dll` **1,628.50 KB**（應用輸出 **24** DLLs / **4.05 MB**） | 應用輸出 **46** DLLs 共 **9.74 MB**（含 `runtimes/`，未含 `.NET` Runtime） |
| 輸出檔案數 | **3** 檔 (`.exe` + 2 `.pdb`) | **24** 個 managed DLL | **46** 個 managed / `runtimes/` DLL |
| Forbidden / Native SNI DLL 數 | **0**（純 Managed SNI，無原生 DLL） | **0**（純 Managed SNI，無原生 DLL） | **3** 個 Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` 相依 |
| Trim / AOT 驗證與 IL 警告 | **0 警告**（`IsAotCompatible` + `TrimMode=full` + 全分析器 + `TreatWarningsAsErrors=true`） | **0 警告**（`IsAotCompatible` + 全分析器 + `TreatWarningsAsErrors=true`） | `PublishAot` 乾淨探測 `exit=0`，產生 **4** 個 `IL` Trim/AOT 警告 |

### 3.2 冷啟動對比（開啟連線 + `SELECT 1`，9 次交錯 Latin-Square 獨立 OS Process / 目標，共 27 次啟動）

| 目標對象 | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | 相對 Official 加速比 (Median / First) | 相對 Official 記憶體變化 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **88.68** | **70.08** | **71.90** | `62.22–88.68` | **42.10** | **22.17** | **4.23x / 6.88x** | **-52.9%** |
| `Morion.SqlClient` (JIT) | 471.65 | 223.44 | 253.10 | `216.75–471.65` | 168.40 | 43.40 | 1.33x / 1.29x | -7.9% |
| Official `7.1.2` (JIT) | 609.76 | 296.27 | 329.49 | `276.87–609.76` | 228.45 | 47.11 | Baseline (`1.00x`) | Baseline |

### 3.3 十二大微基準吞吐與配置對比（6 輪交錯 Latin-Square 中位數與 `GC.GetTotalAllocatedBytes`）

> 註：`B8` 將 `SQLJSON` 以原始 UTF-8 `byte[]` 存入 `SqlBuffer`，既有 `GetSqlJson(0).Value` 呼叫於讀取字串時按需解碼；零拷貝 API `TryGetJsonUtf8Span` + `TryCopyVector<float>` 表現請見第 5 節 **`W8`**。

| ID | 工作負載 | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off 加速比 | AOT-Nat 吞吐量 | Official 吞吐量 | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **10.34** | `9.31–12.16` | 42.54 | 69.02 | `67.67–76.98` | **6.67x** | **1,934,034 ops/s** | 289,801 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **37.86** | `25.59–46.84` | 37.87 | 66.26 | `51.65–75.19` | **1.75x** | **13,212 ops/s** | 7,562 ops/s | **325.7** | 349.5 | 2,192.8 | **-85.1%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **16.96** | `16.05–31.69` | 27.12 | 37.58 | `34.77–40.68` | **2.22x** | **29,506 q/s** | 13,313 q/s | **237.8** | 238.1 | 1,589.0 | **-85.0%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k 列) | **30.27** | `29.82–38.98` | 74.89 | 116.66 | `102.23–143.49` | **3.85x** | **3,303,834 rows/s** | 857,521 rows/s | **8,260.3** | **8,254.7** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **5.34** | `4.87–6.87` | 9.32 | 13.32 | `10.89–14.96` | **2.50x** | **187,415 cmds/s** | 75,121 cmds/s | **353.1** | 353.5 | 1,756.0 | **-79.9%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k 列 (`DbDataReader`) | **34.65** | `33.48–35.59` | 35.43 | 61.55 | `54.61–69.89` | **1.78x** | **577,239 rows/s** | 324,954 rows/s | **26.2** | **21.0** | 14,420.7 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k 列 (`[SqlRowSource]` vs `DataTable`) | **33.77** | `33.50–34.37` | 34.74 | 49.18 | `45.51–56.48` | **1.46x** | **592,246 rows/s** | 407,308 rows/s | **26.3** | **21.1** | 16,406.4 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k 列) | **17.22** | `16.59–17.58` | 21.18 | 21.82 | `20.90–23.29` | **1.27x** | **580,719 rows/s** | 458,428 rows/s | **34.5** | 35.1 | 885.3 | **-96.1%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **15.50** | `8.36–19.35` | 15.14 | 31.34 | `14.15–36.19` | **2.02x** | **12,906 q/s** | 6,404 q/s | **115.6** | 115.8 | 604.6 | **-80.9%** | `[MATCH]` |
| **B9** | SourceGen UDT 序列化往返 (100,000x) | **6.78** | `6.63–8.01` | 16.62 | N/A | N/A | N/A | **14,738,939 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, 匿名參數 vs 手寫 ADO.NET) | **23.03** | `16.74–34.94` | 24.63 | 38.98 | `27.93–48.07` | **1.69x** | **21,722 q/s** | 12,841 q/s | **179.2** | 179.4 | 1,757.3 | **-89.8%** | `[MATCH]` |
| **B10b** | ORM Stream (100k 列 POCO 映射 vs 手寫 ADO.NET) | **31.00** | `29.00–33.68` | 35.15 | 72.91 | `65.74–112.92` | **2.35x** | **3,227,047 rows/s** | 1,378,253 rows/s | **14,459.0** | **14,459.2** | 21,093.3 | **-31.5%** | `[MATCH]` |

### 3.4 B1–B10b 峰值記憶體摘要（Peak Working Set，6 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.84** | `44.78–44.88` | **-57.6%** |
| `Morion.SqlClient` (JIT) | 77.62 | `74.63–80.47` | -26.5% |
| Official `7.1.2` (JIT) | 105.65 | `104.92–105.75` | Baseline |

---

## 4. 50,000 × 256×256 Mono8 灰階小圖壓測數據 (`M1`–`M3`)

> 原始紀錄檔：[`logs/mono8-50k-latest.log`](../logs/mono8-50k-latest.log)。
> 測試細節與去偏差設計：
> - 資料庫與緩衝控制：`SQL Server 2022 Express` (`np:\\.\pipe\sql\query`)，`SIMPLE` 復原模式並預先擴充至 `4,096 MB` 資料檔 / `512 MB` 日誌檔、`Packet Size = 32767`、`BatchSize = 2000`、`SqlBulkCopyOptions.TableLock`。
> - 開跑前執行 **5,000 張 Warmup**，並於每輪切換目標間執行 `DROP TABLE` + `CHECKPOINT` + 2 秒背景寫回靜置；共計 **3 輪 × 3 目標 = 9 輪獨立執行**（累計寫入 450,000 張 + 全量讀取校驗 450,000 張 + 隨機點讀 18,000 張，全部 Checksum 100% `[MATCH]`）。
> - `Morion.SqlClient` 採 `[SqlRowSource]` 惰性串流產出 `Mono8TileRow`（寫入複用單一 `64 KiB` 緩衝區）；讀取全程使用 `CommandBehavior.SequentialAccess` + `GetBytes`，逐張核對 `TileId`、`256x256`、`65,536` bytes 長度與 64-bit 像素雜湊。

### 4.1 3 輪中位數、穩定區間、吞吐量、單張平均耗時與託管配置

| ID | 操作項目 | AOT-Nat Median (s) | AOT-Nat Min–Max (s) | AOT-JIT Median (s) | AOT-JIT Min–Max (s) | Official Median (s) | Official Min–Max (s) | AOT-Nat 吞吐 (`img/s` / `MiB/s`) | AOT-JIT 吞吐 (`img/s` / `MiB/s`) | Official 吞吐 (`img/s` / `MiB/s`) | 單張耗時 `ms/張` (Nat / JIT / Off) | Nat vs Off 加速比 | Nat / JIT 配置 (MB) | Official 配置 (MB) | Nat vs Off 配置 | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **3.76** | `3.72–4.09` | **3.92** | `3.73–3.94` | 3.88 | `3.66–4.16` | **13,281** / **830.1** | **12,758** / **797.4** | 12,881 / 805.1 | `0.075 / 0.078 / 0.078` | **1.03x** | **0.3 / 0.3** | 142.0 | **-99.8%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **30.80** | `24.37–31.39` | 25.48 | `23.62–26.88` | 26.09 | `22.33–27.48` | **1,623** / **101.5** | 1,963 / 122.7 | 1,917 / 119.8 | `0.616 / 0.510 / 0.522` | **0.85x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.26** | `1.26–1.30` | 1.26 | `1.23–1.27` | 1.24 | `1.22–1.25` | **1,585** / **99.1** | 1,587 / 99.2 | 1,609 / 100.6 | `0.631 / 0.630 / 0.621` | **0.99x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 張 Mono8 峰值記憶體摘要（Peak Working Set，3 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **24.11** | `24.07–24.15` | **-77.1%** |
| `Morion.SqlClient` (JIT) | 54.06 | `53.25–54.35` | -48.7% |
| Official `7.1.2` (JIT) | 105.46 | `104.98–105.84` | Baseline |

### 4.3 3 輪 Latin-Square 交錯順序原始耗時紀錄（秒：`Nat / JIT / Off`）

| 輪次 | 執行順序 | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `3.72 / 3.92 / 3.88` | `24.37 / 26.88 / 22.33` | `1.26 / 1.23 / 1.24` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.09 / 3.73 / 4.16` | `31.39 / 25.48 / 27.48` | `1.30 / 1.27 / 1.25` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `3.76 / 3.94 / 3.66` | `30.80 / 23.62 / 26.09` | `1.26 / 1.26 / 1.22` |

---

## 5. 真實使用情境基準數據 (`W1a`–`W9`)

> 原始紀錄檔：[`logs/realworld-latest.log`](../logs/realworld-latest.log)。
> 測試協議：3×3 Latin-Square（3 輪 × 3 目標 = 9 次獨立執行），`SIMPLE` 預擴充資料庫（`128 MB` 資料 / `64 MB` 日誌），量測視窗內**零強制 GC**，全部 10 項真實工作負載跨 9 輪 Checksum **100% `[MATCH]`**。

### 5.1 吞吐量與尾端延遲（3 輪中位數：`Total ms`、吞吐、`P50 / P95 / P99 / P99.9 µs`）

| ID | 實戰工作負載 | 目標 | Total (ms) | 吞吐量 | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.07** | **196,676 ops/s** | **142** | **249** | **296** | **329** | **2.04x** | `[MATCH]` |
| | | AotJit | 5.35 | 149,670 ops/s | 166 | 425 | 645 | 687 | 1.55x | `[MATCH]` |
| | | OfficialJit | 8.30 | 96,393 ops/s | 285 | 633 | 952 | 1,358 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, 冷池突發) | **NativeAOT** | **20.41** | **78,405 ops/s** | 480 | 3,181 | **4,715** | **6,460** | **1.85x** | `[MATCH]` |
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
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **NativeAOT** | **17.57** | **1,138 scan/s** | **824** | **1,168** | **1,249** | **1,268** | **3.26x** | `[MATCH]` |
| | | AotJit | 45.94 | 435 scan/s | 2,270 | 2,642 | 2,650 | 2,652 | 1.25x | `[MATCH]` |
| | | OfficialJit | 57.23 | 349 scan/s | 2,657 | 3,907 | 4,089 | 4,130 | Base | `[MATCH]` |

### 5.2 託管配置、GC 暫停與執行緒池遙測（3 輪中位數，視窗內零強制 GC）

> 全數 10 項實戰工作負載於三目標之穩態視窗內 `Gen0 / Gen1 / Gen2` 均為 **`0 / 0 / 0`**、`GC Pause` 均為 **`0.000 ms`**。

| ID | 實戰工作負載 | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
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
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **6.1** | 6.4 | 1,257.0 | **-99.5%** | **`15 / 17 / 17`** | **`51.00 / 78.89 / 110.93`** |

### 5.3 擴展性與工程權衡分析

- **併發與鎖競爭擴展**：將全專案內部鎖全面遷移至 .NET 10 `System.Threading.Lock` 並將 SNI 診斷作用域升級為 `readonly ref struct` 後，MARS（`W7`）由先前 `0.97x / 0.93x` 反超 Official `7.1.2` 達 **`1.10x / 1.11x`**；TCP+TLS（`W2`）JIT 吞吐提升 `+52.1%`（NativeAOT 達 **`2.89x`**），`W1a`／`W3` 之 P99.9 尾端延遲收斂至 **`329 µs`**／**`1,851 µs`**。
- **資料規模與配置效率**：為 `QueryAggregateAsync` 啟用 SourceGen 編譯期攔截與單狀態機融合 `AggregateRowSink` 後，`W9`（100,000 列掃描聚合）總配置近乎砍半（`11.4 KB → 6.1 KB`，約 `0.06 B/row`，相對 Official **`-99.5%`**），NativeAOT 維持 `3.26x` 領先。
- **伺服器雜訊與體積權衡**：`B8`／`W8`（LocalDB IPC）與 `W6`（SQL 查詢計畫編譯）受伺服器端變異主導；新增零配置 `Span`/`Memory`/`ValueTask` 公開多載與 `SqlVector<Half>` SIMD 展寬僅使 `Morion.SqlClient.dll` 增加 `+43 KB`（NativeAOT `.exe` 增加 `+0.03 MB`／`+0.2%`），Peak Working Set 仍低於 Official **`-57.6%`**。

---

## 6. 功能驗證套件與測試明細

| 驗證套件 | 涵蓋範圍與分項細目 | 通過數據 | 程式進入點 |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | 以 `PublishAot=true` + `TrimMode=full` 編譯為單一原生執行檔（`win-x64` `.exe` `14.05 MB` 與 `linux-x64` ELF `15,395,864` bytes / `14.68 MiB` 皆 0 IL 警告、`0` 個原生 SNI `.so`；`Bench.Aot` Linux ELF `15,579,768` bytes / `14.86 MiB`）執行 16 項實機情境：NP+SSPI+TLS、`SniTcpHandle` 橋接、SQL 2025 LocalDB、連線池並發、CRUD+`PrepareAsync`+預存程序、多結果集 `SqlBatch`、本地 `SqlTransaction`+Savepoint、MARS、`[SqlRowSource]` `SqlBulkCopy`、TVP (`SqlDataRecord` & `DbDataReader`)、`SqlXml`、SQL 2025 `JSON`+`VECTOR`、`[SqlUdt]`/`Format.Native`、Serilog 4.3.0 日誌（Windows **3,841** 筆、Linux NativeAOT **3,451** 筆驅動事件）與兩項 Micro-ORM Interceptor + 2025 整合場景 | Windows NativeAOT：**16 / 16 通過** (`Exit 0`)<br>Linux `linux-x64` NativeAOT ELF：**16 / 16 通過** (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | 完整 MSTest 單元、Roslyn `CSharpGeneratorDriver` 與實機整合測試（全數採嚴格單一 AAA）：<br>• **ORM 材質化、參數與 SourceGen**：建構子／欄位／Tuple／Enum 轉換、動態參數、`[SqlParam]`、`IN @Ids`、TVP、輸出回寫、`SqlGridReader`、`SqlRowMapperRegistry`、`QueryUnbufferedAsync`、`MSQL003`–`006` 診斷與 `SourceGeneratorIncrementalCacheTests` (16，驗證 5 大產生器 `IncrementalStepRunReason.Cached` 快取命中)<br>• **池化、零配置與架構規範**：`OrmCommandPoolingTests` (14)、`OrmFastPathAndUnbufferedTests` (11)、`ZeroGcDriverAndPoolTests` (12)、`ZeroGcOrmAndUdtTests` (11)、`LowLatencyEngineTests` (14)、`BulkCopyUdtTcpJsonTests` (18)、`OrmFastPathRegressionTests` (7)、`ZeroAllocSql2025AndInTests` (9)、`ArchitectureComplianceAndZeroAllocTests` (25：`SqlVector<Half>` 65,536 組合 SIMD 位元級等價、`SqlUdtRegistry` `Span` 0 B 查詢、`SqlUdtReusableCodecs` 64 KB 上限、`SqlRowMapperRegistry` O(1) 快取 0 B、`SqlDynamicParameters` 容量／`Clear()`、`QueryInto(Span/Memory)`)<br>• **融合非同步 OUTPUT、復原與重入**：`FusedAsyncOutputAndRecoveryTests` (11：SQL Server 實機已開啟連線融合非同步 `QueryAsync`/`QueryFirstOrDefaultAsync`/`QueryIntoAsync`/`QueryEachAsync`/`QueryAggregateAsync` `OUTPUT`+`ReturnValue` 回讀、`QueryInto`/`QueryIntoAsync` 緩衝溢位後同連線復原、串流中途取消復原)、`UdtReentrancyAndDynamicParamsTests` (17：巢狀重入 `IBinarySerialize` 編解碼器＋0 B `GetSizeInBytes`、方括號 `[Db].[dbo].[Type]` 0 B 查表、純輸入 `SqlDynamicParameters` 併發安全、異常安全與 `null` `NVarChar`/`VarChar`/`VarBinary` 4000/8000 定長)<br>• **TLS 加密資訊與協定安全**：`ConnectionEncryptionInfoTests` (27，含模擬 Android `JavaProxy` 未驗證 `SslStream` 回歸)、`UpstreamSecurityAndProtocolTests` (10)<br>• **跨平台與 Always Encrypted**：`CrossPlatformAndAlwaysEncryptedTests` (19，涵蓋 `SqlConnectionStringBuilder`／`SqlConnection` 拒絕 Always Encrypted 關鍵字、TLS 正常路徑、`UserAgent`、`DbConnectionPoolIdentity`、`TdsParserStaticMethods`、`ADP.LocalMachineRegistryValue`、`LocalDB` 跨平台契約、已關閉 TCP 埠例外與 `OrmTestFixture.ResolveServerTarget` 分支覆蓋)<br>• **傳輸層實機測試**：`OverlappedPipeTransportTests` (5，Win32 Event `SyncIo` / 多槽並行寫入 / POH 與 TCP+TLS 分框橋接多封包及 BulkCopy)<br>• **高並發壓測**：`PoolConcurrencyStressTests` (9)、`TransactionConcurrencyTests` (5)、`MarsStressTests` (9) | Windows：**498 / 498 通過**（0 失敗, 0 略過）<br>Linux `linux-x64` 實機：**427 通過 / 1 略過**（前次基準驗證；`NonTlsLocalDbConnectionString` 於 TCP+TLS 下觸發閘門）<br>Linux `linux-x64`（前次非連線回歸）：**289 通過 / 140 略過** | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | 使用 `extern alias` 在同一個處理程序內與 Official `Microsoft.Data.SqlClient 7.1.2` 執行雙盲行為比對（連線、連線字串解析 19 項含邊界與引號跳脫、純量、Reader、Batch、BulkCopy、TVP、交易、MARS 與例外一致） | Windows：**19 / 19 通過**（0 失敗）<br>Linux `linux-x64` 實機：**19 / 19 通過**（0 失敗）<br>Linux `linux-x64`（`MORION_TEST_SKIP_LIVE=1`）：**11 通過 / 8 略過** | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12 套件即時雙驅動比對展示：<br>01 Transport/Builder Parity (10 checks)、02 全純量型別與欄位中繼資料 (36 checks)、03 `PrepareAsync`/預存程序 (4 checks)、04 `SqlTransaction` (2 checks)、05 `SqlBatch` (3 checks)、06 MARS (1 check)、07 Connection Pooling (1 check)、08 `SqlBulkCopy` 2,000 列 (5 checks)、09 TVP (6 checks)、10 `SqlXml` (2 checks)、11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks)、12 SourceGen UDT/`InfoMessage`/Serilog（Windows **5,010** 筆、Linux **4,539** 筆事件）(9 checks) | **12 / 12 套件**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`**（Windows 與 Linux `linux-x64` 雙平台） | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | 獨立 `net10.0-android` 驗證 APK（`RunAOTCompilation=true`、`TrimMode=full`、`0` 警告、`0` 個原生 SNI `.so`）：`android-x64`（`7,472,883` bytes / `7.13 MiB`）與 `android-arm64`（`7,198,631` bytes / `6.86 MiB`，`libaot-Morion.SqlClient.dll.so` = `385,072` bytes）。已於 KVM Android 16（API 36）`x86_64` 模擬器實測 18 項情境：平台契約與 Always Encrypted 拒絕、直連 TCP、Android `SslStream.JavaProxy` TLS（`Tls12`、`Cipher=49200`）、未信任憑證拒絕、SQL 2025 LocalDB、連線池、CRUD/`PrepareAsync`/預存程序、`SqlBatch`、`SqlTransaction`、MARS、`SqlBulkCopy`、TVP、`SqlXml`、SQL 2025 `JSON`/`VECTOR`、UDT、Serilog（**3,565** 筆驅動事件）與 Micro-ORM Interceptors | **18 / 18 通過** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
