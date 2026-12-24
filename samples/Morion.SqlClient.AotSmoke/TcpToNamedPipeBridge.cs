using System;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Morion.SqlClient.AotSmoke;

internal sealed class TcpToNamedPipeBridge : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    internal TcpToNamedPipeBridge(string pipeName)
    {
        _pipeName = pipeName;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            _ = Task.Run(() => RelayConnectionAsync(tcp, ct), ct);
        }
    }

    private async Task RelayConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        using (tcp)
        await using (var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            try
            {
                tcp.NoDelay = true;
                await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
                NetworkStream netStream = tcp.GetStream();
                Task up = CopyChunksAsync(netStream, pipe, ct);
                Task down = CopyChunksAsync(pipe, netStream, ct);
                await Task.WhenAny(up, down).ConfigureAwait(false);
            }
            catch
            {
                // Connection closed on shutdown or client reset.
            }
        }
    }

    private static async Task CopyChunksAsync(System.IO.Stream src, System.IO.Stream dst, CancellationToken ct)
    {
        byte[] buffer = new byte[16384];
        while (true)
        {
            int read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown cancellation.
        }
        _cts.Dispose();
    }
}
