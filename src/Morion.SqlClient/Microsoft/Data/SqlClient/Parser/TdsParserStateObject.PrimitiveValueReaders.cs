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

        // This method is safe to call when doing async without snapshot
        internal TdsOperationStatus TryReadInt64(out long value)
        {
            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }
            }

            if ((_bTmpRead > 0) || (((_inBytesUsed + 8) > _inBytesRead) || (_inBytesPacket < 8)))
            {
                // If the long isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                int bytesRead;
                TdsOperationStatus result = TryReadByteArray(_bTmp.AsSpan(start: _bTmpRead), 8 - _bTmpRead, out bytesRead);
                if (result != TdsOperationStatus.Done)
                {
                    Debug.Assert(_bTmpRead + bytesRead <= 8, "Read more data than required");
                    _bTmpRead += bytesRead;
                    value = 0;
                    return result;
                }
                else
                {
                    Debug.Assert(_bTmpRead + bytesRead == 8, "TryReadByteArray returned true without reading all data required");
                    _bTmpRead = 0;
                    AssertValidState();
                    value = BinaryPrimitives.ReadInt64LittleEndian(_bTmp);
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // The entire long is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadInt64LittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 8;
                _inBytesPacket -= 8;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadUInt16(out ushort value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (((_inBytesUsed + 2) > _inBytesRead) || (_inBytesPacket < 2))
            {
                // If the uint16 isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.
                TdsOperationStatus result = TryReadByteArray(_bTmp, 2);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadUInt16LittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire uint16 is in the packet and in the buffer, so just return it
                // and take care of the counters.
                value = BinaryPrimitives.ReadUInt16LittleEndian(_inBuff.AsSpan(_inBytesUsed));
                _inBytesUsed += 2;
                _inBytesPacket -= 2;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        // This method is safe to call when doing async without replay
        internal TdsOperationStatus TryReadUInt32(out uint value)
        {
            if ((_inBytesPacket == 0) || (_inBytesUsed == _inBytesRead))
            {
                TdsOperationStatus result = TryPrepareBuffer();
                if (result != TdsOperationStatus.Done)
                {
                    value = 0;
                    return result;
                }
            }

            if ((_bTmpRead > 0) || (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4)))
            {
                // If the int isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                int bytesRead;
                TdsOperationStatus result = TryReadByteArray(_bTmp.AsSpan(start: _bTmpRead), 4 - _bTmpRead, out bytesRead);
                if (result != TdsOperationStatus.Done)
                {
                    Debug.Assert(_bTmpRead + bytesRead <= 4, "Read more data than required");
                    _bTmpRead += bytesRead;
                    value = 0;
                    return result;
                }
                else
                {
                    Debug.Assert(_bTmpRead + bytesRead == 4, "TryReadByteArray returned true without reading all data required");
                    _bTmpRead = 0;
                    AssertValidState();
                    value = BinaryPrimitives.ReadUInt32LittleEndian(_bTmp);
                    return TdsOperationStatus.Done;
                }
            }
            else
            {
                // The entire int is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadSingle(out float value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 4) > _inBytesRead) || (_inBytesPacket < 4))
            {
                // If the float isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                TdsOperationStatus result = TryReadByteArray(_bTmp, 4);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BinaryPrimitives.ReadSingleLittleEndian(_bTmp);
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire float is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BinaryPrimitives.ReadSingleLittleEndian(_inBuff.AsSpan(_inBytesUsed));

                _inBytesUsed += 4;
                _inBytesPacket -= 4;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadDouble(out double value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (((_inBytesUsed + 8) > _inBytesRead) || (_inBytesPacket < 8))
            {
                // If the double isn't fully in the buffer, or if it isn't fully in the packet,
                // then use ReadByteArray since the logic is there to take care of that.

                TdsOperationStatus result = TryReadByteArray(_bTmp, 8);
                if (result != TdsOperationStatus.Done)
                {
                    value = default;
                    return result;
                }

                AssertValidState();
                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(_bTmp));
                return TdsOperationStatus.Done;
            }
            else
            {
                // The entire double is in the packet and in the buffer, so just return it
                // and take care of the counters.

                value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(_inBuff.AsSpan(_inBytesUsed)));

                _inBytesUsed += 8;
                _inBytesPacket -= 8;

                AssertValidState();
                return TdsOperationStatus.Done;
            }
        }

        internal TdsOperationStatus TryReadString(int length, out string value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            int cBytes = length << 1;

            if (((_inBytesUsed + cBytes) > _inBytesRead) || (_inBytesPacket < cBytes))
            {
                if (_snapshot == null)
                {
                    byte[] rented = ArrayPool<byte>.Shared.Rent(cBytes);
                    try
                    {
                        TdsOperationStatus res = TryReadByteArray(rented.AsSpan(0, cBytes), cBytes);
                        if (res != TdsOperationStatus.Done)
                        {
                            value = null;
                            return res;
                        }

                        AssertValidState();
                        value = Encoding.Unicode.GetString(rented.AsSpan(0, cBytes));
                        return TdsOperationStatus.Done;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }

                TdsOperationStatus result = TryReadByteArrayWithContinue(cBytes, isPlp: false, out byte[] buf);
                if (result != TdsOperationStatus.Done)
                {
                    value = null;
                    return result;
                }

                AssertValidState();
                value = Encoding.Unicode.GetString(buf, 0, cBytes);
                return TdsOperationStatus.Done;
            }
            else
            {
                int offset = _inBytesUsed;
                _inBytesUsed += cBytes;
                _inBytesPacket -= cBytes;

                AssertValidState();
                value = Encoding.Unicode.GetString(_inBuff.AsSpan(offset, cBytes));
                return TdsOperationStatus.Done;
            }
        }

        internal bool TryReadPlpJsonStringFast(out string value)
        {
            if (_snapshot == null)
            {
                return TryReadContiguousSingleChunkPlpString(System.Text.Encoding.UTF8, canContinue: false, out value);
            }

            value = null;
            return false;
        }

        internal bool TryReadPlpBytesSingleChunkFast(out byte[] value)
        {
            if (_snapshot == null)
            {
                return TryReadPlpBytesSingleChunkFast(canContinue: false, out value);
            }

            value = null;
            return false;
        }

        internal bool TryReadPlpBytesSingleChunkFast(bool canContinue, out byte[] value)
        {
            if (_bTmpRead == 0)
            {
                if (_longlen == 0 && _longlenleft == 0)
                {
                    if (canContinue)
                    {
                        SetSnapshotStorage(null);
                        ClearSnapshotDataSize();
                    }

                    AssertValidState();
                    value = Array.Empty<byte>();
                    return true;
                }

                if (_longlenleft > 0
                    && _longlenleft <= (ulong)(int.MaxValue - 4)
                    && ((_longlen == _longlenleft) || (_longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)))
                {
                    int chunkLen = (int)_longlenleft;
                    if (chunkLen <= (_inBytesPacket - 4)
                        && chunkLen <= ((_inBytesRead - _inBytesUsed) - 4)
                        && BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed + chunkLen, 4)) == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                    {
                        int startOffset = _inBytesUsed;
                        byte[] arr = new byte[chunkLen];
                        Buffer.BlockCopy(_inBuff, startOffset, arr, 0, chunkLen);

                        _inBytesUsed += chunkLen + 4;
                        _inBytesPacket -= chunkLen + 4;
                        _longlenleft = 0;
                        _longlen = 0;

                        if (canContinue)
                        {
                            SetSnapshotStorage(null);
                            ClearSnapshotDataSize();
                        }

                        AssertValidState();
                        value = arr;
                        return true;
                    }
                }
            }

            value = null;
            return false;
        }

        internal bool TryReadContiguousSingleChunkPlpString(System.Text.Encoding encoding, bool canContinue, out string value)
        {
            if (_bTmpRead == 0
                && _longlenleft > 0
                && _longlenleft <= (ulong)(int.MaxValue - 4)
                && ((_longlen == _longlenleft) || (_longlen == TdsEnums.SQL_PLP_UNKNOWNLEN)))
            {
                int chunkLen = (int)_longlenleft;
                if (chunkLen <= (_inBytesPacket - 4)
                    && chunkLen <= ((_inBytesRead - _inBytesUsed) - 4)
                    && BinaryPrimitives.ReadUInt32LittleEndian(_inBuff.AsSpan(_inBytesUsed + chunkLen, 4)) == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                {
                    int startOffset = _inBytesUsed;
                    _inBytesUsed += chunkLen + 4;
                    _inBytesPacket -= chunkLen + 4;
                    _longlenleft = 0;
                    _longlen = 0;

                    if (canContinue)
                    {
                        SetSnapshotStorage(null);
                        ClearSnapshotDataSize();
                    }

                    AssertValidState();
                    value = encoding.GetString(_inBuff.AsSpan(startOffset, chunkLen));
                    return true;
                }
            }

            value = null;
            return false;
        }

        internal TdsOperationStatus TryReadStringWithEncoding(int length, System.Text.Encoding encoding, bool isPlp, out string value)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            if (encoding == null)
            {
                // Need to skip the current column before throwing the error - this ensures that the state shared between this and the data reader is consistent when calling DrainData
                if (isPlp)
                {
                    TdsOperationStatus result = _parser.TrySkipPlpValue((ulong)length, this, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        value = null;
                        return result;
                    }
                }
                else
                {
                    TdsOperationStatus result = TrySkipBytes(length);
                    if (result != TdsOperationStatus.Done)
                    {
                        value = null;
                        return result;
                    }
                }

                _parser.ThrowUnsupportedCollationEncountered(this);
            }
            byte[] buf = null;
            int offset = 0;
            RequestContinue(true);
            (bool canContinue, bool isStarting, bool isContinuing) = GetSnapshotStatuses();

            if (isPlp)
            {
                if (!isContinuing && TryReadContiguousSingleChunkPlpString(encoding, canContinue, out value))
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
                if (((_inBytesUsed + length) > _inBytesRead) || (_inBytesPacket < length))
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
                        if (!canContinue)
                        {
                            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
                            try
                            {
                                TdsOperationStatus rentedResult = TryReadByteArray(rented, length, out _, 0, false);
                                if (rentedResult != TdsOperationStatus.Done)
                                {
                                    value = null;
                                    return rentedResult;
                                }

                                AssertValidState();
                                value = encoding.GetString(rented, 0, length);
                                return TdsOperationStatus.Done;
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(rented);
                            }
                        }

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
                else
                {
                    // assign local to point to _inBuff
                    buf = _inBuff;
                    offset = _inBytesUsed;
                    _inBytesUsed += length;
                    _inBytesPacket -= length;

                    AssertValidState();
                }
            }

            // BCL optimizes to not use char[] underneath
            value = encoding.GetString(buf, offset, length);
            return TdsOperationStatus.Done;
        }

        internal ulong ReadPlpLength(bool returnPlpNullIfNull)
        {
            ulong value;
            Debug.Assert(_syncOverAsync, "Should not attempt pends in a synchronous call");
            TdsOperationStatus result = TryReadPlpLength(returnPlpNullIfNull, out value);
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return value;
        }

        // Reads the length of either the entire data or the length of the next chunk in a
        //   partially length prefixed data
        // After this call, call  ReadPlpBytes/ReadPlpUnicodeChars until the specified length of data
        // is consumed. Repeat this until ReadPlpLength returns 0 in order to read the
        // entire stream.
        // When this function returns 0, it means the data stream is read completely and the
        // plp state in the tdsparser is cleaned.
        internal TdsOperationStatus TryReadPlpLength(bool returnPlpNullIfNull, out ulong lengthLeft)
        {
            uint chunklen;
            // bool firstchunk = false;
            bool isNull = false;

            Debug.Assert(_longlenleft == 0, "Out of sync length read request");
            if (_longlen == 0)
            {
                // First chunk is being read. Find out what type of chunk it is
                long value;
                TdsOperationStatus result = TryReadInt64(out value);
                if (result != TdsOperationStatus.Done)
                {
                    lengthLeft = 0;
                    return result;
                }
                _longlen = (ulong)value;
                // firstchunk = true;
            }

            if (_longlen == TdsEnums.SQL_PLP_NULL)
            {
                _longlen = 0;
                _longlenleft = 0;
                isNull = true;
            }
            else
            {
                // Data is coming in uint chunks, read length of next chunk
                TdsOperationStatus result = TryReadUInt32(out chunklen);
                if (result != TdsOperationStatus.Done)
                {
                    lengthLeft = 0;
                    return result;
                }
                if (chunklen == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                {
                    _longlenleft = 0;
                    _longlen = 0;
                }
                else
                {
                    _longlenleft = chunklen;
                }
            }

            AssertValidState();

            if (isNull && returnPlpNullIfNull)
            {
                lengthLeft = TdsEnums.SQL_PLP_NULL;
                return TdsOperationStatus.Done;
            }

            lengthLeft = _longlenleft;
            return TdsOperationStatus.Done;
        }

        internal int ReadPlpBytesChunk(byte[] buff, int offset, int len)
        {
            Debug.Assert(_syncOverAsync, "Should not attempt pends in a synchronous call");
            Debug.Assert(_longlenleft > 0, "Read when no data available");

            int value;
            int bytesToRead = (int)Math.Min(_longlenleft, (ulong)len);
            TdsOperationStatus result = TryReadByteArray(buff.AsSpan(offset), bytesToRead, out value);
            _longlenleft -= (ulong)bytesToRead;
            if (result != TdsOperationStatus.Done)
            {
                throw SQL.SynchronousCallMayNotPend();
            }
            return value;
        }

        internal TdsOperationStatus TryReadPlpBytes(ref byte[] buff, int offset, int len, out int totalBytesRead)
        {
            bool canContinue = false;
            bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
            if (!compatibilityMode)
            {
                (canContinue, _, _) = GetSnapshotStatuses();
            }
            return TryReadPlpBytes(ref buff, offset, len, out totalBytesRead, canContinue, canContinue, compatibilityMode);
        }

        // Reads the requested number of bytes from a plp data stream, or the entire data if
        // requested length is -1 or larger than the actual length of data. First call to this method
        //  should be preceeded by a call to ReadPlpLength or ReadDataLength.
        // Returns the actual bytes read.
        // NOTE: This method must be retriable WITHOUT replaying a snapshot
        // Every time you call this method increment the offset and decrease len by the value of totalBytesRead
        internal TdsOperationStatus TryReadPlpBytes(ref byte[] buff, int offset, int len, out int totalBytesRead, bool canContinue, bool writeDataSizeToSnapshot, bool compatibilityMode)
        {
            totalBytesRead = 0;

            if (_longlen == 0)
            {
                Debug.Assert(_longlenleft == 0);
                if (buff == null)
                {
                    buff = Array.Empty<byte>();
                }

                AssertValidState();
                if (writeDataSizeToSnapshot && canContinue && _snapshot != null)
                {
                    // if there is a snapshot which it contains a stored plp buffer take it
                    // and try to use it if it is the right length
                    byte[] existingBuff = TryTakeSnapshotStorage() as byte[];
                    if (existingBuff != null)
                    {
                        buff = existingBuff;
                        totalBytesRead = _snapshot.GetPacketDataOffset();
                    }
                }
                return TdsOperationStatus.Done;       // No data
            }

            Debug.Assert(_longlen != TdsEnums.SQL_PLP_NULL, "Out of sync plp read request");
            Debug.Assert((buff == null && offset == 0) || (buff.Length >= offset + len), "Invalid length sent to ReadPlpBytes()!");

            int bytesLeft = len;

            // If total length is known up front, allocate the whole buffer in one shot instead of realloc'ing and copying over each time
            if (buff == null && _longlen != TdsEnums.SQL_PLP_UNKNOWNLEN)
            {
                if (_snapshot != null)
                {
                    if (compatibilityMode && _snapshotStatus != SnapshotStatus.NotActive)
                    {
                        // legacy replay path perf optimization
                        // if there is a snapshot which contains a stored plp buffer take it
                        // and try to use it if it is the right length
                        buff = TryTakeSnapshotStorage() as byte[];
                    }
                    else
                    {
                        // if there is a snapshot which it contains a stored plp buffer take it
                        // and try to use it if it is the right length
                        buff = TryTakeSnapshotStorage() as byte[];
                        if (buff != null && writeDataSizeToSnapshot && canContinue)
                        {
                            offset = _snapshot.GetPacketDataOffset();
                            totalBytesRead = offset;
                        }
                    }
                }


                if ((ulong)(buff?.Length ?? 0) != _longlen)
                {
                    // if the buffer is null or the wrong length create one to use
                    buff = new byte[(Math.Min((int)_longlen, len))];
                }
            }

            if (_longlenleft == 0)
            {
                TdsOperationStatus result = TryReadPlpLength(false, out _);
                if (result != TdsOperationStatus.Done || _longlenleft == 0)
                {
                    if (_snapshot != null)
                    {
                        if (writeDataSizeToSnapshot && canContinue && buff != null)
                        {
                            totalBytesRead = _snapshot.GetPacketDataOffset();
                            ClearSnapshotDataSize();
                        }
                        SetSnapshotStorage(null);
                    }
                    return result;
                }
            }

            if (buff == null)
            {
                buff = new byte[_longlenleft];
            }

            while (bytesLeft > 0)
            {
                int bytesToRead = (int)Math.Min(_longlenleft, (ulong)bytesLeft);
                if (buff.Length < (offset + bytesToRead))
                {
                    // Grow the array geometrically to avoid O(n^2) reallocations across PLP chunks.
                    int required = offset + bytesToRead;
                    int grown = buff.Length == 0 ? required : (int)Math.Min((long)Array.MaxLength, Math.Max((long)required, (long)buff.Length * 2));
                    byte[] newbuf = new byte[grown];
                    Buffer.BlockCopy(buff, 0, newbuf, 0, offset);
                    buff = newbuf;
                    newbuf = null;
                }

                TdsOperationStatus result = TryReadByteArray(buff.AsSpan(offset), bytesToRead, out int bytesRead);
                Debug.Assert(bytesRead <= bytesLeft, "Read more bytes than we needed");
                Debug.Assert((ulong)bytesRead <= _longlenleft, "Read more bytes than is available");

                bytesLeft -= bytesRead;
                offset += bytesRead;
                totalBytesRead += bytesRead;
                _longlenleft -= (ulong)bytesRead;
                if (result != TdsOperationStatus.Done)
                {
                    if (_snapshot != null)
                    {
                        if (compatibilityMode)
                        {
                            // legacy replay path perf optimization
                            // a partial read has happened so store the target buffer in the snapshot
                            // so it can be re-used when another packet arrives and we read again
                            SetSnapshotStorage(buff);
                        }
                        else if (canContinue)
                        {
                            // a partial read has happened so store the target buffer in the snapshot
                            // so it can be re-used when another packet arrives and we read again
                            SetSnapshotStorage(buff);
                            if (writeDataSizeToSnapshot)
                            {
                                AddSnapshotDataSize(bytesRead);
                            }
                        }
                    }
                    return result;
                }
                if (writeDataSizeToSnapshot && canContinue)
                {
                    AddSnapshotDataSize(bytesRead);
                }

                if (_longlenleft == 0)
                {
                    // Read the next chunk or cleanup state if hit the end
                    result = TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        if (_snapshot != null)
                        {
                            if (compatibilityMode)
                            {
                                // a partial read has happened so store the target buffer in the snapshot
                                // so it can be re-used when another packet arrives and we read again
                                SetSnapshotStorage(buff);
                            }
                            else if (result == TdsOperationStatus.NeedMoreData)
                            {
                                SetSnapshotStorage(buff);
                                // data bytes read from the current packet must be 0 here so do not save the snapshot data size
                            }
                        }
                        return result;
                    }
                }

                AssertValidState();

                // Catch the point where we read the entire plp data stream and clean up state
                if (_longlenleft == 0)   // Data read complete
                {
                    break;
                }
            }

            if (canContinue)
            {
                SetSnapshotStorage(null);
                ClearSnapshotDataSize();
            }
            return TdsOperationStatus.Done;
        }
        /////////////////////////////////////////
        // Value Skip Logic                    //
        /////////////////////////////////////////

        // Reads bytes from the buffer but doesn't return them, in effect simply deleting them.
        // Does not handle plp fields, need to use SkipPlpBytesValue for those.
        // Does not handle null values or NBC bitmask, ensure the value is not null before calling this method
        internal TdsOperationStatus TrySkipLongBytes(long num)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");

            while (num > 0)
            {
                int cbSkip = (int)Math.Min(int.MaxValue, num);
                TdsOperationStatus result = TryReadByteArray(Span<byte>.Empty, cbSkip);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                num -= cbSkip;
            }

            return TdsOperationStatus.Done;
        }

        // Reads bytes from the buffer but doesn't return them, in effect simply deleting them.
        internal TdsOperationStatus TrySkipBytes(int num)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            return TryReadByteArray(Span<byte>.Empty, num);
        }
    }
}
