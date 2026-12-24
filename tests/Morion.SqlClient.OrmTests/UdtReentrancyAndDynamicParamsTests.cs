// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>供測試巢狀重入 IBinarySerialize 編解碼器之複合 UDT。</summary>
[SqlUdt(SqlName = "dbo.TestCompositeOuterUdt", MaxByteSize = -1)]
public sealed class TestCompositeOuterUdt : IBinarySerialize, INullable
{
    public int Prefix { get; set; }
    public TestUserTagUdt Inner { get; set; } = new();
    public int Suffix { get; set; }
    public byte[]? ExtraPayload { get; set; }

    public bool IsNull => false;
    public static TestCompositeOuterUdt Null => new();

    public void Write(BinaryWriter w)
    {
        w.Write(Prefix);

        // 巢狀重入：於外層 UDT Write 期間同步呼叫內層 UDT 之 TrySerialize / GetSizeInBytes
        int innerSize = SqlUdtRegistry.GetRequiredTyped<TestUserTagUdt>().GetSizeInBytes(Inner);
        byte[] innerBytes = new byte[innerSize];
        if (!SqlUdtRegistry.TrySerialize(Inner, innerBytes, out int written) || written != innerSize)
        {
            throw new InvalidOperationException("Nested inner UDT serialization failed.");
        }
        w.Write(written);
        w.Write(innerBytes, 0, written);

        int extraLen = ExtraPayload?.Length ?? 0;
        w.Write(extraLen);
        if (extraLen > 0)
        {
            w.Write(ExtraPayload!);
        }

        w.Write(Suffix);
    }

    public void Read(BinaryReader r)
    {
        Prefix = r.ReadInt32();
        int innerLen = r.ReadInt32();
        byte[] innerBytes = r.ReadBytes(innerLen);

        // 巢狀重入：於外層 UDT Read 期間同步呼叫內層 UDT 之 Deserialize(ReadOnlySpan<byte>)
        Inner = SqlUdtRegistry.Deserialize<TestUserTagUdt>(innerBytes);

        int extraLen = r.ReadInt32();
        ExtraPayload = extraLen > 0 ? r.ReadBytes(extraLen) : null;
        Suffix = r.ReadInt32();
    }
}

/// <summary>SQL 名稱與 CLR 型別名稱不同之 UDT，用於驗證三段式 [db].[schema].[type] 查表解析。</summary>
[SqlUdt(SqlName = "dbo.CustomAliasTag", MaxByteSize = 64)]
public sealed class DistinctSqlNameUdt : IBinarySerialize, INullable
{
    public int Id { get; set; }
    public bool IsNull => false;
    public static DistinctSqlNameUdt Null => new();
    public void Read(BinaryReader r) => Id = r.ReadInt32();
    public void Write(BinaryWriter w) => w.Write(Id);
}

/// <summary>
/// 驗證 <see cref="SqlUdtReusableCodecs"/> 巢狀重入安全與歸還零配置、
/// <see cref="SqlUdtRegistry.TryGetByName(ReadOnlySpan{char}, out SqlUdtRegistration?)"/> 方括號與三段式名稱解析，
/// 以及 <see cref="SqlDynamicParameters"/> 併發安全、異常安全、空字串參數大小與回讀備援路徑。
/// </summary>
[TestClass]
public sealed class UdtReentrancyAndDynamicParamsTests
{
    #region UDT 編解碼器巢狀重入與穩態零配置測試

    /// <summary>驗證外層 UDT 於 Write/Read 內重入呼叫內層 UDT 之 TrySerialize 與 Deserialize(Span) 時，資料往返須完整無損。</summary>
    [TestMethod]
    public void Given_NestedCompositeUdt_When_TrySerializeAndDeserializeSpanCalled_Then_RoundTripsExactData()
    {
        // Arrange
        var original = new TestCompositeOuterUdt
        {
            Prefix = 0x11223344,
            Inner = new TestUserTagUdt { Code = 777, Label = "Nested-Alpha" },
            Suffix = 0x55667788,
        };
        byte[] buffer = new byte[256];

        // Act
        bool serialized = SqlUdtRegistry.TrySerialize(original, buffer, out int written);
        TestCompositeOuterUdt restored = SqlUdtRegistry.Deserialize<TestCompositeOuterUdt>(buffer.AsSpan(0, written));

        // Assert
        Assert.IsTrue(serialized);
        Assert.IsTrue(written > 0);
        Assert.AreEqual(original.Prefix, restored.Prefix);
        Assert.AreEqual(original.Inner.Code, restored.Inner.Code);
        Assert.AreEqual(original.Inner.Label, restored.Inner.Label);
        Assert.AreEqual(original.Suffix, restored.Suffix);
    }

    /// <summary>驗證外層 UDT 於 Stream 路徑重入呼叫內層 UDT 時，Serialize 與 Deserialize(Stream) 往返須完整無損。</summary>
    [TestMethod]
    public void Given_NestedCompositeUdt_When_SerializeAndDeserializeStreamCalled_Then_RoundTripsExactData()
    {
        // Arrange
        var original = new TestCompositeOuterUdt
        {
            Prefix = 101,
            Inner = new TestUserTagUdt { Code = 202, Label = "Stream-Inner" },
            Suffix = 303,
        };
        using var stream = new MemoryStream();

        // Act
        SqlUdtRegistry.Serialize(stream, original);
        stream.Position = 0;
        TestCompositeOuterUdt restored = SqlUdtRegistry.Deserialize<TestCompositeOuterUdt>(stream);

        // Assert
        Assert.AreEqual(101, restored.Prefix);
        Assert.AreEqual(202, restored.Inner.Code);
        Assert.AreEqual("Stream-Inner", restored.Inner.Label);
        Assert.AreEqual(303, restored.Suffix);
    }

    /// <summary>驗證外層 UDT 呼叫 GetSizeInBytes 且內部重入呼叫內層 GetSizeInBytes 時，回傳總位元組數須與實際序列化長度完全一致。</summary>
    [TestMethod]
    public void Given_NestedCompositeUdt_When_GetSizeInBytesCalled_Then_MatchesExactSerializedLength()
    {
        // Arrange
        var original = new TestCompositeOuterUdt
        {
            Prefix = 9,
            Inner = new TestUserTagUdt { Code = 15, Label = "ExactLen" },
            Suffix = 27,
        };
        byte[] buffer = new byte[256];
        Assert.IsTrue(SqlUdtRegistry.TrySerialize(original, buffer, out int actualWritten));

        // Act
        int computedSize = SqlUdtRegistry.GetRequiredTyped<TestCompositeOuterUdt>().GetSizeInBytes(original);

        // Assert
        Assert.AreEqual(actualWritten, computedSize);
    }

    /// <summary>驗證非巢狀 UDT 熱身後重複呼叫 GetSizeInBytes 歸還計數串流時，託管配置應為 0 位元組。</summary>
    [TestMethod]
    public void Given_NonNestedUdt_When_GetSizeInBytesCalledAfterWarmup_Then_AllocatesZeroBytes()
    {
        // Arrange
        var reg = SqlUdtRegistry.GetRequiredTyped<TestUserTagUdt>();
        var udt = new TestUserTagUdt { Code = 42, Label = "Warm" };
        int expected = reg.GetSizeInBytes(udt);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        int size = reg.GetSizeInBytes(udt);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(expected, size);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證巢狀 UDT 超過 64 KB 暫存門檻時，ArrayPool 借用與歸還於外層與內層重入下皆須讀回正確尾端位元組。</summary>
    [TestMethod]
    public void Given_OversizedNestedCompositeUdt_When_SerializedAndDeserialized_Then_PreservesSuffixAndPayload()
    {
        // Arrange
        byte[] big = new byte[SqlUdtReusableCodecs.MaxRetainedBufferBytes + 2048];
        big[0] = 0xAB;
        big[^1] = 0xCD;
        var original = new TestCompositeOuterUdt
        {
            Prefix = 12,
            Inner = new TestUserTagUdt { Code = 34, Label = "BigNested" },
            ExtraPayload = big,
            Suffix = 56,
        };
        byte[] buffer = new byte[big.Length + 256];

        // Act
        bool serialized = SqlUdtRegistry.TrySerialize(original, buffer, out int written);
        TestCompositeOuterUdt restored = SqlUdtRegistry.Deserialize<TestCompositeOuterUdt>(buffer.AsSpan(0, written));

        // Assert
        Assert.IsTrue(serialized);
        Assert.IsNotNull(restored.ExtraPayload);
        Assert.AreEqual(big.Length, restored.ExtraPayload.Length);
        Assert.AreEqual(0xAB, restored.ExtraPayload[0]);
        Assert.AreEqual(0xCD, restored.ExtraPayload[^1]);
        Assert.AreEqual(34, restored.Inner.Code);
        Assert.AreEqual(56, restored.Suffix);
    }

    #endregion

    #region SqlUdtRegistry 方括號與三段式 SQL 識別字解析測試

    /// <summary>驗證 TryGetByName(ReadOnlySpan) 支援 SQL Server 兩段式方括號名稱 [dbo].[CustomAliasTag] 且熱身後配置為 0。</summary>
    [TestMethod]
    public void Given_BracketedTwoPartSqlName_When_TryGetByNameSpanCalledAfterWarmup_Then_ResolvesWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<DistinctSqlNameUdt>();
        ReadOnlySpan<char> key = "[dbo].[CustomAliasTag]".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(DistinctSqlNameUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 TryGetByName(ReadOnlySpan) 支援三段式方括號名稱 [AppDb].[dbo].[CustomAliasTag] 且熱身後配置為 0。</summary>
    [TestMethod]
    public void Given_BracketedThreePartSqlName_When_TryGetByNameSpanCalledAfterWarmup_Then_ResolvesWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<DistinctSqlNameUdt>();
        ReadOnlySpan<char> key = "[AppDb].[dbo].[CustomAliasTag]".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(DistinctSqlNameUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 TryGetByName(ReadOnlySpan) 支援無方括號三段式名稱 AppDb.dbo.CustomAliasTag 且熱身後配置為 0。</summary>
    [TestMethod]
    public void Given_UnbracketedThreePartSqlName_When_TryGetByNameSpanCalledAfterWarmup_Then_ResolvesWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<DistinctSqlNameUdt>();
        ReadOnlySpan<char> key = "AppDb.dbo.CustomAliasTag".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(DistinctSqlNameUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 TryGetByName(ReadOnlySpan) 支援單段方括號短名稱 [TestUserTagUdt] 且熱身後配置為 0。</summary>
    [TestMethod]
    public void Given_BracketedShortSqlName_When_TryGetByNameSpanCalledAfterWarmup_Then_ResolvesWithZeroAllocation()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<TestUserTagUdt>();
        ReadOnlySpan<char> key = "[TestUserTagUdt]".AsSpan();
        Assert.IsTrue(SqlUdtRegistry.TryGetByName(key, out _));

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool found = SqlUdtRegistry.TryGetByName(key, out SqlUdtRegistration? reg);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsTrue(found);
        Assert.IsNotNull(reg);
        Assert.AreEqual(typeof(TestUserTagUdt), reg.ClrType);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>驗證 TryGetByName(ReadOnlySpan) 面對含跳脫右方括號 ]] 與超長 (>512 字元) 之未知方括號名稱時，安全回傳 false。</summary>
    [TestMethod]
    public void Given_LongAndEscapedBracketedUnknownName_When_TryGetByNameSpanCalled_Then_ReturnsFalseSafely()
    {
        // Arrange
        _ = SqlUdtRegistry.GetRequired<DistinctSqlNameUdt>();
        string longUnknown = "[dbo].[" + new string('X', 540) + "]]Missing]";

        // Act
        bool found = SqlUdtRegistry.TryGetByName(longUnknown.AsSpan(), out SqlUdtRegistration? reg);

        // Assert
        Assert.IsFalse(found);
        Assert.IsNull(reg);
    }

    #endregion

    #region SqlDynamicParameters 併發、異常安全與 Null 參數大小測試

    /// <summary>驗證純輸入型 SqlDynamicParameters 在多執行緒併發 ApplyTo 時不產生資料競爭且各命令皆取得正確參數。</summary>
    [TestMethod]
    public void Given_InputOnlyDynamicParameters_When_AppliedConcurrentlyAcrossThreads_Then_AllCommandsReceiveExactValues()
    {
        // Arrange
        var dp = new SqlDynamicParameters(4)
            .Add("Id", 42)
            .Add("Code", "ALPHA")
            .Add("Amount", 99.5m);
        bool allValid = true;

        // Act
        Parallel.For(0, 64, _ =>
        {
            using var cmd = new SqlCommand();
            dp.ApplyTo(cmd);
            dp.ReadBackFrom(cmd);
            if (cmd.Parameters.Count != 3 ||
                (int)cmd.Parameters[0].Value != 42 ||
                (string)cmd.Parameters[1].Value != "ALPHA" ||
                (decimal)cmd.Parameters[2].Value != 99.5m)
            {
                allValid = false;
            }
        });

        // Assert
        Assert.IsTrue(allValid);
    }

    /// <summary>驗證前一次 ApplyTo 遇例外未執行 ReadBackFrom 時，SqlDynamicParameters 重複套用至新命令並回讀須取得新命令數值。</summary>
    [TestMethod]
    public void Given_DynamicParametersAfterAbortedApply_When_ReappliedAndReadBackOnNewCommand_Then_ReadsNewCommandValue()
    {
        // Arrange
        var dp = new SqlDynamicParameters(2)
            .Add("InVal", 1)
            .Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        using var abortedCmd = new SqlCommand();
        dp.ApplyTo(abortedCmd);
        abortedCmd.Parameters["@OutVal"].Value = -999;

        using var freshCmd = new SqlCommand();

        // Act
        dp.ApplyTo(freshCmd);
        freshCmd.Parameters["@OutVal"].Value = 512;
        dp.ReadBackFrom(freshCmd);

        // Assert
        Assert.AreEqual(512, dp.Get<int>("OutVal"));
    }

    /// <summary>驗證目標 SqlCommand 預先存在其他參數 (baseSlot > 0) 時，ReadBackFrom 須透過名稱備援路徑正確回讀。</summary>
    [TestMethod]
    public void Given_CommandWithPreExistingParameters_When_ReadBackFromCalled_Then_ResolvesOutputByNameFallback()
    {
        // Arrange
        var dp = new SqlDynamicParameters(2)
            .Add("InVal", 5)
            .Add("OutVal", 0, SqlDbType.Int, ParameterDirection.Output);
        using var cmd = new SqlCommand();
        cmd.Parameters.Add(new SqlParameter("@PreExisting", SqlDbType.Int) { Value = 1 });
        dp.ApplyTo(cmd);
        cmd.Parameters["@OutVal"].Value = 888;

        // Act
        dp.ReadBackFrom(cmd);

        // Assert
        Assert.AreEqual(888, dp.Get<int>("OutVal"));
    }

    /// <summary>驗證明確指定 NVarChar 且值為 null 之 Input 參數，Size 應設為 4000 以避免執行計畫快取分裂。</summary>
    [TestMethod]
    public void Given_ExplicitNVarCharNullInput_When_AddedAndApplied_Then_SetsSize4000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("OptionalName", null, dbType: SqlDbType.NVarChar);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.NVarChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(4000, cmd.Parameters[0].Size);
        Assert.AreEqual(DBNull.Value, cmd.Parameters[0].Value);
    }

    /// <summary>驗證明確指定 VarChar 且值為 null 之 Input 參數，Size 應設為 8000。</summary>
    [TestMethod]
    public void Given_ExplicitVarCharNullInput_When_AddedAndApplied_Then_SetsSize8000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("OptionalCode", null, dbType: SqlDbType.VarChar);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.VarChar, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8000, cmd.Parameters[0].Size);
    }

    /// <summary>驗證明確指定 VarBinary 且值為 DBNull 之 Input 參數，Size 應設為 8000。</summary>
    [TestMethod]
    public void Given_ExplicitVarBinaryDbNullInput_When_AddedAndApplied_Then_SetsSize8000()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        using var cmd = new SqlCommand();

        // Act
        dp.Add("OptionalBin", DBNull.Value, dbType: SqlDbType.VarBinary);
        dp.ApplyTo(cmd);

        // Assert
        Assert.AreEqual(SqlDbType.VarBinary, cmd.Parameters[0].SqlDbType);
        Assert.AreEqual(8000, cmd.Parameters[0].Size);
    }

    /// <summary>驗證將原本為 Output 之參數覆寫為 Input 後，ReadBackFrom 應略過該參數不覆寫其值。</summary>
    [TestMethod]
    public void Given_OutputParameterReplacedWithInput_When_ReadBackFromCalled_Then_SkipsReadBack()
    {
        // Arrange
        var dp = new SqlDynamicParameters();
        dp.Add("ParamA", 0, SqlDbType.Int, ParameterDirection.Output);
        dp.Add("ParamA", 123, SqlDbType.Int, ParameterDirection.Input);
        using var cmd = new SqlCommand();
        dp.ApplyTo(cmd);
        cmd.Parameters["@ParamA"].Value = 999;

        // Act
        dp.ReadBackFrom(cmd);

        // Assert
        Assert.AreEqual(123, dp.Get<int>("ParamA"));
    }

    #endregion
}
