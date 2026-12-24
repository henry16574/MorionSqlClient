using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Materializes rows of type <typeparamref name="T"/> from a <see cref="SqlDataReader"/> without reflection.
    /// </summary>
    /// <typeparam name="T">The destination CLR row type.</typeparam>
    public interface ISqlRowMaterializer<T>
    {
        /// <summary>
        /// Resolves result-set column ordinals once per <see cref="SqlDataReader"/> schema.
        /// </summary>
        /// <param name="reader">The active <see cref="SqlDataReader"/> positioned on a result set.</param>
        /// <returns>An array of resolved column ordinals indexed by mapped member slot.</returns>
        int[] ResolveOrdinals(SqlDataReader reader);

        /// <summary>
        /// Reads and materializes the current row using pre-resolved column ordinals.
        /// </summary>
        /// <param name="reader">The active <see cref="SqlDataReader"/> positioned on a row.</param>
        /// <param name="ordinals">The ordinals previously resolved by <see cref="ResolveOrdinals(SqlDataReader)"/>.</param>
        /// <returns>The materialized instance of <typeparamref name="T"/>.</returns>
        T Read(SqlDataReader reader, int[] ordinals);
    }

    /// <summary>
    /// Zero-reflection registry of source-generated and custom <see cref="ISqlRowMaterializer{T}"/> implementations.
    /// Uses generic static type specialization for O(1) zero-hash, zero-allocation lookups.
    /// </summary>
    public static class SqlRowMapperRegistry
    {
        private static class Cache<T>
        {
            internal static ISqlRowMaterializer<T>? Materializer;
        }

        /// <summary>
        /// Registers a materializer instance for <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The mapped CLR type.</typeparam>
        /// <param name="materializer">The materializer to register.</param>
        public static void Register<T>(ISqlRowMaterializer<T> materializer)
        {
            ArgumentNullException.ThrowIfNull(materializer);
            Volatile.Write(ref Cache<T>.Materializer, materializer);
        }

        /// <summary>
        /// Attempts to retrieve a registered materializer for <typeparamref name="T"/>.
        /// </summary>
        /// <typeparam name="T">The mapped CLR type.</typeparam>
        /// <param name="materializer">When this method returns <see langword="true"/>, contains the registered materializer.</param>
        /// <returns><see langword="true"/> if a materializer is registered for <typeparamref name="T"/>; otherwise <see langword="false"/>.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryGet<T>([NotNullWhen(true)] out ISqlRowMaterializer<T>? materializer)
        {
            materializer = Volatile.Read(ref Cache<T>.Materializer);
            return materializer is not null;
        }

        /// <summary>
        /// Returns the registered materializer for <typeparamref name="T"/>, or throws an <see cref="InvalidOperationException"/>.
        /// </summary>
        /// <typeparam name="T">The mapped CLR type.</typeparam>
        /// <returns>The registered <see cref="ISqlRowMaterializer{T}"/>.</returns>
        public static ISqlRowMaterializer<T> GetRequired<T>()
        {
            if (TryGet<T>(out ISqlRowMaterializer<T>? materializer))
            {
                return materializer;
            }

            throw new InvalidOperationException(
                $"No zero-reflection row materializer is registered for '{typeof(T).FullName}'. " +
                $"Annotate '{typeof(T).Name}' with [SqlMap] or [SqlRowSource], or call SqlRowMapperRegistry.Register<{typeof(T).Name}>(...).");
        }
    }
}
