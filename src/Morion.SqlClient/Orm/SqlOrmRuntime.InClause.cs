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
        private const int MaxSqlServerTextParameters = 2098;

        private readonly struct ExpandedInSqlKey : IEquatable<ExpandedInSqlKey>
        {
            internal readonly string Sql;
            internal readonly string ParamName;
            internal readonly int Count;

            internal ExpandedInSqlKey(string sql, string paramName, int count)
            {
                Sql = sql;
                ParamName = paramName;
                Count = count;
            }

            public bool Equals(ExpandedInSqlKey other) =>
                Count == other.Count &&
                string.Equals(Sql, other.Sql, StringComparison.Ordinal) &&
                string.Equals(ParamName, other.ParamName, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object? obj) => obj is ExpandedInSqlKey other && Equals(other);

            public override int GetHashCode() =>
                HashCode.Combine(
                    StringComparer.Ordinal.GetHashCode(Sql),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(ParamName),
                    Count);
        }

        private readonly struct ExpandedInSqlEntry
        {
            internal readonly string ExpandedSql;
            internal readonly string Prefix;

            internal ExpandedInSqlEntry(string expandedSql, string prefix)
            {
                ExpandedSql = expandedSql;
                Prefix = prefix;
            }
        }

        private static readonly ConcurrentDictionary<string, string[]> s_inParamNameCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<ExpandedInSqlKey, ExpandedInSqlEntry> s_expandedInSqlCache = new();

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

        private static void EnsureWithinParameterLimit(SqlCommand cmd, string pName, int currentBound, int additionalCount)
        {
            int maxParams = cmd.CommandType == System.Data.CommandType.Text
                ? MaxSqlServerTextParameters
                : MaxSqlServerParameters;
            if (additionalCount > maxParams || (long)currentBound + additionalCount > maxParams)
            {
                throw new InvalidOperationException(
                    $"Expanding IN clause parameter '{pName}' with {additionalCount} items would produce {(long)currentBound + additionalCount} SQL parameters, " +
                    $"exceeding SQL Server's maximum limit of {maxParams} parameters.");
            }
        }

        private static bool HasBoundParamPrefixCollision(SqlCommand cmd, int currentBound, string prefix)
        {
            SqlParameterCollection parameters = cmd.Parameters;
            int limit = Math.Min(currentBound, parameters.Count);
            if (limit <= 0)
            {
                return false;
            }

            ReadOnlySpan<char> prefixSpan = prefix.AsSpan();
            for (int i = 0; i < limit; i++)
            {
                string? existingName = parameters.InternalGet(i)?.ParameterName;
                if (string.IsNullOrEmpty(existingName))
                {
                    continue;
                }

                ReadOnlySpan<char> existingSpan = existingName.AsSpan();
                if (existingSpan[0] != '@')
                {
                    if (existingSpan.Length >= prefixSpan.Length &&
                        existingSpan.StartsWith(prefixSpan.Slice(1), StringComparison.OrdinalIgnoreCase) &&
                        existingSpan[prefixSpan.Length - 1] == '_' &&
                        existingSpan.Length > prefixSpan.Length &&
                        char.IsAsciiDigit(existingSpan[prefixSpan.Length]))
                    {
                        return true;
                    }
                    continue;
                }

                if (existingSpan.Length > prefixSpan.Length + 1 &&
                    existingSpan.StartsWith(prefixSpan, StringComparison.OrdinalIgnoreCase) &&
                    existingSpan[prefixSpan.Length] == '_' &&
                    char.IsAsciiDigit(existingSpan[prefixSpan.Length + 1]))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasSqlPrefixCollision(string sql, string prefix)
        {
            ReadOnlySpan<char> prefixSpan = prefix.AsSpan();
            for (int i = 0; i < sql.Length;)
            {
                char ch = sql[i];
                if (ch == '\'') { i++; while (i < sql.Length) { if (sql[i++] == '\'') { if (i < sql.Length && sql[i] == '\'') i++; else break; } } continue; }
                if (ch == '"') { i++; while (i < sql.Length) { if (sql[i++] == '"') { if (i < sql.Length && sql[i] == '"') i++; else break; } } continue; }
                if (ch == '[') { i++; while (i < sql.Length) { if (sql[i++] == ']') { if (i < sql.Length && sql[i] == ']') i++; else break; } } continue; }
                if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { i += 2; while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r') i++; continue; }
                if (ch == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
                {
                    i += 2;
                    int depth = 1;
                    while (i < sql.Length && depth > 0)
                    {
                        if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; i += 2; }
                        else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; i += 2; }
                        else i++;
                    }
                    continue;
                }

                if (ch == '@' && (i == 0 || !IsSqlIdentChar(sql[i - 1])) &&
                    i + prefixSpan.Length + 1 < sql.Length &&
                    sql.AsSpan(i, prefixSpan.Length).Equals(prefixSpan, StringComparison.OrdinalIgnoreCase) &&
                    sql[i + prefixSpan.Length] == '_' &&
                    char.IsAsciiDigit(sql[i + prefixSpan.Length + 1]))
                {
                    return true;
                }
                i++;
            }

            return false;
        }

        private static string ResolveExpansionPrefix(SqlCommand cmd, int currentBound, string sql, string basePrefix, out bool hadCollision)
        {
            if (!HasBoundParamPrefixCollision(cmd, currentBound, basePrefix) && !HasSqlPrefixCollision(sql, basePrefix))
            {
                hadCollision = false;
                return basePrefix;
            }

            hadCollision = true;
            for (int suffix = 0; ; suffix++)
            {
                string candidate = $"{basePrefix}__in{suffix}";
                if (!HasBoundParamPrefixCollision(cmd, currentBound, candidate) && !HasSqlPrefixCollision(sql, candidate))
                {
                    return candidate;
                }
            }
        }

        private static void ExpandInClauseCore<T>(SqlCommand cmd, ref int slot, string paramName, IEnumerable<T>? values, SlotParamBinder<T> bindParam, bool isSlotBased = false)
        {
            ArgumentNullException.ThrowIfNull(cmd);
            string pName = NormalizeParamName(paramName);
            IReadOnlyList<T>? list = values as IReadOnlyList<T>;
            IEnumerable<T> source;
            int count;
            if (list is not null)
            {
                source = list;
                count = list.Count;
            }
            else if (values is null)
            {
                list = Array.Empty<T>();
                source = list;
                count = 0;
            }
            else if (values is ICollection<T> coll)
            {
                source = coll;
                count = coll.Count;
            }
            else if (values is IReadOnlyCollection<T> roColl)
            {
                source = roColl;
                count = roColl.Count;
            }
            else
            {
                var materialized = new List<T>(values);
                list = materialized;
                source = materialized;
                count = materialized.Count;
            }

            string sql = cmd.CommandText;
            int currentBound = isSlotBased ? slot : cmd.Parameters.Count;

            if (count <= MaxCachedExpandedInCount &&
                !HasBoundParamPrefixCollision(cmd, currentBound, pName) &&
                s_expandedInSqlCache.TryGetValue(new ExpandedInSqlKey(sql, pName, count), out ExpandedInSqlEntry cached))
            {
                if (count > 0)
                {
                    EnsureWithinParameterLimit(cmd, pName, currentBound, count);
                }
                cmd.CommandText = cached.ExpandedSql;
                if (list is not null)
                {
                    for (int k = 0; k < count; k++)
                    {
                        bindParam(cmd, ref slot, GetIndexedInParamName(cached.Prefix, k), list[k]);
                    }
                }
                else
                {
                    int k = 0;
                    foreach (T item in source)
                    {
                        if (k >= count) break;
                        bindParam(cmd, ref slot, GetIndexedInParamName(cached.Prefix, k++), item);
                    }
                }
                return;
            }

            bool hadCollision = false;
            string expandPrefix = count > 0
                ? ResolveExpansionPrefix(cmd, currentBound, sql, pName, out hadCollision)
                : pName;
            bool allowCache = count == 0 || !hadCollision;

            Span<char> stackBuf = stackalloc char[256];
            var sb = new Microsoft.Data.Common.ValueStringBuilder(stackBuf);
            try
            {
                bool matched = false, paramsAdded = false;
                char lastTokenChar = '\0';
                for (int i = 0; i < sql.Length;)
                {
                    char ch = sql[i];
                    if (ch == '\'') { int s = i++; while (i < sql.Length) { if (sql[i++] == '\'') { if (i < sql.Length && sql[i] == '\'') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); lastTokenChar = '\''; continue; }
                    if (ch == '"') { int s = i++; while (i < sql.Length) { if (sql[i++] == '"') { if (i < sql.Length && sql[i] == '"') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); lastTokenChar = '"'; continue; }
                    if (ch == '[') { int s = i++; while (i < sql.Length) { if (sql[i++] == ']') { if (i < sql.Length && sql[i] == ']') i++; else break; } } sb.Append(sql.AsSpan(s, i - s)); lastTokenChar = ']'; continue; }
                    if (ch == '-' && i + 1 < sql.Length && sql[i + 1] == '-') { int s = i; i += 2; while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r') i++; sb.Append(sql.AsSpan(s, i - s)); continue; }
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
                        bool hasParens = HasSurroundingParens(lastTokenChar, sql, i + pName.Length);
                        if (!hasParens) sb.Append('(');
                        if (count == 0) sb.Append("SELECT NULL WHERE 1=0");
                        else
                        {
                            if (!paramsAdded)
                            {
                                EnsureWithinParameterLimit(cmd, pName, currentBound, count);
                                if (list is not null)
                                {
                                    for (int k = 0; k < count; k++)
                                    {
                                        if (k > 0) sb.Append(", ");
                                        string itemName = GetIndexedInParamName(expandPrefix, k);
                                        sb.Append(itemName);
                                        bindParam(cmd, ref slot, itemName, list[k]);
                                    }
                                }
                                else
                                {
                                    int k = 0;
                                    foreach (T item in source)
                                    {
                                        if (k >= count) break;
                                        if (k > 0) sb.Append(", ");
                                        string itemName = GetIndexedInParamName(expandPrefix, k);
                                        sb.Append(itemName);
                                        bindParam(cmd, ref slot, itemName, item);
                                        k++;
                                    }
                                }
                                paramsAdded = true;
                            }
                            else
                            {
                                for (int k = 0; k < count; k++)
                                {
                                    if (k > 0) sb.Append(", ");
                                    sb.Append(GetIndexedInParamName(expandPrefix, k));
                                }
                            }
                        }
                        if (!hasParens) sb.Append(')');
                        lastTokenChar = hasParens ? '0' : ')';
                        i += pName.Length;
                        continue;
                    }
                    if (!char.IsWhiteSpace(ch)) lastTokenChar = ch;
                    sb.Append(ch); i++;
                }
                if (matched)
                {
                    string expandedSql = sb.ToString();
                    cmd.CommandText = expandedSql;
                    if (allowCache && count <= MaxCachedExpandedInCount && s_expandedInSqlCache.Count < MaxCachedExpandedInSqlEntries)
                    {
                        s_expandedInSqlCache.TryAdd(new ExpandedInSqlKey(sql, pName, count), new ExpandedInSqlEntry(expandedSql, expandPrefix));
                    }
                }
            }
            finally
            {
                sb.Dispose();
            }
        }

        private static bool HasSurroundingParens(char lastTokenChar, string sql, int afterIndex)
        {
            if (lastTokenChar != '(') return false;
            int a = afterIndex;
            while (a < sql.Length)
            {
                char ch = sql[a];
                if (char.IsWhiteSpace(ch)) { a++; continue; }
                if (ch == '-' && a + 1 < sql.Length && sql[a + 1] == '-')
                {
                    a += 2;
                    while (a < sql.Length && sql[a] != '\n' && sql[a] != '\r') a++;
                    continue;
                }
                if (ch == '/' && a + 1 < sql.Length && sql[a + 1] == '*')
                {
                    a += 2;
                    int depth = 1;
                    while (a < sql.Length && depth > 0)
                    {
                        if (sql[a] == '/' && a + 1 < sql.Length && sql[a + 1] == '*') { depth++; a += 2; }
                        else if (sql[a] == '*' && a + 1 < sql.Length && sql[a + 1] == '/') { depth--; a += 2; }
                        else a++;
                    }
                    continue;
                }
                return ch == ')';
            }
            return false;
        }

        private static bool IsSqlIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '#' || c == '@';

        private static string NormalizeParamName(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ReadOnlySpan<char> trimmed = name.AsSpan().Trim();
            if (trimmed.Length == 0 || (trimmed.Length == 1 && trimmed[0] == '@'))
            {
                throw new ArgumentException("Parameter name cannot be empty or '@'.", nameof(name));
            }
            if (trimmed.Length == name.Length)
            {
                return name[0] == '@' ? name : "@" + name;
            }
            return trimmed[0] == '@' ? new string(trimmed) : string.Concat("@", trimmed);
        }
    }
}
