# Morion.SqlClient (`1.0.2`) 基準測試與驗證明細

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

# 3. 執行 Micro-ORM 單元、Roslyn SourceGen 與 SQL Server 實機整合測試 (1,080 項)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release

# 4. 執行與官方 Microsoft.Data.SqlClient 7.1.2 雙盲對照之 MSTest 測試 (29 項)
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
| 發佈 / 輸出大小 | 單一 `.exe` **14.46 MB** (`15,158,272` bytes，含完整 `.NET` Runtime；含符號共 4 檔 / `63.44 MB`；`AotSmoke.exe` = `14.50 MB` / `15,204,352` bytes) | `Morion.SqlClient.dll` **1,720.00 KB**（`1,761,280` bytes；`SourceGen.dll` `344.00 KB` / `352,256` bytes；應用輸出 **24** DLLs / **4.15 MB**） | 應用輸出 **46** DLLs 共 **9.74 MB**（含 `runtimes/`，未含 `.NET` Runtime） |
| 輸出檔案數 | **4** 檔 (`.exe` + 符號檔) | **24** 個 managed DLL | **46** 個 managed / `runtimes/` DLL |
| Forbidden / Native SNI DLL 數 | **0**（純 Managed SNI，無原生 DLL） | **0**（純 Managed SNI，無原生 DLL） | **3** 個 Native `SNI.dll` (`win-x64`/`x86`/`arm64`) + `Azure.*` / `Identity` 相依 |
| Trim / AOT 驗證與 IL 警告 | **0 警告**（`IsAotCompatible` + `TrimMode=full` + 全分析器 + `TreatWarningsAsErrors=true`） | **0 警告**（`IsAotCompatible` + 全分析器 + `TreatWarningsAsErrors=true`） | `PublishAot` 乾淨探測 `exit=0`，產生 **4** 個 `IL` Trim/AOT 警告 |

### 3.2 冷啟動對比（開啟連線 + `SELECT 1`，9 次交錯 Latin-Square 獨立 OS Process / 目標，共 27 次啟動）

| 目標對象 | First Launch (ms) | Median (ms) | Mean (ms) | Min–Max (ms) | In-Process Median (ms) | Working Set Median (MB) | 相對 Official 加速比 (Median / First) | 相對 Official 記憶體變化 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **82.82** | **68.06** | **71.70** | `64.08–82.82` | **41.05** | **22.41** | **4.09x / 7.80x** | **-52.6%** |
| `Morion.SqlClient` (JIT) | 531.96 | 226.44 | 259.03 | `216.20–531.96` | 165.63 | 43.95 | 1.23x / 1.21x | -6.9% |
| Official `7.1.2` (JIT) | 645.99 | 278.45 | 317.44 | `269.47–645.99` | 207.80 | 47.23 | Baseline (`1.00x`) | Baseline |

### 3.3 十二大微基準吞吐與配置對比（6 輪交錯 Latin-Square 中位數與 `GC.GetTotalAllocatedBytes`）

> 註：`B8` 將 `SQLJSON` 以原始 UTF-8 `byte[]` 存入 `SqlBuffer`，既有 `GetSqlJson(0).Value` 呼叫於讀取字串時按需解碼；零拷貝 API `TryGetJsonUtf8Span` + `TryCopyVector<float>` 表現請見第 5 節 **`W8`**。

| ID | 工作負載 | AOT-Nat Median (ms) | AOT-Nat Min–Max (ms) | AOT-JIT Median (ms) | Official Median (ms) | Official Min–Max (ms) | Nat vs Off 加速比 | AOT-Nat 吞吐量 | Official 吞吐量 | AOT-Nat Alloc (KB) | AOT-JIT Alloc (KB) | Official Alloc (KB) | Nat vs Off Alloc | Checksum |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **B1** | `ConnStrBuilder.Parse` (20,000x) | **9.68** | `9.15–13.69` | 43.65 | 68.60 | `64.46–75.14` | **7.08x** | **2,065,768 ops/s** | 291,650 ops/s | **5,625.4** | 5,625.4 | 80,937.9 | **-93.0%** | `[MATCH]` |
| **B2** | Pooled `Open` + `SELECT 1` (500x) | **42.12** | `36.55–47.94` | 46.14 | 64.57 | `48.34–82.98` | **1.53x** | **11,873 ops/s** | 7,744 ops/s | **325.7** | 349.5 | 2,192.8 | **-85.1%** | `[MATCH]` |
| **B3** | Parameterized PointLookup (500x) | **25.90** | `16.24–31.03` | 26.45 | 40.04 | `31.43–43.68` | **1.55x** | **19,372 q/s** | 12,488 q/s | **241.7** | 242.0 | 1,589.0 | **-84.8%** | `[MATCH]` |
| **B4** | `SqlDataReader` Stream (5k x 20 = 100k 列) | **33.00** | `32.72–37.77` | 89.36 | 132.15 | `78.68–147.48` | **4.00x** | **3,030,280 rows/s** | 757,466 rows/s | **8,257.7** | **8,254.0** | 14,843.0 | **-44.4%** | `[MATCH]` |
| **B5** | `SqlBatch` 10-Cmds (100x = 1,000 cmds) | **6.79** | `5.04–7.93` | 10.23 | 11.36 | `9.30–12.16` | **1.67x** | **147,616 cmds/s** | 88,043 cmds/s | **353.8** | 354.3 | 1,756.0 | **-79.9%** | `[MATCH]` |
| **B6a** | `SqlBulkCopy` 20k 列 (`DbDataReader`) | **34.52** | `33.91–34.80` | 35.60 | 62.75 | `56.41–66.01` | **1.82x** | **579,353 rows/s** | 318,834 rows/s | **26.9** | **21.9** | 14,419.2 | **-99.8%** | `[MATCH]` |
| **B6b** | `SqlBulkCopy` 20k 列 (`[SqlRowSource]` vs `DataTable`) | **34.28** | `33.58–39.76` | 35.12 | 47.40 | `45.73–48.18` | **1.38x** | **583,436 rows/s** | 421,955 rows/s | **27.0** | **21.7** | 16,425.0 | **-99.8%** | `[MATCH]` |
| **B7** | TVP `SqlDataRecord` (1k x 10 = 10k 列) | **17.02** | `16.58–19.40` | 21.95 | 21.92 | `21.32–22.67` | **1.29x** | **587,645 rows/s** | 456,257 rows/s | **36.2** | 36.6 | 885.3 | **-95.9%** | `[MATCH]` |
| **B8** | SQL 2025 `JSON` + `VECTOR(3)` (200x) | **19.82** | `18.53–21.94` | 28.96 | 32.39 | `31.09–36.90` | **1.63x** | **10,091 q/s** | 6,176 q/s | **117.1** | 117.4 | 604.6 | **-80.6%** | `[MATCH]` |
| **B9** | SourceGen UDT 序列化往返 (100,000x) | **7.12** | `7.09–9.18` | 18.78 | N/A | N/A | N/A | **14,038,511 ops/s** | N/A | **1.5** | 1.8 | N/A | N/A | `[MATCH]` |
| **B10a** | ORM PointLookup (500x, 匿名參數 vs 手寫 ADO.NET) | **19.16** | `15.98–33.27` | 23.84 | 40.79 | `29.98–47.88` | **2.13x** | **26,667 q/s** | 12,366 q/s | **198.7** | 198.9 | 1,757.3 | **-88.7%** | `[MATCH]` |
| **B10b** | ORM Stream (100k 列 POCO 映射 vs 手寫 ADO.NET) | **33.65** | `31.43–38.53` | 41.72 | 59.36 | `42.12–107.48` | **1.76x** | **2,974,607 rows/s** | 1,810,065 rows/s | **14,504.9** | **14,501.7** | 21,093.3 | **-31.2%** | `[MATCH]` |

### 3.4 B1–B10b 峰值記憶體摘要（Peak Working Set，6 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **44.94** | `44.89–44.96` | **-57.5%** |
| `Morion.SqlClient` (JIT) | 76.61 | `75.34–78.10` | -27.5% |
| Official `7.1.2` (JIT) | 105.67 | `104.87–106.20` | Baseline |

### 3.5 版本演進對照（Pass 5＋零配置 `DisposeAsync` vs 前次版本）

| 指標 | `v1.0.0` (`38fd0fb`) | 前版 (`2026-12-25 00:03`) | Pass 5 修復前 (`18:50`) | **Pass 5 最終 (`19:03`)** | 說明 |
| --- | ---: | ---: | ---: | ---: | :--- |
| `Morion.SqlClient.dll` | `1,628.50 KB` | `1,647.00 KB` | `1,716.50 KB` | **`1,720.00 KB`** | 較 `v1.0.0` 增加 `+91.5 KB`（Pass 1–5 安全修正＋`DisposeAsync` 快路徑） |
| `Bench.Aot.exe` (`win-x64`) | `14.23 MB` | `14.31 MB` | `14.45 MB` | **`14.46 MB`** | 較 `v1.0.0` 增加 `+0.22 MB`；0 IL 警告 |
| 冷啟動 Nat (vs Off) | `70.08 ms` (`4.23x`) | `66.15 ms` (`4.40x`) | `67.17 ms` (`4.19x`) | **`68.06 ms` (`4.09x`)** | 落於 Min–Max (`64.08–82.82 ms`) 誤差內，無顯著差異 |
| `B1` 連線字串解析 Nat | `10.34 ms` (`6.67x`) | `9.31 ms` (`7.35x`) | `9.41 ms` (`7.67x`) | **`9.68 ms` (`7.08x`)** | 配置相同 (`5,625.4 KB`) |
| `B3` 點查詢配置 | `237.8 KB` | `237.8 KB` | `284.7 KB` *(回歸)* | **`241.7 KB`** | 透過零配置 `DisposeAsync` 快路徑回收 `-43.0 KB` |
| `B8` JSON+VEC(3) 配置 | `115.6 KB` | `115.6 KB` | `134.3 KB` *(回歸)* | **`117.1 KB`** | 回收 `-17.2 KB` |
| `B10a` ORM 點查詢配置 | `179.2 KB` | `179.2 KB` | `241.7 KB` *(回歸)* | **`198.7 KB`** | 回收 `-43.0 KB`；耗時 `19.16 ms` (`2.13x`) |
| `W5` 主從查詢配置 | `275.0 KB` | `274.8 KB` | `293.8 KB` *(回歸)* | **`276.6 KB`** | 回收 `-17.2 KB` |
| `M3` Mono8 隨機讀配置 | `0.8 MB` | `0.8 MB` | `1.0 MB` *(回歸)* | **`0.8 MB`** | 完全恢復基準水位 |
| `W9` 100k 結構體聚合配置 | `6.1 KB` | `6.1 KB` | `13.2 KB` | **`11.9 KB`** | 較官方省 `-99.1%`（保留 `_fastReadPendingRowBuffer` 真非同步交接） |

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
| **M1** | `BulkWrite` 50,000x Mono8 (`3,125 MiB`) | **4.15** | `4.03–4.18` | **4.06** | `4.01–7.96` | 4.27 | `4.00–4.51` | **12,056** / **753.5** | **12,318** / **769.9** | 11,696 / 731.0 | `0.083 / 0.081 / 0.085` | **1.03x** | **0.4 / 1.5** | 139.7 | **-99.7%** | `[MATCH]` |
| **M2** | `SeqRead + HashVerify` 50,000x Mono8 (`3,125 MiB`) | **30.02** | `23.61–31.43` | 28.12 | `25.36–28.20` | 27.72 | `21.71–29.47` | **1,666** / **104.1** | 1,778 / 111.1 | 1,804 / 112.7 | `0.600 / 0.562 / 0.554` | **0.92x** | **0.0 / 0.0** | 6.1 | **-100.0%** | `[MATCH]` |
| **M3** | `RandomPointRead` 2,000x Mono8 (`125 MiB`) | **1.23** | `1.19–1.29` | 1.31 | `1.24–1.31` | 1.25 | `1.23–1.83` | **1,624** / **101.5** | 1,530 / 95.6 | 1,594 / 99.6 | `0.616 / 0.653 / 0.627` | **1.02x** | **0.8 / 0.8** | 4.3 | **-81.4%** | `[MATCH]` |

### 4.2 50,000 張 Mono8 峰值記憶體摘要（Peak Working Set，3 輪統計）

| 目標對象 | Peak Working Set Median (MB) | Peak Working Set Min–Max (MB) | 相對 Official `7.1.2` 差異 |
| --- | ---: | ---: | ---: |
| **`Morion.SqlClient` (NativeAOT)** | **25.13** | `24.68–25.17` | **-76.5%** |
| `Morion.SqlClient` (JIT) | 56.05 | `55.86–56.07` | -47.5% |
| Official `7.1.2` (JIT) | 106.79 | `106.74–106.86` | Baseline |

### 4.3 3 輪 Latin-Square 交錯順序原始耗時紀錄（秒：`Nat / JIT / Off`）

| 輪次 | 執行順序 | `M1 BulkWrite (s)` | `M2 SeqRead+HashVerify (s)` | `M3 RandomPointRead (s)` |
| --- | --- | ---: | ---: | ---: |
| **R1** | `NativeAOT -> AotJit -> OfficialJit` | `4.03 / 7.96 / 4.00` | `31.43 / 28.20 / 27.72` | `1.29 / 1.31 / 1.83` |
| **R2** | `OfficialJit -> NativeAOT -> AotJit` | `4.18 / 4.06 / 4.51` | `23.61 / 25.36 / 29.47` | `1.19 / 1.31 / 1.23` |
| **R3** | `AotJit -> OfficialJit -> NativeAOT` | `4.15 / 4.01 / 4.27` | `30.02 / 28.12 / 21.71` | `1.23 / 1.24 / 1.25` |

---

## 5. 真實使用情境基準數據 (`W1a`–`W9`)

> 原始紀錄檔：[`logs/realworld-latest.log`](../logs/realworld-latest.log)。
> 測試協議：3×3 Latin-Square（3 輪 × 3 目標 = 9 次獨立執行），`SIMPLE` 預擴充資料庫（`128 MB` 資料 / `64 MB` 日誌），量測視窗內**零強制 GC**，全部 10 項真實工作負載跨 9 輪 Checksum **100% `[MATCH]`**。

### 5.1 吞吐量與尾端延遲（3 輪中位數：`Total ms`、吞吐、`P50 / P95 / P99 / P99.9 µs`）

| ID | 實戰工作負載 | 目標 | Total (ms) | 吞吐量 | P50 (µs) | P95 (µs) | P99 (µs) | P99.9 (µs) | vs Off | Checksum |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **W1a** | Pool Saturation (`32×25`, `Max=16`) | **NativeAOT** | **4.66** | **171,777 ops/s** | **160** | **272** | **319** | **389** | **2.21x** | `[MATCH]` |
| | | AotJit | 5.15 | 155,228 ops/s | 169 | 340 | 436 | 544 | 1.99x | `[MATCH]` |
| | | OfficialJit | 10.27 | 77,906 ops/s | 288 | 601 | 892 | 1,602 | Base | `[MATCH]` |
| **W1b** | Pool Burst (`64×25`, `Max=64`, 冷池突發) | **NativeAOT** | **21.85** | **73,216 ops/s** | 594 | 3,218 | **5,150** | **6,861** | **1.76x** | `[MATCH]` |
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
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **NativeAOT** | **19.15** | **1,044 scan/s** | **947** | **1,209** | **1,356** | **1,428** | **3.23x** | `[MATCH]` |
| | | AotJit | 47.88 | 418 scan/s | 2,281 | 2,857 | 2,879 | 2,884 | 1.29x | `[MATCH]` |
| | | OfficialJit | 61.79 | 324 scan/s | 3,013 | 3,717 | 3,949 | 4,001 | Base | `[MATCH]` |

### 5.2 託管配置、GC 暫停與執行緒池遙測（3 輪中位數，視窗內零強制 GC）

> 全數 10 項實戰工作負載於三目標之穩態視窗內 `Gen0 / Gen1 / Gen2` 均為 **`0 / 0 / 0`**、`GC Pause` 均為 **`0.000 ms`**。

| ID | 實戰工作負載 | Nat Alloc (KB) | JIT Alloc (KB) | Off Alloc (KB) | Nat vs Off Alloc | Peak TP Threads (Nat / JIT / Off) | Peak WS MB (Nat / JIT / Off) |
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
| **W9** | `readonly record struct` 100k 聚合 (`20x`) | **11.9** | **7.1** | 1,257.0 | **-99.1%** | **`15 / 17 / 17`** | **`52.28 / 80.66 / 111.15`** |

### 5.3 擴展性與工程權衡分析

- **併發與鎖競爭擴展**：將內部鎖遷移至 .NET 10 `System.Threading.Lock`、將 SNI 診斷作用域升級為 `readonly ref struct` 並導入零配置緩衝 `SqlDataReader.DisposeAsync` 快路徑後，`W1a`／`W1b`／`W2`／`W3` NativeAOT 維持領先 Official `7.1.2` 達 **`2.21x`／`1.76x`／`2.52x`／`2.17x`**，P99 尾端延遲縮減 **`2.80x`–`12.30x`**。
- **資料規模與配置效率**：100,000 列結構體聚合（`W9`）配置僅 **`11.9 KB`**（NativeAOT）／**`7.1 KB`**（JIT）（約 `0.06–0.12 B/row`，相對官方 **`-99.1%`／`-99.4%`**），NativeAOT 仍保持 **`3.23x`** 領先。
- **零配置 `DisposeAsync` 回歸修復**：將 `DisposeAsync` 拆出至 `SqlDataReader.DisposeAsync.cs`，先同步排空已緩衝之尾端 `DONE` token 再決定是否配置 `TaskCompletionSource`，並縮減 Fused `NoCancel` 狀態機，成功回收 `B3` `-43.0 KB`、`B8` `-17.2 KB`、`B10a` `-43.0 KB`、`W5` `-17.2 KB` 與 `M3` `-0.2 MB`（已由 `Given_SingleRowWithBufferedDone_When_ReaderDisposeAsyncCalled_Then_CompletesSyncWithZeroAlloc` 斷言 `0 B` 驗證）。
- **伺服器雜訊與體積權衡**：`B8`／`W8`（LocalDB IPC）、`W6`（SQL 查詢計畫編譯）與 `W7`（跨輪 `0.96x`–`1.10x`）受伺服器排程波動影響；Pass 1–5 正確性修正與 `_fastReadPendingRowBuffer` 真非同步交接使 `Morion.SqlClient.dll` 較 `v1.0.0` 增加 `+91.5 KB`（NativeAOT `.exe` 增加 `+0.22 MB`），Peak Working Set 仍低於 Official **`-57.5%`**（`44.94 MB` vs `105.67 MB`）。

---

## 6. 功能驗證套件與測試明細

| 驗證套件 | 涵蓋範圍與分項細目 | 通過數據 | 程式進入點 |
| --- | --- | --- | --- |
| **`Morion.SqlClient.AotSmoke`** | 以 `PublishAot=true` + `TrimMode=full` 編譯為單一原生執行檔（`win-x64` `.exe` `14.50 MB` 與 `linux-x64` ELF `15,395,864` bytes / `14.68 MiB` 皆 0 IL 警告、`0` 個原生 SNI `.so`；`Bench.Aot` Linux ELF `15,579,768` bytes / `14.86 MiB`）執行 16 項實機情境：NP+SSPI+TLS、`SniTcpHandle` 橋接、SQL 2025 LocalDB、連線池並發、CRUD+`PrepareAsync`+預存程序、多結果集 `SqlBatch`、本地 `SqlTransaction`+Savepoint、MARS、`[SqlRowSource]` `SqlBulkCopy`、TVP (`SqlDataRecord` & `DbDataReader`)、`SqlXml`、SQL 2025 `JSON`+`VECTOR`、`[SqlUdt]`/`Format.Native`、Serilog 4.3.0 日誌（Windows **3,833** 筆驅動事件、Linux NativeAOT **3,451** 筆驅動事件）與兩項 Micro-ORM Interceptor + 2025 整合場景 | Windows NativeAOT：**16 / 16 通過** (`Exit 0`)<br>Linux `linux-x64` NativeAOT ELF：**16 / 16 通過** (`Exit 0`, `978 ms`) | [`samples/Morion.SqlClient.AotSmoke/Program.cs`](../samples/Morion.SqlClient.AotSmoke/Program.cs) |
| **`Morion.SqlClient.OrmTests`** | 完整 MSTest 單元、Roslyn `CSharpGeneratorDriver` 與實機整合測試（全數採嚴格單一 AAA）：<br>• **ORM 材質化、參數與 SourceGen**：建構子／欄位／Tuple／Enum 轉換、動態參數、`[SqlParam]`、`IN @Ids`、TVP、輸出回寫、`SqlGridReader`、`SqlRowMapperRegistry`、`QueryUnbufferedAsync`、`MSQL003`–`006` 診斷與 `SourceGeneratorIncrementalCacheTests` (16，驗證 5 大產生器 `IncrementalStepRunReason.Cached` 快取命中)<br>• **池化、零配置與架構規範**：`OrmCommandPoolingTests` (14)、`OrmFastPathAndUnbufferedTests` (11)、`ZeroGcDriverAndPoolTests` (12)、`ZeroGcOrmAndUdtTests` (11)、`LowLatencyEngineTests` (14)、`BulkCopyUdtTcpJsonTests` (18)、`OrmFastPathRegressionTests` (7)、`ZeroAllocSql2025AndInTests` (9)、`ArchitectureComplianceAndZeroAllocTests` (25：`SqlVector<Half>` 65,536 組合 SIMD 位元級等價、`SqlUdtRegistry` `Span` 0 B 查詢、`SqlUdtReusableCodecs` 64 KB 上限、`SqlRowMapperRegistry` O(1) 快取 0 B、`SqlDynamicParameters` 容量／`Clear()`、`QueryInto(Span/Memory)`)<br>• **融合非同步 OUTPUT、復原與重入**：`FusedAsyncOutputAndRecoveryTests` (11：SQL Server 實機已開啟連線融合非同步 `QueryAsync`/`QueryFirstOrDefaultAsync`/`QueryIntoAsync`/`QueryEachAsync`/`QueryAggregateAsync` `OUTPUT`+`ReturnValue` 回讀、`QueryInto`/`QueryIntoAsync` 緩衝溢位後同連線復原、串流中途取消復原)、`UdtReentrancyAndDynamicParamsTests` (17：巢狀重入 `IBinarySerialize` 編解碼器＋0 B `GetSizeInBytes`、方括號 `[Db].[dbo].[Type]` 0 B 查表、純輸入 `SqlDynamicParameters` 併發安全、異常安全與 `null` `NVarChar`/`VarChar`/`VarBinary` 4000/8000 定長)<br>• **TLS 加密資訊與協定安全**：`ConnectionEncryptionInfoTests` (27，含模擬 Android `JavaProxy` 未驗證 `SslStream` 回歸)、`UpstreamSecurityAndProtocolTests` (10)<br>• **跨平台與 Always Encrypted**：`CrossPlatformAndAlwaysEncryptedTests` (19，涵蓋 `SqlConnectionStringBuilder`／`SqlConnection` 拒絕 Always Encrypted 關鍵字、TLS 正常路徑、`UserAgent`、`DbConnectionPoolIdentity`、`TdsParserStaticMethods`、`ADP.LocalMachineRegistryValue`、`LocalDB` 跨平台契約、已關閉 TCP 埠例外與 `OrmTestFixture.ResolveServerTarget` 分支覆蓋)<br>• **傳輸層實機測試**：`OverlappedPipeTransportTests` (5，Win32 Event `SyncIo` / 多槽並行寫入 / POH 與 TCP+TLS 分框橋接多封包及 BulkCopy)<br>• **高並發壓測**：`PoolConcurrencyStressTests` (9)、`TransactionConcurrencyTests` (5)、`MarsStressTests` (9) | Windows：**1,080 / 1,080 通過**（0 失敗, 0 略過；含零配置緩衝 `DisposeAsync` 快路徑與 Pass 1–5 回歸測試）<br>Linux `linux-x64` 實機：**427 通過 / 1 略過**（前次基準驗證；`NonTlsLocalDbConnectionString` 於 TCP+TLS 下觸發閘門）<br>Linux `linux-x64`（前次非連線回歸）：**289 通過 / 140 略過** | [`tests/Morion.SqlClient.OrmTests/`](../tests/Morion.SqlClient.OrmTests/OrmLiveQueryAndCrudTests.cs) |
| **`Morion.SqlClient.OracleTests`** | 使用 `extern alias` 在同一個處理程序內與 Official `Microsoft.Data.SqlClient 7.1.2` 執行雙盲行為比對（連線、連線字串解析 19 項含邊界與引號跳脫、純量、Reader、Batch、BulkCopy、TVP、交易、MARS 與例外一致） | Windows：**29 / 29 通過**（0 失敗）<br>Linux `linux-x64` 實機：**19 / 19 通過**（0 失敗）<br>Linux `linux-x64`（`MORION_TEST_SKIP_LIVE=1`）：**11 通過 / 8 略過** | [`tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs`](../tests/Morion.SqlClient.OracleTests/ScalarAndQueryOracleTests.cs) |
| **`Morion.SqlClient.FullFeatureDemo`** | 12 套件即時雙驅動比對展示：<br>01 Transport/Builder Parity (10 checks)、02 全純量型別與欄位中繼資料 (36 checks)、03 `PrepareAsync`/預存程序 (4 checks)、04 `SqlTransaction` (2 checks)、05 `SqlBatch` (3 checks)、06 MARS (1 check)、07 Connection Pooling (1 check)、08 `SqlBulkCopy` 2,000 列 (5 checks)、09 TVP (6 checks)、10 `SqlXml` (2 checks)、11 SQL 2025 `JSON`/`VECTOR`/`VECTOR_DISTANCE` (3 checks)、12 SourceGen UDT/`InfoMessage`/Serilog（Windows **5,010** 筆、Linux **4,539** 筆事件）(9 checks) | **12 / 12 套件**, **82 / 82 `[MATCH]`**, **0 `[DIFF]`**（Windows 與 Linux `linux-x64` 雙平台） | [`samples/Morion.SqlClient.FullFeatureDemo/Program.cs`](../samples/Morion.SqlClient.FullFeatureDemo/Program.cs) |
| **`Morion.SqlClient.AndroidSmoke`** | 獨立 `net10.0-android` 驗證 APK（`RunAOTCompilation=true`、`TrimMode=full`、`0` 警告、`0` 個原生 SNI `.so`）：`android-x64`（`7,472,883` bytes / `7.13 MiB`）與 `android-arm64`（`7,198,631` bytes / `6.86 MiB`，`libaot-Morion.SqlClient.dll.so` = `385,072` bytes）。已於 KVM Android 16（API 36）`x86_64` 模擬器實測 18 項情境：平台契約與 Always Encrypted 拒絕、直連 TCP、Android `SslStream.JavaProxy` TLS（`Tls12`、`Cipher=49200`）、未信任憑證拒絕、SQL 2025 LocalDB、連線池、CRUD/`PrepareAsync`/預存程序、`SqlBatch`、`SqlTransaction`、MARS、`SqlBulkCopy`、TVP、`SqlXml`、SQL 2025 `JSON`/`VECTOR`、UDT、Serilog（**3,565** 筆驅動事件）與 Micro-ORM Interceptors | **18 / 18 通過** (`Exit 0`, `5,016 ms`) | [`samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs`](../samples/Morion.SqlClient.AndroidSmoke/MainActivity.cs) |
