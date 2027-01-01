// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Numerics;
using System.Threading;

#nullable enable

namespace Microsoft.Data.SqlClient.Utilities
{
    /// <summary>
    /// Hybrid I/O buffer allocator and bounded large-buffer pool enforcing the 85,000-byte LOH boundary:
    /// buffers below <see cref="LohThresholdBytes"/> allocate on the Pinned Object Heap (POH),
    /// while buffers at or above <see cref="LohThresholdBytes"/> use unpinned (<c>pinned: false</c>)
    /// power-of-two bounded buckets with non-blocking Gen2 GC half-trimming and explicit <see cref="Trim"/>.
    /// </summary>
    internal static class HybridLargeIoBufferPool
    {
        internal const int LohThresholdBytes = 85_000;
        internal const int MinBucketShift = 17; // 128 KB (smallest power of two >= 85,000 B)
        internal const int MaxBucketShift = 24; // 16 MB
        internal const int BucketCount = MaxBucketShift - MinBucketShift + 1;
        internal const int MaxBuffersPerBucket = 4;

        private static readonly Lock s_gate = new();
        private static readonly byte[]?[][] s_buckets = CreateBuckets();
        private static readonly int[] s_counts = new int[BucketCount];
        private static long s_activeRentedBlocks;
        private static int s_pooledBlocks;
        private static int s_gen2CallbackArmed;

        private static byte[]?[][] CreateBuckets()
        {
            var buckets = new byte[]?[BucketCount][];
            for (int i = 0; i < BucketCount; i++)
            {
                buckets[i] = new byte[]?[MaxBuffersPerBucket];
            }
            return buckets;
        }

        internal static long ActiveRentedBlocks => Interlocked.Read(ref s_activeRentedBlocks);

        internal static int PooledBlocks => Volatile.Read(ref s_pooledBlocks);

        /// <summary>
        /// Allocates an exact-length I/O buffer: pinned on POH only when <paramref name="size"/> is strictly below
        /// <see cref="LohThresholdBytes"/>; unpinned when <paramref name="size"/> reaches LOH scale.
        /// </summary>
        internal static byte[] AllocateExactIoBuffer(int size)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(size);
            if (size == 0)
            {
                return Array.Empty<byte>();
            }

            bool pinOnPoh = size < LohThresholdBytes;
            return GC.AllocateUninitializedArray<byte>(size, pinned: pinOnPoh);
        }

        /// <summary>
        /// Rents an unpinned large buffer (<c>&gt;= 85,000 B</c>) rounded up to a power-of-two bucket when within
        /// <c>[128 KB .. 16 MB]</c>, or allocates an unpinned exact buffer above <c>16 MB</c>.
        /// </summary>
        internal static byte[] RentLarge(int minimumLength)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(minimumLength, LohThresholdBytes);

            int bucketIndex = GetBucketIndexForRent(minimumLength, out int bucketSize);
            if (bucketIndex >= 0)
            {
                using (s_gate.EnterScope())
                {
                    int count = s_counts[bucketIndex];
                    if (count > 0)
                    {
                        int top = count - 1;
                        byte[]? cached = s_buckets[bucketIndex][top];
                        s_buckets[bucketIndex][top] = null;
                        s_counts[bucketIndex] = top;
                        s_pooledBlocks--;
                        if (cached is not null)
                        {
                            Interlocked.Increment(ref s_activeRentedBlocks);
                            return cached;
                        }
                    }
                }

                byte[] created = GC.AllocateUninitializedArray<byte>(bucketSize, pinned: false);
                Interlocked.Increment(ref s_activeRentedBlocks);
                EnsureGen2CallbackArmed();
                return created;
            }

            byte[] oversized = GC.AllocateUninitializedArray<byte>(minimumLength, pinned: false);
            Interlocked.Increment(ref s_activeRentedBlocks);
            return oversized;
        }

        /// <summary>
        /// Clears sensitive/touched bytes and returns a large buffer rented via <see cref="RentLarge"/> to its
        /// power-of-two bucket (or discards it after clearing if the bucket is full or oversized).
        /// </summary>
        internal static void ReturnLarge(byte[]? buffer, int clearLength = -1, bool trackActiveDecrement = true)
        {
            if (buffer is null || buffer.Length < LohThresholdBytes)
            {
                return;
            }

            int bytesToClear = clearLength < 0 ? buffer.Length : Math.Min(clearLength, buffer.Length);
            if (bytesToClear > 0)
            {
                Array.Clear(buffer, 0, bytesToClear);
            }

            if (trackActiveDecrement)
            {
                DecrementActiveNonNegative();
            }

            int bucketIndex = GetExactBucketIndex(buffer.Length);
            if (bucketIndex < 0)
            {
                return;
            }

            bool armed = false;
            using (s_gate.EnterScope())
            {
                int count = s_counts[bucketIndex];
                if (count < MaxBuffersPerBucket)
                {
                    s_buckets[bucketIndex][count] = buffer;
                    s_counts[bucketIndex] = count + 1;
                    s_pooledBlocks++;
                    armed = true;
                }
            }

            if (armed)
            {
                EnsureGen2CallbackArmed();
            }
        }

        /// <summary>
        /// Explicitly releases all pooled large buffers across all buckets.
        /// </summary>
        internal static void Trim()
        {
            using (s_gate.EnterScope())
            {
                for (int b = 0; b < BucketCount; b++)
                {
                    int count = s_counts[b];
                    if (count > 0)
                    {
                        Array.Clear(s_buckets[b], 0, count);
                        s_counts[b] = 0;
                    }
                }
                s_pooledBlocks = 0;
            }
        }

        /// <summary>
        /// Non-blocking Gen2 GC trim callback: acquires the pool lock via <c>TryEnter()</c> and halves every
        /// non-empty bucket so idle LOH buffers decay deterministically without stalling GC finalization.
        /// </summary>
        internal static bool OnGen2Gc()
        {
            if (!s_gate.TryEnter())
            {
                // Contended during active rent/return: stay armed for the next Gen2 collection without blocking.
                return true;
            }

            try
            {
                int remainingTotal = 0;
                for (int b = 0; b < BucketCount; b++)
                {
                    int count = s_counts[b];
                    if (count <= 0)
                    {
                        continue;
                    }

                    int dropCount = Math.Max(1, count / 2);
                    int keepCount = count - dropCount;
                    for (int i = keepCount; i < count; i++)
                    {
                        s_buckets[b][i] = null;
                    }
                    s_counts[b] = keepCount;
                    remainingTotal += keepCount;
                }

                s_pooledBlocks = remainingTotal;
                return remainingTotal > 0;
            }
            finally
            {
                s_gate.Exit();
            }
        }

        private static void DecrementActiveNonNegative()
        {
            while (true)
            {
                long current = Volatile.Read(ref s_activeRentedBlocks);
                if (current <= 0)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref s_activeRentedBlocks, current - 1, current) == current)
                {
                    return;
                }
            }
        }

        private static int GetBucketIndexForRent(int minimumLength, out int bucketSize)
        {
            int maxSize = 1 << MaxBucketShift;
            if (minimumLength > maxSize)
            {
                bucketSize = 0;
                return -1;
            }

            int shift = BitOperations.Log2((uint)(minimumLength - 1)) + 1;
            if (shift < MinBucketShift)
            {
                shift = MinBucketShift;
            }

            bucketSize = 1 << shift;
            return shift - MinBucketShift;
        }

        private static int GetExactBucketIndex(int arrayLength)
        {
            if (!BitOperations.IsPow2((uint)arrayLength))
            {
                return -1;
            }

            int shift = BitOperations.TrailingZeroCount((uint)arrayLength);
            if (shift < MinBucketShift || shift > MaxBucketShift)
            {
                return -1;
            }

            return shift - MinBucketShift;
        }

        private static void EnsureGen2CallbackArmed()
        {
            if (Interlocked.CompareExchange(ref s_gen2CallbackArmed, 1, 0) == 0)
            {
                _ = new Gen2GcTrimSentinel();
            }
        }

        private sealed class Gen2GcTrimSentinel
        {
            ~Gen2GcTrimSentinel()
            {
                if (Environment.HasShutdownStarted || AppDomain.CurrentDomain.IsFinalizingForUnload())
                {
                    Volatile.Write(ref s_gen2CallbackArmed, 0);
                    return;
                }

                if (OnGen2Gc())
                {
                    GC.ReRegisterForFinalize(this);
                }
                else
                {
                    Volatile.Write(ref s_gen2CallbackArmed, 0);
                    if (Volatile.Read(ref s_pooledBlocks) > 0 &&
                        Interlocked.CompareExchange(ref s_gen2CallbackArmed, 1, 0) == 0)
                    {
                        GC.ReRegisterForFinalize(this);
                    }
                }
            }
        }
    }
}
