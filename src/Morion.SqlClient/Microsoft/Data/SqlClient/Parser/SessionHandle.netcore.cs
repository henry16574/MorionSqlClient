// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// @TODO: Merge with other implementations (and/or introduce polymorphism to handle this indirection)
#if NET

namespace Microsoft.Data.SqlClient.Parser
{
    /// <summary>
    /// This structure is used for transporting session handle references between the
    /// TdsParserStateObject base class and Managed SNI implementation.
    /// </summary>
    internal readonly ref struct SessionHandle
    {
        public const int ManagedHandleType = 2;

        public readonly ManagedSni.SniHandle ManagedHandle;
        public readonly int Type;

        public SessionHandle(ManagedSni.SniHandle managedHandle, int type)
        {
            Type = type;
            ManagedHandle = managedHandle;
        }

        public bool IsNull => ManagedHandle is null;

        public static SessionHandle FromManagedSession(ManagedSni.SniHandle managedSessionHandle) =>
            new SessionHandle(managedSessionHandle, ManagedHandleType);
    }
}

#endif
