using System;
using System.Data.SqlTypes;
using System.Globalization;
using System.IO;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

namespace Morion.SqlClient.RealWorldShowcase;

/// <summary>
/// AI RAG 1536 維向量檢索命中結果（涵蓋 SQL Server 2025 JSON、float32 與 float16 雙精度向量欄位）。
/// </summary>
public sealed class RagChunkHit
{
    public int ChunkId { get; init; }
    public string DocTitle { get; init; } = string.Empty;
    public SqlJson MetadataJson { get; init; } = SqlJson.Null;
    public SqlVector<float> EmbeddingF32 { get; init; }
    public SqlVector<Half> EmbeddingF16 { get; init; }
    public double CosineDistance { get; init; }
}

/// <summary>
/// 高頻交易／機台遙測快照值型別（用於驗證 QueryIntoAsync(Memory&lt;T&gt;) 零 List 配置直接寫入呼叫端緩衝區）。
/// </summary>
public readonly record struct TelemetrySnapshotRow(
    int EventId,
    string SensorCode,
    double ReadingValue,
    int LotSequence,
    bool IsAlarm);

/// <summary>
/// 批次匯總標量列（用於驗證 QueryMultipleAsync / SqlGridReader 多結果集映射）。
/// </summary>
public readonly record struct TelemetryBatchSummary(
    int TotalEvents,
    int AlarmEvents,
    double MeanReading);

/// <summary>
/// 編譯期 [SqlRowSource] 零反射強型別資料列來源（供 SqlBulkCopy 與 TVP DbDataReader 直接串流）。
/// </summary>
[SqlRowSource]
public sealed class WaferDefectIngestionRow
{
    [SqlColumn("DefectId", Order = 0)]
    public int DefectId { get; set; }

    [SqlColumn("WaferCode", Order = 1)]
    public string WaferCode { get; set; } = string.Empty;

    [SqlColumn("MicronArea", Order = 2)]
    public decimal MicronArea { get; set; }

    [SqlColumn("ClassifierTag", Order = 3)]
    public string? ClassifierTag { get; set; }

    [SqlColumn("IsCritical", Order = 4)]
    public bool IsCritical { get; set; }
}

/// <summary>
/// 編譯期 [SqlUdt] Format.UserDefined 二進位自訂型別（驗證 ModuleInitializer 自動註冊與零反射序列化）。
/// </summary>
[SqlUdt]
[SqlUserDefinedType(Format.UserDefined, IsByteOrdered = true, MaxByteSize = 17, Name = "dbo.WaferStageCoord")]
public struct WaferStageCoord : INullable, IBinarySerialize
{
    private bool _isNull;

    public double DieXMicrons { get; set; }
    public double DieYMicrons { get; set; }

    public WaferStageCoord(double dieXMicrons, double dieYMicrons)
    {
        _isNull = false;
        DieXMicrons = dieXMicrons;
        DieYMicrons = dieYMicrons;
    }

    public readonly bool IsNull => _isNull;

    public static WaferStageCoord Null => new() { _isNull = true };

    public static WaferStageCoord Parse(SqlString s)
    {
        if (s.IsNull)
        {
            return Null;
        }

        string[] parts = s.Value.Split(',', StringSplitOptions.TrimEntries);
        return new WaferStageCoord(
            double.Parse(parts[0], CultureInfo.InvariantCulture),
            double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    public override readonly string ToString() =>
        _isNull
            ? "NULL"
            : string.Create(CultureInfo.InvariantCulture, $"{DieXMicrons:F3},{DieYMicrons:F3}");

    public void Read(BinaryReader r)
    {
        _isNull = r.ReadByte() == 1;
        if (!_isNull)
        {
            DieXMicrons = r.ReadDouble();
            DieYMicrons = r.ReadDouble();
        }
    }

    public readonly void Write(BinaryWriter w)
    {
        w.Write(_isNull ? (byte)1 : (byte)0);
        if (!_isNull)
        {
            w.Write(DieXMicrons);
            w.Write(DieYMicrons);
        }
    }
}

/// <summary>
/// 編譯期 [SqlUserDefinedType(Format.Native)] 原生二進位佈局自訂型別。
/// </summary>
[SqlUserDefinedType(Format.Native, Name = "dbo.LotTimestampStamp", IsFixedLength = true, IsByteOrdered = false)]
public struct LotTimestampStamp
{
    public int LotNumber { get; set; }
    public long UnixNanoseconds { get; set; }
}
