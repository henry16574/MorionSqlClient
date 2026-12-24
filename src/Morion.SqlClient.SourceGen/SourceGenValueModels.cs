using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    internal static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    private readonly ImmutableArray<T> _array;

    internal EquatableArray(ImmutableArray<T> array)
    {
        _array = array.IsDefault ? ImmutableArray<T>.Empty : array;
    }

    internal ImmutableArray<T> AsImmutableArray()
        => _array.IsDefault ? ImmutableArray<T>.Empty : _array;

    internal int Length => _array.IsDefault ? 0 : _array.Length;

    internal bool IsEmpty => Length == 0;

    internal T this[int index] => AsImmutableArray()[index];

    public bool Equals(EquatableArray<T> other)
    {
        ImmutableArray<T> a = AsImmutableArray();
        ImmutableArray<T> b = other.AsImmutableArray();
        if (a.Length != b.Length)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;
        for (int i = 0; i < a.Length; i++)
        {
            if (!comparer.Equals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj)
        => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        ImmutableArray<T> arr = AsImmutableArray();
        unchecked
        {
            int hash = 17;
            var comparer = EqualityComparer<T>.Default;
            for (int i = 0; i < arr.Length; i++)
            {
                T item = arr[i];
                hash = (hash * 31) + (item is null ? 0 : comparer.GetHashCode(item));
            }
            return hash;
        }
    }

    public IEnumerator<T> GetEnumerator()
        => ((IEnumerable<T>)AsImmutableArray()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal static EquatableArray<T> FromList(List<T> list)
        => list.Count == 0 ? Empty : new EquatableArray<T>(list.ToImmutableArray());

    internal static EquatableArray<T> FromImmutableArray(ImmutableArray<T> array)
        => array.IsDefaultOrEmpty ? Empty : new EquatableArray<T>(array);
}

internal readonly record struct LocationInfo(string FilePath, TextSpan TextSpan, LinePositionSpan LineSpan)
{
    internal static LocationInfo FromLocation(Location location)
    {
        if (location is null || location == Location.None || location.SourceTree is null)
        {
            return default;
        }

        return new LocationInfo(
            location.SourceTree.FilePath ?? string.Empty,
            location.SourceSpan,
            location.GetLineSpan().Span);
    }

    internal Location ToLocation()
    {
        if (string.IsNullOrEmpty(FilePath))
        {
            return Location.None;
        }

        return Location.Create(FilePath, TextSpan, LineSpan);
    }
}
