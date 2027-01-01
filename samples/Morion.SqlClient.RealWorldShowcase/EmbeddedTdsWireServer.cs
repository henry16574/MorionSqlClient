using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Morion.SqlClient.RealWorldShowcase;

/// <summary>
/// 內嵌式輕量級 MS-TDS 7.4 + SQL Server 2025 (JSON / VECTOR float32 &amp; float16 / PLP 256 KB BLOB / RPC OUTPUT)
/// 本機迴路協定伺服器，供無預裝 SQL Server 2025 的開發環境、CI 或 NuGet 封裝消費者直接透過真實
/// <c>SqlConnection</c>（<c>SniTcpHandle</c> + <c>TdsParser</c>）執行端對端案例驗證。
/// </summary>
internal sealed class EmbeddedTdsWireServer : IAsyncDisposable
{
    private const byte MtSqlBatch = 0x01;
    private const byte MtRpc = 0x03;
    private const byte MtTokens = 0x04;
    private const byte MtAttention = 0x06;
    private const byte MtLogin7 = 0x10;
    private const byte MtPreLogin = 0x12;

    private const byte StEom = 0x01;
    private const byte StAttnAck = 0x02;
    private const int NegotiatedPacketSize = 8192;

    private static readonly byte[] s_latin1Collation = [0x09, 0x04, 0xD0, 0x00, 0x34];

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly Task _acceptLoop;
    private int _disposed;
    private long _totalRequestBytesReceived;
    private int _totalCommandsServed;

    public EmbeddedTdsWireServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    public long TotalRequestBytesReceived => Interlocked.Read(ref _totalRequestBytesReceived);

    public int TotalCommandsServed => Volatile.Read(ref _totalCommandsServed);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _clients.Add(client);
                _ = Task.Run(() => ServeClientAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task ServeClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            NetworkStream stream = client.GetStream();
            int packetSize = 4096;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    (byte msgType, byte[] payload) = await ReadTdsMessageAsync(stream, ct).ConfigureAwait(false);
                    if (msgType == 0)
                    {
                        break;
                    }

                    Interlocked.Add(ref _totalRequestBytesReceived, payload.Length);

                    switch (msgType)
                    {
                        case MtPreLogin:
                            await SendPacketsAsync(stream, MtTokens, StEom, BuildPreLoginResponse(), packetSize, ct).ConfigureAwait(false);
                            break;

                        case MtLogin7:
                            bool ackVectorV2 = ContainsVectorFeatureRequest(payload, out byte reqVecVer);
                            byte[] loginTokens = BuildLoginAckResponse(ackVectorV2 ? reqVecVer : (byte)0);
                            packetSize = NegotiatedPacketSize;
                            await SendPacketsAsync(stream, MtTokens, StEom, loginTokens, packetSize, ct).ConfigureAwait(false);
                            break;

                        case MtAttention:
                            await SendPacketsAsync(stream, MtTokens, (byte)(StEom | StAttnAck), BuildDoneToken(0x0020, 0, 0), packetSize, ct).ConfigureAwait(false);
                            break;

                        case MtSqlBatch:
                        case MtRpc:
                            Interlocked.Increment(ref _totalCommandsServed);
                            byte[] responseTokens = DispatchCommand(msgType, payload);
                            await SendPacketsAsync(stream, MtTokens, StEom, responseTokens, packetSize, ct).ConfigureAwait(false);
                            break;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static bool ContainsVectorFeatureRequest(ReadOnlySpan<byte> login7, out byte version)
    {
        // FeatureExt block inside Login7 carries [FeatureId=0x0E][Len=1,0,0,0][Ver=1|2]...[0xFF].
        for (int i = 36; i <= login7.Length - 7; i++)
        {
            if (login7[i] == 0x0E &&
                BinaryPrimitives.ReadUInt32LittleEndian(login7.Slice(i + 1, 4)) == 1 &&
                (login7[i + 5] == 1 || login7[i + 5] == 2))
            {
                version = login7[i + 5];
                return true;
            }
        }

        version = 0;
        return false;
    }

    private static byte[] BuildPreLoginResponse()
    {
        // 5 options (5 * 5 = 25 bytes) + LASTOPT (1 byte) = 26-byte option directory (0x001A)
        byte[] buf = new byte[36];
        int p = 0;
        // Option 0: VERSION (offset 26, len 6) -> SQL Server 2025 (17.0.4025)
        buf[p++] = 0x00; buf[p++] = 0x00; buf[p++] = 26; buf[p++] = 0x00; buf[p++] = 0x06;
        // Option 1: ENCRYPT (offset 32, len 1) -> NOT_SUP (0x02) for Encrypt=Optional plaintext loopback
        buf[p++] = 0x01; buf[p++] = 0x00; buf[p++] = 32; buf[p++] = 0x00; buf[p++] = 0x01;
        // Option 2: INSTANCE (offset 33, len 1)
        buf[p++] = 0x02; buf[p++] = 0x00; buf[p++] = 33; buf[p++] = 0x00; buf[p++] = 0x01;
        // Option 4: MARS (offset 34, len 1)
        buf[p++] = 0x04; buf[p++] = 0x00; buf[p++] = 34; buf[p++] = 0x00; buf[p++] = 0x01;
        // Option 6: FEDAUTHREQUIRED (offset 35, len 1)
        buf[p++] = 0x06; buf[p++] = 0x00; buf[p++] = 35; buf[p++] = 0x00; buf[p++] = 0x01;
        // Terminator
        buf[p++] = 0xFF;

        // Payload (10 bytes)
        buf[p++] = 17; buf[p++] = 0; buf[p++] = 0x0F; buf[p++] = 0xB9; buf[p++] = 0; buf[p++] = 0;
        buf[p++] = 0x02; // EncryptionOptions.NOT_SUP
        buf[p++] = 0x00; // INSTANCE
        buf[p++] = 0x00; // MARS off
        buf[p++] = 0x00; // FEDAUTH off
        return buf;
    }

    private static byte[] BuildLoginAckResponse(byte vectorVersion)
    {
        using var ms = new MemoryStream(256);

        // 1. ENVCHANGE: Database = ShowcaseDb (from master)
        WriteEnvChangeString(ms, envType: 1, newVal: "ShowcaseDb", oldVal: "master");
        // 2. ENVCHANGE: PacketSize = 8192 (from 4096)
        WriteEnvChangeString(ms, envType: 4, newVal: "8192", oldVal: "4096");
        // 3. ENVCHANGE: Collation = Latin1_General_CI_AS
        ms.WriteByte(0xE3);
        WriteUInt16LE(ms, 8);
        ms.WriteByte(7);
        ms.WriteByte(5);
        ms.Write(s_latin1Collation);
        ms.WriteByte(0);

        // 4. LOGINACK (0xAD): Interface=1, TDS 7.4 (0x74000004 BE), "Microsoft SQL Server", 17.0.4025
        const string prog = "Microsoft SQL Server";
        byte[] progBytes = Encoding.Unicode.GetBytes(prog);
        ms.WriteByte(0xAD);
        WriteUInt16LE(ms, (ushort)(1 + 4 + 1 + progBytes.Length + 4));
        ms.WriteByte(0x01);
        ms.Write([0x74, 0x00, 0x00, 0x04]);
        ms.WriteByte((byte)prog.Length);
        ms.Write(progBytes);
        ms.Write([17, 0, 0x0F, 0xB9]);

        // 5. FEATUREEXTACK (0xAE): UTF8 (0x0A -> 1), JSON (0x0D -> 1), optional VECTOR (0x0E -> vectorVersion)
        ms.WriteByte(0xAE);
        ms.WriteByte(0x0A); WriteUInt32LE(ms, 1); ms.WriteByte(0x01);
        ms.WriteByte(0x0D); WriteUInt32LE(ms, 1); ms.WriteByte(0x01);
        if (vectorVersion > 0)
        {
            ms.WriteByte(0x0E); WriteUInt32LE(ms, 1); ms.WriteByte(vectorVersion);
        }

        ms.WriteByte(0xFF); // FEATUREEXT_TERMINATOR

        // 6. Final DONE token
        ms.Write(BuildDoneToken(0x0000, 0, 0));
        return ms.ToArray();
    }

    private static byte[] DispatchCommand(byte msgType, ReadOnlySpan<byte> payload)
    {
        string decodedText = Encoding.Unicode.GetString(payload);

        if (decodedText.Contains("SHOWCASE_RAG_1536", StringComparison.Ordinal))
        {
            return BuildRag1536ResultSet(payload.Length);
        }

        if (decodedText.Contains("SHOWCASE_WAFER_256KB", StringComparison.Ordinal))
        {
            return BuildWafer256KbResultSet(payload);
        }

        if (decodedText.Contains("SHOWCASE_TELEMETRY_SNAPSHOT", StringComparison.Ordinal))
        {
            return BuildTelemetrySnapshotResultSet();
        }

        if (decodedText.Contains("SHOWCASE_TELEMETRY_GRID", StringComparison.Ordinal))
        {
            return BuildTelemetryMultiResultSet();
        }

        if (msgType == MtRpc && decodedText.Contains("usp_SettleWaferLot", StringComparison.Ordinal))
        {
            return BuildSettleLotRpcOutputResponse();
        }

        // Default lightweight scalar ping (SELECT 1)
        using var ms = new MemoryStream(64);
        ms.WriteByte(0x81); // COLMETADATA (1 col: PingOk INT NOT NULL)
        WriteUInt16LE(ms, 1);
        WriteColMetaInt32(ms, "PingOk", nullable: false);
        ms.WriteByte(0xD1); // ROW
        WriteInt32LE(ms, 1);
        ms.Write(BuildDoneToken(0x0010, 0x00C1, 1));
        return ms.ToArray();
    }

    private static byte[] BuildRag1536ResultSet(int receivedRpcBytes)
    {
        // Verify client actually transmitted the 1536-dim float32 query vector (> 6,144 bytes) in RPC payload
        if (receivedRpcBytes < 1536 * sizeof(float))
        {
            throw new InvalidOperationException($"Expected >= 6144-byte 1536-dim vector RPC payload, got {receivedRpcBytes}.");
        }

        const int dims = 1536;
        using var ms = new MemoryStream(24_576);

        // COLMETADATA: ChunkId INT, DocTitle NVARCHAR(128), MetadataJson JSON, EmbeddingF32 VECTOR(1536), EmbeddingF16 VECTOR(1536, float16), CosineDistance FLOAT
        ms.WriteByte(0x81);
        WriteUInt16LE(ms, 6);
        WriteColMetaInt32(ms, "ChunkId", nullable: false);
        WriteColMetaNVarChar(ms, "DocTitle", maxByteLen: 256);
        WriteColMetaJson(ms, "MetadataJson");
        WriteColMetaVector(ms, "EmbeddingF32", dimensions: dims, elementType: 0); // Float32
        WriteColMetaVector(ms, "EmbeddingF16", dimensions: dims, elementType: 1); // Float16
        WriteColMetaFloat64(ms, "CosineDistance");

        (int Id, string Title, string Json, double Dist, float BaseVal)[] rows =
        [
            (101, "SEMI-F47 Voltage Sag Playbook", "{\"domain\":\"semiconductor\",\"tier\":1,\"verified\":true}", 0.03125, 0.125f),
            (204, "UPW Particle Counter Calibration", "{\"domain\":\"micro-contamination\",\"tier\":2,\"verified\":true}", 0.08750, -0.250f),
        ];

        float[] f32 = new float[dims];
        Half[] f16 = new Half[dims];
        foreach ((int id, string title, string json, double dist, float baseVal) in rows)
        {
            for (int i = 0; i < dims; i++)
            {
                Half h = (Half)(baseVal + ((i % 16) * 0.015625f));
                f16[i] = h;
                f32[i] = (float)h;
            }

            ms.WriteByte(0xD1); // ROW
            WriteInt32LE(ms, id);
            WriteNVarCharValue(ms, title);
            WritePlpBytes(ms, Encoding.UTF8.GetBytes(json));
            WriteVectorF32Value(ms, f32);
            WriteVectorF16Value(ms, f16);
            ms.WriteByte(8); // SQLFLTN length = 8
            WriteDoubleLE(ms, dist);
        }

        ms.Write(BuildDoneToken(0x0010, 0x00C1, rows.Length));
        return ms.ToArray();
    }

    private static byte[] BuildWafer256KbResultSet(ReadOnlySpan<byte> requestPayload)
    {
        // Deterministic 256 KB (262,144 B > 85,000 B LOH threshold) industrial wafer tile payload
        const int blobLen = 262_144;
        if (requestPayload.Length < blobLen)
        {
            throw new InvalidOperationException($"Expected >= 262,144-byte large parameter upload, got {requestPayload.Length}.");
        }

        byte[] waferTile = CreateDeterministicWaferTile(blobLen);
        string shaHex = Convert.ToHexString(SHA256.HashData(waferTile));

        using var ms = new MemoryStream(blobLen + 512);
        ms.WriteByte(0x81);
        WriteUInt16LE(ms, 3);
        WriteColMetaInt32(ms, "TileId", nullable: false);
        WriteColMetaNVarChar(ms, "ServerSha256", maxByteLen: 128);
        WriteColMetaVarBinaryMax(ms, "WaferPayload");

        ms.WriteByte(0xD1);
        WriteInt32LE(ms, 7);
        WriteNVarCharValue(ms, shaHex);
        // Multi-chunk PLP framing (64 KB chunks) exercising TdsParserStateObject + HybridLargeIoBufferPool + SequentialAccess Stream
        WritePlpBytes(ms, waferTile, maxChunkSize: 65_536);

        ms.Write(BuildDoneToken(0x0010, 0x00C1, 1));
        return ms.ToArray();
    }

    internal static byte[] CreateDeterministicWaferTile(int length)
    {
        byte[] data = GC.AllocateUninitializedArray<byte>(length);
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 31 + (i >> 8) * 17 + 0x5A) & 0xFF);
        }

        return data;
    }

    private static byte[] BuildTelemetrySnapshotResultSet()
    {
        using var ms = new MemoryStream(2048);
        AppendTelemetryRowsResultSet(ms, rowCount: 16, moreResultsFollow: false);
        return ms.ToArray();
    }

    private static byte[] BuildTelemetryMultiResultSet()
    {
        using var ms = new MemoryStream(2560);
        // Result set 1: Summary row
        ms.WriteByte(0x81);
        WriteUInt16LE(ms, 3);
        WriteColMetaInt32(ms, "TotalEvents", nullable: false);
        WriteColMetaInt32(ms, "AlarmEvents", nullable: false);
        WriteColMetaFloat64(ms, "MeanReading");

        ms.WriteByte(0xD1);
        WriteInt32LE(ms, 16);
        WriteInt32LE(ms, 4);
        ms.WriteByte(8);
        WriteDoubleLE(ms, 107.5);
        ms.Write(BuildDoneToken(0x0011, 0x00C1, 1)); // DONE_COUNT | DONE_MORE

        // Result set 2: Detail rows
        AppendTelemetryRowsResultSet(ms, rowCount: 16, moreResultsFollow: false);
        return ms.ToArray();
    }

    private static void AppendTelemetryRowsResultSet(MemoryStream ms, int rowCount, bool moreResultsFollow)
    {
        ms.WriteByte(0x81);
        WriteUInt16LE(ms, 5);
        WriteColMetaInt32(ms, "EventId", nullable: false);
        WriteColMetaNVarChar(ms, "SensorCode", maxByteLen: 64);
        WriteColMetaFloat64(ms, "ReadingValue");
        WriteColMetaInt32(ms, "LotSequence", nullable: false);
        WriteColMetaBit(ms, "IsAlarm");

        for (int i = 1; i <= rowCount; i++)
        {
            ms.WriteByte(0xD1);
            WriteInt32LE(ms, 1000 + i);
            WriteNVarCharValue(ms, $"PT-{i:D2}");
            ms.WriteByte(8);
            WriteDoubleLE(ms, 100.0 + (i * 1.0) - 1.0);
            WriteInt32LE(ms, i * 10);
            ms.WriteByte((byte)((i % 4 == 0) ? 1 : 0));
        }

        ushort status = (ushort)(0x0010 | (moreResultsFollow ? 0x0001 : 0x0000));
        ms.Write(BuildDoneToken(status, 0x00C1, rowCount));
    }

    private static byte[] BuildSettleLotRpcOutputResponse()
    {
        using var ms = new MemoryStream(256);
        // RETURNVALUE #1: @AcceptedCount = 16 (SQLINTN 0x26, maxLen 4, valLen 4)
        WriteReturnValueInt32(ms, ordinal: 1, paramName: "@AcceptedCount", value: 16);
        // RETURNVALUE #2: @TotalMicronScore = 4825 (SQLINTN 0x26)
        WriteReturnValueInt32(ms, ordinal: 2, paramName: "@TotalMicronScore", value: 4825);
        // RETURNSTATUS (0x79): stored procedure return code = 200
        ms.WriteByte(0x79);
        WriteInt32LE(ms, 200);
        // DONEPROC (0xFE)
        ms.WriteByte(0xFE);
        WriteUInt16LE(ms, 0x0000);
        WriteUInt16LE(ms, 0x00E0);
        WriteInt64LE(ms, 0);
        return ms.ToArray();
    }

    private static void WriteColMetaInt32(Stream s, string name, bool nullable)
    {
        WriteUInt32LE(s, 0); // userType
        s.WriteByte(nullable ? (byte)0x01 : (byte)0x00);
        s.WriteByte(0x00);
        if (nullable)
        {
            s.WriteByte(0x26); // SQLINTN
            s.WriteByte(4);
        }
        else
        {
            s.WriteByte(0x38); // SQLINT4
        }

        WriteBVarChar(s, name);
    }

    private static void WriteColMetaBit(Stream s, string name)
    {
        WriteUInt32LE(s, 0);
        s.WriteByte(0x00);
        s.WriteByte(0x00);
        s.WriteByte(0x32); // SQLBIT (fixed 1 byte)
        WriteBVarChar(s, name);
    }

    private static void WriteColMetaFloat64(Stream s, string name)
    {
        WriteUInt32LE(s, 0);
        s.WriteByte(0x01); // nullable
        s.WriteByte(0x00);
        s.WriteByte(0x6D); // SQLFLTN
        s.WriteByte(8);
        WriteBVarChar(s, name);
    }

    private static void WriteColMetaNVarChar(Stream s, string name, ushort maxByteLen)
    {
        WriteUInt32LE(s, 0);
        s.WriteByte(0x01);
        s.WriteByte(0x00);
        s.WriteByte(0xE7); // SQLNVARCHAR
        WriteUInt16LE(s, maxByteLen);
        s.Write(s_latin1Collation);
        WriteBVarChar(s, name);
    }

    private static void WriteColMetaVarBinaryMax(Stream s, string name)
    {
        WriteUInt32LE(s, 0);
        s.WriteByte(0x01);
        s.WriteByte(0x00);
        s.WriteByte(0xA5); // SQLBIGVARBINARY
        WriteUInt16LE(s, 0xFFFF); // VARBINARY(MAX) PLP
        WriteBVarChar(s, name);
    }

    private static void WriteColMetaJson(Stream s, string name)
    {
        WriteUInt32LE(s, 0);
        s.WriteByte(0x01);
        s.WriteByte(0x00);
        s.WriteByte(0xF4); // SQLJSON (PLP UTF-8, no length/collation)
        WriteBVarChar(s, name);
    }

    private static void WriteColMetaVector(Stream s, string name, int dimensions, byte elementType)
    {
        int elemSize = elementType == 1 ? 2 : 4;
        ushort wireMaxLen = checked((ushort)(8 + (dimensions * elemSize)));
        WriteUInt32LE(s, 0);
        s.WriteByte(0x01);
        s.WriteByte(0x00);
        s.WriteByte(0xF5); // SQLVECTOR
        WriteUInt16LE(s, wireMaxLen);
        s.WriteByte(elementType); // scale = elementType (0=Float32, 1=Float16)
        WriteBVarChar(s, name);
    }

    private static void WriteNVarCharValue(Stream s, string value)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(value);
        WriteUInt16LE(s, (ushort)bytes.Length);
        s.Write(bytes);
    }

    private static void WritePlpBytes(Stream s, ReadOnlySpan<byte> data, int maxChunkSize = 32_768)
    {
        WriteUInt64LE(s, (ulong)data.Length);
        int offset = 0;
        while (offset < data.Length)
        {
            int chunk = Math.Min(maxChunkSize, data.Length - offset);
            WriteUInt32LE(s, (uint)chunk);
            s.Write(data.Slice(offset, chunk));
            offset += chunk;
        }

        WriteUInt32LE(s, 0); // PLP terminator
    }

    private static void WriteVectorF32Value(Stream s, ReadOnlySpan<float> values)
    {
        ushort wireLen = checked((ushort)(8 + (values.Length * sizeof(float))));
        WriteUInt16LE(s, wireLen);
        Span<byte> hdr = [0xA9, 0x01, 0, 0, 0x00, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(2, 2), (ushort)values.Length);
        s.Write(hdr);
        s.Write(MemoryMarshal.AsBytes(values));
    }

    private static void WriteVectorF16Value(Stream s, ReadOnlySpan<Half> values)
    {
        ushort wireLen = checked((ushort)(8 + (values.Length * 2)));
        WriteUInt16LE(s, wireLen);
        Span<byte> hdr = [0xA9, 0x01, 0, 0, 0x01, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(2, 2), (ushort)values.Length);
        s.Write(hdr);
        s.Write(MemoryMarshal.AsBytes(values));
    }

    private static void WriteReturnValueInt32(Stream s, ushort ordinal, string paramName, int value)
    {
        s.WriteByte(0xAC); // SQLRETURNVALUE
        WriteUInt16LE(s, ordinal);
        WriteBVarChar(s, paramName);
        s.WriteByte(0x01); // OUTPUT parameter status
        WriteUInt32LE(s, 0); // userType
        s.WriteByte(0x01); // flags lo
        s.WriteByte(0x00); // flags hi
        s.WriteByte(0x26); // SQLINTN
        s.WriteByte(4);    // maxLen = 4
        s.WriteByte(4);    // actualLen = 4
        WriteInt32LE(s, value);
    }

    private static void WriteEnvChangeString(Stream s, byte envType, string newVal, string oldVal)
    {
        byte[] newBytes = Encoding.Unicode.GetBytes(newVal);
        byte[] oldBytes = Encoding.Unicode.GetBytes(oldVal);
        s.WriteByte(0xE3);
        WriteUInt16LE(s, (ushort)(1 + 1 + newBytes.Length + 1 + oldBytes.Length));
        s.WriteByte(envType);
        s.WriteByte((byte)newVal.Length);
        s.Write(newBytes);
        s.WriteByte((byte)oldVal.Length);
        s.Write(oldBytes);
    }

    private static byte[] BuildDoneToken(ushort status, ushort curCmd, long rowCount)
    {
        byte[] b = new byte[13];
        b[0] = 0xFD;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1, 2), status);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(3, 2), curCmd);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(5, 8), rowCount);
        return b;
    }

    private static void WriteBVarChar(Stream s, string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        s.WriteByte((byte)text.Length);
        s.Write(bytes);
    }

    private static void WriteUInt16LE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt32LE(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt32LE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteInt64LE(Stream s, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteUInt64LE(Stream s, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteDoubleLE(Stream s, double v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(b, v);
        s.Write(b);
    }

    private static async Task<(byte MsgType, byte[] Payload)> ReadTdsMessageAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] hdr = new byte[8];
        using var body = new MemoryStream();
        byte msgType = 0;

        while (true)
        {
            int gotHdr = await ReadExactOrEofAsync(stream, hdr, ct).ConfigureAwait(false);
            if (gotHdr == 0)
            {
                return (0, []);
            }

            if (gotHdr < 8)
            {
                throw new EndOfStreamException("Truncated 8-byte TDS header.");
            }

            msgType = hdr[0];
            byte status = hdr[1];
            int totalLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2));
            int chunkLen = totalLen - 8;
            if (chunkLen > 0)
            {
                byte[] chunk = new byte[chunkLen];
                int gotChunk = await ReadExactOrEofAsync(stream, chunk, ct).ConfigureAwait(false);
                if (gotChunk < chunkLen)
                {
                    throw new EndOfStreamException("Truncated TDS packet payload.");
                }

                body.Write(chunk, 0, chunkLen);
            }

            if ((status & StEom) != 0)
            {
                return (msgType, body.ToArray());
            }
        }
    }

    private static async Task<int> ReadExactOrEofAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return offset;
            }

            offset += n;
        }

        return offset;
    }

    private static async Task SendPacketsAsync(NetworkStream stream, byte msgType, byte finalStatus, ReadOnlyMemory<byte> payload, int maxPacketSize, CancellationToken ct)
    {
        int maxData = maxPacketSize - 8;
        int offset = 0;
        byte packetId = 1;
        do
        {
            int chunk = Math.Min(maxData, payload.Length - offset);
            bool isLast = (offset + chunk) >= payload.Length;
            byte[] packet = new byte[8 + chunk];
            packet[0] = msgType;
            packet[1] = isLast ? finalStatus : (byte)0x00;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)(8 + chunk));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 55); // SPID = 55
            packet[6] = packetId++;
            packet[7] = 0;
            if (chunk > 0)
            {
                payload.Slice(offset, chunk).CopyTo(packet.AsMemory(8));
            }

            await stream.WriteAsync(packet, ct).ConfigureAwait(false);
            offset += chunk;
        }
        while (offset < payload.Length);

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch (SocketException)
        {
        }

        while (_clients.TryTake(out TcpClient? c))
        {
            try
            {
                c.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }
}
