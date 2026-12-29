# Morion.SqlClient (`1.0.3`) 安裝、API 差異與完整語法教學

[English](USAGE_GUIDE.md) | **繁體中文** | [README](../README.zh-TW.md) | [互動式官方網站](https://henry16574.github.io/MorionSqlClient/) | [互動式教學](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [互動式基準](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [API 參考文件](https://henry16574.github.io/MorionSqlClient/api.html)

本文件整理 `Morion.SqlClient` 的套件安裝方式、與官方 `Microsoft.Data.SqlClient` 的功能與 API 差異、Roslyn Source Generator 編譯期診斷規則，以及 ADO.NET、Source Generator 與內建零反射 Interceptor Micro-ORM 的完整語法範例。

---

## 目錄

- [1. 安裝與 `.csproj` 專案設定](#1-安裝與-csproj-專案設定)
- [2. 原有功能項 vs `Morion.SqlClient` 功能差異對照](#2-原有功能項-vs-morionsqlclient-功能差異對照)
- [3. API 差異與專屬成員清單](#3-api-差異與專屬成員清單)
- [4. `Morion.SqlClient.SourceGen` 編譯期診斷規則 (`MSQL001`–`006`)](#4-morionsqlclientsourcegen-編譯期診斷規則-msql001006)
- [5. 整合 Serilog `4.3.0` 內部追蹤日誌](#5-整合-serilog-430-內部追蹤日誌)
- [6. ADO.NET 核心語法：`SqlBatch`、本地交易與 MARS](#6-adonet-核心語法sqlbatch本地交易與-mars)
- [7. `[SqlRowSource]` 零反射 `SqlBulkCopy` 與 `DbDataReader` TVP](#7-sqlrowsource-零反射-sqlbulkcopy-與-dbdatareader-tvp)
- [8. `[SqlUdt]` 與 `[SqlUserDefinedType]` 零反射 UDT](#8-sqludt-與-sqluserdefinedtype-零反射-udt)
- [9. SQL Server 2025 原生 `JSON` 與 `VECTOR`](#9-sql-server-2025-原生-json-與-vector)
- [10. 內建零反射 Interceptor Micro-ORM 完整語法教學](#10-內建零反射-interceptor-micro-orm-完整語法教學)

---

## 1. 安裝與 `.csproj` 專案設定

從本地套件庫或封裝輸出目錄參考 `Morion.SqlClient` (`1.0.3`)。套件隨附 `analyzers/dotnet/cs/Morion.SqlClient.SourceGen.dll` 與 `buildTransitive/Morion.SqlClient.props`，**會自動為引用專案設定 `InterceptorsNamespaces` (`Morion.SqlClient.Interceptors`)**，無須手動於 `.csproj` 填寫實驗性或命名空間屬性。

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <PublishAot>true</PublishAot>
  <TrimMode>full</TrimMode>
  <EnableTrimAnalyzer>true</EnableTrimAnalyzer>
  <EnableAotAnalyzer>true</EnableAotAnalyzer>
  <EnableSingleFileAnalyzer>true</EnableSingleFileAnalyzer>
</PropertyGroup>

<ItemGroup>
  <PackageReference Include="Morion.SqlClient" Version="1.0.3" />
</ItemGroup>
```

> 若使用本地 `.nupkg`（例如專案打包輸出之 `local-nupkgs`），可於 `nuget.config` 註冊該資料夾來源。`Morion.SqlClient` 僅相依 `Microsoft.Extensions.Logging.Abstractions (10.0.0)`，不含任何原生 SNI DLL 或 `Azure.*` / `Microsoft.Identity.*` 套件。

---

## 2. 原有功能項 vs `Morion.SqlClient` 功能差異對照

| 功能分類 | 官方 `Microsoft.Data.SqlClient` (7.x / 8.0) | `Morion.SqlClient` (`1.0.3`) | 說明 |
| --- | --- | --- | --- |
| **目標框架與平台** | .NET Framework / .NET 8–10 (含 Native/Managed SNI) | `.NET 10` (`net10.0`) 純 Managed SNI | 移除 `.netfx`/`.unix` 舊碼；Windows Registry / Token API 補齊 `[SupportedOSPlatformGuard]` |
| **核心 ADO.NET** | `SqlConnection` / `SqlCommand` / `SqlBatch` / `SqlDataReader` / `SqlParameter` / `SqlClientFactory` | **完整保留** | 含同步/非同步、預存程序 `OUTPUT` / `ReturnValue`、`PrepareAsync`、`InfoMessage`、`SqlException` |
| **網路傳輸層 (SNI)** | Windows Native SNI DLL + Managed SNI | **純 Managed SNI** (`SniTcpHandle`、`SniNpHandle`、`Win32OverlappedPipeTransport`、`SslOverTdsStream`、`LocalDB`) | `LocalDB` 改採 `NativeLibrary` + `delegate* unmanaged[Cdecl]`；Windows Named Pipe 支援 OVERLAPPED IOCP 與 `FILE_SKIP_COMPLETION_PORT_ON_SUCCESS` |
| **MARS / 連線池 / 重試** | MARS、`WaitHandleDbConnectionPool`、`ChannelDbConnectionPool`、`SqlConfigurableRetryFactory` | 保留 **MARS、`WaitHandleDbConnectionPool`、`SqlRetryLogicBaseProvider`** | `ChannelDbConnectionPool` 已裁除；保留標準 `WaitHandle` 連線池與顯式 `RetryLogicProvider`；全內部鎖全面遷移至 .NET 10 `System.Threading.Lock` |
| **身分驗證** | SQL 密碼、SSPI/Kerberos、AccessToken、Entra (`Azure.Identity` + 動態 Reflection 探索) | **SQL 密碼、Managed SSPI (`NegotiateAuthentication`)、`AccessToken` / `AccessTokenCallback`、顯式 `SqlAuthenticationProvider.SetProvider`** | 移除 `AzureExtensionLoader` 動態載入與預設 Azure Token Reflection 探索 |
| **交易管理** | 本地 `SqlTransaction` + `System.Transactions` / DTC 自動登記 | **僅保留本地 `SqlTransaction`**（`Commit` / `Save` / `Rollback`） | 移除 DTC / `Transaction.Current` 自動登記；對 `EnlistTransaction(nonNull)` 明確擲回 `NotSupportedException` |
| **大量複製 (`SqlBulkCopy`)** | `DbDataReader`、`IDataReader`、`DataTable`、`DataRow[]` | **保留 `DbDataReader` / `IDataReader` + 新增 `[SqlRowSource]` SourceGen** | 移除 `DataTable` / `DataRow[]` 多載，改以零反射 `[SqlRowSource]` 產生強型別 `DbDataReader` |
| **資料表值參數 (TVP)** | `IEnumerable<SqlDataRecord>`、`DbDataReader`、`DataTable` | **保留 `IEnumerable<SqlDataRecord>` 與 `DbDataReader`（搭配 `[SqlRowSource]`）** | 移除 `DataTable` TVP 路徑 |
| **使用者定義型別 (UDT)** | 執行期反射 `Type.GetType` / `Assembly.Load` / `InvokeMember` / `BinaryFormatter` | **`[SqlUdt]` / `[SqlUserDefinedType]` SourceGen + `[ModuleInitializer]` + `SqlUdtRegistry`** | 同時支援 `Format.UserDefined` (`IBinarySerialize`) 與 `Format.Native`，執行期完全零反射 |
| **進階資料型別** | `SqlXml`、`SqlJson`、`SqlVector<float>`、`SqlVector<Half>`、`DateOnly`、`TimeOnly`、`SqlFileStream` | **保留 `SqlXml`、`SqlJson`、`SqlVector<float>`、`SqlVector<Half>`、`DateOnly`、`TimeOnly`** | 移除 Windows FileTable `SqlFileStream`；SQL 2025 原生 `JSON` 與 `VECTOR(n)` 實測通過 |
| **診斷與日誌** | `EventSource` / ETW、`DiagnosticListener`、EventLog、PerfCounters | **`ILogger` / `[LoggerMessage]` (`MorionSqlClientLogging.LoggerFactory`)** | 直接相容 Serilog `4.3.0` (`SerilogLoggerFactory`) 與 `.NET` 標準 `ILoggerFactory` |
| **DataSet / 架構與推播** | `SqlDataAdapter`、`SqlCommandBuilder`、`SqlDependency`、`SqlNotificationRequest`、`GetSchema` | **已移除 / `GetSchema` 擲回 `NotSupportedException`** | `SqlDataReader.GetSchemaTable()` 仍保留（供 Reader/TVP 使用） |
| **Always Encrypted / Enclave** | TCE 欄位加密、KeyStore Providers、VBS/SGX Enclave | **已移除** | 避免 Crypto/Enclave/動態 KeyStore reflection 膨脹與 AOT 不相容 |
| **設定檔與設計時屬性** | `App.config` (`ConfigurationManager`)、`TypeDescriptor`、`[TypeConverter]` | **已移除** | 所有 `[TypeConverter]`、設計時序列化與 `RegexOptions.Compiled` 皆已清除 |

---

## 3. API 差異與專屬成員清單

### 3.1 已移除之公開型別與成員
- **已移除型別**：`SqlDataAdapter`、`SqlCommandBuilder`、`SqlDependency`、`SqlNotificationRequest`、`SqlFileStream`、`SqlDataSourceEnumerator`、`SqlClientPermission`（.NET Core）、Always Encrypted KeyStore Providers（`SqlColumnEncryptionCertificateStoreProvider`、`SqlColumnEncryptionCngProvider`、`SqlColumnEncryptionCspProvider`、`SqlColumnEncryptionKeyStoreProvider`）與 Enclave 相關型別。
- **`SqlBulkCopy`**：移除 `WriteToServer(DataTable)`、`WriteToServer(DataTable, DataRowState)`、`WriteToServer(DataRow[])` 及其對應 `WriteToServerAsync` 多載，僅保留 `DbDataReader` 與 `IDataReader` 多載。（註：`SqlBulkCopyOptions.AllowEncryptedValueModifications` 列舉值保留位元常數定義，但加密邏輯已裁除。）
- **`SqlConnection`**：移除 Always Encrypted / Enclave 相關靜態與實體成員（`RegisterColumnEncryptionKeyStoreProviders`、`ColumnEncryptionKeyCacheTtl`、`ColumnEncryptionQueryMetadataCacheEnabled`、`ColumnEncryptionTrustedMasterKeyPaths`、`EnclaveAttestationUrl`、`AttestationProtocol`）與 `Statistics` / DiagnosticListener 舊事件。
- **`SqlCommand`**：移除 `ColumnEncryptionSetting`、`Notification`、`NotificationAutoEnlist`。
- **`SqlParameter`**：移除 `ForceColumnEncryption` 行為與 `DataTable` 作為 `SqlDbType.Structured` 之參數值支援；移除 `[TypeConverter(typeof(StringConverter))]` 與 `SqlParameterConverter`。
- **`SqlConnectionStringBuilder`**：移除 `ColumnEncryptionSetting`、`EnclaveAttestationUrl`、`AttestationProtocol` 屬性，若連線字串內含 `Column Encryption Setting`（即使設為 `Disabled`）、同義詞 `columnEncryption`、`Enclave Attestation Url` 或 `Attestation Protocol` 皆會被拒絕（`SqlConnectionStringBuilder` 擲回 `NotSupportedException`；`SqlConnection` 解析連線字串時擲回 `ArgumentException`）。
- **Always Encrypted 影響範圍說明**：TLS 傳輸加密（`Encrypt=Optional/Mandatory/Strict`、TDS 8.0、`TrustServerCertificate`、`ServerCertificate` 釘選、`SqlConnection.EncryptionInfo`）、TDE、SQL 驗證／託管 SSPI／`AccessToken` 與伺服器端 `ENCRYPTBYKEY` / `ENCRYPTBYCERT` **皆不受影響**。同一資料庫內之未加密資料表與欄位可正常讀寫；由於登入時不會傳送 `FEATUREEXT_TCE`（`0x04`），讀取 Always Encrypted 加密欄位將取得原始密文 `varbinary`（`byte[]`），以明文參數寫入或篩選加密欄位則會由 SQL Server 回傳 **SQL Error 206**（`Operand type clash`）。

### 3.2 保留覆寫簽章但於執行期擲回 `NotSupportedException` 之 API
- `SqlConnection.EnlistTransaction(System.Transactions.Transaction transaction)`：若傳入非 `null` 之分散式交易即擲回 `NotSupportedException`（請改用本地 `BeginTransaction` / `BeginTransactionAsync`）。
- `SqlConnection.GetSchema(...)` 與 `SqlConnection.GetSchemaAsync(...)`：擲回 `NotSupportedException`（請直接查詢 `sys.*` 或 `INFORMATION_SCHEMA.*`）。

### 3.3 `Morion.SqlClient` 新增之零反射與 AOT 專屬 API

> 所有上游重構之核心 ADO.NET 型別保留於 `Microsoft.Data.SqlClient` / `Microsoft.Data.SqlTypes` / `Microsoft.SqlServer.Server`；以下 Morion 新增擴充 API 統一置於 `Morion.SqlClient` 命名空間。

| API / Attribute | 命名空間 | 用途說明 |
| --- | --- | --- |
| `MorionSqlClientLogging.LoggerFactory` | `Morion.SqlClient` | 設定全域 `ILoggerFactory`（可直接指派 `new SerilogLoggerFactory(...)`） |
| `[SqlRowSource(TableName = ...)]` | `Morion.SqlClient` | 為 POCO DTO 自動產生強型別 `<Type>DataReader : DbDataReader` |
| `[SqlColumn(columnName, Order = ...)]` | `Morion.SqlClient` | 指定目標 SQL 欄位名稱與欄位順序（`Order` 遞增排序）；亦適用於 Micro-ORM POCO 欄位對應 |
| `[SqlColumnIgnore]` | `Morion.SqlClient` | 排除不寫入 SQL 或不從資料列材質化的屬性或欄位 |
| `rows.ToSqlDataReader()` / `bulkCopy.WriteToServerAsync(rows)` | `<DTO Namespace>` | 由 `SqlRowSourceGenerator` 產生的擴充方法，直接對接 `SqlBulkCopy` 與 `DbDataReader` TVP |
| `[SqlUdt]` / `[SqlUserDefinedType]` | `Morion.SqlClient` / `Microsoft.SqlServer.Server` | 編譯期產生零反射序列化並以 `[ModuleInitializer]` 註冊至 `SqlUdtRegistry` |
| `SqlUdtRegistry` / `SqlUdtRegistration` | `Morion.SqlClient` | 零反射 UDT 查表（`TryGet`、`TryGetByName(ReadOnlySpan<char>)` 支援 `[dbo].[Type]`／`[Db].[dbo].[Type]` 方括號識別字、`GetRequired`）與可重入零配置 Span/Stream 序列化（`TrySerialize`、`Deserialize<T>(ReadOnlySpan<byte>)`） |
| `MorionSqlExtensions` (`Query*`, `QueryInto*`, `QueryEachAsync`, `QueryAggregateAsync`, `QueryUnbufferedAsync<T>`, `QueryFirst*`, `QuerySingle*`, `Execute*`, `ExecuteScalar*`, `QueryMultiple*`) | `Morion.SqlClient` | 內建零反射 Micro-ORM 擴充方法，編譯期自動由 C# Interceptor (`[InterceptsLocation]`) 重導至強型別 Materializer、`Span<T>`／`Memory<T>`（`ValueTask<int>`）／Sink 融合快徑與槽位化 Parameter Binder |
| `SqlGridReader` | `Morion.SqlClient` | `QueryMultiple` / `QueryMultipleAsync` 多結果集強型別讀取器（支援 `Read*<T>`、`ReadUnbufferedAsync<T>` 與 Dispose 時回寫 Output 參數並歸還池化 `SqlCommand`） |
| `SqlDynamicParameters` | `Morion.SqlClient` | 零反射動態參數容器，支援預配容量（`new SqlDynamicParameters(capacity)`）、有界容量 `Clear()` 重用、純輸入併發安全 `ApplyTo`、`Input` / `Output` / `InputOutput` / `ReturnValue`、`AddTvp`、`AddJson`、`AddVector`、`Get<T>` / `TryGet<T>` |
| `SqlDataReader` SQL 2025 零配置擴充 (`TryGetJsonUtf8Span`, `GetJsonUtf8Memory`, `TryCopyVector<T>`) | `Microsoft.Data.SqlClient` | 刮擦緩衝區支援之 SQL Server 2025 `JSON` UTF-8 位元組與 `VECTOR` 元素（`float` / `Half`）零配置讀取 API |
| `[SqlMap]` / `[SqlConstructor]` / `[SqlParam]` / `[MorionSqlAot]` | `Morion.SqlClient` | 控制開放泛型 `[ModuleInitializer]` 登錄、建構式指定、參數 `SqlDbType`/`Size`/`Precision`/`Scale`/`Direction`/TVP `TypeName` 與退出攔截開關 |
| `SqlRowMapperRegistry` / `ISqlRowMaterializer<T>` | `Morion.SqlClient` | 供未攔截開放泛型包裝函式或 `[MorionSqlAot(false)]` 使用之零反射材質化登錄表 |

### 3.4 關鍵行為備忘
- **`SqlDataReader.GetSchemaTable()`**：為徹底消除 .NET 10 Trim 分析器對 `typeof(System.Type)` 觸發之 `IL2111` 警告（且不使用 `[UnconditionalSuppressMessage]`），`DataColumn` 的欄定義型別宣告為 `typeof(object)`，每列實際存入值仍為真實的 `Type` 執行個體（`row["DataType"] as Type` 完全相容）。
- **`SqlConnectionOptions` / `SqlConnectionStringBuilder`**：關鍵字與同義詞查找表於編譯期由 `ConnectionStringKeywordGenerator` 產生為不可變 `FrozenDictionary`。
- **SQL 2025 Vector 支援與 SIMD**：`SqlVector<float>` 與 `SqlVector<Half>` 客戶端皆完整支援（`SqlVector<Half>` 展寬採跨平台 `Vector256`/`Vector128` SIMD 位元級等價 IEEE 754 Half-to-Single 轉換並搭配 `ArrayPool<float>.Shared`）；實測 SQL Server 2025 LocalDB (`17.0.4025.3`) 目前僅接受預設 `float32` `VECTOR(n)`（建表指定 `VECTOR(n, float16)` 伺服器端會回傳 SQL Error 195），預設 `VectorTypeSupport` 為 `SqlVectorTypeSupport.V2`（若對接舊版伺服器或明確需 `v1` 可於連線字串指定 `Vector Type Support=v1`）。
- **並發鎖與 RAII 作用域**：所有內部互斥同步全面採用 .NET 10 `System.Threading.Lock`，SNI 診斷作用域全面改用零配置 `readonly ref struct`。

---

## 4. `Morion.SqlClient.SourceGen` 編譯期診斷規則 (`MSQL001`–`006`)

| 規則代碼 | 等級 | 說明 |
| --- | --- | --- |
| `MSQL001` | Error | 不支援的 `[SqlUdt]` / `[SqlUserDefinedType]` 設定 |
| `MSQL002` | Error | 不支援的 `[SqlRowSource]` 型別設定 |
| `MSQL003` | Warning | 呼叫點無法於編譯期攔截（如開放泛型 `<T>` 或 Expression Tree 內呼叫），執行期將退回 `SqlRowMapperRegistry`；可加 `[MorionSqlAot(false)]` 明確退出 |
| `MSQL004` | Error | 參數型別不支援或不可存取（如不透明 `object`、`dynamic`、直接傳純量、`private`/`file` 型別） |
| `MSQL005` | Error | 查詢結果型別 `T` 為抽象/介面、無可建構方式或為不可存取之 `private`/`file` 型別 |
| `MSQL006` | Error | 無效的 `[SqlMap]`、`[SqlConstructor]`、`[SqlParam]` 或 `[SqlColumn]` 組態（如重複 `[SqlConstructor]`、`Direction=Output` 標於唯讀／實值型別或 TVP 缺少 `TypeName`） |

---

## 5. 整合 Serilog `4.3.0` 內部追蹤日誌

透過 `MorionSqlClientLogging.LoggerFactory` 註冊標準 `ILoggerFactory`，關閉時為單一內聯布林判斷零額外配置：

```csharp
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

using var serilog = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console()
    .WriteTo.File("logs/sql-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilog, dispose: false);
```

---

## 6. ADO.NET 核心語法：`SqlBatch`、本地交易與 MARS

```csharp
using Microsoft.Data.SqlClient;

const string cs = @"Server=np:\\.\pipe\sql\query;Database=AppDb;Integrated Security=True;TrustServerCertificate=True;MultipleActiveResultSets=True;";

await using var conn = new SqlConnection(cs);
await conn.OpenAsync();

await using SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync();
await using var batch = new SqlBatch(conn) { Transaction = tx };

var c1 = new SqlBatchCommand("INSERT INTO dbo.Logs(Message) VALUES (@m);");
c1.Parameters.Add(new SqlParameter("@m", "AOT Ready"));
var c2 = new SqlBatchCommand("SELECT SCOPE_IDENTITY();");
batch.BatchCommands.Add(c1);
batch.BatchCommands.Add(c2);

object? id = await batch.ExecuteScalarAsync();
await tx.CommitAsync();
```

---

## 7. `[SqlRowSource]` 零反射 `SqlBulkCopy` 與 `DbDataReader` TVP

```csharp
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlRowSource(TableName = "dbo.DemoOrders")]
public sealed class DemoOrderRow
{
    [SqlColumn(Order = 0)]
    public int OrderId { get; set; }

    [SqlColumn("OrderCode", Order = 1)]
    public string Code { get; set; } = string.Empty;

    [SqlColumn(Order = 2)]
    public decimal TotalAmount { get; set; }

    [SqlColumn(Order = 3)]
    public string? Memo { get; set; }

    [SqlColumn(Order = 4)]
    public bool IsPaid { get; set; }

    [SqlColumnIgnore]
    public string InternalSecret { get; set; } = string.Empty;
}

// 1) 零反射 SqlBulkCopy（使用 SourceGen 產生之 WriteToServerAsync 擴充方法）
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) 零反射 TVP（直接轉為 DbDataReader 傳入 SqlDbType.Structured）
await using var tvpCmd = new SqlCommand("dbo.usp_AggregateOrderLines", conn)
{
    CommandType = System.Data.CommandType.StoredProcedure
};
SqlParameter p = tvpCmd.Parameters.Add("@Rows", System.Data.SqlDbType.Structured);
p.TypeName = "dbo.OrderLineTvp";
using var reader = rows.ToSqlDataReader();
p.Value = reader;
```

---

## 8. `[SqlUdt]` 與 `[SqlUserDefinedType]` 零反射 UDT

編譯期由 `SqlUdtGenerator` 自動產生 `[ModuleInitializer]` 登錄至 `SqlUdtRegistry`，無須 `Assembly.Load` 或 `InvokeMember`：

```csharp
using System.IO;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoCoordUdt : IBinarySerialize
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public static GeoCoordUdt Null => default;
    public void Read(BinaryReader r) { Latitude = r.ReadDouble(); Longitude = r.ReadDouble(); }
    public void Write(BinaryWriter w) { w.Write(Latitude); w.Write(Longitude); }
}

[SqlUserDefinedType(Format.Native, Name = "dbo.MoneyStampNative", IsFixedLength = true)]
public struct MoneyStampNative
{
    public int Sequence;
    public long AmountCents;
}

// 零配置 Span 序列化／反序列化與方括號 SQL 識別字查表
Span<byte> udtBuf = stackalloc byte[64];
var coord = new GeoCoordUdt { Latitude = 25.0330, Longitude = 121.5654 };
if (SqlUdtRegistry.TrySerialize(coord, udtBuf, out int bytesWritten))
{
    GeoCoordUdt roundTripped = SqlUdtRegistry.Deserialize<GeoCoordUdt>(udtBuf[..bytesWritten]);
}

// FrozenDictionary AlternateLookup 接受 ReadOnlySpan<char>（含 [dbo].[Name] 與 [Db].[dbo].[Name]），穩態 0 B 配置
bool registered = SqlUdtRegistry.TryGetByName("[AppDb].[dbo].[GeoCoordUdt]".AsSpan(), out SqlUdtRegistration? reg);
```

> `SqlUdtReusableCodecs` 內之執行緒靜態 `IBinarySerialize` 編解碼器採借出歸還（take-and-return）所有權模式與 64 KB 保留上限（超限負載回退 `ArrayPool<byte>.Shared`），確保複合 UDT 於 `Write`/`Read` 內巢狀重入呼叫內層 UDT 仍完全安全，且非巢狀穩態維持 0 位元組配置。

---

## 9. SQL Server 2025 原生 `JSON` 與 `VECTOR`

```csharp
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;

await using var cmd = new SqlCommand("INSERT INTO dbo.DemoAi (Id, DocJson, Emb) VALUES (1, @j, @v);", conn);
cmd.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson("{\"provider\":\"Morion.SqlClient\"}");
cmd.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(new float[] { 1.0f, 0.0f, 0.0f });
await cmd.ExecuteNonQueryAsync();

await using var sel = new SqlCommand("SELECT DocJson, Emb FROM dbo.DemoAi WHERE Id = 1;", conn);
await using SqlDataReader r = await sel.ExecuteReaderAsync();
if (await r.ReadAsync())
{
    // 標準 ADO.NET 強型別封裝
    SqlJson doc = r.GetSqlJson(0);
    SqlVector<float> vec = r.GetSqlVector<float>(1);

    // 零配置熱路徑 API（UTF-8 Span 有效至下一次 Read／欄位存取；向量直寫呼叫端緩衝區）
    if (r.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8Json))
    {
        // 直接交由 Utf8JsonReader 解析，零字串配置
    }
    Span<float> vecBuf = stackalloc float[3];
    if (r.TryCopyVector(1, vecBuf, out int dimensions))
    {
        // 直接消費 vecBuf[..dimensions]
    }
}
```

---

## 10. 內建零反射 Interceptor Micro-ORM 完整語法教學

`Morion.SqlClient` 直接內建於 `Morion.SqlClient` 命名空間中的零反射 Interceptor Micro-ORM，支援所有常見 CRUD、串流、多結果集、`IN` 展開、TVP 與輸出參數，於編譯期以 C# `[InterceptsLocation]` 自動生成強型別綁定器與材質化器（含連線範圍 `SqlCommand` 池化、槽位參數複用、不變 `SchemaToken` 原子快取與非 `async` 狀態機串流）。

### 10.1 基本查詢、純量寫入與 `IN @Ids` 展開

```csharp
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

public enum OrderState { Pending = 0, Paid = 1 }

[SqlMap] // 選用：同步產生 ISqlRowMaterializer<T> 並由 [ModuleInitializer] 登錄至 SqlRowMapperRegistry
public sealed record OrderDto(
    int Id,
    [property: SqlColumn("OrderCode")] string Code,
    decimal TotalAmount,
    OrderState State);

public sealed record AiDocRow(SqlJson DocJson, SqlVector<float> Emb);

await using var conn = new SqlConnection(cs);

// 1) ExecuteScalarAsync<long> + 匿名型別參數（自動處理 SCOPE_IDENTITY() 的 decimal -> long 轉型）
long newId = await conn.ExecuteScalarAsync<long>(
    "INSERT INTO dbo.Orders(OrderCode, TotalAmount, State) VALUES (@Code, @Amt, @State); SELECT SCOPE_IDENTITY();",
    new { Code = "ORD-1001", Amt = 299.50m, State = OrderState.Paid });

// 2) IN @Ids 參數化展開 + positional record 映射（空集合會自動安全改寫為 SELECT CAST(NULL AS INT) WHERE 1=0）
int[] ids = [1, 2, 3];
List<OrderDto> orders = await conn.QueryAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id IN @Ids ORDER BY Id;",
    new { Ids = ids });

// 3) 單筆查詢與單筆檢查
OrderDto? first = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id = @Id;",
    new { Id = newId });
OrderDto single = await conn.QuerySingleAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id = @Id;",
    new { Id = newId });

// 4) IAsyncEnumerable<T> 零狀態機非緩衝串流（搭配 TryReadRowSyncFast + SqlOrmUnbufferedQuery）
await foreach (OrderDto row in conn.QueryUnbufferedAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders ORDER BY Id;"))
{
    // 提前 break 亦保證釋放 SqlDataReader 並歸還池化 SqlCommand
}
```

### 10.2 POCO 模型映射、`[SqlConstructor]`、`[SqlColumn]` 與 ValueTuple / Tuple 結果

- **支援映射型別**：純量（含 `bool`/`byte`/`short`/`int`/`long`/`float`/`double`/`decimal`/`string`/`char`/`Guid`/`DateTime`/`DateTimeOffset`/`DateOnly`/`TimeOnly`/`TimeSpan`/`byte[]`、`Enum`、`SqlJson`、`SqlXml`、`SqlVector<float>`、`SqlVector<Half>`、UDT）、`ValueTuple` `(int Id, string Name)`、POCO 類別／`struct`／`record`／`readonly record struct`。
- **`[SqlConstructor]`**：類別有多個建構式時，可用 `[SqlConstructor]` 指定要用於材質化的目標建構式，剩餘公開屬性（包含 `required` / `init` / 公開屬性與欄位）也會依序補綁。
- **`[SqlColumn]` / `[SqlColumnIgnore]`**：對應資料行名稱（大小寫不區分），或忽略計算屬性不從資料表讀取。

```csharp
public sealed class InvoiceView
{
    public int Id { get; }
    public string CustomerName { get; set; } = string.Empty;

    [SqlColumn("TotalAmt")]
    public decimal Total { get; set; }

    [SqlColumnIgnore]
    public string DisplaySummary => $"{CustomerName}: {Total:C}";

    [SqlConstructor]
    public InvoiceView(int id) => Id = id;
}

// 直接映射至 C# Tuple，完全無須定義 DTO 類別
var summary = await conn.QueryFirstAsync<(int Count, decimal Sum)>(
    "SELECT COUNT(*), ISNULL(SUM(TotalAmt), 0) FROM dbo.Invoices;");
```

### 10.3 `QueryMultipleAsync` 與 `SqlGridReader` 多結果集

```csharp
await using SqlGridReader grid = await conn.QueryMultipleAsync(
    "SELECT COUNT(*) FROM dbo.Orders; SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE TotalAmount >= @MinAmt;",
    new { MinAmt = 100m });

int totalCount = await grid.ReadFirstAsync<int>();
await foreach (OrderDto item in grid.ReadUnbufferedAsync<OrderDto>())
{
    // 依序讀取第二個結果集
}
```

### 10.4 零配置緩衝寫入與融合彙總查詢（`QueryInto`、`QueryIntoAsync`、`QueryEachAsync`、`QueryAggregateAsync`）

針對高頻穩態熱路徑（欲消除結果 `List<T>` 配置），可使用由呼叫端提供緩衝區之 `*Into` 雙軌 API 與融合 Sink 查詢（全數於編譯期由 `Morion.SqlClient.SourceGen` 攔截）：

```csharp
[SqlMap]
public readonly record struct MetricRow(int Id, long Score);

// 1) 同步 Span<T> 直寫（支援 stackalloc、陣列切片或 ArrayPool<T>.Shared）
Span<MetricRow> stackBuf = stackalloc MetricRow[64];
int syncCount = conn.QueryInto(
    "SELECT TOP (64) Id, Score FROM dbo.Metrics WHERE GroupId = @g;",
    stackBuf,
    new { g = 1 });
ReadOnlySpan<MetricRow> filled = stackBuf[..syncCount];

// 2) 非同步 Memory<T> 直寫，回傳 ValueTask<int>（PoolingAsyncValueTaskMethodBuilder）
// 重要：嚴守 ValueTask<int> 單次消費契約——僅直接 await 一次，嚴禁重複 await、併發 await，
// 或於未完成前呼叫 .GetAwaiter().GetResult()。
MetricRow[] rented = ArrayPool<MetricRow>.Shared.Rent(256);
try
{
    int asyncCount = await conn.QueryIntoAsync(
        "SELECT TOP (256) Id, Score FROM dbo.Metrics WHERE GroupId = @g;",
        rented.AsMemory(0, 256),
        new { g = 1 });
}
finally
{
    ArrayPool<MetricRow>.Shared.Return(rented);
}

// 3) 附加至呼叫端重用之 List<T>（同步與非同步）
var reusableList = new List<MetricRow>(128);
reusableList.Clear();
int appended = await conn.QueryIntoAsync("SELECT Id, Score FROM dbo.Metrics WHERE GroupId = @g;", reusableList, new { g = 1 });

// 4) 零閉包逐列回呼與單狀態機融合彙總
var state = new long[1];
int processed = await conn.QueryEachAsync<MetricRow, long[]>(
    "SELECT Id, Score FROM dbo.Metrics;",
    state,
    static (row, st) => st[0] += row.Score);

long totalScore = await conn.QueryAggregateAsync<MetricRow, long>(
    "SELECT Id, Score FROM dbo.Metrics;",
    seed: 0L,
    accumulator: static (acc, row) => acc + row.Score);
```

> **溢位與連線復原**：當 `QueryInto(Span<T>)` 或 `QueryIntoAsync(Memory<T>)` 查回列數超過 `destination.Length` 時，會先安全排空並釋放內部 `SqlDataReader`、歸還池化 `SqlCommand` 後再擲回 `ArgumentException`，同一條 `SqlConnection` 可立即繼續執行後續查詢。

### 10.5 `[SqlParam]`、TVP、`ValueTuple` 參數與 `SqlDynamicParameters`

```csharp
// 1) 使用強型別 POCO + [SqlParam] 精確控制型別、長度、精準度、Output 回寫與 TVP
public sealed class UpsertOrderRequest
{
    [SqlParam(Size = 32)]
    public string Code { get; set; } = string.Empty;

    [SqlParam(Precision = 18, Scale = 4)]
    public decimal Amount { get; set; }

    [SqlParam(TypeName = "dbo.OrderLineTvp")]
    public List<DemoOrderRow> Lines { get; set; } = [];

    [SqlParam(Direction = ParameterDirection.Output)]
    public int CreatedId { get; set; }
}

// 2) 使用 SqlDynamicParameters 進行完全動態參數組裝（零反射，完整相容 NativeAOT）
// 支援傳入預配容量避免擴容，並可於循序呼叫間以 Clear() 重用（上限 64 槽位防尖峰殘留）。
var dp = new SqlDynamicParameters(capacity: 6)
    .Add("@InputVal", 7)
    .Add("@OptionalNote", null, dbType: SqlDbType.NVarChar) // 自動定長為 4000，避免 SQL 執行計畫快取分裂
    .Add("@Doubled", dbType: SqlDbType.Int, direction: ParameterDirection.Output)
    .Add("@Ret", dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue)
    .AddJson("@Payload", "{\"tag\":\"v2\"}")
    .AddVector("@Vec", new float[] { 0.25f, 0.75f, 0.0f })
    .AddTvp("@Lines", "dbo.OrderLineTvp", rows.ToSqlDataReader());

// 同時適用於 ExecuteAsync 與所有 Query* / QueryFirst* / QueryInto* / QueryEachAsync / QueryAggregateAsync
// （所有同步、非同步與融合非同步路徑皆保證於 Reader 排空釋放後才回讀 OUTPUT / ReturnValue）。
await conn.ExecuteAsync("dbo.usp_ProcessOrder", dp, commandType: CommandType.StoredProcedure);
int doubled = dp.Get<int>("@Doubled");
int retCode = dp.Get<int>("@Ret");
```

> **`SqlDynamicParameters` 併發安全說明**：純 `Input` 參數集合於 `ApplyTo` / `ReadBackFrom` 期間不修改內部狀態，可安全跨執行緒或 MARS 併發共用；含 `Output`、`InputOutput` 或 `ReturnValue` 之實例會將執行結果回寫至自身欄位，請勿於多個併發執行中共享同一實例。

### 10.6 退出攔截 (`[MorionSqlAot(false)]`) 與開放泛型退回機制 (`SqlRowMapperRegistry`)

當您撰寫開放泛型共用 Repository（例如 `Task<List<T>> FetchAsync<T>(...)`），編譯器無法於該泛型方法內部的呼叫點直接得知具體的 `T` 型別（會發出 `MSQL003` 提示）。此時可：
1. 在所有可能傳入的 DTO 加上 `[SqlMap]`（或於啟動時手動呼叫 `SqlRowMapperRegistry.Register<T>(...)`），編譯器會透過 `[ModuleInitializer]` 自動登錄零反射 Materializer；
2. 參數請傳遞 `SqlDynamicParameters`、`SqlParameter`、`IEnumerable<SqlParameter>` 或 `IReadOnlyDictionary<string, object?>`；
3. 若明確希望某方法不觸發 `MSQL003` 警告且直接走 `SqlRowMapperRegistry`，於該方法或類別標註 `[MorionSqlAot(false)]` 即可靜默使用執行期零反射登錄路徑。
