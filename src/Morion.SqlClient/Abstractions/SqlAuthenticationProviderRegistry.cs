// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Data.SqlClient.Internal;

#nullable enable

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Zero-reflection authentication provider registry for Morion.SqlClient.
/// Explicit registration via <see cref="SqlAuthenticationProvider.SetProvider"/> and
/// <see cref="SqlConnection.AccessTokenCallback"/> are supported without app.config or dynamic assembly loading.
/// </summary>
internal sealed class SqlAuthenticationProviderRegistry
{
    private readonly Lock _sync = new();
    private readonly Dictionary<SqlAuthenticationMethod, SqlAuthenticationProvider> _providers = new();
    private static readonly SqlAuthenticationProviderRegistry Instance = new();

    internal static SqlAuthenticationProvider? GetProvider(SqlAuthenticationMethod authenticationMethod)
    {
        lock (Instance._sync)
        {
            Instance._providers.TryGetValue(authenticationMethod, out SqlAuthenticationProvider? provider);
            return provider;
        }
    }

    internal static bool SetProvider(SqlAuthenticationMethod authenticationMethod, SqlAuthenticationProvider provider)
    {
        if (provider is null)
        {
            throw new ArgumentNullException(nameof(provider));
        }

        return Instance.Register(authenticationMethod, provider);
    }

    private bool Register(SqlAuthenticationMethod authenticationMethod, SqlAuthenticationProvider provider)
    {
        if (!provider.IsSupported(authenticationMethod))
        {
            throw AuthenticationStrings.UnsupportedAuthenticationByProvider(
                authenticationMethod.ToString(), provider.GetType().FullName ?? provider.GetType().Name);
        }

        while (true)
        {
            SqlAuthenticationProvider? previous;
            lock (_sync)
            {
                _providers.TryGetValue(authenticationMethod, out previous);
                if (ReferenceEquals(previous, provider))
                {
                    return true;
                }
            }

            if (previous is not null)
            {
                previous.BeforeUnload(authenticationMethod);
                lock (_sync)
                {
                    _providers.TryGetValue(authenticationMethod, out SqlAuthenticationProvider? current);
                    if (!ReferenceEquals(current, previous))
                    {
                        continue;
                    }
                }
            }

            provider.BeforeLoad(authenticationMethod);

            lock (_sync)
            {
                _providers.TryGetValue(authenticationMethod, out SqlAuthenticationProvider? current);
                if (!ReferenceEquals(current, previous))
                {
                    continue;
                }

                _providers[authenticationMethod] = provider;
            }

            SqlClientEventSource.Log.TryTraceEvent(
                "Authentication provider registered for {0}: provider {1}.",
                authenticationMethod, provider.GetType().FullName ?? provider.GetType().Name);
            return true;
        }
    }
}
