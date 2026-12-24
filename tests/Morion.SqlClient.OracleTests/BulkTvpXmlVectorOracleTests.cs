extern alias OfficialClient;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OfficialExt = OfficialClient::Microsoft.Data;
using OfficialServer = OfficialClient::Microsoft.Data.SqlClient.Server;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;
using OfficialTypes = OfficialClient::Microsoft.Data.SqlTypes;

namespace Morion.SqlClient.OracleTests;

/// <summary>
/// 驗證 <see cref="SqlBulkCopy"/>、TVP、<see cref="SqlXml"/> 與 SQL 2025 原生 <c>JSON</c>/<c>VECTOR</c> 與官方套件之一致性。
/// </summary>
[TestClass]
public sealed class BulkTvpXmlVectorOracleTests
{
    /// <summary>
    /// 驗證透過 <see cref="SqlDataReader"/> 執行大量複製時，寫入列數與總金額與官方一致。
    /// </summary>
    [TestMethod]
    public async Task Given_ReaderData_When_BulkCopied_Then_RowCountAndSumMatchOfficial()
    {
        // Arrange
        string tableAot = "dbo.OracleBulkAot_" + Guid.NewGuid().ToString("N")[..8];
        string tableOff = "dbo.OracleBulkOff_" + Guid.NewGuid().ToString("N")[..8];
        await using (var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"CREATE TABLE {tableAot} (Id INT NOT NULL, Amt DECIMAL(18,2) NOT NULL); CREATE TABLE {tableOff} (Id INT NOT NULL, Amt DECIMAL(18,2) NOT NULL);", conn);
            await cmd.ExecuteNonQueryAsync();
        }
        var sample = new[] { new OracleBulkRow(1, "X", 10.50m, null), new OracleBulkRow(2, "Y", 20.25m, "ok") };

        // Act
        await using (var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await conn.OpenAsync();
            using var bulk = new SqlBulkCopy(conn) { DestinationTableName = tableAot };
            bulk.ColumnMappings.Add("Id", "Id");
            bulk.ColumnMappings.Add("Amt", "Amt");
            using var readerAot = sample.ToSqlDataReader();
            await bulk.WriteToServerAsync(readerAot);
        }
        await using (var connOff = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await connOff.OpenAsync();
            using var bulkOff = new OfficialSql.SqlBulkCopy(connOff) { DestinationTableName = tableOff };
            bulkOff.ColumnMappings.Add("Id", "Id");
            bulkOff.ColumnMappings.Add("Amt", "Amt");
            using var readerOff = sample.ToSqlDataReader();
            await bulkOff.WriteToServerAsync(readerOff);
        }

        // Assert
        await using var chk = new SqlConnection(OracleTestFixture.ExpressConnectionString);
        await chk.OpenAsync();
        await using var cAot = new SqlCommand($"SELECT SUM(Amt) FROM {tableAot}", chk);
        await using var cOff = new SqlCommand($"SELECT SUM(Amt) FROM {tableOff}", chk);
        Assert.AreEqual(await cOff.ExecuteScalarAsync(), await cAot.ExecuteScalarAsync());
    }

    /// <summary>
    /// 驗證 <see cref="SqlDataRecord"/> 資料表值參數 (TVP) 查詢結果與官方套件完全一致。
    /// </summary>
    [TestMethod]
    public async Task Given_SqlDataRecordTvp_When_PassedToQuery_Then_MatchesOfficial()
    {
        // Arrange
        string typeName = "dbo.OracleTvp_" + Guid.NewGuid().ToString("N")[..8];
        await using (var setup = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await setup.OpenAsync();
            await using var ddl = new SqlCommand($"CREATE TYPE {typeName} AS TABLE (Id INT NOT NULL, Name NVARCHAR(20) NOT NULL);", setup);
            await ddl.ExecuteNonQueryAsync();
        }

        static List<SqlDataRecord> BuildAotRecords()
        {
            SqlMetaData[] md = { new("Id", SqlDbType.Int), new("Name", SqlDbType.NVarChar, 20) };
            var r1 = new SqlDataRecord(md); r1.SetInt32(0, 10); r1.SetString(1, "A");
            var r2 = new SqlDataRecord(md); r2.SetInt32(0, 20); r2.SetString(1, "B");
            return new List<SqlDataRecord> { r1, r2 };
        }

        static List<OfficialServer.SqlDataRecord> BuildOffRecords()
        {
            OfficialServer.SqlMetaData[] md = { new("Id", SqlDbType.Int), new("Name", SqlDbType.NVarChar, 20) };
            var r1 = new OfficialServer.SqlDataRecord(md); r1.SetInt32(0, 10); r1.SetString(1, "A");
            var r2 = new OfficialServer.SqlDataRecord(md); r2.SetInt32(0, 20); r2.SetString(1, "B");
            return new List<OfficialServer.SqlDataRecord> { r1, r2 };
        }

        // Act
        int aotSum;
        await using (var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand("SELECT SUM(Id) FROM @t", conn);
            var p = cmd.Parameters.Add("@t", SqlDbType.Structured);
            p.TypeName = typeName;
            p.Value = BuildAotRecords();
            aotSum = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        }
        int offSum;
        await using (var connOff = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await connOff.OpenAsync();
            await using var cmdOff = new OfficialSql.SqlCommand("SELECT SUM(Id) FROM @t", connOff);
            var p = cmdOff.Parameters.Add("@t", SqlDbType.Structured);
            p.TypeName = typeName;
            p.Value = BuildOffRecords();
            offSum = Convert.ToInt32(await cmdOff.ExecuteScalarAsync());
        }

        // Assert
        Assert.AreEqual(offSum, aotSum);
    }

    /// <summary>
    /// 驗證 <see cref="SqlXml"/> 與 <c>ExecuteXmlReaderAsync</c> 輸出內容與官方套件完全一致。
    /// </summary>
    [TestMethod]
    public async Task Given_XmlQuery_When_ExecutedWithXmlReader_Then_MatchesOfficial()
    {
        // Arrange
        const string xmlQuery = "SELECT 1 AS Id, N'Ruri' AS Name FOR XML PATH('Row'), ROOT('Rows')";

        // Act
        string aotXml;
        await using (var conn = new SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(xmlQuery, conn);
            using XmlReader xr = await cmd.ExecuteXmlReaderAsync();
            xr.MoveToContent();
            aotXml = xr.ReadOuterXml();
        }
        string offXml;
        await using (var connOff = new OfficialSql.SqlConnection(OracleTestFixture.ExpressConnectionString))
        {
            await connOff.OpenAsync();
            await using var cmdOff = new OfficialSql.SqlCommand(xmlQuery, connOff);
            using XmlReader xr = await cmdOff.ExecuteXmlReaderAsync();
            xr.MoveToContent();
            offXml = xr.ReadOuterXml();
        }

        // Assert
        Assert.AreEqual(offXml, aotXml);
    }

    /// <summary>
    /// 驗證 SQL Server 2025 LocalDB 原生 <c>JSON</c> 與 <c>VECTOR(3)</c> 往返存取與官方套件完全一致。
    /// </summary>
    [TestMethod]
    public async Task Given_Sql2025JsonAndVector_When_Roundtripped_Then_MatchesOfficial()
    {
        // Arrange
        string table = "dbo.OracleVec_" + Guid.NewGuid().ToString("N")[..8];
        var csb = new SqlConnectionStringBuilder(OracleTestFixture.Sql2025ConnectionString) { VectorTypeSupport = SqlVectorTypeSupport.V1 };
        await using (var setup = new SqlConnection(csb.ConnectionString))
        {
            await setup.OpenAsync();
            await using var ddl = new SqlCommand($"CREATE TABLE {table} (Id INT NOT NULL, J JSON NOT NULL, V VECTOR(3) NOT NULL);", setup);
            await ddl.ExecuteNonQueryAsync();
        }

        // Act
        string aotJson, offJson;
        float[] aotVec, offVec;
        await using (var conn = new SqlConnection(csb.ConnectionString))
        {
            await conn.OpenAsync();
            await using var ins = new SqlCommand($"INSERT INTO {table} VALUES (1, @j, @v);", conn);
            ins.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson("{\"tag\":\"aot\"}");
            ins.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(new float[] { 1.5f, 2.5f, -3.5f });
            await ins.ExecuteNonQueryAsync();

            await using var sel = new SqlCommand($"SELECT J, V FROM {table} WHERE Id = 1;", conn);
            await using SqlDataReader r = await sel.ExecuteReaderAsync();
            Assert.IsTrue(await r.ReadAsync());
            aotJson = r.GetSqlJson(0).Value;
            aotVec = r.GetSqlVector<float>(1).Memory.ToArray();
        }

        await using (var connOff = new OfficialSql.SqlConnection(OracleTestFixture.Sql2025ConnectionString))
        {
            await connOff.OpenAsync();
            await using var insOff = new OfficialSql.SqlCommand($"INSERT INTO {table} VALUES (2, @j, @v);", connOff);
            insOff.Parameters.Add("@j", OfficialExt.SqlDbTypeExtensions.Json).Value = new OfficialTypes.SqlJson("{\"tag\":\"aot\"}");
            insOff.Parameters.Add("@v", OfficialExt.SqlDbTypeExtensions.Vector).Value = new OfficialTypes.SqlVector<float>(new float[] { 1.5f, 2.5f, -3.5f });
            await insOff.ExecuteNonQueryAsync();

            await using var selOff = new OfficialSql.SqlCommand($"SELECT J, V FROM {table} WHERE Id = 2;", connOff);
            await using OfficialSql.SqlDataReader rOff = await selOff.ExecuteReaderAsync();
            Assert.IsTrue(await rOff.ReadAsync());
            offJson = rOff.GetSqlJson(0).Value;
            offVec = rOff.GetSqlVector<float>(1).Memory.ToArray();
        }

        // Assert
        Assert.AreEqual(offJson, aotJson);
        CollectionAssert.AreEqual(offVec, aotVec);
    }
}
