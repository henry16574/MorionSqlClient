// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    internal sealed partial class SniTcpHandle
    {
        internal override uint ReceiveDirect(Span<byte> destination, int timeoutInMilliseconds, out int bytesRead)
        {
            lock (_handleLock)
            {
                bytesRead = 0;

                if (_socket == null)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Socket is null.", args0: _connectionId);
                    return ReportTcpSNIError(0, SniCommon.ConnOpenFailedError, Strings.SNI_ERROR_10);
                }

                Stream stream = _stream;
                if (stream == null)
                {
                    return ReportTcpSNIError(new ObjectDisposedException(nameof(SniTcpHandle)));
                }

                SocketDirectTransport direct = _directTransport;
                if (direct != null && ReferenceEquals(stream, _tcpStream))
                {
                    int maxDirectRead = Math.Min(destination.Length, _bufferSize);
                    return direct.ReceiveDirect(destination, maxDirectRead, timeoutInMilliseconds, out bytesRead);
                }

                try
                {
                    if (timeoutInMilliseconds > 0)
                    {
                        _socket.ReceiveTimeout = timeoutInMilliseconds;
                    }
                    else if (timeoutInMilliseconds == -1)
                    {
                        _socket.ReceiveTimeout = Timeout.Infinite;
                    }
                    else
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Error 258, Timeout error occurred.", args0: _connectionId);
                        ReportTcpSNIError(0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }

                    int maxRead = Math.Min(destination.Length, _bufferSize);
                    bytesRead = stream.Read(destination.Slice(0, maxRead));
                    if (bytesRead == 0)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: _connectionId);
                        return ReportTcpSNIError(0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                    }

                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data read directly from stream synchronously", args0: _connectionId);
                    return TdsEnums.SNI_SUCCESS;
                }
                catch (ObjectDisposedException ode)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}", args0: _connectionId, args1: ode?.Message);
                    return ReportTcpSNIError(ode);
                }
                catch (SocketException se)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Socket exception occurred: {1}", args0: _connectionId, args1: se?.Message);
                    return ReportTcpSNIError(se);
                }
                catch (IOException ioe)
                {
                    uint errorCode = ReportTcpSNIError(ioe);
                    if (ioe.InnerException is SocketException socketException && socketException.SocketErrorCode == SocketError.TimedOut)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, IO exception occurred with Wait Timeout (error 258): {1}", args0: _connectionId, args1: ioe?.Message);
                        errorCode = TdsEnums.SNI_WAIT_TIMEOUT;
                    }

                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, IO exception occurred: {1}", args0: _connectionId, args1: ioe?.Message);
                    return errorCode;
                }
                finally
                {
                    const int resetTimeout = Timeout.Infinite;
                    if (_directTransport != null)
                    {
                        _directTransport.SyncResetReceiveTimeout();
                    }
                    else
                    {
                        try
                        {
                            _socket.ReceiveTimeout = resetTimeout;
                        }
                        catch (SocketException ex)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(
                                nameof(SniTcpHandle),
                                EventType.ERR,
                                "Connection Id {0}, Failed to reset socket receive timeout to {1}: {2}",
                                _connectionId,
                                resetTimeout,
                                ex.Message);
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }
                }
            }
        }

        internal override uint ReceiveAsyncDirect(byte[] destination, ISniDirectCallback callback, out int bytesRead)
        {
            bytesRead = 0;
            Stream stream = _stream;
            if (stream is null)
            {
                return ReportTcpSNIError(new ObjectDisposedException(nameof(SniTcpHandle)));
            }
            int maxRead = Math.Min(destination.Length, _bufferSize);
            SocketDirectTransport direct = _directTransport;
            if (direct != null && ReferenceEquals(stream, _tcpStream))
            {
                try
                {
                    return direct.ReceiveAsyncDirect(destination, maxRead, callback, out bytesRead);
                }
                catch (Exception e) when (e is ObjectDisposedException || e is SocketException || e is IOException)
                {
                    return ReportTcpSNIError(e);
                }
            }
            // Outside try/catch: TryReceiveAsyncDirectCore catches stream/awaiter exceptions and
            // invokes UnsafeOnCompleted outside try/catch so inline callback throws never double-decrement.
            return TryReceiveAsyncDirectCore(stream, destination, maxRead, callback, SniProviders.TCP_PROV, out bytesRead);
        }

        internal override uint SendDirect(ReadOnlySpan<byte> data)
        {
            _handleLock.Enter();
            try
            {
                lock (_sendSync)
                {
                    try
                    {
                        Stream stream = _stream ?? throw new ObjectDisposedException(nameof(SniTcpHandle));
                        SocketDirectTransport direct = _directTransport;
                        if (direct != null && ReferenceEquals(stream, _tcpStream))
                        {
                            return direct.SendDirect(data);
                        }
                        stream.Write(data);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data sent directly to stream synchronously", args0: _connectionId);
                        return TdsEnums.SNI_SUCCESS;
                    }
                    catch (ObjectDisposedException ode)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}", args0: _connectionId, args1: ode?.Message);
                        return ReportTcpSNIError(ode);
                    }
                    catch (SocketException se)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, SocketException occurred: {1}", args0: _connectionId, args1: se?.Message);
                        return ReportTcpSNIError(se);
                    }
                    catch (IOException ioe)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}", args0: _connectionId, args1: ioe?.Message);
                        return ReportTcpSNIError(ioe);
                    }
                }
            }
            finally
            {
                _handleLock.Exit();
            }
        }

        internal override uint SendAsyncDirect(byte[] buffer, int length, ISniDirectCallback callback)
        {
            Stream stream = _stream;
            if (stream is null)
            {
                var ode = new ObjectDisposedException(nameof(SniTcpHandle));
                SniLoadHandle.LastError = new SniError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, ode);
                return TdsEnums.SNI_ERROR;
            }

            SocketDirectTransport direct = _directTransport;
            if (direct != null && ReferenceEquals(stream, _tcpStream))
            {
                return direct.SendAsyncDirect(buffer, length, callback);
            }

            return TrySendAsyncDirectCore(stream, buffer, length, callback, SniProviders.TCP_PROV);
        }
    }
}

#endif
