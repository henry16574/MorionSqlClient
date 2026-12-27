// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    internal sealed class LocalDB
    {
        private static readonly LocalDB Instance = new LocalDB();

        //HKEY_LOCAL_MACHINE
        private const string LocalDBInstalledVersionRegistryKey = "SOFTWARE\\Microsoft\\Microsoft SQL Server Local DB\\Installed Versions\\";

        private const string InstanceAPIPathValueName = "InstanceAPIPath";

        private const string ProcLocalDBStartInstance = "LocalDBStartInstance";
        private const string ProcLocalDBFormatMessage = "LocalDBFormatMessage";

        private const string LocalDbPrefix = @"(localdb)\";
        private const string LocalDbPrefixNamedPipe = @"np:\\.\pipe\LOCALDB#";

        private const int MAX_LOCAL_DB_CONNECTION_STRING_SIZE = 260;
        private const int ErrorMessageBufferSize = 1024;
        private const uint LocalDbTruncateErrorMessage = 1;

        private readonly Lock _loadLock = new();
        private IntPtr _startInstanceHandle = IntPtr.Zero;
        private IntPtr _formatMessageHandle = IntPtr.Zero;
        private volatile nint _sqlUserInstanceLibraryHandle;

        private LocalDB() { }

        internal static string GetLocalDBConnectionString(string localDbInstance)
        {
            // LocalDB is not available for Unix and hence it cannot be supported.
            if (!OsConstants.IsWindows)
            {
                throw new PlatformNotSupportedException(Strings.LocalDBNotSupported);
            }

            return Instance.LoadUserInstanceDll() ? Instance.GetConnectionString(localDbInstance) : null;
        }

        internal static IntPtr GetProcAddress(string functionName) =>
            OsConstants.IsWindows && Instance.LoadUserInstanceDll() && NativeLibrary.TryGetExport(Instance._sqlUserInstanceLibraryHandle, functionName, out IntPtr addr)
                ? addr
                : IntPtr.Zero;

        // Check if name is in format (localdb)\<InstanceName - not empty> and return instance name if it is
        // localDB can also have a format of np:\\.\pipe\LOCALDB#<some number>\tsql\query
        internal static string GetLocalDbInstanceNameFromServerName(string serverName)
        {
            if (!OsConstants.IsWindows)
            {
                return null;
            }
            else if (serverName is not null)
            {
                ReadOnlySpan<char> input = serverName.AsSpan().Trim();
                if (input.StartsWith(LocalDbPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    input = input.Slice(LocalDbPrefix.Length);
                    if (!input.IsEmpty)
                    {
                        return input.ToString();
                    }
                }
                else if (input.StartsWith(LocalDbPrefixNamedPipe.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return input.ToString();
                }
            }
            return null;
        }

        internal static unsafe string GetLocalDbMessage(int hrCode)
        {
            if (!OsConstants.IsWindows)
            {
                throw new PlatformNotSupportedException(Strings.LocalDBNotSupported);
            }

            Debug.Assert(hrCode < 0, "HRCode does not indicate error");
            if (!Instance.LoadUserInstanceDll() || Instance._formatMessageHandle == IntPtr.Zero)
            {
                return string.Format(CultureInfo.CurrentCulture, "{0} (0x{1:X}).", Strings.LocalDB_UnobtainableMessage, hrCode);
            }

            Span<char> buffer = stackalloc char[ErrorMessageBufferSize];
            buffer.Clear();
            uint len = (uint)buffer.Length;

            int hResult;
            fixed (char* pBuffer = buffer)
            {
                var formatMessage = (delegate* unmanaged[Cdecl]<int, uint, uint, char*, uint*, int>)Instance._formatMessageHandle;
                hResult = formatMessage(hrCode, LocalDbTruncateErrorMessage, (uint)CultureInfo.CurrentCulture.LCID, pBuffer, &len);
                if (hResult >= 0)
                {
                    int nullIdx = buffer.IndexOf('\0');
                    return (nullIdx >= 0 ? buffer.Slice(0, nullIdx) : buffer).ToString();
                }

                buffer.Clear();
                len = (uint)buffer.Length;
                hResult = formatMessage(hrCode, LocalDbTruncateErrorMessage, 0u, pBuffer, &len);
                if (hResult >= 0)
                {
                    int nullIdx = buffer.IndexOf('\0');
                    return (nullIdx >= 0 ? buffer.Slice(0, nullIdx) : buffer).ToString();
                }
            }

            return string.Format(CultureInfo.CurrentCulture, "{0} (0x{1:X}).", Strings.LocalDB_UnobtainableMessage, hResult);
        }

        private unsafe string GetConnectionString(string localDbInstance)
        {
            Span<char> buffer = stackalloc char[MAX_LOCAL_DB_CONNECTION_STRING_SIZE + 1];
            buffer.Clear();
            int sizeOfBuffer = buffer.Length;
            int result;
            fixed (char* pInstance = localDbInstance)
            fixed (char* pBuffer = buffer)
            {
                var startInstance = (delegate* unmanaged[Cdecl]<char*, int, char*, int*, int>)_startInstanceHandle;
                result = startInstance(pInstance, 0, pBuffer, &sizeOfBuffer);
            }

            if (result != TdsEnums.SNI_SUCCESS)
            {
                SniLoadHandle.LastError = new SniError(SniProviders.INVALID_PROV, 0, SniCommon.LocalDBErrorCode, Strings.SNI_ERROR_50);
                SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Unsuccessful 'LocalDBStartInstance' method call with {0} result to start '{1}' localDb instance", args0: result, args1: localDbInstance);
                return null;
            }

            int nullIdx = buffer.IndexOf('\0');
            return (nullIdx >= 0 ? buffer.Slice(0, nullIdx) : buffer).ToString();
        }

        internal enum LocalDBErrorState
        {
            NO_INSTALLATION, INVALID_CONFIG, NO_SQLUSERINSTANCEDLL_PATH, INVALID_SQLUSERINSTANCEDLL_PATH, NONE
        }

        internal static uint MapLocalDBErrorStateToCode(LocalDBErrorState errorState)
        {
            switch (errorState)
            {
                case LocalDBErrorState.NO_INSTALLATION:
                    return SniCommon.LocalDBNoInstallation;
                case LocalDBErrorState.INVALID_CONFIG:
                    return SniCommon.LocalDBInvalidConfig;
                case LocalDBErrorState.NO_SQLUSERINSTANCEDLL_PATH:
                    return SniCommon.LocalDBNoSqlUserInstanceDllPath;
                case LocalDBErrorState.INVALID_SQLUSERINSTANCEDLL_PATH:
                    return SniCommon.LocalDBInvalidSqlUserInstanceDllPath;
                case LocalDBErrorState.NONE:
                    return 0;
                default:
                    return SniCommon.LocalDBInvalidConfig;
            }
        }

        internal static string MapLocalDBErrorStateToErrorMessage(LocalDBErrorState errorState)
        {
            switch (errorState)
            {
                case LocalDBErrorState.NO_INSTALLATION:
                    return Strings.SNI_ERROR_52;
                case LocalDBErrorState.INVALID_CONFIG:
                    return Strings.SNI_ERROR_53;
                case LocalDBErrorState.NO_SQLUSERINSTANCEDLL_PATH:
                    return Strings.SNI_ERROR_54;
                case LocalDBErrorState.INVALID_SQLUSERINSTANCEDLL_PATH:
                    return Strings.SNI_ERROR_55;
                case LocalDBErrorState.NONE:
                    return Strings.SNI_ERROR_50;
                default:
                    return Strings.SNI_ERROR_53;
            }
        }

        /// <summary>
        /// Loads the User Instance dll.
        /// </summary>
        [SupportedOSPlatform("windows")]
        private bool LoadUserInstanceDll()
        {
            using (SqlClientSNIEventScope.Create(nameof(LocalDB)))
            {
                // Check in a non thread-safe way if the handle is already set for performance.
                if (_sqlUserInstanceLibraryHandle != 0)
                {
                    return true;
                }

                lock (_loadLock)
                {
                    if (_sqlUserInstanceLibraryHandle != 0)
                    {
                        return true;
                    }
                    //Get UserInstance Dll path
                    LocalDBErrorState registryQueryErrorState;

                    // Get the LocalDB instance dll path from the registry
                    string dllPath = GetUserInstanceDllPath(out registryQueryErrorState);

                    // If there was no DLL path found, then there is an error.
                    if (dllPath == null)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.INVALID_PROV, 0, MapLocalDBErrorStateToCode(registryQueryErrorState), MapLocalDBErrorStateToErrorMessage(registryQueryErrorState));
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "User instance DLL path is null.");
                        return false;
                    }

                    // In case the registry had an empty path for dll
                    if (string.IsNullOrWhiteSpace(dllPath))
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.INVALID_PROV, 0, SniCommon.LocalDBInvalidSqlUserInstanceDllPath, Strings.SNI_ERROR_55);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "User instance DLL path is invalid. DLL path = {0}", dllPath);
                        return false;
                    }

                    // Load the dll
                    if (!NativeLibrary.TryLoad(dllPath.Trim(), out nint libraryHandle) || libraryHandle == 0)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.INVALID_PROV, 0, SniCommon.LocalDBFailedToLoadDll, Strings.SNI_ERROR_56);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Library Handle is invalid. Could not load the dll.");
                        return false;
                    }

                    // Load the procs from the DLLs
                    if (!NativeLibrary.TryGetExport(libraryHandle, ProcLocalDBStartInstance, out _startInstanceHandle) || _startInstanceHandle == IntPtr.Zero)
                    {
                        SniLoadHandle.LastError = new SniError(SniProviders.INVALID_PROV, 0, SniCommon.LocalDBBadRuntime, Strings.SNI_ERROR_57);
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Was not able to load the PROC from DLL. Bad Runtime.");
                        NativeLibrary.Free(libraryHandle);
                        return false;
                    }

                    NativeLibrary.TryGetExport(libraryHandle, ProcLocalDBFormatMessage, out _formatMessageHandle);

                    _sqlUserInstanceLibraryHandle = libraryHandle;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.INFO, "User Instance DLL was loaded successfully.");
                    return true;
                }
            }
        }

        /// <summary>
        /// Retrieves the part of the sqlUserInstance.dll from the registry
        /// </summary>
        /// <param name="errorState">In case the dll path is not found, the error is set here.</param>
        /// <returns></returns>
        [SupportedOSPlatform("windows")]
        private string GetUserInstanceDllPath(out LocalDBErrorState errorState)
        {
            using (SqlClientSNIEventScope.Create(nameof(LocalDB)))
            {
                string dllPath = null;
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(LocalDBInstalledVersionRegistryKey))
                {
                    if (key == null)
                    {
                        errorState = LocalDBErrorState.NO_INSTALLATION;
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "No installation found.");
                        return null;
                    }

                    Version zeroVersion = new Version();

                    Version latestVersion = zeroVersion;

                    foreach (string subKey in key.GetSubKeyNames())
                    {
                        Version currentKeyVersion;

                        if (!Version.TryParse(subKey, out currentKeyVersion))
                        {
                            errorState = LocalDBErrorState.INVALID_CONFIG;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Invalid Configuration.");
                            return null;
                        }

                        if (latestVersion.CompareTo(currentKeyVersion) < 0)
                        {
                            latestVersion = currentKeyVersion;
                        }
                    }

                    // If no valid versions are found, then error out
                    if (latestVersion.Equals(zeroVersion))
                    {
                        errorState = LocalDBErrorState.INVALID_CONFIG;
                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Invalid Configuration.");
                        return null;
                    }

                    // Use the latest version to get the DLL path
                    using (RegistryKey latestVersionKey = key.OpenSubKey(latestVersion.ToString()))
                    {
                        if (latestVersionKey == null)
                        {
                            errorState = LocalDBErrorState.INVALID_CONFIG;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Invalid Configuration.");
                            return null;
                        }

                        object instanceAPIPathRegistryObject = latestVersionKey.GetValue(InstanceAPIPathValueName);

                        if (instanceAPIPathRegistryObject == null)
                        {
                            errorState = LocalDBErrorState.NO_SQLUSERINSTANCEDLL_PATH;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "No SQL user instance DLL. Instance API Path Registry Object Error.");
                            return null;
                        }

                        RegistryValueKind valueKind = latestVersionKey.GetValueKind(InstanceAPIPathValueName);

                        if (valueKind != RegistryValueKind.String)
                        {
                            errorState = LocalDBErrorState.INVALID_SQLUSERINSTANCEDLL_PATH;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(LocalDB), EventType.ERR, "Invalid SQL user instance DLL path. Registry value kind mismatch.");
                            return null;
                        }

                        dllPath = (string)instanceAPIPathRegistryObject;

                        errorState = LocalDBErrorState.NONE;
                        return dllPath;
                    }
                }
            }
        }
    }
}

#endif
