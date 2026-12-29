// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Microsoft.Data.Common
{
    /// <summary>
    /// Stack-allocated mutable character buffer with <see cref="ArrayPool{T}"/> fallback
    /// for zero-allocation string construction on hot paths.
    /// </summary>
    internal ref struct ValueStringBuilder
    {
        private char[]? _arrayToReturnToPool;
        private Span<char> _chars;
        private int _pos;

        internal ValueStringBuilder(Span<char> initialBuffer)
        {
            _arrayToReturnToPool = null;
            _chars = initialBuffer;
            _pos = 0;
        }

        internal ValueStringBuilder(int initialCapacity)
        {
            _arrayToReturnToPool = ArrayPool<char>.Shared.Rent(initialCapacity);
            _chars = _arrayToReturnToPool;
            _pos = 0;
        }

        internal int Length
        {
            readonly get => _pos;
            set
            {
                if ((uint)value > (uint)_chars.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                _pos = value;
            }
        }

        internal readonly ReadOnlySpan<char> RawSpan => _chars.Slice(0, _pos);

        internal ref char this[int index] => ref _chars[index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Append(char c)
        {
            int pos = _pos;
            Span<char> chars = _chars;
            if ((uint)pos < (uint)chars.Length)
            {
                chars[pos] = c;
                _pos = pos + 1;
            }
            else
            {
                GrowAndAppend(c);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Append(string? s)
        {
            if (s is null)
            {
                return;
            }

            int pos = _pos;
            if (s.Length == 1 && (uint)pos < (uint)_chars.Length)
            {
                _chars[pos] = s[0];
                _pos = pos + 1;
                return;
            }

            Append(s.AsSpan());
        }

        internal void Append(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
            {
                return;
            }

            int pos = _pos;
            if (value.Length > _chars.Length - pos)
            {
                Grow(value.Length);
            }

            value.CopyTo(_chars.Slice(pos));
            _pos = pos + value.Length;
        }

        internal void AppendInt32(int value)
        {
            Span<char> dest = _chars.Slice(_pos);
            if (!value.TryFormat(dest, out int charsWritten, provider: null))
            {
                Grow(12);
                value.TryFormat(_chars.Slice(_pos), out charsWritten, provider: null);
            }
            _pos += charsWritten;
        }

        internal void AppendInt32Invariant(int value)
        {
            Span<char> dest = _chars.Slice(_pos);
            if (!value.TryFormat(dest, out int charsWritten, provider: System.Globalization.CultureInfo.InvariantCulture))
            {
                Grow(12);
                value.TryFormat(_chars.Slice(_pos), out charsWritten, provider: System.Globalization.CultureInfo.InvariantCulture);
            }
            _pos += charsWritten;
        }

        internal void Clear() => _pos = 0;

        internal string ToStringAndDispose()
        {
            string s = _pos == 0 ? string.Empty : new string(_chars.Slice(0, _pos));
            Dispose();
            return s;
        }

        public readonly override string ToString() => _pos == 0 ? string.Empty : new string(_chars.Slice(0, _pos));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Dispose()
        {
            char[]? toReturn = _arrayToReturnToPool;
            this = default;
            if (toReturn is not null)
            {
                ArrayPool<char>.Shared.Return(toReturn);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void GrowAndAppend(char c)
        {
            Grow(1);
            Append(c);
        }

        internal void GrowForTest(int additionalCapacityBeyondPos) => Grow(additionalCapacityBeyondPos);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow(int additionalCapacityBeyondPos)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(additionalCapacityBeyondPos);
            int required = checked(_pos + additionalCapacityBeyondPos);
            int newCapacity = (int)Math.Max((uint)required, Math.Min((uint)_chars.Length * 2, (uint)Array.MaxLength));
            char[] poolArray = ArrayPool<char>.Shared.Rent(newCapacity);
            _chars.Slice(0, _pos).CopyTo(poolArray);

            char[]? toReturn = _arrayToReturnToPool;
            _chars = _arrayToReturnToPool = poolArray;
            if (toReturn is not null)
            {
                ArrayPool<char>.Shared.Return(toReturn);
            }
        }
    }
}
