// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// @TODO: Introduce polymorphism to remove need for this level of indirection
#if NET

using System;

namespace Microsoft.Data.SqlClient.Parser
{
    /// <summary>
    /// This structure is used for transporting packet handle references between the
    /// TdsParserStateObject base class and Managed SNI implementations.
    /// </summary>
    internal readonly ref struct PacketHandle
    {
        public const int ManagedPacketType = 3;

        public readonly ManagedSni.SniPacket ManagedPacket;
        public readonly IntPtr NativePointer;
        public readonly int Type;

        private PacketHandle(IntPtr nativePointer, ManagedSni.SniPacket managedPacket, int type)
        {
            Type = type;
            ManagedPacket = managedPacket;
            NativePointer = nativePointer;
        }

        public static PacketHandle FromManagedPacket(ManagedSni.SniPacket managedPacket) =>
            new PacketHandle(nativePointer: IntPtr.Zero, managedPacket, ManagedPacketType);
    }
}

#endif
