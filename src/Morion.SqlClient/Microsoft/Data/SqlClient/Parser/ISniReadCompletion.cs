// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;

namespace Microsoft.Data.SqlClient.Parser
{
    /// <summary>
    /// Zero-allocation callback interface for asynchronous TDS packet read completion.
    /// Avoids allocating an inner <see cref="System.Threading.Tasks.TaskCompletionSource{TResult}"/>
    /// per packet-boundary read when resumed by pooled async operation contexts.
    /// </summary>
    internal interface ISniReadCompletion
    {
        void OnReadCompleted();
        void OnReadFaulted(Exception exception);
    }
}
