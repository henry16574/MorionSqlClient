using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

#if !OFFICIAL_SQLCLIENT
[SqlRowSource(TableName = "dbo.Mono8Tiles")]
#endif
public sealed class Mono8TileRow
{
#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 0)]
#endif
    public int TileId { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 1)]
#endif
    public short Width { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 2)]
#endif
    public short Height { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 3)]
#endif
    public long PixelHash { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 4)]
#endif
    public byte[] PixelData { get; set; } = Array.Empty<byte>();
}

internal sealed record Mono8BenchResult(
    string Id,
    string Name,
    double ElapsedMs,
    double ImagesPerSec,
    double MiBPerSec,
    double AllocMb,
    double PeakWsMb,
    int VerifiedTiles,
    long TotalBytes,
    long Checksum);

internal static class Mono8TileBench
{
    private const int TileWidth = 256;
    private const int TileHeight = 256;
    private const int TileBytes = TileWidth * TileHeight; // 65,536 bytes (Mono8)

    internal static async Task RunAsync(string expCs, string tsvOutPath, string label, int tileCount = 50_000)
    {
        string fastCs = new SqlConnectionStringBuilder(expCs) { Pooling = true, PacketSize = 32767 }.ConnectionString;
        await PrepareTableAsync(fastCs).ConfigureAwait(false);

        long[] expectedHashes = new long[tileCount];
        long expectedXorHash = 0;

        var results = new List<Mono8BenchResult>(3);
        results.Add(await RunM1WriteAsync(fastCs, tileCount, expectedHashes, h => expectedXorHash = h).ConfigureAwait(false));
        results.Add(await RunM2SequentialReadVerifyAsync(fastCs, tileCount, expectedHashes, expectedXorHash).ConfigureAwait(false));
        results.Add(await RunM3RandomPointReadAsync(fastCs, tileCount, 2_000, expectedHashes).ConfigureAwait(false));

        WriteTsv(tsvOutPath, results);
        Console.WriteLine($"MONO8_OK [{label}] tiles={tileCount} -> {tsvOutPath}");
    }

    private static async Task PrepareTableAsync(string cs)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        const string ddl = @"
            IF OBJECT_ID(N'dbo.Mono8Tiles', N'U') IS NOT NULL DROP TABLE dbo.Mono8Tiles;
            CREATE TABLE dbo.Mono8Tiles (
                TileId INT NOT NULL PRIMARY KEY,
                Width SMALLINT NOT NULL,
                Height SMALLINT NOT NULL,
                PixelHash BIGINT NOT NULL,
                PixelData VARBINARY(MAX) NOT NULL
            );";
        await using var cmd = new SqlCommand(ddl, conn);
        cmd.CommandTimeout = 120;
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<Mono8BenchResult> RunM1WriteAsync(
        string cs,
        int tileCount,
        long[] expectedHashes,
        Action<long> setXorHash)
    {
        ForceCleanGc();
        long xorHash = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        IEnumerable<Mono8TileRow> StreamTiles()
        {
            byte[] buf = new byte[TileBytes];
            var row = new Mono8TileRow { Width = TileWidth, Height = TileHeight, PixelData = buf };
            for (int i = 0; i < tileCount; i++)
            {
                FillMono8Tile(i, buf);
                long h = ComputePixelHash64(buf);
                expectedHashes[i] = h;
                xorHash ^= h;
                row.TileId = i;
                row.PixelHash = h;
                yield return row;
            }
        }

        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.TableLock, null)
            {
                DestinationTableName = "dbo.Mono8Tiles",
                BatchSize = 2000,
                BulkCopyTimeout = 300,
                EnableStreaming = false,
            };
#if !OFFICIAL_SQLCLIENT
            using DbDataReader reader = StreamTiles().ToSqlDataReader();
#else
            using DbDataReader reader = new OfficialMono8Reader(StreamTiles());
#endif
            await bulk.WriteToServerAsync(reader).ConfigureAwait(false);
        }

        double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        setXorHash(xorHash);

        await using (var chkConn = new SqlConnection(cs))
        {
            await chkConn.OpenAsync().ConfigureAwait(false);
            await using var chk = new SqlCommand("SELECT COUNT(*), SUM(CAST(DATALENGTH(PixelData) AS BIGINT)) FROM dbo.Mono8Tiles;", chkConn);
            await using SqlDataReader cr = await chk.ExecuteReaderAsync().ConfigureAwait(false);
            await cr.ReadAsync().ConfigureAwait(false);
            int serverCount = cr.GetInt32(0);
            long serverBytes = cr.GetInt64(1);
            long expectedBytes = (long)tileCount * TileBytes;
            if (serverCount != tileCount || serverBytes != expectedBytes)
            {
                throw new InvalidOperationException($"M1 count/bytes mismatch: count={serverCount}/{tileCount}, bytes={serverBytes}/{expectedBytes}");
            }
        }

        return BuildResult("M1", $"BulkWrite {tileCount:N0}x Mono8 (256x256)", elapsedMs, tileCount, (long)tileCount * TileBytes, allocAfter - allocBefore, xorHash);
    }

    private static async Task<Mono8BenchResult> RunM2SequentialReadVerifyAsync(
        string cs,
        int tileCount,
        long[] expectedHashes,
        long expectedXorHash)
    {
        ForceCleanGc();
        byte[] buf = new byte[TileBytes];
        byte[] regenBuf = new byte[TileBytes];
        long actualXorHash = 0;
        int count = 0;

        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new SqlCommand("SELECT TileId, Width, Height, PixelHash, PixelData FROM dbo.Mono8Tiles ORDER BY TileId;", conn);
            cmd.CommandTimeout = 300;
            await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess).ConfigureAwait(false);
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                int tileId = r.GetInt32(0);
                short w = r.GetInt16(1);
                short h = r.GetInt16(2);
                long storedHash = r.GetInt64(3);
                long readLen = ReadExactBytes(r, 4, buf);

                if (tileId != count || w != TileWidth || h != TileHeight || readLen != TileBytes)
                {
                    throw new InvalidOperationException($"M2 metadata/size mismatch at row {count}: tileId={tileId}, {w}x{h}, len={readLen}");
                }

                long computed = ComputePixelHash64(buf);
                if (computed != storedHash || computed != expectedHashes[tileId])
                {
                    throw new InvalidOperationException($"M2 pixel hash mismatch at tile {tileId}: computed={computed}, stored={storedHash}, expected={expectedHashes[tileId]}");
                }

                // Spot-check bit-for-bit byte equality against freshly regenerated image every 1,000th tile.
                if (tileId % 1000 == 0)
                {
                    FillMono8Tile(tileId, regenBuf);
                    if (!buf.AsSpan().SequenceEqual(regenBuf))
                    {
                        throw new InvalidOperationException($"M2 byte-level sequence mismatch at tile {tileId}");
                    }
                }

                actualXorHash ^= computed;
                count++;
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);

        if (count != tileCount || actualXorHash != expectedXorHash)
        {
            throw new InvalidOperationException($"M2 verification failed: count={count}/{tileCount}, xor={actualXorHash}/{expectedXorHash}");
        }

        return BuildResult("M2", $"SeqRead+HashVerify {tileCount:N0}x Mono8", elapsedMs, tileCount, (long)tileCount * TileBytes, allocAfter - allocBefore, actualXorHash);
    }

    private static async Task<Mono8BenchResult> RunM3RandomPointReadAsync(
        string cs,
        int tileCount,
        int sampleCount,
        long[] expectedHashes)
    {
        var rng = new Random(20261120);
        int[] ids = new int[sampleCount];
        for (int i = 0; i < sampleCount; i++) ids[i] = rng.Next(0, tileCount);

        ForceCleanGc();
        byte[] buf = new byte[TileBytes];
        long xorHash = 0;
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        long t0 = Stopwatch.GetTimestamp();

        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new SqlCommand("SELECT PixelHash, PixelData FROM dbo.Mono8Tiles WHERE TileId = @id;", conn);
            SqlParameter pId = cmd.Parameters.Add("@id", SqlDbType.Int);

            for (int i = 0; i < sampleCount; i++)
            {
                int id = ids[i];
                pId.Value = id;
                await using SqlDataReader r = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow | CommandBehavior.SequentialAccess).ConfigureAwait(false);
                if (!await r.ReadAsync().ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"M3 missing tile {id}");
                }
                long storedHash = r.GetInt64(0);
                long readLen = ReadExactBytes(r, 1, buf);
                long computed = ComputePixelHash64(buf);
                if (readLen != TileBytes || computed != storedHash || computed != expectedHashes[id])
                {
                    throw new InvalidOperationException($"M3 integrity failure on tile {id}");
                }
                xorHash ^= computed;
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);
        return BuildResult("M3", $"RandomPointRead {sampleCount:N0}x Mono8", elapsedMs, sampleCount, (long)sampleCount * TileBytes, allocAfter - allocBefore, xorHash);
    }

    private static long ReadExactBytes(SqlDataReader r, int ordinal, byte[] buffer)
    {
        int total = 0;
        while (total < TileBytes)
        {
            long chunk = r.GetBytes(ordinal, total, buffer, total, TileBytes - total);
            if (chunk <= 0) break;
            total += (int)chunk;
        }
        return total;
    }

    private static void FillMono8Tile(int tileId, Span<byte> pixels)
    {
        // Pack deterministic 8-byte pattern per ulong across the 256x256 grayscale frame.
        Span<ulong> words = MemoryMarshal.Cast<byte, ulong>(pixels);
        ulong seed = (ulong)(uint)tileId * 0x9E3779B97F4A7C15UL + 0xA5A5A5A55A5A5A5AUL;
        for (int i = 0; i < words.Length; i++)
        {
            seed += 0x9E3779B97F4A7C15UL;
            ulong z = seed ^ ((ulong)(uint)i << 13);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            words[i] = z ^ (z >> 27);
        }
    }

    private static long ComputePixelHash64(ReadOnlySpan<byte> pixels)
    {
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(pixels);
        ulong h = 0xCBF29CE484222325UL;
        for (int i = 0; i < words.Length; i++)
        {
            h = (h ^ words[i]) * 0x100000001B3UL;
        }
        return unchecked((long)h);
    }

    private static void ForceCleanGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static Mono8BenchResult BuildResult(string id, string name, double elapsedMs, int count, long totalBytes, long allocBytes, long checksum)
    {
        double sec = elapsedMs / 1000.0;
        double imgsPerSec = sec > 0 ? count / sec : 0;
        double mibPerSec = sec > 0 ? (totalBytes / (1024.0 * 1024.0)) / sec : 0;
        double allocMb = Math.Max(0, allocBytes) / (1024.0 * 1024.0);
        using var proc = Process.GetCurrentProcess();
        double peakWsMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        return new Mono8BenchResult(id, name, elapsedMs, imgsPerSec, mibPerSec, allocMb, peakWsMb, count, totalBytes, checksum);
    }

    private static void WriteTsv(string path, IReadOnlyList<Mono8BenchResult> results)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var sw = new StreamWriter(path, append: false, Encoding.UTF8);
        sw.WriteLine("Id\tName\tElapsedMs\tImagesPerSec\tMiBPerSec\tAllocMb\tPeakWsMb\tVerifiedTiles\tTotalBytes\tChecksum");
        foreach (Mono8BenchResult r in results)
        {
            sw.WriteLine(string.Join('\t',
                r.Id,
                r.Name,
                r.ElapsedMs.ToString("F2", CultureInfo.InvariantCulture),
                r.ImagesPerSec.ToString("F2", CultureInfo.InvariantCulture),
                r.MiBPerSec.ToString("F2", CultureInfo.InvariantCulture),
                r.AllocMb.ToString("F2", CultureInfo.InvariantCulture),
                r.PeakWsMb.ToString("F2", CultureInfo.InvariantCulture),
                r.VerifiedTiles.ToString(CultureInfo.InvariantCulture),
                r.TotalBytes.ToString(CultureInfo.InvariantCulture),
                r.Checksum.ToString(CultureInfo.InvariantCulture)));
        }
    }

#if OFFICIAL_SQLCLIENT
    private sealed class OfficialMono8Reader : DbDataReader
    {
        private static readonly Task<bool> s_trueTask = Task.FromResult(true);
        private static readonly Task<bool> s_falseTask = Task.FromResult(false);
        private readonly IEnumerator<Mono8TileRow> _e;
        private Mono8TileRow _cur = default!;
        private bool _closed;

        internal OfficialMono8Reader(IEnumerable<Mono8TileRow> rows) => _e = rows.GetEnumerator();
        public override int Depth => 0;
        public override int FieldCount => 5;
        public override bool HasRows => true;
        public override bool IsClosed => _closed;
        public override int RecordsAffected => -1;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));
        public override bool Read() { if (_closed || !_e.MoveNext()) return false; _cur = _e.Current; return true; }
        public override Task<bool> ReadAsync(CancellationToken ct) => Read() ? s_trueTask : s_falseTask;
        public override bool NextResult() => false;
        public override void Close() { if (!_closed) { _closed = true; _e.Dispose(); } }
        protected override void Dispose(bool disposing) { if (disposing) Close(); }
        public override bool IsDBNull(int ordinal) => false;
        public override object GetValue(int ordinal) => ordinal switch
        {
            0 => _cur.TileId,
            1 => _cur.Width,
            2 => _cur.Height,
            3 => _cur.PixelHash,
            4 => _cur.PixelData,
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };
        public override int GetValues(object[] values) { for (int i = 0; i < 5; i++) values[i] = GetValue(i); return 5; }
        public override string GetName(int ordinal) => ordinal switch
        {
            0 => "TileId", 1 => "Width", 2 => "Height", 3 => "PixelHash", 4 => "PixelData",
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };
        public override int GetOrdinal(string name) => name.ToLowerInvariant() switch
        {
            "tileid" => 0, "width" => 1, "height" => 2, "pixelhash" => 3, "pixeldata" => 4,
            _ => throw new IndexOutOfRangeException(name),
        };
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        public override Type GetFieldType(int ordinal) => ordinal switch
        {
            0 => typeof(int), 1 => typeof(short), 2 => typeof(short), 3 => typeof(long), 4 => typeof(byte[]),
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };
        public override string GetDataTypeName(int ordinal) => ordinal switch
        {
            0 => "int", 1 => "smallint", 2 => "smallint", 3 => "bigint", 4 => "varbinary",
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };
        public override bool GetBoolean(int i) => (bool)GetValue(i);
        public override byte GetByte(int i) => (byte)GetValue(i);
        public override long GetBytes(int i, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int i) => (char)GetValue(i);
        public override long GetChars(int i, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override DateTime GetDateTime(int i) => (DateTime)GetValue(i);
        public override decimal GetDecimal(int i) => (decimal)GetValue(i);
        public override double GetDouble(int i) => (double)GetValue(i);
        public override float GetFloat(int i) => (float)GetValue(i);
        public override Guid GetGuid(int i) => (Guid)GetValue(i);
        public override short GetInt16(int i) => (short)GetValue(i);
        public override int GetInt32(int i) => (int)GetValue(i);
        public override long GetInt64(int i) => (long)GetValue(i);
        public override string GetString(int i) => (string)GetValue(i);
        public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
    }
#endif
}
