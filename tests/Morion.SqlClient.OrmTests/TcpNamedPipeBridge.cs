// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 輕量級本機 TCP Loopback 至 Windows Named Pipe 雙向橋接器，供測試 <c>SniTcpHandle</c> 與 <c>SocketDirectTransport</c>。
/// </summary>
internal sealed class TcpNamedPipeBridge : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    private TcpNamedPipeBridge(TcpListener listener, string pipeName)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(pipeName, _cts.Token));
    }

    /// <summary>取得本機監聽埠號。</summary>
    public int Port { get; }

    /// <summary>啟動橋接至指定本機 Named Pipe 名稱的 TCP Loopback 監聽器。</summary>
    public static TcpNamedPipeBridge Start(string pipeName)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new TcpNamedPipeBridge(listener, pipeName);
    }

    private async Task AcceptLoopAsync(string pipeName, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => PumpAsync(client, pipeName, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private static async Task PumpAsync(TcpClient client, string pipeName, CancellationToken ct)
    {
        using (client)
        using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            try
            {
                client.NoDelay = true;
                await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
                NetworkStream net = client.GetStream();
                Task t1 = PumpNetToPipeAsync(net, pipe, ct);
                Task t2 = pipe.CopyToAsync(net, 65536, ct);
                await Task.WhenAny(t1, t2).ConfigureAwait(false);
            }
            catch { }
        }
    }

    /// <summary>
    /// 以 TLS 紀錄、SMUX/MARS 或 TDS 封包為邊界逐框寫入具名管道，
    /// 避免 TCP 黏包導致 SQL Server <c>PIPE_TYPE_MESSAGE</c> 管道解析失敗（Error 4014）。
    /// </summary>
    private static async Task PumpNetToPipeAsync(NetworkStream net, NamedPipeClientStream pipe, CancellationToken ct)
    {
        byte[] buf = new byte[65536];
        while (await ReadExactAsync(net, buf, 0, 5, ct).ConfigureAwait(false))
        {
            int alreadyRead;
            int totalLen;
            if (buf[0] is >= 0x14 and <= 0x17 && buf[1] == 0x03)
            {
                alreadyRead = 5;
                totalLen = 5 + ((buf[3] << 8) | buf[4]);
            }
            else if (buf[0] == 0x53)
            {
                if (!await ReadExactAsync(net, buf, 5, 3, ct).ConfigureAwait(false))
                {
                    break;
                }
                alreadyRead = 8;
                totalLen = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4));
            }
            else
            {
                alreadyRead = 5;
                totalLen = (buf[2] << 8) | buf[3];
            }

            if (totalLen < alreadyRead)
            {
                break;
            }
            if (totalLen > buf.Length)
            {
                Array.Resize(ref buf, totalLen);
            }
            if (totalLen > alreadyRead && !await ReadExactAsync(net, buf, alreadyRead, totalLen - alreadyRead, ct).ConfigureAwait(false))
            {
                break;
            }

            await pipe.WriteAsync(buf.AsMemory(0, totalLen), ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + readTotal, count - readTotal), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }
            readTotal += n;
        }
        return true;
    }

    /// <summary>停止監聽並釋放資源。</summary>
    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
