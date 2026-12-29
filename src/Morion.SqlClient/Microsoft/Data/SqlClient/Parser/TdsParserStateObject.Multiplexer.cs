// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.Parser
{
    internal partial class TdsParserStateObject
    {
        private Packet _partialPacket;
        internal Packet PartialPacket => _partialPacket;

        public void ProcessSniPacket(PacketHandle packet, uint error)
        {
            if (LocalAppContextSwitches.UseCompatibilityProcessSni)
            {
                ProcessSniPacketCompat(packet, error);
                return;
            }

            if (error != 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    // Do nothing with callback if closed or broken and error not 0 - callback can occur
                    // after connection has been closed.  PROBLEM IN NETLIB - DESIGN FLAW.
                    return;
                }

                AddError(_parser.ProcessSNIError(this));
                AssertValidState();
            }
            else
            {
                uint dataSize = 0;
                bool usedPartialPacket = false;
                uint getDataError = 0;

                if (TryTakeCompletedPartialPacket(out byte[] partialBuffer, out int partialLength))
                {
                    byte[] oldInBuff = _inBuff;
                    // the partial packet can contain more than a single packet worth of data so to consume the
                    //  partial packet we must use the CurrentLength not just the RequiredLength and then later
                    //  the multiplexer will split out the complete packet for consumption and maintain the
                    //  additional data
                    SetBuffer(partialBuffer, 0, partialLength);
                    ReturnSpareInBuffer(oldInBuff);
                    getDataError = TdsEnums.SNI_SUCCESS;
                    usedPartialPacket = true;
                }
                else
                {
                    PrepareInputBufferForRead();
                    getDataError = GetSniPacket(packet, ref dataSize);
                }

                if (getDataError == TdsEnums.SNI_SUCCESS)
                {
                    ProcessBufferedSniData(dataSize, usedPartialPacket);
                }
                else
                {
                    throw SQL.ParsingError(ParsingErrorState.ProcessSniPacketFailed);
                }
            }
        }

        internal void ProcessSniSlice(byte[] sliceBuffer, int sliceOffset, int sliceLength)
        {
            ReadOnlySpan<byte> slice = sliceBuffer.AsSpan(sliceOffset, sliceLength);
            if (LocalAppContextSwitches.UseCompatibilityProcessSni)
            {
                int compatMaxSliceLength = CanReuseCurrentInBufferForRead() ? _inBuff.Length : _packetSize;
                if (compatMaxSliceLength < sliceLength) throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                PrepareInputBufferForRead();
                slice.CopyTo(_inBuff);
                _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                _inBytesRead = sliceLength;
                _inBytesUsed = 0;
                if (_snapshot != null) { _snapshot.AppendPacketData(_inBuff, _inBytesRead); if (_snapshotStatus != SnapshotStatus.NotActive) _snapshot.MoveNext(); }
                SniReadStatisticsAndTracing();
                AssertValidState();
                return;
            }
            if (TryTakeCompletedPartialPacket(out byte[] partialBuffer, out int partialLength))
            {
                byte[] oldInBuff = _inBuff;
                SetBuffer(partialBuffer, 0, partialLength);
                ReturnSpareInBuffer(oldInBuff);
                ProcessBufferedSniData(0, usedPartialPacket: true);
                if (sliceLength > 0)
                {
                    AppendSliceToPartialPacket(sliceBuffer, sliceOffset, sliceLength);
                }
                return;
            }
            int maxSliceLength = CanReuseCurrentInBufferForRead() ? _inBuff.Length : _packetSize;
            if (maxSliceLength < sliceLength) throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
            PrepareInputBufferForRead();
            // Always copy synchronously into _inBuff so the lower POH packet buffer never escapes into MultiplexPackets.
            slice.CopyTo(_inBuff);
            ProcessBufferedSniData((uint)sliceLength, usedPartialPacket: false);
        }

        private bool CanReuseCurrentInBufferForRead()
        {
            return (_inBuff.Length == _packetSize || (_inBuff.Length < _packetSize && _inBytesRead == 0)) &&
                   !ReferenceEquals(_inBuff, _partialPacket?.Buffer) &&
                   (_snapshot == null || (_inBytesRead == 0 && !_snapshot.ContainsBuffer(_inBuff)));
        }

        private void PrepareInputBufferForRead()
        {
            if (CanReuseCurrentInBufferForRead())
            {
                _inBytesUsed = 0;
                _inBytesRead = 0;
                _bufferEpoch++;
                return;
            }

            byte[] oldInBuff = _inBuff;
            NewBuffer(_packetSize);
            ReturnSpareInBuffer(oldInBuff);
        }

        private void AppendSliceToPartialPacket(byte[] sliceBuffer, int sliceOffset, int sliceLength)
        {
            ReadOnlySpan<byte> slice = sliceBuffer.AsSpan(sliceOffset, sliceLength);
            Packet partialPacket = _partialPacket;
            if (partialPacket == null)
            {
                byte[] buffer = RentOrAllocateIoBuffer(Math.Max(_packetSize, sliceLength));
                slice.CopyTo(buffer);
                Packet p = RentPacket(buffer, sliceLength);
                SetupRemainderPacket(p);
                SetPartialPacket(p);
                return;
            }

            int currentLength = partialPacket.CurrentLength;
            int requiredLength = checked(currentLength + sliceLength);
            if (partialPacket.Buffer.Length < requiredLength)
            {
                int grownLength = ComputeGrownPartialPacketLength(partialPacket.Buffer.Length, requiredLength);
                byte[] oldBuffer = partialPacket.Buffer;
                byte[] grown = RentOrAllocateIoBuffer(Math.Max(_packetSize, grownLength));
                oldBuffer.AsSpan(0, currentLength).CopyTo(grown);
                partialPacket.Buffer = grown;
                ReturnSpareInBuffer(oldBuffer);
            }
            slice.CopyTo(partialPacket.Buffer.AsSpan(currentLength, sliceLength));
            partialPacket.CurrentLength = requiredLength;
            SetupRemainderPacket(partialPacket);
        }

        private void EnsurePartialPacketCapacity(Packet partialPacket, int requiredLength)
        {
            byte[] oldBuffer = partialPacket.Buffer;
            if (oldBuffer != null && oldBuffer.Length >= requiredLength)
            {
                return;
            }

            int currentLength = partialPacket.CurrentLength;
            byte[] grown = RentOrAllocateIoBuffer(Math.Max(_packetSize, requiredLength));
            if (oldBuffer != null && currentLength > 0)
            {
                oldBuffer.AsSpan(0, currentLength).CopyTo(grown);
            }
            partialPacket.Buffer = grown;
            ReturnSpareInBuffer(oldBuffer);
        }

        internal static int ComputeGrownPartialPacketLength(int currentBufferLength, int requiredLength)
        {
            if (requiredLength > Array.MaxLength)
            {
                throw new OutOfMemoryException(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
            }

            int doubled = currentBufferLength <= Array.MaxLength / 2
                ? currentBufferLength * 2
                : Array.MaxLength;
            return Math.Max(doubled, requiredLength);
        }

        private void ProcessBufferedSniData(uint dataSize, bool usedPartialPacket)
        {
                    if (_inBuff.Length < dataSize)
                    {
                        Debug.Assert(true, "Unexpected dataSize on Read");
                        throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                    }

                    if (!usedPartialPacket)
                    {
                        _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;

                        SetBuffer(_inBuff, 0, (int)dataSize);
                    }

                    bool recurse = false;
                    bool appended = false;
                    do
                    {
                        if (recurse && appended)
                        {
                            NewBuffer(_packetSize);
                            appended = false;
                        }
                        byte[] inputBuff = _inBuff;
                        Packet activePartial = Volatile.Read(ref _partialPacket);
                        MultiplexPackets(
                            inputBuff, _inBytesUsed, _inBytesRead,
                            activePartial,
                            out int newDataOffset,
                            out int newDataLength,
                            out Packet remainderPacket,
                            out bool consumeInputDirectly,
                            out bool consumePartialPacket,
                            out bool remainderPacketProduced,
                            out recurse
                        );

                        // Step 1: Detach completed partial packet with single-owner CAS before installing remainder or recycling buffers.
                        byte[] completedBuf = null;
                        int completedLen = 0;
                        if (consumePartialPacket)
                        {
                            Debug.Assert(activePartial != null && activePartial.RequiredLength == activePartial.CurrentLength);
                            completedBuf = activePartial.Buffer;
                            completedLen = activePartial.RequiredLength;
                            if (Interlocked.CompareExchange(ref _partialPacket, null, activePartial) == activePartial)
                            {
                                activePartial.DetachBufferAndDispose();
                                ReturnPacket(activePartial);
                            }
                            else
                            {
                                // DisposeCounters() won ownership of activePartial concurrently; discard any produced remainder safely.
                                if (remainderPacketProduced)
                                {
                                    ClearIfUnaliased(remainderPacket.DetachBufferAndDispose());
                                    ReturnPacket(remainderPacket);
                                }
                                SetBuffer(_inBuff, 0, 0);
                                break;
                            }
                        }

                        // Step 2: Install remainderPacket BEFORE NewBuffer / ReturnSpareInBuffer so inputBuff aliasing is visible.
                        if (remainderPacketProduced)
                        {
                            SetPartialPacket(remainderPacket);
                        }

                        // Step 3: Commit _inBuff / _snapshot state and return unused buffers safely.
                        if (consumePartialPacket)
                        {
                            SetBuffer(completedBuf, 0, completedLen);
                            if (_snapshot != null)
                            {
                                _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                                appended = true;
                            }
                            ReturnSpareInBuffer(inputBuff);
                        }
                        else if (consumeInputDirectly)
                        {
                            if (dataSize != newDataLength || 0 != newDataOffset) SetBuffer(_inBuff, newDataOffset, newDataLength);
                            if (_snapshot != null) { _snapshot.AppendPacketData(_inBuff, _inBytesRead); appended = true; }
                            else { SetBuffer(_inBuff, 0, _inBytesRead); }
                        }
                        else if (!ReferenceEquals(_inBuff, _partialPacket?.Buffer) && _inBuff.Length == _packetSize)
                        {
                            SetBuffer(_inBuff, 0, 0);
                        }
                        else
                        {
                            byte[] oldInBuff = _inBuff;
                            NewBuffer(_packetSize);
                            ReturnSpareInBuffer(oldInBuff);
                        }

                        // Step 4: Append at most one packet per callback so StateSnapshot.AssertCurrent() holds after MoveNext().
                        if (appended && recurse)
                        {
                            recurse = false;
                        }

                    } while (recurse && _snapshot != null);

                    if (_snapshot != null && _snapshotStatus != SnapshotStatus.NotActive && appended) _snapshot.MoveNext();

                    SniReadStatisticsAndTracing();
                    SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer {1}, In Bytes Read: {2}", ObjectID, _inBuff, (ushort)_inBytesRead);

                    AssertValidState();
        }

        private bool TryTakeCompletedPartialPacket(out byte[] partialBuffer, out int partialLength)
        {
            Packet partial = Volatile.Read(ref _partialPacket);
            if (partial != null && partial.ContainsCompletePacket &&
                Interlocked.CompareExchange(ref _partialPacket, null, partial) == partial)
            {
                partialBuffer = partial.Buffer;
                partialLength = partial.CurrentLength;
                partial.DetachBufferAndDispose();
                ReturnPacket(partial);
                return true;
            }

            partialBuffer = null;
            partialLength = 0;
            return false;
        }

        private void SetPartialPacket(Packet packet)
        {
            if (packet == null)
            {
                Volatile.Write(ref _partialPacket, null);
                return;
            }

            if (Volatile.Read(ref _spareBuffersDisposed))
            {
                ClearIfUnaliased(packet.DetachBufferAndDispose());
                return;
            }

            if (Interlocked.CompareExchange(ref _partialPacket, packet, null) != null)
            {
                byte[] buf = packet.DetachBufferAndDispose();
                ReturnPacket(packet);
                ReturnSpareInBuffer(buf);
                throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_Multiplexer_PartialPacketNotNull));
            }

            // Post-CAS Dekker check prevents resurrecting _partialPacket if DisposeCounters() ran concurrently.
            if (Volatile.Read(ref _spareBuffersDisposed) &&
                Interlocked.CompareExchange(ref _partialPacket, null, packet) == packet)
            {
                ClearIfUnaliased(packet.DetachBufferAndDispose());
            }
        }

        private void ClearPartialPacket()
        {
            Packet partialPacket = Interlocked.Exchange(ref _partialPacket, null);
            if (partialPacket != null)
            {
                partialPacket.DetachBufferAndDispose();
                ReturnPacket(partialPacket);
            }
        }

        // this check is used in two places that must be identical so it is
        // extracted into a method, do not inline this method
        internal bool PartialPacketContainsCompletePacket()
        {
            Packet partialPacket = _partialPacket;
            return partialPacket != null && partialPacket.ContainsCompletePacket;
        }

        private void MultiplexPackets(
            byte[] dataBuffer, int dataOffset, int dataLength,
            Packet partialPacket,
            out int newDataOffset,
            out int newDataLength,
            out Packet remainderPacket,
            out bool consumeInputDirectly,
            out bool consumePartialPacket,
            out bool createdRemainderPacket,
            out bool recurse
        )
        {
            Debug.Assert(dataBuffer != null);

            ReadOnlySpan<byte> data = dataBuffer.AsSpan(dataOffset, dataLength);
            remainderPacket = null;
            consumeInputDirectly = false;
            consumePartialPacket = false;
            createdRemainderPacket = false;
            recurse = false;

            newDataLength = dataLength;
            newDataOffset = dataOffset;

            int bytesConsumed = 0;

            if (partialPacket != null)
            {
                if (!partialPacket.HasDataLength)
                {
                    // we need to get enough bytes to read the packet header
                    int headerBytesNeeded = Math.Max(0, TdsEnums.HEADER_LEN - partialPacket.CurrentLength);
                    if (headerBytesNeeded > 0)
                    {
                        int headerBytesAvailable = Math.Min(data.Length, headerBytesNeeded);
                        EnsurePartialPacketCapacity(partialPacket, partialPacket.CurrentLength + headerBytesAvailable);

                        Span<byte> headerTarget = partialPacket.Buffer.AsSpan(partialPacket.CurrentLength, headerBytesAvailable);
                        ReadOnlySpan<byte> headerSource = data.Slice(0, headerBytesAvailable);
                        headerSource.CopyTo(headerTarget);

                        partialPacket.CurrentLength = partialPacket.CurrentLength + headerBytesAvailable;
                        bytesConsumed += headerBytesAvailable;
                        data = data.Slice(headerBytesAvailable);
                    }
                    if (partialPacket.HasHeader)
                    {
                        partialPacket.DataLength = Packet.GetDataLengthFromHeader(partialPacket);
                    }
                }

                if (partialPacket.HasDataLength)
                {
                    if (partialPacket.CurrentLength < partialPacket.RequiredLength)
                    {
                        // the packet length is known so take as much data as possible from the incoming
                        // data to try and complete the packet

                        int payloadBytesNeeded = partialPacket.DataLength - (partialPacket.CurrentLength - TdsEnums.HEADER_LEN);
                        int payloadBytesAvailable = Math.Min(data.Length, payloadBytesNeeded);
                        EnsurePartialPacketCapacity(partialPacket, partialPacket.RequiredLength);

                        ReadOnlySpan<byte> payloadSource = data.Slice(0, payloadBytesAvailable);
                        Span<byte> payloadTarget = partialPacket.Buffer.AsSpan(partialPacket.CurrentLength, payloadBytesAvailable);
                        payloadSource.CopyTo(payloadTarget);

                        partialPacket.CurrentLength = partialPacket.CurrentLength + payloadBytesAvailable;
                        bytesConsumed += payloadBytesAvailable;
                        data = data.Slice(payloadBytesAvailable);
                    }
                    else if (partialPacket.CurrentLength > partialPacket.RequiredLength)
                    {
                        // the partial packet contains a complete packet of data and also contains
                        // data from a following packet

                        // the TDS spec requires that all packets be of the defined packet size apart from
                        // the last packet of a response. This means that is should not possible to have more than
                        // 2 packet fragments in a single buffer like this:
                        //  - first packet caused the partial
                        //  - second packet is the one we have just unpacked
                        //  - third packet is the extra data we have found
                        // however, due to the timing of cancellation it is possible that a response token stream
                        // has ended before an attention message response is sent leaving us with a short final
                        // packet and an additional short cancel packet following it

                        // this should only happen when the caller is trying to consume the partial packet
                        // and does not have new input data

                        int remainderLength = partialPacket.CurrentLength - partialPacket.RequiredLength;

                        partialPacket.CurrentLength = partialPacket.RequiredLength;

                        remainderPacket = RentPacket(RentOrAllocateIoBuffer(Math.Max(_packetSize, remainderLength)), remainderLength);
                        remainderPacket.SetCreatedBy(1);

                        ReadOnlySpan<byte> remainderSource = partialPacket.Buffer.AsSpan(TdsEnums.HEADER_LEN + partialPacket.DataLength, remainderLength);
                        Span<byte> remainderTarget = remainderPacket.Buffer.AsSpan(0, remainderLength);
                        remainderSource.CopyTo(remainderTarget);

                        createdRemainderPacket = true;

                        recurse = SetupRemainderPacket(remainderPacket);
                    }

                    if (partialPacket.CurrentLength == partialPacket.RequiredLength)
                    {
                        // partial packet has been completed
                        consumePartialPacket = true;
                    }
                }

                if (bytesConsumed > 0)
                {
                    if (data.Length > 0)
                    {
                        // some data has been taken from the buffer and put into the partial
                        // packet buffer. We have data left so move the data we have to the
                        // start of the buffer so we can pass the buffer back as zero based
                        // to the caller avoiding offset calculations in the rest of this method
                        Buffer.BlockCopy(
                            dataBuffer, dataOffset + bytesConsumed, // from
                            dataBuffer, dataOffset, // to
                            dataLength - bytesConsumed // for
                        );
#if DEBUG
                        // for debugging purposes fill the removed data area with an easily
                        // recognisable pattern so we can see if it is misused
                        Span<byte> removed = dataBuffer.AsSpan(dataOffset + (dataLength - bytesConsumed), bytesConsumed);
                        removed.Fill(0xFF);
#endif

                        // then recreate the data span so that we're looking at the data
                        // that has been moved
                        data = dataBuffer.AsSpan(dataOffset, dataLength - bytesConsumed);
                    }

                    newDataLength = dataLength - bytesConsumed;
                }
            }

            // partial packet handling should not make decisions about consuming the input buffer
            Debug.Assert(!consumeInputDirectly);
            // partial packet handling may only create a remainder packet when it is trying to consume the partial packet and has no incoming data
            Debug.Assert(!createdRemainderPacket || data.Length == 0);

            if (data.Length > 0)
            {
                if (data.Length >= TdsEnums.HEADER_LEN)
                {
                    // we have enough bytes to read the packet header and see how
                    // much data we are expecting it to contain
                    int packetDataLength = Packet.GetDataLengthFromHeader(data);

                    if (data.Length == TdsEnums.HEADER_LEN + packetDataLength)
                    {
                        if (!consumePartialPacket)
                        {
                            // we can tell the caller that they should directly consume the data in
                            // the input buffer, this is the happy path
                            consumeInputDirectly = true;
                        }
                        else
                        {
                            // we took some data from the input to reconstruct the partial packet
                            // so we can't tell the caller to directly consume the packet in the
                            // input buffer, we need to construct a new remainder packet and then
                            // tell them to consume it
                            remainderPacket = RentPacket(dataBuffer, data.Length);
                            remainderPacket.SetCreatedBy(2);
                            createdRemainderPacket = true;
                            recurse = SetupRemainderPacket(remainderPacket);
                        }
                    }
                    else if (data.Length < TdsEnums.HEADER_LEN + packetDataLength)
                    {
                        // an incomplete packet so create a remainder packet to pass back
                        remainderPacket = RentPacket(dataBuffer, data.Length, packetDataLength);
                        remainderPacket.SetCreatedBy(3);
                        createdRemainderPacket = true;
                        recurse = SetupRemainderPacket(remainderPacket);
                    }
                    else // implied: current length > required length
                    {
                        // more data than required so need to split it out, but we can't do that
                        // here so we need to tell the caller to take the remainder packet and then
                        // call this function again
                        if (consumePartialPacket)
                        {
                            // we are already telling the caller to consume the partial packet so we
                            // can't tell them it to also consume the data in the buffer directly
                            // so create a remainder packet and pass it back.
                            Debug.Assert(dataOffset == 0);
                            if (dataOffset == 0)
                            {
                                remainderPacket = RentPacket(dataBuffer, data.Length);
                            }
                            else
                            {
                                byte[] remainderBuffer = RentOrAllocateIoBuffer(Math.Max(_packetSize, data.Length));
                                data.CopyTo(remainderBuffer);
                                remainderPacket = RentPacket(remainderBuffer, data.Length);
                            }
                            remainderPacket.SetCreatedBy(4);

                            createdRemainderPacket = true;

                            recurse = SetupRemainderPacket(remainderPacket);
                        }
                        else
                        {
                            newDataLength = TdsEnums.HEADER_LEN + packetDataLength;
                            int remainderLength = data.Length - (TdsEnums.HEADER_LEN + packetDataLength);
                            remainderPacket = RentPacket(RentOrAllocateIoBuffer(Math.Max(_packetSize, remainderLength)), remainderLength);
                            remainderPacket.SetCreatedBy(5);

                            ReadOnlySpan<byte> remainderSource = data.Slice(TdsEnums.HEADER_LEN + packetDataLength);
                            Span<byte> remainderTarget = remainderPacket.Buffer.AsSpan(0, remainderLength);
                            remainderSource.CopyTo(remainderTarget);
#if DEBUG
                            // for debugging purposes fill the removed data area with an easily
                            // recognisable pattern so we can see if it is misused
                            Span<byte> removed = dataBuffer.AsSpan(dataOffset + TdsEnums.HEADER_LEN + packetDataLength, remainderLength);
                            removed.Fill(0xFF);
#endif
                            createdRemainderPacket = true;
                            recurse = SetupRemainderPacket(remainderPacket);

                            consumeInputDirectly = true;
                        }
                    }
                }
                else
                {
                    // either:
                    // 1) we took some data from the input to reconstruct the partial packet
                    // 2) there was less than a single packet header of data received
                    // in both cases we can't tell the caller to directly consume the packet
                    // in the input buffer, we need to construct a new remainder packet with
                    // the incomplete data and let the caller deal with it
                    remainderPacket = RentPacket(dataBuffer, data.Length);
                    remainderPacket.SetCreatedBy(6);
                    createdRemainderPacket = true;
                    recurse = SetupRemainderPacket(remainderPacket);
                }
            }

            if (consumePartialPacket && consumeInputDirectly)
            {
                throw new InvalidOperationException(StringsHelper.GetString(Strings.SQL_Multiplexer_ConflictingConsumeModes));
            }
        }

        private static bool SetupRemainderPacket(Packet packet)
        {
            Debug.Assert(packet != null);
            bool containsFullPacket = false;
            if (packet.HasHeader)
            {
                packet.DataLength = Packet.GetDataLengthFromHeader(packet);
                if (packet.HasDataLength && packet.CurrentLength >= packet.RequiredLength)
                {
                    containsFullPacket = true;
                }
            }

            return containsFullPacket;
        }


        public void ProcessSniPacketCompat(PacketHandle packet, uint error)
        {
            if (error != 0)
            {
                if ((_parser.State == TdsParserState.Closed) || (_parser.State == TdsParserState.Broken))
                {
                    // Do nothing with callback if closed or broken and error not 0 - callback can occur
                    // after connection has been closed.  PROBLEM IN NETLIB - DESIGN FLAW.
                    return;
                }

                AddError(_parser.ProcessSNIError(this));
                AssertValidState();
            }
            else
            {
                PrepareInputBufferForRead();
                uint dataSize = 0;
                uint getDataError = SniPacketGetData(packet, _inBuff, ref dataSize);

                if (getDataError == TdsEnums.SNI_SUCCESS)
                {
                    if (_inBuff.Length < dataSize)
                    {
                        Debug.Assert(true, "Unexpected dataSize on Read");
                        throw SQL.InvalidInternalPacketSize(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage));
                    }

                    _lastSuccessfulIOTimer._value = DateTime.UtcNow.Ticks;
                    _inBytesRead = (int)dataSize;
                    _inBytesUsed = 0;

                    if (_snapshot != null)
                    {
                        _snapshot.AppendPacketData(_inBuff, _inBytesRead);
                        if (_snapshotStatus != SnapshotStatus.NotActive)
                        {
                            _snapshot.MoveNext();
#if DEBUG
                            _snapshot.AssertCurrent();
#endif
                        }
                    }

                    SniReadStatisticsAndTracing();
                    SqlClientEventSource.Log.TryAdvancedTraceBinEvent("TdsParser.ReadNetworkPacketAsyncCallback | INFO | ADV | State Object Id {0}, Packet read. In Buffer: {1}, In Bytes Read: {2}", ObjectID, _inBuff, _inBytesRead);

                    AssertValidState();
                }
                else
                {
                    throw SQL.ParsingError(ParsingErrorState.ProcessSniPacketFailed);
                }
            }
        }
    }
}
