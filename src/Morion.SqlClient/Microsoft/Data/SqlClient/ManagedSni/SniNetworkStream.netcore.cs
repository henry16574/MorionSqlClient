// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// This class extends NetworkStream to customize stream behavior for Managed SNI implementation.
    /// </summary>
    internal sealed class SniNetworkStream : NetworkStream
    {
        private readonly ConcurrentQueueSemaphore _writeAsyncSemaphore;
        private readonly ConcurrentQueueSemaphore _readAsyncSemaphore;

        public SniNetworkStream(Socket socket, bool ownsSocket) : base(socket, ownsSocket)
        {
            _writeAsyncSemaphore = new ConcurrentQueueSemaphore(1);
            _readAsyncSemaphore = new ConcurrentQueueSemaphore(1);
        }
        
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.IsCancellationRequested && _readAsyncSemaphore.TryWaitSync())
            {
                try
                {
                    ValueTask<int> vt = base.ReadAsync(buffer, cancellationToken);
                    if (vt.IsCompletedSuccessfully)
                    {
                        int read = vt.Result;
                        _readAsyncSemaphore.Release();
                        return new ValueTask<int>(read);
                    }
                    return CompleteReadAsync(vt);
                }
                catch (Exception e)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while reading data: {0}", args0: e?.Message);
                    _readAsyncSemaphore.Release();
                    throw;
                }
            }

            return ReadAsyncSlow(buffer, cancellationToken);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<int> CompleteReadAsync(ValueTask<int> vt)
        {
            try
            {
                return await vt.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while reading data: {0}", args0: e?.Message);
                throw;
            }
            finally
            {
                _readAsyncSemaphore.Release();
            }
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<int> ReadAsyncSlow(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await _readAsyncSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while reading data: {0}", args0: e?.Message);
                throw;
            }
            finally
            {
                _readAsyncSemaphore.Release();
            }
        }

        // Prevent synchronous Write and WriteAsync collisions by sharing _writeAsyncSemaphore.
        public override void Write(byte[] buffer, int offset, int count)
        {
            _writeAsyncSemaphore.Wait();
            try
            {
                base.Write(buffer, offset, count);
            }
            finally
            {
                _writeAsyncSemaphore.Release();
            }
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _writeAsyncSemaphore.Wait();
            try
            {
                base.Write(buffer);
            }
            finally
            {
                _writeAsyncSemaphore.Release();
            }
        }

        // Prevent the WriteAsync collisions by running the task in a Semaphore Slim
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return WriteAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!cancellationToken.IsCancellationRequested && _writeAsyncSemaphore.TryWaitSync())
            {
                try
                {
                    ValueTask vt = base.WriteAsync(buffer, cancellationToken);
                    if (vt.IsCompletedSuccessfully)
                    {
                        vt.GetAwaiter().GetResult();
                        _writeAsyncSemaphore.Release();
                        return ValueTask.CompletedTask;
                    }
                    return CompleteWriteAsync(vt);
                }
                catch (Exception e)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while writing data: {0}", args0: e?.Message);
                    _writeAsyncSemaphore.Release();
                    throw;
                }
            }

            return WriteAsyncSlow(buffer, cancellationToken);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask CompleteWriteAsync(ValueTask vt)
        {
            try
            {
                await vt.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while writing data: {0}", args0: e?.Message);
                throw;
            }
            finally
            {
                _writeAsyncSemaphore.Release();
            }
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        private async ValueTask WriteAsyncSlow(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            await _writeAsyncSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await base.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNetworkStream), EventType.ERR, "Internal Exception occurred while writing data: {0}", args0: e?.Message);
                throw;
            }
            finally
            {
                _writeAsyncSemaphore.Release();
            }
        }
    }
}

#endif
