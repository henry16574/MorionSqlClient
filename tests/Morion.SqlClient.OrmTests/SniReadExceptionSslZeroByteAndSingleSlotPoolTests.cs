using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第三輪審查修復之 ManagedSNI 讀取例外處理、SslOverTdsStream 零位元組讀取、
/// MARS 併發關閉與 MaxPoolSize=1 連線池恢復回歸測試。
/// </summary>
[TestClass]
public sealed class SniReadExceptionSslZeroByteAndSingleSlotPoolTests
{
    private sealed class ThrowingInvalidOpStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("simulated teardown");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(new InvalidOperationException("simulated teardown"));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FixedEncapsulatedStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;

        public FixedEncapsulatedStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            int n = Math.Min(count, _data.Length - _pos);
            if (n <= 0) return 0;
            Array.Copy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Read(buffer.Span));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            int n = Math.Min(buffer.Length, _data.Length - _pos);
            if (n <= 0) return 0;
            _data.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    /// <summary>驗證 SniPacket.TryReadFromStreamAsync 遭遇 InvalidOperationException 時會攔截並回傳 SNI_ERROR。</summary>
    [TestMethod]
    public void Given_StreamThrowingInvalidOperationException_When_TryReadFromStreamAsyncCalled_Then_ReturnsSniError()
    {
        // Arrange
        var packet = new SniPacket(owner: null, id: 1);
        packet.Allocate(headerLength: 0, dataLength: 64);
        using var stream = new ThrowingInvalidOpStream();

        // Act
        bool completedSync = packet.TryReadFromStreamAsync(stream, SniProviders.TCP_PROV, allowSyncCompletion: true, out uint status);

        // Assert
        Assert.IsTrue(completedSync);
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.IsInstanceOfType<InvalidOperationException>(SniLoadHandle.LastError?.exception);
        packet.Release();
    }

    /// <summary>驗證 SslOverTdsStream 封裝模式執行零位元組 Read 時不消耗 8-byte TDS 標頭。</summary>
    [TestMethod]
    public void Given_EncapsulatedTdsPacket_When_ReadWithEmptySpanCalled_Then_PreservesHeaderAndPayload()
    {
        // Arrange
        // TDS PreLogin header: type=0x12, status=0x01, len=11 (0x000B), payload="ABC"
        byte[] wire = { 0x12, 0x01, 0x00, 0x0B, 0x00, 0x00, 0x00, 0x00, (byte)'A', (byte)'B', (byte)'C' };
        using var inner = new FixedEncapsulatedStream(wire);
        using var sslOverTds = new SslOverTdsStream(inner);
        byte[] buf = new byte[3];

        // Act
        int zeroRead = sslOverTds.Read(Span<byte>.Empty);
        int payloadRead = sslOverTds.Read(buf);

        // Assert
        Assert.AreEqual(0, zeroRead);
        Assert.AreEqual(3, payloadRead);
        CollectionAssert.AreEqual(new byte[] { (byte)'A', (byte)'B', (byte)'C' }, buf);
    }

    /// <summary>驗證 SslOverTdsStream 封裝模式執行零位元組 ReadAsync 時不消耗 8-byte TDS 標頭。</summary>
    [TestMethod]
    public async Task Given_EncapsulatedTdsPacket_When_ReadAsyncWithEmptyMemoryCalled_Then_PreservesHeaderAndPayload()
    {
        // Arrange
        byte[] wire = { 0x12, 0x01, 0x00, 0x0B, 0x00, 0x00, 0x00, 0x00, (byte)'X', (byte)'Y', (byte)'Z' };
        using var inner = new FixedEncapsulatedStream(wire);
        using var sslOverTds = new SslOverTdsStream(inner);
        byte[] buf = new byte[3];

        // Act
        int zeroRead = await sslOverTds.ReadAsync(Memory<byte>.Empty);
        int payloadRead = await sslOverTds.ReadAsync(buf);

        // Assert
        Assert.AreEqual(0, zeroRead);
        Assert.AreEqual(3, payloadRead);
        CollectionAssert.AreEqual(new byte[] { (byte)'X', (byte)'Y', (byte)'Z' }, buf);
    }

    /// <summary>驗證 MARS 連線併發交錯查詢與提早 DisposeAsync 後仍可正常重用不卡死。</summary>
    [TestMethod]
    public async Task Given_MarsConnection_When_ConcurrentQueriesAndEarlyDispose_Then_ConnectionRemainsReusable()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true
        };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();

        // Act
        Task[] tasks = new Task[4];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                for (int j = 0; j < 5; j++)
                {
                    await using var cmd = new SqlCommand("SELECT TOP (40) s1.number, REPLICATE(N'M', 150) FROM master.dbo.spt_values s1", conn);
                    await using SqlDataReader r = await cmd.ExecuteReaderAsync();
                    _ = await r.ReadAsync();
                }
            });
        }
        await Task.WhenAll(tasks);
        int probe = await conn.ExecuteScalarAsync<int>("SELECT 91");

        // Assert
        Assert.AreEqual(91, probe);
    }

    /// <summary>驗證 MaxPoolSize=1 連線池在 ClearPool 與併發 Open/Close 後不會發生 PooledOpenTimeout 飢餓。</summary>
    [TestMethod]
    public async Task Given_MaxPoolSizeOne_When_ClearedAndReopenedConcurrently_Then_AllCallersSucceed()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MaxPoolSize = 1,
            ConnectTimeout = 10,
            ApplicationName = "MorionPoolRecoverySingleSlot"
        };

        // Act
        int completed = 0;
        Task[] workers = new Task[4];
        for (int i = 0; i < workers.Length; i++)
        {
            int idx = i;
            workers[i] = Task.Run(async () =>
            {
                await using var conn = new SqlConnection(csb.ConnectionString);
                await conn.OpenAsync();
                int v = await conn.ExecuteScalarAsync<int>("SELECT 1");
                Assert.AreEqual(1, v);
                if (idx == 1)
                {
                    SqlConnection.ClearPool(conn);
                }
                Interlocked.Increment(ref completed);
            });
        }
        await Task.WhenAll(workers);

        // Assert
        Assert.AreEqual(4, completed);
    }
}
