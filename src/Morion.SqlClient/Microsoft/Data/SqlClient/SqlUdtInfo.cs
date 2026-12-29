// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using Microsoft.Data.Common;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

namespace Microsoft.Data.SqlClient
{
    internal sealed class SqlUdtInfo
    {
        internal readonly Format SerializationFormat;
        internal readonly int MaxByteSize;

        private SqlUdtInfo(Format format, int maxByteSize)
        {
            SerializationFormat = format;
            MaxByteSize = maxByteSize;
        }

        internal static SqlUdtInfo GetFromType(Type target)
        {
            SqlUdtInfo udtAttr = TryGetFromType(target);
            if (udtAttr == null)
            {
                throw ADP.CreateInvalidUdtException(target, nameof(Strings.SqlUdtReason_NoUdtAttribute));
            }
            return udtAttr;
        }

        internal static SqlUdtInfo TryGetFromType(Type target)
        {
            if (SqlUdtRegistry.TryGet(target, out SqlUdtRegistration reg))
            {
                return reg.CachedUdtInfo ??= new SqlUdtInfo(reg.Format, reg.MaxByteSize);
            }

            return null;
        }
    }
}
