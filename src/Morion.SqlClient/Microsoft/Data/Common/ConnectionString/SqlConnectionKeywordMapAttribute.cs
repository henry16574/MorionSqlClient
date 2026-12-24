// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

#nullable enable

namespace Microsoft.Data.Common.ConnectionString
{
    /// <summary>
    /// Marks a partial connection options or connection string builder type for compile-time keyword/synonym map generation.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class SqlConnectionKeywordMapAttribute : Attribute
    {
    }
}
