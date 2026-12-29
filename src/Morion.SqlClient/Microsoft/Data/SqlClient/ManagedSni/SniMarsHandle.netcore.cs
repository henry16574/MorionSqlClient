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
        private uint _status = TdsEnums.SNI_UNINITIALIZED;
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
        private readonly SniAsyncCallback _returnSynPacketCallback;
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
        public override uint Status => Volatile.Read(ref _status);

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
                List<SniPacket> failedSendPackets = null;
                SniPacket finPacket = null;
                bool returnFinPacket = false;
                try
                {
                    finPacket = RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 0);
                }
                catch (Exception e)
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, Internal exception error = {1}, Member Name={2}", args0: ConnectionId, args1: e?.Message, args2: e?.GetType()?.Name);
                    SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                }

                // Drain queued sends and transmit SMUX_FIN within one _sessionLock critical section
                // so no in-flight SMUX_ACK / highwater advance can flush queued SMUX_DATA after SMUX_FIN.
                ManualResetEventSlim ackEv;
                lock (_sessionLock)
                {
                    ackEv = _ackEvent;
                    _ackEvent = null;
                    try { ackEv?.Set(); } catch (ObjectDisposedException) { }
                    DrainSendQueueLocked(ref failedSendPackets);

                    if (finPacket is not null)
                    {
                        try
                        {
                            _ = SendControlPacketLocked(finPacket, SniSmuxFlags.SMUX_FIN, _returnControlPacketCallback, out returnFinPacket);
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.INFO, "MARS Session Id {0}, Sent SMUX_FIN packet to terminate session.", args0: ConnectionId);
                        }
                        catch (Exception e)
                        {
                            returnFinPacket = true;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, Internal exception error = {1}, Member Name={2}", args0: ConnectionId, args1: e?.Message, args2: e?.GetType()?.Name);
                            SniCommon.ReportSNIError(SniProviders.SMUX_PROV, SniCommon.InternalExceptionError, e);
                        }
                    }
                }

                if (ackEv is not null)
                {
                    try { ackEv.Dispose(); } catch (ObjectDisposedException) { }
                }

                if (returnFinPacket && finPacket is not null)
                {
                    ReturnPacket(finPacket);
                }

                int asyncReceivesToNotify;
                SniError disposeError = null;
                ManualResetEventSlim packetEv;
                lock (_receiveQueueLock)
                {
                    while (_receivedPacketQueue.Count > 0)
                    {
                        _connection.ReturnPacket(_receivedPacketQueue.Dequeue());
                    }
                    packetEv = _packetEvent;
                    _packetEvent = null;
                    try { packetEv?.Set(); } catch (ObjectDisposedException) { }
                    asyncReceivesToNotify = _asyncReceives;
                    _asyncReceives = 0;
                    if (asyncReceivesToNotify > 0 || failedSendPackets is not null)
                    {
                        disposeError = Volatile.Read(ref _connectionError) ?? new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                    }
                }

                if (packetEv is not null)
                {
                    try { packetEv.Dispose(); } catch (ObjectDisposedException) { }
                }

                try
                {
                    FailQueuedSendPackets(failedSendPackets, disposeError);
                }
                finally
                {
                    FailPendingAsyncReceives(asyncReceivesToNotify, disposeError, nameof(Dispose));
                }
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

        private void FailPendingAsyncReceives(int asyncReceivesToNotify, SniError error, string caller)
        {
            if (asyncReceivesToNotify <= 0 || _callbackObject is not TdsParserStateObject stateObj)
            {
                return;
            }
            for (int i = 0; i < asyncReceivesToNotify; i++)
            {
                SniPacket errPacket = RentPacket(headerSize: 0, dataSize: 0);
                try
                {
                    if (error is not null)
                    {
                        SniLoadHandle.LastError = error;
                    }
                    stateObj.ReadAsyncCallback(PacketHandle.FromManagedPacket(errPacket), 1);
                }
                catch (Exception ex) when (Microsoft.Data.Common.ADP.IsCatchableExceptionType(ex))
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.ERR, "MARS Session Id {0}, {1} ReadAsyncCallback failed: {2}", args0: ConnectionId, args1: caller, args2: ex.Message);
                }
                finally
                {
                    ReturnPacket(errPacket);
                }
            }
        }

        internal void OnFinReceived()
        {
            DrainReceivedPackets();
            SniError finError = new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnTerminatedError, Strings.SNI_ERROR_2);
            SniError effectiveError;
            int asyncReceivesToNotify;
            ManualResetEventSlim packetEv = null;
            lock (_receiveQueueLock)
            {
                effectiveError = _connectionError ?? finError;
                Volatile.Write(ref _connectionError, effectiveError);
                asyncReceivesToNotify = _asyncReceives;
                _asyncReceives = 0;
                if (Volatile.Read(ref _disposed) != 0)
                {
                    packetEv = _packetEvent;
                    _packetEvent = null;
                }
                else
                {
                    try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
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
                FailPendingAsyncReceives(asyncReceivesToNotify, effectiveError, nameof(OnFinReceived));
            }
        }

        private static SniError ResolveNonSuccessError(SniError candidate) =>
            (candidate is not null && candidate != SniError.Success)
                ? candidate
                : new SniError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);

        private void FailSessionOnControlSendError(SniError transportError)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            SniError fallbackError = ResolveNonSuccessError(transportError);
            SniError effectiveError;
            int asyncReceivesToNotify;
            lock (_receiveQueueLock)
            {
                effectiveError = _connectionError ?? fallbackError;
                Volatile.Write(ref _connectionError, effectiveError);
                if (Volatile.Read(ref _disposed) == 0)
                {
                    try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
                }
                asyncReceivesToNotify = _asyncReceives;
                _asyncReceives = 0;
            }

            List<SniPacket> failedSendPackets = null;
            lock (_sessionLock)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                }
                DrainSendQueueLocked(ref failedSendPackets);
            }

            try
            {
                FailQueuedSendPackets(failedSendPackets, effectiveError);
            }
            finally
            {
                FailPendingAsyncReceives(asyncReceivesToNotify, effectiveError, nameof(ReturnControlPacketCallback));
            }
        }

        private void ReturnControlPacketCallback(SniPacket packet, uint sniErrorCode)
        {
            SniError sendError = sniErrorCode != TdsEnums.SNI_SUCCESS ? SniLoadHandle.LastError : null;
            _connection.ReturnPacket(packet);
            if (sniErrorCode != TdsEnums.SNI_SUCCESS)
            {
                FailSessionOnControlSendError(sendError);
            }
        }

        private void ReturnSynPacketCallback(SniPacket packet, uint sniErrorCode)
        {
            SniError sendError = sniErrorCode != TdsEnums.SNI_SUCCESS ? SniLoadHandle.LastError : null;
            _connection.ReturnPacket(packet);
            if (sniErrorCode != TdsEnums.SNI_SUCCESS)
            {
                _connection.RemoveSession(_sessionId);
                FailSessionOnControlSendError(sendError);
            }
        }

        public SniMarsHandle(SniMarsConnection connection, ushort sessionId, object callbackObject, bool async)
        {
            _sessionId = sessionId;
            _connection = connection;
            _connectionId = connection.ConnectionId;
            _callbackObject = callbackObject;
            _handleSendCompleteCallback = HandleSendComplete;
            _returnControlPacketCallback = ReturnControlPacketCallback;
            _returnSynPacketCallback = ReturnSynPacketCallback;
            _status = TdsEnums.SNI_SUCCESS;
        }

        internal uint SendSynPacket()
        {
            uint status = SendControlPacket(SniSmuxFlags.SMUX_SYN, _returnSynPacketCallback);
            if (status != TdsEnums.SNI_SUCCESS && status != TdsEnums.SNI_SUCCESS_IO_PENDING)
            {
                SniError err = ResolveNonSuccessError(SniLoadHandle.LastError);
                Volatile.Write(ref _connectionError, err);
                Volatile.Write(ref _status, TdsEnums.SNI_ERROR);
                SniLoadHandle.LastError = err;
                return status;
            }

            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniMarsHandle), EventType.INFO, "MARS Session Id {0}, Sent SMUX_SYN packet to start a new session, session Id {1}", args0: ConnectionId, args1: _sessionId);
            return status;
        }

        private uint SendControlPacket(SniSmuxFlags flags, SniAsyncCallback completionCallback)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
            {
                SniPacket packet = RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 0);
                bool returnPacket = true;
                try
                {
                    lock (_sessionLock)
                    {
                        return SendControlPacketLocked(packet, flags, completionCallback, out returnPacket);
                    }
                }
                finally
                {
                    if (returnPacket)
                    {
                        ReturnPacket(packet);
                    }
                }
            }
        }

        private uint SendControlPacketLocked(SniPacket packet, SniSmuxFlags flags, SniAsyncCallback completionCallback, out bool returnPacket)
        {
            Debug.Assert(_sessionLock.IsHeldByCurrentThread);
            SetupSMUXHeader(0, flags);
            _currentHeader.Write(packet.GetHeaderBuffer(SniSmuxHeader.HEADER_LENGTH));
            packet.SetHeaderActive();

            if (ProtocolVersion == SslProtocols.None)
            {
                packet.SetAsyncIOCompletionCallback(completionCallback);
                uint status = _connection.SendAsync(packet);
                returnPacket = status != TdsEnums.SNI_SUCCESS_IO_PENDING;
                return status;
            }
            else
            {
                returnPacket = true;
                return _connection.Send(packet);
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
                        if (_sendPacketQueue.Count == 0 && unchecked((int)(_sendHighwater - _sequenceNumber)) > 0)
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
            if (unchecked((int)(_sendHighwater - _sequenceNumber)) <= 0)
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
            while (Volatile.Read(ref _disposed) == 0)
            {
                if (unchecked((int)(_sendHighwater - _sequenceNumber)) <= 0)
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
                        SniError err = ResolveNonSuccessError(SniLoadHandle.LastError);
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
                if (firstStatus != TdsEnums.SNI_SUCCESS && Volatile.Read(ref _connectionError) is { } err)
                {
                    SniLoadHandle.LastError = err;
                }
                HandleSendComplete(firstDone, firstStatus);
            }
            if (extraDone is not null)
            {
                for (int i = 0; i < extraDone.Count; i++)
                {
                    if (extraDone[i].Status != TdsEnums.SNI_SUCCESS && Volatile.Read(ref _connectionError) is { } err)
                    {
                        SniLoadHandle.LastError = err;
                    }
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

                    if (_sendPacketQueue.Count == 0 && unchecked((int)(_sendHighwater - _sequenceNumber)) > 0)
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
                    if (_connectionError != null)
                    {
                        return SniCommon.ReportSNIError(_connectionError);
                    }
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return SniCommon.ReportSNIError(SniProviders.SMUX_PROV, 0, SniCommon.ConnNotUsableError, Strings.SNI_ERROR_19);
                    }

                    int queueCount = _receivedPacketQueue.Count;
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
                int asyncReceivesToNotify;
                SniError error = ResolveNonSuccessError(SniLoadHandle.LastError);
                SniError effectiveError;
                lock (_receiveQueueLock)
                {
                    effectiveError = _connectionError ?? error;
                    Volatile.Write(ref _connectionError, effectiveError);
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        try { _packetEvent?.Set(); } catch (ObjectDisposedException) { }
                    }
                    asyncReceivesToNotify = _asyncReceives;
                    _asyncReceives = 0;
                }

                List<SniPacket> failedSendPackets = null;
                lock (_sessionLock)
                {
                    try { _ackEvent?.Set(); } catch (ObjectDisposedException) { }
                    DrainSendQueueLocked(ref failedSendPackets);
                }

                try
                {
                    FailQueuedSendPackets(failedSendPackets, effectiveError);
                }
                finally
                {
                    FailPendingAsyncReceives(asyncReceivesToNotify, effectiveError, nameof(HandleReceiveError));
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
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }
                    if (unchecked((int)(highwater - _sendHighwater)) > 0)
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
            bool packetOwned = false;
            try
            {
                using (SqlClientSNIEventScope.Create(nameof(SniMarsHandle)))
                {
                    SniPacket firstDone = null;
                    uint firstStatus = TdsEnums.SNI_SUCCESS;
                    List<(SniPacket Packet, uint Status)> extraDone = null;
                    bool deliveredAsync = false;
                    bool disposedInsideLock = false;

                    lock (_sessionLock)
                    {
                        if (Volatile.Read(ref _disposed) != 0)
                        {
                            disposedInsideLock = true;
                        }
                        else
                        {
                            if (unchecked((int)(highwater - _sendHighwater)) > 0)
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
                                    packetOwned = true;
                                    _packetEvent?.Set();
                                }
                                else
                                {
                                    _asyncReceives--;
                                    _receiveHighwater++;
                                    deliveredAsync = true;
                                    packetOwned = true;
                                }
                            }
                        }
                    }

                    if (disposedInsideLock)
                    {
                        packetOwned = true;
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
                                SendAckIfNecessary();
                            }
                        }
                    }
                }
            }
            finally
            {
                if (!packetOwned)
                {
                    _connection.ReturnPacket(packet);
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
            uint status = TdsEnums.SNI_SUCCESS;
            SniError sendError = null;
            try
            {
                lock (_sessionLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || unchecked((int)(_receiveHighwater - _receiveHighwaterLastAck)) <= (int)ACK_THRESHOLD)
                    {
                        return;
                    }
                    ackPacket = RentPacket(headerSize: SniSmuxHeader.HEADER_LENGTH, dataSize: 0);
                    returnPacket = true;
                    SetupSMUXHeader(0, SniSmuxFlags.SMUX_ACK);
                    _currentHeader.Write(ackPacket.GetHeaderBuffer(SniSmuxHeader.HEADER_LENGTH));
                    ackPacket.SetHeaderActive();
                    ackPacket.SetAsyncIOCompletionCallback(_returnControlPacketCallback);
                    status = _connection.SendAsync(ackPacket);
                    returnPacket = status != TdsEnums.SNI_SUCCESS_IO_PENDING;
                    if (returnPacket && status != TdsEnums.SNI_SUCCESS)
                    {
                        sendError = ResolveNonSuccessError(SniLoadHandle.LastError);
                    }
                }
            }
            finally
            {
                if (returnPacket && ackPacket is not null)
                {
                    ReturnPacket(ackPacket);
                }
            }
            if (returnPacket && status != TdsEnums.SNI_SUCCESS)
            {
                FailSessionOnControlSendError(sendError);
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
