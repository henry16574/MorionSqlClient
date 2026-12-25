// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using Microsoft.Data.Common;

namespace Microsoft.Data.SqlClient.Parser
{
    internal abstract partial class TdsParserStateObject
    {
        internal static void EnsureScratchCapacity(ref byte[] scratch, int requiredBytes, int preserveBytes = 0)
        {
            if (scratch != null && scratch.Length >= requiredBytes)
            {
                return;
            }

            byte[] next = ArrayPool<byte>.Shared.Rent(requiredBytes);
            if (scratch != null)
            {
                if (preserveBytes > 0)
                {
                    Buffer.BlockCopy(scratch, 0, next, 0, preserveBytes);
                }
                ArrayPool<byte>.Shared.Return(scratch, clearArray: false);
            }
            scratch = next;
        }

        internal TdsOperationStatus TryReadBytesIntoScratchWithContinue(int length, ref byte[] scratch)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            if (length < 0)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }

            if (length == 0)
            {
                AssertValidState();
                return TdsOperationStatus.Done;
            }

            if (_partialHeaderBytesRead == 0
                && _bTmpRead == 0
                && !IsSnapshotContinuing()
                && (_inBytesRead - _inBytesUsed) >= length
                && _inBytesPacket >= length)
            {
                EnsureScratchCapacity(ref scratch, length);
                Buffer.BlockCopy(_inBuff, _inBytesUsed, scratch, 0, length);
                _inBytesUsed += length;
                _inBytesPacket -= length;
                AssertValidState();
                return TdsOperationStatus.Done;
            }

            RequestContinue(true);
            (bool canContinue, bool _, bool _) = GetSnapshotStatuses();
            bool ownsStorage = canContinue && TryTakeOwnedScratchSnapshotStorage(scratch, out _);
            bool anotherColumnOwnsStorage = canContinue && !ownsStorage && PeekSnapshotStorage() is not null;
            bool useContinue = canContinue && !anotherColumnOwnsStorage;

            int startOffset = 0;
            if (ownsStorage)
            {
                startOffset = GetSnapshotTotalSize();
            }

            EnsureScratchCapacity(ref scratch, length, preserveBytes: startOffset);
            TdsOperationStatus result = TryReadByteArray(scratch, length, out _, startOffset, useContinue);
            if (result != TdsOperationStatus.Done)
            {
                if (result == TdsOperationStatus.NeedMoreData && useContinue)
                {
                    SaveScratchSnapshotStorage(scratch, length);
                }
                return result;
            }

            if (useContinue)
            {
                SetSnapshotStorage(null);
                ClearSnapshotDataSize();
            }

            AssertValidState();
            return TdsOperationStatus.Done;
        }

        private bool TryReadPlpIntoScratchSingleChunkFast(bool useContinue, ref byte[] scratch, out int totalBytesRead)
        {
            if (_bTmpRead == 0)
            {
                if (_longlen == 0 && _longlenleft == 0)
                {
                    if (useContinue)
                    {
                        SetSnapshotStorage(null);
                        ClearSnapshotDataSize();
                    }

                    AssertValidState();
                    totalBytesRead = 0;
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
                        EnsureScratchCapacity(ref scratch, chunkLen);
                        Buffer.BlockCopy(_inBuff, _inBytesUsed, scratch, 0, chunkLen);

                        _inBytesUsed += chunkLen + 4;
                        _inBytesPacket -= chunkLen + 4;
                        _longlenleft = 0;
                        _longlen = 0;

                        if (useContinue)
                        {
                            SetSnapshotStorage(null);
                            ClearSnapshotDataSize();
                        }

                        AssertValidState();
                        totalBytesRead = chunkLen;
                        return true;
                    }
                }
            }

            totalBytesRead = 0;
            return false;
        }

        internal TdsOperationStatus TryReadPlpIntoScratchWithContinue(ref byte[] scratch, out int totalBytesRead)
        {
            Debug.Assert(_syncOverAsync || !_asyncReadWithoutSnapshot, "This method is not safe to call when doing sync over async");
            totalBytesRead = 0;

            RequestContinue(true);
            (bool canContinue, bool _, bool isContinuing) = GetSnapshotStatuses();
            bool compatibilityMode = LocalAppContextSwitches.UseCompatibilityAsyncBehaviour;
            bool baseUseContinue = canContinue && !compatibilityMode;
            bool ownsStorage = _snapshot != null && baseUseContinue && TryTakeOwnedScratchSnapshotStorage(scratch, out _);
            bool anotherColumnOwnsStorage = _snapshot != null && baseUseContinue && !ownsStorage && PeekSnapshotStorage() is not null;
            bool useContinue = baseUseContinue && !anotherColumnOwnsStorage;

            if (!isContinuing && TryReadPlpIntoScratchSingleChunkFast(useContinue, ref scratch, out totalBytesRead))
            {
                return TdsOperationStatus.Done;
            }

            if (_longlen == 0)
            {
                Debug.Assert(_longlenleft == 0);
                if (useContinue && _snapshot != null)
                {
                    if (ownsStorage)
                    {
                        totalBytesRead = _snapshot.GetPacketDataOffset();
                    }
                    ClearSnapshotDataSize();
                }

                AssertValidState();
                return TdsOperationStatus.Done;
            }

            int offset = 0;
            if (_snapshot != null && ownsStorage)
            {
                offset = _snapshot.GetPacketDataOffset();
                totalBytesRead = offset;
            }

            if (offset == 0 && _longlen != TdsEnums.SQL_PLP_UNKNOWNLEN && _longlen <= (ulong)int.MaxValue)
            {
                EnsureScratchCapacity(ref scratch, (int)_longlen);
            }

            if (_longlenleft == 0)
            {
                TdsOperationStatus lenResult = TryReadPlpLength(false, out _);
                if (lenResult != TdsOperationStatus.Done)
                {
                    if (_snapshot != null && lenResult == TdsOperationStatus.NeedMoreData && useContinue)
                    {
                        SaveScratchSnapshotStorage(scratch);
                    }
                    return lenResult;
                }

                if (_longlenleft == 0)
                {
                    if (_snapshot != null && useContinue)
                    {
                        ClearSnapshotDataSize();
                        SetSnapshotStorage(null);
                    }
                    return TdsOperationStatus.Done;
                }
            }

            while (true)
            {
                int bytesToRead = checked((int)_longlenleft);
                int required = checked(offset + bytesToRead);
                EnsureScratchCapacity(ref scratch, required, preserveBytes: offset);

                TdsOperationStatus result = TryReadByteArray(
                    scratch.AsSpan(offset),
                    bytesToRead,
                    out int bytesRead,
                    writeRunningSizeToSnapshot: useContinue,
                    runningBaseOffset: offset);
                offset += bytesRead;
                totalBytesRead += bytesRead;
                _longlenleft -= (ulong)bytesRead;

                if (result != TdsOperationStatus.Done)
                {
                    if (_snapshot != null && result == TdsOperationStatus.NeedMoreData && useContinue)
                    {
                        SaveScratchSnapshotStorage(scratch);
                    }
                    return result;
                }

                if (_longlenleft == 0)
                {
                    result = TryReadPlpLength(false, out _);
                    if (result != TdsOperationStatus.Done)
                    {
                        if (_snapshot != null && result == TdsOperationStatus.NeedMoreData && useContinue)
                        {
                            SaveScratchSnapshotStorage(scratch);
                        }
                        return result;
                    }
                }

                AssertValidState();
                if (_longlenleft == 0)
                {
                    break;
                }
            }

            if (_snapshot != null && useContinue)
            {
                SetSnapshotStorage(null);
                ClearSnapshotDataSize();
            }

            return TdsOperationStatus.Done;
        }
    }
}
