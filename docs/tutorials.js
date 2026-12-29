(() => {
  "use strict";

  const I18N = {
    en: {
      pageTitle: "Tutorials & Migration — Morion SqlClient v1.0.3",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.searchPlaceholder": "Search Dapper, DataTable, UDT...",
      "hero.eyebrow": "CODE-FIRST TUTORIALS · SQLCLIENT & DAPPER MIGRATION GUIDE",
      "hero.title": "Tutorials & Migration Guide",
      "hero.subtitle": "Concise, verified C# examples for Morion SqlClient v1.0.3, plus a searchable Microsoft.Data.SqlClient / Dapper mapping table and Before/After NativeAOT migration recipes.",
      "jump.quickstart": "Quick-Start Tutorials (6)",
      "jump.mapping": "SqlClient & Dapper API Map",
      "jump.recipes": "Before / After Recipes (6)",
      "jump.checklist": "AOT Checklist & Boundaries",
      "qs.title": "A. Quick-Start Tutorials",
      "qs.subtitle": "Six concise, code-first lessons verified directly against Morion SqlClient v1.0.3 public APIs.",
      "map.title": "B1. Official SqlClient / Dapper → Morion SqlClient Mapping",
      "map.subtitle": "Search any official Microsoft.Data.SqlClient or Dapper pattern to find its zero-reflection Morion equivalent.",
      "map.searchPlaceholder": "Filter Dapper, DataTable, JSON...",
      "map.colCategory": "Category",
      "map.colLegacy": "Official / Dapper Pattern",
      "map.colMorion": "Morion SqlClient Equivalent",
      "map.colNs": "Namespace",
      "map.colNote": "Migration Note",
      "map.empty": "No matching APIs found.",
      "recipes.title": "B2. Side-by-Side Migration Recipes",
      "recipes.subtitle": "Compare traditional reflection-based ADO.NET / Dapper snippets against zero-allocation Morion SqlClient equivalents.",
      "recipes.beforeLabel": "BEFORE · Official / Dapper",
      "recipes.afterLabel": "AFTER · Morion SqlClient",
      "check.title": "B3. Migration Checklist & AOT Boundaries",
      "check.subtitle": "Six architectural rules and intentional AOT removals to verify when migrating to Morion SqlClient.",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.copyCode": "Copy C#",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 License",
      "footer.overview": "Overview",
      "footer.benchmarks": "Benchmarks",
      "footer.api": "API Reference",
      "footer.guideMd": "USAGE_GUIDE.md",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)"
    },
    "zh-TW": {
      pageTitle: "教學與遷移指南 — Morion SqlClient v1.0.3",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.searchPlaceholder": "搜尋 Dapper、DataTable、UDT...",
      "hero.eyebrow": "程式優先教學 · SQLCLIENT 與 DAPPER 遷移指南",
      "hero.title": "教學與遷移指南",
      "hero.subtitle": "涵蓋 Morion SqlClient v1.0.3 實戰範例、可搜尋的 Microsoft.Data.SqlClient／Dapper 對照表，以及 Before／After NativeAOT 遷移對比。",
      "jump.quickstart": "快速實戰教學 (6)",
      "jump.mapping": "SqlClient / Dapper API 對照表",
      "jump.recipes": "Before / After 遷移範例 (6)",
      "jump.checklist": "AOT 檢查清單與邊界",
      "qs.title": "A. 快速實戰教學",
      "qs.subtitle": "六篇經 Morion SqlClient v1.0.3 實機與 NativeAOT 驗證之精簡 C# 教學。",
      "map.title": "B1. 官方 SqlClient / Dapper → Morion SqlClient API 對照",
      "map.subtitle": "搜尋任一 Microsoft.Data.SqlClient 或 Dapper 用法，快速找到零反射 Morion 對應 API。",
      "map.searchPlaceholder": "篩選 Dapper、DataTable、JSON...",
      "map.colCategory": "分類",
      "map.colLegacy": "官方 / Dapper 寫法",
      "map.colMorion": "Morion SqlClient 對應",
      "map.colNs": "命名空間",
      "map.colNote": "遷移重點",
      "map.empty": "找不到符合的 API 對照。",
      "recipes.title": "B2. 並排遷移範例（Before / After）",
      "recipes.subtitle": "直接對比傳統反射式 ADO.NET／Dapper 與零配置 Morion SqlClient 慣用寫法。",
      "recipes.beforeLabel": "遷移前 · 官方 / Dapper",
      "recipes.afterLabel": "遷移後 · Morion SqlClient",
      "check.title": "B3. 遷移檢查清單與 AOT 邊界",
      "check.subtitle": "遷移至 Morion SqlClient 時必檢之六大架構差異與 AOT 主動移除項。",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.copyCode": "複製 C# 碼",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 授權",
      "footer.overview": "總覽首頁",
      "footer.benchmarks": "效能基準",
      "footer.api": "API 參考文件",
      "footer.guideMd": "USAGE_GUIDE.zh-TW.md",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）"
    }
  };

  const LESSONS = [
    {
      step: "01",
      tabEn: "Interceptor Micro-ORM",
      tabZh: "攔截器 Micro-ORM",
      titleEn: "Zero-Reflection Interceptor Micro-ORM, Multi-Result & IN @Ids",
      titleZh: "零反射攔截器 Micro-ORM、多結果集與動態 IN @Ids",
      sumEn: "Install Morion.SqlClient and query directly — Roslyn [InterceptsLocation] generates typed binders and materializers at compile time.",
      sumZh: "安裝 Morion.SqlClient 後即可直接查詢 — Roslyn [InterceptsLocation] 於編譯期產出強型別參數綁定與映射器。",
      chips: ["Morion.SqlClient", "Interceptors", "[SqlMap]", "SqlGridReader"],
      code: `using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlMap]
public sealed record OrderDto(
    int Id,
    [property: SqlColumn("OrderCode")] string Code,
    decimal TotalAmount);

await using var conn = new SqlConnection(connStr);

// 1) Point lookup & list query (zero reflection)
OrderDto? one = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id = @id;",
    new { id = 10 });

// 2) Dynamic IN @Ids with cached SQL expansion & indexed parameters
int[] ids = [1, 2, 3, 4, 5];
List<OrderDto> batch = await conn.QueryAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id IN @Ids;",
    new { Ids = ids });

// 3) Master-detail QueryMultipleAsync via SqlGridReader
await using SqlGridReader grid = await conn.QueryMultipleAsync(
    "SELECT Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id = @id; SELECT COUNT(*) FROM dbo.OrderLines WHERE OrderId = @id;",
    new { id = 10 });
OrderDto? header = await grid.ReadFirstOrDefaultAsync<OrderDto>();
int lineCount = await grid.ReadFirstOrDefaultAsync<int>();`,
      notesEn: [
        { k: "Zero .csproj Boilerplate", v: "<code>buildTransitive/Morion.SqlClient.props</code> auto-enables <code>Morion.SqlClient.Interceptors</code>." },
        { k: "Open Generics Fallback", v: "Mark DTOs with <code>[SqlMap]</code> so repository helpers like <code>FindByIdAsync&lt;T&gt;</code> resolve via <code>SqlRowMapperRegistry</code> with zero reflection." }
      ],
      notesZh: [
        { k: "零 .csproj 手動設定", v: "<code>buildTransitive/Morion.SqlClient.props</code> 會自動啟用 <code>Morion.SqlClient.Interceptors</code>。" },
        { k: "開放泛型退路", v: "DTO 加上 <code>[SqlMap]</code> 後，<code>FindByIdAsync&lt;T&gt;</code> 等通用倉儲方法亦可透過 <code>SqlRowMapperRegistry</code> 零反射運作。" }
      ]
    },
    {
      step: "02",
      tabEn: "Zero-Alloc QueryInto",
      tabZh: "零配置 QueryInto",
      titleEn: "Zero-Allocation QueryInto(Span/Memory), QueryEachAsync & QueryAggregateAsync",
      titleZh: "零配置 QueryInto(Span/Memory)、QueryEachAsync 與融合聚合",
      sumEn: "Eliminate List<T> and per-row allocations on hot paths using caller-owned Span/Memory buffers or fused stream folding.",
      sumZh: "在熱路徑中直接寫入呼叫端 Span/Memory 緩衝或以單次融合串流折疊，徹底消除每列與 List<T> 託管配置。",
      chips: ["QueryInto(Span<T>)", "QueryIntoAsync(Memory<T>)", "ValueTask<int>", "QueryAggregateAsync"],
      code: `using System.Buffers;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

public readonly record struct TickRow(int Id, double Price);

// 1) Sync Span<T> & Async Memory<T> (reusable ArrayPool buffer)
TickRow[] poolBuf = ArrayPool<TickRow>.Shared.Rent(512);
try
{
    // ValueTask<int>: MUST be awaited immediately & at most once!
    int count = await conn.QueryIntoAsync(
        "SELECT TOP (512) Id, Price FROM dbo.Ticks ORDER BY Id;",
        poolBuf.AsMemory(0, 512));

    ReadOnlySpan<TickRow> rows = poolBuf.AsSpan(0, count);
    // Process slice...
}
finally
{
    ArrayPool<TickRow>.Shared.Return(poolBuf);
}

// 2) Zero-alloc streaming callback & fused aggregation (W9: 3.28x faster, -98.9% alloc)
double sum = await conn.QueryAggregateAsync<TickRow, double>(
    "SELECT Id, Price FROM dbo.Ticks;",
    seed: 0.0,
    static (acc, row) => acc + row.Price);`,
      notesEn: [
        { k: "ValueTask<int> Single-Consumption", v: "Always <code>await</code> <code>QueryIntoAsync</code> directly and exactly once; never await twice or call <code>.Result</code>." },
        { k: "Overflow Recovery", v: "If result rows exceed buffer length, <code>ArgumentException</code> is thrown while the connection/reader is cleanly drained and ready for immediate reuse." }
      ],
      notesZh: [
        { k: "ValueTask<int> 單次消費契約", v: "必須直接且僅 <code>await</code> 一次；禁止重複 await 或同步阻塞呼叫 <code>.Result</code>。" },
        { k: "緩衝不足安全恢復", v: "當結果列數超出目標緩衝長度時會拋出 <code>ArgumentException</code>，底層 Reader 會自動排空歸還，同一連線可立即繼續查詢。" }
      ]
    },
    {
      step: "03",
      tabEn: "BulkCopy & TVP",
      tabZh: "BulkCopy 與 TVP",
      titleEn: "Zero-Reflection SqlBulkCopy & TVP via [SqlRowSource]",
      titleZh: "透過 [SqlRowSource] 達成零反射 SqlBulkCopy 與 TVP",
      sumEn: "Replace DataTable and manual DbDataReader boilerplate with compile-time generated strongly typed readers.",
      sumZh: "以編譯期產生的強型別 DbDataReader 取代 DataTable 與手寫樣板，兼具 1.69× 速度與 -99.8% 配置。",
      chips: ["[SqlRowSource]", "[SqlColumn]", "SqlBulkCopy", "SqlDbType.Structured"],
      code: `using System.Data;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlRowSource(TableName = "dbo.StagingOrders")]
public sealed class StagingOrderRow
{
    [SqlColumn(Order = 0)] public int OrderId { get; set; }
    [SqlColumn("OrderCode", Order = 1)] public string Code { get; set; } = "";
    [SqlColumn(Order = 2)] public decimal Amount { get; set; }
    [SqlColumnIgnore] public string TransientNote { get; set; } = "";
}

// 1) Zero-reflection SqlBulkCopy (27.6 KB vs 14.4 MB for 20k rows)
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) Zero-reflection TVP parameter
await using var cmd = new SqlCommand("dbo.usp_ImportOrders", conn)
{
    CommandType = CommandType.StoredProcedure
};
SqlParameter p = cmd.Parameters.Add("@Items", SqlDbType.Structured);
p.TypeName = "dbo.StagingOrderTvp";
using var tvpReader = rows.ToSqlDataReader();
p.Value = tvpReader;
await cmd.ExecuteNonQueryAsync();`,
      notesEn: [
        { k: "Order Matters for TVP", v: "Set explicit <code>[SqlColumn(Order = n)]</code> matching the SQL <code>CREATE TYPE ... AS TABLE</code> column order." },
        { k: "Zero DataTable Dependency", v: "Compiles cleanly under <code>PublishAot=true</code> + <code>TrimMode=full</code> with 0 IL warnings." }
      ],
      notesZh: [
        { k: "TVP 欄位順序", v: "請以 <code>[SqlColumn(Order = n)]</code> 明確對齊 SQL <code>CREATE TYPE ... AS TABLE</code> 欄位順序。" },
        { k: "完全不依賴 DataTable", v: "於 <code>PublishAot=true</code> + <code>TrimMode=full</code> 下維持 0 IL 警告。" }
      ]
    },
    {
      step: "04",
      tabEn: "Re-Entrant UDT",
      tabZh: "可重入 UDT",
      titleEn: "Zero-Boxing UDTs ([SqlUdt]) & Bracketed Span Registry Lookup",
      titleZh: "零裝箱 UDT（[SqlUdt]）與方括號零配置登錄查找",
      sumEn: "Auto-register Format.UserDefined and Format.Native UDTs via [ModuleInitializer] with re-entrant codecs for nested UDTs.",
      sumZh: "透過 [ModuleInitializer] 自動註冊 Format.UserDefined 與 Format.Native UDT，內建可重入編解碼器支援巢狀 UDT。",
      chips: ["[SqlUdt]", "IBinarySerialize", "SqlUdtRegistry", "0 B Lookup"],
      code: `using System.IO;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoCoordUdt : IBinarySerialize
{
    public double Lat { get; set; }
    public double Lng { get; set; }
    public static GeoCoordUdt Null => default;

    public void Read(BinaryReader r)  { Lat = r.ReadDouble(); Lng = r.ReadDouble(); }
    public void Write(BinaryWriter w) { w.Write(Lat); w.Write(Lng); }
}

// Zero-alloc lookup supporting [Type], [dbo].[Type], and [Db].[dbo].[Type]
if (SqlUdtRegistry.TryGetByName("[AppDb].[dbo].[GeoCoordUdt]".AsSpan(), out SqlUdtRegistration? reg))
{
    Span<byte> scratch = stackalloc byte[64];
    var value = new GeoCoordUdt { Lat = 25.0330, Lng = 121.5654 };
    if (reg.TrySerialize(value, scratch, out int len))
    {
        var decoded = (GeoCoordUdt)reg.Deserialize(scratch[..len]);
    }
}`,
      notesEn: [
        { k: "Re-Entrant Nested UDTs", v: "<code>SqlUdtReusableCodecs</code> uses take-and-return thread-static ownership so nested UDTs never corrupt outer streams while keeping non-nested steady state at 0 B." },
        { k: "Format.Native Supported", v: "Blittable value-type structs can also use <code>Format = Format.Native</code> with zero reflection." }
      ],
      notesZh: [
        { k: "巢狀 UDT 安全重入", v: "<code>SqlUdtReusableCodecs</code> 採 Take-and-Return 執行緒靜態所有權，巢狀序列化絕不覆蓋外層串流，且非巢狀穩態維持 0 B。" },
        { k: "支援 Format.Native", v: "Blittable 值型別結構亦支援零反射 <code>Format = Format.Native</code>。" }
      ]
    },
    {
      step: "05",
      tabEn: "SQL 2025 JSON/VECTOR",
      tabZh: "SQL 2025 JSON/向量",
      titleEn: "SQL Server 2025 Native JSON & VECTOR (float32 / Half SIMD)",
      titleZh: "SQL Server 2025 原生 JSON 與 VECTOR（float32 / Half SIMD）",
      sumEn: "Read UTF-8 JSON spans and float/Half embedding vectors straight into caller buffers without per-row string or array allocations.",
      sumZh: "直接將 UTF-8 JSON 與 float/Half 向量讀入呼叫端緩衝區，完全免除每列字串與陣列配置。",
      chips: ["SqlJson", "SqlVector<float>", "SqlVector<Half>", "TryCopyVector<T>"],
      code: `using System.Text.Json;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

// Parameterized insert using SqlDynamicParameters helpers
var p = new SqlDynamicParameters(capacity: 3);
p.Add("@Id", 1, System.Data.SqlDbType.Int);
p.AddJson("@Doc", "{\"model\":\"text-embedding-3-small\"}");
p.AddVector("@Emb", new float[] { 0.12f, -0.45f, 0.88f });
await conn.ExecuteAsync("INSERT INTO dbo.Embeddings (Id, Doc, Emb) VALUES (@Id, @Doc, @Emb);", p);

// Zero-alloc UTF-8 JSON + VECTOR read (W8: -99.6% allocation)
float[] embBuf = new float[1536];
await using var cmd = new SqlCommand("SELECT Doc, Emb FROM dbo.Embeddings WHERE Id = 1;", conn);
await using SqlDataReader r = await cmd.ExecuteReaderAsync();
if (await r.ReadAsync())
{
    if (r.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8))
    {
        var jsonReader = new Utf8JsonReader(utf8);
        // Zero-alloc System.Text.Json parsing...
    }
    if (r.TryCopyVector<float>(1, embBuf, out int dims))
    {
        ReadOnlySpan<float> vector = embBuf.AsSpan(0, dims);
    }
}`,
      notesEn: [
        { k: "SIMD Half Widening", v: "<code>SqlVector&lt;Half&gt;</code> uses Vector256/Vector128 bit-exact widening, verified across all 65,536 IEEE 754 half-precision bit patterns." },
        { k: "SqlDynamicParameters Signatures", v: "<code>AddJson</code> takes <code>string?</code> and <code>AddVector</code> takes <code>ReadOnlyMemory&lt;float&gt;</code> directly." }
      ],
      notesZh: [
        { k: "SIMD Half 向量擴展", v: "<code>SqlVector&lt;Half&gt;</code> 採用 Vector256/Vector128 位元等價擴展，通過全部 65,536 種 IEEE 754 半精度位元組回歸驗證。" },
        { k: "SqlDynamicParameters 簽章", v: "<code>AddJson</code> 直接接收 <code>string?</code>，<code>AddVector</code> 直接接收 <code>ReadOnlyMemory&lt;float&gt;</code>。" }
      ]
    },
    {
      step: "06",
      tabEn: "DynamicParams & NativeAOT",
      tabZh: "動態參數與 NativeAOT",
      titleEn: "SqlDynamicParameters Concurrency, Serilog & NativeAOT Publishing",
      titleZh: "SqlDynamicParameters 並發安全、Serilog 與 NativeAOT 發佈",
      sumEn: "Reuse pre-sized parameter bags, read OUTPUT/ReturnValue reliably on fused async queries, attach Serilog, and publish single-file AOT.",
      sumZh: "複用預配容量參數袋、於 Fused 非同步查詢安全讀回 OUTPUT/ReturnValue、接軌 Serilog 並零警告發佈單檔 NativeAOT。",
      chips: ["SqlDynamicParameters", "OUTPUT / ReturnValue", "Serilog", "PublishAot=true"],
      code: `using System.Data;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

// 1) Attach Serilog globally (0 B overhead when LoggerFactory is null)
using var log = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console().CreateLogger();
MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(log, dispose: false);

// 2) Input-only SqlDynamicParameters is safe to share concurrently across threads / MARS
var sharedInput = new SqlDynamicParameters(capacity: 2);
sharedInput.Add("@TenantId", 7, SqlDbType.Int);
sharedInput.Add("@Tag", null, SqlDbType.NVarChar); // auto-sized 4000 for stable SQL plan cache

// 3) Fused async stored procedure with OUTPUT & ReturnValue (reader drained before readBack)
var procParams = new SqlDynamicParameters(capacity: 3);
procParams.Add("@TenantId", 7, SqlDbType.Int);
procParams.Add("@TotalOut", null, SqlDbType.Int, ParameterDirection.Output);
procParams.Add("@Ret", null, SqlDbType.Int, ParameterDirection.ReturnValue);

var list = await conn.QueryAsync<OrderDto>(
    "dbo.usp_ListTenantOrders", procParams, commandType: CommandType.StoredProcedure);
int totalOut = procParams.Get<int>("@TotalOut");
int retVal   = procParams.Get<int>("@Ret");
procParams.Clear(); // Reset count & retain capacity for next request`,
      notesEn: [
        { k: "NativeAOT Publish", v: "Publish with <code>&lt;PublishAot&gt;true&lt;/PublishAot&gt;</code> &amp; <code>&lt;TrimMode&gt;full&lt;/TrimMode&gt;</code> — 0 IL warnings, ~14 MB single executable." },
        { k: "Thread-Safety Boundary", v: "Input-only bags are safe for concurrent reads; bags with <code>Output</code>/<code>InputOutput</code>/<code>ReturnValue</code> should be scoped per call and reused sequentially via <code>Clear()</code>." }
      ],
      notesZh: [
        { k: "NativeAOT 發佈", v: "設定 <code>&lt;PublishAot&gt;true&lt;/PublishAot&gt;</code> 與 <code>&lt;TrimMode&gt;full&lt;/TrimMode&gt;</code> 即達 0 IL 警告、約 14 MB 單一執行檔。" },
        { k: "並發安全邊界", v: "純輸入參數袋可多執行緒並發共用；含 <code>Output</code>／<code>InputOutput</code>／<code>ReturnValue</code> 之參數袋請單次呼叫獨佔，結束後以 <code>Clear()</code> 循序複用。" }
      ]
    }
  ];

  const MAP_ROWS = [
    { cat: "core", catEn: "Core ADO.NET", catZh: "核心 ADO.NET", legacy: "Microsoft.Data.SqlClient", morion: "Morion.SqlClient (same core namespace)", ns: "Microsoft.Data.SqlClient", noteEn: "Drop-in replacement for SqlConnection, SqlCommand, SqlDataReader, SqlTransaction, SqlBatch, SqlBulkCopy.", noteZh: "SqlConnection、SqlCommand、SqlDataReader、SqlTransaction、SqlBatch、SqlBulkCopy 直接相容替換。" },
    { cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM", legacy: "Dapper QueryAsync<T>", morion: "conn.QueryAsync<T>(sql, param)", ns: "Morion.SqlClient", noteEn: "Intercepted at compile time (zero reflection); add [SqlMap] for open-generic helpers.", noteZh: "編譯期自動攔截（零反射）；開放泛型請加上 [SqlMap]。" },
    { cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM", legacy: "Dapper QueryUnbufferedAsync<T>", morion: "conn.QueryUnbufferedAsync<T>(sql, param)", ns: "Morion.SqlClient", noteEn: "Stateless IAsyncEnumerable<T> streaming without buffering the full list.", noteZh: "無緩衝 IAsyncEnumerable<T> 串流逐列讀取。" },
    { cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM", legacy: "Dapper QueryAsync → ToList()", morion: "conn.QueryInto(Span<T>) / QueryIntoAsync(Memory<T>)", ns: "Morion.SqlClient", noteEn: "Zero-allocation write into caller/ArrayPool buffer; ValueTask<int> single-consumption.", noteZh: "零配置直寫呼叫端／ArrayPool 緩衝；遵循 ValueTask<int> 單次消費。" },
    { cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM", legacy: "Dapper DynamicParameters", morion: "SqlDynamicParameters(capacity)", ns: "Morion.SqlClient", noteEn: "Pre-sized, Clear() reusable, concurrent read-only input safe, AddJson/AddVector helpers.", noteZh: "可預配容量與 Clear() 複用，純輸入並發安全，內建 AddJson/AddVector。" },
    { cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM", legacy: "Dapper QueryMultipleAsync", morion: "conn.QueryMultipleAsync(...) -> SqlGridReader", ns: "Morion.SqlClient", noteEn: "Compile-time intercepted multi-result reader.", noteZh: "編譯期攔截多結果集讀取器。" },
    { cat: "bulk", catEn: "BulkCopy & TVP", catZh: "BulkCopy 與 TVP", legacy: "SqlBulkCopy.WriteToServerAsync(DataTable)", morion: "[SqlRowSource] + bulk.WriteToServerAsync(rows)", ns: "Morion.SqlClient", noteEn: "DataTable removed for AOT; SourceGen DbDataReader is 1.69× faster & -99.8% alloc.", noteZh: "為 AOT 移除 DataTable；SourceGen 強型別快 1.69× 且配置降 99.8%。" },
    { cat: "bulk", catEn: "BulkCopy & TVP", catZh: "BulkCopy 與 TVP", legacy: "SqlDbType.Structured + DataTable", morion: "[SqlRowSource] + rows.ToSqlDataReader()", ns: "Morion.SqlClient", noteEn: "Zero-reflection TVP streaming; match column order via [SqlColumn(Order = n)].", noteZh: "零反射 TVP 串流；以 [SqlColumn(Order = n)] 對齊欄位順序。" },
    { cat: "udt", catEn: "UDT", catZh: "UDT", legacy: "Runtime reflection [SqlUserDefinedType]", morion: "[SqlUdt] / [SqlUserDefinedType] + SqlUdtRegistry", ns: "Morion.SqlClient", noteEn: "Auto-registered via [ModuleInitializer]; re-entrant codecs + 0 B bracketed lookup.", noteZh: "透過 [ModuleInitializer] 自動註冊；支援重入與 0 B 方括號查找。" },
    { cat: "sql2025", catEn: "SQL 2025", catZh: "SQL 2025", legacy: "reader.GetFieldValue<SqlJson>(i)", morion: "reader.TryGetJsonUtf8Span(i, out span)", ns: "Morion.SqlClient", noteEn: "Zero-alloc UTF-8 span into Utf8JsonReader; GetJsonUtf8Memory for async.", noteZh: "零配置取得 UTF-8 Span 直餵 Utf8JsonReader；非同步用 GetJsonUtf8Memory。" },
    { cat: "sql2025", catEn: "SQL 2025", catZh: "SQL 2025", legacy: "reader.GetSqlVector<float>(i)", morion: "reader.TryCopyVector<float>(i, dest, out dims)", ns: "Morion.SqlClient", noteEn: "Copies directly into caller Span<T> (-99.6% alloc on 1536-dim vectors).", noteZh: "直接複製進呼叫端 Span<T>（1536 維向量配置降 99.6%）。" },
    { cat: "diag", catEn: "Diagnostics", catZh: "診斷與日誌", legacy: "EventSource / EventListener", morion: "MorionSqlClientLogging.LoggerFactory", ns: "Morion.SqlClient", noteEn: "Standard ILoggerFactory / Serilog integration with [LoggerMessage] zero-overhead guard.", noteZh: "標準 ILoggerFactory／Serilog 整合，搭配 [LoggerMessage] 零負擔守衛。" },
    { cat: "aot", catEn: "AOT Removals", catZh: "AOT 移除項", legacy: "conn.GetSchema(\"Tables\")", morion: "Query sys.tables / INFORMATION_SCHEMA", ns: "SQL Query", noteEn: "GetSchema removed with DataTable; SqlDataReader.GetSchemaTable() is retained.", noteZh: "隨 DataTable 移除；SqlDataReader.GetSchemaTable() 仍保留。" },
    { cat: "aot", catEn: "AOT Removals", catZh: "AOT 移除項", legacy: "TransactionScope / EnlistTransaction", morion: "await conn.BeginTransactionAsync()", ns: "Microsoft.Data.SqlClient", noteEn: "Local SqlTransaction only; DTC EnlistTransaction throws NotSupportedException.", noteZh: "僅支援本地 SqlTransaction；DTC EnlistTransaction 會拋出 NotSupportedException。" }
  ];

  const RECIPES = [
    {
      id: "dapper",
      tabEn: "1. Dapper → Interceptor ORM",
      tabZh: "1. Dapper → 攔截器 ORM",
      titleEn: "Remove Dapper Reflection & IL Warnings",
      titleZh: "移除 Dapper 執行期反射與 IL 裁剪警告",
      sumEn: "Keep almost identical call syntax while moving binding and materialization to Roslyn compile time.",
      sumZh: "保留幾乎相同的呼叫語法，並將參數綁定與結果映射全部前移至 Roslyn 編譯期。",
      before: `// PackageReference: Microsoft.Data.SqlClient + Dapper
// Emits IL2026/IL3050 warnings under PublishAot=true
using Dapper;
using Microsoft.Data.SqlClient;

public class UserRow { public int Id { get; set; } public string Name { get; set; } = ""; }

var users = (await conn.QueryAsync<UserRow>(
    "SELECT Id, Name FROM dbo.Users WHERE Active = @active;",
    new { active = true })).AsList();`,
      after: `// PackageReference: Morion.SqlClient (0 IL warnings under PublishAot=true)
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlMap]
public sealed record UserRow(int Id, string Name);

// Compile-time [InterceptsLocation] — 0 reflection, 1.79x faster streaming (3.69x raw DataReader)
List<UserRow> users = await conn.QueryAsync<UserRow>(
    "SELECT Id, Name FROM dbo.Users WHERE Active = @active;",
    new { active = true });`
    },
    {
      id: "bulk",
      tabEn: "2. DataTable → [SqlRowSource]",
      tabZh: "2. DataTable → [SqlRowSource]",
      titleEn: "Eliminate DataTable Allocation in SqlBulkCopy",
      titleZh: "消除 SqlBulkCopy 中的 DataTable 配置",
      sumEn: "Avoid boxing every cell into DataRow object[] arrays; cut 20k-row bulk copy allocations by -99.8%.",
      sumZh: "免除逐格裝箱至 DataRow object[]，2 萬列大量寫入託管配置銳減 99.8%。",
      before: `var table = new DataTable();
table.Columns.Add("OrderId", typeof(int));
table.Columns.Add("OrderCode", typeof(string));
table.Columns.Add("Amount", typeof(decimal));
foreach (var r in rows)
    table.Rows.Add(r.OrderId, r.Code, r.Amount);

using var bulk = new SqlBulkCopy(conn) { DestinationTableName = "dbo.Orders" };
await bulk.WriteToServerAsync(table); // 14.4 MB managed alloc for 20k rows`,
      after: `[SqlRowSource(TableName = "dbo.Orders")]
public sealed class OrderRow
{
    [SqlColumn(Order = 0)] public int OrderId { get; set; }
    [SqlColumn("OrderCode", Order = 1)] public string Code { get; set; } = "";
    [SqlColumn(Order = 2)] public decimal Amount { get; set; }
}

using var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 };
await bulk.WriteToServerAsync(rows); // 27.6 KB alloc (-99.8%), 1.69x faster`
    },
    {
      id: "queryinto",
      tabEn: "3. List Allocation → QueryInto",
      tabZh: "3. 列表配置 → QueryInto",
      titleEn: "Zero-Allocation Steady-State Queries with Span/Memory",
      titleZh: "以 Span/Memory 達成穩態零配置查詢",
      sumEn: "Reuse an ArrayPool buffer or fuse aggregation on high-QPS endpoints to eliminate Gen0/Gen1 GC pressure.",
      sumZh: "在高 QPS 端點重用 ArrayPool 緩衝或採融合聚合，徹底消除 Gen0/Gen1 GC 壓力。",
      before: `// Allocates new List<MetricRow> + internal array resize per request
List<MetricRow> rows = await conn.QueryAsync<MetricRow>(
    "SELECT TOP (128) Id, Score FROM dbo.Metrics;");
double sum = rows.Sum(x => x.Score);`,
      after: `// Zero-alloc fused stream fold (W9: 3.28x faster, -98.9% alloc)
double sum = await conn.QueryAggregateAsync<MetricRow, double>(
    "SELECT TOP (128) Id, Score FROM dbo.Metrics;",
    seed: 0.0,
    static (acc, row) => acc + row.Score);

// Or fill caller-owned Span<T> / Memory<T> with zero List allocation:
int n = await conn.QueryIntoAsync(
    "SELECT TOP (128) Id, Score FROM dbo.Metrics;",
    rentedBuffer.AsMemory(0, 128));`
    },
    {
      id: "sql2025",
      tabEn: "4. JSON/VECTOR → Zero-Alloc Span",
      tabZh: "4. JSON/VECTOR → 零配置 Span",
      titleEn: "Zero-Alloc SQL Server 2025 JSON & Embedding Reads",
      titleZh: "零配置讀取 SQL Server 2025 JSON 與 Embedding 向量",
      sumEn: "Skip per-row UTF-16 string and float[] allocations when reading RAG embeddings and JSON documents.",
      sumZh: "讀取 RAG 向量與 JSON 文件時跳過每列 UTF-16 字串與 float[] 陣列配置。",
      before: `// Allocates string + float[1536] per row (33.5 MB across 100 rows in W8)
while (await reader.ReadAsync())
{
    string json = reader.GetString(0);
    SqlVector<float> vec = reader.GetSqlVector<float>(1);
    ReadOnlyMemory<float> mem = vec.Memory;
}`,
      after: `// Reuses single caller buffer (130.8 KB across 100 rows in W8: -99.6%)
float[] vecBuf = ArrayPool<float>.Shared.Rent(1536);
try
{
    while (await reader.ReadAsync())
    {
        reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8Json);
        reader.TryCopyVector<float>(1, vecBuf, out int dims);
    }
}
finally { ArrayPool<float>.Shared.Return(vecBuf); }`
    },
    {
      id: "udt",
      tabEn: "5. Reflection UDT → [SqlUdt]",
      tabZh: "5. 反射 UDT → [SqlUdt]",
      titleEn: "Compile-Time [SqlUdt] Without Runtime Type.GetType",
      titleZh: "編譯期 [SqlUdt] 免除執行期 Type.GetType 反射",
      sumEn: "Replace runtime UDT reflection with [ModuleInitializer] registrations and re-entrant zero-boxing codecs.",
      sumZh: "以 [ModuleInitializer] 自動註冊與可重入零裝箱編解碼器取代執行期 UDT 反射。",
      before: `// Relies on runtime reflection / Type.GetType assembly loading (breaks under AOT trimming)
[SqlUserDefinedType(Format.UserDefined, MaxByteSize = 64)]
public struct GeoCoord : IBinarySerialize { /* ... */ }`,
      after: `// SourceGen emits [ModuleInitializer] registration + typed serializer (13.87M ops/s)
[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64)]
public struct GeoCoord : IBinarySerialize
{
    public double Lat { get; set; }
    public double Lng { get; set; }
    public static GeoCoord Null => default;
    public void Read(BinaryReader r)  { Lat = r.ReadDouble(); Lng = r.ReadDouble(); }
    public void Write(BinaryWriter w) { w.Write(Lat); w.Write(Lng); }
}`
    },
    {
      id: "logging",
      tabEn: "6. ETW EventSource → Serilog",
      tabZh: "6. ETW EventSource → Serilog",
      titleEn: "Direct ILogger / Serilog Driver Diagnostics",
      titleZh: "直連 ILogger / Serilog 驅動診斷",
      sumEn: "Plug Serilog directly into internal SNI, pooling, and command events without writing an EventListener.",
      sumZh: "無須手寫 EventListener，直接將 Serilog 接入底層 SNI、連線池與指令事件。",
      before: `// Official SqlClient requires custom EventListener + string payload parsing
public sealed class SqlEventListener : EventListener
{
    protected override void OnEventSourceCreated(EventSource es)
    {
        if (es.Name == "Microsoft.Data.SqlClient.EventSource")
            EnableEvents(es, EventLevel.Informational);
    }
}`,
      after: `// Native Microsoft.Extensions.Logging + Serilog 4.3.0 ([LoggerMessage])
using var serilog = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateLogger();
MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilog, dispose: false);`
    }
  ];

  const CHECKLIST = [
    {
      num: "01",
      titleEn: "Namespace Separation",
      titleZh: "命名空間分離設計",
      bodyEn: "Core ADO.NET types stay in <code>Microsoft.Data.SqlClient</code>; Morion Micro-ORM extensions, attributes, and registries live in <code>Morion.SqlClient</code>.",
      bodyZh: "核心 ADO.NET 型別保留於 <code>Microsoft.Data.SqlClient</code>；Morion Micro-ORM 擴充方法、標記 Attribute 與登錄表位於 <code>Morion.SqlClient</code>。"
    },
    {
      num: "02",
      titleEn: "Mark Open-Generic DTOs with [SqlMap]",
      titleZh: "開放泛型 DTO 請標註 [SqlMap]",
      bodyEn: "Concrete call sites are auto-intercepted with zero attributes; generic wrappers (<code>Repository&lt;T&gt;</code>) resolve zero-reflection mappers via <code>[SqlMap]</code>.",
      bodyZh: "具體型別呼叫點會自動編譯期攔截；若透過泛型倉儲（<code>Repository&lt;T&gt;</code>）呼叫，請於 DTO 加上 <code>[SqlMap]</code> 啟用零反射登錄。"
    },
    {
      num: "03",
      titleEn: "Respect ValueTask<int> Single-Consumption",
      titleZh: "遵守 ValueTask<int> 單次消費契約",
      bodyEn: "Always await <code>QueryIntoAsync(Memory&lt;T&gt;)</code> directly and once. Never await the same <code>ValueTask</code> twice or block with <code>.Result</code>.",
      bodyZh: "呼叫 <code>QueryIntoAsync(Memory&lt;T&gt;)</code> 時務必直接且僅 await 一次，嚴禁重複 await 或同步阻塞 <code>.Result</code>。"
    },
    {
      num: "04",
      titleEn: "No DataTable / DataSet / GetSchema",
      titleZh: "無 DataTable / DataSet / GetSchema",
      bodyEn: "Use <code>[SqlRowSource]</code> for BulkCopy &amp; TVP, and query <code>sys.*</code> / <code>INFORMATION_SCHEMA.*</code> for metadata. <code>SqlDataReader.GetSchemaTable()</code> remains supported.",
      bodyZh: "BulkCopy 與 TVP 改用 <code>[SqlRowSource]</code>，中繼資料改查 <code>sys.*</code>／<code>INFORMATION_SCHEMA.*</code>；<code>SqlDataReader.GetSchemaTable()</code> 仍完整支援。"
    },
    {
      num: "05",
      titleEn: "Local SqlTransaction Only (No DTC)",
      titleZh: "僅支援本地交易（無 DTC）",
      bodyEn: "Use <code>BeginTransactionAsync()</code> with <code>CommitAsync</code>/<code>Save</code>/<code>RollbackAsync</code>. Non-null <code>EnlistTransaction</code> throws <code>NotSupportedException</code>.",
      bodyZh: "請使用 <code>BeginTransactionAsync()</code> 搭配 <code>CommitAsync</code>／<code>Save</code>／<code>RollbackAsync</code>；非 null 的 <code>EnlistTransaction</code> 將拋出 <code>NotSupportedException</code>。"
    },
    {
      num: "06",
      titleEn: "Explicit Auth & No Always Encrypted",
      titleZh: "顯式驗證與無 Always Encrypted",
      bodyEn: "SQL auth, Managed SSPI, <code>AccessTokenCallback</code>, and explicit <code>SqlAuthenticationProvider.SetProvider</code> are supported. Dynamic Entra discovery and Always Encrypted are removed.",
      bodyZh: "支援 SQL 帳密、託管 SSPI、<code>AccessTokenCallback</code> 與顯式 <code>SqlAuthenticationProvider.SetProvider</code>；動態 Entra 探索與 Always Encrypted 已移除。"
    }
  ];

  let lang = resolveInitialLang();
  let activeLessonIdx = 0;
  let activeMapCat = "all";
  let mapSearchText = "";
  let activeRecipeId = RECIPES[0].id;

  function resolveInitialLang() {
    const q = new URLSearchParams(window.location.search).get("lang");
    if (q === "zh-TW" || q === "en") return q;
    try {
      const saved = window.localStorage.getItem("morion.lang");
      if (saved === "zh-TW" || saved === "en") return saved;
    } catch { /* ignore */ }
    return "en";
  }

  function safeStorage(key, val) {
    try {
      if (val === undefined) return window.localStorage.getItem(key);
      window.localStorage.setItem(key, val);
    } catch { return null; }
    return null;
  }

  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function highlightCSharp(code) {
    const escaped = escapeHtml(code);
    const kw = new Set(["using", "await", "var", "new", "public", "private", "sealed", "record", "class", "struct", "readonly", "static", "void", "bool", "int", "double", "decimal", "string", "byte", "object", "out", "try", "finally", "if", "in", "foreach", "while", "stackalloc", "default", "null", "true", "false", "property", "protected", "override", "typeof"]);
    const tokenRe = /(\/\/[^\n]*|@?"(?:[^"\\]|\\.)*"|\b[A-Za-z_][A-Za-z0-9_]*\b|\b\d+(?:\.\d+)?[fm]?\b)/g;
    return escaped.replace(tokenRe, (tok) => {
      if (tok.startsWith("//")) return `<span class="tok-cmt">${tok}</span>`;
      if (tok.startsWith('"') || tok.startsWith('@"')) return `<span class="tok-str">${tok}</span>`;
      if (/^\d/.test(tok)) return `<span class="tok-num">${tok}</span>`;
      if (kw.has(tok)) return `<span class="tok-kw">${tok}</span>`;
      if (/^[A-Z]/.test(tok)) return `<span class="tok-type">${tok}</span>`;
      return tok;
    });
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeStorage("morion.theme", theme);
  }

  function setHref(id, href) {
    const el = document.getElementById(id);
    if (el) el.href = href;
  }

  function applyTranslations() {
    document.documentElement.lang = lang === "zh-TW" ? "zh-Hant" : "en";
    document.title = t("pageTitle");
    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const k = el.getAttribute("data-i18n");
      if (k) el.textContent = t(k);
    });
    document.querySelectorAll("[data-i18n-placeholder]").forEach((el) => {
      const k = el.getAttribute("data-i18n-placeholder");
      if (k) el.setAttribute("placeholder", t(k));
    });
    const langLabel = document.getElementById("langLabel");
    if (langLabel) langLabel.textContent = lang === "zh-TW" ? "English" : "繁體中文";

    const qSuffix = `?lang=${lang}`;
    setHref("brandHomeLink", `index.html${qSuffix}`);
    setHref("navOverview", `index.html${qSuffix}`);
    setHref("navTutorials", `tutorials.html${qSuffix}`);
    setHref("navBenchmarks", `benchmarks.html${qSuffix}`);
    setHref("navApi", `api.html${qSuffix}`);
    setHref("footerOverview", `index.html${qSuffix}`);
    setHref("footerBenchmarks", `benchmarks.html${qSuffix}`);
    setHref("footerApi", `api.html${qSuffix}`);
    setHref("footerGuideMd", lang === "zh-TW"
      ? "https://github.com/henry16574/MorionSqlClient/blob/master/docs/USAGE_GUIDE.zh-TW.md"
      : "https://github.com/henry16574/MorionSqlClient/blob/master/docs/USAGE_GUIDE.md");
  }

  function renderLessons() {
    const tabs = document.getElementById("lessonTabs");
    tabs.innerHTML = LESSONS.map((ls, i) => `
      <button type="button" class="lesson-tab ${i === activeLessonIdx ? "active" : ""}" data-lidx="${i}">
        <span class="lesson-step-num">${ls.step}</span>
        <span>${escapeHtml(lang === "zh-TW" ? ls.tabZh : ls.tabEn)}</span>
      </button>`).join("");
    tabs.querySelectorAll(".lesson-tab").forEach((b) => {
      b.addEventListener("click", () => {
        activeLessonIdx = Number(b.getAttribute("data-lidx") || "0");
        renderLessons();
      });
    });

    const cur = LESSONS[activeLessonIdx] || LESSONS[0];
    document.getElementById("lessonTitle").textContent = lang === "zh-TW" ? cur.titleZh : cur.titleEn;
    document.getElementById("lessonSummary").textContent = lang === "zh-TW" ? cur.sumZh : cur.sumEn;
    document.getElementById("lessonPkgs").innerHTML = cur.chips.map((c) => `<span class="pkg-pill-chip">${escapeHtml(c)}</span>`).join("");
    document.getElementById("lessonCode").innerHTML = highlightCSharp(cur.code);

    const notes = lang === "zh-TW" ? cur.notesZh : cur.notesEn;
    document.getElementById("lessonNotes").innerHTML = notes.map((n) => `
      <div class="note-tile">
        <strong>${escapeHtml(n.k)}</strong>
        <span>${n.v}</span>
      </div>`).join("");
  }

  function renderMapPills() {
    const cats = [
      { id: "all", en: "All", zh: "全部" },
      { id: "core", en: "Core ADO.NET", zh: "核心 ADO.NET" },
      { id: "orm", en: "Micro-ORM", zh: "Micro-ORM" },
      { id: "bulk", en: "BulkCopy & TVP", zh: "BulkCopy 與 TVP" },
      { id: "udt", en: "UDT", zh: "UDT" },
      { id: "sql2025", en: "SQL 2025", zh: "SQL 2025" },
      { id: "diag", en: "Diagnostics", zh: "診斷與日誌" },
      { id: "aot", en: "AOT Removals", zh: "AOT 移除項" }
    ];
    const host = document.getElementById("mapCategoryPills");
    host.innerHTML = cats.map((c) => `
      <button type="button" class="filter-pill ${activeMapCat === c.id ? "active" : ""}" data-mcat="${c.id}">
        ${escapeHtml(lang === "zh-TW" ? c.zh : c.en)}
      </button>`).join("");
    host.querySelectorAll(".filter-pill").forEach((b) => {
      b.addEventListener("click", () => {
        activeMapCat = b.getAttribute("data-mcat") || "all";
        renderMapPills();
        renderMapTable();
      });
    });
  }

  function renderMapTable() {
    const q = mapSearchText.trim().toLowerCase();
    const rows = MAP_ROWS.filter((r) => {
      if (activeMapCat !== "all" && r.cat !== activeMapCat) return false;
      if (!q) return true;
      return `${r.catEn} ${r.catZh} ${r.legacy} ${r.morion} ${r.ns} ${r.noteEn} ${r.noteZh}`.toLowerCase().includes(q);
    });
    document.getElementById("mapCount").textContent = String(rows.length);
    const body = document.getElementById("mapTableBody");
    const empty = document.getElementById("mapEmpty");
    if (rows.length === 0) {
      body.innerHTML = "";
      empty.classList.remove("hidden");
      return;
    }
    empty.classList.add("hidden");
    body.innerHTML = rows.map((r) => `
      <tr>
        <td><span class="cat-badge">${escapeHtml(lang === "zh-TW" ? r.catZh : r.catEn)}</span></td>
        <td><code class="skia-type">${escapeHtml(r.legacy)}</code></td>
        <td><code class="morion-type">${escapeHtml(r.morion)}</code></td>
        <td><span class="pkg-tag-sm">${escapeHtml(r.ns)}</span></td>
        <td>${escapeHtml(lang === "zh-TW" ? r.noteZh : r.noteEn)}</td>
      </tr>`).join("");
  }

  function renderRecipes() {
    const tabs = document.getElementById("recipeTabs");
    tabs.innerHTML = RECIPES.map((r) => `
      <button type="button" class="recipe-tab ${activeRecipeId === r.id ? "active" : ""}" data-rid="${r.id}">
        ${escapeHtml(lang === "zh-TW" ? r.tabZh : r.tabEn)}
      </button>`).join("");
    tabs.querySelectorAll(".recipe-tab").forEach((b) => {
      b.addEventListener("click", () => {
        activeRecipeId = b.getAttribute("data-rid") || RECIPES[0].id;
        renderRecipes();
      });
    });
    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    document.getElementById("recipeTitle").textContent = lang === "zh-TW" ? cur.titleZh : cur.titleEn;
    document.getElementById("recipeSummary").textContent = lang === "zh-TW" ? cur.sumZh : cur.sumEn;
    document.getElementById("recipeBeforeCode").innerHTML = highlightCSharp(cur.before);
    document.getElementById("recipeAfterCode").innerHTML = highlightCSharp(cur.after);
  }

  function renderChecklist() {
    const host = document.getElementById("checklistGrid");
    host.innerHTML = CHECKLIST.map((c) => `
      <article class="glass-card check-card">
        <div class="check-head">
          <span class="check-num">${c.num}</span>
          <h3>${escapeHtml(lang === "zh-TW" ? c.titleZh : c.titleEn)}</h3>
        </div>
        <p>${lang === "zh-TW" ? c.bodyZh : c.bodyEn}</p>
      </article>`).join("");
  }

  function copyText(text, btn) {
    const done = () => {
      if (!btn) return;
      const orig = btn.textContent;
      btn.textContent = t("common.copied");
      window.setTimeout(() => { btn.textContent = orig; }, 1200);
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done).catch(() => fallbackCopy(text, done));
    } else {
      fallbackCopy(text, done);
    }
  }

  function fallbackCopy(text, done) {
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch { /* ignore */ }
    document.body.removeChild(ta);
    done();
  }

  function renderAll() {
    applyTranslations();
    renderLessons();
    renderMapPills();
    renderMapTable();
    renderRecipes();
    renderChecklist();
  }

  applyTheme(safeStorage("morion.theme") || "dark");
  renderAll();

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore */ }
    renderAll();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  const topSearch = document.getElementById("topMapSearch");
  const mapSearch = document.getElementById("mapSearch");
  if (topSearch) {
    topSearch.addEventListener("input", (e) => {
      mapSearchText = e.target.value;
      if (mapSearch) mapSearch.value = mapSearchText;
      renderMapTable();
    });
    topSearch.addEventListener("keydown", (e) => {
      if (e.key === "Enter") document.getElementById("migration-map")?.scrollIntoView({ behavior: "smooth" });
    });
  }
  if (mapSearch) {
    mapSearch.addEventListener("input", (e) => {
      mapSearchText = e.target.value;
      if (topSearch) topSearch.value = mapSearchText;
      renderMapTable();
    });
  }

  document.getElementById("copyLessonBtn").addEventListener("click", (e) => {
    copyText((LESSONS[activeLessonIdx] || LESSONS[0]).code, e.currentTarget);
  });
  document.getElementById("copyBeforeBtn").addEventListener("click", (e) => {
    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    copyText(cur.before, e.currentTarget);
  });
  document.getElementById("copyAfterBtn").addEventListener("click", (e) => {
    const cur = RECIPES.find((r) => r.id === activeRecipeId) || RECIPES[0];
    copyText(cur.after, e.currentTarget);
  });
})();
