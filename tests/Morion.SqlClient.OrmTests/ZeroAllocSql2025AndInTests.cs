// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 供動態 IN @Ids 測試使用之簡易資料列模型。
/// </summary>
[SqlMap]
public sealed class DynamicInRowDto
{
    public int Id { get; set; }
}

/// <summary>
/// 驗證 SQL Server 2025 零配置 JSON/VECTOR 讀取路徑（含共用暫存不外洩）與動態 IN @Ids 彈性參數池快取。
/// </summary>
[TestClass]
public sealed class ZeroAllocSql2025AndInTests
{
    private static string BuildVectorCs() => OrmTestFixture.Sql2025VectorConnectionString;

    private static int[] BuildSequentialIds(int count)
    {
        int[] ids = new int[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = i + 1;
        }
        return ids;
    }

    /// <summary>
    /// 測試連續多列讀取 VECTOR(1536) 時，TryCopyVector 可重複複用刮擦緩衝區並正確輸出每一列元素。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbVectorRows_When_CallingTryCopyVectorRepeatedly_Then_ReturnsExactValuesForEveryRow()
    {
        // Arrange
        await using var conn = new SqlConnection(BuildVectorCs());
        await conn.OpenAsync();
        await using var ddl = new SqlCommand(
            "CREATE TABLE #VecBuf (Id INT NOT NULL PRIMARY KEY, Emb VECTOR(1536) NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        for (int r = 1; r <= 3; r++)
        {
            float[] vals = new float[1536];
            vals[0] = r * 1.5f;
            vals[1535] = r * -0.25f;
            await using var ins = new SqlCommand("INSERT INTO #VecBuf (Id, Emb) VALUES (@id, @v);", conn);
            ins.Parameters.Add("@id", SqlDbType.Int).Value = r;
            ins.Parameters.Add(new SqlParameter("@v", new SqlVector<float>(vals)));
            await ins.ExecuteNonQueryAsync();
        }
        float[] dest = new float[1536];
        var observed = new List<(int Id, float First, float Last, int Written)>();

        // Act
        await using var cmd = new SqlCommand("SELECT Id, Emb FROM #VecBuf ORDER BY Id;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            int id = reader.GetInt32(0);
            bool ok = reader.TryCopyVector(1, dest.AsSpan(), out int written);
            Assert.IsTrue(ok);
            observed.Add((id, dest[0], dest[1535], written));
        }

        // Assert
        Assert.AreEqual(3, observed.Count);
        for (int i = 0; i < 3; i++)
        {
            int r = i + 1;
            Assert.AreEqual(r, observed[i].Id);
            Assert.AreEqual(1536, observed[i].Written);
            Assert.AreEqual(r * 1.5f, observed[i].First);
            Assert.AreEqual(r * -0.25f, observed[i].Last);
        }
    }

    /// <summary>
    /// 測試目的端 Span 長度不足時，TryCopyVector 應回傳 false 且後續以足夠空間重試同一列仍可正確複製。
    /// </summary>
    [TestMethod]
    public async Task Given_SmallDestinationSpan_When_CallingTryCopyVectorThenRetrying_Then_FirstReturnsFalseAndRetryCopiesAll()
    {
        // Arrange
        await using var conn = new SqlConnection(BuildVectorCs());
        await conn.OpenAsync();
        float[] expected = [1.25f, 2.5f, 3.75f, 5.0f];
        await using var cmd = new SqlCommand("SELECT @v;", conn);
        cmd.Parameters.Add(new SqlParameter("@v", new SqlVector<float>(expected)));
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        float[] small = new float[2];
        float[] full = new float[4];

        // Act
        bool firstResult = reader.TryCopyVector(0, small.AsSpan(), out int firstWritten);
        bool retryResult = reader.TryCopyVector(0, full.AsSpan(), out int retryWritten);

        // Assert
        Assert.IsFalse(firstResult);
        Assert.AreEqual(0, firstWritten);
        Assert.IsTrue(retryResult);
        Assert.AreEqual(4, retryWritten);
        CollectionAssert.AreEqual(expected, full);
    }

    /// <summary>
    /// 測試以 TryCopyVector 讀取刮擦緩衝區後再呼叫 GetSqlVector，推進至下一列時舊向量仍保持獨立複本不被覆寫。
    /// </summary>
    [TestMethod]
    public async Task Given_VectorScratchRow_When_CallingGetSqlVectorThenAdvancingRow_Then_ReturnedVectorRemainsOwnedCopy()
    {
        // Arrange
        await using var conn = new SqlConnection(BuildVectorCs());
        await conn.OpenAsync();
        await using var ddl = new SqlCommand("CREATE TABLE #VecOwn (Id INT NOT NULL PRIMARY KEY, Emb VECTOR(4) NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        float[] row1 = [1f, 2f, 3f, 4f];
        float[] row2 = [10f, 20f, 30f, 40f];
        await using (var ins = new SqlCommand("INSERT INTO #VecOwn VALUES (1, @v1), (2, @v2);", conn))
        {
            ins.Parameters.Add(new SqlParameter("@v1", new SqlVector<float>(row1)));
            ins.Parameters.Add(new SqlParameter("@v2", new SqlVector<float>(row2)));
            await ins.ExecuteNonQueryAsync();
        }
        float[] scratch = new float[4];

        // Act
        await using var cmd = new SqlCommand("SELECT Emb FROM #VecOwn ORDER BY Id;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.IsTrue(reader.TryCopyVector(0, scratch.AsSpan(), out _));
        SqlVector<float> ownedRow1 = reader.GetSqlVector<float>(0);
        Assert.IsTrue(await reader.ReadAsync());
        Assert.IsTrue(reader.TryCopyVector(0, scratch.AsSpan(), out _));

        // Assert
        CollectionAssert.AreEqual(row1, ownedRow1.Memory.ToArray());
        CollectionAssert.AreEqual(row2, scratch);
    }

    /// <summary>
    /// 測試 SQL NULL VECTOR 欄位呼叫 TryCopyVector 時，應回傳 false 且 elementsWritten 為 0。
    /// </summary>
    [TestMethod]
    public async Task Given_NullVectorRow_When_CallingTryCopyVector_Then_ReturnsFalseWithZeroWritten()
    {
        // Arrange
        await using var conn = new SqlConnection(BuildVectorCs());
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS VECTOR(4)), 99;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        float[] dest = new float[4];

        // Act
        bool hasValue = reader.TryCopyVector(0, dest.AsSpan(), out int written);
        int trailingInt = reader.GetInt32(1);

        // Assert
        Assert.IsFalse(hasValue);
        Assert.AreEqual(0, written);
        Assert.AreEqual(99, trailingInt);
    }

    /// <summary>
    /// 測試連續多列讀取約 2KB JSON 欄位時，TryGetJsonUtf8Span 可重複複用暫存區並回傳正確 UTF-8 內容。
    /// </summary>
    [TestMethod]
    public async Task Given_LocalDbJsonRows_When_CallingTryGetJsonUtf8SpanRepeatedly_Then_AllPayloadsMatch()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var ddl = new SqlCommand("CREATE TABLE #JsonBuf (Id INT NOT NULL PRIMARY KEY, Doc json NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        var expected = new string[3];
        for (int i = 0; i < 3; i++)
        {
            expected[i] = $"{{\"id\":{i + 1},\"pad\":\"{new string((char)('a' + i), 2048)}\"}}";
            await using var ins = new SqlCommand("INSERT INTO #JsonBuf (Id, Doc) VALUES (@id, CAST(@doc AS json));", conn);
            ins.Parameters.Add("@id", SqlDbType.Int).Value = i + 1;
            ins.Parameters.Add("@doc", SqlDbType.NVarChar, -1).Value = expected[i];
            await ins.ExecuteNonQueryAsync();
        }
        var actual = new List<string>();

        // Act
        await using var cmd = new SqlCommand("SELECT Doc FROM #JsonBuf ORDER BY Id;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            bool ok = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8);
            Assert.IsTrue(ok);
            actual.Add(Encoding.UTF8.GetString(utf8));
        }

        // Assert
        CollectionAssert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試以 TryGetJsonUtf8Span 讀取刮擦暫存後再呼叫 GetJsonUtf8Memory，推進至下一列時舊 Memory 內容不被覆寫。
    /// </summary>
    [TestMethod]
    public async Task Given_JsonScratchRow_When_CallingGetJsonUtf8MemoryThenAdvancingRow_Then_ReturnedMemoryRemainsOwnedCopy()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var ddl = new SqlCommand("CREATE TABLE #JsonOwn (Id INT NOT NULL PRIMARY KEY, Doc json NOT NULL);", conn);
        await ddl.ExecuteNonQueryAsync();
        const string doc1 = "{\"row\":1,\"msg\":\"first\"}";
        const string doc2 = "{\"row\":2,\"msg\":\"second\"}";
        await using (var ins = new SqlCommand("INSERT INTO #JsonOwn VALUES (1, CAST(@d1 AS json)), (2, CAST(@d2 AS json));", conn))
        {
            ins.Parameters.Add("@d1", SqlDbType.NVarChar, -1).Value = doc1;
            ins.Parameters.Add("@d2", SqlDbType.NVarChar, -1).Value = doc2;
            await ins.ExecuteNonQueryAsync();
        }

        // Act
        await using var cmd = new SqlCommand("SELECT Doc FROM #JsonOwn ORDER BY Id;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.IsTrue(reader.TryGetJsonUtf8Span(0, out _));
        ReadOnlyMemory<byte> ownedRow1 = reader.GetJsonUtf8Memory(0);
        Assert.IsTrue(await reader.ReadAsync());
        Assert.IsTrue(reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> row2Span));
        string row2Text = Encoding.UTF8.GetString(row2Span);

        // Assert
        Assert.AreEqual(doc1, Encoding.UTF8.GetString(ownedRow1.Span));
        Assert.AreEqual(doc2, row2Text);
    }

    /// <summary>
    /// 測試 SQL NULL json 欄位呼叫 TryGetJsonUtf8Span 時應回傳 false 且後續欄位仍可正常讀取。
    /// </summary>
    [TestMethod]
    public async Task Given_NullJsonRow_When_CallingTryGetJsonUtf8Span_Then_ReturnsFalse()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CAST(NULL AS json), 77;", conn);
        await using SqlDataReader reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());

        // Act
        bool hasValue = reader.TryGetJsonUtf8Span(0, out ReadOnlySpan<byte> utf8);
        int trailing = reader.GetInt32(1);

        // Assert
        Assert.IsFalse(hasValue);
        Assert.IsTrue(utf8.IsEmpty);
        Assert.AreEqual(77, trailing);
    }

    /// <summary>
    /// 測試動態 IN @Ids 在 10/100/200 筆間反覆輪替查詢，驗證彈性參數池與快取 SQL 結果完全正確。
    /// </summary>
    [TestMethod]
    public async Task Given_DynamicInIdsCycling10And100And200_When_ExecutingQueryAsyncRepeatedly_Then_AllCountsAndSumsMatch()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var ddl = new SqlCommand("CREATE TABLE #InPool (Id INT NOT NULL PRIMARY KEY);", conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
        await using (var seed = new SqlCommand(
            ";WITH n AS (SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id FROM sys.all_objects) " +
            "INSERT INTO #InPool (Id) SELECT id FROM n;", conn))
        {
            await seed.ExecuteNonQueryAsync();
        }
        int[][] sets = [BuildSequentialIds(10), BuildSequentialIds(100), BuildSequentialIds(200)];
        const string sql = "SELECT Id FROM #InPool WHERE Id IN @Ids ORDER BY Id;";
        long totalSum = 0;

        // Act
        for (int round = 0; round < 5; round++)
        {
            for (int s = 0; s < sets.Length; s++)
            {
                List<DynamicInRowDto> rows = await conn.QueryAsync<DynamicInRowDto>(sql, new { Ids = sets[s] });
                Assert.AreEqual(sets[s].Length, rows.Count);
                for (int k = 0; k < rows.Count; k++)
                {
                    totalSum += rows[k].Id;
                }
            }
        }

        // Assert
        long expectedPerRound = (10L * 11 / 2) + (100L * 101 / 2) + (200L * 201 / 2);
        Assert.AreEqual(expectedPerRound * 5, totalSum);
    }

    /// <summary>
    /// 測試動態 IN @Ids 傳入空集合時，應安全回傳空清單且不擲出例外。
    /// </summary>
    [TestMethod]
    public async Task Given_EmptyDynamicInIds_When_ExecutingQueryAsync_Then_ReturnsEmptyList()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var ddl = new SqlCommand("CREATE TABLE #InEmpty (Id INT NOT NULL PRIMARY KEY); INSERT INTO #InEmpty VALUES (1);", conn);
        await ddl.ExecuteNonQueryAsync();

        // Act
        List<DynamicInRowDto> rows = await conn.QueryAsync<DynamicInRowDto>(
            "SELECT Id FROM #InEmpty WHERE Id IN @Ids;", new { Ids = Array.Empty<int>() });

        // Assert
        Assert.AreEqual(0, rows.Count);
    }
}
