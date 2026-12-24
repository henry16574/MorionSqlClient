using System;
using Microsoft.SqlServer.Server;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Marks a CLR user-defined type for zero-reflection source-generated SQL Server serialization and registration in <see cref="SqlUdtRegistry"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, Inherited = false)]
    public sealed class SqlUdtAttribute : Attribute
    {
        /// <summary>
        /// Gets or sets the optional SQL Server two-part or type name associated with this UDT.
        /// </summary>
        public string? SqlName { get; set; }

        /// <summary>
        /// Gets or sets the serialization format for this UDT.
        /// </summary>
        public Format Format { get; set; } = Format.UserDefined;

        /// <summary>
        /// Gets or sets the maximum serialized byte size (0 to auto-compute for <see cref="Format.Native"/> or default to 8000 for <see cref="Format.UserDefined"/>; -1 for MAX / unlimited up to 2 GB).
        /// </summary>
        public int MaxByteSize { get; set; } = 0;

        /// <summary>
        /// Gets or sets whether the serialized representation has fixed byte length.
        /// </summary>
        public bool IsFixedLength { get; set; }

        /// <summary>
        /// Gets or sets whether the binary representation preserves sort order.
        /// </summary>
        public bool IsByteOrdered { get; set; }
    }
}
