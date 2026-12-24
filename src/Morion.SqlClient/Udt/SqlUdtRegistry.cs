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
        }

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
        public Type ClrType { get; }
        public string SqlName { get; }
        internal string NormalizedSqlName { get; }
        internal string? NormalizedSqlSchema { get; }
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
                FrozenDictionary<string, SqlUdtRegistration>.Empty);

            internal NameLookupSnapshot(
                FrozenDictionary<string, SqlUdtRegistration> exact,
                FrozenDictionary<string, SqlUdtRegistration> shortNames)
            {
                Exact = exact;
                ShortNames = shortNames;
            }

            internal FrozenDictionary<string, SqlUdtRegistration> Exact { get; }
            internal FrozenDictionary<string, SqlUdtRegistration> ShortNames { get; }
        }

        private static readonly ConcurrentDictionary<Type, SqlUdtRegistration> s_byType = new();
        private static long s_version;
        private static readonly Lock s_byNameLock = new();
        private static readonly Dictionary<string, SqlUdtRegistration> s_byNameMutable = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, SqlUdtRegistration?> s_shortNameMutable = new(StringComparer.OrdinalIgnoreCase);
        private static volatile NameLookupSnapshot? s_nameLookupSnapshot = NameLookupSnapshot.Empty;

        public static void Register<T>(SqlUdtRegistration<T> registration)
        {
            if (registration is null)
            {
                throw new ArgumentNullException(nameof(registration));
            }

            Register(registration.Untyped);
            Cache<T>.TypedRegistration = registration;
            Cache<T>.Registration = registration.Untyped;
            Volatile.Write(ref Cache<T>.Version, Volatile.Read(ref s_version));
        }

        public static void Register(SqlUdtRegistration registration)
        {
            if (registration is null)
            {
                throw new ArgumentNullException(nameof(registration));
            }

            s_byType[registration.ClrType] = registration;

            lock (s_byNameLock)
            {
                if (!string.IsNullOrWhiteSpace(registration.SqlName))
                {
                    s_byNameMutable[registration.SqlName] = registration;
                    if (!string.IsNullOrEmpty(registration.NormalizedSqlName) &&
                        !string.Equals(registration.NormalizedSqlName, registration.SqlName, StringComparison.OrdinalIgnoreCase))
                    {
                        s_byNameMutable[registration.NormalizedSqlName] = registration;
                    }
                }

                if (!string.IsNullOrWhiteSpace(registration.AssemblyQualifiedName))
                {
                    s_byNameMutable[registration.AssemblyQualifiedName] = registration;
                }

                string? fullName = registration.ClrType.FullName;
                if (!string.IsNullOrEmpty(fullName))
                {
                    s_byNameMutable[fullName] = registration;
                }

                string shortName = registration.ClrType.Name;
                if (!string.IsNullOrEmpty(shortName))
                {
                    if (!s_shortNameMutable.TryGetValue(shortName, out SqlUdtRegistration? existing))
                    {
                        s_shortNameMutable[shortName] = registration;
                    }
                    else if (existing is not null && existing.ClrType == registration.ClrType)
                    {
                        s_shortNameMutable[shortName] = registration;
                    }
                    else
                    {
                        // Mark short name as ambiguous across multiple distinct CLR types.
                        s_shortNameMutable[shortName] = null;
                    }
                }

                s_nameLookupSnapshot = null;
            }

            Interlocked.Increment(ref s_version);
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
                    var exact = s_byNameMutable.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
                    var unambiguousShort = new Dictionary<string, SqlUdtRegistration>(s_shortNameMutable.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, SqlUdtRegistration?> kvp in s_shortNameMutable)
                    {
                        if (kvp.Value is not null)
                        {
                            unambiguousShort[kvp.Key] = kvp.Value;
                        }
                    }
                    snapshot = new NameLookupSnapshot(exact, unambiguousShort.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase));
                    s_nameLookupSnapshot = snapshot;
                }
                return snapshot;
            }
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

            int commaIndex = name.IndexOf(',');
            bool isAssemblyQualified = commaIndex > 0;
            ReadOnlySpan<char> fullOrSqlName = (isAssemblyQualified ? name.Slice(0, commaIndex) : name).Trim();
            if (fullOrSqlName.IsEmpty)
            {
                registration = null;
                return false;
            }

            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> shortLookup =
                snapshot.ShortNames.GetAlternateLookup<ReadOnlySpan<char>>();

            if (TryLookupCandidates(exactLookup, shortLookup, fullOrSqlName, isAssemblyQualified, out registration))
            {
                return true;
            }

            if (fullOrSqlName.IndexOf('[') >= 0)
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
                    if (!normalized.IsEmpty && TryLookupCandidates(exactLookup, shortLookup, normalized, isAssemblyQualified, out registration))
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

        private static bool TryLookupCandidates(
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> exactLookup,
            FrozenDictionary<string, SqlUdtRegistration>.AlternateLookup<ReadOnlySpan<char>> shortLookup,
            ReadOnlySpan<char> fullOrSqlName,
            bool isAssemblyQualified,
            out SqlUdtRegistration? registration)
        {
            if (exactLookup.TryGetValue(fullOrSqlName, out registration))
            {
                return true;
            }

            int firstDotIndex = fullOrSqlName.IndexOf('.');
            int lastDotIndex = fullOrSqlName.LastIndexOf('.');
            if (firstDotIndex >= 0 && lastDotIndex > firstDotIndex)
            {
                ReadOnlySpan<char> schemaQualified = fullOrSqlName.Slice(firstDotIndex + 1);
                if (exactLookup.TryGetValue(schemaQualified, out registration))
                {
                    return true;
                }
            }

            if (lastDotIndex < 0)
            {
                if (shortLookup.TryGetValue(fullOrSqlName, out registration))
                {
                    return true;
                }
            }
            else if (lastDotIndex + 1 < fullOrSqlName.Length)
            {
                ReadOnlySpan<char> shortName = fullOrSqlName.Slice(lastDotIndex + 1);
                if (shortLookup.TryGetValue(shortName, out SqlUdtRegistration? candidate))
                {
                    if (isAssemblyQualified)
                    {
                        registration = candidate;
                        return true;
                    }

                    // For SQL schema-qualified lookups (e.g. "sales.Point" or "db.sales.Point"),
                    // never cross-match a UDT registered under a different SQL schema (e.g. "geo.Point").
                    string? registeredSchema = candidate.NormalizedSqlSchema;
                    if (registeredSchema is null)
                    {
                        registration = candidate;
                        return true;
                    }

                    int schemaStart = firstDotIndex < lastDotIndex ? firstDotIndex + 1 : 0;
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
            SqlUdtRegistration? cached = Cache<T>.Registration;
            if (cached is not null && Volatile.Read(ref Cache<T>.Version) == currentVersion)
            {
                registration = cached;
                return true;
            }
            if (s_byType.TryGetValue(typeof(T), out registration))
            {
                Cache<T>.Registration = registration;
                Volatile.Write(ref Cache<T>.Version, currentVersion);
                return true;
            }
            return false;
        }

        public static SqlUdtRegistration GetRequired<T>()
        {
            long currentVersion = Volatile.Read(ref s_version);
            SqlUdtRegistration? registration = Cache<T>.Registration;
            if (registration is not null && Volatile.Read(ref Cache<T>.Version) == currentVersion)
            {
                return registration;
            }
            registration = GetRequired(typeof(T));
            Cache<T>.Registration = registration;
            Volatile.Write(ref Cache<T>.Version, currentVersion);
            return registration;
        }

        public static bool TryGetTyped<T>(out SqlUdtRegistration<T>? registration)
        {
            long currentVersion = Volatile.Read(ref s_version);
            SqlUdtRegistration<T>? typed = Cache<T>.TypedRegistration;
            if (typed is not null)
            {
                if (Volatile.Read(ref Cache<T>.Version) == currentVersion)
                {
                    registration = typed;
                    return true;
                }

                if (s_byType.TryGetValue(typeof(T), out SqlUdtRegistration? latest) && ReferenceEquals(latest, typed.Untyped))
                {
                    Cache<T>.Registration = latest;
                    Volatile.Write(ref Cache<T>.Version, currentVersion);
                    registration = typed;
                    return true;
                }

                Cache<T>.TypedRegistration = null;
                Cache<T>.Registration = latest;
                Volatile.Write(ref Cache<T>.Version, currentVersion);
            }

            registration = null;
            return false;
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
            internal static long Version = -1;
            internal static SqlUdtRegistration? Registration;
            internal static SqlUdtRegistration<T>? TypedRegistration;
        }
    }
}
