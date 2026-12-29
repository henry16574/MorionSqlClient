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
            SqlUdtRegistry.ParseSqlNameParts(SqlName, out string normalizedSqlName, out string? normalizedSqlSchema, out string normalizedSqlShortName);
            NormalizedSqlName = normalizedSqlName;
            NormalizedSqlSchema = normalizedSqlSchema;
            NormalizedSqlShortName = normalizedSqlShortName;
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

        private sealed class RegistrationPair
        {
            internal readonly SqlUdtRegistration Untyped;
            internal readonly object? Typed;

            internal RegistrationPair(SqlUdtRegistration untyped, object? typed)
            {
                Untyped = untyped;
                Typed = typed;
            }
        }

        private static readonly ConcurrentDictionary<Type, RegistrationPair> s_byType = new();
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
                s_byType[clrType] = new RegistrationPair(registration, typedRegistration);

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
                            if (!string.IsNullOrEmpty(reg.NormalizedSqlSchema) && !string.IsNullOrEmpty(reg.NormalizedSqlShortName))
                            {
                                string canonical = FormatCanonicalTwoPart(reg.NormalizedSqlSchema.AsSpan(), reg.NormalizedSqlShortName.AsSpan());
                                exact[canonical] = reg;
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

        private static readonly SearchValues<char> s_specialSqlNameChars = SearchValues.Create(".[],\"");

        internal static void ParseSqlNameParts(string sqlName, out string normalizedName, out string? schema, out string shortName)
        {
            normalizedName = string.Empty;
            schema = null;
            shortName = string.Empty;
            if (string.IsNullOrWhiteSpace(sqlName))
            {
                return;
            }

            ReadOnlySpan<char> trimmed = sqlName.AsSpan().Trim();
            if (!TrySplitSqlMultipart(trimmed, out ReadOnlySpan<char> rawSchema, out ReadOnlySpan<char> rawType, out bool hasSchema))
            {
                return;
            }

            if (!hasSchema)
            {
                shortName = UnquotePartToString(rawType);
                normalizedName = shortName.AsSpan().IndexOfAny(s_specialSqlNameChars) >= 0
                    ? FormatBracketQuoted(shortName.AsSpan())
                    : shortName;
                return;
            }

            schema = UnquotePartToString(rawSchema);
            shortName = UnquotePartToString(rawType);
            normalizedName = FormatCanonicalTwoPart(schema.AsSpan(), shortName.AsSpan());
        }

        internal static string NormalizeSqlNameForIndex(string sqlName)
        {
            ParseSqlNameParts(sqlName, out string normalizedName, out _, out _);
            return normalizedName;
        }

        internal static string? ExtractSqlSchema(string normalizedSqlName)
        {
            ParseSqlNameParts(normalizedSqlName, out _, out string? schema, out _);
            return schema;
        }

        internal static string ExtractSqlShortName(string normalizedSqlName)
        {
            ParseSqlNameParts(normalizedSqlName, out _, out _, out string shortName);
            return shortName;
        }

        private static bool TrySplitSqlMultipart(
            ReadOnlySpan<char> input,
            out ReadOnlySpan<char> schemaPart,
            out ReadOnlySpan<char> typePart,
            out bool hasSchema)
        {
            schemaPart = default;
            typePart = default;
            hasSchema = false;

            ReadOnlySpan<char> trimmed = input.Trim();
            if (trimmed.IsEmpty)
            {
                return false;
            }

            int lastDot = -1;
            int prevDot = -1;
            char quoteEnd = '\0';
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (quoteEnd == '\0')
                {
                    if (c == '[')
                    {
                        quoteEnd = ']';
                    }
                    else if (c == '"')
                    {
                        quoteEnd = '"';
                    }
                    else if (c == '.')
                    {
                        prevDot = lastDot;
                        lastDot = i;
                    }
                }
                else if (c == quoteEnd)
                {
                    if (i + 1 < trimmed.Length && trimmed[i + 1] == quoteEnd)
                    {
                        i++;
                    }
                    else
                    {
                        quoteEnd = '\0';
                    }
                }
            }

            if (lastDot < 0)
            {
                typePart = trimmed;
                return !typePart.IsEmpty;
            }

            int schemaStart = prevDot >= 0 ? prevDot + 1 : 0;
            schemaPart = trimmed.Slice(schemaStart, lastDot - schemaStart).Trim();
            typePart = trimmed.Slice(lastDot + 1).Trim();
            hasSchema = !schemaPart.IsEmpty;
            return !typePart.IsEmpty;
        }

        private static string UnquotePartToString(ReadOnlySpan<char> part)
        {
            ReadOnlySpan<char> trimmed = part.Trim();
            if (trimmed.IndexOfAny('[', '"') < 0)
            {
                return trimmed.ToString();
            }

            char[]? rented = null;
            Span<char> buf = trimmed.Length <= 256 ? stackalloc char[256] : (rented = ArrayPool<char>.Shared.Rent(trimmed.Length));
            try
            {
                int written = UnquoteSqlBrackets(trimmed, buf);
                return buf.Slice(0, written).Trim().ToString();
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        private static int WriteBracketEscaped(ReadOnlySpan<char> unquoted, Span<char> destination)
        {
            int w = 0;
            destination[w++] = '[';
            for (int i = 0; i < unquoted.Length; i++)
            {
                char c = unquoted[i];
                destination[w++] = c;
                if (c == ']')
                {
                    destination[w++] = ']';
                }
            }
            destination[w++] = ']';
            return w;
        }

        private static string FormatBracketQuoted(ReadOnlySpan<char> unquoted)
        {
            int maxLen = unquoted.Length * 2 + 2;
            char[]? rented = null;
            Span<char> buf = maxLen <= 512 ? stackalloc char[512] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
            try
            {
                int w = WriteBracketEscaped(unquoted, buf);
                return buf.Slice(0, w).ToString();
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        private static string FormatCanonicalTwoPart(ReadOnlySpan<char> schema, ReadOnlySpan<char> typeName)
        {
            int maxLen = (schema.Length + typeName.Length) * 2 + 5;
            char[]? rented = null;
            Span<char> buf = maxLen <= 512 ? stackalloc char[512] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
            try
            {
                int w = WriteBracketEscaped(schema, buf);
                buf[w++] = '.';
                w += WriteBracketEscaped(typeName, buf.Slice(w));
                return buf.Slice(0, w).ToString();
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<char>.Shared.Return(rented, clearArray: false);
                }
            }
        }

        public static bool TryGet(Type type, out SqlUdtRegistration? registration)
        {
            if (type is null)
            {
                registration = null;
                return false;
            }

            if (s_byType.TryGetValue(type, out RegistrationPair? pair))
            {
                registration = pair.Untyped;
                return true;
            }

            registration = null;
            return false;
        }

        internal static int ComputeTwoPartEscapedMaxLength(int schemaLength, int typeLength) =>
            checked((schemaLength + typeLength) * 2 + 5);

        internal static int ComputeSinglePartEscapedMaxLength(int typeLength) =>
            checked(typeLength * 2 + 2);

        internal static bool TryGetBySchemaAndName(
            string? schemaName,
            string? typeName,
            out SqlUdtRegistration? registration)
        {
            if (!string.IsNullOrEmpty(typeName))
            {
                if (!string.IsNullOrEmpty(schemaName))
                {
                    ReadOnlySpan<char> schemaSpan = schemaName.AsSpan();
                    ReadOnlySpan<char> typeSpan = typeName.AsSpan();
                    int maxLen = ComputeTwoPartEscapedMaxLength(schemaSpan.Length, typeSpan.Length);
                    char[]? rented = null;
                    Span<char> buf = maxLen <= 512 ? stackalloc char[512] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
                    try
                    {
                        int w = WriteBracketEscaped(schemaSpan, buf);
                        buf[w++] = '.';
                        w += WriteBracketEscaped(typeSpan, buf.Slice(w));
                        if (TryGetByName(buf.Slice(0, w), out registration))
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

                ReadOnlySpan<char> singleSpan = typeName.AsSpan();
                bool found;
                SqlUdtRegistration? candidate;
                if (singleSpan.IndexOfAny(s_specialSqlNameChars) >= 0)
                {
                    int maxLen = ComputeSinglePartEscapedMaxLength(singleSpan.Length);
                    char[]? rented = null;
                    Span<char> buf = maxLen <= 512 ? stackalloc char[512] : (rented = ArrayPool<char>.Shared.Rent(maxLen));
                    try
                    {
                        int w = WriteBracketEscaped(singleSpan, buf);
                        found = TryGetByName(buf.Slice(0, w), out candidate);
                    }
                    finally
                    {
                        if (rented is not null)
                        {
                            ArrayPool<char>.Shared.Return(rented, clearArray: false);
                        }
                    }
                }
                else
                {
                    found = TryGetByName(singleSpan, out candidate);
                }

                if (found)
                {
                    // When a schema was explicitly provided, only fall back to schema-less registrations
                    // so cross-schema lookups never match a UDT registered under a different schema.
                    if (string.IsNullOrEmpty(schemaName) || candidate!.NormalizedSqlSchema is null)
                    {
                        registration = candidate;
                        return true;
                    }
                }
            }

            registration = null;
            return false;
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

            registration = null;
            return false;
        }

        private static int IndexOfCommaOutsideBrackets(ReadOnlySpan<char> input)
        {
            char quoteEnd = '\0';
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (quoteEnd == '\0')
                {
                    if (c == '[')
                    {
                        quoteEnd = ']';
                    }
                    else if (c == '"')
                    {
                        quoteEnd = '"';
                    }
                    else if (c == ',')
                    {
                        return i;
                    }
                }
                else if (c == quoteEnd)
                {
                    if (i + 1 < input.Length && input[i + 1] == quoteEnd)
                    {
                        i++;
                    }
                    else
                    {
                        quoteEnd = '\0';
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

            // Split SQL multipart names on '.' outside [...] brackets before unquoting each segment,
            // preventing dots inside bracketed identifiers (e.g. [dbo].[Geo.Point]) from misaligning schema/type.
            if (!TrySplitSqlMultipart(fullOrSqlName, out ReadOnlySpan<char> rawSchema, out ReadOnlySpan<char> rawType, out bool hasSchema))
            {
                registration = null;
                return false;
            }

            const int StackLimit = 512;
            char[]? rentedType = null;
            Span<char> typeBuf = rawType.Length <= StackLimit ? stackalloc char[StackLimit] : (rentedType = ArrayPool<char>.Shared.Rent(rawType.Length));
            char[]? rentedSchema = null;
            char[]? rentedCanonical = null;
            try
            {
                int typeWritten = UnquoteSqlBrackets(rawType, typeBuf);
                ReadOnlySpan<char> unquotedType = typeBuf.Slice(0, typeWritten).Trim();
                if (unquotedType.IsEmpty)
                {
                    registration = null;
                    return false;
                }

                if (!hasSchema)
                {
                    if (exactLookup.TryGetValue(unquotedType, out registration) ||
                        sqlShortLookup.TryGetValue(unquotedType, out registration) ||
                        clrShortLookup.TryGetValue(unquotedType, out registration))
                    {
                        return true;
                    }
                    registration = null;
                    return false;
                }

                Span<char> schemaBuf = rawSchema.Length <= StackLimit ? stackalloc char[StackLimit] : (rentedSchema = ArrayPool<char>.Shared.Rent(rawSchema.Length));
                int schemaWritten = UnquoteSqlBrackets(rawSchema, schemaBuf);
                ReadOnlySpan<char> unquotedSchema = schemaBuf.Slice(0, schemaWritten).Trim();

                int maxCanonicalLen = ComputeTwoPartEscapedMaxLength(unquotedSchema.Length, unquotedType.Length);
                Span<char> canonicalBuf = maxCanonicalLen <= StackLimit ? stackalloc char[StackLimit] : (rentedCanonical = ArrayPool<char>.Shared.Rent(maxCanonicalLen));
                int cw = WriteBracketEscaped(unquotedSchema, canonicalBuf);
                canonicalBuf[cw++] = '.';
                cw += WriteBracketEscaped(unquotedType, canonicalBuf.Slice(cw));
                if (exactLookup.TryGetValue(canonicalBuf.Slice(0, cw), out registration))
                {
                    return true;
                }

                if (sqlShortLookup.TryGetValue(unquotedType, out SqlUdtRegistration? sqlCandidate))
                {
                    // For SQL schema-qualified lookups, never cross-match a UDT registered under a different SQL schema.
                    string? registeredSchema = sqlCandidate.NormalizedSqlSchema;
                    if (registeredSchema is null ||
                        unquotedSchema.Equals(registeredSchema.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        registration = sqlCandidate;
                        return true;
                    }
                }

                if (clrShortLookup.TryGetValue(unquotedType, out SqlUdtRegistration? clrCandidate))
                {
                    string? registeredSchema = clrCandidate.NormalizedSqlSchema;
                    if (registeredSchema is null ||
                        unquotedSchema.Equals(registeredSchema.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        registration = clrCandidate;
                        return true;
                    }
                }

                if (fullOrSqlName.IndexOfAny('[', '"') < 0 &&
                    sqlShortLookup.TryGetValue(fullOrSqlName, out SqlUdtRegistration? dottedCandidate) &&
                    dottedCandidate.NormalizedSqlSchema is null)
                {
                    registration = dottedCandidate;
                    return true;
                }

                registration = null;
                return false;
            }
            finally
            {
                if (rentedType is not null) ArrayPool<char>.Shared.Return(rentedType, clearArray: false);
                if (rentedSchema is not null) ArrayPool<char>.Shared.Return(rentedSchema, clearArray: false);
                if (rentedCanonical is not null) ArrayPool<char>.Shared.Return(rentedCanonical, clearArray: false);
            }
        }

        private static int UnquoteSqlBrackets(ReadOnlySpan<char> input, Span<char> destination)
        {
            int written = 0;
            char quoteEnd = '\0';
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (quoteEnd == '\0')
                {
                    if (c == '[')
                    {
                        quoteEnd = ']';
                        continue;
                    }
                    if (c == '"')
                    {
                        quoteEnd = '"';
                        continue;
                    }
                    destination[written++] = c;
                }
                else
                {
                    if (c == quoteEnd)
                    {
                        if (i + 1 < input.Length && input[i + 1] == quoteEnd)
                        {
                            destination[written++] = quoteEnd;
                            i++;
                        }
                        else
                        {
                            quoteEnd = '\0';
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

            if (s_byType.TryGetValue(type, out RegistrationPair? pair))
            {
                return pair.Untyped;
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
            SqlUdtRegistration? untyped = null;
            SqlUdtRegistration<T>? typed = null;
            if (s_byType.TryGetValue(typeof(T), out RegistrationPair? pair))
            {
                untyped = pair.Untyped;
                typed = pair.Typed as SqlUdtRegistration<T>;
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
