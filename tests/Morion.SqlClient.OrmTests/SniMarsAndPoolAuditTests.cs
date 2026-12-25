using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 ManagedSNI 傳輸層、MARS 封包失敗排空、SniPacket 同步失敗防重入、LastError 保留與 SslOverTdsStream 邊界檢查。
/// </summary>
[TestClass]
public sealed class SniMarsAndPoolAuditTests
{
    private sealed class FaultingReadWriteStream : Stream
    {
        private readonly Exception _error;

        public FaultingReadWriteStream(Exception error) => _error = error;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw _error;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(_error);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw _error;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(_error);
    }

    private sealed class FixedHeaderStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;

        public FixedHeaderStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => _pos = (int)value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int copy = Math.Min(count, _data.Length - _pos);
            Array.Copy(_data, _pos, buffer, offset, copy);
            _pos += copy;
            return copy;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int copy = Math.Min(buffer.Length, _data.Length - _pos);
            _data.AsSpan(_pos, copy).CopyTo(buffer.Span);
            _pos += copy;
            return ValueTask.FromResult(copy);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    #region SniPacket 同步失敗 ValueTask 與錯誤傳遞（H6, M2）

    /// <summary>驗證 SniPacket.TryReadFromStreamAsync 遇同步失敗 ValueTask 時不經 UnsafeOnCompleted 重入，且將錯誤回報至回呼執行緒。</summary>
    [TestMethod]
    public async Task Given_SynchronouslyFaultedReadStream_When_TryReadFromStreamAsyncWithNoSyncCompletion_Then_ReportsErrorAndPreservesLastError()
    {
        // Arrange
        var expectedEx = new IOException("simulated read fault");
        using var stream = new FaultingReadWriteStream(expectedEx);
        var packet = new SniPacket(owner: null, id: 1);
        packet.Allocate(headerLength: 0, dataLength: 64);
        var tcs = new TaskCompletionSource<(uint Status, SniError? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        packet.SetAsyncIOCompletionCallback((_, status) => tcs.TrySetResult((status, SniLoadHandle.LastError)));

        // Act
        bool completedSync = packet.TryReadFromStreamAsync(stream, SniProviders.TCP_PROV, allowSyncCompletion: false, out uint syncStatus);
        (uint status, SniError? error) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        packet.Release();

        // Assert
        Assert.IsFalse(completedSync);
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, syncStatus);
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.IsNotNull(error);
        Assert.IsNotNull(error.exception);
        StringAssert.Contains(error.exception.Message, "simulated read fault");
    }

    /// <summary>驗證 SniPacket.TryWriteToStreamAsync 遇同步失敗 ValueTask 時於 allowSyncCompletion=false 下正確將 LastError 帶往回呼執行緒。</summary>
    [TestMethod]
    public async Task Given_SynchronouslyFaultedWriteStream_When_TryWriteToStreamAsyncWithNoSyncCompletion_Then_PreservesLastErrorOnCallback()
    {
        // Arrange
        var expectedEx = new IOException("simulated write fault");
        using var stream = new FaultingReadWriteStream(expectedEx);
        var packet = new SniPacket(owner: null, id: 2);
        packet.Allocate(headerLength: 0, dataLength: 16);
        packet.AppendData(new byte[] { 1, 2, 3, 4 }, 4);
        var tcs = new TaskCompletionSource<(uint Status, SniError? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        uint startStatus = packet.TryWriteToStreamAsync(
            stream,
            (_, status) => tcs.TrySetResult((status, SniLoadHandle.LastError)),
            SniProviders.TCP_PROV,
            allowSyncCompletion: false);
        (uint status, SniError? error) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        packet.Release();

        // Assert
        Assert.AreEqual(TdsEnums.SNI_SUCCESS_IO_PENDING, startStatus);
        Assert.AreEqual(TdsEnums.SNI_ERROR, status);
        Assert.IsNotNull(error);
        Assert.IsNotNull(error.exception);
        StringAssert.Contains(error.exception.Message, "simulated write fault");
    }

    #endregion

    #region SslOverTdsStream 畸形標頭邊界檢查（M4）

    /// <summary>驗證 SslOverTdsStream.Read 遇長度小於 8 位元組之畸形預登入 TLS 標頭時拋出 IOException 而非 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_MalformedPreLoginHeaderShorterThan8Bytes_When_CallingRead_Then_ThrowsIOException()
    {
        // Arrange
        byte[] header = { 0x12, 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00 };
        using var inner = new FixedHeaderStream(header);
        using var sslOverTds = new SslOverTdsStream(inner);
        byte[] buf = new byte[16];

        // Act
        Action act = () => _ = sslOverTds.Read(buf, 0, buf.Length);

        // Assert
        Assert.ThrowsException<IOException>(act);
    }

    /// <summary>驗證 SslOverTdsStream.ReadAsync 遇長度等於 8 位元組之空載荷標頭時拋出 IOException 而非誤判為 EOF。</summary>
    [TestMethod]
    public async Task Given_MalformedPreLoginHeaderEqualTo8Bytes_When_CallingReadAsync_Then_ThrowsIOException()
    {
        // Arrange
        byte[] header = { 0x12, 0x01, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00 };
        using var inner = new FixedHeaderStream(header);
        using var sslOverTds = new SslOverTdsStream(inner);
        byte[] buf = new byte[16];

        // Act
        Func<Task> act = async () => _ = await sslOverTds.ReadAsync(buf.AsMemory());

        // Assert
        await Assert.ThrowsExceptionAsync<IOException>(act);
    }

    #endregion

    #region SniNpHandle 釋放冪等與無鎖讀取防禦（C8, H5）

    /// <summary>驗證 SniNpHandle 連續多次呼叫 Dispose() 皆為冪等操作且不拋出例外。</summary>
    [TestMethod]
    public void Given_UninitializedSniNpHandle_When_DisposeCalledRepeatedly_Then_IsIdempotent()
    {
        // Arrange
        var handle = (SniNpHandle)RuntimeHelpers.GetUninitializedObject(typeof(SniNpHandle));
        FieldInfo? lockField = typeof(SniNpHandle).GetField("_handleLock", BindingFlags.Instance | BindingFlags.NonPublic);
        if (lockField is not null)
        {
            lockField.SetValue(handle, Activator.CreateInstance(lockField.FieldType));
        }

        // Act
        handle.Dispose();
        handle.Dispose();
        uint status = handle.CheckConnection();

        // Assert
        Assert.AreNotEqual(0u, status);
    }

    #endregion

    #region MARS 併發非同步讀寫整合測試（C9, M3）

    /// <summary>驗證啟用 MARS 下多組非同步查詢併發執行不會發生 HandleSendComplete 死鎖或封包洩漏。</summary>
    [TestMethod]
    public async Task Given_MarsEnabledConnection_When_ConcurrentAsyncQueriesRun_Then_AllCompleteWithoutDeadlock()
    {
        // Arrange
        var csb = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            MultipleActiveResultSets = true
        };
        await using var conn = new SqlConnection(csb.ConnectionString);
        await conn.OpenAsync();

        // Act
        var tasks = new Task<int>[8];
        for (int i = 0; i < tasks.Length; i++)
        {
            int idx = i;
            tasks[i] = conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM (SELECT TOP (100) number FROM master.dbo.spt_values) t WHERE {idx} = {idx}");
        }
        int[] results = await Task.WhenAll(tasks);

        // Assert
        foreach (int count in results)
        {
            Assert.AreEqual(100, count);
        }
    }

    #endregion
}
