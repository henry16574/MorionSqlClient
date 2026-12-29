// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyNullFast(TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            if (metadata.DbType == SqlDbType.Variant)
            {
                WriteInt(TdsEnums.FIXEDNULL, stateObj);
                return;
            }

            MetaType mt = metadata.MetaType;
            if (mt.IsPlp && (mt.NullableType != TdsEnums.SQLUDT || mt.IsLong))
            {
                WriteLong(unchecked((long)TdsEnums.SQL_PLP_NULL), stateObj);
            }
            else if (!mt.IsFixed && !mt.IsLong && !mt.IsVarTime)
            {
                WriteShort(TdsEnums.VARNULL, stateObj);
            }
            else
            {
                stateObj.WriteByte(TdsEnums.FIXEDNULL);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyBoolFast(bool value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            stateObj.WriteByte(value ? (byte)1 : (byte)0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyByteFast(byte value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            stateObj.WriteByte(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyInt16Fast(short value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            WriteShort(value, stateObj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyInt32Fast(int value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            WriteInt(value, stateObj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyInt64Fast(long value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            WriteLong(value, stateObj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyFloatFast(float value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            WriteFloat(value, stateObj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyDoubleFast(double value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            WriteTokenLength(metadata.TdsType, metadata.length, stateObj);
            WriteDouble(value, stateObj);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteBulkCopyGuidFast(Guid value, TdsParserStateObject stateObj)
        {
            stateObj.WriteByte(GUID_SIZE);
            WriteGuid(in value, stateObj);
        }

        private static readonly UInt128[] s_pow10 = BuildPow10Table();

        private static UInt128[] BuildPow10Table()
        {
            var table = new UInt128[39];
            UInt128 v = 1;
            for (int i = 0; i < table.Length; i++)
            {
                table[i] = v;
                if (i < table.Length - 1)
                {
                    v *= 10;
                }
            }
            return table;
        }

        internal void WriteBulkCopyDecimalFast(decimal value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            Span<int> bits = stackalloc int[4];
            decimal.GetBits(value, bits);
            int flags = bits[3];
            int srcScale = (flags >> 16) & 0xFF;
            int targetScale = metadata.scale;

            uint lo = unchecked((uint)bits[0]);
            uint mid = unchecked((uint)bits[1]);
            uint hi = unchecked((uint)bits[2]);
            bool isZero = (lo | mid | hi) == 0;
            byte sign = (isZero || flags >= 0) ? (byte)1 : (byte)0;

            if (srcScale == targetScale)
            {
                if (!isZero && metadata.precision != 0 && metadata.precision < 29)
                {
                    UInt128 mag = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;
                    if (mag >= s_pow10[metadata.precision])
                    {
                        SqlDecimal overflow = AdjustDecimalScale(value, targetScale);
                        throw ADP.ParameterValueOutOfRange(overflow);
                    }
                }
                WriteTokenLength(metadata.TdsType, 17, stateObj);
                stateObj.WriteByte(sign);
                WriteUnsignedInt(lo, stateObj);
                WriteUnsignedInt(mid, stateObj);
                WriteUnsignedInt(hi, stateObj);
                WriteUnsignedInt(0u, stateObj);
                return;
            }

            if (srcScale < targetScale)
            {
                int diff = targetScale - srcScale;
                if (diff < s_pow10.Length)
                {
                    if (isZero)
                    {
                        WriteTokenLength(metadata.TdsType, 17, stateObj);
                        stateObj.WriteByte(1);
                        WriteUnsignedInt(0u, stateObj);
                        WriteUnsignedInt(0u, stateObj);
                        WriteUnsignedInt(0u, stateObj);
                        WriteUnsignedInt(0u, stateObj);
                        return;
                    }

                    UInt128 mag = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;
                    UInt128 factor = s_pow10[diff];
                    if (mag <= UInt128.MaxValue / factor)
                    {
                        UInt128 scaled = mag * factor;
                        if (metadata.precision != 0 && metadata.precision < s_pow10.Length && scaled >= s_pow10[metadata.precision])
                        {
                            SqlDecimal overflow = AdjustDecimalScale(value, targetScale);
                            throw ADP.ParameterValueOutOfRange(overflow);
                        }
                        WriteTokenLength(metadata.TdsType, 17, stateObj);
                        stateObj.WriteByte(sign);
                        WriteUnsignedInt(unchecked((uint)scaled), stateObj);
                        WriteUnsignedInt(unchecked((uint)(scaled >> 32)), stateObj);
                        WriteUnsignedInt(unchecked((uint)(scaled >> 64)), stateObj);
                        WriteUnsignedInt(unchecked((uint)(scaled >> 96)), stateObj);
                        return;
                    }
                }
            }

            SqlDecimal sqlDec = AdjustDecimalScale(value, targetScale);
            if (metadata.precision != 0 && sqlDec.Precision > metadata.precision && (SqlDecimal.Abs(sqlDec) != new SqlDecimal(0)).IsTrue)
            {
                throw ADP.ParameterValueOutOfRange(sqlDec);
            }
            WriteTokenLength(metadata.TdsType, 17, stateObj);
            WriteSqlDecimal(sqlDec, stateObj);
        }

        internal void WriteBulkCopyDateTimeFast(DateTime value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            TdsDateTime dt = MetaType.FromDateTime(value, 8);
            WriteTokenLength(metadata.TdsType, 8, stateObj);
            WriteInt(dt.days, stateObj);
            WriteInt(dt.time, stateObj);
        }

        internal void WriteBulkCopyDateTime2Fast(DateTime value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            stateObj.WriteByte((byte)metadata.length);
            WriteDateTime2(value, metadata.scale, metadata.length, stateObj);
        }

        internal void WriteBulkCopyDateFast(DateTime value, TdsParserStateObject stateObj)
        {
            stateObj.WriteByte(3);
            WriteDate(value, stateObj);
        }

        internal void WriteBulkCopyDateTimeOffsetFast(DateTimeOffset value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            stateObj.WriteByte((byte)metadata.length);
            WriteDateTimeOffset(value, metadata.scale, metadata.length, stateObj);
        }

        internal void WriteBulkCopyTimeFast(TimeSpan value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            stateObj.WriteByte((byte)metadata.length);
            WriteTime(value, metadata.scale, metadata.length, stateObj);
        }

        internal ValueTask<bool> WriteBulkCopyNStringFastAsync(string value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            MetaType mt = metadata.MetaType;
            int byteLen = checked(value.Length * 2);
            if (mt.IsLong)
            {
                if (mt.SqlDbType == SqlDbType.NVarChar)
                {
                    WriteUnsignedLong(TdsEnums.SQL_PLP_UNKNOWNLEN, stateObj);
                    if (byteLen == 0)
                    {
                        WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
                        return new ValueTask<bool>(true);
                    }
                    WriteInt(byteLen, stateObj);
                    if (BitConverter.IsLittleEndian)
                    {
                        ValueTask<bool> vt = stateObj.WriteStringUtf16ValueTaskAsync(value, canAccumulate: true);
                        if (vt.IsCompletedSuccessfully)
                        {
                            _ = vt.GetAwaiter().GetResult();
                            WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
                            return _asyncWrite && stateObj.AsyncWriteCount >= 4
                                ? stateObj.WaitForWriteWindowValueTask(4, 2)
                                : new ValueTask<bool>(true);
                        }
                        return FinishPlpBytesWriteAsync(vt, stateObj);
                    }
                    Task t = WriteString(value, value.Length, 0, stateObj);
                    if (t != null)
                    {
                        return FinishPlpStringWriteAsync(t, byteLen, stateObj);
                    }
                    WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
                    return _asyncWrite && stateObj.AsyncWriteCount >= 4
                        ? stateObj.WaitForWriteWindowValueTask(4, 2)
                        : new ValueTask<bool>(true);
                }
                // NText legacy fallback
                Task headerTask = stateObj.WriteByteArray(s_longDataHeader, s_longDataHeader.Length, 0);
                if (headerTask != null)
                {
                    return FinishLegacyNTextWriteAsync(headerTask, value, metadata.TdsType, byteLen, stateObj);
                }
                WriteTokenLength(metadata.TdsType, byteLen, stateObj);
                Task nt = WriteString(value, value.Length, 0, stateObj);
                return nt == null ? new ValueTask<bool>(true) : AwaitTaskAsValueTask(nt);
            }

            WriteTokenLength(metadata.TdsType, byteLen, stateObj);
            if (BitConverter.IsLittleEndian)
            {
                return stateObj.WriteStringUtf16ValueTaskAsync(value, canAccumulate: true);
            }
            Task wt = WriteString(value, value.Length, 0, stateObj);
            return wt == null ? new ValueTask<bool>(true) : AwaitTaskAsValueTask(wt);
        }

        internal ValueTask<bool> WriteBulkCopyBytesFastAsync(byte[] value, TdsTypeInfo metadata, TdsParserStateObject stateObj)
        {
            MetaType mt = metadata.MetaType;
            int len = value.Length;
            if (mt.IsLong)
            {
                if (mt.SqlDbType == SqlDbType.VarBinary)
                {
                    WriteUnsignedLong(TdsEnums.SQL_PLP_UNKNOWNLEN, stateObj);
                    if (len == 0)
                    {
                        WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
                        return new ValueTask<bool>(true);
                    }
                    WriteInt(len, stateObj);
                    ValueTask<bool> vt = stateObj.WriteByteArrayValueTaskAsync(value, len, 0, canAccumulate: true);
                    if (vt.IsCompletedSuccessfully)
                    {
                        _ = vt.GetAwaiter().GetResult();
                        WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
                        return _asyncWrite && stateObj.AsyncWriteCount >= 4
                            ? stateObj.WaitForWriteWindowValueTask(4, 2)
                            : new ValueTask<bool>(true);
                    }
                    return FinishPlpBytesWriteAsync(vt, stateObj);
                }
                // Image legacy fallback
                Task headerTask = stateObj.WriteByteArray(s_longDataHeader, s_longDataHeader.Length, 0);
                if (headerTask != null)
                {
                    return FinishLegacyImageWriteAsync(headerTask, value, metadata.TdsType, len, stateObj);
                }
                WriteTokenLength(metadata.TdsType, len, stateObj);
                ValueTask<bool> imgVt = stateObj.WriteByteArrayValueTaskAsync(value, len, 0, canAccumulate: true);
                return imgVt;
            }

            WriteTokenLength(metadata.TdsType, len, stateObj);
            return stateObj.WriteByteArrayValueTaskAsync(value, len, 0, canAccumulate: true);
        }

        internal ValueTask<bool> WriteBulkCopyDoneValueTaskAsync(TdsParserStateObject stateObj)
        {
            if (!(State == TdsParserState.OpenNotLoggedIn || State == TdsParserState.OpenLoggedIn))
            {
                throw ADP.ClosedConnectionError();
            }
            stateObj.WriteByte(TdsEnums.SQLDONE);
            WriteShort(0, stateObj);
            WriteShort(0, stateObj);
            WriteInt(0, stateObj);

            stateObj.HasPendingData = true;
            stateObj._messageStatus = 0;
            return stateObj.WritePacketValueTaskAsync(TdsEnums.HARDFLUSH, canAccumulate: false);
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> FinishPlpStringWriteAsync(Task writeTask, int byteLen, TdsParserStateObject stateObj)
        {
            await writeTask.ConfigureAwait(false);
            if (byteLen != 0)
            {
                WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
            }
            if (_asyncWrite && stateObj.AsyncWriteCount >= 4)
            {
                await stateObj.WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
            }
            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> FinishPlpBytesWriteAsync(ValueTask<bool> writeVt, TdsParserStateObject stateObj)
        {
            await writeVt.ConfigureAwait(false);
            WriteInt(TdsEnums.SQL_PLP_CHUNK_TERMINATOR, stateObj);
            if (_asyncWrite && stateObj.AsyncWriteCount >= 4)
            {
                await stateObj.WaitForWriteWindowValueTask(4, 2).ConfigureAwait(false);
            }
            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> FinishLegacyNTextWriteAsync(Task headerTask, string value, byte tdsType, int byteLen, TdsParserStateObject stateObj)
        {
            await headerTask.ConfigureAwait(false);
            WriteTokenLength(tdsType, byteLen, stateObj);
            Task? nt = WriteString(value, value.Length, 0, stateObj);
            if (nt != null)
            {
                await nt.ConfigureAwait(false);
            }
            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private async ValueTask<bool> FinishLegacyImageWriteAsync(Task headerTask, byte[] value, byte tdsType, int len, TdsParserStateObject stateObj)
        {
            await headerTask.ConfigureAwait(false);
            WriteTokenLength(tdsType, len, stateObj);
            await stateObj.WriteByteArrayValueTaskAsync(value, len, 0, canAccumulate: true).ConfigureAwait(false);
            return true;
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
        private static async ValueTask<bool> AwaitTaskAsValueTask(Task task)
        {
            await task.ConfigureAwait(false);
            return true;
        }
    }
}
