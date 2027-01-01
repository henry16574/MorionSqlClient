// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Utilities;


namespace Microsoft.Data.SqlClient.Parser
{
    internal abstract partial class TdsParserStateObject
    {

        private byte[] RentOrAllocateIoBuffer(int minSize)
        {
            if (minSize <= _packetSize)
            {
                return RentSpareInBuffer(_packetSize);
            }
#if NET
            if (minSize >= HybridLargeIoBufferPool.LohThresholdBytes)
            {
                byte[] large = HybridLargeIoBufferPool.RentLarge(minSize);
                Array.Clear(large, 0, Math.Min(large.Length, TdsEnums.HEADER_LEN));
                return large;
            }
#endif
            return AllocateIoBuffer(minSize);
        }

        private void ClearIfUnaliased(byte[] buffer)
        {
            if (buffer != null &&
                !ReferenceEquals(buffer, _inBuff) &&
                (_snapshot == null || !_snapshot.ContainsBuffer(buffer)))
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
        }

        private Packet RentPacket(byte[] buffer, int currentLength, int dataLength = Packet.UnknownDataLength)
        {
            Packet packet = Interlocked.Exchange(ref _sparePacket0, null)
                ?? Interlocked.Exchange(ref _sparePacket1, null)
                ?? new Packet();
            packet.ResetForReuse(buffer, currentLength, dataLength);
            return packet;
        }

        private void ReturnPacket(Packet packet)
        {
            if (packet == null ||
                Volatile.Read(ref _spareBuffersDisposed) ||
                ReferenceEquals(packet, Volatile.Read(ref _partialPacket)))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _sparePacket0, packet, null) != null &&
                !ReferenceEquals(Volatile.Read(ref _sparePacket0), packet))
            {
                Interlocked.CompareExchange(ref _sparePacket1, packet, null);
            }

            if (Volatile.Read(ref _spareBuffersDisposed))
            {
                Interlocked.Exchange(ref _sparePacket0, null);
                Interlocked.Exchange(ref _sparePacket1, null);
            }
        }

        private void NormalizeInBufferToPacketSize()
        {
            if (_inBuff.Length != _packetSize ||
                ReferenceEquals(_inBuff, Volatile.Read(ref _partialPacket)?.Buffer) ||
                (_snapshot != null && _snapshot.ContainsBuffer(_inBuff)))
            {
                byte[] oldInBuff = _inBuff;
                NewBuffer(_packetSize);
                ReturnSpareInBuffer(oldInBuff);
            }
        }

        internal void ReturnSpareInBuffer(byte[] buffer)
        {
            if (buffer == null ||
                ReferenceEquals(buffer, _inBuff) ||
                ReferenceEquals(buffer, Volatile.Read(ref _partialPacket)?.Buffer) ||
                (_snapshot != null && _snapshot.ContainsBuffer(buffer)))
            {
                return;
            }

            // Leave explicit undersized probe buffers untouched and unpooled.
            if (buffer.Length < _packetSize)
            {
                return;
            }

#if NET
            if (buffer.Length >= HybridLargeIoBufferPool.LohThresholdBytes)
            {
                HybridLargeIoBufferPool.ReturnLarge(buffer);
                return;
            }
#endif
            if (Volatile.Read(ref _spareBuffersDisposed) || buffer.Length > _packetSize)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            if (_spareInBuffers != null)
            {
                for (int i = 0; i < _spareInBufferCount; i++)
                {
                    if (ReferenceEquals(_spareInBuffers[i], buffer))
                    {
                        return;
                    }
                }
            }

            if (_spareInBufferCount >= MaxSpareInBuffers)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            _spareInBuffers ??= new byte[MaxSpareInBuffers][];
            _spareInBuffers[_spareInBufferCount++] = buffer;
        }

        private void ClearSpareInBuffers()
        {
            if (_spareInBuffers != null)
            {
                for (int i = 0; i < _spareInBufferCount; i++)
                {
                    byte[] buf = _spareInBuffers[i];
                    if (buf != null)
                    {
                        Array.Clear(buf, 0, buf.Length);
                        _spareInBuffers[i] = null;
                    }
                }
                _spareInBufferCount = 0;
            }
        }

        private byte[] RentSpareOutBuffer(int size)
        {
            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool != null && Volatile.Read(ref _spareOutBufferSize) == size)
            {
                while (pool.TryGet(out byte[] buf))
                {
                    if (buf.Length == size)
                    {
                        return buf;
                    }
                    Array.Clear(buf, 0, buf.Length);
                }
            }

            return AllocateIoBuffer(size);
        }

        internal void ReturnSpareOutBuffer(byte[] buffer)
        {
            if (buffer == null)
            {
                return;
            }

            if (Volatile.Read(ref _spareBuffersDisposed) || Volatile.Read(ref _spareOutBufferSize) != buffer.Length)
            {
                Array.Clear(buffer, 0, buffer.Length);
                return;
            }

            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool == null)
            {
                ObjectPool<byte[]> created = new ObjectPool<byte[]>(MaxSpareOutBuffers);
                pool = Interlocked.CompareExchange(ref _spareOutBuffers, created, null) ?? created;
            }

            if (!pool.TryReturn(buffer))
            {
                Array.Clear(buffer, 0, buffer.Length);
            }
            else if (Volatile.Read(ref _spareBuffersDisposed))
            {
                while (pool.TryGet(out byte[] leaked))
                {
                    Array.Clear(leaked, 0, leaked.Length);
                }
            }
        }

        private void ClearSpareOutBuffers(int newSize)
        {
            Volatile.Write(ref _spareOutBufferSize, newSize);
            ObjectPool<byte[]> pool = _spareOutBuffers;
            if (pool != null)
            {
                while (pool.TryGet(out byte[] buf))
                {
                    Array.Clear(buf, 0, buf.Length);
                }
            }
        }

        internal void NewBuffer(int size)
        {
            _inBuff = RentSpareInBuffer(size);
            _inBytesUsed = 0;
            _inBytesRead = 0;
            _bufferEpoch++;
        }

        internal void EnsureNoUnreadDataBeforeTls()
        {
            // The packet multiplexer can hold data received after the pre-login response in
            // _partialPacket, so it must be rejected along with the active buffer state.
            if (_inBytesUsed != _inBytesRead ||
                _inBytesPacket != 0 ||
                _partialHeaderBytesRead != 0 ||
                _partialPacket != null)
            {
                throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
            }
        }

        internal ReadOnlySpan<byte> GetAvailableMetadataSpan(out int epoch)
        {
            epoch = _bufferEpoch;
            int available = Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed);
            return available > 0 ? new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, available) : ReadOnlySpan<byte>.Empty;
        }

        internal byte[] CurrentInBuffer => _inBuff;

        internal int CurrentBufferEpoch => _bufferEpoch;

        internal void ConsumeContiguousMetadataBytes(int byteCount)
        {
            Debug.Assert(byteCount > 0 && byteCount <= Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
            _inBytesUsed += byteCount;
            _inBytesPacket -= byteCount;
            HasReceivedColumnMetadata = true;
            AssertValidState();
        }

        // This ensure that there is data available to be read in the buffer and that the header has been processed
        // NOTE: This method (and all it calls) should be retryable without replaying a snapshot
        internal TdsOperationStatus TryPrepareBuffer()
        {
            Debug.Assert(_inBuff != null, "packet buffer should not be null!");

            // Header spans packets, or we haven't read the header yet - process header
            if ((_inBytesPacket == 0) && (_inBytesUsed < _inBytesRead))
            {
                _bufferEpoch++;
                TdsOperationStatus result = TryProcessHeader();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                Debug.Assert(_inBytesPacket != 0, "_inBytesPacket cannot be 0 after processing header!");
                AssertValidState();
            }

            // If we're out of data, need to read more
            if (_inBytesUsed == _inBytesRead)
            {
                _bufferEpoch++;
                // If the _inBytesPacket is not zero, then we have data left in the packet, but the data in the packet
                // spans the buffer, so we can read any amount of data possible, and we do not need to call ProcessHeader
                // because there isn't a header at the beginning of the data that we are reading.
                if (_inBytesPacket > 0)
                {
                    TdsOperationStatus result = TryReadNetworkPacket();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                else if (_inBytesPacket == 0)
                {
                    // Else we have finished the packet and so we must read as much data as possible
                    TdsOperationStatus result = TryReadNetworkPacket();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    result = TryProcessHeader();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }

                    Debug.Assert(_inBytesPacket != 0, "_inBytesPacket cannot be 0 after processing header!");
                    if (_inBytesUsed == _inBytesRead)
                    {
                        // we read a header but didn't get anything else except it
                        // VSTS 219884: it can happen that the TDS packet header and its data are split across two network packets.
                        // Read at least one more byte to get/cache the first data portion of this TDS packet
                        result = TryReadNetworkPacket();
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                    }
                }
                else
                {
                    Debug.Fail("entered negative _inBytesPacket loop");
                }
                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal bool _preferJsonString;

        internal void ResetBuffer()
        {
            _outBytesUsed = _outputHeaderLen;
            _preferJsonString = false;
        }

        internal void ResetPacketCounters()
        {
            _outputPacketNumber = 1;
            _outputPacketCount = 0;
        }

        internal bool SetPacketSize(int size)
        {
            if (size > TdsEnums.MAX_PACKET_SIZE)
            {
                throw SQL.InvalidPacketSize();
            }
            Debug.Assert(size >= 1, "Cannot set packet size to less than 1.");
            Debug.Assert((_outBuff == null && _inBuff == null) ||
                          (_outBuff.Length == _packetSize),
                          "Buffers are not in consistent state");
            Debug.Assert((_outBuff == null && _inBuff == null) ||
                          this == _parser._physicalStateObj,
                          "SetPacketSize should only be called on a stateObj with null buffers on the physicalStateObj!");
            Debug.Assert(_inBuff == null
                          ||
                          (
                           _outBytesUsed == (_outputHeaderLen + BitConverter.ToInt32(_outBuff, _outputHeaderLen)) &&
                           _outputPacketNumber == 1)
                          ||
                          (_outBytesUsed == _outputHeaderLen && _outputPacketNumber == 1),
                          "SetPacketSize called with data in the buffer!");

            SqlClientEventSource.Log.TryTraceEvent("{0}.{1} | Info | State Object Id {2}, Setting packet size to {3}",
                nameof(TdsParserStateObject), nameof(SetPacketSize), _objectID, size);

            bool packetSizeChanged = _outBuff == null || _packetSize != size;
            if (packetSizeChanged || _inBuff == null || _inBuff.Length != size)
            {
                // Validate bounds BEFORE mutating _packetSize or clearing spare pools.
                int remainingData = 0;
                if (_inBuff != null && size != _inBuff.Length && _inBytesRead > _inBytesUsed)
                {
                    remainingData = _inBytesRead - _inBytesUsed;
                    if (remainingData > _inBuff.Length - _inBytesUsed || size < remainingData)
                    {
                        string errormessage = StringsHelper.GetString(Strings.SQL_InvalidInternalPacketSize) + ' ' + _inBuff.Length + ", " + _inBytesUsed + ", " + remainingData + ", " + size;
                        throw SQL.InvalidInternalPacketSize(errormessage);
                    }
                }

                if (packetSizeChanged)
                {
                    _packetSize = size;
                    ClearSpareInBuffers();
                    ClearSpareOutBuffers(size);
                }

                // Allocate or re-allocate _inBuff.
                if (_inBuff == null)
                {
                    NewBuffer(size);
                }
                else if (size != _inBuff.Length)
                {
                    // If new size is other than existing...
                    if (remainingData > 0)
                    {
                        // if we still have data left in the buffer we must keep that array reference and then copy into new one
                        byte[] temp = _inBuff;
                        byte[] inBuff = packetSizeChanged ? AllocateIoBuffer(size) : RentSpareInBuffer(size);
                        Buffer.BlockCopy(temp, _inBytesUsed, inBuff, 0, remainingData);
                        SetBuffer(inBuff, 0, remainingData);
                        if (!packetSizeChanged)
                        {
                            ReturnSpareInBuffer(temp);
                        }

                        AssertValidState();
                    }
                    else
                    {
                        // buffer is empty - switch to a buffer of the target size
                        byte[] temp = _inBuff;
                        NewBuffer(size);
                        if (!packetSizeChanged)
                        {
                            ReturnSpareInBuffer(temp);
                        }
                    }
                }

                if (packetSizeChanged)
                {
                    // Always re-allocate _outBuff - assert is above to verify state.
                    if (_outBuff == null || _outBuff.Length != size)
                    {
                        _outBuff = AllocateIoBuffer(size);
                    }
                    _outBytesUsed = _outputHeaderLen;

                    AssertValidState();
                    return true;
                }

                AssertValidState();
            }

            return false;
        }

        internal int GetPacketSize()
        {
            return _packetSize;
        }

        ///////////////////////////////////////
        // Buffer read methods - data values //
        ///////////////////////////////////////

        // look at the next byte without pulling it off the wire, don't just return _inBytesUsed since we may
        // have to go to the network to get the next byte.
        internal TdsOperationStatus TryPeekByte(out byte value)
        {
            TdsOperationStatus result = TryReadByte(out value);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            // now do fixup
            _inBytesPacket++;
            _inBytesUsed--;

            AssertValidState();
            return TdsOperationStatus.Done;
        }

        // Takes a byte array, an offset, and a len and fills the array from the offset to len number of
        // bytes from the in buffer.
        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len)
        {
            return TryReadByteArray(buff, len, out _, 0, false);
        }

        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead)
        {
            return TryReadByteArray(buff, len, out totalRead, 0, false);
        }

        // NOTE: This method must be retriable WITHOUT replaying a snapshot
        // Every time you call this method increment the offset and decrease len by the value of totalRead
        public TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead, int startOffset, bool writeDataSizeToSnapshot)
        {
            totalRead = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            Debug.Assert(buff.IsEmpty || buff.Length >= len, "Invalid length sent to ReadByteArray()!");


            totalRead += startOffset;
            len -= startOffset;

            // loop through and read up to array length
            while (len > 0)
            {
                if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
                {
                    TdsOperationStatus result = TryPrepareBuffer();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                int bytesToRead = Math.Min(len, Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
                Debug.Assert(bytesToRead > 0, "0 byte read in TryReadByteArray");
                if (!buff.IsEmpty)
                {
                    ReadOnlySpan<byte> copyFrom = new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, bytesToRead);
                    Span<byte> copyTo = buff.Slice(totalRead, bytesToRead);
                    copyFrom.CopyTo(copyTo);
                }

                totalRead += bytesToRead;
                _inBytesUsed += bytesToRead;
                _inBytesPacket -= bytesToRead;
                len -= bytesToRead;

                if (writeDataSizeToSnapshot)
                {
                    AddSnapshotDataSize(bytesToRead);
                }

                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadByteArray(Span<byte> buff, int len, out int totalRead, bool writeRunningSizeToSnapshot, int runningBaseOffset)
        {
            totalRead = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            Debug.Assert(buff.IsEmpty || buff.Length >= len, "Invalid length sent to ReadByteArray()!");

            while (len > 0)
            {
                if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
                {
                    TdsOperationStatus result = TryPrepareBuffer();
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                int bytesToRead = Math.Min(len, Math.Min(_inBytesPacket, _inBytesRead - _inBytesUsed));
                Debug.Assert(bytesToRead > 0, "0 byte read in TryReadByteArray");
                if (!buff.IsEmpty)
                {
                    ReadOnlySpan<byte> copyFrom = new ReadOnlySpan<byte>(_inBuff, _inBytesUsed, bytesToRead);
                    Span<byte> copyTo = buff.Slice(totalRead, bytesToRead);
                    copyFrom.CopyTo(copyTo);
                }

                totalRead += bytesToRead;
                _inBytesUsed += bytesToRead;
                _inBytesPacket -= bytesToRead;
                len -= bytesToRead;

                if (writeRunningSizeToSnapshot)
                {
                    SetSnapshotRunningDataSize(runningBaseOffset + totalRead);
                }

                AssertValidState();
            }

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadByteArrayWithContinue(int length, bool isPlp, out byte[] value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            // Legacy non-PLP lengths are 32-bit protocol values. A malformed 0xFFFFFFFF reaches
            // here as -1, which must not be treated as an empty value and leave bytes unconsumed.
            if (!isPlp && length < 0)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }

            byte[] buf = null;
            RequestContinue(true);
            (bool canContinue, bool _, bool isContinuing) = GetSnapshotStatuses();

            if (isPlp)
            {
                if (!isContinuing && TryReadPlpBytesSingleChunkFast(canContinue, out value))
                {
                    return TdsOperationStatus.Done;
                }

                bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
                TdsOperationStatus result = TryReadPlpBytes(ref buf, 0, int.MaxValue, out length, canContinue && !compatibilityMode, canContinue && !compatibilityMode, compatibilityMode);
                if (result != TdsOperationStatus.Done)
                {
                    value = null;
                    return result;
                }

                if (buf != null && buf.Length != length)
                {
                    Array.Resize(ref buf, length);
                }

                AssertValidState();
            }
            else
            {
                int startOffset = 0;
                if (canContinue)
                {
                    buf = TryTakeSnapshotStorage() as byte[];
                    Debug.Assert(buf != null || !isContinuing, "if continuing stored buffer must be present to contain previous data to continue from");
                    Debug.Assert(buf == null || buf.Length == length, "stored buffer length must be null or must have been created with the correct length");

                    if (buf != null)
                    {
                        startOffset = GetSnapshotTotalSize();
                    }
                }

                if (buf == null || buf.Length < length)
                {
                    buf = new byte[length];
                }

                TdsOperationStatus result = TryReadByteArray(buf, length, out _, startOffset, canContinue);

                if (result != TdsOperationStatus.Done)
                {
                    if (result == TdsOperationStatus.NeedMoreData)
                    {
                        if (canContinue)
                        {
                            SetSnapshotStorage(buf);
                        }
                    }
                    value = null;
                    return result;
                }

                AssertValidState();

            }

            value = buf;
            return TdsOperationStatus.Done;
        }

        // Takes no arguments and returns a byte from the buffer.  If the buffer is empty, it is filled
        // before the byte is returned.
        internal TdsOperationStatus TryReadByte(out byte value)
        {
            Debug.Assert(_inBytesUsed >= 0 && _inBytesUsed <= _inBytesRead, "ERROR - TDSParser: _inBytesUsed < 0 or _inBytesUsed > _inBytesRead");
            value = 0;

#if DEBUG
            if (_snapshot != null && _snapshot.DoPend())
            {
                _networkPacketTaskSource = new TaskCompletionSource<object>();
                Interlocked.MemoryBarrier();

                if (s_forcePendingReadsToWaitForUser)
                {
                    _realNetworkPacketTaskSource = new TaskCompletionSource<object>();
                    _realNetworkPacketTaskSource.SetResult(null);
                }
                else
                {
                    _networkPacketTaskSource.TrySetResult(null);
                }
                return TdsOperationStatus.InvalidData;
            }
#endif

            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            // decrement the number of bytes left in the packet
            _inBytesPacket--;

            Debug.Assert(_inBytesPacket >= 0, "ERROR - TDSParser: _inBytesPacket < 0");

            // return the byte from the buffer and increment the counter for number of bytes used in the in buffer
            value = (_inBuff[_inBytesUsed++]);

            AssertValidState();
            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryReadChar(out char value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the char isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = '\0';
                    return result;
                }

                AssertValidState();
                value = (char)BinaryPrimitives.ReadUInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire char is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = (char)BinaryPrimitives.ReadUInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadInt16(out short value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the int16 isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire int16 is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadInt32(out int value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4))
            {
                // If the int isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 4);
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadInt32LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire int is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }
    }
}
