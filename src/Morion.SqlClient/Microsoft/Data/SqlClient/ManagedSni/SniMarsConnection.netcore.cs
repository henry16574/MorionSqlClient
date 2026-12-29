// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Authentication;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    /// <summary>
    /// SNI MARS connection. Multiple MARS streams will be overlaid on this connection.
    /// </summary>
    internal sealed class SniMarsConnection
    {
        private const int MaxSyncReadStreak = 64;

        private readonly Guid _connectionId;
        private readonly Dictionary<int, SniMarsHandle> _sessions;
        private readonly byte[] _headerBytes;
        private readonly SniSmuxHeader _currentHeader;
        private readonly Lock _sync;
        private readonly Lock _sendSync;
        private readonly WaitCallback _onDeferredReceive;
        private SniHandle _lowerHandle;
        private ushort _nextSessionId;
        private int _currentHeaderByteCount;
        private int _dataBytesLeft;
        private SniPacket _currentPacket;
        private SniPacket _deferredPacket;

        /// <summary>
        /// Connection ID
        /// </summary>
        public Guid ConnectionId => _connectionId;

        public SslProtocols ProtocolVersion => _lowerHandle.ProtocolVersion;

        internal Lock DemuxerSync => _sync;

        /// <summary>
        /// Constructor
        /// </summary>
        /// <param name="lowerHandle">Lower handle</param>
        public SniMarsConnection(SniHandle lowerHandle)
        {
            _sync = new Lock();
            _sendSync = new Lock();
            _onDeferredReceive = OnDeferredReceive;
            _connectionId = Guid.NewGuid();
            _sessions = new Dictionary<int, SniMarsHandle>();
            _headerBytes = new byte[SniSmuxHeader.HEADER_LENGTH];
            _currentHeader = new SniSmuxHeader();
            _nextSessionId = 0;
            _currentHeaderByteCount = 0;
            _dataBytesLeft = 0;
            _lowerHandle = lowerHandle;
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "Created MARS Session Id {0}", args0: ConnectionId);
            _lowerHandle.EnableMarsMode();
            _lowerHandle.SetAsyncCallbacks(HandleReceiveComplete, HandleSendComplete);
        }

        public SniMarsHandle CreateMarsSession(object callbackObject, bool async)
        {
            ushort sessionId;
            SniMarsHandle handle;
            lock (DemuxerSync)
            {
                if (_sessions.Count >= 65536)
                {
                    throw new InvalidOperationException("Maximum number of active MARS sessions reached.");
                }
                ushort candidate = _nextSessionId++;
                while (_sessions.ContainsKey(candidate))
                {
                    candidate = _nextSessionId++;
                }
                sessionId = candidate;
                handle = new SniMarsHandle(this, sessionId, callbackObject, async);
                _sessions.Add(sessionId, handle);
            }

            // Send SMUX_SYN outside DemuxerSync so TCP backpressure cannot deadlock HandleReceiveComplete.
            uint synStatus;
            try
            {
                synStatus = handle.SendSynPacket();
            }
            catch
            {
                RemoveSession(sessionId);
                throw;
            }

            if (synStatus != TdsEnums.SNI_SUCCESS && synStatus != TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                RemoveSession(sessionId);
                return handle;
            }

            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, SNI MARS Handle Id {1}, created new MARS Session {2}", args0: ConnectionId, args1: handle?.ConnectionId, args2: sessionId);
            return handle;
        }

        internal void RemoveSession(ushort sessionId)
        {
            lock (DemuxerSync)
            {
                _sessions.Remove(sessionId);
            }
        }

        private void OnDeferredReceive(object state)
        {
            SniPacket packet = _deferredPacket;
            _deferredPacket = null;
            HandleReceiveComplete(packet, TdsEnums.SNI_SUCCESS);
        }

        private void ScheduleDeferredReceive(SniPacket packet)
        {
            _deferredPacket = packet;
            ThreadPool.UnsafeQueueUserWorkItem(_onDeferredReceive, this);
        }

        /// <summary>
        /// Start receiving
        /// </summary>
        /// <returns></returns>
        public uint StartReceive()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                SniPacket packet = null;
                uint status = ReceiveAsync(ref packet);
                if (status == TdsEnums.SNI_SUCCESS)
                {
                    ScheduleDeferredReceive(packet);
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }
                if (status == TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, Success IO pending.", args0: ConnectionId);
                    return TdsEnums.SNI_SUCCESS_IO_PENDING;
                }
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Connection not usable.", args0: ConnectionId);
                return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
            }
        }

        /// <summary>
        /// Send a packet synchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public uint Send(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                lock (_sendSync)
                {
                    return _lowerHandle.Send(packet);
                }
            }
        }

        /// <summary>
        /// Send a packet asynchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public uint SendAsync(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                lock (_sendSync)
                {
                    return _lowerHandle.SendAsync(packet);
                }
            }
        }

        /// <summary>
        /// Receive a packet asynchronously
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <returns>SNI error code</returns>
        public uint ReceiveAsync(ref SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                SniPacket previousPacket = packet;
                packet = null;
                try
                {
                    lock (DemuxerSync)
                    {
                        var response = _lowerHandle.ReceiveAsync(ref packet);
                        if (response != TdsEnums.SNI_SUCCESS_IO_PENDING && response != TdsEnums.SNI_SUCCESS && packet == null)
                        {
                            // Immediate transport errors release the new packet. Keep the consumed
                            // packet alive so HandleReceiveError can notify all sessions and release it.
                            packet = previousPacket;
                            previousPacket = null;
                        }
#if DEBUG
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, Received new packet {1}", args0: ConnectionId, args1: packet?._id);
#endif
                        return response;
                    }
                }
                finally
                {
                    if (previousPacket != null)
                    {
                        ReturnPacket(previousPacket);
#if DEBUG
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, Packet {1} returned", args0: ConnectionId, args1: previousPacket._id);
#endif
                    }
                }
            }
        }

        /// <summary>
        /// Check SNI handle connection
        /// </summary>
        /// <returns>SNI error status</returns>
        public uint CheckConnection()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                lock (DemuxerSync)
                {
                    return _lowerHandle.CheckConnection();
                }
            }
        }

        /// <summary>
        /// Process a receive error
        /// </summary>
        public void HandleReceiveError(SniPacket packet)
        {
            SniMarsHandle[] sessions;
            lock (DemuxerSync)
            {
                sessions = SnapshotSessionsForErrorLocked();
            }
            NotifyReceiveErrorUnlocked(packet, sessions);
        }

        private SniMarsHandle[] SnapshotSessionsForErrorLocked()
        {
            Debug.Assert(DemuxerSync.IsHeldByCurrentThread, "SnapshotSessionsForErrorLocked was called without being locked.");
            if (_dataBytesLeft > 0 && _currentPacket != null)
            {
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Returning incomplete packet after receive error, _dataBytesLeft {1}", args0: ConnectionId, args1: _dataBytesLeft);
                ReturnPacket(_currentPacket);
                _currentPacket = null;
                _dataBytesLeft = 0;
            }

            if (_sessions.Count == 0)
            {
                return Array.Empty<SniMarsHandle>();
            }

            var sessions = new SniMarsHandle[_sessions.Count];
            _sessions.Values.CopyTo(sessions, 0);
            return sessions;
        }

        private void NotifyReceiveErrorUnlocked(SniPacket packet, SniMarsHandle[] sessions)
        {
            SniError transportError = SniLoadHandle.LastError;
            try
            {
                bool hasCompletion = packet is null || packet.HasAsyncIOCompletionCallback;
                for (int i = 0; i < sessions.Length; i++)
                {
                    if (hasCompletion)
                    {
                        try
                        {
                            SniLoadHandle.LastError = transportError;
                            sessions[i].HandleReceiveError(packet);
                        }
                        catch (Exception ex) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(ex))
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, HandleReceiveError failed: {1}", args0: ConnectionId, args1: ex.Message);
                        }
#if DEBUG
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Packet {1} has Completion Callback", args0: ConnectionId, args1: packet?._id);
                    }
                    else
                    {
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Packet {1} does not have Completion Callback, error not handled.", args0: ConnectionId, args1: packet?._id);
#endif
                    }
                }
            }
            finally
            {
                SniLoadHandle.LastError = transportError;
                if (packet is not null)
                {
                    Debug.Assert(!packet.IsInvalid, "packet was returned by MarsConnection child, child sessions should not release the packet");
                    ReturnPacket(packet);
                }
            }
        }

        /// <summary>
        /// Process a send completion
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <param name="sniErrorCode">SNI error code</param>
        public void HandleSendComplete(SniPacket packet, uint sniErrorCode)
        {
            packet.InvokeAsyncIOCompletionCallback(sniErrorCode);
        }

        /// <summary>
        /// Process a receive completion
        /// </summary>
        /// <param name="packet">SNI packet</param>
        /// <param name="sniErrorCode">SNI error code</param>
        public void HandleReceiveComplete(SniPacket packet, uint sniErrorCode)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                byte flags = 0;
                uint highwater = 0;
                SniPacket currentPacket = null;
                byte[] sliceBuffer = null;
                int sliceOffset = 0;
                int sliceLength = 0;
                SniMarsHandle currentSession = null;
                SniMarsHandle finSession = null;
                int syncReadStreak = 0;

                if (sniErrorCode != TdsEnums.SNI_SUCCESS)
                {
                    HandleReceiveError(packet);
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Handled receive error code: {1}", args0: _lowerHandle?.ConnectionId, args1: sniErrorCode);
                    return;
                }

                while (true)
                {
                    SniMarsHandle[] errorSessions = null;
                    bool disposeLowerHandleOnError = false;

                    lock (DemuxerSync)
                    {
                        if (_currentHeaderByteCount != SniSmuxHeader.HEADER_LENGTH)
                        {
                            currentPacket = null;
                            sliceBuffer = null;
                            sliceOffset = 0;
                            sliceLength = 0;
                            currentSession = null;
                            finSession = null;

                            while (_currentHeaderByteCount != SniSmuxHeader.HEADER_LENGTH)
                            {
                                int bytesTaken = packet.TakeData(_headerBytes, _currentHeaderByteCount, SniSmuxHeader.HEADER_LENGTH - _currentHeaderByteCount);
                                _currentHeaderByteCount += bytesTaken;

                                if (bytesTaken == 0)
                                {
                                    sniErrorCode = ReceiveAsync(ref packet);
                                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, Non-SMUX Header SNI Packet received with code {1}", args0: ConnectionId, args1: sniErrorCode);

                                    if (sniErrorCode == TdsEnums.SNI_SUCCESS)
                                    {
                                        syncReadStreak++;
                                        continue;
                                    }

                                    if (sniErrorCode == TdsEnums.SNI_SUCCESS_IO_PENDING)
                                    {
                                        return;
                                    }

                                    errorSessions = SnapshotSessionsForErrorLocked();
                                    break;
                                }
                            }

                            if (errorSessions != null)
                            {
                                goto NotifyError;
                            }

                            if (!_currentHeader.TryRead(_headerBytes))
                            {
                                _currentHeaderByteCount = 0;
                                SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.InvalidParameterError, Strings.SNI_ERROR_5);
                                errorSessions = SnapshotSessionsForErrorLocked();
                                disposeLowerHandleOnError = true;
                                goto NotifyError;
                            }

                            _dataBytesLeft = (int)_currentHeader.length;
                            if (_currentHeader.flags == (byte)SniSmuxFlags.SMUX_DATA)
                            {
                                if (_dataBytesLeft > 0 && packet.TryTakeContiguousSlice(_dataBytesLeft, out sliceBuffer, out sliceOffset))
                                {
                                    sliceLength = _dataBytesLeft;
                                    _dataBytesLeft = 0;
                                    _currentPacket = null;
                                }
                                else
                                {
                                    _currentPacket = _lowerHandle.RentPacket(headerSize: 0, dataSize: _dataBytesLeft);
                                }
                            }
                            else
                            {
                                _currentPacket = null;
                            }
#if DEBUG
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, _dataBytesLeft {1}, _currentPacket {2}, Reading data of length: _currentHeader.length {3}", args0: _lowerHandle?.ConnectionId, args1: _dataBytesLeft, args2: currentPacket?._id, args3: _currentHeader?.length);
#endif
                        }

                        flags = _currentHeader.flags;
                        highwater = _currentHeader.highwater;
                        currentPacket = _currentPacket;

                        if (flags == (byte)SniSmuxFlags.SMUX_DATA)
                        {
                            while (_dataBytesLeft > 0)
                            {
                                int length = packet.TakeData(_currentPacket, _dataBytesLeft);
                                _dataBytesLeft -= length;

                                if (_dataBytesLeft > 0)
                                {
                                    sniErrorCode = ReceiveAsync(ref packet);
                                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, SMUX DATA Header SNI Packet received with code {1}, _dataBytesLeft {2}", args0: ConnectionId, args1: sniErrorCode, args2: _dataBytesLeft);

                                    if (sniErrorCode == TdsEnums.SNI_SUCCESS)
                                    {
                                        syncReadStreak++;
                                        continue;
                                    }

                                    if (sniErrorCode == TdsEnums.SNI_SUCCESS_IO_PENDING)
                                    {
                                        return;
                                    }

                                    errorSessions = SnapshotSessionsForErrorLocked();
                                    break;
                                }
                            }
                            if (errorSessions != null)
                            {
                                goto NotifyError;
                            }
                            _currentPacket = null;
                        }

                        _currentHeaderByteCount = 0;

                        if (!_sessions.TryGetValue(_currentHeader.sessionId, out SniMarsHandle session))
                        {
                            SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.InvalidParameterError, Strings.SNI_ERROR_5);
                            if (currentPacket != null)
                            {
                                ReturnPacket(currentPacket);
                                currentPacket = null;
                            }
                            _currentPacket = null;
                            errorSessions = SnapshotSessionsForErrorLocked();
                            disposeLowerHandleOnError = true;
                            goto NotifyError;
                        }

                        finSession = null;
                        currentSession = null;
                        if (flags == (byte)SniSmuxFlags.SMUX_FIN)
                        {
                            finSession = session;
                            _sessions.Remove(_currentHeader.sessionId);
                            if (currentPacket != null)
                            {
                                ReturnPacket(currentPacket);
                                currentPacket = null;
                            }
                            _currentPacket = null;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "SMUX_FIN | MARS Session Id {0}, SMUX_FIN flag received, Current Header Session Id {1} removed", args0: _lowerHandle?.ConnectionId, args1: _currentHeader?.sessionId);
                        }
                        else
                        {
                            currentSession = session;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "MARS Session Id {0}, Current Session assigned to Session Id {1}", args0: _lowerHandle?.ConnectionId, args1: _currentHeader?.sessionId);
                        }
                    }

                    if (finSession != null)
                    {
                        try
                        {
                            finSession.OnFinReceived();
                        }
                        catch (Exception e) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(e))
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "SMUX_FIN | MARS Session Id {0}, Exception occurred: {1}", args0: _lowerHandle?.ConnectionId, args1: e?.Message);
                            SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                        }
                    }

                    if (flags == (byte)SniSmuxFlags.SMUX_DATA)
                    {
                        try
                        {
                            if (sliceBuffer is not null)
                            {
                                currentSession.HandleReceiveDirectSlice(sliceBuffer, sliceOffset, sliceLength, highwater);
                                sliceBuffer = null;
                            }
                            else if (currentSession is not null)
                            {
                                SniPacket packetToDeliver = currentPacket;
                                currentPacket = null;
                                currentSession.HandleReceiveComplete(packetToDeliver, highwater);
                            }
                            else if (currentPacket is not null)
                            {
                                ReturnPacket(currentPacket);
                                currentPacket = null;
                            }
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "SMUX_DATA | MARS Session Id {0}, Current Session completed receiving Data", args0: _lowerHandle?.ConnectionId);
                        }
                        catch (Exception e)
                        {
                            sliceBuffer = null;
                            if (currentPacket is not null)
                            {
                                ReturnPacket(currentPacket);
                                currentPacket = null;
                            }
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "SMUX_DATA | MARS Session Id {0}, Exception occurred: {1}", args0: _lowerHandle?.ConnectionId, args1: e?.Message);
                            SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                        }
                    }
                    else if (flags == (byte)SniSmuxFlags.SMUX_ACK)
                    {
                        try
                        {
                            currentSession.HandleAck(highwater);
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.INFO, "SMUX_ACK | MARS Session Id {0}, Current Session handled ack", args0: _lowerHandle?.ConnectionId);
                        }
                        catch (Exception e)
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "SMUX_ACK | MARS Session Id {0}, Exception occurred: {1}", args0: _lowerHandle?.ConnectionId, args1: e?.Message);
                            SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                        }
                        if (currentPacket != null)
                        {
                            ReturnPacket(currentPacket);
                            currentPacket = null;
                        }
                    }

                    bool continueSync = false;
                    lock (DemuxerSync)
                    {
                        if (packet.DataLeft == 0)
                        {
                            sniErrorCode = ReceiveAsync(ref packet);
                            if (sniErrorCode == TdsEnums.SNI_SUCCESS)
                            {
                                syncReadStreak++;
                                if (syncReadStreak >= MaxSyncReadStreak)
                                {
                                    ScheduleDeferredReceive(packet);
                                    return;
                                }
                                continueSync = true;
                            }
                            else if (sniErrorCode == TdsEnums.SNI_SUCCESS_IO_PENDING)
                            {
                                return;
                            }
                            else
                            {
                                errorSessions = SnapshotSessionsForErrorLocked();
                                goto NotifyError;
                            }
                        }
                    }

                    if (continueSync)
                    {
                        continue;
                    }
                    continue;

                NotifyError:
                    NotifyReceiveErrorUnlocked(packet, errorSessions);
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsConnection), EventType.ERR, "MARS Session Id {0}, Handled receive error code: {1}", args0: _lowerHandle?.ConnectionId, args1: sniErrorCode);
                    if (disposeLowerHandleOnError)
                    {
                        _lowerHandle.Dispose();
                    }
                    return;
                }
            }
        }

        /// <summary>
        /// Enable SSL
        /// </summary>
        public uint EnableSsl(uint options, Connection.EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                return _lowerHandle.EnableSsl(options, encryptionInfo, cancellationToken);
            }
        }

        /// <summary>
        /// Disable SSL
        /// </summary>
        public void DisableSsl()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                _lowerHandle.DisableSsl();
            }
        }

        public SniPacket RentPacket(int headerSize, int dataSize)
        {
            return _lowerHandle.RentPacket(headerSize, dataSize);
        }

        public void ReturnPacket(SniPacket packet)
        {
            _lowerHandle.ReturnPacket(packet);
        }

        #if DEBUG
        /// <summary>
        /// Test handle for killing underlying connection
        /// </summary>
        public void KillConnection()
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsConnection)))
            {
                _lowerHandle.KillConnection();
            }
        }
        #endif
    }
}

#endif
