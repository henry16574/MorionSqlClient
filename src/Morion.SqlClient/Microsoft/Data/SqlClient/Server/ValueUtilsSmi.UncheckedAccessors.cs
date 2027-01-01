// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Xml;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlTypes;
using Morion.SqlClient;

#if NET
using SmiContext = System.Object;
#endif

namespace Microsoft.Data.SqlClient.Server
{
    internal static partial class ValueUtilsSmi
    {

        private static SqlXml GetSqlXml_Unchecked(ITypedGettersV3 getters, int ordinal)
        {
            Debug.Assert(!IsDBNull_Unchecked(getters, ordinal));

            // Note: must make a copy of getter stream, since it will be used beyond
            //  this method (valid lifetime of getters is limited).
            Stream s = new SmiGettersStream(getters, ordinal, SmiMetaData.DefaultXml);
            Stream copy = CopyIntoNewSmiScratchStream(s);
            return new SqlXml(copy);
        }

        private static string GetString_Unchecked(ITypedGettersV3 getters, int ordinal)
        {
            Debug.Assert(!IsDBNull_Unchecked(getters, ordinal));

            // Note: depending on different getters, the result string may be truncated, e.g. for
            // Inproc process, the getter is InProcRecordBuffer (implemented in SqlAcess), string will be
            // truncated to 4000 (if length is more than 4000). If MemoryRecordBuffer getter is used, data
            // is not truncated. Please refer VSDD 479655 for more detailed information regarding the string length.
            string result = getters.GetString(ordinal);
            return result;
        }

        private static TimeSpan GetTimeSpan_Unchecked(ITypedGettersV3 getters, int ordinal)
        {
            Debug.Assert(!IsDBNull_Unchecked(getters, ordinal));

            TimeSpan result = getters.GetTimeSpan(ordinal);
            return result;
        }

        private static void SetBoolean_Unchecked(ITypedSettersV3 setters, int ordinal, bool value)
        {
            setters.SetBoolean(ordinal, value);
        }

        private static void SetByteArray_Unchecked(ITypedSettersV3 setters, int ordinal, byte[] buffer, int bufferOffset, int length)
        {
            if (length > 0)
            {
                setters.SetBytes(ordinal, 0, buffer, bufferOffset, length);
            }
            setters.SetBytesLength(ordinal, length);
        }

        private static void SetStream_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metadata, StreamDataFeed feed)
        {
            long len = metadata.MaxLength;
            byte[] buff = ArrayPool<byte>.Shared.Rent(DefaultBinaryBufferSize);
            try
            {
                int nWritten = 0;
                do
                {
                    int readSize = DefaultBinaryBufferSize;
                    if (len > 0 && nWritten + readSize > len)
                    {
                        readSize = (int)(len - nWritten);
                    }

                    Debug.Assert(readSize >= 0);

                    int nRead = feed._source.Read(buff, 0, readSize);

                    if (nRead == 0)
                    {
                        break;
                    }

                    setters.SetBytes(ordinal, nWritten, buff, 0, nRead);

                    nWritten += nRead;
                } while (len <= 0 || nWritten < len);

                setters.SetBytesLength(ordinal, nWritten);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buff);
            }
        }

        private static void SetTextReader_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metadata, TextDataFeed feed)
        {
            long len = metadata.MaxLength;
            char[] buff = ArrayPool<char>.Shared.Rent(DefaultTextBufferSize);
            try
            {
                int nWritten = 0;
                do
                {
                    int readSize = DefaultTextBufferSize;
                    if (len > 0 && nWritten + readSize > len)
                    {
                        readSize = (int)(len - nWritten);
                    }

                    Debug.Assert(readSize >= 0);

                    int nRead = feed._source.Read(buff, 0, readSize);

                    if (nRead == 0)
                    {
                        break;
                    }

                    setters.SetChars(ordinal, nWritten, buff, 0, nRead);

                    nWritten += nRead;
                } while (len <= 0 || nWritten < len);

                setters.SetCharsLength(ordinal, nWritten);
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buff);
            }
        }

        private static void SetByte_Unchecked(ITypedSettersV3 setters, int ordinal, byte value)
        {
            setters.SetByte(ordinal, value);
        }

        private static int SetBytes_Unchecked(ITypedSettersV3 setters, int ordinal, long fieldOffset, byte[] buffer, int bufferOffset, int length)
        {
            int result = setters.SetBytes(ordinal, fieldOffset, buffer, bufferOffset, length);
            return result;
        }

        private static void SetCharArray_Unchecked(ITypedSettersV3 setters, int ordinal, char[] buffer, int bufferOffset, int length)
        {
            if (length > 0)
            {
                setters.SetChars(ordinal, 0, buffer, bufferOffset, length);
            }
            setters.SetCharsLength(ordinal, length);
        }

        private static int SetChars_Unchecked(ITypedSettersV3 setters, int ordinal, long fieldOffset, char[] buffer, int bufferOffset, int length)
        {
            int result = setters.SetChars(ordinal, fieldOffset, buffer, bufferOffset, length);
            return result;
        }

        private static void SetDBNull_Unchecked(ITypedSettersV3 setters, int ordinal)
        {
            setters.SetDBNull(ordinal);
        }

        private static void SetDecimal_Unchecked(ITypedSettersV3 setters, int ordinal, decimal value)
        {
            setters.SetSqlDecimal(ordinal, new SqlDecimal(value));
        }

        private static void SetDateTime_Unchecked(ITypedSettersV3 setters, int ordinal, DateTime value)
        {
            setters.SetDateTime(ordinal, value);
        }

        private static void SetDateTime2_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, DateTime value)
        {
            Debug.Assert(metaData.SqlDbType == SqlDbType.Variant, "Invalid type. This should be called only when the type is variant.");
            setters.SetVariantMetaData(ordinal, SmiMetaData.DefaultDateTime2);
            setters.SetDateTime(ordinal, value);
        }

        private static void SetDate_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, DateTime value)
        {
            if (metaData.SqlDbType == SqlDbType.Variant)
            {
                setters.SetVariantMetaData(ordinal, SmiMetaData.DefaultDate);
            }

            setters.SetDateTime(ordinal, value);
        }

        private static void SetTimeSpan_Unchecked(ITypedSettersV3 setters, int ordinal, TimeSpan value)
        {
            setters.SetTimeSpan(ordinal, value);
        }

        private static void SetDateTimeOffset_Unchecked(ITypedSettersV3 setters, int ordinal, DateTimeOffset value)
        {
            setters.SetDateTimeOffset(ordinal, value);
        }

        private static void SetDouble_Unchecked(ITypedSettersV3 setters, int ordinal, double value)
        {
            setters.SetDouble(ordinal, value);
        }

        private static void SetGuid_Unchecked(ITypedSettersV3 setters, int ordinal, Guid value)
        {
            setters.SetGuid(ordinal, value);
        }

        private static void SetInt16_Unchecked(ITypedSettersV3 setters, int ordinal, short value)
        {
            setters.SetInt16(ordinal, value);
        }

        private static void SetInt32_Unchecked(ITypedSettersV3 setters, int ordinal, int value)
        {
            setters.SetInt32(ordinal, value);
        }

        private static void SetInt64_Unchecked(ITypedSettersV3 setters, int ordinal, long value)
        {
            setters.SetInt64(ordinal, value);
        }

        private static void SetSingle_Unchecked(ITypedSettersV3 setters, int ordinal, float value)
        {
            setters.SetSingle(ordinal, value);
        }

        private static void SetSqlBinary_Unchecked(ITypedSettersV3 setters, int ordinal, SqlBinary value, int offset, int length)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                SetByteArray_Unchecked(setters, ordinal, value.Value, offset, length);
            }
        }

        private static void SetSqlBoolean_Unchecked(ITypedSettersV3 setters, int ordinal, SqlBoolean value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetBoolean(ordinal, value.Value);
            }
        }

        private static void SetSqlByte_Unchecked(ITypedSettersV3 setters, int ordinal, SqlByte value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetByte(ordinal, value.Value);
            }
        }

        // note: length < 0 indicates write everything
        private static void SetSqlBytes_Unchecked(ITypedSettersV3 setters, int ordinal, SqlBytes value, int offset, long length)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                int chunkSize;
                if (length > MaxByteChunkSize || length < 0)
                {
                    chunkSize = MaxByteChunkSize;
                }
                else
                {
                    chunkSize = checked((int)length);
                }

                if (chunkSize == 0)
                {
                    setters.SetBytesLength(ordinal, offset);
                    return;
                }

                byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                try
                {
                    long bytesRead;
                    long bytesWritten = 1;  // prime value to get into write loop
                    long currentOffset = offset;
                    long lengthWritten = 0;

                    while (
                        (length < 0 || lengthWritten < length) &&
                        (bytesRead = value.Read(currentOffset, buffer, 0, chunkSize)) != 0 &&
                        bytesWritten != 0
                    )
                    {
                        bytesWritten = setters.SetBytes(ordinal, currentOffset, buffer, 0, checked((int)bytesRead));
                        checked
                        {
                            currentOffset += bytesWritten;
                        }
                        checked
                        {
                            lengthWritten += bytesWritten;
                        }
                    }

                    // Make sure to trim any left-over data
                    setters.SetBytesLength(ordinal, currentOffset);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        private static void SetSqlChars_Unchecked(ITypedSettersV3 setters, int ordinal, SqlChars value, int offset, int length)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                int chunkSize;
                if (length > MaxCharChunkSize || length < 0)
                {
                    chunkSize = MaxCharChunkSize;
                }
                else
                {
                    chunkSize = checked((int)length);
                }

                if (chunkSize == 0)
                {
                    setters.SetCharsLength(ordinal, offset);
                    return;
                }

                char[] buffer = ArrayPool<char>.Shared.Rent(chunkSize);
                try
                {
                    long charsRead;
                    long charsWritten = 1;  // prime value to get into write loop
                    long currentOffset = offset;
                    long lengthWritten = 0;

                    while (
                        (length < 0 || lengthWritten < length) &&
                        (charsRead = value.Read(currentOffset, buffer, 0, chunkSize)) != 0 &&
                        charsWritten != 0
                    )
                    {
                        charsWritten = setters.SetChars(ordinal, currentOffset, buffer, 0, checked((int)charsRead));
                        checked
                        {
                            currentOffset += charsWritten;
                            lengthWritten += charsWritten;
                        }
                    }

                    // Make sure to trim any left-over data
                    setters.SetCharsLength(ordinal, currentOffset);
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(buffer);
                }
            }
        }

        private static void SetSqlDateTime_Unchecked(ITypedSettersV3 setters, int ordinal, SqlDateTime value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetDateTime(ordinal, value.Value);
            }
        }

        private static void SetSqlDecimal_Unchecked(ITypedSettersV3 setters, int ordinal, SqlDecimal value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetSqlDecimal(ordinal, value);
            }
        }

        private static void SetSqlDouble_Unchecked(ITypedSettersV3 setters, int ordinal, SqlDouble value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetDouble(ordinal, value.Value);
            }
        }

        private static void SetSqlGuid_Unchecked(ITypedSettersV3 setters, int ordinal, SqlGuid value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetGuid(ordinal, value.Value);
            }
        }

        private static void SetSqlInt16_Unchecked(ITypedSettersV3 setters, int ordinal, SqlInt16 value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetInt16(ordinal, value.Value);
            }
        }

        private static void SetSqlInt32_Unchecked(ITypedSettersV3 setters, int ordinal, SqlInt32 value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetInt32(ordinal, value.Value);
            }
        }

        private static void SetSqlInt64_Unchecked(ITypedSettersV3 setters, int ordinal, SqlInt64 value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetInt64(ordinal, value.Value);
            }
        }

        private static void SetSqlMoney_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, SqlMoney value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                if (metaData.SqlDbType == SqlDbType.Variant)
                {
                    setters.SetVariantMetaData(ordinal, SmiMetaData.DefaultMoney);
                }

                #if NET
                long longValue = value.GetTdsValue();
                #else
                long longValue = SqlTypeWorkarounds.SqlMoneyToLong(value);
                #endif

                setters.SetInt64(ordinal, longValue);
            }
        }

        private static void SetSqlSingle_Unchecked(ITypedSettersV3 setters, int ordinal, SqlSingle value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                setters.SetSingle(ordinal, value.Value);
            }
        }

        private static void SetSqlString_Unchecked(ITypedSettersV3 setters, int ordinal, SmiMetaData metaData, SqlString value, int offset, int length)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                if (metaData.SqlDbType == SqlDbType.Variant)
                {
                    // Set up a NVarChar metadata with correct LCID/Collation
                    metaData = new SmiMetaData(
                        SqlDbType.NVarChar,
                        SmiMetaData.MaxUnicodeCharacters,
                        precision: 0,
                        scale: 0,
                        value.LCID,
                        value.SqlCompareOptions,
                        userDefinedType: null
                    );
                    setters.SetVariantMetaData(ordinal, metaData);
                }
                SetString_Unchecked(setters, ordinal, value.Value, offset, length);
            }
        }

        private static void SetSqlXml_Unchecked(ITypedSettersV3 setters, int ordinal, SqlXml value)
        {
            if (value.IsNull)
            {
                setters.SetDBNull(ordinal);
            }
            else
            {
                SetXmlReader_Unchecked(setters, ordinal, value.CreateReader());
            }
        }

        private static void SetXmlReader_Unchecked(ITypedSettersV3 setters, int ordinal, XmlReader xmlReader)
        {
            // set up writer
            using (Stream target = new SmiSettersStream(setters, ordinal, SmiMetaData.DefaultXml))
            using (XmlWriter xmlWriter = XmlWriter.Create(target, XmlWriterSettings))
            {
                // now spool the data into the writer (WriteNode will call Read())
                xmlReader.Read();
                while (!xmlReader.EOF)
                {
                    xmlWriter.WriteNode(xmlReader, true);
                }
                xmlWriter.Flush();
            }
        }

        private static void SetString_Unchecked(ITypedSettersV3 setters, int ordinal, string value, int offset, int length)
        {
            setters.SetString(ordinal, value, offset, length);
        }

         // Set a DbDataReader to a Structured+MultiValued setter (table type)
        //  Assumes metaData correctly describes the reader's shape, and consumes only the current resultset
        private static void SetDbDataReader_Unchecked(
            SmiTypedGetterSetter setters,
            int ordinal,
            SmiMetaData metaData,
            DbDataReader value
        )
        {
            // Get the target gettersetter
            setters = setters.GetTypedGetterSetter(ordinal);

            // Iterate over all rows in the current set of results
            while (value.Read())
            {
                setters.NewElement();

                FillCompatibleSettersFromReader(setters, metaData.FieldMetaData, value);
            }

            setters.EndElements();
        }

        private static void SetIEnumerableOfSqlDataRecord_Unchecked(
            SmiTypedGetterSetter setters,
            int ordinal,
            SmiMetaData metaData,
            IEnumerable<SqlDataRecord> value,
            ParameterPeekAheadValue peekAhead
        )
        {
            // Get target gettersetter
            setters = setters.GetTypedGetterSetter(ordinal);

            IList<SmiExtendedMetaData> mdFields = metaData.FieldMetaData;
            int fieldCount = mdFields.Count;
            SmiDefaultFieldsProperty defaults = (SmiDefaultFieldsProperty)metaData.ExtendedProperties[SmiPropertySelector.DefaultFields];

            if (peekAhead == null && value is List<SqlDataRecord> recordList)
            {
                for (int r = 0; r < recordList.Count; r++)
                {
                    setters.NewElement();
                    SqlDataRecord record = recordList[r];
                    int recordNumber = r + 1;
                    if (record.FieldCount != fieldCount)
                    {
                        throw SQL.EnumeratedRecordFieldCountChanged(recordNumber);
                    }
                    if (r > 0)
                    {
                        for (int i = 0; i < fieldCount; i++)
                        {
                            if (!MetaDataUtilsSmi.IsCompatible(mdFields[i], record.GetSqlMetaData(i)))
                            {
                                throw SQL.EnumeratedRecordMetaDataChanged(record.GetName(i), recordNumber);
                            }
                        }
                    }
                    FillCompatibleSettersFromRecord(setters, mdFields, record, defaults);
                }
                setters.EndElements();
                return;
            }

            if (peekAhead == null && value is SqlDataRecord[] recordArray)
            {
                for (int r = 0; r < recordArray.Length; r++)
                {
                    setters.NewElement();
                    SqlDataRecord record = recordArray[r];
                    int recordNumber = r + 1;
                    if (record.FieldCount != fieldCount)
                    {
                        throw SQL.EnumeratedRecordFieldCountChanged(recordNumber);
                    }
                    if (r > 0)
                    {
                        for (int i = 0; i < fieldCount; i++)
                        {
                            if (!MetaDataUtilsSmi.IsCompatible(mdFields[i], record.GetSqlMetaData(i)))
                            {
                                throw SQL.EnumeratedRecordMetaDataChanged(record.GetName(i), recordNumber);
                            }
                        }
                    }
                    FillCompatibleSettersFromRecord(setters, mdFields, record, defaults);
                }
                setters.EndElements();
                return;
            }

            IEnumerator<SqlDataRecord> enumerator = null;
            try
            {
                int recordNumber = 1;   // used only for reporting position when there are errors.

                // obtain enumerator and handle any peekahead values
                if (peekAhead != null && peekAhead.FirstRecord != null)
                {
                    // hook up to enumerator
                    enumerator = peekAhead.Enumerator;

                    // send the first record that was obtained earlier
                    setters.NewElement();
                    FillCompatibleSettersFromRecord(setters, mdFields, peekAhead.FirstRecord, defaults);
                    recordNumber++;
                }
                else
                {
                    enumerator = value.GetEnumerator();
                }

                while (enumerator.MoveNext())
                {
                    setters.NewElement();

                    SqlDataRecord record = enumerator.Current;

                    if (record.FieldCount != fieldCount)
                    {
                        throw SQL.EnumeratedRecordFieldCountChanged(recordNumber);
                    }

                    for (int i = 0; i < record.FieldCount; i++)
                    {
                        if (!MetaDataUtilsSmi.IsCompatible(mdFields[i], record.GetSqlMetaData(i)))
                        {
                            throw SQL.EnumeratedRecordMetaDataChanged(record.GetName(i), recordNumber);
                        }
                    }

                    FillCompatibleSettersFromRecord(setters, mdFields, record, defaults);
                    recordNumber++;
                }

                setters.EndElements();

            }
            finally
            {
                if (enumerator is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }

        // spool a Stream into a scratch stream from the Smi interface and return it as a Stream
        internal static Stream CopyIntoNewSmiScratchStream(Stream source)
        {
            Stream dest = new MemoryStream();

            int chunkSize;
            if (source.CanSeek && source.Length > MaxByteChunkSize)
            {
                chunkSize = unchecked((int)source.Length);  // unchecked cast is safe due to check on line above
            }
            else
            {
                chunkSize = MaxByteChunkSize;
            }

            byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                int bytesRead;
                while (0 != (bytesRead = source.Read(copyBuffer, 0, chunkSize)))
                {
                    dest.Write(copyBuffer, 0, bytesRead);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuffer);
            }
            dest.Flush();

            //  Need to re-wind scratch stream to beginning before returning
            dest.Seek(0, SeekOrigin.Begin);

            return dest;
        }

    }
}

