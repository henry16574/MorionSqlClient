# Morion.SqlClient (`1.0.1`) Installation, API Differences & Syntax Guide

**English** | [繁體中文](USAGE_GUIDE.zh-TW.md) | [README](../README.md) | [Documentation Website](https://henry16574.github.io/MorionSqlClient/) | [Interactive Tutorials](https://henry16574.github.io/MorionSqlClient/tutorials.html) | [Interactive Benchmarks](https://henry16574.github.io/MorionSqlClient/benchmarks.html) | [API Reference](https://henry16574.github.io/MorionSqlClient/api.html)

This document covers package installation for `Morion.SqlClient`, feature and API differences from the official `Microsoft.Data.SqlClient`, Roslyn Source Generator compile-time diagnostics, and complete syntax examples for ADO.NET, Source Generators, and the built-in zero-reflection Interceptor Micro-ORM.

---

## Table of Contents

- [1. Installation and .csproj Configuration](#1-installation-and-csproj-configuration)
- [2. Feature Comparison vs Microsoft.Data.SqlClient](#2-feature-comparison-vs-microsoftdatasqlclient)
- [3. API Differences and Exclusive Members](#3-api-differences-and-exclusive-members)
- [4. Morion.SqlClient.SourceGen Compile-Time Diagnostics (MSQL001–006)](#4-morionsqlclientsourcegen-compile-time-diagnostics-msql001006)
- [5. Serilog 4.3.0 Internal Logging Integration](#5-serilog-430-internal-logging-integration)
- [6. Core ADO.NET: SqlBatch, Local Transactions, and MARS](#6-core-adonet-sqlbatch-local-transactions-and-mars)
- [7. Zero-Reflection SqlBulkCopy and DbDataReader TVP with SqlRowSource](#7-zero-reflection-sqlbulkcopy-and-dbdatareader-tvp-with-sqlrowsource)
- [8. Zero-Reflection UDTs with SqlUdt and SqlUserDefinedType](#8-zero-reflection-udts-with-sqludt-and-sqluserdefinedtype)
- [9. SQL Server 2025 Native JSON and VECTOR](#9-sql-server-2025-native-json-and-vector)
- [10. Built-in Zero-Reflection Interceptor Micro-ORM Guide](#10-built-in-zero-reflection-interceptor-micro-orm-guide)

---

## 1. Installation and `.csproj` Configuration

Reference `Morion.SqlClient` (`1.0.1`) from your local NuGet feed or package output directory. The package bundles `analyzers/dotnet/cs/Morion.SqlClient.SourceGen.dll` and `buildTransitive/Morion.SqlClient.props`, which **automatically configure `InterceptorsNamespaces` (`Morion.SqlClient.Interceptors`)** for referencing projects—no manual experimental or namespace properties are required in `.csproj`.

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
  <PackageReference Include="Morion.SqlClient" Version="1.0.1" />
</ItemGroup>
```

> If you consume local `.nupkg` files (for example, from the `local-nupkgs` pack output folder), register that directory as a source in `nuget.config`. `Morion.SqlClient` depends only on `Microsoft.Extensions.Logging.Abstractions (10.0.0)`, with no native SNI DLLs and no `Azure.*` / `Microsoft.Identity.*` packages.

---

## 2. Feature Comparison vs `Microsoft.Data.SqlClient`

| Feature Category | Official `Microsoft.Data.SqlClient` (7.x / 8.0) | `Morion.SqlClient` (`1.0.1`) | Notes |
| --- | --- | --- | --- |
| **Target Framework & Platform** | .NET Framework / .NET 8–10 (Native/Managed SNI) | `.NET 10` (`net10.0`) pure Managed SNI | Removed legacy `.netfx`/`.unix` code; Windows Registry / Token APIs annotated with `[SupportedOSPlatformGuard]` |
| **Core ADO.NET** | `SqlConnection` / `SqlCommand` / `SqlBatch` / `SqlDataReader` / `SqlParameter` / `SqlClientFactory` | **Fully retained** | Includes sync/async, stored procedure `OUTPUT` / `ReturnValue`, `PrepareAsync`, `InfoMessage`, and `SqlException` |
| **Transport Layer (SNI)** | Windows Native SNI DLL + Managed SNI | **Pure Managed SNI** (`SniTcpHandle`, `SniNpHandle`, `Win32OverlappedPipeTransport`, `SslOverTdsStream`, `LocalDB`) | `LocalDB` uses `NativeLibrary` + `delegate* unmanaged[Cdecl]`; Windows Named Pipe supports OVERLAPPED IOCP and `FILE_SKIP_COMPLETION_PORT_ON_SUCCESS` |
| **MARS / Pooling / Retry** | MARS, `WaitHandleDbConnectionPool`, `ChannelDbConnectionPool`, `SqlConfigurableRetryFactory` | Retains **MARS, `WaitHandleDbConnectionPool`, `SqlRetryLogicBaseProvider`** | `ChannelDbConnectionPool` removed; retains standard `WaitHandle` pool and explicit `RetryLogicProvider`; all internal locks migrated to .NET 10 `System.Threading.Lock` |
| **Authentication** | SQL password, SSPI/Kerberos, AccessToken, Entra (`Azure.Identity` + dynamic Reflection discovery) | **SQL password, Managed SSPI (`NegotiateAuthentication`), `AccessToken` / `AccessTokenCallback`, explicit `SqlAuthenticationProvider.SetProvider`** | Removed `AzureExtensionLoader` dynamic loading and default Azure Token reflection discovery |
| **Transactions** | Local `SqlTransaction` + `System.Transactions` / DTC auto-enlistment | **Local `SqlTransaction` only** (`Commit` / `Save` / `Rollback`) | Removed DTC / `Transaction.Current` auto-enlistment; `EnlistTransaction(nonNull)` explicitly throws `NotSupportedException` |
| **Bulk Copy (`SqlBulkCopy`)** | `DbDataReader`, `IDataReader`, `DataTable`, `DataRow[]` | **Retains `DbDataReader` / `IDataReader` + new `[SqlRowSource]` SourceGen** | Removed `DataTable` / `DataRow[]` overloads in favor of zero-reflection `[SqlRowSource]` typed `DbDataReader` |
| **Table-Valued Parameters (TVP)** | `IEnumerable<SqlDataRecord>`, `DbDataReader`, `DataTable` | **Retains `IEnumerable<SqlDataRecord>` and `DbDataReader` (with `[SqlRowSource]`)** | Removed `DataTable` TVP path |
| **User-Defined Types (UDT)** | Runtime reflection (`Type.GetType` / `Assembly.Load` / `InvokeMember` / `BinaryFormatter`) | **`[SqlUdt]` / `[SqlUserDefinedType]` SourceGen + `[ModuleInitializer]` + `SqlUdtRegistry`** | Supports both `Format.UserDefined` (`IBinarySerialize`) and `Format.Native` with zero runtime reflection |
| **Advanced Data Types** | `SqlXml`, `SqlJson`, `SqlVector<float>`, `SqlVector<Half>`, `DateOnly`, `TimeOnly`, `SqlFileStream` | **Retains `SqlXml`, `SqlJson`, `SqlVector<float>`, `SqlVector<Half>`, `DateOnly`, `TimeOnly`** | Removed Windows FileTable `SqlFileStream`; SQL 2025 native `JSON` and `VECTOR(n)` verified |
| **Diagnostics & Logging** | `EventSource` / ETW, `DiagnosticListener`, EventLog, PerfCounters | **`ILogger` / `[LoggerMessage]` (`MorionSqlClientLogging.LoggerFactory`)** | Directly compatible with Serilog `4.3.0` (`SerilogLoggerFactory`) and standard `.NET` `ILoggerFactory` |
| **DataSet / Schema / Notifications** | `SqlDataAdapter`, `SqlCommandBuilder`, `SqlDependency`, `SqlNotificationRequest`, `GetSchema` | **Removed / `GetSchema` throws `NotSupportedException`** | `SqlDataReader.GetSchemaTable()` is retained (for Reader/TVP support) |
| **Always Encrypted / Enclave** | TCE column encryption, KeyStore Providers, VBS/SGX Enclave | **Removed** | Avoids crypto/enclave/dynamic KeyStore reflection bloat and AOT incompatibility |
| **Config Files & Design-Time Attributes** | `App.config` (`ConfigurationManager`), `TypeDescriptor`, `[TypeConverter]` | **Removed** | All `[TypeConverter]`, design-time serialization, and `RegexOptions.Compiled` usages removed |

---

## 3. API Differences and Exclusive Members

### 3.1 Removed Public Types and Members
- **Removed types**: `SqlDataAdapter`, `SqlCommandBuilder`, `SqlDependency`, `SqlNotificationRequest`, `SqlFileStream`, `SqlDataSourceEnumerator`, `SqlClientPermission` (.NET Core), Always Encrypted KeyStore Providers (`SqlColumnEncryptionCertificateStoreProvider`, `SqlColumnEncryptionCngProvider`, `SqlColumnEncryptionCspProvider`, `SqlColumnEncryptionKeyStoreProvider`), and Enclave-related types.
- **`SqlBulkCopy`**: Removed `WriteToServer(DataTable)`, `WriteToServer(DataTable, DataRowState)`, `WriteToServer(DataRow[])`, and their corresponding `WriteToServerAsync` overloads, retaining only `DbDataReader` and `IDataReader` overloads. (Note: the `SqlBulkCopyOptions.AllowEncryptedValueModifications` enum bit constant is retained, though encryption logic is removed.)
- **`SqlConnection`**: Removed Always Encrypted / Enclave static and instance members (`RegisterColumnEncryptionKeyStoreProviders`, `ColumnEncryptionKeyCacheTtl`, `ColumnEncryptionQueryMetadataCacheEnabled`, `ColumnEncryptionTrustedMasterKeyPaths`, `EnclaveAttestationUrl`, `AttestationProtocol`) as well as legacy `Statistics` / DiagnosticListener events.
- **`SqlCommand`**: Removed `ColumnEncryptionSetting`, `Notification`, and `NotificationAutoEnlist`.
- **`SqlParameter`**: Removed `ForceColumnEncryption` behavior and `DataTable` support as a `SqlDbType.Structured` value; removed `[TypeConverter(typeof(StringConverter))]` and `SqlParameterConverter`.
- **`SqlConnectionStringBuilder`**: Removed `ColumnEncryptionSetting`, `EnclaveAttestationUrl`, and `AttestationProtocol` properties; connection strings containing `Column Encryption Setting` (even `Disabled`), synonym `columnEncryption`, `Enclave Attestation Url`, or `Attestation Protocol` are rejected (`SqlConnectionStringBuilder` throws `NotSupportedException`; `SqlConnection` options parsing throws `ArgumentException`).
- **Always Encrypted Impact Scope**: TLS transport encryption (`Encrypt=Optional/Mandatory/Strict`, TDS 8.0, `TrustServerCertificate`, `ServerCertificate` pinning, `SqlConnection.EncryptionInfo`), TDE, SQL Auth / Managed SSPI / `AccessToken`, and server-side `ENCRYPTBYKEY` / `ENCRYPTBYCERT` are **unaffected**. Unencrypted tables and columns in the same database work normally. Because `FEATUREEXT_TCE` (`0x04`) is never sent during login, querying an Always Encrypted column returns raw ciphertext `varbinary` (`byte[]`), and writing or filtering an Always Encrypted column with plaintext parameters fails on SQL Server with **SQL Error 206** (`Operand type clash`).

### 3.2 Retained Override Signatures Throwing `NotSupportedException`
- `SqlConnection.EnlistTransaction(System.Transactions.Transaction transaction)`: throws `NotSupportedException` when passed a non-`null` distributed transaction (use local `BeginTransaction` / `BeginTransactionAsync` instead).
- `SqlConnection.GetSchema(...)` and `SqlConnection.GetSchemaAsync(...)`: throw `NotSupportedException` (query `sys.*` or `INFORMATION_SCHEMA.*` directly).

### 3.3 New Zero-Reflection and AOT APIs in `Morion.SqlClient`

> Core ADO.NET types refactored from upstream remain in `Microsoft.Data.SqlClient` / `Microsoft.Data.SqlTypes` / `Microsoft.SqlServer.Server`; the Morion extension APIs below live under the `Morion.SqlClient` namespace.

| API / Attribute | Namespace | Purpose |
| --- | --- | --- |
| `MorionSqlClientLogging.LoggerFactory` | `Morion.SqlClient` | Configures the global `ILoggerFactory` (accepts `new SerilogLoggerFactory(...)` directly) |
| `[SqlRowSource(TableName = ...)]` | `Morion.SqlClient` | Generates a strongly typed `<Type>DataReader : DbDataReader` for a POCO DTO |
| `[SqlColumn(columnName, Order = ...)]` | `Morion.SqlClient` | Specifies the target SQL column name and ordinal (`Order` ascending); also used for Micro-ORM POCO mapping |
| `[SqlColumnIgnore]` | `Morion.SqlClient` | Excludes a property or field from SQL writes and row materialization |
| `rows.ToSqlDataReader()` / `bulkCopy.WriteToServerAsync(rows)` | `<DTO Namespace>` | Extension methods emitted by `SqlRowSourceGenerator` for `SqlBulkCopy` and `DbDataReader` TVPs |
| `[SqlUdt]` / `[SqlUserDefinedType]` | `Morion.SqlClient` / `Microsoft.SqlServer.Server` | Emits zero-reflection compile-time serialization and registers it in `SqlUdtRegistry` via `[ModuleInitializer]` |
| `SqlUdtRegistry` / `SqlUdtRegistration` | `Morion.SqlClient` | Zero-reflection UDT lookup (`TryGet`, `TryGetByName(ReadOnlySpan<char>)` with `[dbo].[Type]` / `[Db].[dbo].[Type]` bracket support, `GetRequired`) and re-entrant zero-alloc Span/Stream serialization (`TrySerialize`, `Deserialize<T>(ReadOnlySpan<byte>)`) |
| `MorionSqlExtensions` (`Query*`, `QueryInto*`, `QueryEachAsync`, `QueryAggregateAsync`, `QueryUnbufferedAsync<T>`, `QueryFirst*`, `QuerySingle*`, `Execute*`, `ExecuteScalar*`, `QueryMultiple*`) | `Morion.SqlClient` | Built-in zero-reflection Micro-ORM extension methods, automatically redirected at compile time by C# Interceptors (`[InterceptsLocation]`) to strongly typed materializers, `Span<T>` / `Memory<T>` (`ValueTask<int>`) / sink fused fast paths, and slot-pooled parameter binders |
| `SqlGridReader` | `Morion.SqlClient` | Strongly typed multi-result-set reader for `QueryMultiple` / `QueryMultipleAsync` (supports `Read*<T>`, `ReadUnbufferedAsync<T>`, output parameter write-back, and returning pooled `SqlCommand` on dispose) |
| `SqlDynamicParameters` | `Morion.SqlClient` | Zero-reflection dynamic parameter bag with pre-sizing (`new SqlDynamicParameters(capacity)`), bounded-capacity `Clear()` reuse, concurrent-safe input-only `ApplyTo`, `Input` / `Output` / `InputOutput` / `ReturnValue`, `AddTvp`, `AddJson`, `AddVector`, `Get<T>` / `TryGet<T>` |
| `SqlDataReader` SQL 2025 Zero-Alloc Extensions (`TryGetJsonUtf8Span`, `GetJsonUtf8Memory`, `TryCopyVector<T>`) | `Microsoft.Data.SqlClient` | Scratch-backed zero-allocation reads for SQL Server 2025 `JSON` UTF-8 bytes and `VECTOR` elements (`float` / `Half`) |
| `[SqlMap]` / `[SqlConstructor]` / `[SqlParam]` / `[MorionSqlAot]` | `Morion.SqlClient` | Controls open-generic `[ModuleInitializer]` registration, constructor selection, parameter `SqlDbType`/`Size`/`Precision`/`Scale`/`Direction`/TVP `TypeName`, and interceptor opt-out |
| `SqlRowMapperRegistry` / `ISqlRowMaterializer<T>` | `Morion.SqlClient` | Zero-reflection materializer registry used by unintercepted open-generic wrappers or `[MorionSqlAot(false)]` call sites |

### 3.4 Key Behavioral Notes
- **`SqlDataReader.GetSchemaTable()`**: To eliminate .NET 10 Trim analyzer `IL2111` warnings triggered by `typeof(System.Type)` (without using `[UnconditionalSuppressMessage]`), the `DataColumn` definition declares its column type as `typeof(object)` while every row still stores the actual `Type` instance (`row["DataType"] as Type` remains fully compatible).
- **`SqlConnectionOptions` / `SqlConnectionStringBuilder`**: Keyword and synonym lookup tables are generated at compile time by `ConnectionStringKeywordGenerator` as immutable `FrozenDictionary` instances.
- **SQL 2025 Vector support & SIMD**: Both `SqlVector<float>` and `SqlVector<Half>` are fully supported on the client side (`SqlVector<Half>` widening uses cross-platform `Vector256`/`Vector128` SIMD bit-exact IEEE 754 Half-to-Single conversion backed by `ArrayPool<float>.Shared`); testing against SQL Server 2025 LocalDB (`17.0.4025.3`) shows the server currently accepts only default `float32` `VECTOR(n)` (creating a table with `VECTOR(n, float16)` returns SQL Error 195). The default `VectorTypeSupport` is `SqlVectorTypeSupport.V2` (for older servers or explicit `v1`, specify `Vector Type Support=v1` in the connection string).
- **Synchronization & RAII scopes**: All internal synchronization uses .NET 10 `System.Threading.Lock`, and SNI diagnostic scopes use zero-allocation `readonly ref struct` wrappers.

---

## 4. `Morion.SqlClient.SourceGen` Compile-Time Diagnostics (`MSQL001`–`006`)

| Rule ID | Severity | Description |
| --- | --- | --- |
| `MSQL001` | Error | Unsupported `[SqlUdt]` / `[SqlUserDefinedType]` configuration |
| `MSQL002` | Error | Unsupported `[SqlRowSource]` type configuration |
| `MSQL003` | Warning | Call site cannot be intercepted at compile time (e.g., open generic `<T>` or inside an Expression Tree); falls back to `SqlRowMapperRegistry` at runtime. Add `[MorionSqlAot(false)]` to opt out explicitly |
| `MSQL004` | Error | Unsupported or inaccessible parameter type (e.g., opaque `object`, `dynamic`, bare scalar value, or `private`/`file` type) |
| `MSQL005` | Error | Query result type `T` is abstract/an interface, has no constructible path, or is an inaccessible `private`/`file` type |
| `MSQL006` | Error | Invalid `[SqlMap]`, `[SqlConstructor]`, `[SqlParam]`, or `[SqlColumn]` configuration (e.g., duplicate `[SqlConstructor]`, `Direction=Output` on a read-only/value type, or TVP missing `TypeName`) |

---

## 5. Serilog `4.3.0` Internal Logging Integration

Register a standard `ILoggerFactory` via `MorionSqlClientLogging.LoggerFactory`. When disabled, checks reduce to a single inlined boolean guard with zero allocations:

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

## 6. Core ADO.NET: `SqlBatch`, Local Transactions, and MARS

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

## 7. Zero-Reflection `SqlBulkCopy` and `DbDataReader` TVP with `[SqlRowSource]`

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

// 1) Zero-reflection SqlBulkCopy (using the SourceGen-emitted WriteToServerAsync extension)
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) Zero-reflection TVP (convert directly to DbDataReader for SqlDbType.Structured)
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

## 8. Zero-Reflection UDTs with `[SqlUdt]` and `[SqlUserDefinedType]`

At compile time, `SqlUdtGenerator` emits a `[ModuleInitializer]` that registers types into `SqlUdtRegistry`—no `Assembly.Load` or `InvokeMember` required:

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

// Zero-allocation span serialization/deserialization and bracketed SQL name lookup
Span<byte> udtBuf = stackalloc byte[64];
var coord = new GeoCoordUdt { Latitude = 25.0330, Longitude = 121.5654 };
if (SqlUdtRegistry.TrySerialize(coord, udtBuf, out int bytesWritten))
{
    GeoCoordUdt roundTripped = SqlUdtRegistry.Deserialize<GeoCoordUdt>(udtBuf[..bytesWritten]);
}

// FrozenDictionary alternate lookup accepts ReadOnlySpan<char> including [dbo].[Name] and [Db].[dbo].[Name] with 0 B allocation
bool registered = SqlUdtRegistry.TryGetByName("[AppDb].[dbo].[GeoCoordUdt]".AsSpan(), out SqlUdtRegistration? reg);
```

> Thread-static `IBinarySerialize` codecs in `SqlUdtReusableCodecs` use take-and-return slot ownership with a 64 KB retention cap (oversized payloads fall back to `ArrayPool<byte>.Shared`), so nested/re-entrant UDT serialization inside another UDT's `Write`/`Read` is safe while steady-state non-nested calls allocate 0 bytes.

---

## 9. SQL Server 2025 Native `JSON` and `VECTOR`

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
    // Standard ADO.NET typed wrappers
    SqlJson doc = r.GetSqlJson(0);
    SqlVector<float> vec = r.GetSqlVector<float>(1);

    // Zero-allocation hot-path APIs (UTF-8 span valid until next Read/column access; vector copied into caller buffer)
    if (r.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8Json))
    {
        // Parse directly with Utf8JsonReader without string allocation
    }
    Span<float> vecBuf = stackalloc float[3];
    if (r.TryCopyVector(1, vecBuf, out int dimensions))
    {
        // Consume vecBuf[..dimensions] directly
    }
}
```

---

## 10. Built-in Zero-Reflection Interceptor Micro-ORM Guide

`Morion.SqlClient` includes a built-in zero-reflection Interceptor Micro-ORM under the `Morion.SqlClient` namespace supporting CRUD, streaming, multiple result sets, `IN` expansion, TVPs, and output parameters. At compile time, C# `[InterceptsLocation]` generates strongly typed binders and materializers (featuring connection-scoped `SqlCommand` pooling, slot-pooled parameters, immutable `SchemaToken` atomic caching, and stateless non-`async` streaming).

### 10.1 Basic Queries, Scalar Writes, and `IN @Ids` Expansion

```csharp
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

public enum OrderState { Pending = 0, Paid = 1 }

[SqlMap] // Optional: also emits ISqlRowMaterializer<T> and registers it via [ModuleInitializer] in SqlRowMapperRegistry
public sealed record OrderDto(
    int Id,
    [property: SqlColumn("OrderCode")] string Code,
    decimal TotalAmount,
    OrderState State);

public sealed record AiDocRow(SqlJson DocJson, SqlVector<float> Emb);

await using var conn = new SqlConnection(cs);

// 1) ExecuteScalarAsync<long> + anonymous parameters (handles SCOPE_IDENTITY() decimal -> long conversion automatically)
long newId = await conn.ExecuteScalarAsync<long>(
    "INSERT INTO dbo.Orders(OrderCode, TotalAmount, State) VALUES (@Code, @Amt, @State); SELECT SCOPE_IDENTITY();",
    new { Code = "ORD-1001", Amt = 299.50m, State = OrderState.Paid });

// 2) Parameterized IN @Ids expansion + positional record mapping (empty collections rewrite safely to SELECT CAST(NULL AS INT) WHERE 1=0)
int[] ids = [1, 2, 3];
List<OrderDto> orders = await conn.QueryAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id IN @Ids ORDER BY Id;",
    new { Ids = ids });

// 3) Single-row lookup and uniqueness check
OrderDto? first = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id = @Id;",
    new { Id = newId });
OrderDto single = await conn.QuerySingleAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE Id = @Id;",
    new { Id = newId });

// 4) Stateless unbuffered IAsyncEnumerable<T> streaming (paired with TryReadRowSyncFast + SqlOrmUnbufferedQuery)
await foreach (OrderDto row in conn.QueryUnbufferedAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders ORDER BY Id;"))
{
    // Early break still guarantees disposing SqlDataReader and returning the pooled SqlCommand
}
```

### 10.2 POCO Mapping, `[SqlConstructor]`, `[SqlColumn]`, and ValueTuple / Tuple Results

- **Supported target types**: scalars (`bool`/`byte`/`short`/`int`/`long`/`float`/`double`/`decimal`/`string`/`char`/`Guid`/`DateTime`/`DateTimeOffset`/`DateOnly`/`TimeOnly`/`TimeSpan`/`byte[]`, `Enum`, `SqlJson`, `SqlXml`, `SqlVector<float>`, `SqlVector<Half>`, UDT), `ValueTuple` `(int Id, string Name)`, POCO classes, `struct`, `record`, and `readonly record struct`.
- **`[SqlConstructor]`**: when a class has multiple constructors, mark the materialization constructor with `[SqlConstructor]`; remaining public properties (including `required`, `init`, and public fields) are bound afterward.
- **`[SqlColumn]` / `[SqlColumnIgnore]`**: maps column names case-insensitively or excludes computed properties from being read from the result set.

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

// Map directly to a C# tuple without defining a DTO type
var summary = await conn.QueryFirstAsync<(int Count, decimal Sum)>(
    "SELECT COUNT(*), ISNULL(SUM(TotalAmt), 0) FROM dbo.Invoices;");
```

### 10.3 `QueryMultipleAsync` and `SqlGridReader` Multiple Result Sets

```csharp
await using SqlGridReader grid = await conn.QueryMultipleAsync(
    "SELECT COUNT(*) FROM dbo.Orders; SELECT Id, OrderCode, TotalAmount, State FROM dbo.Orders WHERE TotalAmount >= @MinAmt;",
    new { MinAmt = 100m });

int totalCount = await grid.ReadFirstAsync<int>();
await foreach (OrderDto item in grid.ReadUnbufferedAsync<OrderDto>())
{
    // Sequentially read the second result set
}
```

### 10.4 Zero-Allocation Buffer & Sink Queries (`QueryInto`, `QueryIntoAsync`, `QueryEachAsync`, `QueryAggregateAsync`)

For steady-state hot paths where even the result `List<T>` allocation should be avoided, use the caller-owned buffer and fused sink overloads (all intercepted at compile time by `Morion.SqlClient.SourceGen`):

```csharp
[SqlMap]
public readonly record struct MetricRow(int Id, long Score);

// 1) Synchronous Span<T> fill (stackalloc, array slice, or ArrayPool<T>.Shared)
Span<MetricRow> stackBuf = stackalloc MetricRow[64];
int syncCount = conn.QueryInto(
    "SELECT TOP (64) Id, Score FROM dbo.Metrics WHERE GroupId = @g;",
    stackBuf,
    new { g = 1 });
ReadOnlySpan<MetricRow> filled = stackBuf[..syncCount];

// 2) Asynchronous Memory<T> fill returning ValueTask<int> (PoolingAsyncValueTaskMethodBuilder)
// IMPORTANT: ValueTask<int> must be awaited directly once — never await multiple times,
// concurrently, or call .GetAwaiter().GetResult() before completion.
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

// 3) Append into a caller-reused List<T> (sync & async)
var reusableList = new List<MetricRow>(128);
reusableList.Clear();
int appended = await conn.QueryIntoAsync("SELECT Id, Score FROM dbo.Metrics WHERE GroupId = @g;", reusableList, new { g = 1 });

// 4) Zero-closure per-row callback and single-state-machine fused aggregation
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

> **Overflow & Recovery**: If a query returns more rows than `destination.Length` in `QueryInto(Span<T>)` or `QueryIntoAsync(Memory<T>)`, an `ArgumentException` is thrown after safely draining/disposing the internal `SqlDataReader` and returning the pooled `SqlCommand`, leaving the `SqlConnection` immediately reusable for subsequent queries.

### 10.5 `[SqlParam]`, TVPs, `ValueTuple` Parameters, and `SqlDynamicParameters`

```csharp
// 1) Strongly typed POCO + [SqlParam] for exact control over type, size, precision, Output write-back, and TVP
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

// 2) Fully dynamic parameter composition with SqlDynamicParameters (zero reflection, NativeAOT compatible)
// Pre-size capacity to avoid List resizing; call Clear() between sequential calls to reuse the bag (capped at 64).
var dp = new SqlDynamicParameters(capacity: 6)
    .Add("@InputVal", 7)
    .Add("@OptionalNote", null, dbType: SqlDbType.NVarChar) // automatically sized to 4000 to avoid SQL plan-cache splits
    .Add("@Doubled", dbType: SqlDbType.Int, direction: ParameterDirection.Output)
    .Add("@Ret", dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue)
    .AddJson("@Payload", "{\"tag\":\"v2\"}")
    .AddVector("@Vec", new float[] { 0.25f, 0.75f, 0.0f })
    .AddTvp("@Lines", "dbo.OrderLineTvp", rows.ToSqlDataReader());

// Works for both ExecuteAsync and all Query* / QueryFirst* / QueryInto* / QueryEachAsync / QueryAggregateAsync calls
// (the internal SqlDataReader is always drained and disposed before OUTPUT / ReturnValue values are read back).
await conn.ExecuteAsync("dbo.usp_ProcessOrder", dp, commandType: CommandType.StoredProcedure);
int doubled = dp.Get<int>("@Doubled");
int retCode = dp.Get<int>("@Ret");
```

> **Concurrency Note for `SqlDynamicParameters`**: Input-only `SqlDynamicParameters` instances do not mutate internal state during `ApplyTo` / `ReadBackFrom` and can be safely shared concurrently across threads or MARS queries. Bags containing `Output`, `InputOutput`, or `ReturnValue` parameters write results back into the bag and must not be shared concurrently across in-flight executions.

### 10.6 Opting Out of Interception (`[MorionSqlAot(false)]`) and Open-Generic Fallback (`SqlRowMapperRegistry`)

When writing a shared open-generic repository method (for example, `Task<List<T>> FetchAsync<T>(...)`), the compiler cannot know the concrete `T` at the call site inside the generic method and emits `MSQL003`. In that case:
1. Annotate every DTO type that may be passed in with `[SqlMap]` (or register it manually at startup via `SqlRowMapperRegistry.Register<T>(...)`), so the compiler emits a `[ModuleInitializer]` registering a zero-reflection materializer;
2. Pass parameters using `SqlDynamicParameters`, `SqlParameter`, `IEnumerable<SqlParameter>`, or `IReadOnlyDictionary<string, object?>`;
3. To suppress `MSQL003` and explicitly route a method or class through `SqlRowMapperRegistry`, decorate it with `[MorionSqlAot(false)]`.
