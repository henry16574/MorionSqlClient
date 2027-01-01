// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;


namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {

        /// <summary>
        /// Writes a signed 64 bit long to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteLong(long v, TdsParserStateObject stateObj)
        {
            if ((stateObj._outBytesUsed + 8) > stateObj._outBuff.Length)
            {
                // if all of the long doesn't fit into the buffer
                for (int shiftValue = 0; shiftValue < sizeof(long) * 8; shiftValue += 8)
                {
                    stateObj.WriteByte((byte)((v >> shiftValue) & 0xff));
                }
            }
            else
            {
                // all of the long fits into the buffer
                BinaryPrimitives.WriteInt64LittleEndian(stateObj._outBuff.AsSpan(stateObj._outBytesUsed, sizeof(long)), v);
                stateObj._outBytesUsed += 8;
            }
        }

        /// <summary>
        /// Serializes the first <paramref name="length"/> bytes of a signed 64 bit long to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <param name="length">The number of bytes to serialize.</param>
        /// <returns>The serialized signed 64 bit long.</returns>
        internal byte[] SerializePartialLong(long v, int length)
        {
            Debug.Assert(length <= 8, "Length specified is longer than the size of a long");
            Debug.Assert(length >= 0, "Length should not be negative");

            byte[] bytes = new byte[length];

            // all of the long fits into the buffer
            for (int index = 0; index < length; index++)
            {
                bytes[index] = (byte)((v >> (index * 8)) & 0xff);
            }

            return bytes;
        }

        /// <summary>
        /// Writes the first <paramref name="length"/> bytes of a signed 64 bit long to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="length">The number of bytes to serialize.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WritePartialLong(long v, int length, TdsParserStateObject stateObj)
        {
            Debug.Assert(length <= 8, "Length specified is longer than the size of a long");
            Debug.Assert(length >= 0, "Length should not be negative");

            if ((stateObj._outBytesUsed + length) > stateObj._outBuff.Length)
            {
                // if all of the long doesn't fit into the buffer
                for (int shiftValue = 0; shiftValue < length * 8; shiftValue += 8)
                {
                    stateObj.WriteByte((byte)((v >> shiftValue) & 0xff));
                }
            }
            else
            {
                // all of the long fits into the buffer
                for (int index = 0; index < length; index++)
                {
                    stateObj._outBuff[stateObj._outBytesUsed + index] = (byte)((v >> (index * 8)) & 0xff);
                }
                stateObj._outBytesUsed += length;
            }
        }

        /// <summary>
        /// Writes an unsigned 64 bit long to the wire.
        /// </summary>
        /// <param name="uv">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteUnsignedLong(ulong uv, TdsParserStateObject stateObj)
        {
            WriteLong((long)uv, stateObj);
        }

        /// <summary>
        /// Serializes a double to the returned buffer.
        /// </summary>
        /// <param name="v">The value to serialize.</param>
        /// <returns>The serialized double.</returns>
        internal byte[] SerializeDouble(double v)
        {
            if (double.IsInfinity(v) || double.IsNaN(v))
            {
                throw ADP.ParameterValueOutOfRange(v.ToString());
            }

            var bytes = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(v));
            return bytes;
        }

        /// <summary>
        /// Writes a double to the wire.
        /// </summary>
        /// <param name="v">The value to write.</param>
        /// <param name="stateObj"><see cref="TdsParserStateObject"/> containing the wire buffer.</param>
        internal void WriteDouble(double v, TdsParserStateObject stateObj)
        {
            Span<byte> bytes = stackalloc byte[sizeof(double)];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(v));
            stateObj.WriteByteSpan(bytes);
        }

        internal void PrepareResetConnection(bool preserveTransaction)
        {
            _fResetConnection = true;
            _fPreserveTransaction = preserveTransaction;
            // TdsColumnMetadataCache keys on (ColumnCount, DefaultCodePage, DefaultLcid, rawWireBytes),
            // so resetting the connection does not invalidate cached metadata.
        }

        internal bool Run(RunBehavior runBehavior, SqlCommand cmdHandler, SqlDataReader dataStream, BulkCopySimpleResultSet bulkCopyHandler, TdsParserStateObject stateObj)
        {
            bool syncOverAsync = stateObj._syncOverAsync;
            try
            {
                stateObj._syncOverAsync = true;

                bool dataReady;
                TdsOperationStatus result = TryRun(runBehavior, cmdHandler, dataStream, bulkCopyHandler, stateObj, out dataReady);
                Debug.Assert(result == TdsOperationStatus.Done, "Should always return Done when _syncOverAsync is set");
                return dataReady;
            }
            finally
            {
                stateObj._syncOverAsync = syncOverAsync;
            }
        }

        /// <summary>
        /// Checks whether the token type is recognized. Its handler must also validate the
        /// parser state required to process it.
        /// </summary>
        /// <param name="token">Token to check</param>
        /// <returns>True if the token is a valid TDS token, otherwise false</returns>
        internal static bool IsValidTdsToken(byte token)
        {
            return (
                token == TdsEnums.SQLERROR ||
                token == TdsEnums.SQLINFO ||
                token == TdsEnums.SQLLOGINACK ||
                token == TdsEnums.SQLENVCHANGE ||
                token == TdsEnums.SQLRETURNVALUE ||
                token == TdsEnums.SQLRETURNSTATUS ||
                token == TdsEnums.SQLCOLNAME ||
                token == TdsEnums.SQLCOLFMT ||
                token == TdsEnums.SQLRESCOLSRCS ||
                token == TdsEnums.SQLDATACLASSIFICATION ||
                token == TdsEnums.SQLCOLMETADATA ||
                token == TdsEnums.SQLALTMETADATA ||
                token == TdsEnums.SQLTABNAME ||
                token == TdsEnums.SQLCOLINFO ||
                token == TdsEnums.SQLORDER ||
                token == TdsEnums.SQLALTROW ||
                token == TdsEnums.SQLROW ||
                token == TdsEnums.SQLNBCROW ||
                token == TdsEnums.SQLDONE ||
                token == TdsEnums.SQLDONEPROC ||
                token == TdsEnums.SQLDONEINPROC ||
                token == TdsEnums.SQLROWCRC ||
                token == TdsEnums.SQLSECLEVEL ||
                token == TdsEnums.SQLPROCID ||
                token == TdsEnums.SQLOFFSET ||
                token == TdsEnums.SQLSSPI ||
                token == TdsEnums.SQLFEATUREEXTACK ||
                token == TdsEnums.SQLSESSIONSTATE ||
                token == TdsEnums.SQLFEDAUTHINFO);
        }

        /// <summary>
        /// Rejects invalid token prerequisites using the existing parsing error, after ensuring
        /// the connection cannot be reused. This does not convert other failures to SqlException.
        /// </summary>
        internal void ThrowCorruptedTdsStream()
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "<sc.TdsParser|ERR> Invalid state for received TDS token. Object ID {0}", ObjectID);
            _state = TdsParserState.Broken;
            _connHandler.BreakConnection();
            throw SQL.ParsingError(ParsingErrorState.CorruptedTdsStream);
        }
    }
}
