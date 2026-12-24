extern alias OfficialClient;

using System;
using System.Collections;
using System.Data.Common;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;
using OfficialServer = OfficialClient::Microsoft.SqlServer.Server;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.OracleTests;

/// <summary>涵蓋 11 種原生基元型別的 Morion <c>Format.Native</c> UDT 測試結構。</summary>
[SqlUserDefinedType(Format.Native, Name = "dbo.MorionAllNativeUdt", IsFixedLength = true, IsByteOrdered = true)]
[StructLayout(LayoutKind.Sequential)]
public struct MorionAllNativeUdt
{
    public bool Flag;
    public byte U8;
    public sbyte I8;
    public short I16;
    public ushort U16;
    public int I32;
    public uint U32;
    public long I64;
    public ulong U64;
    public float F32;
    public double F64;
}

/// <summary>與 <see cref="MorionAllNativeUdt"/> 欄位完全對齊之官方 <c>Microsoft.Data.SqlClient</c> 對照結構。</summary>
[OfficialServer.SqlUserDefinedType(OfficialServer.Format.Native, Name = "dbo.OfficialAllNativeUdt", IsFixedLength = true, IsByteOrdered = true)]
[StructLayout(LayoutKind.Sequential)]
public struct OfficialAllNativeUdt
{
    public bool Flag;
    public byte U8;
    public sbyte I8;
    public short I16;
    public ushort U16;
    public int I32;
    public uint U32;
    public long I64;
    public ulong U64;
    public float F32;
    public double F64;
}

/// <summary>驗證浮點極端值正規化之 Morion <c>Format.Native</c> 結構。</summary>
[SqlUserDefinedType(Format.Native, Name = "dbo.MorionFloatNativeUdt", IsFixedLength = true)]
[StructLayout(LayoutKind.Sequential)]
public struct MorionFloatNativeUdt
{
    public float F;
    public double D;
}

/// <summary>驗證浮點極端值正規化之官方對照結構。</summary>
[OfficialServer.SqlUserDefinedType(OfficialServer.Format.Native, Name = "dbo.OfficialFloatNativeUdt", IsFixedLength = true)]
[StructLayout(LayoutKind.Sequential)]
public struct OfficialFloatNativeUdt
{
    public float F;
    public double D;
}

/// <summary>巢狀唯讀子結構，驗證 <c>Format.Native</c> 巢狀 <c>readonly</c> 與私有欄位序列化。</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct MorionNestedNativeCell
{
    private readonly short _delta;
    public MorionNestedNativeCell(short delta) => _delta = delta;
    public short Delta => _delta;
}

/// <summary>包含 <c>readonly</c> 欄位、唯讀自動屬性、私有欄位與巢狀結構之 <c>Format.Native</c> 唯讀 UDT。</summary>
[SqlUserDefinedType(Format.Native, Name = "dbo.MorionReadonlyNativeUdt", IsFixedLength = true)]
[StructLayout(LayoutKind.Sequential)]
public readonly struct MorionReadonlyNativeUdt
{
    public readonly int PublicReadonly;
    public long AutoProp { get; }
    private readonly sbyte _privateSigned;
    public readonly MorionNestedNativeCell Nested;

    public MorionReadonlyNativeUdt(int pub, long autoProp, sbyte priv, short delta)
    {
        PublicReadonly = pub;
        AutoProp = autoProp;
        _privateSigned = priv;
        Nested = new MorionNestedNativeCell(delta);
    }

    public sbyte PrivateSigned => _privateSigned;
}

/// <summary>
/// 對照官方 <c>Microsoft.Data.SqlClient</c> 驗證 <c>Format.Native</c> UDT BinaryOrdered 線路格式與
/// <see cref="SqlConnectionStringBuilder"/> 之 <c>ToString</c>、<c>Count</c>、<c>EquivalentTo</c> 行為一致性。
/// </summary>
[TestClass]
public sealed class UdtWireAndBuilderRegressionTests
{
    private static readonly MethodInfo s_officialSerialize =
        typeof(OfficialSql.SqlConnection).Assembly
            .GetType("Microsoft.Data.SqlClient.Server.SerializationHelperSql9", throwOnError: true)!
            .GetMethod("Serialize", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(Stream), typeof(object) }, null)!;

    private static byte[] SerializeWithOfficialClient(object value)
    {
        using var ms = new MemoryStream();
        s_officialSerialize.Invoke(null, new object[] { ms, value });
        return ms.ToArray();
    }

    /// <summary>驗證 11 種原生基元型別（含負數與浮點數）之 Format.Native 序列化位元組與官方驅動逐位元組一致並可精準還原。</summary>
    [TestMethod]
    public void Given_AllElevenNativePrimitives_When_SerializedByMorionAndOfficial_Then_WireBytesMatchAndRoundtrip()
    {
        // Arrange
        var morionVal = new MorionAllNativeUdt
        {
            Flag = true,
            U8 = 0xAB,
            I8 = -5,
            I16 = -258,
            U16 = 0x1234,
            I32 = -1,
            U32 = 0x12345678,
            I64 = -9_876_543_210L,
            U64 = 0x0102030405060708UL,
            F32 = -1.5f,
            F64 = -12345.6789d,
        };
        var officialVal = new OfficialAllNativeUdt
        {
            Flag = morionVal.Flag,
            U8 = morionVal.U8,
            I8 = morionVal.I8,
            I16 = morionVal.I16,
            U16 = morionVal.U16,
            I32 = morionVal.I32,
            U32 = morionVal.U32,
            I64 = morionVal.I64,
            U64 = morionVal.U64,
            F32 = morionVal.F32,
            F64 = morionVal.F64,
        };
        SqlUdtRegistration<MorionAllNativeUdt> reg = SqlUdtRegistry.GetRequiredTyped<MorionAllNativeUdt>();

        // Act
        byte[] morionBytes = reg.Untyped.SerializeToBytes!(morionVal);
        byte[] officialBytes = SerializeWithOfficialClient(officialVal);
        MorionAllNativeUdt roundtrip = reg.Deserialize(morionBytes);

        // Assert
        CollectionAssert.AreEqual(officialBytes, morionBytes);
        Assert.AreEqual(morionVal, roundtrip);
    }

    /// <summary>驗證負零（-0.0）於 Format.Native 浮點正規化後與官方驅動同樣輸出正零位元並一致還原。</summary>
    [TestMethod]
    public void Given_NegativeZeroFloats_When_SerializedAsNativeUdt_Then_MatchesOfficialWireBytes()
    {
        // Arrange
        SqlUdtRegistration<MorionFloatNativeUdt> reg = SqlUdtRegistry.GetRequiredTyped<MorionFloatNativeUdt>();
        var morionVal = new MorionFloatNativeUdt { F = -0.0f, D = -0.0d };
        var officialVal = new OfficialFloatNativeUdt { F = -0.0f, D = -0.0d };

        // Act
        byte[] morionBytes = reg.Untyped.SerializeToBytes!(morionVal);
        byte[] officialBytes = SerializeWithOfficialClient(officialVal);
        MorionFloatNativeUdt back = reg.Deserialize(morionBytes);

        // Assert
        CollectionAssert.AreEqual(officialBytes, morionBytes);
        Assert.AreEqual(0.0f, back.F);
        Assert.AreEqual(0.0d, back.D);
    }

    /// <summary>驗證 NaN 與正負無窮大於 Format.Native 浮點正規化後與官方驅動完全逐位元組吻合。</summary>
    [TestMethod]
    public void Given_InfinityAndNaNFloats_When_SerializedAsNativeUdt_Then_MatchesOfficialWireBytes()
    {
        // Arrange
        SqlUdtRegistration<MorionFloatNativeUdt> reg = SqlUdtRegistry.GetRequiredTyped<MorionFloatNativeUdt>();
        (float F, double D)[] cases =
        {
            (float.PositiveInfinity, double.PositiveInfinity),
            (float.NegativeInfinity, double.NegativeInfinity),
            (float.NaN, double.NaN),
            (BitConverter.UInt32BitsToSingle(0x80000001u), BitConverter.UInt64BitsToDouble(0x8000000000000001UL)),
        };
        byte[][] morionResults = new byte[cases.Length][];
        byte[][] officialResults = new byte[cases.Length][];

        // Act
        for (int i = 0; i < cases.Length; i++)
        {
            morionResults[i] = reg.Untyped.SerializeToBytes!(new MorionFloatNativeUdt { F = cases[i].F, D = cases[i].D });
            officialResults[i] = SerializeWithOfficialClient(new OfficialFloatNativeUdt { F = cases[i].F, D = cases[i].D });
        }

        // Assert
        for (int i = 0; i < cases.Length; i++)
        {
            CollectionAssert.AreEqual(officialResults[i], morionResults[i], $"Mismatch at case index {i}");
        }
    }

    /// <summary>驗證 BinaryOrdered 正規化後的無號位元組排序滿足負數小於正數之字典序（-100 &lt; -1 &lt; 0 &lt; 100）。</summary>
    [TestMethod]
    public void Given_SignedNegativeAndPositiveNativeUdts_When_ComparedLexicographically_Then_PreservesNumericOrder()
    {
        // Arrange
        SqlUdtRegistration<MorionFloatNativeUdt> reg = SqlUdtRegistry.GetRequiredTyped<MorionFloatNativeUdt>();

        // Act
        byte[] bNeg = reg.Untyped.SerializeToBytes!(new MorionFloatNativeUdt { F = -10.5f, D = -2.25d });
        byte[] bZero = reg.Untyped.SerializeToBytes!(new MorionFloatNativeUdt { F = 0.0f, D = 0.0d });
        byte[] bPos = reg.Untyped.SerializeToBytes!(new MorionFloatNativeUdt { F = 10.5f, D = 2.25d });

        // Assert
        Assert.IsTrue(bNeg.AsSpan().SequenceCompareTo(bZero) < 0);
        Assert.IsTrue(bZero.AsSpan().SequenceCompareTo(bPos) < 0);
    }

    /// <summary>驗證包含 readonly 欄位、唯讀自動屬性、私有欄位與巢狀結構之 Format.Native 唯讀 UDT 可完整序列化並還原所有欄位。</summary>
    [TestMethod]
    public void Given_ReadonlyNativeUdtWithPrivateAndNestedFields_When_Roundtripped_Then_PreservesAllFieldsAndExactSize()
    {
        // Arrange
        SqlUdtRegistration<MorionReadonlyNativeUdt> reg = SqlUdtRegistry.GetRequiredTyped<MorionReadonlyNativeUdt>();
        var original = new MorionReadonlyNativeUdt(-42, -9_000_000_001L, -17, -32000);
        Span<byte> buf = stackalloc byte[32];

        // Act
        bool wrote = reg.TrySerialize(in original, buf, out int written);
        MorionReadonlyNativeUdt restored = reg.Deserialize(buf[..written]);

        // Assert
        Assert.IsTrue(wrote);
        Assert.AreEqual(4 + 8 + 1 + 2, written);
        Assert.AreEqual(15, reg.GetSizeInBytes(in original));
        Assert.AreEqual(original.PublicReadonly, restored.PublicReadonly);
        Assert.AreEqual(original.AutoProp, restored.AutoProp);
        Assert.AreEqual(original.PrivateSigned, restored.PrivateSigned);
        Assert.AreEqual(original.Nested.Delta, restored.Nested.Delta);
    }

    /// <summary>驗證 SqlConnectionStringBuilder.ToString() 與 Count 同步反映解析與屬性異動後的真實連線字串狀態。</summary>
    [TestMethod]
    public void Given_PopulatedSqlConnectionStringBuilder_When_CallingToStringAndCount_Then_MatchesOfficialBuilder()
    {
        // Arrange
        const string cs = "Server=localhost;Database=Sales;Integrated Security=true";
        var morion = new SqlConnectionStringBuilder(cs) { ConnectTimeout = 45 };
        var official = new OfficialSql.SqlConnectionStringBuilder(cs) { ConnectTimeout = 45 };

        // Act
        string morionText = morion.ToString();
        string officialText = official.ToString();
        int morionCount = morion.Count;
        int dictCount = ((IDictionary)morion).Count;

        // Assert
        Assert.AreEqual(officialText, morionText);
        Assert.AreEqual(morion.ConnectionString, morionText);
        Assert.AreEqual(official.Count, morionCount);
        Assert.AreEqual(morionCount, dictCount);
    }

    /// <summary>驗證不同同義詞拼法但語意相同之兩個 SqlConnectionStringBuilder 呼叫 EquivalentTo 應回傳 true。</summary>
    [TestMethod]
    public void Given_EquivalentBuildersWithDifferentAliases_When_EquivalentToCalled_Then_ReturnsTrue()
    {
        // Arrange
        var a = new SqlConnectionStringBuilder("Server=.;Database=App;Timeout=20");
        var b = new SqlConnectionStringBuilder("Data Source=.;Initial Catalog=App;Connect Timeout=20");

        // Act
        bool equal = a.EquivalentTo(b);

        // Assert
        Assert.IsTrue(equal);
    }

    /// <summary>驗證屬性值不同的兩個 SqlConnectionStringBuilder 呼叫 EquivalentTo 應回傳 false。</summary>
    [TestMethod]
    public void Given_BuildersWithDifferentValues_When_EquivalentToCalled_Then_ReturnsFalse()
    {
        // Arrange
        var a = new SqlConnectionStringBuilder("Server=.;Database=AppA");
        var b = new SqlConnectionStringBuilder("Server=.;Database=AppB");

        // Act
        bool equal = a.EquivalentTo(b);

        // Assert
        Assert.IsFalse(equal);
    }

    /// <summary>驗證 EquivalentTo 傳入 null 時應依標準 DbConnectionStringBuilder 契約拋出 ArgumentNullException。</summary>
    [TestMethod]
    public void Given_NullBuilder_When_EquivalentToCalled_Then_ThrowsArgumentNullException()
    {
        // Arrange
        var builder = new SqlConnectionStringBuilder("Server=.;Database=App");

        // Act
        Action act = () => _ = builder.EquivalentTo(null!);

        // Assert
        Assert.ThrowsException<ArgumentNullException>(act);
    }

    /// <summary>驗證 EquivalentTo 傳入其他 DbConnectionStringBuilder 型別時應回傳 false。</summary>
    [TestMethod]
    public void Given_DifferentDbConnectionStringBuilderType_When_EquivalentToCalled_Then_ReturnsFalse()
    {
        // Arrange
        var builder = new SqlConnectionStringBuilder("Server=.;Database=App");
        var genericBuilder = new DbConnectionStringBuilder { ConnectionString = "Data Source=.;Initial Catalog=App" };

        // Act
        bool eqGeneric = builder.EquivalentTo(genericBuilder);

        // Assert
        Assert.IsFalse(eqGeneric);
    }
}
