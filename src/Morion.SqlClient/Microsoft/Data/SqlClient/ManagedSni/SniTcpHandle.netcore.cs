// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// TCP connection handle
    /// </summary>
    internal sealed partial class SniTcpHandle : SniPhysicalHandle
    {
        private readonly string _targetServer;
        private readonly Lock _handleLock = new();
        private readonly Lock _sendSync;
        private readonly Socket _socket;
        private NetworkStream _tcpStream;
        private NetworkStream _tlsBaseStream;
        private SocketDirectTransport _directTransport;
        private readonly string _hostNameInCertificate;
        private readonly string _serverCertificateFilename;
        private readonly bool _tlsFirst;

        private Stream _stream;
        private SslStream _sslStream;
        private SslOverTdsStream _sslOverTdsStream;
        private SniAsyncCallback _receiveCallback;
        private SniAsyncCallback _sendCallback;

        private bool _validateCert = true;
        private int _bufferSize = TdsEnums.DEFAULT_LOGIN_PACKET_SIZE;
        private uint _status = TdsEnums.SNI_UNINITIALIZED;
        private Guid _connectionId = Guid.NewGuid();

        private int _disposed;
        private const int MaxParallelIpAddresses = 64;

        /// <summary>
        /// Dispose object
        /// </summary>
        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Abort underlying transport/socket before waiting on _handleLock so a sync write
            // waiting on a stalled async write (holding _handleLock) wakes up instead of deadlocking.
            Volatile.Read(ref _directTransport)?.Dispose();
            try
            {
                _socket?.Dispose();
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
                    try { _sslStream.Dispose(); } catch (ObjectDisposedException) { }
                    _sslStream = null;
                }

                if (_directTransport != null)
                {
                    _directTransport.Dispose();
                    _directTransport = null;
                }

                if (_tlsBaseStream != null)
                {
                    try { _tlsBaseStream.Dispose(); } catch (ObjectDisposedException) { }
                    _tlsBaseStream = null;
                }

                if (_tcpStream != null)
                {
                    try { _tcpStream.Dispose(); } catch (ObjectDisposedException) { }
                    _tcpStream = null;
                }

                //Release any references held by _stream.
                _stream = null;
                DisposePool();
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, All streams disposed.", args0: _connectionId);
            }
        }

        /// <summary>
        /// Connection ID
        /// </summary>
        public override Guid ConnectionId
        {
            get
            {
                return _connectionId;
            }
        }

        /// <summary>
        /// Connection status
        /// </summary>
        public override uint Status
        {
            get
            {
                return _status;
            }
        }

        internal override bool SupportsDirectIo => !_isMarsLowerHandle;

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
                        var e = new Win32Exception();
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Win32 exception occurred: {1}", args0: _connectionId, args1: e?.Message);
                        return ReportTcpSNIError(e.NativeErrorCode, 0, e.Message);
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

        public override SslProtocols ProtocolVersion
        {
            get
            {
                try
                {
                    return _sslStream.SslProtocol;
                }
                catch
                {
                    return base.ProtocolVersion;
                }
            }
        }

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="serverName">Server name</param>
        /// <param name="port">TCP port number</param>
        /// <param name="timeout">Connection timer expiration</param>
        /// <param name="parallel">Parallel executions</param>
        /// <param name="ipPreference">IP address preference</param>
        /// <param name="cachedFQDN">Key for DNS Cache</param>
        /// <param name="pendingDNSInfo">Used for DNS Cache</param>
        /// <param name="tlsFirst">Support TDS8.0</param>
        /// <param name="hostNameInCertificate">Host Name in Certificate</param>
        /// <param name="serverCertificateFilename">Used for the path to the Server Certificate</param>
        public SniTcpHandle(
            string serverName,
            int port,
            TimeoutTimer timeout,
            bool parallel,
            SqlConnectionIPAddressPreference ipPreference,
            string cachedFQDN,
            ref SQLDNSInfo pendingDNSInfo,
            bool tlsFirst,
            string hostNameInCertificate,
            string serverCertificateFilename)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Setting server name = {1}", args0: _connectionId, args1: serverName);

                _targetServer = serverName;
                _tlsFirst = tlsFirst;
                _hostNameInCertificate = hostNameInCertificate;
                _serverCertificateFilename = serverCertificateFilename;
                _sendSync = new Lock();

                SQLDNSInfo cachedDNSInfo;
                bool hasCachedDNSInfo = SQLFallbackDNSCache.Instance.GetDNSInfo(cachedFQDN, out cachedDNSInfo);

                try
                {
                    bool reportError = true;

                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Connecting to serverName {1} and port {2}", args0: _connectionId, args1: serverName, args2: port);
                    // We will always first try to connect with serverName as before and let DNS resolve the serverName.
                    // If DNS resolution fails, we will try with IPs in the DNS cache if they exist. We try with cached IPs based on IPAddressPreference.
                    // Exceptions will be thrown to the caller and be handled as before.
                    try
                    {
                        if (parallel)
                        {
                            _socket = TryConnectParallel(serverName, port, timeout, ref reportError, cachedFQDN, ref pendingDNSInfo);
                        }
                        else
                        {
                            _socket = Connect(serverName, port, timeout, ipPreference, cachedFQDN, ref pendingDNSInfo);
                        }
                    }
                    // Connection failed with a retryable exception and we have cached DNS info: retry using cached IPs.
                    catch (Exception ex)
                        when (!timeout.IsExpired &&
                              hasCachedDNSInfo &&
                              ex is (SocketException or ArgumentException or AggregateException))
                    {
                        // Retry with cached IP address
                        int portRetry = string.IsNullOrEmpty(cachedDNSInfo.Port) ? port : int.Parse(cachedDNSInfo.Port);

                        string firstCachedIP;
                        string secondCachedIP;

                        if (SqlConnectionIPAddressPreference.IPv6First == ipPreference)
                        {
                            firstCachedIP = cachedDNSInfo.AddrIPv6;
                            secondCachedIP = cachedDNSInfo.AddrIPv4;
                        }
                        else
                        {
                            firstCachedIP = cachedDNSInfo.AddrIPv4;
                            secondCachedIP = cachedDNSInfo.AddrIPv6;
                        }

                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Retrying with cached DNS IP Address {1} and port {2}", args0: _connectionId, args1: firstCachedIP, args2: portRetry);

                        try
                        {
                            if (parallel)
                            {
                                _socket = TryConnectParallel(firstCachedIP, portRetry, timeout, ref reportError, cachedFQDN, ref pendingDNSInfo);
                            }
                            else
                            {
                                _socket = Connect(firstCachedIP, portRetry, timeout, ipPreference, cachedFQDN, ref pendingDNSInfo);
                            }
                        }
                        catch (Exception exRetry)
                            when (!timeout.IsExpired &&
                                  exRetry is
                                      SocketException or
                                      ArgumentNullException or
                                      ArgumentException or
                                      ArgumentOutOfRangeException or
                                      AggregateException)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Retrying exception {1}", args0: _connectionId, args1: exRetry?.Message);
                            if (parallel)
                            {
                                _socket = TryConnectParallel(secondCachedIP, portRetry, timeout, ref reportError, cachedFQDN, ref pendingDNSInfo);
                            }
                            else
                            {
                                _socket = Connect(secondCachedIP, portRetry, timeout, ipPreference, cachedFQDN, ref pendingDNSInfo);
                            }
                        }
                        catch (Exception exRetry) when (!timeout.IsExpired)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Retry failed, exception occurred: {1}", args0: _connectionId, args1: exRetry?.Message);
                            throw;
                        }
                    }
                    // Connection failed with a retryable exception but no cached DNS info available: log and rethrow.
                    catch (Exception ex)
                        when (!timeout.IsExpired &&
                              !hasCachedDNSInfo &&
                              ex is
                                  SocketException or
                                  ArgumentException or
                                  AggregateException)
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Cached DNS Info not found, exception occurred thrown: {1}", args0: _connectionId, args1: ex?.Message);
                        throw;
                    }

                    if (_socket == null || !_socket.Connected)
                    {
                        if (_socket != null)
                        {
                            _socket.Dispose();
                            _socket = null;
                        }

                        if (reportError)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0} could not be opened, exception occurred: {1}", args0: _connectionId, args1: Strings.SNI_ERROR_40);
                            ReportTcpSNIError(0, SniCommon.ConnOpenFailedError, Strings.SNI_ERROR_40);
                        }
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0} Socket could not be opened.", args0: _connectionId);
                        return;
                    }

                    _socket.NoDelay = true;
                    _tcpStream = new SniNetworkStream(_socket, true);
                    _tlsBaseStream = new NetworkStream(_socket, ownsSocket: false);
                    _directTransport = new SocketDirectTransport(_socket);

                    // SniSslStream already serializes reads/writes; bypass SniNetworkStream's duplicate semaphores.
                    Stream stream = _tlsBaseStream;
                    if (!_tlsFirst)
                    {
                        _sslOverTdsStream = new SslOverTdsStream(_tlsBaseStream, _connectionId);
                        stream = _sslOverTdsStream;
                    }
                    _sslStream = new SniSslStream(stream, true);
                }
                catch (SocketException se)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0} Socket exception occurred: Error Code {1}, Message {2}", args0: _connectionId, args1: se?.SocketErrorCode, args2: se?.Message);
                    CleanupConstructorResources();
                    _socket = null;
                    ReportTcpSNIError(se);
                    return;
                }
                catch (Exception e)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0} Exception occurred: {1}", args0: _connectionId, args1: e?.Message);
                    CleanupConstructorResources();
                    _socket = null;
                    ReportTcpSNIError(e);
                    return;
                }

                _stream = _tcpStream;
                _status = TdsEnums.SNI_SUCCESS;
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0} Socket opened successfully, TCP stream ready.", args0: _connectionId);
            }
        }

        private void CleanupConstructorResources()
        {
            _sslStream?.Dispose();
            _sslStream = null;
            _sslOverTdsStream?.Dispose();
            _sslOverTdsStream = null;
            _directTransport?.Dispose();
            _directTransport = null;
            _tlsBaseStream?.Dispose();
            _tlsBaseStream = null;
            _tcpStream?.Dispose();
            _tcpStream = null;
            _socket?.Dispose();
        }

        /// <summary>
        /// Enable SSL
        /// </summary>
        public override uint EnableSsl(uint options, EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken)
        {
            _directTransport?.ResetReceiveTimeout();
            using (SqlClientSNIEventScope.Create(nameof(SniHandle)))
            {
                _validateCert = (options & TdsEnums.SNI_SSL_VALIDATE_CERTIFICATE) != 0;

                // Cleared when this method returns, so a callback that runs late cannot write to the
                // connection attempt's accumulator.
                EncryptionInfoAccumulator handshakeEncryptionInfo = encryptionInfo;
                try
                {
                    // The handshake reads block on the socket, so closing the transport is what bounds them.
                    using (cancellationToken.UnsafeRegister(static stream => ((Stream)stream).Dispose(), _tcpStream))
                    {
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
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, TLS handshake did not complete within the connection timeout: {1}", args0: _connectionId, args1: e.Message);
                    return ReportTcpSNIError((int)TdsEnums.SNI_WAIT_TIMEOUT, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                }
                catch (AuthenticationException aue)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Authentication exception occurred: {1}", args0: _connectionId, args1: aue?.Message);
                    return ReportTcpSNIError(aue, SniError.CertificateValidationErrorCode);
                }
                catch (InvalidOperationException ioe)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Invalid Operation Exception occurred: {1}", args0: _connectionId, args1: ioe?.Message);
                    return ReportTcpSNIError(ioe);
                }
                finally
                {
                    handshakeEncryptionInfo = null;
                }

                _stream = _sslStream;
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, SSL enabled successfully.", args0: _connectionId);
                return TdsEnums.SNI_SUCCESS;
            }
        }

        /// <summary>
        /// Disable SSL
        /// </summary>
        public override void DisableSsl()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
            {
                _sslStream.Dispose();
                _sslStream = null;
                _sslOverTdsStream?.Dispose();
                _sslOverTdsStream = null;
                _stream = _tcpStream;
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, SSL Disabled. Communication will continue on TCP Stream.", args0: _connectionId);
            }
        }

        /// <summary>
        /// Validate server certificate callback
        /// </summary>
        /// <param name="sender">Sender object</param>
        /// <param name="serverCertificate">X.509 certificate provided from the server</param>
        /// <param name="chain">X.509 chain</param>
        /// <param name="policyErrors">Policy errors</param>
        /// <returns>True if certificate is valid</returns>
        private bool ValidateServerCertificate(object sender, X509Certificate serverCertificate, X509Chain chain, SslPolicyErrors policyErrors, EncryptionInfoAccumulator encryptionInfo)
        {
            ServerCertificateVerdict verdict = default;
            try
            {
                if (!_validateCert)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Certificate will not be validated.", args0: _connectionId);
                    return true;
                }

                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Certificate will be validated for Target Server name", args0: _connectionId);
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

        /// <summary>
        /// Send a packet synchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public override uint Send(SniPacket packet)
        {
            bool releaseLock = false;
            try
            {
                // is the packet is marked out out-of-band (attention packets only) it must be
                // sent immediately even if a send or receive operation is already in progress
                // because out of band packets are used to cancel ongoing operations
                // so try to take the lock if possible but continue even if it can't be taken
                if (packet.IsOutOfBand)
                {
                    releaseLock = _handleLock.TryEnter();
                }
                else
                {
                    _handleLock.Enter();
                    releaseLock = true;
                }

                // this lock ensures that two packets are not being written to the transport at the same time
                // so that sending a standard and an out-of-band packet are both written atomically no data is
                // interleaved
                lock (_sendSync)
                {
                    try
                    {
                        Stream stream = _stream ?? throw new ObjectDisposedException(nameof(SniTcpHandle));
                        SocketDirectTransport direct = _directTransport;
                        if (direct != null && ReferenceEquals(stream, _tcpStream))
                        {
                            return direct.SendDirect(packet.RawBuffer.AsSpan(packet.RawHeaderLength, packet.Length));
                        }
                        packet.WriteToStream(stream);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data sent to stream synchronously", args0: _connectionId);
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
                if (releaseLock)
                {
                    _handleLock.Exit();
                }
            }
        }

        /// <summary>
        /// Receives a packet synchronously.
        /// </summary>
        /// <param name="packet">The received SNI packet.</param>
        /// <param name="timeoutInMilliseconds">
        /// Timeout in milliseconds:
        /// - If greater than 0, sets the socket's receive timeout to the specified value.
        /// - If equal to -1, represents an infinite timeout (socket timeout is set to 0).
        /// - If less than -1 or equal to 0, results in a timeout error.
        /// </param>
        /// <returns>SNI error code indicating the result of the operation.</returns>
        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds)
        {
            SniPacket errorPacket;
            lock (_handleLock)
            {
                packet = null;

                if (_socket == null)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Socket is null.", args0: _connectionId);
                    return ReportTcpSNIError(0, SniCommon.ConnOpenFailedError, Strings.SNI_ERROR_10);
                }

                if (_stream == null)
                {
                    return ReportTcpSNIError(new ObjectDisposedException(nameof(SniTcpHandle)));
                }

                try
                {
                    // TODO: convert these to async versions that accept a cancellation token
                    // this will let us pass fake time providers all the way down the stack
                    // and easily test timeout behavior.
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
                        // otherwise it is timeout for 0 or less than -1
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Error 258, Timeout error occurred.", args0: _connectionId);
                        ReportTcpSNIError(0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }

                    packet = RentPacket(headerSize: 0, dataSize: _bufferSize);
                    packet.ReadFromStream(_stream);

                    if (packet.Length == 0)
                    {
                        errorPacket = packet;
                        packet = null;
                        var e = new Win32Exception();
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Win32 exception occurred: {1}", args0: _connectionId, args1: e?.Message);
                        return ReportErrorAndReleasePacket(errorPacket, e.NativeErrorCode, 0, e.Message);
                    }

                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data read from stream synchronously", args0: _connectionId);
                    return TdsEnums.SNI_SUCCESS;
                }
                catch (ObjectDisposedException ode)
                {
                    errorPacket = packet;
                    packet = null;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, ObjectDisposedException occurred: {1}", args0: _connectionId, args1: ode?.Message);
                    return ReportErrorAndReleasePacket(errorPacket, ode);
                }
                catch (SocketException se)
                {
                    errorPacket = packet;
                    packet = null;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0}, Socket exception occurred: {1}", args0: _connectionId, args1: se?.Message);
                    return ReportErrorAndReleasePacket(errorPacket, se);
                }
                catch (IOException ioe)
                {
                    errorPacket = packet;
                    packet = null;
                    uint errorCode = ReportErrorAndReleasePacket(errorPacket, ioe);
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
                            // Reset the socket timeout to Timeout.Infinite after
                            // the receive operation is done to avoid blocking the
                            // thread in case of a timeout error.
                            _socket.ReceiveTimeout = resetTimeout;
                        }
                        catch (SocketException ex)
                        {
                            // We sometimes see setting the ReceiveTimeout fail
                            // on macOS. There's isn't much we can do about it
                            // though, so just log and move on.
                            SqlClientEventSource.Log.TrySNITraceEvent(
                                nameof(SniTcpHandle),
                                EventType.ERR,
                                "Connection Id {0}, Failed to reset socket " +
                                "receive timeout to {1}: {2}",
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

        /// <summary>
        /// Set async callbacks
        /// </summary>
        /// <param name="receiveCallback">Receive callback</param>
        /// <param name="sendCallback">Send callback</param>
        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback)
        {
            _receiveCallback = receiveCallback;
            _sendCallback = sendCallback;
        }

        /// <summary>
        /// Send a packet asynchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public override uint SendAsync(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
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
                    return direct.SendPacketAsync(packet, _sendCallback);
                }
                uint result = packet.TryWriteToStreamAsync(stream, _sendCallback, SniProviders.TCP_PROV, allowSyncCompletion: true);
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data sent to stream asynchronously (status={1})", args0: _connectionId, args1: result);
                return result;
            }
        }

        /// <summary>
        /// Receive a packet asynchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public override uint ReceiveAsync(ref SniPacket packet)
        {
            packet = RentPacket(headerSize: 0, dataSize: _bufferSize);
            packet.SetAsyncIOCompletionCallback(_receiveCallback);
            // Capture once: Dispose can clear the field while a MARS receive is re-armed.
            Stream stream = _stream;
            if (stream is null)
            {
                SniPacket errorPacket = packet;
                packet = null;
                return ReportErrorAndReleasePacket(errorPacket, new ObjectDisposedException(nameof(SniTcpHandle)));
            }
            // Outside try/catch: TryReadFromStreamAsync catches all stream/awaiter errors and
            // invokes UnsafeOnCompleted outside try/catch to avoid double ReturnPacket / DecrementPendingCallbacks.
            if (packet.TryReadFromStreamAsync(stream, SniProviders.TCP_PROV, allowSyncCompletion: true, out uint syncStatus))
            {
                if (syncStatus == TdsEnums.SNI_SUCCESS)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data received from stream synchronously", args0: _connectionId);
                    return TdsEnums.SNI_SUCCESS;
                }

                ReturnPacket(packet);
                packet = null;
                return syncStatus;
            }
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Data received from stream asynchronously", args0: _connectionId);
            return TdsEnums.SNI_SUCCESS_IO_PENDING;
        }

        /// <summary>
        /// Check SNI handle connection
        /// </summary>
        /// <returns>SNI error status</returns>
        public override uint CheckConnection()
        {
            try
            {
                // _socket.Poll method with argument SelectMode.SelectRead returns
                //      True : if Listen has been called and a connection is pending, or
                //      True : if data is available for reading, or
                //      True : if the connection has been closed, reset, or terminated, i.e no active connection.
                //      False : otherwise.
                // _socket.Available property returns the number of bytes of data available to read.
                //
                // Since _socket.Connected alone doesn't guarantee if the connection is still active, we use it in
                // combination with _socket.Poll method and _socket.Available == 0 check. When both of them
                // return true we can safely determine that the connection is no longer active.
                //
                // Use a zero timeout: this is a best-effort snapshot of socket health, not a
                // guarantee that the connection will remain usable. Waiting might catch a close
                // arriving during the poll, but cannot eliminate the race with subsequent I/O.
                // A positive timeout penalizes healthy idle connections and can take around
                // 15 ms on Windows due to timer granularity. On Unix, 100 us already truncates
                // to a zero-millisecond timeout.
                if (!_socket.Connected || (_socket.Poll(0, SelectMode.SelectRead) && _socket.Available == 0))
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Socket not usable.", args0: _connectionId);
                    return TdsEnums.SNI_ERROR;
                }
            }
            catch (SocketException se)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, Socket Exception occurred: {1}", args0: _connectionId, args1: se?.Message);
                return ReportTcpSNIError(se);
            }
            catch (ObjectDisposedException ode)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "Connection Id {0}, ObjectDisposedException occurred: {1}", args0: _connectionId, args1: ode?.Message);
                return ReportTcpSNIError(ode);
            }

            return TdsEnums.SNI_SUCCESS;
        }

        private uint ReportTcpSNIError(Exception sniException, int nativeErrorCode = 0)
        {
            _status = TdsEnums.SNI_ERROR;
            return SniCommon.ReportSNIError(SniProviders.TCP_PROV, SniCommon.InternalExceptionError, sniException, nativeErrorCode);
        }

        private uint ReportTcpSNIError(int nativeError, uint sniError, string errorMessage)
        {
            _status = TdsEnums.SNI_ERROR;
            return SniCommon.ReportSNIError(SniProviders.TCP_PROV, nativeError, sniError, errorMessage);
        }

        private uint ReportErrorAndReleasePacket(SniPacket packet, Exception sniException)
        {
            if (packet != null)
            {
                ReturnPacket(packet);
            }
            return ReportTcpSNIError(sniException);
        }

        private uint ReportErrorAndReleasePacket(SniPacket packet, int nativeError, uint sniError, string errorMessage)
        {
            if (packet != null)
            {
                ReturnPacket(packet);
            }
            return ReportTcpSNIError(nativeError, sniError, errorMessage);
        }

        #if DEBUG
        /// <summary>
        /// Test handle for killing underlying connection
        /// </summary>
        public override void KillConnection()
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        #endif

        internal static void SetKeepAliveValues(ref Socket socket)
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
        }
    }
}

#endif
