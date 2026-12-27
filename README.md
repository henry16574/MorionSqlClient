<p align="center">
  <img src="docs/assets/morion_sqlclient_banner.png" alt="Morion SqlClient Banner" width="100%" />
</p>

<p align="center">
  <strong>English</strong> | <a href="README.zh-TW.md">繁體中文</a> | <a href="https://www.nuget.org/packages/Morion.SqlClient/">NuGet</a> | <a href="docs/USAGE_GUIDE.md">Usage &amp; Migration Guide</a> | <a href="docs/BENCHMARKS_AND_TESTS.md">Benchmarks &amp; Verification</a> | <a href="https://henry16574.github.io/MorionSqlClient/">Documentation Website</a> | <a href="https://henry16574.github.io/MorionSqlClient/tutorials.html">Tutorials &amp; Migration</a> | <a href="https://henry16574.github.io/MorionSqlClient/benchmarks.html">Interactive Benchmarks</a> | <a href="https://henry16574.github.io/MorionSqlClient/api.html">API Reference</a> | <a href="UPSTREAM_BASE.txt">Upstream Provenance</a>
</p>

<div align="center">
<table>
  <tr>
    <td><a href="https://www.nuget.org/packages/Morion.SqlClient/"><img alt="NuGet Version" src="https://img.shields.io/nuget/v/Morion.SqlClient?style=flat-square&amp;logo=nuget&amp;logoColor=white&amp;label=NuGet&amp;color=004880" /></a></td>
    <td><a href="https://www.nuget.org/packages/Morion.SqlClient/"><img alt="NuGet Downloads" src="https://img.shields.io/nuget/dt/Morion.SqlClient?style=flat-square&amp;logo=nuget&amp;logoColor=white&amp;label=Downloads&amp;color=06B6D4" /></a></td>
    <td><img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" /></td>
    <td><img alt="NativeAOT Zero Warnings" src="https://img.shields.io/badge/NativeAOT-Zero%20Warnings-2DD4BF?style=flat-square" /></td>
    <td><img alt="Pure Managed SNI" src="https://img.shields.io/badge/SNI-Pure%20Managed-0EA5E9?style=flat-square" /></td>
    <td><a href="LICENSE"><img alt="License MITNC-1.0" src="https://img.shields.io/badge/license-MITNC--1.0-38BDF8?style=flat-square" /></a></td>
    <td><img alt="Built with Gemini Neon" src="https://img.shields.io/badge/Built%20with-Gemini%20Neon-8E75B2?style=flat-square&logo=googlegemini&logoColor=white" /></td>
    <td><a href="https://ko-fi.com/morionl"><img alt="Support .Morion. ❤️" src="https://img.shields.io/badge/Support%20.Morion.%20%E2%9D%A4%EF%B8%8F-FF5E5B?style=flat-square&logo=ko-fi&logoColor=white" /></a></td>
  </tr>
</table>
</div>

# Morion SqlClient

**Morion SqlClient** (`Morion.SqlClient` NuGet package) is a **pure managed SNI, zero-reflection, NativeAOT zero-warning** .NET 10 ADO.NET SQL Server driver refactored from [`dotnet/SqlClient`](https://github.com/dotnet/SqlClient) (`release/8.0`), featuring bundled Roslyn incremental source generators (`Morion.SqlClient.SourceGen`), a built-in zero-reflection Interceptor Micro-ORM, SQL Server 2025 native `JSON` / `VECTOR` support, and `Microsoft.Extensions.Logging` / Serilog integration.

Built with `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<IsAotCompatible>true</IsAotCompatible>`, and full Trim/AOT/SingleFile analyzers (`TrimMode=full`) with zero native SNI DLLs, depending only on `Microsoft.Extensions.Logging.Abstractions (10.0.0)`.

> [!NOTE]
> **Verified on Windows (`win-x64`, `.NET 10.0.16`) against SQL Server 2022 Express (Named Pipes & TCP+TLS) and SQL Server 2025 LocalDB (`17.0.4025.3`). Core ADO.NET types remain in `Microsoft.Data.SqlClient` while Morion extensions live in `Morion.SqlClient`. Legacy DTC (`EnlistTransaction`), `DataTable` BulkCopy/TVP, `GetSchema`, and Always Encrypted / Enclave are intentionally removed for zero-reflection NativeAOT.**

---

## NuGet Packages (`v1.0.2`)

The distributable library uses version **`1.0.2`** under the **MIT + NO CLAUDE License (`MITNC-1.0`)**.

| Package | TFM | `unsafe` | DLL Size | Description | Install (`v1.0.2`) |
| :--- | :--- | :--- | ---: | :--- | :--- |
| **[`Morion.SqlClient`](https://www.nuget.org/packages/Morion.SqlClient/)** | `net10.0` | `true` | `1.68 MB` | Pure-managed SNI ADO.NET SQL Server driver (`Microsoft.Data.SqlClient`), built-in zero-reflection Interceptor Micro-ORM (`Morion.SqlClient`), SQL Server 2025 `JSON`/`VECTOR` (with SIMD `SqlVector<Half>` widening), and `buildTransitive/Morion.SqlClient.props` (`InterceptorsNamespaces` auto-configuration); depends only on `Microsoft.Extensions.Logging.Abstractions` | `dotnet add package Morion.SqlClient --version 1.0.2` |
| **`Morion.SqlClient.SourceGen`** *(bundled)* | `netstandard2.0` | `false` | `344 KB` | Compile-time Roslyn incremental source generators (`[InterceptsLocation]` Micro-ORM binders/materializers & `QueryInto`/`QueryAggregateAsync` fused paths, `[SqlRowSource]` typed readers, `[SqlUdt]` `[ModuleInitializer]` registry, `FrozenDictionary` connection string keywords, `MSQL001`–`006` diagnostics) | *(Bundled in `Morion.SqlClient`)* |

> **Release DLL & NativeAOT footprint:** Core `Morion.SqlClient.dll` is **1.68 MB** (`1,761,280 bytes`; `7` namespaces, `109` public types, `1,268` public members) with **0 native SNI binaries**; bundled compile-time analyzer `Morion.SqlClient.SourceGen.dll` is `344 KB` (`352,256 bytes`). Self-contained `win-x64` NativeAOT publish (`TrimMode=full`) outputs a single **14.46 MB** (`15,158,272` bytes) `.exe` (`Bench.Aot`; `AotSmoke` is `14.50 MB`) including the full .NET 10 runtime.

---

## Architecture & Core Capabilities

- **Compatible Namespace Separation (`Microsoft.Data.SqlClient` / `Morion.SqlClient`)**: Core ADO.NET types (`SqlConnection`, `SqlCommand`, `SqlDataReader`, `SqlBulkCopy`, `SqlBatch`) retain `Microsoft.Data.SqlClient`, while Morion extensions (`[SqlMap]`, `[SqlRowSource]`, `[SqlUdt]`, `MorionSqlExtensions`, `SqlGridReader`, `SqlDynamicParameters`) live in `Morion.SqlClient`.
- **Pure Managed SNI & Transport Hot Paths**: Implements Win32 OVERLAPPED Named Pipes (`Win32OverlappedPipeTransport` with direct Win32 event `SyncIo`, multi-slot concurrent writes, POH pinned buffers, and zero-copy contiguous `SMUX_DATA` slice delivery for MARS), `SocketDirectTransport` (reusable SAEA direct TCP/TLS), and `NativeLibrary` + `delegate* unmanaged[Cdecl]` LocalDB integration.
- **High-Concurrency Pooling, Async Open, Transactions & MARS**: Features .NET 10 `System.Threading.Lock` across all internal synchronization points, zero-allocation `readonly ref struct` SNI scopes, user-mode fast connection pooling (parallel burst creation, FIFO saturated-pool head-peek without kernel waiter starvation, bounded idle-worker linger, and direct async handoff), single-TCS `SqlConnection.OpenAsync`, true-async `SqlTransaction` (sync-completion `ValueTask` fast path), sticky timeout timers, `SqlBatch`, and MARS multiplexing with an expanded sliding receive window (`INITIAL_RECEIVE_WINDOW=16`, `ACK_THRESHOLD=8`).
- **Built-in Zero-Reflection Interceptor Micro-ORM (`Morion.SqlClient`)**: Automatically redirects queries at compile time via `[InterceptsLocation]` to strongly typed binders and materializers, with elastic pooled command/parameter slots (up to 256 slots + expanded SQL & homogeneous indexed parameter-list caches for `IN @Ids`), `SqlGridReader`, reusable pre-sized `SqlDynamicParameters` (`Clear()` & concurrent read-only input safety), stateless `IAsyncEnumerable<T>` `QueryUnbufferedAsync`, zero-alloc `QueryInto(Span<T>)` / `QueryIntoAsync(Memory<T>)` (`ValueTask<int>`) / `QueryEachAsync` / fused `QueryAggregateAsync`, and `[SqlMap]` / `SqlRowMapperRegistry` open-generic fallback.
- **Compile-Time Source Generators (`Morion.SqlClient.SourceGen`)**: Strictly incremental Roslyn generators (`EquatableArray` value models, zero `ISymbol`/`SyntaxNode` leaks) emitting `[SqlRowSource]` strongly typed `DbDataReader` implementations for `SqlBulkCopy` and TVP, zero-boxing re-entrant `[SqlUdt]` / `[SqlUserDefinedType]` (`Format.UserDefined` & `Format.Native`) `[ModuleInitializer]` registrations with zero-alloc `FrozenDictionary` `ReadOnlySpan<char>` lookup (including bracketed `[Db].[dbo].[Type]` names), immutable `FrozenDictionary` connection string keyword parsing, and `MSQL001`–`006` diagnostics.
- **SQL Server 2025 Native `JSON` & `VECTOR` Zero-Alloc APIs**: Supports `SqlJson`, `SqlVector<float>`, and `SqlVector<Half>` (with cross-platform `Vector256`/`Vector128` SIMD bit-exact Half-to-Single widening) alongside scratch-backed `TryGetJsonUtf8Span`, `GetJsonUtf8Memory`, and `TryCopyVector<T>` APIs.
- **Native `ILogger` & Serilog Diagnostics**: Structured `[LoggerMessage]` diagnostics via `MorionSqlClientLogging.LoggerFactory`, directly compatible with Serilog `4.3.0` (`SerilogLoggerFactory`) and reducing to a single inlined boolean guard when disabled.

See [Usage & Migration Guide](docs/USAGE_GUIDE.md), [Benchmarks & Verification](docs/BENCHMARKS_AND_TESTS.md), and the interactive [Documentation Website](https://henry16574.github.io/MorionSqlClient/) ([Tutorials](https://henry16574.github.io/MorionSqlClient/tutorials.html) · [Benchmarks](https://henry16574.github.io/MorionSqlClient/benchmarks.html) · [API Reference](https://henry16574.github.io/MorionSqlClient/api.html)) for full details.

---

## Verification Status & Known Limitations

| Environment / Suite | Status |
| :--- | :--- |
| **Windows (`win-x64` Release Build)** | Verified — 0 warnings across all 8 solution projects (`IsAotCompatible=true`, Trim/AOT/SingleFile analyzers, `TreatWarningsAsErrors=true`). |
| **NativeAOT Live Smoke (`Morion.SqlClient.AotSmoke`)** | Verified — `16 / 16` passed (`Exit 0`) as a single `win-x64` `PublishAot=true` + `TrimMode=full` `.exe` (`14.50 MB`, `0` IL warnings; Serilog `4.3.0` emitted `3,833` SqlClient events). |
| **Unit, SourceGen & Live Integration (`Morion.SqlClient.OrmTests`)** | Verified — `1,080 / 1,080` passed (`0` failed, `0` skipped; covers ORM materialization, Roslyn `CSharpGeneratorDriver` & incremental cache verification across all 5 generators, `MSQL003`–`006`, zero-GC/pooling & `QueryInto(Span/Memory)` hot paths, fused async `OUTPUT`/`ReturnValue` read-back, overflow & cancellation recovery, zero-alloc buffered `DisposeAsync` fast path, re-entrant UDT codecs & bracketed SQL name lookup, `SqlVector<Half>` 65,536-pattern SIMD bit-exactness, TLS encryption info, Always Encrypted rejection, cross-platform checks, transport layer, Pass 1–5 regression suites, and concurrency stress). |
| **Double-Blind Oracle Parity (`Morion.SqlClient.OracleTests`)** | Verified — `29 / 29` passed (`0` failed; in-process `extern alias` comparison against official `Microsoft.Data.SqlClient 7.1.2`). |
| **Dual-Driver End-to-End Parity (`Morion.SqlClient.FullFeatureDemo`)** | Verified — `12 / 12` suites, `82 / 82` `[MATCH]`, `0` `[DIFF]` (Serilog `5,010` events). |
| **Linux (`linux-x64`, WSL Ubuntu 24.04, `.NET 10.0.405`, OpenSSL 3.0.13, `clang` 18.1.3)** | Full NativeAOT + live SQL Server 2022 Express & 2025 LocalDB (`17.0.4025.3`) verified over TCP+TLS bridge — Full 8-project build `0` warnings; **NativeAOT ELF publish (`PublishAot=true`, `TrimMode=full`) `0` IL warnings**: `AotSmoke` (`15,395,864` bytes / `14.68 MiB`, `0` native SNI `.so`, `16 / 16` live scenarios passed in `978 ms`, `3,451` Serilog driver events) and `Bench.Aot` (`15,579,768` bytes / `14.86 MiB`); `OrmTests`: `427` passed, `1` skipped (`NonTlsLocalDbConnectionString` TLS-on-TCP gate), `0` failed (post-fix non-live regression: `289` passed, `140` skipped, `0` failed, `429` total); `OracleTests`: `19 / 19` passed (non-live: `11` passed, `8` skipped, `0` failed); `FullFeatureDemo` (Linux JIT vs Official `7.1.2`): `12 / 12` suites, `82 / 82` `[MATCH]`, `0` `[DIFF]` (`4,539` Serilog events). macOS remains unverified. |
| **Android (`net10.0-android`, API 36, `android-x64` & `android-arm64`)** | Verified via `./scripts/test-android.sh` & KVM Android 16 (API 36) `x86_64` emulator — **AOT + full trim (`RunAOTCompilation=true`, `TrimMode=full`) `0` warnings, `0` native SNI `.so`**: `android-x64` APK `7,472,883` bytes (`7.13 MiB`) and `android-arm64` APK `7,198,631` bytes (`6.86 MiB`, `libaot-Morion.SqlClient.dll.so` = `385,072` bytes). Live `Morion.SqlClient.AndroidSmoke`: **`18 / 18` scenarios passed** in `5,016 ms` (`6,917 ms` incl. cold start) against SQL Server 2022 Express & 2025 LocalDB (`17.0.4025.3`), incl. Android `SslStream.JavaProxy` TLS (`Mode=Full`, `Protocol=Tls12`, `Cipher=49200`), untrusted cert rejection, Always Encrypted rejection, pooling, MARS, BulkCopy, TVP, `SqlXml`, SQL 2025 `JSON`/`VECTOR`, UDT, Serilog (`3,565` events), and Micro-ORM Interceptors. (Fixed `SniCommon.CaptureNegotiatedTlsParameters` to defer `NegotiatedCipherSuite`/`SslProtocol` capture until handshake completion on Android.) |

For detailed benchmark logs, percentiles, and suite breakdowns, see [Benchmarks & Verification](docs/BENCHMARKS_AND_TESTS.md).

### Transport & Protocol Matrix

| Transport / Capability | Scope | Status / Notes |
| :--- | :--- | :--- |
| **Windows Named Pipes (`np:`)** | Win32 OVERLAPPED IOCP (`Win32OverlappedPipeTransport`), direct event `SyncIo`, POH buffers & zero-copy MARS `SMUX_DATA` | Verified on SQL Server 2022 Express |
| **TCP + TLS (`tcp:`)** | `SocketDirectTransport` (reusable SAEA) + `SslOverTdsStream` (`Encrypt=Mandatory`, `ConnectionEncryptionInfo`) | Verified on Windows (`W2` & live suites) |
| **SQL Server LocalDB** | `NativeLibrary` + `delegate* unmanaged[Cdecl]` (`SqlUserInstance.dll`) | Verified on SQL Server 2025 LocalDB (`17.0.4025.3`) |
| **Authentication** | SQL password, Managed SSPI (`NegotiateAuthentication`), `AccessToken` / `AccessTokenCallback`, explicit `SqlAuthenticationProvider.SetProvider` | Verified; Entra dynamic `Azure.Identity` discovery intentionally removed |

### Intentional AOT Removals & Constraints

- **No `DataTable` / `DataSet` / `SqlDataAdapter` / `GetSchema`**: Removed in favor of zero-reflection `[SqlRowSource]` typed `DbDataReader` and direct `sys.*` / `INFORMATION_SCHEMA.*` queries (`SqlDataReader.GetSchemaTable()` is retained).
- **Local Transactions Only**: Local `SqlTransaction` (`Commit` / `Save` / `Rollback`) is supported; `System.Transactions` / DTC auto-enlistment is removed (`EnlistTransaction(nonNull)` throws `NotSupportedException`).
- **No Always Encrypted / Enclave / `SqlFileStream`**: Removed to eliminate crypto/KeyStore dynamic reflection and native runtime bloat.
- **SQL Server 2025 `VECTOR`**: Client supports `SqlVector<float>` and `SqlVector<Half>` (`VectorTypeSupport=V2` default); SQL Server 2025 LocalDB (`17.0.4025.3`) currently accepts `float32` `VECTOR(n)` on the server side.

---

## Quick Start

### 1. Built-in Zero-Reflection Interceptor Micro-ORM & Stateless Streaming

```csharp
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

// Zero boilerplate: referencing Morion.SqlClient imports buildTransitive/Morion.SqlClient.props,
// automatically configuring InterceptorsNamespaces (Morion.SqlClient.Interceptors).

[SqlMap]
public sealed record OrderDto(int Id, [property: SqlColumn("OrderCode")] string Code, decimal TotalAmount);

await using var conn = new SqlConnection(@"Server=np:\\.\pipe\sql\query;Database=AppDb;Integrated Security=True;TrustServerCertificate=True;");

// Built-in zero-reflection Interceptor Micro-ORM
OrderDto? order = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id = @id;",
    new { id = 42 });

// Stateless zero-buffer IAsyncEnumerable<T> streaming
await foreach (OrderDto row in conn.QueryUnbufferedAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount FROM dbo.Orders ORDER BY Id;"))
{
    // High-throughput row processing
}
```

### 2. Zero-Reflection `SqlBulkCopy` / TVP (`[SqlRowSource]`) & UDT (`[SqlUdt]`)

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

// 1) Zero-reflection SqlBulkCopy via SourceGen-emitted WriteToServerAsync extension
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) Zero-reflection TVP via SourceGen-emitted ToSqlDataReader()
await using var tvpCmd = new SqlCommand("dbo.usp_AggregateOrderLines", conn) { CommandType = CommandType.StoredProcedure };
SqlParameter p = tvpCmd.Parameters.Add("@Rows", SqlDbType.Structured);
p.TypeName = "dbo.OrderLineTvp";
using var tvpReader = rows.ToSqlDataReader();
p.Value = tvpReader;

// 3) Zero-reflection UDT auto-registered into SqlUdtRegistry via [ModuleInitializer]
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

### 3. SQL Server 2025 Native `JSON` / `VECTOR` (Zero-Alloc) & Serilog Logging

```csharp
using System;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

// Attach Serilog (zero-allocation single boolean check when disabled)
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

## Benchmark Summary (vs Official `Microsoft.Data.SqlClient 7.1.2`)

Explore all suites interactively in **[Interactive Benchmarks](https://henry16574.github.io/MorionSqlClient/benchmarks.html)** or read the full Markdown breakdown in **[Benchmarks & Verification](docs/BENCHMARKS_AND_TESTS.md)**.

<p align="center">
  <img src="docs/assets/benchmark_speedup_en.svg" alt="Morion SqlClient vs Official Microsoft.Data.SqlClient 7.1.2 Speedup &amp; Memory Benchmark Chart" width="100%" />
</p>

### Micro-Benchmark Summary (`B1`–`B10b`, 6-round Latin-Square Median)

| Workload | NativeAOT Median | Official Median | Speedup | NativeAOT Alloc | Official Alloc | Alloc Delta |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| Cold Start `Open` + `SELECT 1` (27 runs) | **68.06 ms** | 278.45 ms | **4.09x** | **22.41 MB** *(WS)* | 47.23 MB *(WS)* | **-52.6%** |
| `ConnStrBuilder.Parse` (20,000x) | **9.68 ms** | 68.60 ms | **7.08x** | **5,625.4 KB** | 80,937.9 KB | **-93.0%** |
| Pooled `Open` + `SELECT 1` (500x) | **42.12 ms** | 64.57 ms | **1.53x** | **325.7 KB** | 2,192.8 KB | **-85.1%** |
| Parameterized PointLookup (500x) | **25.90 ms** | 40.04 ms | **1.55x** | **241.7 KB** | 1,589.0 KB | **-84.8%** |
| `SqlDataReader` Stream (100k rows) | **33.00 ms** | 132.15 ms | **4.00x** | **8,257.7 KB** | 14,843.0 KB | **-44.4%** |
| `SqlBatch` 10-Cmds (1,000 cmds) | **6.79 ms** | 11.36 ms | **1.67x** | **353.8 KB** | 1,756.0 KB | **-79.9%** |
| `SqlBulkCopy` 20k rows | **34.52 / 34.28 ms** | 62.75 / 47.40 ms | **1.82x / 1.38x** | **26.9 / 27.0 KB** | 14,419.2 / 16,425.0 KB | **-99.8% / -99.8%** |
| TVP `SqlDataRecord` (10k rows) | **17.02 ms** | 21.92 ms | **1.29x** | **36.2 KB** | 885.3 KB | **-95.9%** |
| SQL 2025 `JSON` + `VECTOR(3)` (200x) | **19.82 ms** *(JIT 28.96)* | 32.39 ms | **1.63x** *(JIT 1.12x)* | **117.1 KB** | 604.6 KB | **-80.6%** |
| SourceGen UDT Roundtrip (100k, `14.04M ops/s`) | **7.12 ms** | N/A | — | **1.5 KB** | N/A | — |
| ORM PointLookup / Stream | **19.16 / 33.65 ms** | 40.79 / 59.36 ms | **2.13x / 1.76x** | **198.7 / 14,504.9 KB** | 1,757.3 / 21,093.3 KB | **-88.7% / -31.2%** |
| Peak Working Set (`B1`–`B10b`) | **44.94 MB** | 105.67 MB | — | **44.94 MB** | 105.67 MB | **-57.5%** |

### Real-World Scenario Summary (`W1a`–`W9` & Mono8 50k, 3×3 Latin-Square Median)

| Real-World Scenario | NativeAOT | Official | Speedup | NativeAOT Alloc | Official Alloc | Alloc Delta | Tail Latency & Memory |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: | :--- |
| `W1a` Pool Saturation (`32×25`, `Max=16`) | **4.66 ms** | 10.27 ms | **2.21x** | **1,351.4 KB** | 4,228.3 KB | **-68.0%** | P99 **319 µs** vs 892 µs (**2.80x**), P99.9 **389 µs** vs 1,602 µs |
| `W1b` Pool Cold Burst (`64×25`, `Max=64`) | **21.85 ms** | 38.51 ms | **1.76x** | **6,740.8 KB** | 8,575.2 KB | **-21.4%** | P99 **5,150 µs** vs 30,105 µs (**5.85x**) |
| `W2` TCP+TLS Mandatory (`16×25`) | **5.66 ms** | 14.28 ms | **2.52x** | **647.5 KB** | 2,557.1 KB | **-74.7%** | P99 **488 µs** vs 6,002 µs (**12.30x**), P99.9 **619 µs** vs 8,676 µs |
| `W3` 32-Worker Async Tx (`480 tx`, 80/20) | **13.69 ms** | 29.69 ms | **2.17x** | **1,427.6 KB** | 2,874.2 KB | **-50.3%** | P99 **2,068 µs** vs 13,378 µs (**6.47x**) |
| `W4` `SqlBatch` (`50 cmds × 20`) | **69.31 ms** | 90.75 ms | **1.31x** | **880.0 KB** | 1,596.8 KB | **-44.9%** | P50 **3,520 µs** vs 4,624 µs |
| `W5` Master-Detail `QueryMultipleAsync` (200x) | **23.52 ms** | 30.37 ms | **1.29x** | **276.6 KB** | 1,090.3 KB | **-74.6%** | P50 **115 µs** vs 139 µs |
| `W6` Dynamic `IN @Ids` `10/100/200` (150q) | **97.17 ms** | 105.47 ms | **1.09x** | **2,657.1 KB** | 7,075.1 KB | **-62.4%** | P50 **485 µs** vs 547 µs |
| `W7` MARS `4×Reader + Scalar` (80 ops) | **15.80 ms** *(JIT 16.36)* | 15.24 ms | **0.96x** *(JIT 0.93x)* | **7,520.9 KB** | 13,974.3 KB | **-46.2%** | P99 **1,187 µs** vs 1,112 µs, Peak WS **49.81 MB** vs 85.36 MB |
| `W8` SQL 2025 2KB JSON + `VECTOR(1536)` (100x) | **52.32 ms** | 79.12 ms | **1.51x** | **132.3 KB** | 33,489.2 KB | **-99.6%** | P50 **486 µs** vs 742 µs, Peak WS **52.28 MB** vs 111.15 MB |
| `W9` `readonly record struct` 100k Agg (20x) | **19.15 ms** | 61.79 ms | **3.23x** | **11.9 KB** | 1,257.0 KB | **-99.1%** | P99 **1,356 µs** vs 3,949 µs, Peak WS **52.28 MB** vs 111.15 MB (**-53.0%**) |
| `M1`/`M2`/`M3` 50k Mono8 Tiles (`3,125 MiB`) | **4.15 / 30.02 / 1.23 s** *(JIT 4.06 / 28.12 / 1.31)* | 4.27 / 27.72 / 1.25 s | **1.03x / 0.92x / 1.02x** | **0.4 / 0.0 / 0.8 MB** | 139.7 / 6.1 / 4.3 MB | **-99.7% / -100% / -81.4%** | Peak WS **25.13 MB** vs 106.79 MB (**-76.5%**) |

> For full `P50` / `P95` / `P99` / `P99.9` percentiles, steady-state zero-forced-GC telemetry, ThreadPool counts, and raw benchmark logs, see [Benchmarks & Verification](docs/BENCHMARKS_AND_TESTS.md).

---

## Commands (Build, Test, Benchmark & Pack)

```powershell
# Build all 8 projects (Release, Warnings as Errors)
dotnet build .\MorionSqlClient.sln -c Release --nologo

# Publish and run the NativeAOT live smoke test (16 scenarios, 0 IL warnings)
dotnet publish .\samples\Morion.SqlClient.AotSmoke\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64
.\samples\Morion.SqlClient.AotSmoke\bin\Release\net10.0\win-x64\publish\Morion.SqlClient.AotSmoke.exe

# Run Micro-ORM / SourceGen / live integration tests (1,080 tests) and Oracle parity tests (29 tests)
dotnet test .\tests\Morion.SqlClient.OrmTests\Morion.SqlClient.OrmTests.csproj -c Release --nologo
dotnet test .\tests\Morion.SqlClient.OracleTests\Morion.SqlClient.OracleTests.csproj -c Release --nologo

# Run full-feature dual-driver parity demo (12 suites / 82 [MATCH])
dotnet run --project .\samples\Morion.SqlClient.FullFeatureDemo\Morion.SqlClient.FullFeatureDemo.csproj -c Release

# Run automated Latin-Square benchmark suites
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-benchmark.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-mono8-benchmark.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\bench\run-realworld-benchmark.ps1

# Pack NuGet package into the local feed and run all MSTest suites
.\scripts\Pack-And-Test.ps1
```

---

## Feature Support Comparison (Morion SqlClient vs Microsoft.Data.SqlClient vs Official + Dapper)

Legend: `◯` Full / Built-in support · `△` Partial / Extra package or limitation · `✕` Not supported

| Feature | Morion SqlClient | Microsoft.Data.SqlClient | Official + Dapper |
| :--- | :---: | :---: | :---: |
| Pure Managed SNI (Zero Native `SNI.dll`) | ◯ | △ (Bundles native `SNI.dll` on Windows) | △ (Bundles native `SNI.dll` on Windows) |
| NativeAOT Zero Warnings (`TrimMode=full`) | ◯ | ✕ (Emits IL Trim/AOT warnings) | ✕ (Reflection-based mapping & IL warnings) |
| Minimal Dependencies (No `Azure.*` / `Identity.*`) | ◯ (`Logging.Abstractions` only) | ✕ | ✕ |
| Core ADO.NET (`SqlConnection`, `SqlBatch`, MARS, Pooling) | ◯ | ◯ | ◯ |
| Built-in Zero-Reflection Interceptor Micro-ORM | ◯ | ✕ | △ (Extra package; runtime reflection) |
| Zero-Alloc `QueryInto(Span<T>/Memory<T>)`, Unbuffered Streaming & `QueryAggregateAsync` | ◯ | ✕ | △ (`QueryUnbufferedAsync` via extra package) |
| Zero-Reflection `SqlBulkCopy` & TVP (`[SqlRowSource]`) | ◯ | △ (Manual `DbDataReader` / `DataTable`) | △ (Manual `DbDataReader` / `DataTable`) |
| Zero-Reflection UDT (`[SqlUdt]` / `Format.Native`) | ◯ | △ (Runtime reflection / `BinaryFormatter`) | △ (Runtime reflection / `BinaryFormatter`) |
| SQL Server 2025 `JSON` & `VECTOR` Zero-Alloc Read APIs | ◯ (`TryGetJsonUtf8Span` / `TryCopyVector`) | △ (Allocating `SqlJson` / `SqlVector`) | △ (Allocating `SqlJson` / `SqlVector`) |
| `ILogger` / Serilog Native Internal Diagnostics | ◯ | ✕ (`EventSource` / ETW only) | ✕ (`EventSource` / ETW only) |
| Entra Auto-Discovery, Always Encrypted & DTC (`EnlistTransaction`) | ✕ (Intentionally removed for AOT) | ◯ | ◯ |
| Legacy `DataTable` / `DataSet` / `SqlDataAdapter` / `GetSchema` | ✕ (Intentionally removed for AOT) | ◯ | ◯ |

---

## Support

If you find Morion SqlClient useful, consider supporting its development: [Support .Morion. ❤️](https://ko-fi.com/morionl)

---

## License

Licensed under the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE) (`LicenseRef-MITNC-1.0`). Copyright (c) 2026 Morion Contributors.

Upstream portions derived from [`dotnet/SqlClient`](https://github.com/dotnet/SqlClient) (`release/8.0`) retain their original MIT License copyright and permission notices; see [NOTICE.txt](NOTICE.txt) and [UPSTREAM_BASE.txt](UPSTREAM_BASE.txt).
