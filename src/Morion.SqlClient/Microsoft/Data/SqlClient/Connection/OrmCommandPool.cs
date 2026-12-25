// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Data;
using System.Threading;

namespace Microsoft.Data.SqlClient.Connection
{
    /// <summary>
    /// Connection-scoped 1-slot <see cref="SqlCommand"/> cache and elastic ORM parameter slot pool (&lt;= 256 slots).
    /// </summary>
    internal sealed class OrmCommandCache
    {
        internal const int MaxCommandRetainedParameters = 16;
        internal const int MaxPooledParameters = 256;

        private SqlCommand? _command;
        private readonly Lock _paramPoolLock = new();
        private SqlParameter?[] _paramPool = new SqlParameter?[MaxCommandRetainedParameters];
        private int _paramPoolCount;

        internal SqlCommand RentCommand(
            SqlConnection connection,
            string sql,
            SqlTransaction? transaction,
            int? commandTimeout,
            CommandType? commandType)
        {
            SqlCommand? cmd = Interlocked.Exchange(ref _command, null);
            if (cmd is null)
            {
                cmd = new SqlCommand();
                cmd.InitializeNewForOrm(connection, sql, transaction, commandTimeout, commandType);
                return cmd;
            }

            cmd.MarkExitedOrmPool();
            cmd.PrepareForOrmRent(connection, sql, transaction, commandTimeout, commandType);
            return cmd;
        }

        internal void ReturnCommand(SqlCommand command)
        {
            if (command is null)
            {
                return;
            }

            if (!command.CanReturnToOrmPool() || !command.TryMarkEnteredOrmPool())
            {
                command.DetachNonPooledParametersOnDrop();
                return;
            }

            command.ResetForOrmReturn(this);

            if (Interlocked.CompareExchange(ref _command, command, null) is not null)
            {
                // Slot already populated; reclaim up to MaxPooledParameters ORM parameters before dropping cmd.
                command.DrainOrmParametersToPool(this);
            }
        }

        internal SqlParameter RentParameter()
        {
            lock (_paramPoolLock)
            {
                if (_paramPoolCount > 0)
                {
                    int index = --_paramPoolCount;
                    SqlParameter param = _paramPool[index]!;
                    _paramPool[index] = null;
                    return param;
                }
            }

            return new SqlParameter { IsOrmPooled = true };
        }

        internal void TryPushParameter(SqlParameter parameter)
        {
            if (!parameter.IsValidForOrmReuse())
            {
                return;
            }

            parameter.ResetForOrmPool();
            lock (_paramPoolLock)
            {
                if (_paramPoolCount < MaxPooledParameters)
                {
                    if (_paramPoolCount == _paramPool.Length)
                    {
                        Array.Resize(ref _paramPool, Math.Min(_paramPool.Length * 2, MaxPooledParameters));
                    }
                    _paramPool[_paramPoolCount++] = parameter;
                }
            }
        }
    }
}
