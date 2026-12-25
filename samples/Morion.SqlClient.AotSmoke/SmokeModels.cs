using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlTypes;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

namespace Morion.SqlClient.AotSmoke;

[SqlUdt(SqlName = "dbo.GeoPoint", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoPoint : IBinarySerialize
{
    private bool _isNull;
    public int X { get; set; }
    public int Y { get; set; }

    public GeoPoint(int x, int y)
    {
        _isNull = false;
        X = x;
        Y = y;
    }

    public static GeoPoint Null => new GeoPoint { _isNull = true };
    public bool IsNull => _isNull;

    public void Read(BinaryReader r)
    {
        _isNull = r.ReadBoolean();
        X = r.ReadInt32();
        Y = r.ReadInt32();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(_isNull);
        w.Write(X);
        w.Write(Y);
    }
}

[SqlUserDefinedType(Format.Native, Name = "dbo.NativePair", IsFixedLength = true, IsByteOrdered = false)]
public struct NativePair
{
    public int First;
    public double Second;
}

[SqlRowSource(TableName = "dbo.BulkItems")]
public sealed class BulkItemRow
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

    [SqlColumnIgnore]
    public string SecretIgnoreMe { get; set; } = "IGNORED";
}

internal static class SmokeTvpHelper
{
    private static readonly SqlMetaData[] s_schema =
    {
        new SqlMetaData("Id", SqlDbType.Int),
        new SqlMetaData("ItemCode", SqlDbType.NVarChar, 50),
        new SqlMetaData("Amount", SqlDbType.Decimal, 18, 4),
        new SqlMetaData("Note", SqlDbType.NVarChar, 200),
        new SqlMetaData("Flag", SqlDbType.Bit),
    };

    internal static IEnumerable<SqlDataRecord> ToSqlDataRecords(IEnumerable<BulkItemRow> rows)
    {
        foreach (BulkItemRow row in rows)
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

public sealed record OrmSmokeItem(
    int Id,
    [property: SqlColumn("ItemCode")] string Code,
    decimal Amount,
    string? Note,
    bool Flag);

[SqlMap]
public sealed class OrmSmokeItemInit
{
    public required int Id { get; init; }

    [SqlColumn("ItemCode")]
    public required string Code { get; init; }

    public decimal Amount { get; init; }
    public string? Note { get; set; }
    public bool Flag { get; set; }
}

public sealed class OrmScalarSummary
{
    public int RowCount { get; set; }
    public decimal TotalAmount { get; set; }
}

public sealed record OrmAiDocDto(SqlJson DocJson, SqlVector<float> Emb);

[SqlMap]
public sealed class OrmGeoPlaceDto
{
    public int Id { get; set; }
    public GeoPoint Loc { get; set; } = new GeoPoint(9, 9);
    public GeoPoint? OptionalLoc { get; set; } = new GeoPoint(5, 5);
}

public sealed record OrmGeoPlaceRecord(int Id, GeoPoint Loc, GeoPoint? OptionalLoc);
