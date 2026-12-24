<p align="center">
  <img src="docs/assets/morion_sqlclient_banner.png" alt="Morion SqlClient 橫幅" width="100%" />
</p>

<p align="center">
  <a href="README.md">English</a> | <strong>繁體中文</strong> | <a href="docs/USAGE_GUIDE.zh-TW.md">安裝、差異與語法教學</a> | <a href="docs/BENCHMARKS_AND_TESTS.zh-TW.md">基準測試與驗證明細</a> | <a href="https://henry16574.github.io/MorionSqlClient/">互動式官方網站</a> | <a href="https://henry16574.github.io/MorionSqlClient/tutorials.html">語法與遷移教學</a> | <a href="https://henry16574.github.io/MorionSqlClient/benchmarks.html">互動式效能基準</a> | <a href="https://henry16574.github.io/MorionSqlClient/api.html">API 參考文件</a> | <a href="UPSTREAM_BASE.txt">上游基準紀錄</a>
</p>

<div align="center">
<table>
  <tr>
    <td><img alt="版本 1.0.0" src="https://img.shields.io/badge/version-1.0.0-06B6D4?style=flat-square" /></td>
    <td><img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" /></td>
    <td><img alt="NativeAOT 零警告" src="https://img.shields.io/badge/NativeAOT-零警告-2DD4BF?style=flat-square" /></td>
    <td><img alt="純託管 SNI 零原生庫" src="https://img.shields.io/badge/SNI-純託管%200%20原生庫-0EA5E9?style=flat-square" /></td>
    <td><a href="LICENSE"><img alt="MITNC-1.0 授權" src="https://img.shields.io/badge/license-MITNC--1.0-38BDF8?style=flat-square" /></a></td>
    <td><img alt="Gemini Neon" src="https://img.shields.io/badge/Built%20with-Gemini%20Neon-8E75B2?style=flat-square&logo=googlegemini&logoColor=white" /></td>
    <td><a href="https://ko-fi.com/morionl"><img alt="Support .Morion. ❤️" src="https://img.shields.io/badge/Support%20.Morion.%20%E2%9D%A4%EF%B8%8F-FF5E5B?style=flat-square&logo=ko-fi&logoColor=white" /></a></td>
  </tr>
</table>
</div>

# Morion SqlClient

**Morion SqlClient**（套件識別名 `Morion.SqlClient`）是基於 [`dotnet/SqlClient`](https://github.com/dotnet/SqlClient)（`release/8.0`）重構之**純託管 SNI、零動態反射、NativeAOT 零警告** .NET 10 ADO.NET SQL Server 驅動程式，內附 Roslyn 增量原始碼產生器（`Morion.SqlClient.SourceGen`）與零反射 Interceptor Micro-ORM，支援 SQL Server 2025 原生 `JSON` / `VECTOR`，並整合 `Microsoft.Extensions.Logging` 與 Serilog。

全專案維持 `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`、`<IsAotCompatible>true</IsAotCompatible>` 與完整 Trim／AOT／SingleFile 分析器（`TrimMode=full`），無任何原生 SNI DLL 相依，僅相依 `Microsoft.Extensions.Logging.Abstractions (10.0.0)`。

> [!NOTE]
> **已於 Windows（`win-x64`、`.NET 10.0.16`）對 SQL Server 2022 Express（Named Pipes 與 TCP+TLS）及 SQL Server 2025 LocalDB（`17.0.4025.3`）實測驗證。核心 ADO.NET 型別保留於 `Microsoft.Data.SqlClient`，Morion 擴充 API 置於 `Morion.SqlClient`。為達成零反射 NativeAOT，已刻意移除舊式 DTC（`EnlistTransaction`）、`DataTable` BulkCopy/TVP、`GetSchema` 與 Always Encrypted / Enclave。**

---

## NuGet 套件列表（`v1.0.0`）

正式發行套件統一採用 **`1.0.0`** 版本與 **MIT + NO CLAUDE 授權條款（`MITNC-1.0`）**。

| 套件名稱 | 目標框架 (TFM) | `unsafe` | DLL 大小 | 核心職責簡述 | 安裝指令 (`v1.0.0`) |
| :--- | :--- | :--- | ---: | :--- | :--- |
| **`Morion.SqlClient`** | `net10.0` | `true` | `1.59 MB` | 純託管 SNI ADO.NET SQL Server 驅動程式（`Microsoft.Data.SqlClient`）、內建零反射 Interceptor Micro-ORM（`Morion.SqlClient`）、SQL Server 2025 `JSON`/`VECTOR`（含 SIMD `SqlVector<Half>` 展寬）與 `buildTransitive/Morion.SqlClient.props`（自動配置 `InterceptorsNamespaces`）；僅相依 `Microsoft.Extensions.Logging.Abstractions` | `dotnet add package Morion.SqlClient --version 1.0.0` |
| **`Morion.SqlClient.SourceGen`** *（隨套件內附）* | `netstandard2.0` | `false` | `262 KB` | 編譯期 Roslyn 增量原始碼產生器（`[InterceptsLocation]` Micro-ORM 綁定與材質化、融合 `QueryInto`/`QueryAggregateAsync` 路徑、`[SqlRowSource]` 強型別讀取器、`[SqlUdt]` `[ModuleInitializer]` 註冊、`FrozenDictionary` 連線字串關鍵字與 `MSQL001`–`006` 診斷） | *（隨 `Morion.SqlClient` 內附）* |

> **Release DLL 與 NativeAOT 產物體積：** 核心 `Morion.SqlClient.dll` 僅 **1.59 MB**（`1,667,584 bytes`；`7` 個命名空間、`109` 個公開型別、`1,261` 個公開成員），**0 個原生 SNI 動態庫**；隨套件內附之編譯期分析器 `Morion.SqlClient.SourceGen.dll` 為 `262 KB`（`268,288 bytes`）。`win-x64` 獨立 NativeAOT 發佈（`TrimMode=full`）產出單一 **14.23 MB**（`14,925,824` bytes）`.exe`（`Bench.Aot`；`AotSmoke` 為 `14.05 MB`，已含完整 .NET 10 執行時期）。

---

## 系統架構與核心能力

- **原生相容命名空間分離（`Microsoft.Data.SqlClient` / `Morion.SqlClient`）**：核心 ADO.NET 型別（`SqlConnection`、`SqlCommand`、`SqlDataReader`、`SqlBulkCopy`、`SqlBatch`）保留 `Microsoft.Data.SqlClient` 命名空間；Morion 擴充 API（`[SqlMap]`、`[SqlRowSource]`、`[SqlUdt]`、`MorionSqlExtensions`、`SqlGridReader`、`SqlDynamicParameters`）統一置於 `Morion.SqlClient`。
- **純託管 SNI 與傳輸層熱路徑**：實作 Win32 OVERLAPPED Named Pipe（`Win32OverlappedPipeTransport`，含直接 Win32 事件 `SyncIo`、多槽並行寫入、POH 固定緩衝區與 MARS 零拷貝連續 `SMUX_DATA` 切片投遞）、`SocketDirectTransport`（可重用 SAEA 直連 TCP/TLS）與 `NativeLibrary` + `delegate* unmanaged[Cdecl]` LocalDB 整合。
- **高並發連線池、非同步建連、交易與 MARS**：全內部互斥鎖全面遷移至 .NET 10 `System.Threading.Lock` 並採用零配置 `readonly ref struct` SNI 作用域；具備使用者態快速連線池（並行突發建連、飽和 FIFO 隊頭窺視避免核心等待者饑餓、有界閒置工作執行緒滯留與直接非同步移交）、單一 TCS `SqlConnection.OpenAsync`、真正非同步 `SqlTransaction`（同步完成 `ValueTask` 零狀態機快徑）、黏性逾時計時器、`SqlBatch` 與擴大滑動接收視窗之 MARS 多工（`INITIAL_RECEIVE_WINDOW=16`、`ACK_THRESHOLD=8`）。
- **內建零反射 Interceptor Micro-ORM（`Morion.SqlClient`）**：編譯期透過 `[InterceptsLocation]` 自動將查詢重導至強型別綁定器與材質化器，並內建彈性指令／參數槽位池化（最高 256 參數＋展開 SQL 與同質索引參數清單快取供 `IN @Ids` 使用）、`SqlGridReader`、可預配容量與 `Clear()` 重用之併發安全 `SqlDynamicParameters`、無狀態機 `IAsyncEnumerable<T>` `QueryUnbufferedAsync`、零配置 `QueryInto(Span<T>)`／`QueryIntoAsync(Memory<T>)`（`ValueTask<int>`）／`QueryEachAsync`／融合 `QueryAggregateAsync`，以及 `[SqlMap]` / `SqlRowMapperRegistry` 開放泛型退回機制。
- **編譯期原始碼產生器（`Morion.SqlClient.SourceGen`）**：嚴格增量 Roslyn 產生器（`EquatableArray` 值模型、零 `ISymbol`/`SyntaxNode` 洩漏），自動產生 `[SqlRowSource]` 強型別 `DbDataReader`（供 `SqlBulkCopy` 與 TVP 使用）、零裝箱可重入 `[SqlUdt]` / `[SqlUserDefinedType]`（`Format.UserDefined` 與 `Format.Native`）`[ModuleInitializer]` 註冊與 `FrozenDictionary` `ReadOnlySpan<char>` 零配置查表（含方括號 `[Db].[dbo].[Type]`）、不可變 `FrozenDictionary` 連線字串關鍵字解析與 `MSQL001`–`006` 診斷規則。
- **SQL Server 2025 原生 `JSON` 與 `VECTOR` 零配置 API**：支援 `SqlJson`、`SqlVector<float>`、`SqlVector<Half>`（跨平台 `Vector256`/`Vector128` SIMD 位元級等價 Half-to-Single 展寬），並提供刮擦緩衝區零配置 API `TryGetJsonUtf8Span`、`GetJsonUtf8Memory` 與 `TryCopyVector<T>`。
- **原生 `ILogger` 與 Serilog 診斷**：透過 `MorionSqlClientLogging.LoggerFactory` 提供 `[LoggerMessage]` 結構化日誌，可直接對接 Serilog `4.3.0`（`SerilogLoggerFactory`），關閉時僅剩單一內聯布林判斷且零額外配置。

詳見[安裝、差異與語法教學](docs/USAGE_GUIDE.zh-TW.md)、[基準測試與驗證明細](docs/BENCHMARKS_AND_TESTS.zh-TW.md)，以及[互動式官方網站](https://henry16574.github.io/MorionSqlClient/)（[語法教學](https://henry16574.github.io/MorionSqlClient/tutorials.html) · [互動式基準](https://henry16574.github.io/MorionSqlClient/benchmarks.html) · [API 參考文件](https://henry16574.github.io/MorionSqlClient/api.html)）。

---

## 驗證狀態與已知限制

| 環境／驗證套件 | 狀態 |
| :--- | :--- |
| **Windows（`win-x64` Release 建置）** | 已驗證 — 全方案 8 個專案建置 0 警告（`IsAotCompatible=true`、Trim／AOT／SingleFile 分析器、`TreatWarningsAsErrors=true`）。 |
| **NativeAOT 實機煙霧（`Morion.SqlClient.AotSmoke`）** | 已驗證 — 以單一 `win-x64` `PublishAot=true` + `TrimMode=full` `.exe` 執行 `16 / 16` 通過（`14.05 MB`、`Exit 0`，`0` IL 警告，Serilog `4.3.0` 輸出 `3,841` 筆驅動事件）。 |
| **單元、SourceGen 與實機整合（`Morion.SqlClient.OrmTests`）** | 已驗證 — `498 / 498` 通過（`0` 失敗、`0` 跳過；涵蓋 ORM 材質化、Roslyn `CSharpGeneratorDriver` 與 5 大產生器增量快取、`MSQL003`–`006`、零 GC／池化與 `QueryInto(Span/Memory)` 熱路徑、融合非同步 `OUTPUT`/`ReturnValue` 回讀、溢位與中途取消復原、可重入 UDT 編解碼器與方括號查表、`SqlVector<Half>` 65,536 組合 SIMD 位元級等價、TLS 加密資訊、Always Encrypted 關鍵字拒絕、跨平台執行期檢查、傳輸層與高並發壓測）。 |
| **雙盲對照測試（`Morion.SqlClient.OracleTests`）** | 已驗證 — `19 / 19` 通過（`0` 失敗；同處理程序內以 `extern alias` 與官方 `Microsoft.Data.SqlClient 7.1.2` 雙盲比對）。 |
| **雙驅動端對端展示（`Morion.SqlClient.FullFeatureDemo`）** | 已驗證 — `12 / 12` 套件、`82 / 82` `[MATCH]`、`0` `[DIFF]`（Serilog 輸出 `5,010` 筆事件）。 |
| **Linux（`linux-x64`、WSL Ubuntu 24.04、`.NET 10.0.405`、OpenSSL 3.0.13、`clang` 18.1.3）** | 已完成完整 NativeAOT 與 SQL Server 2022 Express／2025 LocalDB（`17.0.4025.3`）TCP+TLS 橋接實機驗證 — 全方案 8 專案建置 `0` 警告；**NativeAOT ELF 發佈（`PublishAot=true`、`TrimMode=full`）`0` IL 警告**：`AotSmoke`（`15,395,864` bytes / `14.68 MiB`、`0` 個原生 SNI `.so`、實機執行 `16 / 16` 通過 / `978 ms`、Serilog `3,451` 筆驅動事件）與 `Bench.Aot`（`15,579,768` bytes / `14.86 MiB`）；`OrmTests`：`427` 通過、`1` 略過（`NonTlsLocalDbConnectionString` 因 TCP 協商 TLS 而觸發閘門）、`0` 失敗（修正後非連線回歸：`289` 通過、`140` 略過、`0` 失敗，總計 `429`）；`OracleTests`：`19 / 19` 通過（非連線：`11` 通過、`8` 略過、`0` 失敗）；`FullFeatureDemo`（Linux JIT 對照官方 `7.1.2`）：`12 / 12` 套件、`82 / 82` `[MATCH]`、`0` `[DIFF]`（Serilog `4,539` 筆事件）。macOS 尚未驗證。 |
| **Android（`net10.0-android`、API 36、`android-x64` & `android-arm64`）** | 已透過 `./scripts/test-android.sh` 與 KVM Android 16（API 36）`x86_64` 模擬器完成實機驗證 — **AOT＋全裁剪（`RunAOTCompilation=true`、`TrimMode=full`）`0` 警告、`0` 個原生 SNI `.so`**：`android-x64` APK `7,472,883` bytes（`7.13 MiB`）、`android-arm64` APK `7,198,631` bytes（`6.86 MiB`，`libaot-Morion.SqlClient.dll.so` 僅 `385,072` bytes）。實機 `Morion.SqlClient.AndroidSmoke`：**`18 / 18` 情境通過**（`5,016 ms`，含冷啟動 `6,917 ms`），涵蓋 Android `SslStream.JavaProxy` TLS（`Mode=Full`、`Protocol=Tls12`、`Cipher=49200`）、未信任憑證拒絕、Always Encrypted 拒絕、連線池、MARS、BulkCopy、TVP、`SqlXml`、SQL 2025 `JSON`/`VECTOR`、UDT、Serilog（`3,565` 筆事件）與 Micro-ORM Interceptors。（已修復 `SniCommon.CaptureNegotiatedTlsParameters` 以於 Android 交握完成後補擷取 `NegotiatedCipherSuite` 與 `SslProtocol`。） |

詳細基準紀錄、尾端延遲分位數與分項測試明細請參閱[基準測試與驗證明細](docs/BENCHMARKS_AND_TESTS.zh-TW.md)。

### 傳輸層與協定矩陣

| 傳輸／能力 | 支援範圍 | 狀態／備註 |
| :--- | :--- | :--- |
| **Windows Named Pipes (`np:`)** | Win32 OVERLAPPED IOCP（`Win32OverlappedPipeTransport`）、直接事件 `SyncIo`、POH 緩衝區與零拷貝 MARS `SMUX_DATA` | 已於 SQL Server 2022 Express 驗證 |
| **TCP + TLS (`tcp:`)** | `SocketDirectTransport`（可重用 SAEA）+ `SslOverTdsStream`（`Encrypt=Mandatory`、`ConnectionEncryptionInfo`） | 已於 Windows 驗證（`W2` 與實機測試） |
| **SQL Server LocalDB** | `NativeLibrary` + `delegate* unmanaged[Cdecl]`（`SqlUserInstance.dll`） | 已於 SQL Server 2025 LocalDB（`17.0.4025.3`）驗證 |
| **身分驗證** | SQL 密碼、託管 SSPI（`NegotiateAuthentication`）、`AccessToken` / `AccessTokenCallback`、顯式 `SqlAuthenticationProvider.SetProvider` | 已驗證；刻意移除 Entra 動態 `Azure.Identity` 探索 |

### 為 NativeAOT 刻意移除項目與限制

- **無 `DataTable` / `DataSet` / `SqlDataAdapter` / `GetSchema`**：改由零反射 `[SqlRowSource]` 強型別 `DbDataReader` 與直接查詢 `sys.*` / `INFORMATION_SCHEMA.*` 取代（保留 `SqlDataReader.GetSchemaTable()`）。
- **僅支援本地交易**：支援本地 `SqlTransaction`（`Commit` / `Save` / `Rollback`）；已移除 `System.Transactions` / DTC 自動登記（傳入非 `null` 呼叫 `EnlistTransaction` 會擲回 `NotSupportedException`）。
- **無 Always Encrypted / Enclave / `SqlFileStream`**：移除以避免加解密／KeyStore 動態反射與原生執行期體積膨脹。
- **SQL Server 2025 `VECTOR`**：客戶端完整支援 `SqlVector<float>` 與 `SqlVector<Half>`（預設 `VectorTypeSupport=V2`）；實測 SQL Server 2025 LocalDB（`17.0.4025.3`）伺服器端目前接受預設 `float32` `VECTOR(n)`。

---

## 快速上手範例

### 1. 內建零反射 Interceptor Micro-ORM 與無緩衝串流

```csharp
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

// 零額外設定：安裝 Morion.SqlClient 即會匯入 buildTransitive/Morion.SqlClient.props，
// 自動配置 InterceptorsNamespaces (Morion.SqlClient.Interceptors)。

[SqlMap]
public sealed record OrderDto(int Id, [property: SqlColumn("OrderCode")] string Code, decimal TotalAmount);

await using var conn = new SqlConnection(@"Server=np:\\.\pipe\sql\query;Database=AppDb;Integrated Security=True;TrustServerCertificate=True;");

// 內建零反射 Interceptor Micro-ORM（編譯期產生強型別 Binder 與 Row Materializer）
OrderDto? order = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id = @id;",
    new { id = 42 });

// IAsyncEnumerable<T> 無狀態機零緩衝串流
await foreach (OrderDto row in conn.QueryUnbufferedAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount FROM dbo.Orders ORDER BY Id;"))
{
    // 高吞吐逐列處理
}
```

### 2. 零反射 `SqlBulkCopy` / TVP（`[SqlRowSource]`）與 UDT（`[SqlUdt]`）

```csharp
using System.Data;
using System.IO;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

[SqlRowSource(TableName = "dbo.DemoOrders")]
public sealed class DemoOrderRow
{
    [SqlColumn(Order = 0)] public int OrderId { get; set; }
    [SqlColumn("OrderCode", Order = 1)] public string Code { get; set; } = string.Empty;
    [SqlColumn(Order = 2)] public decimal TotalAmount { get; set; }
    [SqlColumnIgnore] public string InternalSecret { get; set; } = string.Empty;
}

// 1) 零反射 SqlBulkCopy（使用 SourceGen 產生之 WriteToServerAsync 擴充方法）
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) 零反射 TVP（透過 SourceGen 產生之 ToSqlDataReader()）
await using var tvpCmd = new SqlCommand("dbo.usp_AggregateOrderLines", conn) { CommandType = CommandType.StoredProcedure };
SqlParameter p = tvpCmd.Parameters.Add("@Rows", SqlDbType.Structured);
p.TypeName = "dbo.OrderLineTvp";
using var tvpReader = rows.ToSqlDataReader();
p.Value = tvpReader;

// 3) 零反射 UDT（編譯期由 [ModuleInitializer] 自動登錄至 SqlUdtRegistry）
[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoCoordUdt : IBinarySerialize
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public static GeoCoordUdt Null => default;
    public void Read(BinaryReader r) { Latitude = r.ReadDouble(); Longitude = r.ReadDouble(); }
    public void Write(BinaryWriter w) { w.Write(Latitude); w.Write(Longitude); }
}
```

### 3. SQL Server 2025 原生 `JSON` / `VECTOR`（零配置）與 Serilog 日誌

```csharp
using System;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

// 整合 Serilog（關閉時僅剩單一布林判斷、零額外配置）
using var serilog = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console().CreateLogger();
MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilog, dispose: false);

await using var insert = new SqlCommand("INSERT INTO dbo.DemoAi (Id, DocJson, Emb) VALUES (1, @j, @v);", conn);
insert.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson("{\"provider\":\"Morion.SqlClient\"}");
insert.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(new float[] { 1.0f, 0.0f, 0.0f });
await insert.ExecuteNonQueryAsync();

Span<float> vecBuf = stackalloc float[3];
await using var select = new SqlCommand("SELECT DocJson, Emb FROM dbo.DemoAi WHERE Id = 1;", conn);
await using SqlDataReader reader = await select.ExecuteReaderAsync();
if (await reader.ReadAsync())
{
    bool hasJson = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8Json);
    bool hasVec = reader.TryCopyVector<float>(1, vecBuf, out int dims);
}
```

---

## 實測表現摘要（vs Official `Microsoft.Data.SqlClient 7.1.2`）

可於**[互動式效能基準網站](https://henry16574.github.io/MorionSqlClient/benchmarks.html)**線上篩選與比較所有數據，或於**[基準測試與驗證明細](docs/BENCHMARKS_AND_TESTS.zh-TW.md)**查閱完整 Markdown 報表。

<p align="center">
  <img src="docs/assets/benchmark_speedup_zh_tw.svg" alt="Morion SqlClient 對照官方 Microsoft.Data.SqlClient 7.1.2 加速與記憶體基準比較圖" width="100%" />
</p>

### 微基準摘要（`B1`–`B10b`，6 輪 Latin-Square 中位數）

| 工作負載 | NativeAOT 中位數 | Official 中位數 | 加速比 | NativeAOT 配置 | Official 配置 | 配置變化 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| 冷啟動 `Open` + `SELECT 1` (27 次) | **70.08 ms** | 296.27 ms | **4.23x** | **22.17 MB** *(WS)* | 47.11 MB *(WS)* | **-52.9%** |
| `ConnStrBuilder.Parse` (20,000x) | **10.34 ms** | 69.02 ms | **6.67x** | **5,625.4 KB** | 80,937.9 KB | **-93.0%** |
| Pooled `Open` + `SELECT 1` (500x) | **37.86 ms** | 66.26 ms | **1.75x** | **325.7 KB** | 2,192.8 KB | **-85.1%** |
| Parameterized PointLookup (500x) | **16.96 ms** | 37.58 ms | **2.22x** | **237.8 KB** | 1,589.0 KB | **-85.0%** |
| `SqlDataReader` Stream (100k 列) | **30.27 ms** | 116.66 ms | **3.85x** | **8,260.3 KB** | 14,843.0 KB | **-44.4%** |
| `SqlBatch` 10-Cmds (1,000 cmds) | **5.34 ms** | 13.32 ms | **2.50x** | **353.1 KB** | 1,756.0 KB | **-79.9%** |
| `SqlBulkCopy` 20k 列 | **34.65 / 33.77 ms** | 61.55 / 49.18 ms | **1.78x / 1.46x** | **26.2 / 26.3 KB** | 14,420.7 / 16,406.4 KB | **-99.8% / -99.8%** |
| TVP `SqlDataRecord` (10k 列) | **17.22 ms** | 21.82 ms | **1.27x** | **34.5 KB** | 885.3 KB | **-96.1%** |
| SQL 2025 `JSON` + `VECTOR(3)` (200x) | **15.50 ms** *(JIT 15.14)* | 31.34 ms | **2.02x** *(JIT 2.07x)* | **115.6 KB** | 604.6 KB | **-80.9%** |
| SourceGen UDT Roundtrip (100k, `14.74M ops/s`) | **6.78 ms** | N/A | — | **1.5 KB** | N/A | — |
| ORM PointLookup / Stream | **23.03 / 31.00 ms** | 38.98 / 72.91 ms | **1.69x / 2.35x** | **179.2 / 14,459.0 KB** | 1,757.3 / 21,093.3 KB | **-89.8% / -31.5%** |
| Peak Working Set (`B1`–`B10b`) | **44.84 MB** | 105.65 MB | — | **44.84 MB** | 105.65 MB | **-57.6%** |

### 真實使用情境摘要（`W1a`–`W9` 與 Mono8 50k，3×3 Latin-Square 中位數）

| 實戰場景 | NativeAOT 耗時 | Official 耗時 | 加速比 | NativeAOT 配置 | Official 配置 | 配置變化 | 尾端延遲／記憶體 |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `W1a` 連線池飽和 (`32×25`, `Max=16`) | **4.07 ms** | 8.30 ms | **2.04x** | **1,347.9 KB** | 4,235.8 KB | **-68.2%** | P99 **296 µs** vs 952 µs (**3.22x**), P99.9 **329 µs** vs 1,358 µs |
| `W1b` 連線池冷突發 (`64×25`, `Max=64`) | **20.41 ms** | 37.75 ms | **1.85x** | **6,773.3 KB** | 8,573.3 KB | **-21.0%** | P99 **4,715 µs** vs 29,616 µs (**6.28x**) |
| `W2` TCP+TLS Mandatory (`16×25`) | **5.31 ms** | 15.37 ms | **2.89x** | **643.8 KB** | 2,557.5 KB | **-74.8%** | P99 **478 µs** vs 6,319 µs (**13.2x**), P99.9 **584 µs** vs 9,316 µs |
| `W3` 32 併發非同步交易 (`480 tx`, 80/20) | **12.78 ms** | 17.77 ms | **1.39x** | **1,325.5 KB** | 2,914.6 KB | **-54.5%** | P99 **1,604 µs** vs 10,196 µs (**6.36x**) |
| `W4` `SqlBatch` (`50 cmds × 20`) | **74.65 ms** | 91.67 ms | **1.23x** | **879.8 KB** | 1,599.8 KB | **-45.0%** | P50 **3,561 µs** vs 4,522 µs |
| `W5` 主從多結果集 `QueryMultipleAsync` (200x) | **22.31 ms** | 28.88 ms | **1.29x** | **275.0 KB** | 1,090.3 KB | **-74.8%** | P50 **110 µs** vs 128 µs |
| `W6` 動態 `IN @Ids` `10/100/200` (150q) | **96.89 ms** | 104.51 ms | **1.08x** | **2,664.1 KB** | 7,075.1 KB | **-62.3%** | P50 **481 µs** vs 569 µs |
| `W7` MARS `4×Reader + Scalar` (80 ops) | **15.81 ms** *(JIT 15.71)* | 17.36 ms | **1.10x** *(JIT 1.11x)* | **7,525.4 KB** | 13,966.4 KB | **-46.1%** | P99 **1,249 µs** vs 1,252 µs, Peak WS **48.78 MB** vs 83.89 MB |
| `W8` SQL 2025 2KB JSON + `VECTOR(1536)` (100x) | **53.93 ms** | 63.39 ms | **1.18x** | **128.3 KB** | 33,482.8 KB | **-99.6%** | P50 **486 µs** vs 588 µs, Peak WS **51.00 MB** vs 110.77 MB |
| `W9` `readonly record struct` 100k 聚合 (20x) | **17.57 ms** | 57.23 ms | **3.26x** | **6.1 KB** | 1,257.0 KB | **-99.5%** | P99 **1,249 µs** vs 4,089 µs, Peak WS **51.00 MB** vs 110.93 MB (**-54.0%**) |
| `M1`/`M2`/`M3` 50k Mono8 灰階圖 (`3,125 MiB`) | **3.76 / 30.80 / 1.26 s** *(JIT 3.92 / 25.48 / 1.26)* | 3.88 / 26.09 / 1.24 s | **1.03x / 0.85x / 0.99x** | **0.3 / 0.0 / 0.8 MB** | 142.0 / 6.1 / 4.3 MB | **-99.8% / -100% / -81.4%** | Peak WS **24.11 MB** vs 105.46 MB (**-77.1%**) |

> 完整 `P50` / `P95` / `P99` / `P99.9` 尾端延遲、穩態零強制 GC 遙測、ThreadPool 統計與原始紀錄檔請參閱[基準測試與驗證明細](docs/BENCHMARKS_AND_TESTS.zh-TW.md)。

---

## 建置、測試、基準與打包指令

```powershell
# 建置全解決方案 8 個專案（Release，警告視為錯誤）
dotnet build .\MorionSqlClient.sln -c Release --nologo

# 發佈並執行 NativeAOT 實機煙霧測試（16 項情境，0 IL 警告）
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# 執行 Micro-ORM / SourceGen / 實機整合測試（498 項）與雙盲對照測試（19 項）
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release --nologo
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release --nologo

# 執行全功能雙驅動比對展示（12 套件 / 82 項 [MATCH]）
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release

# 執行自動化 Latin-Square 基準測試套件
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# 打包 NuGet 套件至本地套件庫並執行全部 MSTest 套件
.\scripts\Pack-And-Test.ps1
```

---

## 功能支援度對比（Morion SqlClient vs Microsoft.Data.SqlClient vs Official + Dapper）

圖例：`◯` 完整／內建支援 · `△` 部分支援／需額外套件或受限 · `✕` 不支援

| 功能項目 | Morion SqlClient | Microsoft.Data.SqlClient | Official + Dapper |
| :--- | :---: | :---: | :---: |
| 純託管 SNI（零原生 `SNI.dll`） | ◯ | △（Windows 隨附原生 `SNI.dll`） | △（Windows 隨附原生 `SNI.dll`） |
| NativeAOT 零警告（`TrimMode=full`） | ◯ | ✕（產生 IL Trim／AOT 警告） | ✕（反射映射與 IL 警告） |
| 極簡相依套件（無 `Azure.*` / `Identity.*`） | ◯（僅 `Logging.Abstractions`） | ✕ | ✕ |
| 核心 ADO.NET（`SqlConnection`、`SqlBatch`、MARS、連線池） | ◯ | ◯ | ◯ |
| 內建零反射 Interceptor Micro-ORM | ◯ | ✕ | △（需額外套件；執行期反射） |
| 零配置 `QueryInto(Span<T>/Memory<T>)`、非緩衝串流與融合 `QueryAggregateAsync` | ◯ | ✕ | △（`QueryUnbufferedAsync` 需額外套件） |
| 零反射 `SqlBulkCopy` 與 TVP（`[SqlRowSource]`） | ◯ | △（手動 `DbDataReader` / `DataTable`） | △（手動 `DbDataReader` / `DataTable`） |
| 零反射 UDT（`[SqlUdt]` / `Format.Native`） | ◯ | △（執行期反射／`BinaryFormatter`） | △（執行期反射／`BinaryFormatter`） |
| SQL Server 2025 `JSON` 與 `VECTOR` 零配置讀取 API | ◯（`TryGetJsonUtf8Span` / `TryCopyVector`） | △（配置 `SqlJson` / `SqlVector`） | △（配置 `SqlJson` / `SqlVector`） |
| `ILogger` / Serilog 原生內部診斷 | ◯ | ✕（僅 `EventSource` / ETW） | ✕（僅 `EventSource` / ETW） |
| Entra 自動探索、Always Encrypted 與 DTC（`EnlistTransaction`） | ✕（為 AOT 刻意移除） | ◯ | ◯ |
| 舊式 `DataTable` / `DataSet` / `SqlDataAdapter` / `GetSchema` | ✕（為 AOT 刻意移除） | ◯ | ◯ |

---

## 贊助支持

如果 Morion SqlClient 對你有幫助，歡迎贊助支持持續開發：[Support .Morion. ❤️](https://ko-fi.com/morionl)

---

## 授權條款

採用 [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE)（`LicenseRef-MITNC-1.0`）授權釋出。Copyright (c) 2026 Morion Contributors。

源自 [`dotnet/SqlClient`](https://github.com/dotnet/SqlClient)（`release/8.0`）之上游程式碼依其原 MIT 授權保留著作權與授權聲明；詳見 [NOTICE.txt](NOTICE.txt) 與 [UPSTREAM_BASE.txt](UPSTREAM_BASE.txt)。
