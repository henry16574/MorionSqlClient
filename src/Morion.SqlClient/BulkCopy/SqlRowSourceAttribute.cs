using System;
using Microsoft.Data.SqlClient;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Marks a CLR class or struct for zero-reflection source-generated <see cref="System.Data.Common.DbDataReader"/> mapping compatible with <see cref="SqlBulkCopy"/> and TVPs.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    public sealed class SqlRowSourceAttribute : Attribute
    {
        /// <summary>
        /// Gets or sets the optional default destination SQL Server table name.
        /// </summary>
        public string? TableName { get; set; }
    }

    /// <summary>
    /// Configures the SQL column name and ordinal ordering for a member on a <see cref="SqlRowSourceAttribute"/> type.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = true)]
    public sealed class SqlColumnAttribute : Attribute
    {
        /// <summary>
        /// Initializes a new instance of <see cref="SqlColumnAttribute"/>.
        /// </summary>
        public SqlColumnAttribute()
        {
        }

        /// <summary>
        /// Initializes a new instance of <see cref="SqlColumnAttribute"/> with an explicit column name.
        /// </summary>
        /// <param name="columnName">The destination SQL column name.</param>
        public SqlColumnAttribute(string columnName)
        {
            ColumnName = columnName;
        }

        /// <summary>
        /// Gets or sets the destination SQL column name. Defaults to the CLR member name.
        /// </summary>
        public string? ColumnName { get; set; }

        /// <summary>
        /// Gets or sets the explicit zero-based column order (-1 uses declaration order).
        /// </summary>
        public int Order { get; set; } = -1;
    }

    /// <summary>
    /// Excludes a public property or field from a <see cref="SqlRowSourceAttribute"/> generated data reader.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = true)]
    public sealed class SqlColumnIgnoreAttribute : Attribute
    {
    }
}
