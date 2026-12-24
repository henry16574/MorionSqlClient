// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Morion.SqlClient
{
    /// <summary>
    /// Internal low-level unsafe and marshaling primitives isolated from the public ORM runtime facade.
    /// </summary>
    internal static class SqlOrmLowLevel
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static TTo Reinterpret<TFrom, TTo>(TFrom value) =>
            Unsafe.As<TFrom, TTo>(ref value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Task<T> AsNonNullTask<T>(Task<T?> task) =>
            Unsafe.As<Task<T?>, Task<T>>(ref task);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static List<T> CopyToNewList<T>(T[] source, int count)
        {
            var list = new List<T>(count);
            CollectionsMarshal.SetCount(list, count);
            source.AsSpan(0, count).CopyTo(CollectionsMarshal.AsSpan(list));
            return list;
        }
    }
}
