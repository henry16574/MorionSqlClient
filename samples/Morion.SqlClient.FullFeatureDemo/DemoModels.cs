extern alias OfficialClient;

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;
using OfficialServer = OfficialClient::Microsoft.Data.SqlClient.Server;

namespace Morion.SqlClient.FullFeatureDemo;

[SqlUdt(SqlName = "dbo.GeoCoordUdt", Format = Format.UserDefined, MaxByteSize = 64, IsByteOrdered = true)]
public struct GeoCoordUdt : IBinarySerialize
{
    private bool _isNull;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int Altitude { get; set; }

    public GeoCoordUdt(double lat, double lon, int alt)
    {
        _isNull = false;
        Latitude = lat;
        Longitude = lon;
        Altitude = alt;
    }

    public static GeoCoordUdt Null => new() { _isNull = true };
    public bool IsNull => _isNull;

    public void Read(BinaryReader r)
    {
        _isNull = r.ReadBoolean();
        Latitude = r.ReadDouble();
        Longitude = r.ReadDouble();
        Altitude = r.ReadInt32();
    }

    public void Write(BinaryWriter w)
    {
        w.Write(_isNull);
        w.Write(Latitude);
        w.Write(Longitude);
        w.Write(Altitude);
    }
}

[SqlUserDefinedType(Format.Native, Name = "dbo.MoneyStampNative", IsFixedLength = true, IsByteOrdered = false)]
public struct MoneyStampNative
{
    public int Sequence;
    public long AmountCents;
}

[SqlRowSource(TableName = "dbo.DemoOrders")]
public sealed class DemoOrderRow
{
    [SqlColumn(Order = 0)]
    public int OrderId { get; set; }

    [SqlColumn("OrderCode", Order = 1)]
    public string Code { get; set; } = string.Empty;

    [SqlColumn(Order = 2)]
    public decimal TotalAmount { get; set; }

    [SqlColumn(Order = 3)]
    public string? Memo { get; set; }

    [SqlColumn(Order = 4)]
    public bool IsPaid { get; set; }

    [SqlColumnIgnore]
    public string InternalSecret { get; set; } = "IGNORED";
}

internal static class DemoTvpFactory
{
    private static readonly SqlMetaData[] s_aotSchema =
    {
        new("OrderId", SqlDbType.Int),
        new("OrderCode", SqlDbType.NVarChar, 40),
        new("TotalAmount", SqlDbType.Decimal, 18, 2),
        new("Memo", SqlDbType.NVarChar, 100),
        new("IsPaid", SqlDbType.Bit),
    };

    private static readonly OfficialServer.SqlMetaData[] s_offSchema =
    {
        new("OrderId", SqlDbType.Int),
        new("OrderCode", SqlDbType.NVarChar, 40),
        new("TotalAmount", SqlDbType.Decimal, 18, 2),
        new("Memo", SqlDbType.NVarChar, 100),
        new("IsPaid", SqlDbType.Bit),
    };

    internal static IEnumerable<SqlDataRecord> CreateAotTvpRecords(IEnumerable<DemoOrderRow> rows)
    {
        foreach (DemoOrderRow row in rows)
        {
            var r = new SqlDataRecord(s_aotSchema);
            r.SetInt32(0, row.OrderId);
            r.SetString(1, row.Code);
            r.SetDecimal(2, row.TotalAmount);
            if (row.Memo is null) r.SetDBNull(3); else r.SetString(3, row.Memo);
            r.SetBoolean(4, row.IsPaid);
            yield return r;
        }
    }

    internal static IEnumerable<OfficialServer.SqlDataRecord> CreateOfficialTvpRecords(IEnumerable<DemoOrderRow> rows)
    {
        foreach (DemoOrderRow row in rows)
        {
            var r = new OfficialServer.SqlDataRecord(s_offSchema);
            r.SetInt32(0, row.OrderId);
            r.SetString(1, row.Code);
            r.SetDecimal(2, row.TotalAmount);
            if (row.Memo is null) r.SetDBNull(3); else r.SetString(3, row.Memo);
            r.SetBoolean(4, row.IsPaid);
            yield return r;
        }
    }
}

internal sealed class DemoTcpPipeBridge : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal DemoTcpPipeBridge(string pipeName)
    {
        _pipeName = pipeName;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _loop = Task.Run(() => AcceptAsync(_cts.Token));
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => RelayAsync(tcp, ct), ct);
        }
    }

    private async Task RelayAsync(TcpClient tcp, CancellationToken ct)
    {
        using (tcp)
        await using (var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            try
            {
                tcp.NoDelay = true;
                await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
                NetworkStream net = tcp.GetStream();
                await Task.WhenAny(PipeCopyAsync(net, pipe, ct), PipeCopyAsync(pipe, net, ct)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore disconnect on teardown.
            }
        }
    }

    private static async Task PipeCopyAsync(Stream src, Stream dst, CancellationToken ct)
    {
        byte[] buf = new byte[16384];
        while (true)
        {
            int n = await src.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
