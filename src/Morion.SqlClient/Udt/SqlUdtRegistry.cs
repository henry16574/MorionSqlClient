using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using Microsoft.Data.Common;
using Microsoft.SqlServer.Server;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Describes a source-generated, zero-reflection SQL Server User-Defined Type registration.
    /// </summary>
    public sealed class SqlUdtRegistration
    {
        public SqlUdtRegistration(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
            Type clrType,
            string sqlName,
            string assemblyQualifiedName,
            Format format,
            int maxByteSize,
            bool isFixedLength,
            bool isByteOrdered,
            Func<object> getNull,
            Action<Stream, object> serialize,
            Func<Stream, object> deserialize,
            Func<object, int> getSizeInBytes,
            Func<object, byte[]>? serializeToBytes = null,
            Func<byte[], object>? deserializeFromBytes = null)
        {
            ClrType = clrType ?? throw new ArgumentNullException(nameof(clrType));
            SqlName = sqlName ?? string.Empty;
            AssemblyQualifiedName = assemblyQualifiedName ?? clrType.AssemblyQualifiedName ?? clrType.FullName ?? clrType.Name;
            Format = format;
            MaxByteSize = maxByteSize;
            IsFixedLength = isFixedLength;
            IsByteOrdered = isByteOrdered;
            GetNull = getNull ?? throw new ArgumentNullException(nameof(getNull));
            Serialize = serialize ?? throw new ArgumentNullException(nameof(serialize));
            Deserialize = deserialize ?? throw new ArgumentNullException(nameof(deserialize));
            GetSizeInBytes = getSizeInBytes ?? throw new ArgumentNullException(nameof(getSizeInBytes));
            SerializeToBytes = serializeToBytes;
            DeserializeFromBytes = deserializeFromBytes;
            NormalizedSqlName = SqlUdtRegistry.NormalizeSqlNameForIndex(SqlName);
            NormalizedSqlSchema = SqlUdtRegistry.ExtractSqlSchema(NormalizedSqlName);
            NormalizedSqlShortName = SqlUdtRegistry.ExtractSqlShortName(NormalizedSqlName);
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        public Type ClrType { get; }
        public string SqlName { get; }
        internal string NormalizedSqlName { get; }
        internal string? NormalizedSqlSchema { get; }
        internal string NormalizedSqlShortName { get; }
        public string AssemblyQualifiedName { get; }
        public Format Format { get; }
        public int MaxByteSize { get; }
        public bool IsFixedLength { get; }
        public bool IsByteOrdered { get; }
        public Func<object> GetNull { get; }
        public Action<Stream, object> Serialize { get; }
        public Func<Stream, object> Deserialize { get; }
        public Func<object, int> GetSizeInBytes { get; }
        public Func<object, byte[]>? SerializeToBytes { get; }
        public Func<byte[], object>? DeserializeFromBytes { get; }
        internal Microsoft.Data.SqlClient.SqlUdtInfo? CachedUdtInfo { get; set; }
    }

    public delegate void SqlUdtSerializeHandler<T>(Stream stream, in T value);
    public delegate T SqlUdtDeserializeHandler<T>(Stream stream);
    public delegate T SqlUdtDeserializeSpanHandler<T>(ReadOnlySpan<byte> data);
    public delegate bool SqlUdtTryWriteSpanHandler<T>(in T value, Span<byte> destination, out int bytesWritten);
    public delegate int SqlUdtGetSizeHandler<T>(in T value);

    /// <summary>
    /// Strongly typed, zero-boxing registration for a source-generated SQL Server User-Defined Type.
    /// </summary>
    public sealed class SqlUdtRegistration<T>
    {
        public SqlUdtRegistration(
            SqlUdtRegistration untyped,
            Func<T> getNullValue,
            SqlUdtSerializeHandler<T> serializeToStream,
            SqlUdtDeserializeHandler<T> deserializeFromStream,
            SqlUdtGetSizeHandler<T> getSize,
            SqlUdtDeserializeSpanHandler<T> deserializeFromSpan,
            SqlUdtTryWriteSpanHandler<T> tryWriteToSpan)
        {
            Untyped = untyped ?? throw new ArgumentNullException(nameof(untyped));
            if (untyped.ClrType != typeof(T))
            {
                throw new ArgumentException(
                    $"Untyped UDT registration ClrType '{untyped.ClrType.FullName}' does not match generic type '{typeof(T).FullName}'.",
                    nameof(untyped));
            }
            GetNullValue = getNullValue ?? throw new ArgumentNullException(nameof(getNullValue));
            SerializeToStream = serializeToStream ?? throw new ArgumentNullException(nameof(serializeToStream));
            DeserializeFromStream = deserializeFromStream ?? throw new ArgumentNullException(nameof(deserializeFromStream));
            GetSize = getSize ?? throw new ArgumentNullException(nameof(getSize));
            DeserializeFromSpan = deserializeFromSpan ?? throw new ArgumentNullException(nameof(deserializeFromSpan));
            TryWriteToSpan = tryWriteToSpan ?? throw new ArgumentNullException(nameof(tryWriteToSpan));
        }

        public SqlUdtRegistration Untyped { get; }
        public Func<T> GetNullValue { get; }
        public SqlUdtSerializeHandler<T> SerializeToStream { get; }
        public SqlUdtDeserializeHandler<T> DeserializeFromStream { get; }
        public SqlUdtGetSizeHandler<T> GetSize { get; }
        public SqlUdtDeserializeSpanHandler<T> DeserializeFromSpan { get; }
        public SqlUdtTryWriteSpanHandler<T> TryWriteToSpan { get; }

        public void Serialize(Stream stream, in T value) => SerializeToStream(stream, in value);

        public T Deserialize(Stream stream) => DeserializeFromStream(stream);

        public T Deserialize(ReadOnlySpan<byte> data) => DeserializeFromSpan(data);

        public bool TrySerialize(in T value, Span<byte> destination, out int bytesWritten) =>
            TryWriteToSpan(in value, destination, out bytesWritten);

        public int GetSizeInBytes(in T value) => GetSize(in value);
    }

    /// <summary>
    /// Zero-reflection registry of source-generated SQL Server User-Defined Types.
    /// </summary>
    public static class SqlUdtRegistry
    {
        private sealed class NameLookupSnapshot
        {
            internal static readonly NameLookupSnapshot Empty = new(
                FrozenDictionary<string, SqlUdtRegistration>.Empty,
                FrozenDictionary<string, SqlUdtRegistration>.Empty,
                FrozenDictionary<string, SqlUdtRegistration>.Empty);

            internal NameLookupSnapshot(
                FrozenDictionary<string, SqlUdtRegistration> exact,
                FrozenDictionary<string, SqlUdtRegistration> sqlShortNames,
                FrozenDictionary<string, SqlUdtRegistration> clrShortNames)
            {
                Exact = exact;
                SqlShortNames = sqlShortNames;
                ClrShortNames = clrShortNames;
            }

            internal FrozenDictionary<string, SqlUdtRegistration> Exact { get; }
            internal FrozenDictionary<string, SqlUdtRegistration> SqlShortNames { get; }
            internal FrozenDictionary<string, SqlUdtRegistration> ClrShortNames { get; }
        }

        private sealed class TypeCacheEntry<T>
        {
            internal readonly long Version;
            internal readonly SqlUdtRegistration? Registration;
            internal readonly SqlUdtRegistration<T>? TypedRegistration;

            internal TypeCacheEntry(long version, SqlUdtRegistration? registration, SqlUdtRegistration<T>? typedRegistration)
            {
                Version = version;
                Registration = registration;
                TypedRegistration = typedRegistration;
            }
        }

        private static readonly ConcurrentDictionary<Type, SqlUdtRegistration> s_byType = new();
        private static readonly ConcurrentDictionary<Type, object> s_byTypedType = new();
        private static long s_version;
        private static readonly Lock s_byNameLock = new();
        private static readonly List<Type> s_registrationOrder = new();
        private static readonly Dictionary<Type, SqlUdtRegistration> s_registeredByType = new();
        private static volatile NameLookupSnapshot? s_nameLookupSnapshot = NameLookupSnapshot.Empty;

        public static void Register<T>(SqlUdtRegistration<T> registration)
        {
            if (registration is null)
            {
                throw new ArgumentNullException(nameof(registration));
            }

            long newVersion = RegisterCore(registration.Untyped, registration);
            Volatile.Write(ref Cache<T>.Entry, new TypeCacheEntry<T>(newVersion, registration.Untyped, registration));
        }

        public static void Register(SqlUdtRegistration registration)
        {
            if (registration is null)
            {
                throw new ArgumentNullException(nameof(registration));
            }

            RegisterCore(registration, typedRegistration: null);
        }

        private static long RegisterCore(SqlUdtRegistration registration, object? typedRegistration)
        {
            lock (s_byNameLock)
            {
                Type clrType = registration.ClrType;
                s_byType[clrType] = registration;
                if (typedRegistration is not null)
                {
                    s_byTypedType[clrType] = typedRegistration;
                }
                else
                {
                    s_byTypedType.TryRemove(clrType, out _);
                }

                if (s_registeredByType.ContainsKey(clrType))
                {
                    s_registrationOrder.Remove(clrType);
                }
                s_registeredByType[clrType] = registration;
                s_registrationOrder.Add(clrType);

                s_nameLookupSnapshot = null;
                return Interlocked.Increment(ref s_version);
            }
        }

        private static NameLookupSnapshot GetNameLookupSnapshot()
        {
            NameLookupSnapshot? snapshot = s_nameLookupSnapshot;
            if (snapshot is not null)
            {
                return snapshot;
            }

            lock (s_byNameLock)
            {
                snapshot = s_nameLookupSnapshot;
                if (snapshot is null)
                {
                    var exact = new Dictionary<string, SqlUdtRegistration>(s_registrationOrder.Count * 3, StringComparer.OrdinalIgnoreCase);
                    var sqlShortRaw = new Dictionary<string, SqlUdtRegistration?>(s_registrationOrder.Count, StringComparer.OrdinalIgnoreCase);
                    var clrShortRaw = new Dictionary<string, SqlUdtRegistration?>(s_registrationOrder.Count, StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < s_registrationOrder.Count; i++)
                    {
                        SqlUdtRegistration reg = s_registeredByType[s_registrationOrder[i]];

                        if (!string.IsNullOrWhiteSpace(reg.SqlName))
                        {
                            exact[reg.SqlName] = reg;
                            if (!string.IsNullOrEmpty(reg.NormalizedSqlName) &&
                                !string.Equals(reg.NormalizedSqlName, reg.SqlName, StringComparison.OrdinalIgnoreCase))
                            {
                                exact[reg.NormalizedSqlName] = reg;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(reg.AssemblyQualifiedName))
                        {
                            exact[reg.AssemblyQualifiedName] = reg;
                        }

                        string? fullName = reg.ClrType.FullName;
                        if (!string.IsNullOrEmpty(fullName))
                        {
                            exact[fullName] = reg;
                        }

                        if (!string.IsNullOrEmpty(reg.NormalizedSqlShortName))
                        {
                            AddShortNameEntry(sqlShortRaw, reg.NormalizedSqlShortName, reg);
                        }

                        string clrShort = reg.ClrType.Name;
                        if (!string.IsNullOrEmpty(clrShort))
                        {
                            AddShortNameEntry(clrShortRaw, clrShort, reg);
                        }
                    }

                    snapshot = new NameLookupSnapshot(
                        exact.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
                        BuildUnambiguousShortMap(sqlShortRaw),
                        BuildUnambiguousShortMap(clrShortRaw));
                    s_nameLookupSnapshot = snapshot;
                }
                return snapshot;
            }
        }

        private static void AddShortNameEntry(Dictionary<string, SqlUdtRegistration?> map, string shortName, SqlUdtRegistration reg)
        {
            if (!map.TryGetValue(shortName, out SqlUdtRegistration? existing))
            {
                map[shortName] = reg;
            }
            else if (existing is not null && existing.ClrType == reg.ClrType)
            {
                map[shortName] = reg;
            }
            else
            {
                map[shortName] = null;
            }
        }

        private static FrozenDictionary<string, SqlUdtRegistration> BuildUnambiguousShortMap(Dictionary<string, SqlUdtRegistration?> raw)
        {
            var unambiguous = new Dictionary<string, SqlUdtRegistration>(raw.Count, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, SqlUdtRegistration?> kvp in raw)
            {
                if (kvp.Value is not null)
                {
                    unambiguous[kvp.Key] = kvp.Value;
                }
            }
            return unambiguous.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        internal static string NormalizeSqlNameForIndex(string sqlName)
        {
            if (string.IsNullOrWhiteSpace(sqlName))
            {
                return string.Empty;
            }

            ReadOnlySpan<char> trimmed = sqlName.AsSpan().Trim();
            if (trimmed.IndexOf('[') < 0)
            {
                return trimmed.Length == sqlName.Length ? sqlName : trimmed.ToString();
            }

            char[]? rented = null;
            Span<char> buffer = trimmed.Length <= 256
                ? stackalloc char[256]
                : (rented = ArrayPool<char>.Shared.Rent(trimmed.Length));
            try
            {
                int written = UnquoteSqlBrackets(trimmed, buffer);
                return buffer.Slice(0, written).Trim().ToString();
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        internal static string? ExtractSqlSchema(string normalizedSqlName)
        {
            if (string.IsNullOrEmpty(normalizedSqlName))
            {
                return null;
            }

            int lastDot = normalizedSqlName.LastIndexOf('.');
            if (lastDot <= 0)
            {
                return null;
            }

            int prevDot = normalizedSqlName.LastIndexOf('.', lastDot - 1);
            int start = prevDot >= 0 ? prevDot + 1 : 0;
            int length = lastDot - start;
            return length > 0 ? normalizedSqlName.Substring(start, length) : null;
        }

        internal static string ExtractSqlShortName(string normalizedSqlName)
        {
            if (string.IsNullOrEmpty(normalizedSqlName))
            {
                return string.Empty;
            }

            int lastDot = normalizedSqlName.LastIndexOf('.');
            return lastDot >= 0 && lastDot + 1 < normalizedSqlName.Length
                ? normalizedSqlName.Substring(lastDot + 1)
                : normalizedSqlName;
        }

        public static bool TryGet(Type type, out SqlUdtRegistration? registration)
        {
            if (type is null)
            {
                registration = null;
                return false;
            }

            return s_byType.TryGetValue(type, out registration);
        }

        public static bool TryGetByName(string name, out SqlUdtRegistration? registration)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                registration = null;
                return false;
            }

            return TryGetByName(name.AsSpan(), out registration);
        }

        /// <summary>
        /// Zero-allocation lookup of a registered UDT by SQL name (including bracketed 1-, 2-, or 3-part names),
        /// assembly-qualified name, full CLR name, or short name.
        /// </summary>
        public static bool TryGetByName(ReadOnlySpan<char> name, out SqlUdtRegistration? registration)
        {
            if (name.IsEmpty || name.IsWhiteSpace())
            {
                registration = null;
                return false;
            }

            NameLookupSnapshot snapshot = GetNameLookupSnapshot();
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> exactLookup =
                snapshot.Exact.GetAlternateLookup<ReadOnlySpan<char>>();

            if (exactLookup.TryGetValue(name, out registration))
            {
                return true;
            }

            int commaIndex = IndexOfCommaOutsideBrackets(name);
            bool isAssemblyQualified = commaIndex > 0;
            ReadOnlySpan<char> fullOrSqlName = (isAssemblyQualified ? name.Slice(0, commaIndex) : name).Trim();
            if (fullOrSqlName.IsEmpty)
            {
                registration = null;
                return false;
            }

            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> sqlShortLookup =
                snapshot.SqlShortNames.GetAlternateLookup<ReadOnlySpan<char>>();
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> clrShortLookup =
                snapshot.ClrShortNames.GetAlternateLookup<ReadOnlySpan<char>>();

            if (TryLookupCandidates(exactLookup, sqlShortLookup, clrShortLookup, fullOrSqlName, isAssemblyQualified, out registration))
            {
                return true;
            }

            if (!isAssemblyQualified && fullOrSqlName.IndexOf('[') >= 0)
            {
                const int StackLimit = 512;
                char[]? rented = null;
                Span<char> unquoted = fullOrSqlName.Length <= StackLimit
                    ? stackalloc char[StackLimit]
                    : (rented = ArrayPool<char>.Shared.Rent(fullOrSqlName.Length));
                try
                {
                    int written = UnquoteSqlBrackets(fullOrSqlName, unquoted);
                    ReadOnlySpan<char> normalized = unquoted.Slice(0, written).Trim();
                    if (!normalized.IsEmpty && TryLookupCandidates(exactLookup, sqlShortLookup, clrShortLookup, normalized, isAssemblyQualified: false, out registration))
                    {
                        return true;
                    }
                }
                finally
                {
                    if (rented is not null)
                    {
                        ArrayPool<char>.Shared.Return(rented, clearArray: false);
                    }
                }
            }

            registration = null;
            return false;
        }

        private static int IndexOfCommaOutsideBrackets(ReadOnlySpan<char> input)
        {
            bool inBrackets = false;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (!inBrackets)
                {
                    if (c == '[')
                    {
                        inBrackets = true;
                    }
                    else if (c == ',')
                    {
                        return i;
                    }
                }
                else if (c == ']')
                {
                    if (i + 1 < input.Length && input[i + 1] == ']')
                    {
                        i++;
                    }
                    else
                    {
                        inBrackets = false;
                    }
                }
            }
            return -1;
        }

        private static bool TryLookupCandidates(
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> exactLookup,
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> sqlShortLookup,
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> clrShortLookup,
            ReadOnlySpan<char> fullOrSqlName,
            bool isAssemblyQualified,
            out SqlUdtRegistration? registration)
        {
            if (exactLookup.TryGetValue(fullOrSqlName, out registration))
            {
                return true;
            }

            // For assembly-qualified CLR names (e.g. "OtherNs.Point, OtherAsm"), never fall back
            // to an unqualified short name match that could deserialize using the wrong CLR type.
            if (isAssemblyQualified)
            {
                registration = null;
                return false;
            }

            int lastDotIndex = fullOrSqlName.LastIndexOf('.');
            if (lastDotIndex > 0)
            {
                int prevDotIndex = fullOrSqlName.Slice(0, lastDotIndex).LastIndexOf('.');
                if (prevDotIndex >= 0)
                {
                    // Supports 3-part (db.schema.type) and 4-part (server.db.schema.type) SQL names.
                    ReadOnlySpan<char> schemaQualified = fullOrSqlName.Slice(prevDotIndex + 1);
                    if (exactLookup.TryGetValue(schemaQualified, out registration))
                    {
                        return true;
                    }
                }
            }

            if (lastDotIndex < 0)
            {
                if (sqlShortLookup.TryGetValue(fullOrSqlName, out registration) ||
                    clrShortLookup.TryGetValue(fullOrSqlName, out registration))
                {
                    return true;
                }
            }
            else if (lastDotIndex + 1 < fullOrSqlName.Length)
            {
                ReadOnlySpan<char> shortName = fullOrSqlName.Slice(lastDotIndex + 1);
                if (sqlShortLookup.TryGetValue(shortName, out SqlUdtRegistration? candidate) ||
                    clrShortLookup.TryGetValue(shortName, out candidate))
                {
                    // For SQL schema-qualified lookups (e.g. "sales.Point", "db.sales.Point", "srv.db.sales.Point"),
                    // never cross-match a UDT registered under a different SQL schema (e.g. "geo.Point").
                    string? registeredSchema = candidate.NormalizedSqlSchema;
                    if (registeredSchema is null)
                    {
                        registration = candidate;
                        return true;
                    }

                    int prevDotIndex = fullOrSqlName.Slice(0, lastDotIndex).LastIndexOf('.');
                    int schemaStart = prevDotIndex >= 0 ? prevDotIndex + 1 : 0;
                    ReadOnlySpan<char> requestedSchema = fullOrSqlName.Slice(schemaStart, lastDotIndex - schemaStart);
                    if (requestedSchema.Equals(registeredSchema.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        registration = candidate;
                        return true;
                    }
                }
            }

            registration = null;
            return false;
        }

        private static int UnquoteSqlBrackets(ReadOnlySpan<char> input, Span<char> destination)
        {
            int written = 0;
            bool inBrackets = false;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (!inBrackets)
                {
                    if (c == '[')
                    {
                        inBrackets = true;
                        continue;
                    }
                    destination[written++] = c;
                }
                else
                {
                    if (c == ']')
                    {
                        if (i + 1 < input.Length && input[i + 1] == ']')
                        {
                            destination[written++] = ']';
                            i++;
                        }
                        else
                        {
                            inBrackets = false;
                        }
                        continue;
                    }
                    destination[written++] = c;
                }
            }
            return written;
        }

        public static SqlUdtRegistration GetRequired(Type type)
        {
            if (type is null)
            {
                throw new ArgumentNullException(nameof(type));
            }

            if (s_byType.TryGetValue(type, out SqlUdtRegistration? registration))
            {
                return registration;
            }

            throw ADP.CreateInvalidUdtException(type, nameof(Strings.SqlUdtReason_NoUdtAttribute));
        }

        public static bool TryGet<T>(out SqlUdtRegistration? registration)
        {
            long currentVersion = Volatile.Read(ref s_version);
            TypeCacheEntry<T>? entry = Volatile.Read(ref Cache<T>.Entry);
            if (entry is not null && entry.Version == currentVersion)
            {
                registration = entry.Registration;
                return registration is not null;
            }

            TypeCacheEntry<T> refreshed = RefreshTypeCache<T>(currentVersion);
            registration = refreshed.Registration;
            return registration is not null;
        }

        public static SqlUdtRegistration GetRequired<T>()
        {
            if (TryGet<T>(out SqlUdtRegistration? registration) && registration is not null)
            {
                return registration;
            }

            throw ADP.CreateInvalidUdtException(typeof(T), nameof(Strings.SqlUdtReason_NoUdtAttribute));
        }

        public static bool TryGetTyped<T>(out SqlUdtRegistration<T>? registration)
        {
            long currentVersion = Volatile.Read(ref s_version);
            TypeCacheEntry<T>? entry = Volatile.Read(ref Cache<T>.Entry);
            if (entry is not null && entry.Version == currentVersion)
            {
                registration = entry.TypedRegistration;
                return registration is not null;
            }

            TypeCacheEntry<T> refreshed = RefreshTypeCache<T>(currentVersion);
            registration = refreshed.TypedRegistration;
            return registration is not null;
        }

        private static TypeCacheEntry<T> RefreshTypeCache<T>(long versionBefore)
        {
            s_byType.TryGetValue(typeof(T), out SqlUdtRegistration? untyped);
            s_byTypedType.TryGetValue(typeof(T), out object? typedObj);
            SqlUdtRegistration<T>? typed = typedObj as SqlUdtRegistration<T>;
            if (typed is not null && !ReferenceEquals(typed.Untyped, untyped))
            {
                typed = null;
            }

            var entry = new TypeCacheEntry<T>(versionBefore, untyped, typed);
            if (Volatile.Read(ref s_version) == versionBefore)
            {
                Volatile.Write(ref Cache<T>.Entry, entry);
            }
            return entry;
        }

        public static SqlUdtRegistration<T> GetRequiredTyped<T>()
        {
            if (TryGetTyped(out SqlUdtRegistration<T>? registration) && registration is not null)
            {
                return registration;
            }

            throw ADP.CreateInvalidUdtException(typeof(T), nameof(Strings.SqlUdtReason_NoUdtAttribute));
        }

        public static void Serialize<T>(Stream stream, in T value) =>
            GetRequiredTyped<T>().SerializeToStream(stream, in value);

        public static T Deserialize<T>(Stream stream) =>
            GetRequiredTyped<T>().DeserializeFromStream(stream);

        public static T Deserialize<T>(ReadOnlySpan<byte> data) =>
            GetRequiredTyped<T>().DeserializeFromSpan(data);

        public static bool TrySerialize<T>(in T value, Span<byte> destination, out int bytesWritten) =>
            GetRequiredTyped<T>().TryWriteToSpan(in value, destination, out bytesWritten);

        private static class Cache<T>
        {
            internal static TypeCacheEntry<T>? Entry;
        }
    }
}
