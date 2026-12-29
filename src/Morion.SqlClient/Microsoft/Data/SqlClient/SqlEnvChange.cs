// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient
{
    internal sealed class SqlEnvChange
    {
        internal byte _type;
        internal byte _oldLength;
        internal int _newLength; // 7206 TDS changes makes this length an int
        internal int _length;
        internal string _newValue;
        /// <summary>
        /// contains binary data, before using this field check newBinRented to see if you can take the field array or whether you should allocate and copy
        /// </summary>
        internal byte[] _newBinValue;
        /// <summary>
        /// contains binary data, before using this field check newBinRented to see if you can take the field array or whether you should allocate and copy
        /// </summary>
        internal byte[] _oldBinValue;
        internal long _newLongValue;
        internal long _oldLongValue;
        internal SqlCollation _newCollation;
        internal TdsEnvChangeRoutingInfo _newRoutingInfo;
        internal bool _newBinRented;
        internal bool _oldBinRented;

        internal SqlEnvChange _next;

        private const int MaxPoolCount = 8;
        private static readonly SqlEnvChange[] s_pool = new SqlEnvChange[MaxPoolCount];

        internal static SqlEnvChange Rent()
        {
            SqlEnvChange[] pool = s_pool;
            for (int i = 0; i < pool.Length; i++)
            {
                SqlEnvChange item = pool[i];
                if (item != null && System.Threading.Interlocked.CompareExchange(ref pool[i], null, item) == item)
                {
                    return item;
                }
            }
            return new SqlEnvChange();
        }

        internal void ReturnToPool()
        {
            Clear();
            SqlEnvChange[] pool = s_pool;
            for (int i = 0; i < pool.Length; i++)
            {
                if (pool[i] == null && System.Threading.Interlocked.CompareExchange(ref pool[i], this, null) == null)
                {
                    return;
                }
            }
        }

        internal void Clear()
        {
            _type = 0;
            _oldLength = 0;
            _newLength = 0;
            _length = 0;
            _newValue = null;
            if (_newBinValue != null)
            {
                if (_newBinRented)
                {
                    ArrayPool<byte>.Shared.Return(_newBinValue, clearArray: true);
                }
                else
                {
                    Array.Clear(_newBinValue, 0, _newBinValue.Length);
                }
                _newBinValue = null;
            }
            if (_oldBinValue != null)
            {
                if (_oldBinRented)
                {
                    ArrayPool<byte>.Shared.Return(_oldBinValue, clearArray: true);
                }
                else
                {
                    Array.Clear(_oldBinValue, 0, _oldBinValue.Length);
                }
                _oldBinValue = null;
            }
            _newBinRented = false;
            _oldBinRented = false;
            _newLongValue = 0;
            _oldLongValue = 0;
            _newCollation = null;
            _newRoutingInfo = null;
            _next = null;
        }
    }
}
