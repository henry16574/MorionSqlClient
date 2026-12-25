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
    /// MARS handle
    /// </summary>
    internal sealed partial class SniMarsHandle : SniHandle
    {
        private const uint INITIAL_RECEIVE_WINDOW = 16;
        private const uint ACK_THRESHOLD = 8;

        private readonly SniMarsConnection _connection;
        private readonly uint _status = TdsEnums.SNI_UNINITIALIZED;
        private readonly Lock _sessionLock = new();
        private readonly Lock _receiveQueueLock = new();
        private readonly Queue<SniPacket> _receivedPacketQueue = new Queue<SniPacket>();
        private readonly Queue<SniPacket> _sendPacketQueue = new Queue<SniPacket>();
        private readonly object _callbackObject;
        private readonly Guid _connectionId;
        private readonly ushort _sessionId;
        private readonly SniSmuxHeader _currentHeader = new SniSmuxHeader();
        private readonly SniAsyncCallback _handleSendCompleteCallback;
        private readonly SniAsyncCallback _returnControlPacketCallback;
        private ManualResetEventSlim _packetEvent;
        private ManualResetEventSlim _ackEvent;
        private int _disposed;

        private uint _sendHighwater = 4;
        private int _asyncReceives;
        private uint _receiveHighwater = INITIAL_RECEIVE_WINDOW;
        private uint _receiveHighwaterLastAck = INITIAL_RECEIVE_WINDOW;
        private uint _sequenceNumber;
        private SniError _connectionError;

        /// <summary>Connection ID.</summary>
        public override Guid ConnectionId => _connectionId;

        /// <summary>Handle status.</summary>
        public override uint Status => _status;

        public override int ReserveHeaderSize => SniSmuxHeader.HEADER_LENGTH;

        public override SslProtocols ProtocolVersion => _connection.ProtocolVersion;

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                try
                {
                    SendControlPacket(SniSmuxFlags.SMUX_FIN);
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.INFO, "MARS Session Id {0}, Sent SMUX_FIN packet to terminate session.", args0: ConnectionId);
                }
                catch (Exception e)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, Internal exception error = {1}, Member Name={2}", args0: ConnectionId, args1: e?.Message, args2: e?.GetType()?.Name);
                    SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                }
                DrainReceivedPackets();
                lock (_receiveQueueLock)
                {
                    try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
                }

                List<SniPacket> failedSendPackets = null;
                lock (_sessionLock)
                {
                    try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                    DrainSendQueueLocked(ref failedSendPackets);
                }

                FailQueuedSendPackets(failedSendPackets);
            }
        }

        private void DrainSendQueueLocked(ref List<SniPacket> failedSendPackets)
        {
            Debug.Assert(_sessionLock.IsHeldByCurrentThread);
            while (_sendPacketQueue.Count > 0)
            {
                (failedSendPackets ??= new List<SniPacket>(_sendPacketQueue.Count)).Add(_sendPacketQueue.Dequeue());
            }
        }

        private void FailQueuedSendPackets(List<SniPacket> failedSendPackets, SniError error = null)
        {
            if (failedSendPackets is null)
            {
                return;
            }
            for (int i = 0; i < failedSendPackets.Count; i++)
            {
                try
                {
                    if (error is not null)
                    {
                        SniLoadHandle.LastError = error;
                    }
                    HandleSendComplete(failedSendPackets[i], TdsEnums.SNI_ERROR);
                }
                catch (Exception ex) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(ex))
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, FailQueuedSendPackets callback failed: {1}", args0: ConnectionId, args1: ex.Message);
                }
            }
        }

        private void DrainReceivedPackets()
        {
            lock (_receiveQueueLock)
            {
                while (_receivedPacketQueue.Count > 0)
                {
                    _connection.ReturnPacket(_receivedPacketQueue.Dequeue());
                }
            }
        }

        internal void OnFinReceived()
        {
            DrainReceivedPackets();
            SniError finError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
            SniError effectiveError;
            int asyncReceivesToNotify = 0;
            ManualResetEventSlim packetEv = null;
            lock (_receiveQueueLock)
            {
                effectiveError = _connectionError ?? finError;
                Volatile.Write(ref _connectionError, effectiveError);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    packetEv = _packetEvent;
                    _packetEvent = null;
                }
                else
                {
                    try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
                    asyncReceivesToNotify = _asyncReceives;
                    _asyncReceives = 0;
                }
            }
            if (packetEv is not null)
            {
                try { packetEv.Set(); } catch (ObjectDisposedException) { }
                try { packetEv.Dispose(); } catch (ObjectDisposedException) { }
            }

            ManualResetEventSlim ackEv = null;
            List<SniPacket> failedSendPackets = null;
            lock (_sessionLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    ackEv = _ackEvent;
                    _ackEvent = null;
                }
                else
                {
                    try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                }
                DrainSendQueueLocked(ref failedSendPackets);
            }
            if (ackEv is not null)
            {
                try { ackEv.Set(); } catch (ObjectDisposedException) { }
                try { ackEv.Dispose(); } catch (ObjectDisposedException) { }
            }

            try
            {
                FailQueuedSendPackets(failedSendPackets, effectiveError);
            }
            finally
            {
                if (asyncReceivesToNotify > 0 && _callbackObject is TdsParserStateObject stateObj)
                {
                    for (int i = 0; i < asyncReceivesToNotify; i++)
                    {
                        SniPacket errPacket = RentPacket(headerSize: 0, dataSize: 0);
                        try
                        {
                            SniLoadHandle.LastError = effectiveError;
                            stateObj.ReadAsyncCallback(PacketHandle.FromManagedPacket(errPacket), 1);
                        }
                        catch (Exception ex) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(ex))
                        {
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, OnFinReceived ReadAsyncCallback failed: {1}", args0: ConnectionId, args1: ex.Message);
                        }
                        finally
                        {
                            ReturnPacket(errPacket);
                        }
                    }
                }
            }
        }

        private void ReturnControlPacketCallback(SniPacket packet, uint sniErrorCode) => _connection.ReturnPacket(packet);

        public SniMarsHandle(SniMarsConnection connection, ushort sessionId, object callbackObject, bool async)
        {
            _sessionId = sessionId;
            _connection = connection;
            _connectionId = connection.ConnectionId;
            _callbackObject = callbackObject;
            _handleSendCompleteCallback = HandleSendComplete;
            _returnControlPacketCallback = ReturnControlPacketCallback;
            _status = TdsEnums.SNI_SUCCESS;
        }

        internal void SendSynPacket()
        {
            SendControlPacket(SniSmuxFlags.SMUX_SYN);
            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.INFO, "MARS Session Id {0}, Sent SMUX_SYN packet to start a new session, session Id {1}", args0: ConnectionId, args1: _sessionId);
        }

        private void SendControlPacket(SniSmuxFlags flags)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket packet = RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 0);
                bool returnPacket = false;
                lock (_sessionLock)
                {
                    SetupSMUXHeader(0, flags);
                    _currentHeader.Write(packet.GetHeaderBuffer(SniSmuxHeader.HEADER_LENGTH));
                    packet.SetHeaderActive();

                    if (ProtocolVersion == SslProtocols.None)
                    {
                        packet.SetAsyncIOCompletionCallback(_returnControlPacketCallback);
                        uint status = _connection.SendAsync(packet);
                        returnPacket = status != TdsEnums.SNI_SUCCESS_IO_PENDING;
                    }
                    else
                    {
                        _connection.Send(packet);
                        returnPacket = true;
                    }
                }

                if (returnPacket)
                {
                    ReturnPacket(packet);
                }
            }
        }

        private void SetupSMUXHeader(int length, SniSmuxFlags flags)
        {
            Debug.Assert(_sessionLock.IsHeldByCurrentThread, "must take lock on self before updating smux header");

            _currentHeader.SMID = 83;
            _currentHeader.flags = (byte)flags;
            _currentHeader.sessionId = _sessionId;
            _currentHeader.length = (uint)SniSmuxHeader.HEADER_LENGTH + (uint)length;
            _currentHeader.sequenceNumber = ((flags == SniSmuxFlags.SMUX_FIN) || (flags == SniSmuxFlags.SMUX_ACK)) ? _sequenceNumber - 1 : _sequenceNumber++;
            _currentHeader.highwater = _receiveHighwater;
            _receiveHighwaterLastAck = _currentHeader.highwater;
        }

        private SniPacket SetPacketSMUXHeader(SniPacket packet)
        {
            Debug.Assert(packet.ReservedHeaderSize == SniSmuxHeader.HEADER_LENGTH, "mars handle attempting to smux packet without smux reservation");

            SetupSMUXHeader(packet.Length, SniSmuxFlags.SMUX_DATA);
            _currentHeader.Write(packet.GetHeaderBuffer(SniSmuxHeader.HEADER_LENGTH));
            packet.SetHeaderActive();
            return packet;
        }

        public override uint Send(SniPacket packet)
        {
            Debug.Assert(packet.ReservedHeaderSize == SniSmuxHeader.HEADER_LENGTH, "mars handle attempting to send muxed packet without smux reservation in Send");
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                while (true)
                {
                    ManualResetEventSlim ackEv;
                    lock (_sessionLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                        }
                        SniError connError = Volatile.Read(ref _connectionError);
                        if (connError != null)
                        {
                            return SniCommon.ReportSNIError(connError);
                        }
                        if (_sendPacketQueue.Count == 0 && _sequenceNumber < _sendHighwater)
                        {
                            SniPacket muxedPacket = SetPacketSMUXHeader(packet);
                            return _connection.Send(muxedPacket);
                        }
                        ackEv = _ackEvent ??= new ManualResetEventSlim(false);
                        try { ackEv.Reset(); } catch (ObjectDisposedException)
                        {
                            return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                        }
                    }

                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.INFO, "MARS Session Id {0}, _sequenceNumber {1}, _sendHighwater {2}, Waiting for Acknowledgment event.", args0: ConnectionId, args1: _sequenceNumber, args2: _sendHighwater);
                    try
                    {
                        ackEv.Wait();
                    }
                    catch (ObjectDisposedException)
                    {
                        return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                    }
                }
            }
        }

        private uint InternalSendAsync(SniPacket packet)
        {
            Debug.Assert(_sessionLock.IsHeldByCurrentThread);
            Debug.Assert(packet.ReservedHeaderSize == SniSmuxHeader.HEADER_LENGTH, "mars handle attempting to send muxed packet without smux reservation in InternalSendAsync");
            if (_sequenceNumber >= _sendHighwater)
            {
                return TdsEnums.SNI_QUEUE_FULL;
            }

            SniPacket muxedPacket = SetPacketSMUXHeader(packet);
            muxedPacket.SetAsyncIOCompletionCallback(_handleSendCompleteCallback);
            return _connection.SendAsync(muxedPacket);
        }

        private uint SendPendingPacketsLocked(ref SniPacket firstDone, ref uint firstStatus, ref List<(SniPacket Packet, uint Status)> extraDone)
        {
            Debug.Assert(_sessionLock.IsHeldByCurrentThread);
            while (true)
            {
                if (_sequenceNumber >= _sendHighwater)
                {
                    break;
                }
                if (_sendPacketQueue.Count == 0)
                {
                    _ackEvent?.Set();
                    break;
                }

                SniPacket packet = _sendPacketQueue.Peek();
                uint result = InternalSendAsync(packet);
                if (result == TdsEnums.SNI_QUEUE_FULL)
                {
                    break;
                }

                _sendPacketQueue.Dequeue();
                if (result != TdsEnums.SNI_SUCCESS_IO_PENDING)
                {
                    if (firstDone is null)
                    {
                        firstDone = packet;
                        firstStatus = result;
                    }
                    else
                    {
                        (extraDone ??= new List<(SniPacket, uint)>(2)).Add((packet, result));
                    }
                    if (result != TdsEnums.SNI_SUCCESS)
                    {
                        SniError err = SniLoadHandle.LastError ?? new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
                        Volatile.Write(ref _connectionError, _connectionError ?? err);
                        // Drain remaining queued packets with the failure status and wake blocked sync senders.
                        while (_sendPacketQueue.Count > 0)
                        {
                            SniPacket stranded = _sendPacketQueue.Dequeue();
                            (extraDone ??= new List<(SniPacket, uint)>(2)).Add((stranded, result));
                        }
                        try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                        return result;
                    }
                }
            }

            return TdsEnums.SNI_SUCCESS;
        }

        private void CompleteSyncDrainedPackets(SniPacket firstDone, uint firstStatus, List<(SniPacket Packet, uint Status)> extraDone)
        {
            if (firstDone is not null)
            {
                HandleSendComplete(firstDone, firstStatus);
            }
            if (extraDone is not null)
            {
                for (int i = 0; i < extraDone.Count; i++)
                {
                    HandleSendComplete(extraDone[i].Packet, extraDone[i].Status);
                }
            }
        }

        public override uint SendAsync(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket firstDone = null;
                uint firstStatus = TdsEnums.SNI_SUCCESS;
                List<(SniPacket Packet, uint Status)> extraDone = null;
                uint fastResult = TdsEnums.SNI_SUCCESS_IO_PENDING;
                bool sentFast = false;

                lock (_sessionLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                    }
                    SniError connError = Volatile.Read(ref _connectionError);
                    if (connError != null)
                    {
                        return SniCommon.ReportSNIError(connError);
                    }

                    if (_sendPacketQueue.Count == 0 && _sequenceNumber < _sendHighwater)
                    {
                        SniPacket muxedPacket = SetPacketSMUXHeader(packet);
                        muxedPacket.SetAsyncIOCompletionCallback(_handleSendCompleteCallback);
                        fastResult = _connection.SendAsync(muxedPacket);
                        sentFast = true;
                    }
                    else
                    {
                        packet.SetAsyncIOCompletionCallback(_handleSendCompleteCallback);
                        _sendPacketQueue.Enqueue(packet);
                        SendPendingPacketsLocked(ref firstDone, ref firstStatus, ref extraDone);
                    }
                }

                if (sentFast)
                {
                    return fastResult;
                }

                CompleteSyncDrainedPackets(firstDone, firstStatus, extraDone);
                return TdsEnums.SNI_SUCCESS_IO_PENDING;
            }
        }

        public override uint ReceiveAsync(ref SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                lock (_receiveQueueLock)
                {
                    int queueCount = _receivedPacketQueue.Count;
                    if (_connectionError != null)
                    {
                        return SniCommon.ReportSNIError(_connectionError);
                    }

                    if (queueCount == 0)
                    {
                        _asyncReceives++;
                        return TdsEnums.SNI_SUCCESS_IO_PENDING;
                    }

                    packet = _receivedPacketQueue.Dequeue();
                    if (queueCount == 1)
                    {
                        _packetEvent?.Reset();
                    }
                }

                lock (_sessionLock)
                {
                    _receiveHighwater++;
                }

                SendAckIfNecessary();
                return TdsEnums.SNI_SUCCESS;
            }
        }

        public void HandleReceiveError(SniPacket packet)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                bool notifyAsyncReceive;
                SniError error = SniLoadHandle.LastError ?? new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                lock (_receiveQueueLock)
                {
                    Volatile.Write(ref _connectionError, error);
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
                    }
                    notifyAsyncReceive = _asyncReceives > 0;
                    if (notifyAsyncReceive)
                    {
                        _asyncReceives--;
                    }
                }

                List<SniPacket> failedSendPackets = null;
                lock (_sessionLock)
                {
                    try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                    DrainSendQueueLocked(ref failedSendPackets);
                }

                FailQueuedSendPackets(failedSendPackets);

                if (notifyAsyncReceive)
                {
                    ((TdsParserStateObject)_callbackObject).ReadAsyncCallback(PacketHandle.FromManagedPacket(packet), 1);
                }
            }
        }

        public void HandleSendComplete(SniPacket packet, uint sniErrorCode)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                try
                {
                    Debug.Assert(_callbackObject != null);
                    ((TdsParserStateObject)_callbackObject).WriteAsyncCallback(PacketHandle.FromManagedPacket(packet), sniErrorCode);
                }
                finally
                {
                    _connection.ReturnPacket(packet);
                }
            }
        }

        public void HandleAck(uint highwater)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket firstDone = null;
                uint firstStatus = TdsEnums.SNI_SUCCESS;
                List<(SniPacket Packet, uint Status)> extraDone = null;
                lock (_sessionLock)
                {
                    if (_sendHighwater != highwater)
                    {
                        _sendHighwater = highwater;
                        SendPendingPacketsLocked(ref firstDone, ref firstStatus, ref extraDone);
                    }
                }
                CompleteSyncDrainedPackets(firstDone, firstStatus, extraDone);
            }
        }

        public void HandleReceiveComplete(SniPacket packet, uint highwater)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _connection.ReturnPacket(packet);
                return;
            }
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket firstDone = null;
                uint firstStatus = TdsEnums.SNI_SUCCESS;
                List<(SniPacket Packet, uint Status)> extraDone = null;
                bool deliveredAsync = false;
                bool disposedInsideLock = false;

                lock (_sessionLock)
                {
                    if (_sendHighwater != highwater)
                    {
                        _sendHighwater = highwater;
                        SendPendingPacketsLocked(ref firstDone, ref firstStatus, ref extraDone);
                    }

                    lock (_receiveQueueLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            disposedInsideLock = true;
                        }
                        else if (_asyncReceives == 0)
                        {
                            _receivedPacketQueue.Enqueue(packet);
                            _packetEvent?.Set();
                        }
                        else
                        {
                            _asyncReceives--;
                            _receiveHighwater++;
                            deliveredAsync = true;
                        }
                    }
                }

                if (disposedInsideLock)
                {
                    _connection.ReturnPacket(packet);
                    CompleteSyncDrainedPackets(firstDone, firstStatus, extraDone);
                    return;
                }

                try
                {
                    CompleteSyncDrainedPackets(firstDone, firstStatus, extraDone);
                }
                finally
                {
                    if (deliveredAsync)
                    {
                        try
                        {
                            Debug.Assert(_callbackObject != null);
                            ((TdsParserStateObject)_callbackObject).ReadAsyncCallback(PacketHandle.FromManagedPacket(packet), 0);
                        }
                        finally
                        {
                            _connection.ReturnPacket(packet);
                        }
                        SendAckIfNecessary();
                    }
                }
            }
        }

        private void SendAckIfNecessary()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            SniPacket ackPacket = null;
            bool returnPacket = false;
            lock (_sessionLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _receiveHighwater - _receiveHighwaterLastAck <= ACK_THRESHOLD)
                {
                    return;
                }
                ackPacket = RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 0);
                SetupSMUXHeader(0, SniSmuxFlags.SMUX_ACK);
                _currentHeader.Write(ackPacket.GetHeaderBuffer(SniSmuxHeader.HEADER_LENGTH));
                ackPacket.SetHeaderActive();
                ackPacket.SetAsyncIOCompletionCallback(_returnControlPacketCallback);
                uint status = _connection.SendAsync(ackPacket);
                returnPacket = status != TdsEnums.SNI_SUCCESS_IO_PENDING;
            }
            if (returnPacket)
            {
                ReturnPacket(ackPacket);
            }
        }

        public override uint Receive(out SniPacket packet, int timeoutInMilliseconds)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                packet = null;
                uint result = TdsEnums.SNI_SUCCESS_IO_PENDING;

                while (true)
                {
                    ManualResetEventSlim packetEv = null;
                    lock (_receiveQueueLock)
                    {
                        if (_connectionError != null)
                        {
                            return SniCommon.ReportSNIError(_connectionError);
                        }

                        int queueCount = _receivedPacketQueue.Count;
                        if (queueCount > 0)
                        {
                            packet = _receivedPacketQueue.Dequeue();
                            if (queueCount == 1)
                            {
                                _packetEvent?.Reset();
                            }
                            result = TdsEnums.SNI_SUCCESS;
                        }
                        else if (Volatile.Read(ref _disposed) == 0)
                        {
                            packetEv = _packetEvent ??= new ManualResetEventSlim(false);
                        }
                    }

                    if (result == TdsEnums.SNI_SUCCESS)
                    {
                        lock (_sessionLock)
                        {
                            _receiveHighwater++;
                        }
                        SendAckIfNecessary();
                        return result;
                    }

                    if (packetEv is null)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                        return TdsEnums.SNI_ERROR;
                    }

                    bool signaled;
                    try
                    {
                        signaled = packetEv.Wait(timeoutInMilliseconds);
                    }
                    catch (ObjectDisposedException)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                        return TdsEnums.SNI_ERROR;
                    }

                    if (!signaled)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTimeoutError, Strings.SNI_ERROR_11);
                        return TdsEnums.SNI_WAIT_TIMEOUT;
                    }
                }
            }
        }

        public override uint CheckConnection() => _connection.CheckConnection();

        public override void SetAsyncCallbacks(SniAsyncCallback receiveCallback, SniAsyncCallback sendCallback) { }

        public override void SetBufferSize(int bufferSize) { }

        public override uint EnableSsl(uint options, Connection.EncryptionInfoAccumulator encryptionInfo, CancellationToken cancellationToken) => _connection.EnableSsl(options, encryptionInfo, cancellationToken);

        public override void DisableSsl() => _connection.DisableSsl();

        public override SniPacket RentPacket(int headerSize, int dataSize) => _connection.RentPacket(headerSize, dataSize);

        public override void ReturnPacket(SniPacket packet) => _connection.ReturnPacket(packet);

#if DEBUG
        /// <summary>
        /// Test handle for killing underlying connection
        /// </summary>
        public override void KillConnection()
        {
            _connection.KillConnection();
        }
#endif
    }
}

#endif
