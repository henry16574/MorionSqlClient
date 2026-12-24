// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Interop.Windows.Advapi32;

internal static partial class Advapi32
{
    internal const uint TOKEN_QUERY = 0x0008;

    internal static long GetAuthenticationId(SafeAccessTokenHandle token)
    {
        if (!GetTokenInformation(token, TokenInformationClass.TokenStatistics, out TokenStatistics statistics,
            Unsafe.SizeOf<TokenStatistics>(), out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return ((long)statistics.AuthenticationId.HighPart << 32) | statistics.AuthenticationId.LowPart;
    }

    internal static long GetAuthenticationId(nint tokenHandle)
    {
        if (!GetTokenInformationRaw(tokenHandle, TokenInformationClass.TokenStatistics, out TokenStatistics statistics,
            Unsafe.SizeOf<TokenStatistics>(), out _))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return ((long)statistics.AuthenticationId.HighPart << 32) | statistics.AuthenticationId.LowPart;
    }

    internal static bool GetIsTokenRestricted(SafeAccessTokenHandle token)
    {
        // FALSE means either unrestricted or failure. Clear the native last error first,
        // including on .NET Framework, whose P/Invoke marshaller does not clear it.
        Marshal.SetLastPInvokeError(0);
        bool restricted = IsTokenRestricted(token);
        int error = Marshal.GetLastPInvokeError();
        if (!restricted && error != 0)
        {
            throw new Win32Exception(error);
        }

        return restricted;
    }

    internal static bool GetIsTokenRestricted(nint tokenHandle)
    {
        Marshal.SetLastPInvokeError(0);
        bool restricted = IsTokenRestrictedRaw(tokenHandle);
        int error = Marshal.GetLastPInvokeError();
        if (!restricted && error != 0)
        {
            throw new Win32Exception(error);
        }

        return restricted;
    }

    internal static unsafe int GetTokenUserSidBytes(nint tokenHandle, Span<byte> destination)
    {
        fixed (byte* pDest = destination)
        {
            if (!GetTokenInformationBuffer(tokenHandle, TokenInformationClass.TokenUser, pDest, destination.Length, out int returnLength))
            {
                return -1;
            }

            // TOKEN_USER starts with SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; }
            nint pSid = Unsafe.ReadUnaligned<nint>(pDest);
            if (pSid == 0)
            {
                return -1;
            }

            int sidLen = GetLengthSid(pSid);
            if (sidLen <= 0 || sidLen > destination.Length)
            {
                return -1;
            }

            new ReadOnlySpan<byte>((void*)pSid, sidLen).CopyTo(destination);
            return sidLen;
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool OpenThreadToken(
        nint threadHandle,
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool openAsSelf,
        out nint tokenHandle);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(
        SafeAccessTokenHandle token,
        TokenInformationClass informationClass,
        out TokenStatistics statistics,
        int bufferLength,
        out int returnLength);

    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformationRaw(
        nint token,
        TokenInformationClass informationClass,
        out TokenStatistics statistics,
        int bufferLength,
        out int returnLength);

    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformationBuffer(
        nint token,
        TokenInformationClass informationClass,
        void* tokenInformation,
        int bufferLength,
        out int returnLength);

    [LibraryImport("advapi32.dll")]
    private static partial int GetLengthSid(nint pSid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsTokenRestricted(SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", EntryPoint = "IsTokenRestricted", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsTokenRestrictedRaw(nint token);

    private enum TokenInformationClass
    {
        TokenUser = 1,
        TokenStatistics = 10
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        internal uint LowPart;
        internal int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenStatistics
    {
        internal Luid TokenId;
        internal Luid AuthenticationId;
        internal long ExpirationTime;
        internal int TokenType;
        internal int ImpersonationLevel;
        internal uint DynamicCharged;
        internal uint DynamicAvailable;
        internal uint GroupCount;
        internal uint PrivilegeCount;
        internal Luid ModifiedId;
    }
}
