// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient
{
    public static partial class SqlOrmRuntime
    {
        private const int MaxCachedInParamNamesPerPrefix = 256;
        private const int MaxCachedInPrefixes = 64;
        private const int MaxCachedExpandedInSqlEntries = 64;
        private const int MaxCachedExpandedInCount = 512;
        private const int MaxSqlServerParameters = 2100;

        private readonly record struct ExpandedInSqlKey(string Sql, string ParamName, int Count);

        private static readonly ConcurrentDictionary<string, string[]> s_inParamNameCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<ExpandedInSqlKey, string> s_expandedInSqlCache = new();

        private static string GetIndexedInParamName(string pName, int k)
        {
            if ((uint)k < MaxCachedInParamNamesPerPrefix)
            {
                if (!s_inParamNameCache.TryGetValue(pName, out string[]? arr))
                {
                    if (s_inParamNameCache.Count >= MaxCachedInPrefixes)
                    {
                        return $"{pName}_{k}";
                    }
                    int initialLen = k < 32 ? 32 : MaxCachedInParamNamesPerPrefix;
                    arr = new string[initialLen];
                    arr = s_inParamNameCache.GetOrAdd(pName, arr);
                }

                if (k >= arr.Length)
                {
                    int newLen = MaxCachedInParamNamesPerPrefix;
                    var grown = new string[newLen];
                    Array.Copy(arr, grown, arr.Length);
                    s_inParamNameCache[pName] = grown;
                    arr = grown;
                }

                string? cached = arr[k];
                if (cached is not null)
                {
                    return cached;
                }

                cached = $"{pName}_{k}";
                arr[k] = cached;
                return cached;
            }

            return $"{pName}_{k}";
        }

        private static void EnsureWithinParameterLimit(string pName, int currentBound, int additionalCount)
        {
            if (additionalCount > MaxSqlServerParameters || (long)currentBound + additionalCount > MaxSqlServerParameters)
            {
                throw new InvalidOperationException(
                    $"Expanding IN clause parameter '{pName}' with {additionalCount} items would produce {(long)currentBound + additionalCount} SQL parameters, " +
                    $"exceeding SQL Server's maximum limit of {MaxSqlServerParameters} parameters.");
            }
        }

        private static void ExpandInClauseCore<T>(SqlCommand cmd, ref int slot, string paramName, IEnumerable<T>? values, SlotParamBinder<T> bindParam, bool isSlotBased = false)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            string pName = NormalizeParamName(paramName);
            IReadOnlyList<T> list = values as IReadOnlyList<T> ?? (values is null ? Array.Empty<T>() : new List<T>(values));
            string sql = cmd.CommandText;
            int count = list.Count;
            int currentBound = isSlotBased ? slot : cmd.Parameters.Count;

            if (count <= MaxCachedExpandedInCount &&
                s_expandedInSqlCache.TryGetValue(new ExpandedInSqlKey(sql, pName, count), out string? cachedSql))
            {
                if (count > 0)
                {
                    EnsureWithinParameterLimit(pName, currentBound, count);
                }
                cmd.CommandText = cachedSql;
                for (int k = 0; k < count; k++)
                {
                    bindParam(cmd, ref slot, GetIndexedInParamName(pName, k), list[k]);
                }
                return;
            }

            Span<char> stackBuf = stackalloc char[256];
            var sb = new Microsoft.Data.Common.ValueStringBuilder(stackBuf);
            try
            {
                bool matched = false, paramsAdded = false;
                for (int i = 0; i < sql.Length;)
                {
                    char ch = sql[i];
                    if (ch == '\'') { int s = i++; while (i < sql.Length) { if (sql[i++] == '\'') { if (i < sql.Length && sql[i] == '\'') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); continue; }
                    if (ch == '"') { int s = i++; while (i < sql.Length) { if (sql[i++] == '"') { if (i < sql.Length && sql[i] == '"') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); continue; }
                    if (ch == '[') { int s = i++; while (i < sql.Length) { if (sql[i++] == ']') { if (i < sql.Length && sql[i] == ']') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); continue; }
                    if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { int s = i; i += 2; while (i < sql.Length && sql[i] != '\n') i++; sb.Append(sql.AsSpan(s, i - s)); continue; }
                    if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                    {
                        int s = i;
                        i += 2;
                        int depth = 1;
                        while (i < sql.Length && depth > 0)
                        {
                            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; }
                            else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; }
                            else i++;
                        }
                        sb.Append(sql.AsSpan(s, i - s));
                        continue;
                    }
                    if (ch == '@' && (i == 0 || !IsSqlIdentChar(sql[i - 1])) &&
                        sql.AsSpan(i).StartsWith(pName.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                        (i + pName.Length == sql.Length || !IsSqlIdentChar(sql[i + pName.Length])))
                    {
                        matched = true;
                        bool hasParens = HasSurroundingParens(ref sb, sql, i + pName.Length);
                        if (!hasParens) sb.Append('(');
                        if (count == 0) sb.Append("SELECT NULL WHERE 1=0");
                        else
                        {
                            if (!paramsAdded)
                            {
                                EnsureWithinParameterLimit(pName, currentBound, count);
                            }
                            for (int k = 0; k < count; k++)
                            {
                                if (k > 0) sb.Append(", ");
                                string itemName = GetIndexedInParamName(pName, k);
                                sb.Append(itemName);
                                if (!paramsAdded) bindParam(cmd, ref slot, itemName, list[k]);
                            }
                            paramsAdded = true;
                        }
                        if (!hasParens) sb.Append(')');
                        i += pName.Length;
                        continue;
                    }
                    sb.Append(ch); i++;
                }
                if (matched)
                {
                    string expandedSql = sb.ToString();
                    cmd.CommandText = expandedSql;
                    if (count <= MaxCachedExpandedInCount && s_expandedInSqlCache.Count < MaxCachedExpandedInSqlEntries)
                    {
                        s_expandedInSqlCache.TryAdd(new ExpandedInSqlKey(sql, pName, count), expandedSql);
                    }
                }
            }
            finally
            {
                sb.Dispose();
            }
        }

        private static bool HasSurroundingParens(ref Microsoft.Data.Common.ValueStringBuilder before, string sql, int afterIndex)
        {
            int b = before.Length - 1; while (b >= 0 && char.IsWhiteSpace(before[b])) b--;
            if (b < 0 || before[b] != '(') return false;
            int a = afterIndex; while (a < sql.Length && char.IsWhiteSpace(sql[a])) a++;
            return a < sql.Length && sql[a] == ')';
        }

        private static bool IsSqlIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '#' || c == '@';
        private static string NormalizeParamName(string name) { ArgumentException.ThrowIfNullOrWhiteSpace(name); return name[0] == '@' ? name : "@" + name; }
    }
}
