// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.SqlTypes;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證同步自上游 dotnet/SqlClient 之安全性、協定防護、UTF-8 JSON 與重試列舉器修正。
/// </summary>
[TestClass]
public sealed class UpstreamSecurityAndProtocolTests
{
    /// <summary>
    /// 測試協商出 TDS 8.0 ALPN 協定時應通過驗證且不拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_MatchingTds8ApplicationProtocol_When_ValidateNegotiatedApplicationProtocol_Then_Succeeds()
    {
        // Arrange
        var tds8 = new SslApplicationProtocol(TdsEnums.TDS8_Protocol);

        // Act
        SniHandle.ValidateNegotiatedApplicationProtocol(tds8);

        // Assert
        Assert.IsTrue(tds8.Protocol.Length > 0);
    }

    /// <summary>
    /// 測試協商出非 TDS 8.0 ALPN 協定時應拋出包含十六進位協定識別碼之 AuthenticationException。
    /// </summary>
    [TestMethod]
    public void Given_MismatchedApplicationProtocol_When_ValidateNegotiatedApplicationProtocol_Then_ThrowsAuthenticationExceptionWithHex()
    {
        // Arrange
        SslApplicationProtocol mismatched = SslApplicationProtocol.Http11;

        // Act
        AuthenticationException ex = Assert.ThrowsException<AuthenticationException>(
            () => SniHandle.ValidateNegotiatedApplicationProtocol(mismatched));

        // Assert
        StringAssert.Contains(ex.Message, Convert.ToHexString(mismatched.Protocol.Span));
    }

    /// <summary>
    /// 測試未協商任何 ALPN 協定時應拋出 AuthenticationException。
    /// </summary>
    [TestMethod]
    public void Given_EmptyApplicationProtocol_When_ValidateNegotiatedApplicationProtocol_Then_ThrowsAuthenticationException()
    {
        // Arrange
        SslApplicationProtocol empty = default;

        // Act
        Action act = () => SniHandle.ValidateNegotiatedApplicationProtocol(empty);

        // Assert
        Assert.ThrowsException<AuthenticationException>(act);
    }

    /// <summary>
    /// 測試 UseLegacyFailoverAlternationOnLoginSqlErrors 預設值已恢復為 true（#5138）。
    /// </summary>
    [TestMethod]
    public void Given_DefaultAppContext_When_ReadingUseLegacyFailoverAlternationSwitch_Then_ReturnsTrue()
    {
        // Arrange
        bool expected = true;

        // Act
        bool actual = LocalAppContextSwitches.UseLegacyFailoverAlternationOnLoginSqlErrors;

        // Assert
        Assert.AreEqual(expected, actual);
    }

    /// <summary>
    /// 測試 SqlBuffer 儲存 UTF-8 JSON 位元組時可零轉換取得 ReadOnlyMemory 且 String/SqlJson 皆正確。
    /// </summary>
    [TestMethod]
    public void Given_Utf8JsonBytesInSqlBuffer_When_ReadingUtf8MemoryBeforeString_Then_ReturnsMemoryAndValidJson()
    {
        // Arrange
        const string expectedJson = "{\"name\":\"Morion\",\"ok\":true}";
        byte[] utf8 = Encoding.UTF8.GetBytes(expectedJson);
        var buffer = new SqlBuffer();
        buffer.SetToJson(utf8);

        // Act
        bool hasUtf8 = buffer.TryGetJsonUtf8Memory(out ReadOnlyMemory<byte> memory);

        // Assert
        Assert.IsTrue(hasUtf8);
        CollectionAssert.AreEqual(utf8, memory.ToArray());
        Assert.AreEqual(expectedJson, buffer.String);
        Assert.AreEqual(expectedJson, buffer.SqlJson.Value);
    }

    /// <summary>
    /// 測試 SqlBuffer.GetJsonBytes 應回傳獨立副本，呼叫端修改陣列不得影響緩衝區內容。
    /// </summary>
    [TestMethod]
    public void Given_Utf8JsonBytesInSqlBuffer_When_MutatingReturnedGetJsonBytesArray_Then_BufferRemainsUnchanged()
    {
        // Arrange
        const string expectedJson = "{\"id\":42}";
        var buffer = new SqlBuffer();
        buffer.SetToJson(Encoding.UTF8.GetBytes(expectedJson));
        byte[] firstCopy = buffer.GetJsonBytes();

        // Act
        firstCopy[0] = (byte)'X';

        // Assert
        Assert.AreEqual(expectedJson, Encoding.UTF8.GetString(buffer.GetJsonBytes()));
    }

    /// <summary>
    /// 測試 NULL JSON 欄位呼叫 GetJsonBytes 時應拋出 SqlNullValueException 且 SqlJson.IsNull 為 true。
    /// </summary>
    [TestMethod]
    public void Given_NullJsonSqlBuffer_When_CallingGetJsonBytes_Then_ThrowsSqlNullValueException()
    {
        // Arrange
        var buffer = new SqlBuffer();
        buffer.SetToNullOfType(SqlBuffer.StorageType.Json);

        // Act
        Action act = () => buffer.GetJsonBytes();

        // Assert
        Assert.IsTrue(buffer.IsNull);
        Assert.IsTrue(buffer.SqlJson.IsNull);
        Assert.ThrowsException<SqlNullValueException>(act);
    }

    /// <summary>
    /// 測試複製之指數重試間隔列舉器在多執行緒並行存取下應無例外且回傳合法範圍間隔（#5247）。
    /// </summary>
    [TestMethod]
    public void Given_ClonedExponentialEnumerators_When_EnumeratedInParallel_Then_AllIntervalsWithinRange()
    {
        // Arrange
        var min = TimeSpan.FromMilliseconds(50);
        var max = TimeSpan.FromMilliseconds(500);
        var prototype = new SqlExponentialIntervalEnumerator(TimeSpan.FromMilliseconds(100), max, min);
        var results = new TimeSpan[8];

        // Act
        Parallel.For(0, results.Length, i =>
        {
            var clone = (SqlRetryIntervalBaseEnumerator)prototype.Clone();
            clone.MoveNext();
            results[i] = clone.Current;
        });

        // Assert
        foreach (TimeSpan interval in results)
        {
            Assert.IsTrue(interval >= min && interval <= max, $"Interval out of range: {interval}");
        }
    }

    /// <summary>
    /// 測試複製之遞增重試間隔列舉器在多執行緒並行存取下應回傳合法範圍間隔（#5247）。
    /// </summary>
    [TestMethod]
    public void Given_ClonedIncrementalEnumerators_When_EnumeratedInParallel_Then_AllIntervalsWithinRange()
    {
        // Arrange
        var min = TimeSpan.FromMilliseconds(50);
        var max = TimeSpan.FromMilliseconds(500);
        var prototype = new SqlIncrementalIntervalEnumerator(TimeSpan.FromMilliseconds(100), max, min);
        var results = new TimeSpan[8];

        // Act
        Parallel.For(0, results.Length, i =>
        {
            var clone = (SqlRetryIntervalBaseEnumerator)prototype.Clone();
            clone.MoveNext();
            results[i] = clone.Current;
        });

        // Assert
        foreach (TimeSpan interval in results)
        {
            Assert.IsTrue(interval >= min && interval <= max, $"Interval out of range: {interval}");
        }
    }

    /// <summary>
    /// 測試複製之固定重試間隔列舉器在多執行緒並行存取下應回傳合法範圍間隔（#5247）。
    /// </summary>
    [TestMethod]
    public void Given_ClonedFixedEnumerators_When_EnumeratedInParallel_Then_AllIntervalsWithinRange()
    {
        // Arrange
        var min = TimeSpan.FromMilliseconds(50);
        var max = TimeSpan.FromMilliseconds(500);
        var prototype = new SqlFixedIntervalEnumerator(TimeSpan.FromMilliseconds(100), max, min);
        var results = new TimeSpan[8];

        // Act
        Parallel.For(0, results.Length, i =>
        {
            var clone = (SqlRetryIntervalBaseEnumerator)prototype.Clone();
            clone.MoveNext();
            results[i] = clone.Current;
        });

        // Assert
        foreach (TimeSpan interval in results)
        {
            Assert.IsTrue(interval > TimeSpan.Zero && interval <= max, $"Interval out of range: {interval}");
        }
    }

    /// <summary>
    /// 測試在 SQL Server 2025 LocalDB 讀取原生 json 欄位時，GetFieldValue&lt;byte[]&gt; 應回傳精確 UTF-8 位元組（#5178）。
    /// </summary>
    [TestMethod]
    public void Given_Sql2025NativeJsonColumn_When_ReadingByteArrayAndJsonDocument_Then_ReturnsExactUtf8Payload()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.Sql2025ConnectionString);
        conn.Open();
        using var cmd = new SqlCommand("SELECT CAST(N'{\"k\":\"v\",\"n\":7}' AS json);", conn);
        using SqlDataReader reader = cmd.ExecuteReader();
        Assert.IsTrue(reader.Read());

        // Act
        byte[] utf8Bytes = reader.GetFieldValue<byte[]>(0);

        // Assert
        using JsonDocument doc = reader.GetFieldValue<JsonDocument>(0);
        Assert.AreEqual("{\"k\":\"v\",\"n\":7}", Encoding.UTF8.GetString(utf8Bytes));
        Assert.AreEqual("v", doc.RootElement.GetProperty("k").GetString());
        Assert.AreEqual(7, doc.RootElement.GetProperty("n").GetInt32());
        Assert.AreEqual("{\"k\":\"v\",\"n\":7}", reader.GetSqlJson(0).Value);
    }
}
