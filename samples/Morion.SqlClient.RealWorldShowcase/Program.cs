using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

namespace Morion.SqlClient.RealWorldShowcase;

/// <summary>
/// Morion.SqlClient v1.1.0 實務應用端對端案例展示（預設免安裝外部 SQL Server 即可透過真實 TCP SniTcpHandle
/// 與 MS-TDS 7.4 / SQL 2025 協定執行完整驗證；亦支援設定 MORION_SHOWCASE_CONNECTION_STRING 連向真實資料庫 ping 驗證）。
/// </summary>
internal static class Program
{
    private static async Task<int> Main()
    {
        Console.WriteLine("=== Morion.SqlClient v1.1.0 Real-World End-to-End Showcase ===");

        await using var server = new EmbeddedTdsWireServer();
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{server.Port}",
            InitialCatalog = "ShowcaseDb",
            UserID = "showcase_app",
            Password = "Showcase#2027!",
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            VectorTypeSupport = SqlVectorTypeSupport.V2,
            Pooling = true,
            MaxPoolSize = 16,
            ConnectTimeout = 10,
            ApplicationName = "MorionRealWorldShowcase",
        };
        string cs = csb.ConnectionString;

        await RunCase1AiRag1536VectorSearchAsync(cs).ConfigureAwait(false);
        await RunCase2Large256KbWaferTileStreamingAsync(cs).ConfigureAwait(false);
        await RunCase3ZeroAllocQueryIntoGridAndDynamicParamsAsync(cs).ConfigureAwait(false);
        RunCase4SourceGenRowSourceUdtAndConnStringParser();
        await RunOptionalLiveServerPingIfConfiguredAsync().ConfigureAwait(false);

        Require(
            server.TotalCommandsServed == 6 && server.TotalRequestBytesReceived > 524_288,
            $"Expected wire server to serve 6 commands and > 512 KB request traffic, got cmds={server.TotalCommandsServed}, bytes={server.TotalRequestBytesReceived}.");

        SqlConnection.ClearAllPools();
        Console.WriteLine(
            $"ALL REAL-WORLD SHOWCASE CASES PASSED (WireCommands={server.TotalCommandsServed}, ClientUploadedBytes={server.TotalRequestBytesReceived:N0} B).");
        return 0;
    }

    /// <summary>
    /// 案例 1：1536 維 AI RAG 語意檢索（SqlVector&lt;Half&gt; / SqlVector&lt;float&gt; 雙精度傳輸、SqlJson 過濾、Micro-ORM 零反射映射）。
    /// </summary>
    private static async Task RunCase1AiRag1536VectorSearchAsync(string cs)
    {
        const int dims = 1536;
        Half[] rawHalfEmbedding = new Half[dims];
        float[] queryFloatEmbedding = new float[dims];
        for (int i = 0; i < dims; i++)
        {
            // 包含一般正規數、-0.0 與次正規邊界值以涵蓋完整 IEEE 754 binary16 -> binary32 SIMD 轉換路徑
            Half h = (i == 0)
                ? BitConverter.UInt16BitsToHalf(0x8000) // -0.0
                : (i == 1)
                    ? BitConverter.UInt16BitsToHalf(0x0001) // smallest subnormal
                    : (Half)(0.125f + ((i % 32) * 0.0078125f));
            rawHalfEmbedding[i] = h;
            queryFloatEmbedding[i] = (float)h;
        }

        var queryVecF32 = new SqlVector<float>(queryFloatEmbedding);
        var queryVecF16 = new SqlVector<Half>(rawHalfEmbedding);
        var filterJson = new SqlJson("{\"domain\":\"semiconductor\",\"topK\":2}");

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        Require(conn.ServerVersion.StartsWith("17.", StringComparison.Ordinal), $"Case 1: expected SQL 2025 version 17.x, got {conn.ServerVersion}");

        var ragParams = new SqlDynamicParameters(capacity: 3);
        ragParams.Add("@QueryVecF32", queryVecF32, dbType: SqlDbTypeExtensions.Vector);
        ragParams.Add("@QueryVecF16", queryVecF16, dbType: SqlDbTypeExtensions.Vector);
        ragParams.Add("@FilterJson", filterJson, dbType: SqlDbTypeExtensions.Json);

        List<RagChunkHit> hits = await conn.QueryAsync<RagChunkHit>(
            "/* SHOWCASE_RAG_1536 */ SELECT TOP (2) ChunkId, DocTitle, MetadataJson, EmbeddingF32, EmbeddingF16, CosineDistance FROM dbo.KnowledgeChunks ORDER BY CosineDistance ASC;",
            ragParams).ConfigureAwait(false);

        Require(hits.Count == 2, $"Case 1: expected 2 RAG hits, got {hits.Count}");
        RagChunkHit top = hits[0];
        Require(top.ChunkId == 101 && top.DocTitle == "SEMI-F47 Voltage Sag Playbook", "Case 1: top hit metadata mismatch");
        Require(!top.MetadataJson.IsNull && top.MetadataJson.Value.Contains("\"semiconductor\"", StringComparison.Ordinal), "Case 1: SqlJson hydration mismatch");
        Require(!top.EmbeddingF32.IsNull && top.EmbeddingF32.Length == dims, $"Case 1: expected 1536-dim float32 vector, got {top.EmbeddingF32.Length}");
        Require(!top.EmbeddingF16.IsNull && top.EmbeddingF16.Length == dims, $"Case 1: expected 1536-dim float16 vector, got {top.EmbeddingF16.Length}");

        // 驗證 1536 維 float16 與 float32 讀回之每一維數值完全位元精確吻合
        ReadOnlySpan<float> f32Span = top.EmbeddingF32.Memory.Span;
        ReadOnlySpan<Half> f16Span = top.EmbeddingF16.Memory.Span;
        for (int i = 0; i < dims; i++)
        {
            Require(BitConverter.SingleToInt32Bits(f32Span[i]) == BitConverter.SingleToInt32Bits((float)f16Span[i]), $"Case 1: vector lane {i} mismatch");
        }

        Console.WriteLine($"[PASS Case 1] AI RAG 1536-Dim Vector Search (SqlVector<float> + SqlVector<Half> + SqlJson + Micro-ORM Interceptor, TopHit={top.ChunkId}, Dist={top.CosineDistance:F5})");
    }

    /// <summary>
    /// 案例 2：256 KB（262,144 B &gt; 85,000 B LOH 門檻）晶圓檢測大封包雙向傳輸與 SequentialAccess 串流讀取（驗證 HybridLargeIoBufferPool 零 LOH 釘選碎片化）。
    /// </summary>
    private static async Task RunCase2Large256KbWaferTileStreamingAsync(string cs)
    {
        const int payloadBytes = 262_144;
        byte[] uploadPayload = EmbeddedTdsWireServer.CreateDeterministicWaferTile(payloadBytes);
        string expectedSha256 = Convert.ToHexString(SHA256.HashData(uploadPayload));

        // 連續執行 2 輪大封包上傳＋串流下載以驗證緩衝池租借、清零與跨輪重用無髒資料殘留
        for (int round = 1; round <= 2; round++)
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync().ConfigureAwait(false);

            await using var cmd = new SqlCommand(
                "/* SHOWCASE_WAFER_256KB */ SELECT TileId, ServerSha256, WaferPayload FROM dbo.InspectWaferTile(@RawTile);",
                conn);
            cmd.Parameters.Add("@RawTile", SqlDbType.VarBinary, -1).Value = uploadPayload;

            CommandBehavior behavior = (round == 1) ? CommandBehavior.SequentialAccess : CommandBehavior.Default;
            await using SqlDataReader reader = await cmd.ExecuteReaderAsync(behavior).ConfigureAwait(false);
            Require(await reader.ReadAsync().ConfigureAwait(false), $"Case 2 (round {round}): expected wafer tile row");

            int tileId = reader.GetInt32(0);
            string serverSha = reader.GetString(1);
            Require(tileId == 7 && serverSha == expectedSha256, $"Case 2 (round {round}): server SHA-256 mismatch");

            byte[] downloaded;
            if (round == 1)
            {
                await using Stream blobStream = reader.GetStream(2);
                using var copy = new MemoryStream(payloadBytes);
                await blobStream.CopyToAsync(copy).ConfigureAwait(false);
                downloaded = copy.ToArray();
            }
            else
            {
                downloaded = reader.GetFieldValue<byte[]>(2);
            }

            string clientSha = Convert.ToHexString(SHA256.HashData(downloaded));
            Require(downloaded.Length == payloadBytes && clientSha == expectedSha256, $"Case 2 (round {round}): 256 KB payload SHA-256 mismatch");
        }

        Console.WriteLine($"[PASS Case 2] 256 KB Wafer Tile Bidirectional Streaming & Reuse (262,144 B x 2 rounds, SHA-256={expectedSha256[..16]}...)");
    }

    /// <summary>
    /// 案例 3：呼叫端自有緩衝區零 List 配置映射（QueryIntoAsync）、多結果集（QueryMultipleAsync / SqlGridReader）與預存程序 OUTPUT / ReturnValue 讀回。
    /// </summary>
    private static async Task RunCase3ZeroAllocQueryIntoGridAndDynamicParamsAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        // 1. QueryIntoAsync(Memory<T>): 直接填充呼叫端預配置陣列，免配置 List<T>
        TelemetrySnapshotRow[] callerBuffer = new TelemetrySnapshotRow[20];
        int written = await conn.QueryIntoAsync(
            "/* SHOWCASE_TELEMETRY_SNAPSHOT */ SELECT EventId, SensorCode, ReadingValue, LotSequence, IsAlarm FROM dbo.TelemetrySnapshots WHERE LotId = @lotId;",
            callerBuffer.AsMemory(),
            new { lotId = 42 }).ConfigureAwait(false);
        Require(written == 16 && callerBuffer[0].EventId == 1001 && callerBuffer[15].SensorCode == "PT-16" && callerBuffer[3].IsAlarm,
            $"Case 3: QueryIntoAsync mismatch (written={written})");

        // 2. QueryMultipleAsync (SqlGridReader): 單一往返同時讀取統計標量列與明細結果集
        await using (SqlGridReader grid = await conn.QueryMultipleAsync(
            "/* SHOWCASE_TELEMETRY_GRID */ SELECT TotalEvents, AlarmEvents, MeanReading FROM dbo.TelemetrySummary; SELECT EventId, SensorCode, ReadingValue, LotSequence, IsAlarm FROM dbo.TelemetrySnapshots;").ConfigureAwait(false))
        {
            TelemetryBatchSummary summary = await grid.ReadSingleAsync<TelemetryBatchSummary>().ConfigureAwait(false);
            List<TelemetrySnapshotRow> details = await grid.ReadAsync<TelemetrySnapshotRow>().ConfigureAwait(false);
            Require(summary.TotalEvents == 16 && summary.AlarmEvents == 4 && Math.Abs(summary.MeanReading - 107.5) < 1e-6 && details.Count == 16,
                "Case 3: QueryMultipleAsync/SqlGridReader mismatch");
        }

        // 3. Stored Procedure RPC with SqlDynamicParameters OUTPUT & ReturnValue
        var dp = new SqlDynamicParameters(capacity: 4);
        dp.Add("@LotCode", "LOT-2027-A1", SqlDbType.NVarChar, size: 32);
        dp.Add("@AcceptedCount", dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        dp.Add("@TotalMicronScore", dbType: SqlDbType.Int, direction: ParameterDirection.Output);
        dp.Add("@ProcStatus", dbType: SqlDbType.Int, direction: ParameterDirection.ReturnValue);

        await conn.ExecuteAsync("dbo.usp_SettleWaferLot", dp, commandType: CommandType.StoredProcedure).ConfigureAwait(false);
        int accepted = dp.Get<int>("@AcceptedCount");
        int micronScore = dp.Get<int>("@TotalMicronScore");
        int procStatus = dp.Get<int>("@ProcStatus");
        Require(accepted == 16 && micronScore == 4825 && procStatus == 200,
            $"Case 3: StoredProcedure OUTPUT/ReturnValue mismatch (accepted={accepted}, score={micronScore}, status={procStatus})");

        Console.WriteLine($"[PASS Case 3] Zero-Alloc QueryIntoAsync ({written} rows), SqlGridReader Multi-Result & StoredProc OUTPUT/ReturnValue (Status={procStatus})");
    }

    /// <summary>
    /// 案例 4：編譯期 [SqlRowSource] 強型別串流 DbDataReader、[SqlUdt] 雙格式二進位序列化與 SqlConnectionStringBuilder Span 解析器驗證。
    /// </summary>
    private static void RunCase4SourceGenRowSourceUdtAndConnStringParser()
    {
        var ingestionRows = new[]
        {
            new WaferDefectIngestionRow { DefectId = 1, WaferCode = "W25-001", MicronArea = 0.4250m, ClassifierTag = "Particle", IsCritical = true },
            new WaferDefectIngestionRow { DefectId = 2, WaferCode = "W25-002", MicronArea = 0.1125m, ClassifierTag = null, IsCritical = false },
            new WaferDefectIngestionRow { DefectId = 3, WaferCode = "W25-003", MicronArea = 1.8750m, ClassifierTag = "MicroScratch", IsCritical = true },
        };

        using DbDataReader typedReader = ingestionRows.ToSqlDataReader();
        Require(typedReader.FieldCount == 5, $"Case 4: expected 5 [SqlRowSource] columns, got {typedReader.FieldCount}");
        int count = 0;
        decimal areaSum = 0m;
        int nullTags = 0;
        while (typedReader.Read())
        {
            count++;
            areaSum += typedReader.GetDecimal(2);
            if (typedReader.IsDBNull(3))
            {
                nullTags++;
            }
        }

        Require(count == 3 && areaSum == 2.4125m && nullTags == 1, "Case 4: [SqlRowSource] DbDataReader streaming mismatch");

        Require(SqlUdtRegistry.TryGetByName("dbo.WaferStageCoord", out SqlUdtRegistration? coordReg) && coordReg is not null,
            "Case 4: [SqlUdt] dbo.WaferStageCoord ModuleInitializer registration missing");
        var coord = new WaferStageCoord(-12450.375, 88320.125);
        using (var ms = new MemoryStream())
        {
            coordReg.Serialize(ms, coord);
            ms.Position = 0;
            var roundtrip = (WaferStageCoord)coordReg.Deserialize(ms);
            Require(Math.Abs(roundtrip.DieXMicrons - (-12450.375)) < 1e-9 && Math.Abs(roundtrip.DieYMicrons - 88320.125) < 1e-9,
                "Case 4: WaferStageCoord IBinarySerialize roundtrip mismatch");
        }

        Require(SqlUdtRegistry.TryGet(typeof(LotTimestampStamp), out SqlUdtRegistration? stampReg) && stampReg is not null,
            "Case 4: [SqlUdt] LotTimestampStamp Format.Native registration missing");
        var stamp = new LotTimestampStamp { LotNumber = 708, UnixNanoseconds = 1_798_812_000_123_456_789L };
        using (var ms = new MemoryStream())
        {
            stampReg.Serialize(ms, stamp);
            ms.Position = 0;
            var roundtripStamp = (LotTimestampStamp)stampReg.Deserialize(ms);
            Require(roundtripStamp.LotNumber == 708 && roundtripStamp.UnixNanoseconds == 1_798_812_000_123_456_789L,
                "Case 4: LotTimestampStamp Format.Native roundtrip mismatch");
        }

        var parsed = new SqlConnectionStringBuilder(
            "Server=tcp:sql2025.internal,1433;Database=FabTelemetry;Trusted_Connection=False;UID=svc_fab;PWD=Secret!42;Encrypt=Mandatory;TrustServerCertificate=True;Vector Type Support=v2;Max Pool Size=64");
        Require(parsed.DataSource == "tcp:sql2025.internal,1433"
            && parsed.InitialCatalog == "FabTelemetry"
            && parsed.VectorTypeSupport == SqlVectorTypeSupport.V2
            && parsed.MaxPoolSize == 64,
            "Case 4: SqlConnectionStringBuilder Span parser mismatch");

        Console.WriteLine("[PASS Case 4] SourceGen [SqlRowSource] DbDataReader, [SqlUdt] Binary/Native Codecs & ConnectionString Span Parser");
    }

    private static async Task RunOptionalLiveServerPingIfConfiguredAsync()
    {
        string? liveCs = Environment.GetEnvironmentVariable("MORION_SHOWCASE_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(liveCs))
        {
            return;
        }

        await using var liveConn = new SqlConnection(liveCs);
        await liveConn.OpenAsync().ConfigureAwait(false);
        int echo = await liveConn.ExecuteScalarAsync<int>("SELECT 42;").ConfigureAwait(false);
        Require(echo == 42, $"Live SQL Server ping expected 42, got {echo}");
        Console.WriteLine($"[PASS Case 5] Live SQL Server Connection Verified (ServerVersion={liveConn.ServerVersion})");
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Showcase verification failed: " + message);
        }
    }
}
