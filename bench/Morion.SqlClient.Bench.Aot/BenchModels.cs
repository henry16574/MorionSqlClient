using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.SqlServer.Server;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

#if !OFFICIAL_SQLCLIENT
[SqlUdt(SqlName = "dbo.BenchGeoUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct BenchGeoUdt : IBinarySerialize
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public int Alt { get; set; }
    public static BenchGeoUdt Null => new();
    public void Read(BinaryReader r) { Lat = r.ReadDouble(); Lon = r.ReadDouble(); Alt = r.ReadInt32(); }
    public void Write(BinaryWriter w) { w.Write(Lat); w.Write(Lon); w.Write(Alt); }
}

[SqlUserDefinedType(Format.Native, Name = "dbo.BenchNativePair", IsFixedLength = true)]
public struct BenchNativePair
{
    public int Sequence;
    public long Cents;
}

[SqlRowSource(TableName = "dbo.BenchBulkTarget")]
#endif
public sealed class BenchOrderRow
{
#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 0)]
#endif
    public int OrderId { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn("OrderCode", Order = 1)]
#endif
    public string Code { get; set; } = string.Empty;

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 2)]
#endif
    public decimal TotalAmount { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 3)]
#endif
    public DateTime CreatedAt { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 4)]
#endif
    public bool IsPaid { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 5)]
#endif
    public string? Memo { get; set; }
}

internal static class BenchDataFactory
{
    private static readonly SqlMetaData[] s_tvpMeta =
    {
        new("OrderId", SqlDbType.Int),
        new("OrderCode", SqlDbType.NVarChar, 40),
        new("TotalAmount", SqlDbType.Decimal, 18, 2),
        new("CreatedAt", SqlDbType.DateTime2),
        new("IsPaid", SqlDbType.Bit),
        new("Memo", SqlDbType.NVarChar, 100),
    };

    internal static List<BenchOrderRow> BuildRows(int count)
    {
        var list = new List<BenchOrderRow>(count);
        var baseDt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Unspecified);
        for (int i = 1; i <= count; i++)
        {
            list.Add(new BenchOrderRow
            {
                OrderId = i,
                Code = $"ORD-{i:D6}",
                TotalAmount = Math.Round(i * 1.25m, 2),
                CreatedAt = baseDt.AddMinutes(i),
                IsPaid = (i % 3 != 0),
                Memo = (i % 4 == 0) ? null : $"Memo-{i:D5}",
            });
        }
        return list;
    }

    internal static List<SqlDataRecord> BuildTvpRecords(IReadOnlyList<BenchOrderRow> rows)
    {
        var records = new List<SqlDataRecord>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            BenchOrderRow row = rows[i];
            var r = new SqlDataRecord(s_tvpMeta);
            r.SetInt32(0, row.OrderId);
            r.SetString(1, row.Code);
            r.SetDecimal(2, row.TotalAmount);
            r.SetDateTime(3, row.CreatedAt);
            r.SetBoolean(4, row.IsPaid);
            if (row.Memo is null) r.SetDBNull(5); else r.SetString(5, row.Memo);
            records.Add(r);
        }
        return records;
    }

    internal static DbDataReader CreateOrderReader(IReadOnlyList<BenchOrderRow> rows)
    {
#if !OFFICIAL_SQLCLIENT
        return rows.ToSqlDataReader();
#else
        return new OfficialOrderDataReader(rows);
#endif
    }

#if OFFICIAL_SQLCLIENT
    internal static DataTable BuildOrderDataTable(IReadOnlyList<BenchOrderRow> rows)
    {
        var dt = new DataTable("DemoOrders") { Locale = CultureInfo.InvariantCulture };
        dt.Columns.Add("OrderId", typeof(int));
        dt.Columns.Add("OrderCode", typeof(string));
        dt.Columns.Add("TotalAmount", typeof(decimal));
        dt.Columns.Add("CreatedAt", typeof(DateTime));
        dt.Columns.Add("IsPaid", typeof(bool));
        dt.Columns.Add("Memo", typeof(string));
        for (int i = 0; i < rows.Count; i++)
        {
            BenchOrderRow row = rows[i];
            dt.Rows.Add(row.OrderId, row.Code, row.TotalAmount, row.CreatedAt, row.IsPaid, (object?)row.Memo ?? DBNull.Value);
        }
        return dt;
    }

    private sealed class OfficialOrderDataReader : DbDataReader
    {
        private static readonly Task<bool> s_trueTask = Task.FromResult(true);
        private static readonly Task<bool> s_falseTask = Task.FromResult(false);
        private readonly IReadOnlyList<BenchOrderRow> _rows;
        private int _index = -1;
        private bool _closed;

        internal OfficialOrderDataReader(IReadOnlyList<BenchOrderRow> rows) => _rows = rows;

        public override int Depth => 0;
        public override int FieldCount => 6;
        public override bool HasRows => _rows.Count > 0;
        public override bool IsClosed => _closed;
        public override int RecordsAffected => -1;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));

        public override bool Read() => !_closed && ++_index < _rows.Count;
        public override Task<bool> ReadAsync(CancellationToken ct) => Read() ? s_trueTask : s_falseTask;
        public override bool NextResult() => false;
        public override void Close() => _closed = true;
        protected override void Dispose(bool disposing) => _closed = true;

        public override bool IsDBNull(int ordinal) => ordinal == 5 && _rows[_index].Memo is null;

        public override object GetValue(int ordinal)
        {
            BenchOrderRow r = _rows[_index];
            return ordinal switch
            {
                0 => r.OrderId,
                1 => r.Code,
                2 => r.TotalAmount,
                3 => r.CreatedAt,
                4 => r.IsPaid,
                5 => (object?)r.Memo ?? DBNull.Value,
                _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
            };
        }

        public override int GetValues(object[] values)
        {
            for (int i = 0; i < 6; i++) values[i] = GetValue(i);
            return 6;
        }

        public override string GetName(int ordinal) => ordinal switch
        {
            0 => "OrderId",
            1 => "OrderCode",
            2 => "TotalAmount",
            3 => "CreatedAt",
            4 => "IsPaid",
            5 => "Memo",
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };

        public override int GetOrdinal(string name) => name.ToLowerInvariant() switch
        {
            "orderid" => 0,
            "ordercode" => 1,
            "totalamount" => 2,
            "createdat" => 3,
            "ispaid" => 4,
            "memo" => 5,
            _ => throw new IndexOutOfRangeException(name),
        };

        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        public override Type GetFieldType(int ordinal) => ordinal switch
        {
            0 => typeof(int),
            1 => typeof(string),
            2 => typeof(decimal),
            3 => typeof(DateTime),
            4 => typeof(bool),
            5 => typeof(string),
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };

        public override string GetDataTypeName(int ordinal) => ordinal switch
        {
            0 => "int",
            1 => "nvarchar",
            2 => "decimal",
            3 => "datetime2",
            4 => "bit",
            5 => "nvarchar",
            _ => throw new ArgumentOutOfRangeException(nameof(ordinal)),
        };

        public override bool GetBoolean(int i) => (bool)GetValue(i);
        public override byte GetByte(int i) => (byte)GetValue(i);
        public override long GetBytes(int i, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int i) => (char)GetValue(i);
        public override long GetChars(int i, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override DateTime GetDateTime(int i) => (DateTime)GetValue(i);
        public override decimal GetDecimal(int i) => (decimal)GetValue(i);
        public override double GetDouble(int i) => (double)GetValue(i);
        public override float GetFloat(int i) => (float)GetValue(i);
        public override Guid GetGuid(int i) => (Guid)GetValue(i);
        public override short GetInt16(int i) => (short)GetValue(i);
        public override int GetInt32(int i) => (int)GetValue(i);
        public override long GetInt64(int i) => (long)GetValue(i);
        public override string GetString(int i) => (string)GetValue(i);
        public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
    }
#endif
}
