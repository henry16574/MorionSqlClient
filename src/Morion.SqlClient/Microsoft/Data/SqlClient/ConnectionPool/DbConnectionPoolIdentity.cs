// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Interop.Windows.Advapi32;
using Interop.Windows.Kernel32;

namespace Microsoft.Data.SqlClient.ConnectionPool
{
    internal sealed partial class DbConnectionPoolIdentity : IEquatable<DbConnectionPoolIdentity>
    {
        public static readonly DbConnectionPoolIdentity NoIdentity =
            new DbConnectionPoolIdentity(sidString: string.Empty, isRestricted: false, isNetwork: true, authenticationId: 0);

        private static DbConnectionPoolIdentity s_lastIdentity = null;
        private static DbConnectionPoolIdentity s_processIdentity = null;

        private readonly string _sidString;
        private readonly byte[] _sidBytes;
        private readonly bool _isRestricted;
        private readonly bool _isNetwork;
        private readonly long _authenticationId;
        private readonly int _hashCode;

        internal DbConnectionPoolIdentity(string sidString, bool isRestricted, bool isNetwork, long authenticationId)
            : this(sidString, sidBytes: null, isRestricted, isNetwork, authenticationId)
        {
        }

        internal DbConnectionPoolIdentity(string sidString, byte[] sidBytes, bool isRestricted, bool isNetwork, long authenticationId)
        {
            _sidString = sidString;
            _sidBytes = sidBytes;
            _isRestricted = isRestricted;
            _isNetwork = isNetwork;
            _authenticationId = authenticationId;
            _hashCode = (sidString, isRestricted, isNetwork, authenticationId).GetHashCode();
        }

        // @TODO: Make auto-property
        internal bool IsRestricted
        {
            get { return _isRestricted; }
        }

        public override bool Equals(object value) =>
            value is DbConnectionPoolIdentity identity && Equals(identity);

        public bool Equals(DbConnectionPoolIdentity value)
        {
            bool result = ReferenceEquals(this, value);
            if (!result && value is not null)
            {
                result = Equals(value._sidString, value._isRestricted, value._isNetwork, value._authenticationId);
            }

            return result;
        }

        public override int GetHashCode()
        {
            return _hashCode;
        }

        private bool Equals(string sidString, bool isRestricted, bool isNetwork, long authenticationId) =>
            _sidString == sidString &&
            _isRestricted == isRestricted &&
            _isNetwork == isNetwork &&
            _authenticationId == authenticationId;

        internal static DbConnectionPoolIdentity GetCurrent()
        {
            // Windows token identity applies to both managed and native networking.
            return OsConstants.IsWindows ? GetCurrentWindows() : GetCurrentManaged();
        }

        #if NETFRAMEWORK
        internal static WindowsIdentity GetCurrentWindowsIdentity() =>
            WindowsIdentity.GetCurrent();
        #endif

        private static DbConnectionPoolIdentity GetCurrentManaged()
        {
            string domainString = Environment.UserDomainName;
            string sidString = string.IsNullOrWhiteSpace(domainString)
                ? Environment.UserName
                : $@"{domainString}\{Environment.UserName}";

            var lastIdentity = s_lastIdentity;
            
            DbConnectionPoolIdentity current = lastIdentity != null &&
                                               lastIdentity.Equals(sidString, isRestricted: false, isNetwork: false, authenticationId: 0)
                ? lastIdentity
                : new DbConnectionPoolIdentity(sidString, isRestricted: false, isNetwork: false, authenticationId: 0);

            s_lastIdentity = current;
            return current;
        }

        [SupportedOSPlatform("windows")]
        private static DbConnectionPoolIdentity GetCurrentWindows()
        {
#if NET
            // Fast path: check for a thread impersonation token without allocating WindowsIdentity / SecurityIdentifier.
            nint currentThread = Kernel32.GetCurrentThread();
            bool hasThreadToken = Advapi32.OpenThreadToken(currentThread, Advapi32.TOKEN_QUERY, openAsSelf: true, out nint tokenHandle);
            if (!hasThreadToken)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == Kernel32.ERROR_ACCESS_DENIED)
                {
                    hasThreadToken = Advapi32.OpenThreadToken(currentThread, Advapi32.TOKEN_QUERY, openAsSelf: false, out tokenHandle);
                    err = hasThreadToken ? 0 : Marshal.GetLastPInvokeError();
                }

                if (!hasThreadToken && err == Kernel32.ERROR_NO_TOKEN)
                {
                    // No thread impersonation — reuse cached process primary identity with 0 B allocation.
                    DbConnectionPoolIdentity processId = s_processIdentity;
                    if (processId is not null)
                    {
                        return processId;
                    }

                    DbConnectionPoolIdentity created = CreateProcessWindowsIdentity();
                    s_processIdentity = created;
                    s_lastIdentity = created;
                    return created;
                }
            }

            if (hasThreadToken)
            {
                try
                {
                    long authenticationId = Advapi32.GetAuthenticationId(tokenHandle);
                    bool isRestricted = Advapi32.GetIsTokenRestricted(tokenHandle);
                    Span<byte> sidBuf = stackalloc byte[128];
                    int sidLen = Advapi32.GetTokenUserSidBytes(tokenHandle, sidBuf);
                    if (sidLen > 0)
                    {
                        ReadOnlySpan<byte> rawSid = sidBuf.Slice(0, sidLen);
                        DbConnectionPoolIdentity last = s_lastIdentity;
                        if (last is not null
                            && last._sidBytes is not null
                            && last._authenticationId == authenticationId
                            && last._isRestricted == isRestricted
                            && last._sidBytes.AsSpan().SequenceEqual(rawSid))
                        {
                            return last;
                        }

                        DbConnectionPoolIdentity proc = s_processIdentity;
                        if (proc is not null
                            && proc._sidBytes is not null
                            && proc._authenticationId == authenticationId
                            && proc._isRestricted == isRestricted
                            && proc._sidBytes.AsSpan().SequenceEqual(rawSid))
                        {
                            s_lastIdentity = proc;
                            return proc;
                        }
                    }
                }
                finally
                {
                    Kernel32.CloseHandle(tokenHandle);
                }
            }
#endif
            return CreateWindowsIdentitySlow();
        }

        [SupportedOSPlatform("windows")]
        private static DbConnectionPoolIdentity CreateProcessWindowsIdentity()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier user = identity.User;
            bool isNetwork = user.IsWellKnown(WellKnownSidType.NetworkSid);
            string sidString = user.Value;
            byte[] sidBytes = new byte[user.BinaryLength];
            user.GetBinaryForm(sidBytes, 0);
            long authenticationId = Advapi32.GetAuthenticationId(identity.AccessToken);
            bool isRestricted = Advapi32.GetIsTokenRestricted(identity.AccessToken);
            return new DbConnectionPoolIdentity(sidString, sidBytes, isRestricted, isNetwork, authenticationId);
        }

        [SupportedOSPlatform("windows")]
        private static DbConnectionPoolIdentity CreateWindowsIdentitySlow()
        {
            DbConnectionPoolIdentity current;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                SecurityIdentifier user = identity.User;
                // TODO: Remove this SID-derived redundant key field after checking NoIdentity and non-Windows behavior.
                bool isNetwork = user.IsWellKnown(WellKnownSidType.NetworkSid);
                string sidString = user.Value;

                // NEW_CREDENTIALS logons retain the local SID but use different outbound credentials.
                // Key by the logon session, not TokenId, so duplicated tokens still share a pool.
                long authenticationId = Advapi32.GetAuthenticationId(identity.AccessToken);
                bool isRestricted = Advapi32.GetIsTokenRestricted(identity.AccessToken);

                var lastIdentity = s_lastIdentity;
                if (lastIdentity != null &&
                    lastIdentity.Equals(sidString, isRestricted, isNetwork, authenticationId))
                {
                    current = lastIdentity;
                }
                else
                {
                    byte[] sidBytes = new byte[user.BinaryLength];
                    user.GetBinaryForm(sidBytes, 0);
                    current = new DbConnectionPoolIdentity(sidString, sidBytes, isRestricted, isNetwork, authenticationId);
                }
            }
            s_lastIdentity = current;
            return current;
        }
    }
}
