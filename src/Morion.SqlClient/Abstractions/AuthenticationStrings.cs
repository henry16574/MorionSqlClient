// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Globalization;
using System.Resources;
using System.Text;
using Microsoft.Data.SqlClient.Internal;

#nullable enable

namespace Microsoft.Data.SqlClient;

internal static class AuthenticationStrings
{
    private static readonly ResourceManager s_resources = new(
        "Microsoft.Data.SqlClient.Authentication.Strings", typeof(AuthenticationStrings).Assembly);

    internal static string Format(string key, params object[] args)
    {
        try
        {
            string? format = s_resources.GetString(key, CultureInfo.CurrentUICulture);
            if (format is not null)
            {
                return string.Format(CultureInfo.CurrentCulture, format, args);
            }

            SqlClientEventSource.Log.TryTraceEvent(
                "AuthenticationStrings.Format | Resource '{0}' was not found.",
                key);
        }
        catch (Exception e) when (ExceptionHelpers.IsRecoverableException(e))
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "AuthenticationStrings.Format | Resource '{0}' could not be formatted ({1}).",
                key, e.GetType().FullName);
        }

        args ??= Array.Empty<object>();
        var builder = new StringBuilder();
        builder.Append(key ?? "<null>").Append(": [");
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(args[i]?.ToString() ?? "<null>");
        }
        return builder.Append(']').ToString();
    }

    internal static NotSupportedException UnsupportedAuthenticationByProvider(string authentication, string type) =>
        new NotSupportedException(Format("SQL_UnsupportedAuthenticationByProvider", type, authentication));
}
