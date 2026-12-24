// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Threading;
using Microsoft.Data.ProviderBase;

namespace Microsoft.Data.SqlClient
{
    internal sealed class SqlReferenceCollection : DbReferenceCollection
    {
        internal const int DataReaderTag = 1;
        internal const int CommandTag = 2;
        internal const int BulkCopyTag = 3;

        private static readonly Func<SqlDataReader, bool> s_hasOpenReaderFunc = HasOpenReaderPredicate;
        private static readonly Func<SqlDataReader, SqlCommand, bool> s_matchCommandReaderFunc = MatchCommandReaderPredicate;

        public override void Add(object value, int tag)
        {
            Debug.Assert(DataReaderTag == tag || CommandTag == tag || BulkCopyTag == tag, "unexpected tag?");
            Debug.Assert(DataReaderTag != tag || value is SqlDataReader, "tag doesn't match object type: SqlDataReader");
            Debug.Assert(CommandTag != tag || value is SqlCommand, "tag doesn't match object type: SqlCommand");
            Debug.Assert(BulkCopyTag != tag || value is SqlBulkCopy, "tag doesn't match object type: SqlBulkCopy");

            base.AddItem(value, tag);
        }

        internal SqlDataReader FindLiveReader(SqlCommand command)
        {
            if (command is null)
            {
                // if command is null, will find first live datareader
                return FindItem(DataReaderTag, s_hasOpenReaderFunc);
            }

            // Static delegate with state avoids context pool Interlocked churn.
            return FindItem(DataReaderTag, command, s_matchCommandReaderFunc);
        }

        protected override void NotifyItem(int tag, object value)
        {
            Debug.Assert(DataReaderTag == tag || CommandTag == tag || BulkCopyTag == tag, "unexpected tag?");

            if (tag == DataReaderTag)
            {
                Debug.Assert(value is SqlDataReader, "Incorrect object type");
                var rdr = (SqlDataReader)value;
                if (!rdr.IsClosed)
                {
                    rdr.CloseReaderFromConnection();
                }
            }
            else if (tag == CommandTag)
            {
                Debug.Assert(value is SqlCommand, "Incorrect object type");
                ((SqlCommand)value).OnConnectionClosed();
            }
            else if (tag == BulkCopyTag)
            {
                Debug.Assert(value is SqlBulkCopy, "Incorrect object type");
                ((SqlBulkCopy)value).OnConnectionClosed();
            }
        }

        public override void Remove(object value)
        {
            Debug.Assert(value is SqlDataReader || value is SqlCommand || value is SqlBulkCopy, "SqlReferenceCollection.Remove expected a SqlDataReader or SqlCommand or SqlBulkCopy");

            base.RemoveItem(value);
        }

        private static bool HasOpenReaderPredicate(SqlDataReader reader) => !reader.IsClosed;

        private static bool MatchCommandReaderPredicate(SqlDataReader reader, SqlCommand command) => (!reader.IsClosed) && (command == reader.Command);
    }
}
