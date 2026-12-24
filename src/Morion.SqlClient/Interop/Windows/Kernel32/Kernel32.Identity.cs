// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

#nullable enable

namespace Interop.Windows.Kernel32;

[SupportedOSPlatform("windows")]
internal static partial class Kernel32
{
    internal const int ERROR_NO_TOKEN = 1008;
    internal const int ERROR_ACCESS_DENIED = 5;

    [LibraryImport("kernel32.dll")]
    internal static partial nint GetCurrentThread();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint hObject);
}

#endif
