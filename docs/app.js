(() => {
  "use strict";

  const I18N = {
    en: {
      pageTitle: "Morion SqlClient v1.1.0 — Pure .NET 10 NativeAOT SQL Server Driver",
      "nav.packages": "Package",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.verification": "Verification",
      "nav.searchPlaceholder": "Search SNI, ORM, VECTOR...",
      "hero.eyebrow": "PURE .NET 10 NATIVEAOT · PURE MANAGED SNI · ZERO REFLECTION · BUILT WITH GEMINI NEON",
      "hero.title": "Pure Managed SNI SQL Server Driver & Zero-Reflection Interceptor Micro-ORM.",
      "hero.subtitle": "NativeAOT zero-warning .NET 10 ADO.NET driver refactored from dotnet/SqlClient: pure managed Named Pipes & TCP+TLS, bundled Roslyn SourceGen Micro-ORM, zero-alloc QueryInto(Span/Memory), SQL Server 2025 JSON/VECTOR, and Serilog/ILogger diagnostics.",
      "hero.kpiDll": "Core DLL · 0 Native SNI",
      "hero.kpiAot": "NativeAOT · TrimMode=full",
      "hero.kpiTests": "1,369 Orm + 29 Oracle · 0 Fail",
      "hero.kpiSpeed": "vs Official 7.1.2 · -99.8% Alloc",
      "hero.ctaTutorials": "Tutorials & Migration",
      "hero.ctaBenchmarks": "Benchmarks",
      "hero.ctaApi": "API Reference",
      "hero.ctaCookbook": "C# Quick Start",
      "hero.ctaReadme": "Open README",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.copyCode": "Copy C#",
      "packages.title": "Single-Package Architecture & Bundled SourceGen (v1.1.0)",
      "packages.subtitle": "One NuGet package delivers the pure-managed ADO.NET driver, Roslyn incremental source generators, and automatic InterceptorsNamespaces MSBuild wiring with zero native SNI binaries.",
      "features.title": "Capabilities, Hot-Path Engineering & AOT Boundaries",
      "features.subtitle": "Filter by subsystem or search SNI transports, pooling, MARS, Interceptor Micro-ORM, SQL 2025 JSON/VECTOR, UDTs, or intentional AOT removals.",
      "features.searchPlaceholder": "Filter rows...",
      "features.colCategory": "Category",
      "features.colCapability": "Capability",
      "features.colImpl": "Morion SqlClient Implementation",
      "features.colFallback": "Zero-Alloc / AOT Notes",
      "features.noResults": "No matching capabilities found for the current filter.",
      "cookbook.title": "C# Developer Cookbook",
      "cookbook.subtitle": "Concise examples verified against Morion SqlClient v1.1.0. See Tutorials for full guides & Microsoft.Data.SqlClient / Dapper migration.",
      "verify.title": "Cross-Platform Verification & Speedup Overview",
      "verify.subtitle": "Verified across Windows x64, WSL2 Ubuntu 24.04 Linux x64, and Android 16 (API 36) against live SQL Server 2022 Express & SQL Server 2025 LocalDB.",
      "pack.title": "Build, Test, NativeAOT Publish & NuGet Packaging",
      "pack.subtitle": "Build all 8 solution projects with 0 warnings, run 1,398 automated tests + NativeAOT live smoke, and pack v1.1.0 .nupkg / .snupkg artifacts.",
      "pack.commandsHeading": "CLI Workflow",
      "pack.outputsHeading": "Generated v1.1.0 Artifacts & Footprints",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 License",
      "footer.tutorials": "Tutorials & Migration",
      "footer.benchmarks": "Benchmarks",
      "footer.api": "API Reference",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)",
      "footer.license": "MITNC-1.0 License"
    },
    "zh-TW": {
      pageTitle: "Morion SqlClient v1.1.0 — 純 .NET 10 NativeAOT SQL Server 驅動與零反射 Micro-ORM",
      "nav.packages": "套件架構",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.verification": "跨平台驗證",
      "nav.searchPlaceholder": "搜尋 SNI、ORM、VECTOR...",
      "hero.eyebrow": "純 .NET 10 NATIVEAOT · 純託管 SNI · 零反射 · BUILT WITH GEMINI NEON",
      "hero.title": "純託管 SNI SQL Server 驅動與編譯期零反射 Interceptor Micro-ORM。",
      "hero.subtitle": "自 dotnet/SqlClient 重構之 NativeAOT 零警告 .NET 10 ADO.NET 驅動：純託管 Named Pipes 與 TCP+TLS、內建 Roslyn SourceGen Micro-ORM、零配置 QueryInto(Span/Memory)、SQL Server 2025 JSON/VECTOR 與 Serilog/ILogger 診斷。",
      "hero.kpiDll": "核心 DLL · 0 原生 SNI",
      "hero.kpiAot": "NativeAOT · 完整裁剪零警告",
      "hero.kpiTests": "1,369 Orm + 29 Oracle · 0 失敗",
      "hero.kpiSpeed": "對比官方 7.1.2 · 配置降幅最高 99.8%",
      "hero.ctaTutorials": "教學與遷移指南",
      "hero.ctaBenchmarks": "效能與實測基準",
      "hero.ctaApi": "API 參考文件",
      "hero.ctaCookbook": "C# 快速範例",
      "hero.ctaReadme": "閱讀 README",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.copyCode": "複製 C# 碼",
      "packages.title": "單一套件架構與內附 SourceGen（v1.1.0）",
      "packages.subtitle": "安裝單一 NuGet 套件即同時取得純託管 ADO.NET 驅動、Roslyn 增量程式碼產生器與自動 InterceptorsNamespaces MSBuild 裝配，無需附帶任何原生 SNI 二進位檔。",
      "features.title": "核心能力、熱路徑工程與 AOT 設計邊界",
      "features.subtitle": "依子系統篩選或搜尋 SNI 傳輸層、連線池、MARS、Interceptor Micro-ORM、SQL 2025 JSON/VECTOR、UDT 或為 AOT 主動移除之舊式功能。",
      "features.searchPlaceholder": "篩選項目...",
      "features.colCategory": "分類",
      "features.colCapability": "功能項目",
      "features.colImpl": "Morion SqlClient 實作",
      "features.colFallback": "零配置／AOT 說明",
      "features.noResults": "找不到符合目前篩選條件的項目。",
      "cookbook.title": "C# 開發者實戰範例",
      "cookbook.subtitle": "經實機與 NativeAOT 驗證之精簡範例，完整教學與 Microsoft.Data.SqlClient / Dapper 遷移對照請見「教學與遷移」頁面。",
      "verify.title": "跨平台驗證與加速效能總覽",
      "verify.subtitle": "已於 Windows x64、WSL2 Ubuntu 24.04 Linux x64 與 Android 16 (API 36) 針對 SQL Server 2022 Express 與 SQL Server 2025 LocalDB 實機驗證。",
      "pack.title": "建置、測試、NativeAOT 發佈與 NuGet 打包",
      "pack.subtitle": "全方案 8 專案零警告建置、執行 1,398 項自動化測試與 NativeAOT 實機冒煙，並打包 v1.1.0 .nupkg / .snupkg。",
      "pack.commandsHeading": "CLI 建置與測試指令",
      "pack.outputsHeading": "v1.1.0 產出物與二進位體積",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 授權",
      "footer.tutorials": "教學與遷移",
      "footer.benchmarks": "效能基準",
      "footer.api": "API 參考文件",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）",
      "footer.license": "MITNC-1.0 授權條款"
    }
  };

  const PACKAGES = [
    {
      id: "Morion.SqlClient",
      tfm: "net10.0",
      sni: "Pure Managed",
      dllSize: "1.70 MB",
      badge: "Core · AOT",
      cli: "dotnet add package Morion.SqlClient --version 1.1.0",
      xml: '<PackageReference Include="Morion.SqlClient" Version="1.1.0" />',
      descEn: "Pure-managed SNI ADO.NET SQL Server driver (Microsoft.Data.SqlClient), built-in zero-reflection Interceptor Micro-ORM (Morion.SqlClient), SQL Server 2025 JSON/VECTOR (with SIMD SqlVector<Half>), and automatic buildTransitive/Morion.SqlClient.props wiring. Only depends on Microsoft.Extensions.Logging.Abstractions.",
      descZh: "純託管 SNI ADO.NET SQL Server 驅動（Microsoft.Data.SqlClient）、內建零反射 Interceptor Micro-ORM（Morion.SqlClient）、SQL Server 2025 JSON/VECTOR（含 SIMD SqlVector<Half>）與自動 buildTransitive/Morion.SqlClient.props 裝配；僅相依 Microsoft.Extensions.Logging.Abstractions。",
      tagsEn: ["0 Native SNI", "1.70 MB DLL", "NativeAOT 0 Warn"],
      tagsZh: ["0 原生 SNI", "1.70 MB DLL", "NativeAOT 0 警告"]
    },
    {
      id: "Morion.SqlClient.SourceGen",
      tfm: "netstandard2.0",
      sni: "Bundled Analyzer",
      dllSize: "346 KB",
      badge: "Roslyn · Incremental",
      cli: "# Automatically bundled in Morion.SqlClient (analyzers/dotnet/cs)",
      xml: "<!-- No extra PackageReference needed; auto-wired via buildTransitive/Morion.SqlClient.props -->",
      descEn: "Bundled Roslyn incremental source generators: [InterceptsLocation] Micro-ORM binders/materializers & QueryInto/QueryAggregateAsync fused paths, [SqlRowSource] typed DbDataReader for BulkCopy/TVP, re-entrant [SqlUdt] [ModuleInitializer] registrations, FrozenDictionary connection string keywords, and MSQL001–006 diagnostics.",
      descZh: "內附於套件中之 Roslyn 增量程式碼產生器：[InterceptsLocation] Micro-ORM 綁定／映射與 QueryInto／QueryAggregateAsync 融合路徑、[SqlRowSource] 強型別 BulkCopy／TVP、可重入 [SqlUdt] [ModuleInitializer] 註冊、FrozenDictionary 連線字串解析與 MSQL001–006 診斷。",
      tagsEn: ["Bundled", "346 KB Analyzer", "MSQL001–006"],
      tagsZh: ["隨套件內附", "346 KB 分析器", "MSQL001–006"]
    },
    {
      id: "buildTransitive/Morion.SqlClient.props",
      tfm: "MSBuild",
      sni: "Zero Boilerplate",
      dllSize: "Auto-Imported",
      badge: "Interceptors",
      cli: "# Automatically configures InterceptorsNamespaces = Morion.SqlClient.Interceptors",
      xml: "<InterceptorsNamespaces>$(InterceptorsNamespaces);Morion.SqlClient.Interceptors</InterceptorsNamespaces>",
      descEn: "Transitively imported by NuGet into consuming projects so C# Interceptors activate immediately with zero manual .csproj edits.",
      descZh: "由 NuGet 自動遞移匯入消費端專案，無須手動修改 .csproj 即可立即啟用 C# Interceptors 編譯期零反射攔截。",
      tagsEn: ["Zero Config", "C# 14 / .NET 10", "Transitive"],
      tagsZh: ["零手動設定", "C# 14 / .NET 10", "自動遞移"]
    }
  ];

  const MATRIX = [
    {
      cat: "sni", catEn: "SNI & Transport", catZh: "SNI 傳輸層",
      capEn: "Windows Named Pipes (np:)", capZh: "Windows Named Pipes (np:)",
      implEn: "<code>Win32OverlappedPipeTransport</code>: Win32 OVERLAPPED IOCP, direct event <code>SyncIo</code>, POH pinned buffers, zero-copy contiguous <code>SMUX_DATA</code> MARS slices.",
      implZh: "<code>Win32OverlappedPipeTransport</code>：Win32 OVERLAPPED IOCP、事件驅動 <code>SyncIo</code>、POH 釘選緩衝與零複製連續 <code>SMUX_DATA</code> MARS 切片。",
      noteEn: "0 native SNI.dll required; verified on SQL Server 2022 Express.",
      noteZh: "無需原生 SNI.dll；已於 SQL Server 2022 Express 實機驗證。"
    },
    {
      cat: "sni", catEn: "SNI & Transport", catZh: "SNI 傳輸層",
      capEn: "Direct TCP + TLS 1.2/1.3 (tcp:)", capZh: "直連 TCP + TLS 1.2/1.3 (tcp:)",
      implEn: "<code>SocketDirectTransport</code> (reusable SAEA) + <code>SslOverTdsStream</code> + <code>ConnectionEncryptionInfo</code>.",
      implZh: "<code>SocketDirectTransport</code>（可重用 SAEA）+ <code>SslOverTdsStream</code> + <code>ConnectionEncryptionInfo</code>。",
      noteEn: "2.74× faster & 15.24× lower P99 than Official 7.1.2 on W2; Android JavaProxy TLS verified.",
      noteZh: "W2 併發較官方 7.1.2 快 2.74×、P99 降 15.24×；已通過 Android JavaProxy TLS 驗證。"
    },
    {
      cat: "sni", catEn: "SNI & Transport", catZh: "SNI 傳輸層",
      capEn: "SQL Server LocalDB", capZh: "SQL Server LocalDB",
      implEn: "<code>NativeLibrary</code> + <code>delegate* unmanaged[Cdecl]</code> calling <code>SqlUserInstance.dll</code>.",
      implZh: "透過 <code>NativeLibrary</code> + <code>delegate* unmanaged[Cdecl]</code> 直接呼叫 <code>SqlUserInstance.dll</code>。",
      noteEn: "Zero reflection; verified on SQL Server 2025 LocalDB (17.0.4025.3).",
      noteZh: "零反射；已於 SQL Server 2025 LocalDB（17.0.4025.3）實機驗證。"
    },
    {
      cat: "pool", catEn: "Pooling & MARS", catZh: "連線池與 MARS",
      capEn: "User-Mode Fast Connection Pool", capZh: "高併發連線池與快速交接",
      implEn: ".NET 10 <code>System.Threading.Lock</code>, parallel cold burst creation, FIFO saturated-pool head-peek, direct async handoff, single-TCS <code>OpenAsync</code>.",
      implZh: "全面採用 .NET 10 <code>System.Threading.Lock</code>、平行冷突發建連、FIFO 飽和池前端探測、非同步直達交接與單一 TCS <code>OpenAsync</code>。",
      noteEn: "2.40× faster on W1a saturation (P99 295 µs vs 769 µs), 1.91× faster on W1b cold burst.",
      noteZh: "W1a 飽和快 2.40×（P99 295 µs vs 769 µs）、W1b 冷突發快 1.91×。"
    },
    {
      cat: "pool", catEn: "Pooling & MARS", catZh: "連線池與 MARS",
      capEn: "MARS & True-Async Transactions", capZh: "MARS 多工與真非同步交易",
      implEn: "Expanded SMUX sliding window (<code>INITIAL_RECEIVE_WINDOW=16</code>, <code>ACK_THRESHOLD=8</code>), zero-alloc <code>readonly ref struct</code> SNI scopes, sync-completion <code>ValueTask</code> Tx.",
      implZh: "擴展 SMUX 滑動視窗（<code>INITIAL_RECEIVE_WINDOW=16</code>、<code>ACK_THRESHOLD=8</code>）、零配置 <code>readonly ref struct</code> SNI 作用域與同步完成 <code>ValueTask</code> 交易。",
      noteEn: "W3 32-worker Tx P99 5.97× lower; W7 MARS -46.0% alloc & -41.1% Peak WS.",
      noteZh: "W3 32 執行緒交易 P99 降 5.97×；W7 MARS 配置降 46.0%、峰值記憶體降 41.1%。"
    },
    {
      cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM",
      capEn: "Interceptor Micro-ORM & Dynamic IN", capZh: "編譯期攔截 Micro-ORM 與 IN 展開",
      implEn: "<code>QueryAsync&lt;T&gt;</code>, <code>QueryFirstOrDefaultAsync&lt;T&gt;</code>, <code>QueryMultipleAsync</code>, <code>ExecuteAsync</code>, <code>QueryUnbufferedAsync&lt;T&gt;</code>, dynamic <code>IN @Ids</code> cache.",
      implZh: "<code>QueryAsync&lt;T&gt;</code>、<code>QueryFirstOrDefaultAsync&lt;T&gt;</code>、<code>QueryMultipleAsync</code>、<code>ExecuteAsync</code>、<code>QueryUnbufferedAsync&lt;T&gt;</code> 與動態 <code>IN @Ids</code> 快取。",
      noteEn: "Compile-time [InterceptsLocation] zero-reflection binders/materializers; [SqlMap] open-generic fallback.",
      noteZh: "編譯期 [InterceptsLocation] 零反射綁定與映射；開放泛型提供 [SqlMap] 註冊退路。"
    },
    {
      cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM",
      capEn: "Zero-Alloc QueryInto / QueryEach / QueryAggregate", capZh: "零配置 QueryInto / QueryEach / 融合聚合",
      implEn: "<code>QueryInto(Span&lt;T&gt;)</code>, <code>QueryInto(List&lt;T&gt;)</code>, <code>QueryIntoAsync(Memory&lt;T&gt;)</code> (<code>ValueTask&lt;int&gt;</code>), <code>QueryEachAsync</code>, <code>QueryAggregateAsync</code>.",
      implZh: "<code>QueryInto(Span&lt;T&gt;)</code>、<code>QueryInto(List&lt;T&gt;)</code>、<code>QueryIntoAsync(Memory&lt;T&gt;)</code>（<code>ValueTask&lt;int&gt;</code>）、<code>QueryEachAsync</code> 與 <code>QueryAggregateAsync</code>。",
      noteEn: "W9 100k struct agg: 3.28× faster, 14.1 KB (JIT 7.1) vs 1,257 KB (-98.9%). Fused async OUTPUT/ReturnValue verified.",
      noteZh: "W9 十萬列值型別聚合快 3.28×、配置僅 14.1 KB（JIT 7.1，-98.9%）；Fused 非同步 OUTPUT/ReturnValue 已完整驗證。"
    },
    {
      cat: "orm", catEn: "Micro-ORM", catZh: "Micro-ORM",
      capEn: "Reusable SqlDynamicParameters", capZh: "可重用 SqlDynamicParameters",
      implEn: "<code>new SqlDynamicParameters(capacity)</code>, <code>Clear()</code>, <code>AddJson</code>, <code>AddVector</code>, <code>AddStructured</code>, <code>OUTPUT</code> / <code>ReturnValue</code>.",
      implZh: "<code>new SqlDynamicParameters(capacity)</code>、<code>Clear()</code>、<code>AddJson</code>、<code>AddVector</code>、<code>AddStructured</code>、<code>OUTPUT</code> / <code>ReturnValue</code>。",
      noteEn: "Input-only bags are safe for concurrent multi-thread/MARS reuse and exception recovery.",
      noteZh: "純輸入參數袋支援跨執行緒／MARS 並發共用，且查詢異常中斷後可安全復用。"
    },
    {
      cat: "sourcegen", catEn: "SourceGen", catZh: "SourceGen",
      capEn: "Zero-Reflection SqlBulkCopy & TVP", capZh: "零反射 SqlBulkCopy 與 TVP",
      implEn: "<code>[SqlRowSource]</code> emits strongly typed <code>DbDataReader</code>, <code>WriteToServerAsync(rows)</code>, and <code>rows.ToSqlDataReader()</code>.",
      implZh: "<code>[SqlRowSource]</code> 編譯期產出強型別 <code>DbDataReader</code>、<code>WriteToServerAsync(rows)</code> 與 <code>rows.ToSqlDataReader()</code>。",
      noteEn: "BulkCopy 20k: 1.69× faster & -99.8% alloc (27.6 KB vs 14.4 MB). TVP 10k: -95.9% alloc.",
      noteZh: "BulkCopy 20k 快 1.69×、配置降 99.8%（27.6 KB vs 14.4 MB）；TVP 10k 配置降 95.9%。"
    },
    {
      cat: "sourcegen", catEn: "SourceGen", catZh: "SourceGen",
      capEn: "Re-Entrant Zero-Boxing UDTs", capZh: "可重入零裝箱 UDT",
      implEn: "<code>[SqlUdt]</code> / <code>[SqlUserDefinedType]</code> (<code>Format.UserDefined</code> &amp; <code>Format.Native</code>), <code>TrySerialize</code>/<code>Deserialize(Span)</code>, <code>SqlUdtRegistry.TryGetByName(ReadOnlySpan&lt;char&gt;)</code>.",
      implZh: "<code>[SqlUdt]</code>／<code>[SqlUserDefinedType]</code>（支援 <code>UserDefined</code> 與 <code>Native</code>）、<code>TrySerialize</code>／<code>Deserialize(Span)</code>、<code>SqlUdtRegistry.TryGetByName(ReadOnlySpan&lt;char&gt;)</code>。",
      noteEn: "13.87M ops/s, take-and-return re-entrant codecs (0 B non-nested), bracketed [Db].[dbo].[Type] 0 B lookup.",
      noteZh: "13.87M ops/s、Take-and-Return 可重入編解碼（非巢狀 0 B）、支援方括號 [Db].[dbo].[Type] 零配置查找。"
    },
    {
      cat: "sql2025", catEn: "SQL 2025", catZh: "SQL 2025",
      capEn: "Native JSON & VECTOR Zero-Alloc Read", capZh: "原生 JSON 與 VECTOR 零配置讀取",
      implEn: "<code>SqlJson</code>, <code>SqlVector&lt;float&gt;</code>, <code>SqlVector&lt;Half&gt;</code> (Vector256/128 SIMD widening), <code>TryGetJsonUtf8Span</code>, <code>GetJsonUtf8Memory</code>, <code>TryCopyVector&lt;T&gt;</code>.",
      implZh: "<code>SqlJson</code>、<code>SqlVector&lt;float&gt;</code>、<code>SqlVector&lt;Half&gt;</code>（Vector256/128 SIMD 擴展）、<code>TryGetJsonUtf8Span</code>、<code>GetJsonUtf8Memory</code> 與 <code>TryCopyVector&lt;T&gt;</code>。",
      noteEn: "W8 2KB JSON + VECTOR(1536): 130.8 KB vs 33,489.3 KB (-99.6% alloc) & -53.3% Peak WS.",
      noteZh: "W8 2KB JSON + 1536 維向量：配置 130.8 KB vs 33,489.3 KB（-99.6%），峰值記憶體降 53.3%。"
    },
    {
      cat: "diag", catEn: "Diagnostics", catZh: "診斷與日誌",
      capEn: "ILogger & Serilog Native Integration", capZh: "ILogger 與 Serilog 原生整合",
      implEn: "<code>MorionSqlClientLogging.LoggerFactory</code> with compile-time <code>[LoggerMessage]</code> structured events.",
      implZh: "<code>MorionSqlClientLogging.LoggerFactory</code> 搭配編譯期 <code>[LoggerMessage]</code> 結構化事件。",
      noteEn: "Single inlined boolean guard when disabled (0 B); Serilog 4.3.0 verified in NativeAOT & Android.",
      noteZh: "停用時收斂為單一內聯布林檢查（0 B）；已於 NativeAOT 與 Android 驗證 Serilog 4.3.0。"
    },
    {
      cat: "aot", catEn: "AOT Boundaries", catZh: "AOT 設計邊界",
      capEn: "Intentional AOT Removals", capZh: "為 AOT 主動移除之舊式 API",
      implEn: "Removed <code>DataTable</code>/<code>DataSet</code>/<code>SqlDataAdapter</code>/<code>GetSchema</code>, DTC <code>EnlistTransaction</code>, Always Encrypted/Enclave, <code>SqlFileStream</code>, Entra dynamic discovery.",
      implZh: "移除 <code>DataTable</code>／<code>DataSet</code>／<code>SqlDataAdapter</code>／<code>GetSchema</code>、DTC <code>EnlistTransaction</code>、Always Encrypted／Enclave、<code>SqlFileStream</code> 與 Entra 動態探索。",
      noteEn: "Retains <code>GetSchemaTable()</code>, local <code>SqlTransaction</code>, <code>AccessTokenCallback</code>, and explicit <code>SqlAuthenticationProvider.SetProvider</code>.",
      noteZh: "保留 <code>GetSchemaTable()</code>、本地 <code>SqlTransaction</code>、<code>AccessTokenCallback</code> 與顯式 <code>SqlAuthenticationProvider.SetProvider</code>。"
    }
  ];

  const COOKBOOK = [
    {
      id: "orm",
      tabEn: "1. Interceptor ORM",
      tabZh: "1. 攔截器 ORM",
      titleEn: "Built-in Zero-Reflection Interceptor Micro-ORM & Streaming",
      titleZh: "內建零反射 Interceptor Micro-ORM 與無緩衝串流",
      capEn: "Referencing Morion.SqlClient automatically wires InterceptorsNamespaces — queries compile directly into typed binders and materializers.",
      capZh: "引用 Morion.SqlClient 即自動裝配 InterceptorsNamespaces — 查詢於編譯期直接展開為強型別參數綁定與列映射器。",
      code: `using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlMap]
public sealed record OrderDto(
    int Id,
    [property: SqlColumn("OrderCode")] string Code,
    decimal TotalAmount);

await using var conn = new SqlConnection(
    @"Server=np:\\\\.\\pipe\\sql\\query;Database=AppDb;Integrated Security=True;TrustServerCertificate=True;");

// Compile-time intercepted point lookup (zero reflection)
OrderDto? order = await conn.QueryFirstOrDefaultAsync<OrderDto>(
    "SELECT TOP (1) Id, OrderCode, TotalAmount FROM dbo.Orders WHERE Id = @id;",
    new { id = 42 });

// Stateless zero-buffer IAsyncEnumerable<T> streaming
await foreach (OrderDto row in conn.QueryUnbufferedAsync<OrderDto>(
    "SELECT Id, OrderCode, TotalAmount FROM dbo.Orders ORDER BY Id;"))
{
    Console.WriteLine($"{row.Id}: {row.Code} = {row.TotalAmount}");
}`
    },
    {
      id: "zeroalloc",
      tabEn: "2. Zero-Alloc QueryInto",
      tabZh: "2. 零配置 QueryInto",
      titleEn: "Zero-Allocation QueryInto(Span/Memory) & Fused QueryAggregateAsync",
      titleZh: "零配置 QueryInto(Span/Memory) 與融合聚合 QueryAggregateAsync",
      capEn: "Write directly into ArrayPool/caller buffers or fold 100k rows with zero per-row allocations (14.1 KB AOT / 7.1 KB JIT on W9).",
      capZh: "直接寫入 ArrayPool 或呼叫端緩衝，或於單次 Fused 串流中完成 10 萬列聚合（W9 僅 14.1 KB AOT / 7.1 KB JIT 配置）。",
      code: `using System.Buffers;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

public readonly record struct MetricRow(int Id, double Score);

// 1) Sync Span<T> / Async Memory<T> (ValueTask<int> — await exactly once!)
MetricRow[] rented = ArrayPool<MetricRow>.Shared.Rent(256);
try
{
    int count = await conn.QueryIntoAsync(
        "SELECT TOP (256) Id, Score FROM dbo.Metrics ORDER BY Id;",
        rented.AsMemory(0, 256));

    ReadOnlySpan<MetricRow> slice = rented.AsSpan(0, count);
}
finally
{
    ArrayPool<MetricRow>.Shared.Return(rented);
}

// 2) Fused zero-materialization aggregation across 100,000 rows
double total = await conn.QueryAggregateAsync<MetricRow, double>(
    "SELECT Id, Score FROM dbo.Metrics;",
    seed: 0.0,
    static (acc, row) => acc + row.Score);`
    },
    {
      id: "bulk",
      tabEn: "3. BulkCopy & TVP",
      tabZh: "3. BulkCopy 與 TVP",
      titleEn: "Zero-Reflection SqlBulkCopy & Table-Valued Parameters ([SqlRowSource])",
      titleZh: "零反射 SqlBulkCopy 與資料表值參數（[SqlRowSource]）",
      capEn: "SourceGen emits strongly typed DbDataReader implementations — 1.69× faster and -99.8% allocation vs DataTable BulkCopy.",
      capZh: "由 SourceGen 產出強型別 DbDataReader — 較 DataTable BulkCopy 快 1.69× 且託管配置下降 99.8%。",
      code: `using System.Data;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;

[SqlRowSource(TableName = "dbo.DemoOrders")]
public sealed class DemoOrderRow
{
    [SqlColumn(Order = 0)] public int OrderId { get; set; }
    [SqlColumn("OrderCode", Order = 1)] public string Code { get; set; } = string.Empty;
    [SqlColumn(Order = 2)] public decimal TotalAmount { get; set; }
    [SqlColumnIgnore] public string InternalSecret { get; set; } = string.Empty;
}

// 1) Zero-reflection SqlBulkCopy
using (var bulk = new SqlBulkCopy(conn) { BatchSize = 5000 })
{
    await bulk.WriteToServerAsync(rows);
}

// 2) Zero-reflection TVP via SourceGen-emitted ToSqlDataReader()
await using var cmd = new SqlCommand("dbo.usp_AggregateOrderLines", conn)
{
    CommandType = CommandType.StoredProcedure
};
SqlParameter tvp = cmd.Parameters.Add("@Rows", SqlDbType.Structured);
tvp.TypeName = "dbo.OrderLineTvp";
using var tvpReader = rows.ToSqlDataReader();
tvp.Value = tvpReader;
await cmd.ExecuteNonQueryAsync();`
    },
    {
      id: "udt",
      tabEn: "4. SourceGen UDT",
      tabZh: "4. SourceGen UDT",
      titleEn: "Re-Entrant Zero-Boxing UDT ([SqlUdt]) & Bracketed Span Lookup",
      titleZh: "可重入零裝箱 UDT（[SqlUdt]）與方括號零配置查找",
      capEn: "Auto-registered via [ModuleInitializer] with take-and-return re-entrant codecs and 0 B [Db].[dbo].[Type] FrozenDictionary lookup.",
      capZh: "透過 [ModuleInitializer] 自動註冊，具備 Take-and-Return 可重入編解碼器與 0 B [Db].[dbo].[Type] FrozenDictionary 查找。",
      code: `using System.IO;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoCoordUdt : IBinarySerialize
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public static GeoCoordUdt Null => default;

    public void Read(BinaryReader r)
    {
        Latitude = r.ReadDouble();
        Longitude = r.ReadDouble();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Latitude);
        w.Write(Longitude);
    }
}

// Zero-allocation bracketed / 3-part SQL name resolution
if (SqlUdtRegistry.TryGetByName("[AppDb].[dbo].[GeoCoordUdt]".AsSpan(), out SqlUdtRegistration? reg))
{
    Span<byte> buf = stackalloc byte[64];
    var point = new GeoCoordUdt { Latitude = 25.0330, Longitude = 121.5654 };
    if (reg.TrySerialize(point, buf, out int written))
    {
        object roundtripped = reg.Deserialize(buf[..written]);
    }
}`
    },
    {
      id: "sql2025",
      tabEn: "5. SQL 2025 JSON/VECTOR",
      tabZh: "5. SQL 2025 JSON/向量",
      titleEn: "SQL Server 2025 Native JSON & VECTOR Zero-Alloc Read APIs",
      titleZh: "SQL Server 2025 原生 JSON 與 VECTOR 零配置讀取 API",
      capEn: "Scratch-backed TryGetJsonUtf8Span & TryCopyVector<T> reduce W8 1536-dim VECTOR + 2KB JSON allocation by -99.6%.",
      capZh: "緩衝複用 TryGetJsonUtf8Span 與 TryCopyVector<T> 使 W8 1536 維向量＋2KB JSON 配置下降 99.6%。",
      code: `using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

await using var insert = new SqlCommand(
    "INSERT INTO dbo.DemoAi (Id, DocJson, Emb) VALUES (1, @j, @v);", conn);
insert.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value =
    new SqlJson("{\"provider\":\"Morion.SqlClient\"}");
insert.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value =
    new SqlVector<float>(new float[] { 1.0f, 0.0f, 0.0f });
await insert.ExecuteNonQueryAsync();

Span<float> vecBuf = stackalloc float[3];
await using var select = new SqlCommand("SELECT DocJson, Emb FROM dbo.DemoAi WHERE Id = 1;", conn);
await using SqlDataReader reader = await select.ExecuteReaderAsync();
if (await reader.ReadAsync())
{
    bool hasJson = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8Json);
    bool hasVec  = reader.TryCopyVector<float>(1, vecBuf, out int dims);
}`
    },
    {
      id: "logging",
      tabEn: "6. Serilog & DynamicParams",
      tabZh: "6. Serilog 與動態參數",
      titleEn: "Native ILogger / Serilog Diagnostics & Reusable SqlDynamicParameters",
      titleZh: "原生 ILogger / Serilog 診斷與可重用 SqlDynamicParameters",
      capEn: "Single boolean fast-path when logging is off; pre-sized SqlDynamicParameters supports Clear() reuse and concurrent input reads.",
      capZh: "停用日誌時僅為單一布林檢查；預配容量 SqlDynamicParameters 支援 Clear() 複用與多執行緒安全讀取。",
      code: `using System.Data;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

// Attach Serilog directly to internal [LoggerMessage] driver diagnostics
using var serilog = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .CreateLogger();
MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilog, dispose: false);

// Reusable pre-sized SqlDynamicParameters with OUTPUT & ReturnValue
var p = new SqlDynamicParameters(capacity: 4);
p.Add("@OrderId", 42, SqlDbType.Int);
p.Add("@StatusOut", null, SqlDbType.NVarChar, ParameterDirection.Output, size: 64);
p.Add("@Ret", null, SqlDbType.Int, ParameterDirection.ReturnValue);

var rows = await conn.QueryAsync<OrderDto>(
    "dbo.usp_GetOrderWithStatus", p, commandType: CommandType.StoredProcedure);
string? status = p.Get<string>("@StatusOut");
int retCode = p.Get<int>("@Ret");`
    }
  ];

  const VERIFY_CARDS = [
    {
      name: "Windows (win-x64)",
      badge: "Verified · Primary",
      descEn: "0 warnings across all 8 projects. OrmTests: 1,369 / 1,369 passed; OracleTests (vs Official 7.1.2): 29 / 29 passed; AotSmoke (14.56 MB, 0 IL warnings): 16 / 16 passed (3,826 Serilog driver events); FullFeatureDemo: 82 / 82 [MATCH] (5,007 Serilog events).",
      descZh: "全 8 專案 0 警告。OrmTests：1,369 / 1,369 通過；OracleTests（對照官方 7.1.2）：29 / 29 通過；AotSmoke（14.56 MB、0 IL 警告）：16 / 16 通過（3,826 筆 Serilog 驅動事件）；FullFeatureDemo：82 / 82 [MATCH]（5,007 筆 Serilog 事件）。",
      tagsEn: ["SQL 2022 Express", "SQL 2025 LocalDB", ".NET 10.0.16"],
      tagsZh: ["SQL 2022 Express", "SQL 2025 LocalDB", ".NET 10.0.16"]
    },
    {
      name: "Linux (linux-x64 · WSL2)",
      badge: "Verified · NativeAOT",
      descEn: "Ubuntu 24.04 (.NET 10.0.405, OpenSSL 3.0.13, clang 18.1.3): 0 warnings build & 0 IL warnings ELF publish. AotSmoke (14.68 MiB, 0 native .so): 16 / 16 live pass (978 ms); OracleTests: 19 / 19; FullFeatureDemo: 82 / 82 [MATCH].",
      descZh: "Ubuntu 24.04（.NET 10.0.405、OpenSSL 3.0.13、clang 18.1.3）：0 警告建置與 0 IL 警告 ELF 發佈。AotSmoke（14.68 MiB、0 原生 .so）：16 / 16 實機通過（978 ms）；OracleTests：19 / 19；FullFeatureDemo：82 / 82 [MATCH]。",
      tagsEn: ["ELF NativeAOT", "TCP+TLS Bridge", "0 Native .so"],
      tagsZh: ["ELF NativeAOT", "TCP+TLS 橋接", "0 原生 .so"]
    },
    {
      name: "Android 16 (API 36)",
      badge: "Verified · AOT APK",
      descEn: "net10.0-android (android-x64 7.13 MiB / android-arm64 6.86 MiB, RunAOTCompilation=true, TrimMode=full, 0 warnings, 0 native SNI .so). AndroidSmoke live on KVM emulator: 18 / 18 passed (SslStream.JavaProxy TLS 1.2, BulkCopy, TVP, SQL 2025, UDT, Serilog).",
      descZh: "net10.0-android（android-x64 7.13 MiB / android-arm64 6.86 MiB、完整 AOT 裁剪 0 警告、0 原生 SNI .so）。KVM 模擬器實機 AndroidSmoke：18 / 18 通過（含 JavaProxy TLS 1.2、BulkCopy、TVP、SQL 2025、UDT 與 Serilog）。",
      tagsEn: ["android-arm64", "android-x64", "18 / 18 Pass"],
      tagsZh: ["android-arm64", "android-x64", "18 / 18 通過"]
    }
  ];

  const PACK_COMMANDS = [
    { label: "Build (Release · 0 Warnings)", cmd: "dotnet build .\\MorionSqlClient.sln -c Release --nologo" },
    { label: "Run OrmTests (1,369) & OracleTests (29)", cmd: "dotnet test .\\MorionSqlClient.sln -c Release --no-build --nologo" },
    { label: "Publish & Run NativeAOT Live Smoke (16/16)", cmd: "dotnet publish .\\samples\\Morion.SqlClient.AotSmoke\\Morion.SqlClient.AotSmoke.csproj -c Release -r win-x64" },
    { label: "Pack NuGet v1.1.0 (.nupkg + .snupkg)", cmd: "dotnet pack .\\src\\Morion.SqlClient\\Morion.SqlClient.csproj -c Release --no-build -o .\\artifacts\\nupkg --nologo" },
    { label: "Run Automated Latin-Square Benchmarks", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\bench\\run-benchmark.ps1" },
    { label: "Regenerate API Data & Benchmark Charts", cmd: "powershell -NoProfile -ExecutionPolicy Bypass -File .\\docs\\generate-api-data.ps1" }
  ];

  const PACK_ARTIFACTS = [
    { file: "Morion.SqlClient.1.1.0.nupkg", tag: "1.70 MB DLL + 346 KB SourceGen + props + icon + README" },
    { file: "Morion.SqlClient.1.1.0.snupkg", tag: "Portable PDB Symbols" },
    { file: "Morion.SqlClient.dll", tag: "1,785,344 bytes (1.70 MB · 0 Native SNI)" },
    { file: "Morion.SqlClient.SourceGen.dll", tag: "354,816 bytes (346 KB · netstandard2.0)" },
    { file: "Morion.SqlClient.AotSmoke.exe (win-x64)", tag: "15,268,864 bytes (14.56 MB · 0 IL Warnings)" },
    { file: "Morion.SqlClient.Bench.Aot.exe (win-x64)", tag: "15,221,760 bytes (14.52 MB · 0 IL Warnings)" }
  ];

  let lang = resolveInitialLang();
  let activePkgId = PACKAGES[0].id;
  let activeCat = "all";
  let searchQuery = "";
  let activeCookbookId = COOKBOOK[0].id;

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
    const kw = new Set(["using", "await", "var", "new", "public", "private", "sealed", "record", "class", "struct", "readonly", "static", "void", "bool", "int", "double", "decimal", "string", "byte", "object", "out", "try", "finally", "if", "in", "foreach", "stackalloc", "default", "null", "true", "false", "property"]);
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
    setHref("navTutorialsLink", `tutorials.html${qSuffix}`);
    setHref("navBenchmarksLink", `benchmarks.html${qSuffix}`);
    setHref("navApiLink", `api.html${qSuffix}`);
    setHref("heroTutorialsLink", `tutorials.html${qSuffix}`);
    setHref("heroBenchmarksLink", `benchmarks.html${qSuffix}`);
    setHref("heroApiLink", `api.html${qSuffix}`);
    setHref("footerTutorialsLink", `tutorials.html${qSuffix}`);
    setHref("footerBenchmarksLink", `benchmarks.html${qSuffix}`);
    setHref("footerApiLink", `api.html${qSuffix}`);
    setHref("readmeLink", lang === "zh-TW"
      ? "https://github.com/henry16574/MorionSqlClient/blob/master/README.zh-TW.md"
      : "https://github.com/henry16574/MorionSqlClient/blob/master/README.md");

    const chart = document.getElementById("homeBenchChart");
    if (chart) {
      chart.src = lang === "zh-TW" ? "assets/benchmark_speedup_zh_tw.svg" : "assets/benchmark_speedup_en.svg";
    }
  }

  function renderInstallWidget() {
    const pkg = PACKAGES.find((p) => p.id === activePkgId) || PACKAGES[0];
    document.querySelectorAll("#installTabs .install-tab").forEach((btn) => {
      const on = btn.getAttribute("data-pkg") === pkg.id;
      btn.classList.toggle("active", on);
      btn.setAttribute("aria-selected", on ? "true" : "false");
    });
    document.getElementById("pkgTfmChip").textContent = `TFM: ${pkg.tfm}`;
    document.getElementById("pkgUnsafeChip").textContent = `SNI: ${pkg.sni}`;
    document.getElementById("pkgSizeChip").textContent = `Size: ${pkg.dllSize}`;
    document.getElementById("pkgInstallDesc").textContent = lang === "zh-TW" ? pkg.descZh : pkg.descEn;
    document.getElementById("cliCmdText").textContent = pkg.cli;
    document.getElementById("xmlCmdText").textContent = pkg.xml;
  }

  function renderPackageCards() {
    const grid = document.getElementById("pkgCardsGrid");
    grid.innerHTML = PACKAGES.map((p) => {
      const desc = lang === "zh-TW" ? p.descZh : p.descEn;
      const tags = lang === "zh-TW" ? p.tagsZh : p.tagsEn;
      return `
        <article class="glass-card pkg-card">
          <div class="pkg-card-top">
            <h3 class="pkg-name">${escapeHtml(p.id)}</h3>
            <span class="pkg-badge">${escapeHtml(p.badge)}</span>
          </div>
          <p class="pkg-summary">${escapeHtml(desc)}</p>
          <div class="pkg-tags">${tags.map((x) => `<span class="tag-chip">${escapeHtml(x)}</span>`).join("")}</div>
        </article>`;
    }).join("");
  }

  function renderCategoryPills() {
    const host = document.getElementById("categoryPills");
    const cats = [
      { id: "all", en: "All", zh: "全部" },
      { id: "sni", en: "SNI & Transport", zh: "SNI 傳輸層" },
      { id: "pool", en: "Pooling & MARS", zh: "連線池與 MARS" },
      { id: "orm", en: "Micro-ORM", zh: "Micro-ORM" },
      { id: "sourcegen", en: "SourceGen", zh: "SourceGen" },
      { id: "sql2025", en: "SQL 2025", zh: "SQL 2025" },
      { id: "diag", en: "Diagnostics", zh: "診斷與日誌" },
      { id: "aot", en: "AOT Boundaries", zh: "AOT 邊界" }
    ];
    host.innerHTML = cats.map((c) => `
      <button type="button" class="filter-pill ${activeCat === c.id ? "active" : ""}" data-cat="${c.id}">
        ${escapeHtml(lang === "zh-TW" ? c.zh : c.en)}
      </button>`).join("");
    host.querySelectorAll(".filter-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeCat = btn.getAttribute("data-cat") || "all";
        renderCategoryPills();
        renderMatrix();
      });
    });
  }

  function renderMatrix() {
    const q = searchQuery.trim().toLowerCase();
    const rows = MATRIX.filter((r) => {
      if (activeCat !== "all" && r.cat !== activeCat) return false;
      if (!q) return true;
      const hay = `${r.catEn} ${r.catZh} ${r.capEn} ${r.capZh} ${r.implEn} ${r.implZh} ${r.noteEn} ${r.noteZh}`.toLowerCase();
      return hay.includes(q);
    });

    document.getElementById("matrixCount").textContent = String(rows.length);
    const body = document.getElementById("parityBody");
    const empty = document.getElementById("matrixEmpty");
    if (rows.length === 0) {
      body.innerHTML = "";
      empty.classList.remove("hidden");
      return;
    }
    empty.classList.add("hidden");
    body.innerHTML = rows.map((r) => `
      <tr>
        <td><span class="cat-badge">${escapeHtml(lang === "zh-TW" ? r.catZh : r.catEn)}</span></td>
        <td><strong>${escapeHtml(lang === "zh-TW" ? r.capZh : r.capEn)}</strong></td>
        <td>${lang === "zh-TW" ? r.implZh : r.implEn}</td>
        <td>${lang === "zh-TW" ? r.noteZh : r.noteEn}</td>
      </tr>`).join("");
  }

  function renderCookbook() {
    const tabsHost = document.getElementById("cookbookTabs");
    tabsHost.innerHTML = COOKBOOK.map((c) => `
      <button type="button" class="cookbook-tab ${activeCookbookId === c.id ? "active" : ""}" data-cid="${c.id}">
        ${escapeHtml(lang === "zh-TW" ? c.tabZh : c.tabEn)}
      </button>`).join("");

    tabsHost.querySelectorAll(".cookbook-tab").forEach((btn) => {
      btn.addEventListener("click", () => {
        activeCookbookId = btn.getAttribute("data-cid") || COOKBOOK[0].id;
        renderCookbook();
      });
    });

    const cur = COOKBOOK.find((c) => c.id === activeCookbookId) || COOKBOOK[0];
    document.getElementById("cookbookTitle").textContent = lang === "zh-TW" ? cur.titleZh : cur.titleEn;
    document.getElementById("cookbookCaption").textContent = lang === "zh-TW" ? cur.capZh : cur.capEn;
    document.getElementById("cookbookCode").innerHTML = highlightCSharp(cur.code);
  }

  function renderVerifyAndPack() {
    const vGrid = document.getElementById("verifyGrid");
    vGrid.innerHTML = VERIFY_CARDS.map((v) => {
      const desc = lang === "zh-TW" ? v.descZh : v.descEn;
      const tags = lang === "zh-TW" ? v.tagsZh : v.tagsEn;
      return `
        <article class="glass-card pkg-card">
          <div class="pkg-card-top">
            <h3 class="pkg-name">${escapeHtml(v.name)}</h3>
            <span class="pkg-badge">${escapeHtml(v.badge)}</span>
          </div>
          <p class="pkg-summary">${escapeHtml(desc)}</p>
          <div class="pkg-tags">${tags.map((x) => `<span class="tag-chip">${escapeHtml(x)}</span>`).join("")}</div>
        </article>`;
    }).join("");

    const cmdHost = document.getElementById("packCommands");
    cmdHost.innerHTML = PACK_COMMANDS.map((c, idx) => `
      <div class="cmd-box">
        <div class="cmd-label">${escapeHtml(c.label)}</div>
        <div class="cmd-row">
          <code id="packCmd${idx}">${escapeHtml(c.cmd)}</code>
          <button class="copy-btn" type="button" data-copy-target="packCmd${idx}">${escapeHtml(t("common.copy"))}</button>
        </div>
      </div>`).join("");

    const artHost = document.getElementById("packArtifacts");
    artHost.innerHTML = PACK_ARTIFACTS.map((a) => `
      <li>
        <span>${escapeHtml(a.file)}</span>
        <span class="artifact-tag">${escapeHtml(a.tag)}</span>
      </li>`).join("");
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
    renderInstallWidget();
    renderPackageCards();
    renderCategoryPills();
    renderMatrix();
    renderCookbook();
    renderVerifyAndPack();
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

  document.querySelectorAll("#installTabs .install-tab").forEach((btn) => {
    btn.addEventListener("click", () => {
      activePkgId = btn.getAttribute("data-pkg") || PACKAGES[0].id;
      renderInstallWidget();
    });
  });

  const gSearch = document.getElementById("globalSearch");
  const mSearch = document.getElementById("matrixSearch");
  if (gSearch) {
    gSearch.addEventListener("input", (e) => {
      searchQuery = e.target.value;
      if (mSearch) mSearch.value = searchQuery;
      renderMatrix();
    });
    gSearch.addEventListener("keydown", (e) => {
      if (e.key === "Enter") {
        document.getElementById("features")?.scrollIntoView({ behavior: "smooth" });
      }
    });
  }
  if (mSearch) {
    mSearch.addEventListener("input", (e) => {
      searchQuery = e.target.value;
      if (gSearch) gSearch.value = searchQuery;
      renderMatrix();
    });
  }

  document.getElementById("copyCodeBtn").addEventListener("click", (e) => {
    const cur = COOKBOOK.find((c) => c.id === activeCookbookId) || COOKBOOK[0];
    copyText(cur.code, e.currentTarget);
  });

  document.body.addEventListener("click", (e) => {
    const btn = e.target.closest("[data-copy-target]");
    if (!btn) return;
    const el = document.getElementById(btn.getAttribute("data-copy-target"));
    if (el) copyText(el.textContent || "", btn);
  });
})();
