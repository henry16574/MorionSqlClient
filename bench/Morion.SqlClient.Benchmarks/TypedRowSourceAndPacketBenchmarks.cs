using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Morion.SqlClient;

namespace Morion.SqlClient.Benchmarks;

[SqlRowSource(TableName = "dbo.BenchBulkOrders")]
public sealed class BenchBulkOrderRow
{
    [SqlColumn(Order = 0)]
    public int OrderId { get; set; }

    [SqlColumn("OrderCode", Order = 1)]
    public string Code { get; set; } = string.Empty;

    [SqlColumn(Order = 2)]
    public decimal TotalAmount { get; set; }

    [SqlColumn(Order = 3)]
    public DateTime CreatedAt { get; set; }

    [SqlColumn(Order = 4)]
    public bool IsPaid { get; set; }
}

/// <summary>
/// 對照傳統 DataTableDataReader (object 裝箱) 與 Morion SourceGen [SqlRowSource] 零反射強型別 DbDataReader 逐列讀取吞吐量與託管配置。
/// </summary>
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
public class TypedRowSourceAndPacketBenchmarks
{
    private List<BenchBulkOrderRow> _rows = null!;
    private DataTable _dataTable = null!;
    private long _sink;

    [Params(64, 1024)]
    public int RowCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _rows = new List<BenchBulkOrderRow>(RowCount);
        _dataTable = new DataTable("BenchBulkOrders") { Locale = CultureInfo.InvariantCulture };
        _dataTable.Columns.Add("OrderId", typeof(int));
        _dataTable.Columns.Add("OrderCode", typeof(string));
        _dataTable.Columns.Add("TotalAmount", typeof(decimal));
        _dataTable.Columns.Add("CreatedAt", typeof(DateTime));
        _dataTable.Columns.Add("IsPaid", typeof(bool));

        var baseTime = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 1; i <= RowCount; i++)
        {
            var row = new BenchBulkOrderRow
            {
                OrderId = i,
                Code = $"ORD-{i:D6}",
                TotalAmount = i * 1.25m,
                CreatedAt = baseTime.AddSeconds(i),
                IsPaid = (i & 1) == 0
            };
            _rows.Add(row);
            _dataTable.Rows.Add(row.OrderId, row.Code, row.TotalAmount, row.CreatedAt, row.IsPaid);
        }

        // Pre-verify identical checksum across Baseline and Candidate before benchmarking
        if (DataTableReader_ScanTypedColumns() != Morion_SourceGenSqlRowSource_ScanTypedColumns())
        {
            throw new InvalidOperationException("Baseline and SourceGen SqlRowSource checksums diverged.");
        }
    }

    [Benchmark(Baseline = true)]
    public long DataTableReader_ScanTypedColumns()
    {
        using DataTableReader reader = _dataTable.CreateDataReader();
        long acc = 0;
        while (reader.Read())
        {
            acc += reader.GetInt32(0);
            acc += reader.GetString(1).Length;
            acc += (long)(reader.GetDecimal(2) * 100m);
            acc += reader.GetDateTime(3).Second;
            if (reader.GetBoolean(4))
            {
                acc++;
            }
        }

        Volatile.Write(ref _sink, acc);
        return acc;
    }

    [Benchmark]
    public long Morion_SourceGenSqlRowSource_ScanTypedColumns()
    {
        using DbDataReader reader = _rows.ToSqlDataReader();
        long acc = 0;
        while (reader.Read())
        {
            acc += reader.GetInt32(0);
            acc += reader.GetString(1).Length;
            acc += (long)(reader.GetDecimal(2) * 100m);
            acc += reader.GetDateTime(3).Second;
            if (reader.GetBoolean(4))
            {
                acc++;
            }
        }

        Volatile.Write(ref _sink, acc);
        return acc;
    }
}
