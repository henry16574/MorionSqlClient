// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Parser;

#nullable enable

namespace Microsoft.Data.SqlTypes;

/// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/SqlVector/*' />
public readonly struct SqlVector<T> : INullable, ISqlVector
where T : unmanaged
{
    #region Constants

    private const byte VecHeaderMagicNo = 0xA9;
    private const byte VecVersionNo = 0x01;

    // Offsets of the fields within the vector header. Refer to TDS section 2.2.5.5.7.
    private const int VecHeaderLengthOffset = 2;
    private const int VecHeaderElementTypeOffset = TdsEnums.VECTOR_ELEMENT_TYPE_OFFSET;

    #endregion

    #region Fields

    private readonly byte _elementType;
    private readonly byte _elementSize;
    private readonly bool _isNull;
    private readonly byte[]? _tdsBytes;
    private readonly int _size;

    #endregion

    #region Constructors

    private SqlVector(int length, bool validateLength)
    {
        (_elementType, _elementSize, int maxElements) = GetTypeFieldsOrThrow();
        if (length < 0 || (validateLength && length > maxElements))
        {
            throw ADP.InvalidArraySize(nameof(length));
        }

        _isNull = true;

        Length = length;
        _size = TdsEnums.VECTOR_HEADER_SIZE + (_elementSize * Length);

        _tdsBytes = Array.Empty<byte>();
        Memory = new();
    }

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/CreateNull/*' />
    public static SqlVector<T> CreateNull(int length) => new(length, validateLength: true);

    /// <summary>
    /// Creates a null vector for a column read from the server, without applying the
    /// element count limit which governs construction by a caller.
    /// </summary>
    /// <remarks>
    /// The limit is the number of elements of <typeparamref name="T"/> whose payload fits
    /// in the maximum vector size, so it is a property of the type a value is sent as. A column read
    /// as a wider type than its own base type can exceed it: a <c>float16</c> column may
    /// declare up to 3996 dimensions, while 1998 is the most that can be sent as
    /// <c>float32</c>. Rejecting those here would make such a column unreadable, which on
    /// .NET Framework would mean unreadable by any means, since every read path there
    /// widens to <c>float32</c>.
    /// </remarks>
    internal static SqlVector<T> CreateNullFromServer(int length) => new(length, validateLength: false);

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/ctor1/*' />
    public SqlVector(ReadOnlyMemory<T> memory) : this(memory, validateLength: true)
    {
    }

    private SqlVector(ReadOnlyMemory<T> memory, bool validateLength)
    {
        (_elementType, _elementSize, int maxElements) = GetTypeFieldsOrThrow();
        if (validateLength && memory.Length > maxElements)
        {
            throw ADP.InvalidArraySize(nameof(memory));
        }

        _isNull = false;

        Length = memory.Length;
        _size = TdsEnums.VECTOR_HEADER_SIZE + (_elementSize * Length);

        _tdsBytes = null;
        Memory = memory;
    }

    internal SqlVector(T[] elements, byte elementType, byte elementSize)
    {
        _elementType = elementType;
        _elementSize = elementSize;
        _isNull = false;
        Length = elements.Length;
        _size = TdsEnums.VECTOR_HEADER_SIZE + (_elementSize * Length);
        _tdsBytes = null;
        Memory = new ReadOnlyMemory<T>(elements);
    }

    private SqlVector(byte[] tdsBytes)
    {
        (_elementType, _elementSize, _) = GetTypeFieldsOrThrow();

        (Length, _size) = GetCountsOrThrow(tdsBytes);

        _isNull = false;

        _tdsBytes = tdsBytes;
        Memory = new(MakeArray());
    }

    #endregion

    #region Methods

    internal string GetString()
    {
        if (IsNull)
        {
            return SQLMessage.NullString();
        }

        if (typeof(T) == typeof(Half))
        {
            // Widening binary16 to binary32 is exact, so serialising the widened values
            // renders the true value of every element. Serialising Half directly would
            // instead produce the shortest string that round-trips to the same Half,
            // which can misrepresent the value: 65504 would render as "65500".
            ReadOnlySpan<Half> elements = MemoryMarshal.Cast<T, Half>(Memory.Span);
            if (elements.IsEmpty)
            {
                return "[]";
            }

            float[] rented = ArrayPool<float>.Shared.Rent(elements.Length);
            try
            {
                WidenHalfSpanToSingle(elements, rented.AsSpan(0, elements.Length));
                return JsonSerializer.Serialize(
                    new ReadOnlyMemory<float>(rented, 0, elements.Length),
                    SqlClientJsonSerializerContext.Default.ReadOnlyMemorySingle);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(rented);
            }
        }

        // GetTypeFieldsOrThrow guarantees T is float once Half is handled above.
        ReadOnlyMemory<T> mem = Memory;
        return JsonSerializer.Serialize(
            Unsafe.As<ReadOnlyMemory<T>, ReadOnlyMemory<float>>(ref mem),
            SqlClientJsonSerializerContext.Default.ReadOnlyMemorySingle);
    }

    /// <summary>
    /// Creates a vector from a TDS payload, converting the elements when the payload's
    /// base type differs from <typeparamref name="T"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only widening conversions are performed, because they are always exact. A
    /// <c>float16</c> payload can therefore be read as a <see cref="SqlVector{T}"/> of
    /// <see cref="float"/>, which is the only way for .NET Framework callers to read
    /// such a column in a strongly typed form, as <c>System.Half</c> is unavailable there.
    /// </para>
    /// <para>
    /// The converted vector carries a payload rebuilt for <typeparamref name="T"/>, so
    /// that <typeparamref name="T"/> alone continues to determine the base type used when
    /// the value is sent back to the server.
    /// </para>
    /// </remarks>
    internal static SqlVector<T> FromTdsPayload(byte[] tdsBytes, bool allowWidening = true)
    {
        if (!allowWidening)
        {
            return new SqlVector<T>(tdsBytes);
        }

        ThrowIfHeaderInvalid(tdsBytes);
        ThrowIfNotConvertibleFrom(tdsBytes[VecHeaderElementTypeOffset]);

        if (tdsBytes[VecHeaderElementTypeOffset] == ElementTypeOf())
        {
            return new SqlVector<T>(tdsBytes);
        }

        return new SqlVector<T>(WidenFloat16Payload(tdsBytes), validateLength: false);
    }

    /// <summary>
    /// Parses the existing JSON-to-float32 parameter representation. Other base types are
    /// converted by SQL Server rather than by a client-side JSON narrowing operation.
    /// </summary>
    internal static SqlVector<T> Parse(string json)
    {
        if (typeof(T) != typeof(float))
        {
            throw SQL.VectorTypeNotSupported(typeof(T).FullName);
        }

        try
        {
            float[]? values = JsonSerializer.Deserialize(
                json, SqlClientJsonSerializerContext.Default.SingleArray);
            if (values is null)
            {
                throw new JsonException("JSON vector payload cannot be null.");
            }
            return new SqlVector<T>(Unsafe.As<float[], T[]>(ref values));
        }
        catch (Exception ex) when (ex is ArgumentNullException || ex is JsonException)
        {
            throw ADP.InvalidJsonStringForVector(json, ex);
        }
    }

    /// <summary>
    /// Throws if a payload with the given base type cannot be surfaced as a vector of
    /// <typeparamref name="T"/>.
    /// </summary>
    /// <remarks>
    /// Whether a payload can be read as a given element type is a property of the column's
    /// base type, so this is checked before a value is examined. A null value would
    /// otherwise appear to succeed where a populated one in the same column fails.
    /// </remarks>
    internal static void ThrowIfNotConvertibleFrom(byte payloadElementType)
    {
        byte targetElementType = ElementTypeOf();

        if (payloadElementType == targetElementType)
        {
            return;
        }

        // Widening is exact, so it is performed implicitly. Narrowing is lossy and never is.
        if (payloadElementType == (byte)MetaType.SqlVectorElementType.Float16 &&
            targetElementType == (byte)MetaType.SqlVectorElementType.Float32)
        {
            return;
        }

        throw SQL.VectorTypeNotSupported(typeof(T).FullName);
    }

    /// <summary>
    /// Validates the fields of a vector header which do not depend on the base type.
    /// </summary>
    private static void ThrowIfHeaderInvalid(byte[] tdsBytes)
    {
        if (tdsBytes.Length < TdsEnums.VECTOR_HEADER_SIZE ||
            tdsBytes[0] != VecHeaderMagicNo ||
            tdsBytes[1] != VecVersionNo)
        {
            throw ADP.InvalidVectorHeader();
        }
    }

    /// <summary>
    /// Returns the vector base type which corresponds to <typeparamref name="T"/>.
    /// </summary>
    private static byte ElementTypeOf()
    {
        (byte elementType, _, _) = GetTypeFieldsOrThrow();

        return elementType;
    }

    /// <summary>
    /// Widens the <c>float16</c> elements of a TDS payload to single precision values.
    /// </summary>
    private static ReadOnlyMemory<T> WidenFloat16Payload(byte[] tdsBytes)
    {
        const int Float16ElementSize = 2;

        int length = BinaryPrimitives.ReadUInt16LittleEndian(tdsBytes.AsSpan(VecHeaderLengthOffset));

        if (tdsBytes.Length != TdsEnums.VECTOR_HEADER_SIZE + (Float16ElementSize * length))
        {
            throw ADP.InvalidVectorHeader();
        }

        float[] widened = length == 0 ? Array.Empty<float>() : GC.AllocateUninitializedArray<float>(length);

        if (length > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                ReadOnlySpan<Half> src = MemoryMarshal.Cast<byte, Half>(tdsBytes.AsSpan(TdsEnums.VECTOR_HEADER_SIZE));
                WidenHalfSpanToSingle(src, widened);
            }
            else
            {
                for (int i = 0, currPosition = TdsEnums.VECTOR_HEADER_SIZE; i < length; i++, currPosition += Float16ElementSize)
                {
                    widened[i] = Float16Converter.ToSingle(
                        BinaryPrimitives.ReadUInt16LittleEndian(tdsBytes.AsSpan(currPosition)));
                }
            }
        }

        // T is known to be float on this path; reinterpret ReadOnlyMemory<float> without boxing.
        ReadOnlyMemory<float> result = new(widened);
        return Unsafe.As<ReadOnlyMemory<float>, ReadOnlyMemory<T>>(ref result);
    }

    /// <summary>
    /// Widens a little-endian span of IEEE 754 binary16 values to binary32 across the 5-tier SIMD ladder
    /// (Vector512 / AVX-512 → Vector256 / AVX2 → DCE-guarded [NoInlining] Vector128 → Scalar) for normal/zero lanes
    /// and exact scalar conversion whenever a vector contains subnormal, infinite, or NaN lanes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void WidenHalfSpanToSingle(ReadOnlySpan<Half> source, Span<float> destination)
    {
        int length = source.Length;
        if (destination.Length < length)
        {
            ThrowDestinationTooShort();
        }

        if (length == 0)
        {
            return;
        }

        int i = 0;
        if (BitConverter.IsLittleEndian)
        {
            bool useAvx512 = System.Runtime.Intrinsics.X86.Avx512F.IsSupported &&
                             System.Runtime.Intrinsics.X86.Avx512BW.IsSupported;
            bool useAvx2 = System.Runtime.Intrinsics.X86.Avx2.IsSupported || Vector256.IsHardwareAccelerated;

            if (useAvx512 && length >= Vector512<float>.Count * 2)
            {
                i = WidenHalfVector512(source, destination);
            }
            else if (useAvx2 && length >= Vector256<float>.Count)
            {
                i = WidenHalfVector256From(source, destination, 0);
            }
            else if (!useAvx512 && !System.Runtime.Intrinsics.X86.Avx2.IsSupported &&
                     Vector128.IsHardwareAccelerated && length >= Vector128<float>.Count * 4)
            {
                i = WidenHalfPortableVector128(source, destination);
            }

            while (Vector128.IsHardwareAccelerated && length - i >= Vector128<float>.Count)
            {
                i = WidenHalfSingleVector128Step(source, destination, i);
            }
        }

        for (; i < length; i++)
        {
            destination[i] = (float)source[i];
        }
    }

    internal static void WidenHalfScalar(ReadOnlySpan<Half> source, Span<float> destination)
    {
        if (destination.Length < source.Length)
        {
            ThrowDestinationTooShort();
        }

        for (int i = 0; i < source.Length; i++)
        {
            destination[i] = (float)source[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int WidenHalfVector512(ReadOnlySpan<Half> source, Span<float> destination)
    {
        ReadOnlySpan<ushort> srcBits = MemoryMarshal.Cast<Half, ushort>(source);
        ref ushort srcRef = ref MemoryMarshal.GetReference(srcBits);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        Vector512<uint> signMask = Vector512.Create(0x8000u);
        Vector512<uint> magMask = Vector512.Create(0x7FFFu);
        Vector512<uint> minNormal = Vector512.Create(0x0400u);
        Vector512<uint> infNanMin = Vector512.Create(0x7C00u);
        Vector512<uint> biasAdjust = Vector512.Create(112u << 10);

        int width = Vector512<float>.Count;
        int limit = source.Length - width;
        int i = 0;
        for (; i <= limit; i += width)
        {
            Vector256<ushort> halfVec = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
            (Vector256<uint> lo, Vector256<uint> hi) = Vector256.Widen(halfVec);
            Vector512<uint> bits = Vector512.Create(lo, hi);
            Vector512<uint> mag = bits & magMask;
            Vector512<uint> isZero = Vector512.Equals(mag, Vector512<uint>.Zero);
            Vector512<uint> isSpecial = (Vector512.LessThan(mag, minNormal) & ~isZero) | Vector512.GreaterThanOrEqual(mag, infNanMin);

            if (Vector512.EqualsAll(isSpecial, Vector512<uint>.Zero))
            {
                Vector512<uint> sign = (bits & signMask) << 16;
                Vector512<uint> normal = sign | ((mag + biasAdjust) << 13);
                Vector512<float> result = Vector512.AsSingle(Vector512.ConditionalSelect(isZero, sign, normal));
                result.StoreUnsafe(ref dstRef, (nuint)i);
            }
            else
            {
                WidenHalfScalarSliceNoInline(source, destination, i, width);
            }
        }

        if (source.Length - i >= Vector256<float>.Count && Vector256.IsHardwareAccelerated)
        {
            i = WidenHalfVector256From(source, destination, i);
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WidenHalfVector256From(ReadOnlySpan<Half> source, Span<float> destination, int startIndex)
    {
        ReadOnlySpan<ushort> srcBits = MemoryMarshal.Cast<Half, ushort>(source);
        ref ushort srcRef = ref MemoryMarshal.GetReference(srcBits);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        Vector256<uint> signMask = Vector256.Create(0x8000u);
        Vector256<uint> magMask = Vector256.Create(0x7FFFu);
        Vector256<uint> minNormal = Vector256.Create(0x0400u);
        Vector256<uint> infNanMin = Vector256.Create(0x7C00u);
        Vector256<uint> biasAdjust = Vector256.Create(112u << 10);

        int width = Vector256<float>.Count;
        int limit = source.Length - width;
        int i = startIndex;
        for (; i <= limit; i += width)
        {
            Vector128<ushort> halfVec = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
            (Vector128<uint> lo, Vector128<uint> hi) = Vector128.Widen(halfVec);
            Vector256<uint> bits = Vector256.Create(lo, hi);
            Vector256<uint> mag = bits & magMask;
            Vector256<uint> isZero = Vector256.Equals(mag, Vector256<uint>.Zero);
            Vector256<uint> isSpecial = (Vector256.LessThan(mag, minNormal) & ~isZero) | Vector256.GreaterThanOrEqual(mag, infNanMin);

            if (Vector256.EqualsAll(isSpecial, Vector256<uint>.Zero))
            {
                Vector256<uint> sign = (bits & signMask) << 16;
                Vector256<uint> normal = sign | ((mag + biasAdjust) << 13);
                Vector256<float> result = Vector256.AsSingle(Vector256.ConditionalSelect(isZero, sign, normal));
                result.StoreUnsafe(ref dstRef, (nuint)i);
            }
            else
            {
                WidenHalfScalarSliceNoInline(source, destination, i, width);
            }
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WidenHalfSingleVector128Step(ReadOnlySpan<Half> source, Span<float> destination, int i)
    {
        ReadOnlySpan<ushort> srcBits = MemoryMarshal.Cast<Half, ushort>(source);
        ref ushort srcRef = ref MemoryMarshal.GetReference(srcBits);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        Vector64<ushort> halfVec = Vector64.LoadUnsafe(ref srcRef, (nuint)i);
        Vector128<uint> bits = Vector128.WidenLower(halfVec.ToVector128Unsafe());
        Vector128<uint> mag = bits & Vector128.Create(0x7FFFu);
        Vector128<uint> isZero = Vector128.Equals(mag, Vector128<uint>.Zero);
        Vector128<uint> isSpecial = (Vector128.LessThan(mag, Vector128.Create(0x0400u)) & ~isZero) |
                                    Vector128.GreaterThanOrEqual(mag, Vector128.Create(0x7C00u));

        if (Vector128.EqualsAll(isSpecial, Vector128<uint>.Zero))
        {
            Vector128<uint> sign = (bits & Vector128.Create(0x8000u)) << 16;
            Vector128<uint> normal = sign | ((mag + Vector128.Create(112u << 10)) << 13);
            Vector128.AsSingle(Vector128.ConditionalSelect(isZero, sign, normal)).StoreUnsafe(ref dstRef, (nuint)i);
        }
        else
        {
            WidenHalfScalarSliceNoInline(source, destination, i, Vector128<float>.Count);
        }

        return i + Vector128<float>.Count;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static int WidenHalfPortableVector128(ReadOnlySpan<Half> source, Span<float> destination)
    {
        ReadOnlySpan<ushort> srcBits = MemoryMarshal.Cast<Half, ushort>(source);
        ref ushort srcRef = ref MemoryMarshal.GetReference(srcBits);
        ref float dstRef = ref MemoryMarshal.GetReference(destination);

        Vector128<uint> signMask = Vector128.Create(0x8000u);
        Vector128<uint> magMask = Vector128.Create(0x7FFFu);
        Vector128<uint> minNormal = Vector128.Create(0x0400u);
        Vector128<uint> infNanMin = Vector128.Create(0x7C00u);
        Vector128<uint> biasAdjust = Vector128.Create(112u << 10);

        int width = Vector128<float>.Count;
        int limit = source.Length - width;
        int i = 0;
        for (; i <= limit; i += width)
        {
            Vector64<ushort> halfVec = Vector64.LoadUnsafe(ref srcRef, (nuint)i);
            Vector128<uint> bits = Vector128.WidenLower(halfVec.ToVector128Unsafe());
            Vector128<uint> mag = bits & magMask;
            Vector128<uint> isZero = Vector128.Equals(mag, Vector128<uint>.Zero);
            Vector128<uint> isSpecial = (Vector128.LessThan(mag, minNormal) & ~isZero) | Vector128.GreaterThanOrEqual(mag, infNanMin);

            if (Vector128.EqualsAll(isSpecial, Vector128<uint>.Zero))
            {
                Vector128<uint> sign = (bits & signMask) << 16;
                Vector128<uint> normal = sign | ((mag + biasAdjust) << 13);
                Vector128<float> result = Vector128.AsSingle(Vector128.ConditionalSelect(isZero, sign, normal));
                result.StoreUnsafe(ref dstRef, (nuint)i);
            }
            else
            {
                WidenHalfScalarSliceNoInline(source, destination, i, width);
            }
        }

        return i;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WidenHalfScalarSliceNoInline(ReadOnlySpan<Half> source, Span<float> destination, int startIndex, int count)
        => WidenHalfScalar(source.Slice(startIndex, count), destination.Slice(startIndex, count));

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDestinationTooShort()
        => throw new ArgumentException("Destination span must be at least as long as source span.", "destination");

    #endregion

    #region Properties

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/IsNull/*' />
    public bool IsNull => _isNull || _size == 0;

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/Null/*' />
    public static SqlVector<T>? Null => null;

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/Length/*' />
    public int Length { get; }

    /// <include file='../../../../../../doc/snippets/Microsoft.Data.SqlTypes/SqlVector.xml' path='docs/members[@name="SqlVector"]/Memory/*' />
    public ReadOnlyMemory<T> Memory { get; }

    #endregion

    #region ISqlVector Internal Properties
    byte ISqlVector.ElementType => _size == 0 ? ElementTypeOf() : _elementType;
    byte ISqlVector.ElementSize => _size == 0 ? GetTypeFieldsOrThrow().Item2 : _elementSize;
    byte[] ISqlVector.VectorPayload => IsNull ? Array.Empty<byte>() : (_tdsBytes ?? MakeTdsBytes(Memory));
    int ISqlVector.Size => _size == 0 ? TdsEnums.VECTOR_HEADER_SIZE : _size;

    Task ISqlVector.WriteTdsPayload(TdsParserStateObject stateObj)
    {
        if (IsNull)
        {
            return null!;
        }

        if (_tdsBytes is { Length: > 0 } cached)
        {
            return stateObj.WriteByteArray(cached, cached.Length, 0, canAccumulate: false);
        }

        if (BitConverter.IsLittleEndian)
        {
            Span<byte> header = stackalloc byte[TdsEnums.VECTOR_HEADER_SIZE];
            header[0] = VecHeaderMagicNo;
            header[1] = VecVersionNo;
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(VecHeaderLengthOffset), (ushort)Length);
            header[VecHeaderElementTypeOffset] = _elementType;
            header[5] = 0x00;
            header[6] = 0x00;
            header[7] = 0x00;

            Task headerTask = stateObj.WriteByteSpan(header, canAccumulate: true);
            if (headerTask != null)
            {
                byte[] fallback = MakeTdsBytes(Memory);
                return headerTask.ContinueWith(
                    static (t, s) =>
                    {
                        var args = ((TdsParserStateObject StateObj, byte[] Bytes))s!;
                        t.GetAwaiter().GetResult();
                        return args.StateObj.WriteByteArray(args.Bytes, args.Bytes.Length - TdsEnums.VECTOR_HEADER_SIZE, TdsEnums.VECTOR_HEADER_SIZE, canAccumulate: false)
                            ?? Task.CompletedTask;
                    },
                    (stateObj, fallback),
                    System.Threading.CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default).Unwrap();
            }

            ReadOnlySpan<byte> dataBytes = MemoryMarshal.AsBytes(Memory.Span);
            return dataBytes.IsEmpty ? null! : stateObj.WriteByteSpan(dataBytes, canAccumulate: false);
        }

        byte[] payload = MakeTdsBytes(Memory);
        return stateObj.WriteByteArray(payload, payload.Length, 0, canAccumulate: false);
    }

    internal static byte[] BuildTdsPayloadFromElements(T[] elements, byte elementType, byte elementSize)
    {
        int length = elements.Length;
        int size = TdsEnums.VECTOR_HEADER_SIZE + (elementSize * length);
        byte[] result = GC.AllocateUninitializedArray<byte>(size);
        result[0] = VecHeaderMagicNo;
        result[1] = VecVersionNo;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(VecHeaderLengthOffset), (ushort)length);
        result[VecHeaderElementTypeOffset] = elementType;
        result[5] = 0x00;
        result[6] = 0x00;
        result[7] = 0x00;

        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(elements.AsSpan()).CopyTo(result.AsSpan(TdsEnums.VECTOR_HEADER_SIZE));
        }
        else if (typeof(T) == typeof(float))
        {
            ReadOnlySpan<float> floatElements = MemoryMarshal.Cast<T, float>(elements.AsSpan());
            for (int i = 0, pos = TdsEnums.VECTOR_HEADER_SIZE; i < length; i++, pos += elementSize)
            {
                BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(pos), floatElements[i]);
            }
        }
        else if (typeof(T) == typeof(Half))
        {
            ReadOnlySpan<Half> halfElements = MemoryMarshal.Cast<T, Half>(elements.AsSpan());
            for (int i = 0, pos = TdsEnums.VECTOR_HEADER_SIZE; i < length; i++, pos += elementSize)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(pos), BitConverter.HalfToUInt16Bits(halfElements[i]));
            }
        }
        return result;
    }

    #endregion

    #region Helpers

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (byte, byte, int) GetTypeFieldsOrThrow()
    {
        if (typeof(T) == typeof(float))
        {
            const byte elementType = (byte)MetaType.SqlVectorElementType.Float32;
            const byte elementSize = sizeof(float);
            const int maxSize = (TdsEnums.MAXSIZE - TdsEnums.VECTOR_HEADER_SIZE) / elementSize;
            return (elementType, elementSize, maxSize);
        }

        if (typeof(T) == typeof(Half))
        {
            const byte elementType = (byte)MetaType.SqlVectorElementType.Float16;
            const byte elementSize = 2;
            const int maxSize = (TdsEnums.MAXSIZE - TdsEnums.VECTOR_HEADER_SIZE) / elementSize;
            return (elementType, elementSize, maxSize);
        }

        throw SQL.VectorTypeNotSupported(typeof(T).FullName);
    }

    private byte[] MakeTdsBytes(ReadOnlyMemory<T> values)
    {
        Debug.Assert(Length <= ushort.MaxValue);

        //Refer to TDS section 2.2.5.5.7 for vector header format
        // +------------------------+-----------------+----------------------+------------------+----------------------------+--------------+
        // | Field                  | Size (bytes)    | Example Value         | Description                                                 |
        // +------------------------+-----------------+----------------------+--------------------------------------------------------------+
        // | Layout Format          | 1               | 0xA9                  | Magic number indicating vector layout format                |
        // | Layout Version         | 1               | 0x01                  | Version of the vector format                                |
        // | Number of Dimensions   | 2               | NN                    | Number of vector elements                                   |
        // | Dimension Type         | 1               | 0x00                  | Element type indicator (e.g. 0x00 for float32)              |
        // | Reserved               | 3               | 0x00 0x00 0x00        | Reserved for future use                                     |
        // | Stream of Values       | NN * sizeof(T)  | [element bytes...]    | Raw bytes for vector elements                               |
        // +------------------------+-----------------+----------------------+--------------------------------------------------------------+

        byte[] result = GC.AllocateUninitializedArray<byte>(_size);
        ReadOnlySpan<T> valueSpan = values.Span;

        // Header Bytes
        result[0] = VecHeaderMagicNo;
        result[1] = VecVersionNo;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(VecHeaderLengthOffset), (ushort)Length);
        result[VecHeaderElementTypeOffset] = _elementType;
        result[5] = 0x00;
        result[6] = 0x00;
        result[7] = 0x00;

        // If .NET is running on a little-endian architecture, cast directly to a byte array and proceed.
        // This optimisation relies upon the base type of the vector transporting values in a format and
        // endianness which is identical to the client. This is true for all little-endian clients reading
        // float32-based vectors.
        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> valuesAsBytes = MemoryMarshal.AsBytes(valueSpan);

            valuesAsBytes.CopyTo(result.AsSpan(TdsEnums.VECTOR_HEADER_SIZE));
        }
        else
        {
            if (typeof(T) == typeof(float))
            {
                ReadOnlySpan<float> floatSpan = MemoryMarshal.Cast<T, float>(valueSpan);
                for (int i = 0, currPosition = TdsEnums.VECTOR_HEADER_SIZE; i < values.Length; i++, currPosition += _elementSize)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(result.AsSpan(currPosition), floatSpan[i]);
                }
            }
            else if (typeof(T) == typeof(Half))
            {
                ReadOnlySpan<Half> halfSpan = MemoryMarshal.Cast<T, Half>(valueSpan);
                for (int i = 0, currPosition = TdsEnums.VECTOR_HEADER_SIZE; i < values.Length; i++, currPosition += _elementSize)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(
                        result.AsSpan(currPosition),
                        BitConverter.HalfToUInt16Bits(halfSpan[i]));
                }
            }
        }

        return result;
    }

    private (int, int) GetCountsOrThrow(byte[] rawBytes)
    {
        // Validate some of the header fields.
        if (
            // Do we have enough bytes for the header?
            rawBytes.Length < TdsEnums.VECTOR_HEADER_SIZE ||
            // Do we have the expected magic number?
            rawBytes[0] != VecHeaderMagicNo ||
            // Do we support the version?
            rawBytes[1] != VecVersionNo ||
            // Do the vector types match?
            rawBytes[VecHeaderElementTypeOffset] != _elementType)
        {
            // No, so throw.
            throw ADP.InvalidVectorHeader();
        }

        // The vector length is an unsigned 16-bit integer, little-endian.
        int length = BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.AsSpan(VecHeaderLengthOffset));

        // The vector size is the number of bytes required to represent the vector in TDS.
        int size = TdsEnums.VECTOR_HEADER_SIZE + (_elementSize * length);

        // Are there exactly enough bytes for the vector elements?
        if (rawBytes.Length != size)
        {
            // No, so throw.
            throw ADP.InvalidVectorHeader();
        }

        return (length, size);
    }

    private T[] MakeArray()
    {
        if (_tdsBytes is null || _tdsBytes.Length == 0)
        {
            return Array.Empty<T>();
        }

        // Allocate array and copy bytes into it
        T[] result = GC.AllocateUninitializedArray<T>(Length);

        // See the comment in MakeTdsBytes for more information on this optimisation.
        if (BitConverter.IsLittleEndian)
        {
            Span<byte> valuesAsBytes = MemoryMarshal.AsBytes(result.AsSpan());

            _tdsBytes.AsSpan(TdsEnums.VECTOR_HEADER_SIZE).CopyTo(valuesAsBytes);
        }
        else
        {
            if (typeof(T) == typeof(float))
            {
                Span<float> floatResult = MemoryMarshal.Cast<T, float>(result.AsSpan());
                for (int i = 0, currPosition = TdsEnums.VECTOR_HEADER_SIZE; i < Length; i++, currPosition += _elementSize)
                {
                    floatResult[i] = BinaryPrimitives.ReadSingleLittleEndian(_tdsBytes.AsSpan(currPosition));
                }
            }
            else if (typeof(T) == typeof(Half))
            {
                Span<Half> halfResult = MemoryMarshal.Cast<T, Half>(result.AsSpan());
                for (int i = 0, currPosition = TdsEnums.VECTOR_HEADER_SIZE; i < Length; i++, currPosition += _elementSize)
                {
                    halfResult[i] = BitConverter.UInt16BitsToHalf(
                        BinaryPrimitives.ReadUInt16LittleEndian(_tdsBytes.AsSpan(currPosition)));
                }
            }
        }

        return result;
    }

    #endregion
}
