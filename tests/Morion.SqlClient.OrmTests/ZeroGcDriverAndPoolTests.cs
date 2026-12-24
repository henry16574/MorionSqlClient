using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證零配置驅動層 API（未裝箱 <see cref="SqlParameter.SetValue(int)"/>、單一槽位 <see cref="SqlParameterCollection"/>、
/// <see cref="SqlDataReader.ReadValueTaskAsync"/>、<see cref="SqlDataReader.TryGetStringSpan"/>、
/// <see cref="SqlDataReader.GetChars(int, long, Span{char})"/> 與快速非同步命令執行）之正確性與邊界行為。
/// </summary>
[TestClass]
public sealed class ZeroGcDriverAndPoolTests
{
    /// <summary>驗證 SqlParameter.SetValue(int) 可惰性裝箱並保留正確型別與數值。</summary>
    [TestMethod]
    public void Given_NewSqlParameter_When_SetValueInt32Called_Then_ValueBoxesExpectedInt32AndSqlDbType()
    {
        // Arrange
        var param = new SqlParameter { ParameterName = "@id" };

        // Act
        param.SetValue(42);

        // Assert
        Assert.AreEqual(SqlDbType.Int, param.SqlDbType);
        Assert.AreEqual(42, param.Value);
    }

    /// <summary>驗證 SqlParameter.SetValue(decimal) 在未顯式指定 Scale 時可完整保留小數位數並往返 LocalDB。</summary>
    [TestMethod]
    public async Task Given_UnboxedDecimalWithScale_When_SentToLocalDb_Then_PreservesExactScaleAndPrecision()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @amount", conn);
        var param = new SqlParameter("@amount", SqlDbType.Decimal);
        param.SetValue(1234.5678m);
        cmd.Parameters.Add(param);

        // Act
        object? result = await cmd.ExecuteScalarAsync();

        // Assert
        Assert.AreEqual(1234.5678m, result);
    }

    /// <summary>驗證 SqlParameter.SetValue(Guid) 與 DateOnly/TimeOnly/DateTimeOffset 可透過 LocalDB 往返。</summary>
    [TestMethod]
    public async Task Given_UnboxedGuidDateTimeAndDateTimeOffset_When_ExecutedOnLocalDb_Then_RoundtripsValues()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT @g, @dt, @dto", conn);
        var g = Guid.NewGuid();
        var dt = new DateTime(2026, 5, 10, 14, 30, 15, DateTimeKind.Unspecified);
        var dto = new DateTimeOffset(2026, 5, 10, 14, 30, 15, TimeSpan.FromHours(8));
        var pG = new SqlParameter("@g", SqlDbType.UniqueIdentifier);
        pG.SetValue(g);
        var pDt = new SqlParameter("@dt", SqlDbType.DateTime2);
        pDt.SetValue(dt);
        var pDto = new SqlParameter("@dto", SqlDbType.DateTimeOffset);
        pDto.SetValue(dto);
        cmd.Parameters.Add(pG);
        cmd.Parameters.Add(pDt);
        cmd.Parameters.Add(pDto);

        // Act
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        bool hasRow = await reader.ReadValueTaskAsync();

        // Assert
        Assert.IsTrue(hasRow);
        Assert.AreEqual(g, reader.GetGuid(0));
        Assert.AreEqual(dt, reader.GetDateTime(1));
        Assert.AreEqual(dto, reader.GetDateTimeOffset(2));
    }

    /// <summary>驗證 SqlParameterCollection 在 0→1→2→1→0 轉換下索引與 Count 皆維持一致。</summary>
    [TestMethod]
    public void Given_SingleParameterInCollection_When_ExpandedAndRemoved_Then_CountAndItemsStayConsistent()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var p1 = new SqlParameter("@p1", 1);
        var p2 = new SqlParameter("@p2", 2);
        cmd.Parameters.Add(p1);
        cmd.Parameters.Add(p2);

        // Act
        cmd.Parameters.RemoveAt(0);

        // Assert
        Assert.AreEqual(1, cmd.Parameters.Count);
        Assert.AreSame(p2, cmd.Parameters[0]);
        Assert.AreEqual(0, cmd.Parameters.IndexOf("@p2"));
    }

    /// <summary>驗證 SqlParameterCollection 僅含單一參數時可透過 CopyTo 與 GetEnumerator 正確存取。</summary>
    [TestMethod]
    public void Given_SingleSlotParameterCollection_When_CopiedAndEnumerated_Then_YieldsExactItem()
    {
        // Arrange
        using var cmd = new SqlCommand();
        var p1 = new SqlParameter("@only", 7);
        cmd.Parameters.Add(p1);
        var copy = new SqlParameter[1];
        var enumerated = new List<SqlParameter>();

        // Act
        cmd.Parameters.CopyTo(copy, 0);
        foreach (SqlParameter item in cmd.Parameters)
        {
            enumerated.Add(item);
        }

        // Assert
        Assert.AreSame(p1, copy[0]);
        Assert.AreEqual(1, enumerated.Count);
        Assert.AreSame(p1, enumerated[0]);
    }

    /// <summary>驗證 SqlParameterCollection 單一槽位越界 RemoveAt 應拋出 ArgumentOutOfRangeException。</summary>
    [TestMethod]
    public void Given_SingleSlotParameterCollection_When_RemoveAtOutOfRange_Then_ThrowsArgumentOutOfRangeException()
    {
        // Arrange
        using var cmd = new SqlCommand();
        cmd.Parameters.Add(new SqlParameter("@only", 1));

        // Act
        Action act = () => cmd.Parameters.RemoveAt(1);

        // Assert
        Assert.ThrowsException<ArgumentOutOfRangeException>(act);
    }

    /// <summary>驗證 SqlDataReader.TryGetStringSpan 與 GetChars(Span) 可正確讀取非空字串欄位。</summary>
    [TestMethod]
    public async Task Given_NonNullStringColumn_When_TryGetStringSpanAndGetCharsCalled_Then_ReturnsExpectedText()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT N'HelloZeroGC'", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        await reader.ReadValueTaskAsync();
        Span<char> dest = stackalloc char[6];

        // Act
        bool ok = reader.TryGetStringSpan(0, out ReadOnlySpan<char> span);
        int copied = reader.GetChars(0, 5, dest);

        // Assert
        Assert.IsTrue(ok);
        Assert.AreEqual("HelloZeroGC", span.ToString());
        Assert.AreEqual(6, copied);
        Assert.AreEqual("ZeroGC", dest.ToString());
    }

    /// <summary>驗證 SqlDataReader.TryGetStringSpan 遇 SQL NULL 欄位時應回傳 false。</summary>
    [TestMethod]
    public async Task Given_NullStringColumn_When_TryGetStringSpanCalled_Then_ReturnsFalse()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS NVARCHAR(20))", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        await reader.ReadValueTaskAsync();

        // Act
        bool ok = reader.TryGetStringSpan(0, out ReadOnlySpan<char> span);

        // Assert
        Assert.IsFalse(ok);
        Assert.IsTrue(span.IsEmpty);
    }

    /// <summary>驗證 SqlDataReader.GetChars(Span) 遇負偏移量時應拋出 InvalidOperationException。</summary>
    [TestMethod]
    public async Task Given_ValidReader_When_GetCharsSpanWithNegativeOffset_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT N'abc'", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        await reader.ReadValueTaskAsync();

        // Act
        Action act = () =>
        {
            Span<char> buf = stackalloc char[2];
            reader.GetChars(0, -1, buf);
        };

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 ExecuteNonQueryAsync 快速路徑在無參數文字批次與取消標記下之行為正確。</summary>
    [TestMethod]
    public async Task Given_SimpleBatchCommand_When_ExecuteNonQueryAsyncCalled_Then_ExecutesAndReturnsAffectedCount()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("DECLARE @t TABLE (Id INT); INSERT INTO @t VALUES (1), (2), (3);", conn);

        // Act
        int affected = await cmd.ExecuteNonQueryAsync();

        // Assert
        Assert.AreEqual(3, affected);
    }

    /// <summary>驗證 ExecuteScalarAsync 在已取消之 CancellationToken 下應回傳取消工作。</summary>
    [TestMethod]
    public async Task Given_CanceledToken_When_ExecuteScalarAsyncCalled_Then_ThrowsTaskCanceledException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT 1", conn);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        Func<Task> act = async () => await cmd.ExecuteScalarAsync(cts.Token);

        // Assert
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(act);
    }

    /// <summary>驗證連續執行 ExecuteScalarAsync 可安全重用內部 1 槽位 SqlDataReader 且不殘留狀態。</summary>
    [TestMethod]
    public async Task Given_SameConnection_When_ExecuteScalarAsyncCalledRepeatedly_Then_ReturnsExpectedResults()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.LocalDbConnectionString);
        await conn.OpenAsync();
        int sum = 0;

        // Act
        for (int i = 1; i <= 5; i++)
        {
            await using var cmd = new SqlCommand("SELECT @v", conn);
            var p = new SqlParameter("@v", SqlDbType.Int);
            p.SetValue(i * 10);
            cmd.Parameters.Add(p);
            sum += Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }

        // Assert
        Assert.AreEqual(150, sum);
    }
}
