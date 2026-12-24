// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers.Binary;
using System.Data;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient
{
    public partial class SqlDataReader
    {
        /// <summary>
        /// Performs a zero-allocation wire-length pre-scan over the current contiguous TDS buffer
        /// to determine whether all columns up through <paramref name="targetColumn"/> (preserving a
        /// 1-byte peek margin) are already buffered in memory without false negatives caused by
        /// conservative <c>meta.length</c> upper-bound estimates.
        /// </summary>
        private bool TryPreScanColumnsInCurrentBuffer(
            int targetColumn,
            bool headerOnly,
            int initialBytesRemaining)
        {
            if (_stateObj == null
                || _metaData == null
                || _stateObj._partialHeaderBytesRead != 0
                || _stateObj._bTmpRead != 0
                || _stateObj.IsSnapshotContinuing())
            {
                return false;
            }

            if (initialBytesRemaining < 0)
            {
                return false;
            }

            int startOffset = _stateObj._inBytesUsed;
            int currentColumn = _sharedState._nextColumnHeaderToRead;

            if (targetColumn >= _sharedState._nextColumnDataToRead
                && _sharedState._nextColumnDataToRead < currentColumn)
            {
                if (_sharedState._columnDataBytesRemaining < 0
                    || _sharedState._columnDataBytesRemaining > initialBytesRemaining)
                {
                    return false;
                }

                // If currently mid-PLP column with remaining length/chunks, defer to conservative path.
                if (_sharedState._nextColumnDataToRead >= 0
                    && _sharedState._nextColumnDataToRead < _metaData.Length
                    && _metaData[_sharedState._nextColumnDataToRead].MetaType.IsPlp
                    && (_sharedState._columnDataBytesRemaining != 0 || _stateObj._longlen != 0 || _stateObj._longlenleft != 0))
                {
                    return false;
                }

                startOffset += (int)_sharedState._columnDataBytesRemaining;
                initialBytesRemaining -= (int)_sharedState._columnDataBytesRemaining;
            }

            byte[]? inBuff = _stateObj.CurrentInBuffer;
            if (inBuff == null || (uint)startOffset > (uint)inBuff.Length || initialBytesRemaining > inBuff.Length - startOffset)
            {
                return false;
            }

            ReadOnlySpan<byte> span = inBuff.AsSpan(startOffset, initialBytesRemaining);
            int pos = 0;

            while (currentColumn <= targetColumn)
            {
                if (!_stateObj.IsNullCompressionBitSet(currentColumn))
                {
                    var colMeta = _metaData[currentColumn];
                    var metaType = colMeta.MetaType;
                    byte tdsType = colMeta.TdsType;

                    SqlDbType sqlDbType = metaType.SqlDbType;
                    if (sqlDbType is SqlDbType.Variant or SqlDbType.Structured or SqlDbType.Udt
                        || (metaType.IsLong && !metaType.IsPlp))
                    {
                        return false;
                    }

                    if (metaType.IsPlp)
                    {
                        if (span.Length - pos < 8)
                        {
                            return false;
                        }

                        ulong totalLen = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(pos));
                        pos += 8;

                        if (totalLen != TdsEnums.SQL_PLP_NULL)
                        {
                            if (currentColumn == targetColumn && headerOnly)
                            {
                                // TryReadPlpLength reads both the 8-byte total length and the first 4-byte chunk length.
                                return span.Length - pos >= 4;
                            }

                            while (true)
                            {
                                if (span.Length - pos < 4)
                                {
                                    return false;
                                }

                                uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(pos));
                                pos += 4;

                                if (chunkLen == TdsEnums.SQL_PLP_CHUNK_TERMINATOR)
                                {
                                    break;
                                }

                                if (chunkLen > (uint)(span.Length - pos))
                                {
                                    return false;
                                }

                                pos += (int)chunkLen;
                            }
                        }
                    }
                    else if (tdsType == TdsEnums.SQLVECTOR)
                    {
                        if (span.Length - pos < 2)
                        {
                            return false;
                        }

                        ushort vecLen = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos));
                        pos += 2;

                        if (vecLen != TdsEnums.SQL_USHORTVARMAXLEN && (currentColumn < targetColumn || !headerOnly))
                        {
                            if (vecLen > span.Length - pos)
                            {
                                return false;
                            }

                            pos += vecLen;
                        }
                    }
                    else
                    {
                        int dataLen;
                        switch (tdsType & TdsEnums.SQLLenMask)
                        {
                            case TdsEnums.SQLFixedLen:
                                dataLen = (0x01 << ((tdsType & 0x0c) >> 2)) & 0xff;
                                break;

                            case TdsEnums.SQLZeroLen:
                                dataLen = 0;
                                break;

                            case TdsEnums.SQLVarLen:
                            case TdsEnums.SQLVarCnt:
                                if ((tdsType & 0x80) != 0)
                                {
                                    if (span.Length - pos < 2)
                                    {
                                        return false;
                                    }

                                    ushort u16 = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos));
                                    pos += 2;
                                    dataLen = u16 == TdsEnums.SQL_USHORTVARMAXLEN ? 0 : u16;
                                }
                                else if ((tdsType & 0x0c) == 0)
                                {
                                    if (span.Length - pos < 4)
                                    {
                                        return false;
                                    }

                                    int i32 = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos));
                                    pos += 4;
                                    if (i32 < 0)
                                    {
                                        return false;
                                    }

                                    dataLen = i32;
                                }
                                else
                                {
                                    if (pos >= span.Length)
                                    {
                                        return false;
                                    }

                                    dataLen = span[pos++];
                                }
                                break;

                            default:
                                return false;
                        }

                        if (currentColumn < targetColumn || !headerOnly)
                        {
                            if (dataLen > span.Length - pos)
                            {
                                return false;
                            }

                            pos += dataLen;
                        }
                    }
                }

                currentColumn++;
            }

            return true;
        }
    }
}
