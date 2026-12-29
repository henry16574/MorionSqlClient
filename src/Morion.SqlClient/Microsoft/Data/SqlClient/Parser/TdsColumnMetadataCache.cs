// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Microsoft.Data.SqlClient.Parser.Tokens;

namespace Microsoft.Data.SqlClient.Parser
{
    /// <summary>
    /// Bounded 32-entry MRU cache of immutable <see cref="TdsColumnMetadataToken"/> instances
    /// keyed directly on raw contiguous <c>SQLCOLMETADATA</c> TDS wire bytes plus active
    /// parser codepage/LCID state.
    /// </summary>
    internal sealed class TdsColumnMetadataCache
    {
        internal const int MaxEntries = 32;
        internal const int MaxWireBytes = 4096;

        private sealed class Entry
        {
            internal readonly int ColumnCount;
            internal readonly int DefaultCodePage;
            internal readonly int DefaultLcid;
            internal readonly uint WirePrefix;
            internal readonly byte[] WireBytes;
            internal readonly TdsColumnMetadataToken Metadata;

            internal Entry(
                int columnCount,
                int defaultCodePage,
                int defaultLcid,
                uint wirePrefix,
                byte[] wireBytes,
                TdsColumnMetadataToken metadata)
            {
                ColumnCount = columnCount;
                DefaultCodePage = defaultCodePage;
                DefaultLcid = defaultLcid;
                WirePrefix = wirePrefix;
                WireBytes = wireBytes;
                Metadata = metadata;
            }
        }

        private readonly Entry?[] _entries = new Entry?[MaxEntries];
        private readonly Lock _lock = new();
        private int _count;

        private static uint ReadWirePrefix(ReadOnlySpan<byte> wireBytes)
        {
            if (wireBytes.Length >= 4)
            {
                return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(wireBytes);
            }
            uint prefix = 0;
            for (int i = 0; i < wireBytes.Length; i++)
            {
                prefix |= (uint)wireBytes[i] << (i * 8);
            }
            return prefix;
        }

        internal bool TryLookup(
            int columnCount,
            int defaultCodePage,
            int defaultLcid,
            ReadOnlySpan<byte> availableWireBytes,
            [NotNullWhen(true)] out TdsColumnMetadataToken? metadata,
            out int consumedBytes)
        {
            if (availableWireBytes.IsEmpty)
            {
                metadata = null;
                consumedBytes = 0;
                return false;
            }

            uint availablePrefix = ReadWirePrefix(availableWireBytes);

            lock (_lock)
            {
                for (int i = 0; i < _count; i++)
                {
                    Entry entry = _entries[i]!;
                    byte[] wire = entry.WireBytes;
                    if (entry.ColumnCount == columnCount &&
                        availableWireBytes.Length >= wire.Length &&
                        (wire.Length < 4 || entry.WirePrefix == availablePrefix) &&
                        entry.DefaultCodePage == defaultCodePage &&
                        entry.DefaultLcid == defaultLcid &&
                        availableWireBytes.Slice(0, wire.Length).SequenceEqual(wire))
                    {
                        if (i > 0)
                        {
                            PromoteToFront(i, entry);
                        }

                        metadata = entry.Metadata;
                        consumedBytes = wire.Length;
                        return true;
                    }
                }
            }

            metadata = null;
            consumedBytes = 0;
            return false;
        }

        internal void Store(
            int columnCount,
            int defaultCodePage,
            int defaultLcid,
            ReadOnlySpan<byte> wireBytes,
            TdsColumnMetadataToken metadata)
        {
            if (wireBytes.IsEmpty || wireBytes.Length > MaxWireBytes)
            {
                return;
            }

            metadata.EnsureVisibleColumnsInitialized();
            metadata.MarkCachedImmutable();
            uint wirePrefix = ReadWirePrefix(wireBytes);

            lock (_lock)
            {
                for (int i = 0; i < _count; i++)
                {
                    Entry existing = _entries[i]!;
                    if (existing.ColumnCount == columnCount &&
                        existing.WirePrefix == wirePrefix &&
                        existing.DefaultCodePage == defaultCodePage &&
                        existing.DefaultLcid == defaultLcid &&
                        wireBytes.SequenceEqual(existing.WireBytes))
                    {
                        if (i > 0)
                        {
                            PromoteToFront(i, existing);
                        }
                        return;
                    }
                }

                Entry newEntry = new Entry(
                    columnCount,
                    defaultCodePage,
                    defaultLcid,
                    wirePrefix,
                    wireBytes.ToArray(),
                    metadata);

                int limit = _count < MaxEntries ? _count++ : MaxEntries - 1;
                for (int j = limit; j > 0; j--)
                {
                    _entries[j] = _entries[j - 1];
                }
                _entries[0] = newEntry;
            }
        }

        internal void Clear()
        {
            lock (_lock)
            {
                if (_count > 0)
                {
                    Array.Clear(_entries, 0, _count);
                    _count = 0;
                }
            }
        }

        private void PromoteToFront(int index, Entry entry)
        {
            for (int j = index; j > 0; j--)
            {
                _entries[j] = _entries[j - 1];
            }
            _entries[0] = entry;
        }
    }
}
