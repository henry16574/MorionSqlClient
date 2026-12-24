// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

#nullable enable

namespace Morion.SqlClient.Internal
{
    /// <summary>
    /// Marks <c>MetaType</c> for compile-time <see cref="RuntimeTypeHandle"/> dispatch generation.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class SqlTypeDispatchTargetAttribute : Attribute
    {
    }
}
