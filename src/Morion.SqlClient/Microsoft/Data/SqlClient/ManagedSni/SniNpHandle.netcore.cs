// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// Named Pipe connection handle
    /// </summary>
    internal sealed class SniNpHandle : SniPhysicalHandle
    {
        internal const string DefaultPipePath = @"sql\query"; // e.g. \\HOSTNAME\pipe\sql\query
        // private const int MAX_PIPE_INSTANCES = 255; // TODO: Investigate pipe instance limit.

        private readonly string _targetServer;
        private readonly Lock _handleLock = new();
        private readonly Lock _sendSync;
        private readonly string _hostNameInCertificate;
        private readonly string _serverCertificateFilename;
        private readonly bool _tlsFirst;
        private Stream _stream;
        private NamedPipeClientStream _pipeStream;
        private Win32OverlappedPipeTransport _win32Transport;
        private int _disposed;
        private SslOverTdsStream _sslOverTdsStream;
        private SslStream _sslStream;
        private SniAsyncCallback _receiveCallback;
        private SniAsyncCallback _sendCallback;
        private bool _validateCert = true;
        private readonly uint _status = TdsEnums.SNI_UNINITIALIZED;
        private int _bufferSize = TdsEnums.DEFAULT_LOGIN_PACKET_SIZE;
        private readonly Guid _connectionId = Guid.NewGuid();

        public SniNpHandle(string serverName, string pipeName, TimeoutTimer timeout, bool tlsFirst, string hostNameInCertificate, string serverCertificateFilename)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Setting server name = {1}, pipe name = {2}", args0: _connectionId, args1: serverName, args2: pipeName);

                _sendSync = new Lock();
                _targetServer = serverName;
                _tlsFirst = tlsFirst;
                _hostNameInCertificate = hostNameInCertificate;
                _serverCertificateFilename = serverCertificateFilename;
                Stream baseStream = null;
                try
                {
                    if (timeout.IsInfinite)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Setting server name = {1}, pipe name = {2}. Connecting with infinite timeout.", args0: _connectionId, args1: serverName, args2: pipeName);
                    }
                    else
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Setting server name = {1}, pipe name = {2}. Connecting within the {3} specified milliseconds.", args0: _connectionId, args1: serverName, args2: pipeName, args3: timeout.MillisecondsRemainingInt);
                    }

                    Exception connectEx = null;
                    if (OperatingSystem.IsWindows() && Win32OverlappedPipeTransport.TryConnect(serverName, pipeName, timeout, _connectionId, out _win32Transport, out connectEx))
                    {
                        baseStream = _win32Transport.Stream;
                    }
                    else
                    {
                        if (connectEx != null)
                        {
                            throw connectEx;
                        }

                        _pipeStream = new NamedPipeClientStream(serverName, pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.WriteThrough);
                        _pipeStream.Connect(timeout.IsInfinite ? Timeout.Infinite : timeout.MillisecondsRemainingInt);
                        if (!_pipeStream.IsConnected || !_pipeStream.CanWrite || !_pipeStream.CanRead)
                        {
                            SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnOpenFailedError, Strings.SNI_ERROR_40);
                            CleanupConstructorResources();
                            _status = TdsEnums.SNI_ERROR;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Pipe Stream not operational. Error Code 1 Exception = {1}", args0: _connectionId, args1: Strings.SNI_ERROR_1);
                            return;
                        }
                        baseStream = _pipeStream;
                    }
                }
                catch (TimeoutException te)
                {
                    SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.ConnOpenFailedError, te);
                    CleanupConstructorResources();
                    _status = TdsEnums.SNI_ERROR;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Connection Timed out. Error Code 1 Exception = {1}", args0: _connectionId, args1: te?.Message);
                    return;
                }
                catch (IOException ioe)
                {
                    SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.ConnOpenFailedError, ioe);
                    CleanupConstructorResources();
                    _status = TdsEnums.SNI_ERROR;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IO Exception occurred. Error Code 1 Exception = {1}", args0: _connectionId, args1: ioe?.Message);
                    return;
                }

                Stream stream = baseStream;

                if (!_tlsFirst)
                {
                    _sslOverTdsStream = new SslOverTdsStream(baseStream, _connectionId);
                    stream = _sslOverTdsStream;
                }
                _sslStream = new SniSslStream(stream, true);

                _stream = baseStream;
                _status = TdsEnums.SNI_SUCCESS;
            }
        }

        public override Guid ConnectionId => _connectionId;

        public override uint Status => _status;

        internal override bool SupportsDirectIo => !_isMarsLowerHandle;
        protected override bool PreferPinnedMarsPackets => OperatingSystem.IsWindows() && _win32Transport is not null;

        internal override uint ReceiveDirect(Span<byte> destination, int timeoutInMilliseconds, out int bytesRead)
        {
            lock (_handleLock)
            {
                bytesRead = 0;
                Stream stream = _stream;
                if (stream is null)
                {
                    ObjectDisposedException ode = new ObjectDisposedException(nameof(SniNpHandle));
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                }

                if (timeoutInMilliseconds == 0 || timeoutInMilliseconds < Timeout.Infinite)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Error 258, Timeout error occurred.", args0: _connectionId);
                    SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                    return TdsEnums.SNI_WAIT_TIMEOUT;
                }

                int maxRead = Math.Min(destination.Length, _bufferSize);
                if (OperatingSystem.IsWindows() && _win32Transport is not null && ReferenceEquals(stream, _win32Transport.Stream))
                {
                    return _win32Transport.ReceiveDirect(destination, maxRead, timeoutInMilliseconds, out bytesRead);
                }

                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        _win32Transport?.SetSyncReadTimeout(timeoutInMilliseconds);
                    }

                    bytesRead = stream.Read(destination.Slice(0, maxRead));
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Read directly into destination span, bytesRead {1}", args0: _connectionId, args1: bytesRead);

                    if (bytesRead == 0)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, No data read from stream, connection was terminated.", args0: _connectionId);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                    }
                    return TdsEnums.SNI_SUCCESS;
                }
                catch (TimeoutException te)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Error 258, TimeoutException occurred: {1}.", args0: _connectionId, args1: te?.Message);
                    SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                    return TdsEnums.SNI_WAIT_TIMEOUT;
                }
                catch (ObjectDisposedException ode)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                }
                catch (IOException ioe)
                {
                    if (IsTimeoutException(ioe))
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred with Wait Timeout (error 258): {1}.", args0: _connectionId, args1: ioe?.Message);
                        SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
                }
                finally
                {
                    if (OperatingSystem.IsWindows())
                    {
                        _win32Transport?.ResetSyncReadTimeout();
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
                ObjectDisposedException ode = new ObjectDisposedException(nameof(SniNpHandle));
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
            }
            int maxRead = Math.Min(destination.Length, _bufferSize);
            if (OperatingSystem.IsWindows())
            {
                Win32OverlappedPipeTransport win32 = Volatile.Read(ref _win32Transport);
                if (win32 is not null && ReferenceEquals(stream, win32.Stream))
                {
                    try
                    {
                        return win32.ReceiveAsyncDirect(destination, maxRead, callback, _connectionId, out bytesRead);
                    }
                    catch (ObjectDisposedException ode)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                    }
                    catch (IOException ioe)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
                    }
                }
            }
            // Outside try/catch: TryReceiveAsyncDirectCore catches stream/awaiter errors and
            // schedules UnsafeOnCompleted outside try/catch.
            return TryReceiveAsyncDirectCore(stream, destination, maxRead, callback, SniProviders.NP_PROV, out bytesRead);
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
                        Stream stream = _stream ?? throw new ObjectDisposedException(nameof(SniNpHandle));
                        if (OperatingSystem.IsWindows())
                        {
                            Win32OverlappedPipeTransport win32 = Volatile.Read(ref _win32Transport);
                            if (win32 is not null && ReferenceEquals(stream, win32.Stream))
                            {
                                return win32.SendDirect(data);
                            }
                        }
                        stream.Write(data);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Direct data written to stream, length {1}", args0: _connectionId, args1: data.Length);
                        return TdsEnums.SNI_SUCCESS;
                    }
                    catch (ObjectDisposedException ode)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                    }
                    catch (IOException ioe)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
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
                var ode = new ObjectDisposedException(nameof(SniNpHandle));
                SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                return TdsEnums.SNI_ERROR;
            }

            if (OperatingSystem.IsWindows())
            {
                Win32OverlappedPipeTransport win32 = Volatile.Read(ref _win32Transport);
                if (win32 is not null && ReferenceEquals(stream, win32.Stream))
                {
                    return win32.SendAsyncDirect(buffer, length, callback, _connectionId);
                }
            }

            return TrySendAsyncDirectCore(stream, buffer, length, callback, SniProviders.NP_PROV);
        }

        private void CleanupConstructorResources()
        {
            if (_pipeStream != null)
            {
                try { _pipeStream.Dispose(); } catch (ObjectDisposedException) { }
                _pipeStream = null;
            }
            if (OperatingSystem.IsWindows())
            {
                _win32Transport?.Dispose();
            }
            _win32Transport = null;
        }

        public override SslProtocols ProtocolVersion =>
            _sslStream is { IsAuthenticated: true } sslStream ? sslStream.SslProtocol : base.ProtocolVersion;

        public override uint CheckConnection()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                Stream stream = _stream;
                if (stream is null || !stream.CanWrite || !stream.CanRead)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Cannot write or read to/from the stream", args0: _connectionId);
                    return TdsEnums.SNI_ERROR;
                }
                else
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Can read and write to/from stream.", args0: _connectionId);
                    return TdsEnums.SNI_SUCCESS;
                }
            }
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Abort underlying pipe transport before waiting on _handleLock so a sync write
            // waiting on a stalled async write (holding _handleLock) wakes up instead of deadlocking.
            if (OperatingSystem.IsWindows())
            {
                Volatile.Read(ref _win32Transport)?.Dispose();
            }
            try
            {
                Volatile.Read(ref _pipeStream)?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            lock (_handleLock)
            {
                if (_sslOverTdsStream != null)
                {
                    try { _sslOverTdsStream.Dispose(); } catch (ObjectDisposedException) { }
                    _sslOverTdsStream = null;
                }
                if (_sslStream != null)
                {
                    try { _sslStream.Dispose(); }
                    catch (ObjectDisposedException) { } // The SSL stream flushes the pipe it leaves open, which a handshake timeout has already closed.
                    _sslStream = null;
                }
                if (_pipeStream != null)
                {
                    try { _pipeStream.Dispose(); } catch (ObjectDisposedException) { }
                    _pipeStream = null;
                }
                if (OperatingSystem.IsWindows()) { _win32Transport?.Dispose(); }
                _win32Transport = null;
                _stream = null;
                DisposePool();
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, All streams disposed and references cleared.", args0: _connectionId);
            }
        }

        public override uint Receive(out SniPacket packet, int timeout)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                SniPacket errorPacket;
                lock (_handleLock)
                {
                    packet = null;
                    Stream stream = _stream;
                    if (stream is null)
                    {
                        ObjectDisposedException ode = new ObjectDisposedException(nameof(SniNpHandle));
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                        return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                    }

                    if (timeout == 0 || timeout < Timeout.Infinite)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Error 258, Timeout error occurred.", args0: _connectionId);
                        SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }

                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            _win32Transport?.SetSyncReadTimeout(timeout);
                        }

                        packet = RentPacket(headerSize: 0, dataSize: _bufferSize);
                        packet.ReadFromStream(stream);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Rented and read packet, dataLeft {1}", args0: _connectionId, args1: packet?.DataLeft);

                        if (packet.Length == 0)
                        {
                            errorPacket = packet;
                            packet = null;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Packet length found 0, connection was terminated.", args0: _connectionId);
                            return ReportErrorAndReleasePacket(errorPacket, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        }
                    }
                    catch (TimeoutException te)
                    {
                        errorPacket = packet;
                        packet = null;
                        if (errorPacket != null)
                        {
                            ReturnPacket(errorPacket);
                        }
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, Error 258, TimeoutException occurred: {1}.", args0: _connectionId, args1: te?.Message);
                        SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }
                    catch (ObjectDisposedException ode)
                    {
                        errorPacket = packet;
                        packet = null;
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                        return ReportErrorAndReleasePacket(errorPacket, ode);
                    }
                    catch (IOException ioe)
                    {
                        errorPacket = packet;
                        packet = null;
                        if (IsTimeoutException(ioe))
                        {
                            if (errorPacket != null)
                            {
                                ReturnPacket(errorPacket);
                            }
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred with Wait Timeout (error 258): {1}.", args0: _connectionId, args1: ioe?.Message);
                            SniCommon.ReportSNIError(SniProviders.NP_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                            return TdsEnums.SNI_WAIT_TIMEOUT;
                        }
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                        return ReportErrorAndReleasePacket(errorPacket, ioe);
                    }
                    finally
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            _win32Transport?.ResetSyncReadTimeout();
                        }
                    }
                    return TdsEnums.SNI_SUCCESS;
                }
            }
        }

        public override uint ReceiveAsync(ref SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                packet = RentPacket(headerSize: 0, dataSize: _bufferSize);
                packet.SetAsyncIOCompletionCallback(_receiveCallback);
                // Capture once: Dispose can clear the field while a MARS receive is re-armed.
                Stream stream = _stream;
                if (stream is null)
                {
                    SniPacket errorPacket = packet;
                    packet = null;
                    ObjectDisposedException ode = new ObjectDisposedException(nameof(SniNpHandle));
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                    return ReportErrorAndReleasePacket(errorPacket, ode);
                }
                if (OperatingSystem.IsWindows())
                {
                    Win32OverlappedPipeTransport win32 = Volatile.Read(ref _win32Transport);
                    if (win32 is not null && ReferenceEquals(stream, win32.Stream) && packet.IsPinnedBuffer)
                    {
                        try
                        {
                            uint win32Status = win32.ReceivePacketAsync(packet, _bufferSize, _receiveCallback);
                            if (win32Status is TdsEnums.SNI_SUCCESS or TdsEnums.SNI_SUCCESS_IO_PENDING) return win32Status;
                            ReturnPacket(packet);
                            packet = null;
                            return win32Status;
                        }
                        catch (ObjectDisposedException ode)
                        {
                            SniPacket errorPacket = packet;
                            packet = null;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                            return ReportErrorAndReleasePacket(errorPacket, ode);
                        }
                        catch (IOException ioe)
                        {
                            SniPacket errorPacket = packet;
                            packet = null;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                            return ReportErrorAndReleasePacket(errorPacket, ioe);
                        }
                    }
                }
                // Outside try/catch: TryReadFromStreamAsync catches all stream/awaiter errors and
                // invokes UnsafeOnCompleted outside try/catch to avoid double ReturnPacket / DecrementPendingCallbacks.
                if (packet.TryReadFromStreamAsync(stream, SniProviders.NP_PROV, allowSyncCompletion: true, out uint syncStatus))
                {
                    if (syncStatus == TdsEnums.SNI_SUCCESS) return TdsEnums.SNI_SUCCESS;
                    ReturnPacket(packet);
                    packet = null;
                    return syncStatus;
                }
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }
        }

        public override uint Send(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                bool releaseLock = false;
                try
                {
                    // Out-of-band attention packets must bypass the normal lock so ongoing operations can cancel.
                    if (packet.IsOutOfBand) { releaseLock = _handleLock.TryEnter(); }
                    else { _handleLock.Enter(); releaseLock = true; }

                    // Serialize standard and out-of-band writes so frame bytes never interleave.
                    lock (_sendSync)
                    {
                        try
                        {
                            Stream stream = _stream;
                            if (stream is null)
                            {
                                return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, new ObjectDisposedException(nameof(SniNpHandle)));
                            }
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Packet writing to stream, dataLeft {1}", args0: _connectionId, args1: packet?.DataLeft);
                            packet.WriteToStream(stream);
                            return TdsEnums.SNI_SUCCESS;
                        }
                        catch (ObjectDisposedException ode)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}.", args0: _connectionId, args1: ode?.Message);
                            return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                        }
                        catch (IOException ioe)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, IOException occurred: {1}.", args0: _connectionId, args1: ioe?.Message);
                            return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
                        }
                    }
                }
                finally
                {
                    if (releaseLock)
                    {
                        _handleLock.Exit();
                    }
                }
            }
        }

        public override uint SendAsync(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Packet writing to stream, dataLeft {1}", args0: _connectionId, args1: packet?.DataLeft);
                Stream stream = _stream;
                if (stream is null)
                {
                    var ode = new ObjectDisposedException(nameof(SniNpHandle));
                    SniLoadHandle.LastError = new SniError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ode);
                    return TdsEnums.SNI_ERROR;
                }
                if (OperatingSystem.IsWindows())
                {
                    Win32OverlappedPipeTransport win32 = Volatile.Read(ref _win32Transport);
                    if (win32 is not null && ReferenceEquals(stream, win32.Stream) && packet.IsPinnedBuffer)
                        return win32.SendPacketAsync(packet, _sendCallback);
                }
                return packet.TryWriteToStreamAsync(stream, _sendCallback, SniProviders.NP_PROV, allowSyncCompletion: true);
            }
        }

        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback)
        {
            _receiveCallback = receiveCallback;
            _sendCallback = sendCallback;
        }

        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken)
        {
            if (OperatingSystem.IsWindows())
            {
                _win32Transport?.ResetSyncReadTimeout();
            }
            using (SqlClientSNIEventScope.Create(nameof(SniNpHandle)))
            {
                _validateCert = (options & TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE) != 0;

                // Cleared when this method returns, so a callback that runs late cannot write to the
                // connection attempt's accumulator.
                EncryptionInfoAccumulator handshakeEncryptionInfo = encryptionInfo;
                try
                {
                    // The handshake reads block on the pipe, so closing the transport is what bounds them.
                    Stream transportStream = (OperatingSystem.IsWindows() && _win32Transport is not null) ? _win32Transport.Stream : _pipeStream;
                    using (cancellationToken.UnsafeRegister(static stream => ((Stream)stream).Dispose(), transportStream))
                    {
                        // TODO: Resolve whether to send _serverNameIndication or _targetServer. _serverNameIndication currently results in error. Why?
                        AuthenticateAsClient(_sslStream, _targetServer, _tlsFirst,
                            (sender, certificate, chain, policyErrors) => ValidateServerCertificate(
                                sender, certificate, chain, policyErrors, handshakeEncryptionInfo));
                    }
                    // A timeout landing after the handshake but before the registration ended has already closed the transport.
                    cancellationToken.ThrowIfCancellationRequested();
                    SniCommon.CaptureNegotiatedTlsParameters(handshakeEncryptionInfo, _sslStream);
                    if (_sslOverTdsStream is not null)
                    {
                        _sslOverTdsStream.FinishHandshake();
                    }
                }
                catch (Exception e) when (cancellationToken.IsCancellationRequested)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, TLS handshake did not complete within the connection timeout: {1}", args0: ConnectionId, args1: e.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, (int)TdsEnums.SNI_WAIT_TIMEOUT, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                }
                catch (AuthenticationException aue)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, AuthenticationException message = {1}.", args0: ConnectionId, args1: aue?.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, aue);
                }
                catch (InvalidOperationException ioe)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.ERR, "Connection Id {0}, InvalidOperationException message = {1}.", args0: ConnectionId, args1: ioe?.Message);
                    return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, ioe);
                }
                finally
                {
                    handshakeEncryptionInfo = null;
                }
                _stream = _sslStream;
                return TdsEnums.SNI_SUCCESS;
            }
        }

        public override void DisableSsl()
        {
            _sslStream?.Dispose();
            _sslStream = null;
            _sslOverTdsStream?.Dispose();
            _sslOverTdsStream = null;

            _stream = (OperatingSystem.IsWindows() && _win32Transport is not null) ? _win32Transport.Stream : _pipeStream;
        }

        /// <summary>
        /// Validate server certificate
        /// </summary>
        /// <param name="sender">Sender object</param>
        /// <param name="serverCertificate">X.509 certificate</param>
        /// <param name="chain">X.509 chain</param>
        /// <param name="policyErrors">Policy errors</param>
        /// <returns>true if valid</returns>
        private bool ValidateServerCertificate(object sender, X509Certificate serverCertificate, X509Chain chain, SslPolicyErrors policyErrors, EncryptionInfoAccumulator encryptionInfo)
        {
            using var _ = SqlClientSNIEventScope.Create(nameof(SniNpHandle));
            ServerCertificateVerdict verdict = default;
            try
            {
                if (!_validateCert)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Certificate validation not requested.", args0: ConnectionId);
                    return true;
                }

                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Proceeding to SSL certificate validation.", args0: ConnectionId);
                return SniCommon.ValidateSslServerCertificate(_connectionId, _targetServer, _hostNameInCertificate, serverCertificate, _serverCertificateFilename, policyErrors, chain, ref verdict);
            }
            finally
            {
                // Recorded for both outcomes (including when validation is bypassed) so that a failed
                // handshake still reports what was observed.
                if (encryptionInfo is not null && sender is SslStream sslStream)
                {
                    SniCommon.RecordTlsHandshake(encryptionInfo, sslStream, serverCertificate, verdict);
                }
            }
        }

        /// <summary>
        /// Set buffer size
        /// </summary>
        /// <param name="bufferSize">Buffer size</param>
        public override void SetBufferSize(int bufferSize)
        {
            _bufferSize = bufferSize;
        }

        private static bool IsTimeoutException(Exception ex)
        {
            for (Exception current = ex; current is not null; current = current.InnerException)
            {
                if (current is TimeoutException)
                {
                    return true;
                }
            }
            return false;
        }

        private uint ReportErrorAndReleasePacket(SniPacket packet, Exception sniException)
        {
            if (packet != null)
            {
                ReturnPacket(packet);
            }
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Packet returned, error occurred: {1}", args0: ConnectionId, args1: sniException?.Message);
            return SniCommon.ReportSNIError(SniProviders.NP_PROV, SniCommon.InternalExceptionError, sniException);
        }

        private uint ReportErrorAndReleasePacket(SniPacket packet, int nativeError, uint sniError, string errorMessage)
        {
            if (packet != null)
            {
                ReturnPacket(packet);
            }
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniNpHandle), EventType.INFO, "Connection Id {0}, Packet returned, error occurred: {1}", args0: ConnectionId, args1: errorMessage);
            return SniCommon.ReportSNIError(SniProviders.NP_PROV, nativeError, sniError, errorMessage);
        }

        #if DEBUG
        /// <summary>
        /// Test handle for killing underlying connection
        /// </summary>
        public override void KillConnection()
        {
            _pipeStream?.Dispose();
            _pipeStream = null;
            if (OperatingSystem.IsWindows()) { _win32Transport?.Dispose(); }
            _win32Transport = null;
        }
        #endif
    }
}

#endif
