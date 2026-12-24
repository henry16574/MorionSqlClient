using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.IO;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;
using Serilog.Core;
using Serilog.Events;

namespace Morion.SqlClient.AndroidSmoke;

/// <summary>供 Android <c>SqlBulkCopy</c> 與 TVP 測試使用之 <c>[SqlRowSource]</c> 資料列。</summary>
[SqlRowSource(TableName = "dbo.BulkItems")]
public sealed class AndroidBulkItemRow
{
    [SqlColumn(Order = 0)]
    public int Id { get; set; }

    [SqlColumn("ItemCode", Order = 1)]
    public string Code { get; set; } = string.Empty;

    [SqlColumn(Order = 2)]
    public decimal Amount { get; set; }

    [SqlColumn(Order = 3)]
    public string? Note { get; set; }

    [SqlColumn(Order = 4)]
    public bool Flag { get; set; }
}

/// <summary>供 Android <c>[SqlUdt]</c> <see cref="IBinarySerialize"/> 測試使用之座標型別。</summary>
[SqlUdt(SqlName = "dbo.GeoPoint", Format = Format.UserDefined, MaxByteSize = 16, IsByteOrdered = true)]
public struct AndroidGeoPoint : IBinarySerialize, INullable
{
    private bool _isNull;

    public int X { get; set; }
    public int Y { get; set; }

    public AndroidGeoPoint(int x, int y)
    {
        X = x;
        Y = y;
        _isNull = false;
    }

    public bool IsNull => _isNull;

    public static AndroidGeoPoint Null => new() { _isNull = true };

    public void Read(BinaryReader r)
    {
        _isNull = r.ReadBoolean();
        if (!_isNull)
        {
            X = r.ReadInt32();
            Y = r.ReadInt32();
        }
    }

    public void Write(BinaryWriter w)
    {
        w.Write(_isNull);
        if (!_isNull)
        {
            w.Write(X);
            w.Write(Y);
        }
    }
}

/// <summary>供 Android <c>Format.Native</c> UDT 測試使用之原生序列化型別。</summary>
[SqlUserDefinedType(Format.Native, IsByteOrdered = true)]
public struct AndroidNativePair : INullable
{
    public int First;
    public double Second;

    public bool IsNull => false;

    public static AndroidNativePair Null => default;
}

/// <summary>供 Android Micro-ORM Interceptor 測試使用之標準 DTO。</summary>
public sealed class AndroidOrmItem
{
    public int Id { get; set; }

    [SqlColumn("ItemCode")]
    public string Code { get; set; } = string.Empty;

    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public bool Flag { get; set; }
}

/// <summary>供 Android Micro-ORM <c>init</c> 屬性材質化測試使用之 DTO。</summary>
public sealed class AndroidOrmInitItem
{
    public int Id { get; init; }

    [SqlColumn("ItemCode")]
    public string Code { get; init; } = string.Empty;

    public decimal Amount { get; init; }
    public string? Note { get; init; }
    public bool Flag { get; init; }
}

/// <summary>供 Android Micro-ORM 聚合查詢測試使用之 DTO。</summary>
public sealed class AndroidScalarSummary
{
    public int RowCount { get; set; }
    public decimal TotalAmount { get; set; }
}

/// <summary>供 Android SQL Server 2025 原生 JSON 與 VECTOR 查詢測試使用之 DTO。</summary>
public sealed class AndroidAiDocDto
{
    public SqlJson DocJson { get; set; } = SqlJson.Null;
    public SqlVector<float> Emb { get; set; }
}

/// <summary>將 <see cref="AndroidBulkItemRow"/> 轉換為 <see cref="SqlDataRecord"/> 串流以驗證 TVP。</summary>
internal static class AndroidTvpHelper
{
    private static readonly SqlMetaData[] s_schema =
    {
        new("Id", SqlDbType.Int),
        new("ItemCode", SqlDbType.NVarChar, 50),
        new("Amount", SqlDbType.Decimal, 18, 4),
        new("Note", SqlDbType.NVarChar, 200),
        new("Flag", SqlDbType.Bit),
    };

    internal static IEnumerable<SqlDataRecord> ToSqlDataRecords(IEnumerable<AndroidBulkItemRow> rows)
    {
        foreach (AndroidBulkItemRow row in rows)
        {
            var rec = new SqlDataRecord(s_schema);
            rec.SetInt32(0, row.Id);
            rec.SetString(1, row.Code);
            rec.SetDecimal(2, row.Amount);
            if (row.Note is null) rec.SetDBNull(3); else rec.SetString(3, row.Note);
            rec.SetBoolean(4, row.Flag);
            yield return rec;
        }
    }
}

/// <summary>記憶體內 Serilog Sink，用於驗證 Android 環境下驅動層內部日誌事件確實觸發。</summary>
internal sealed class AndroidInMemorySerilogSink : ILogEventSink
{
    private int _sqlEvents;

    internal ConcurrentQueue<LogEvent> Events { get; } = new();

    internal int SqlClientEventCount => _sqlEvents;

    public void Emit(LogEvent logEvent)
    {
        Events.Enqueue(logEvent);
        if (logEvent.Properties.TryGetValue("SourceContext", out LogEventPropertyValue? sc) &&
            sc.ToString().Contains("Microsoft.Data.SqlClient", StringComparison.Ordinal))
        {
            System.Threading.Interlocked.Increment(ref _sqlEvents);
        }
    }
}
