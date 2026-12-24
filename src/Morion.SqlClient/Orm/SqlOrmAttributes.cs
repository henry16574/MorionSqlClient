using System;
using System.Data;

#nullable enable

namespace Morion.SqlClient
{
    /// <summary>
    /// Marks a CLR class, record, or struct for compile-time zero-reflection SQL data reader materialization.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    public sealed class SqlMapAttribute : Attribute
    {
    }

    /// <summary>
    /// Identifies the constructor to invoke when materializing a <see cref="SqlMapAttribute"/> type from a SQL result set.
    /// </summary>
    [AttributeUsage(AttributeTargets.Constructor, Inherited = false)]
    public sealed class SqlConstructorAttribute : Attribute
    {
    }

    /// <summary>
    /// Configures SQL parameter binding metadata for a property or field on a parameter object.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = true)]
    public sealed class SqlParamAttribute : Attribute
    {
        private int _dbType = -1;

        /// <summary>
        /// Initializes a new instance of <see cref="SqlParamAttribute"/>.
        /// </summary>
        public SqlParamAttribute()
        {
        }

        /// <summary>
        /// Initializes a new instance of <see cref="SqlParamAttribute"/> with an explicit SQL parameter name.
        /// </summary>
        /// <param name="name">The SQL parameter name (with or without leading <c>@</c>).</param>
        public SqlParamAttribute(string name) => Name = name;

        /// <summary>
        /// Gets or sets the SQL parameter name. Defaults to the CLR member name.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Gets or sets the explicit <see cref="SqlDbType"/> for parameter binding.
        /// </summary>
        public SqlDbType DbType
        {
            get => _dbType >= 0 ? (SqlDbType)_dbType : SqlDbType.Variant;
            set => _dbType = (int)value;
        }

        /// <summary>
        /// Gets a value indicating whether <see cref="DbType"/> has been explicitly configured.
        /// </summary>
        public bool HasDbType => _dbType >= 0;

        /// <summary>
        /// Gets or sets the maximum size in characters or bytes for variable-length parameters (<c>-1</c> uses default sizing).
        /// </summary>
        public int Size { get; set; } = -1;

        /// <summary>
        /// Gets or sets the maximum number of digits used to represent numeric values.
        /// </summary>
        public byte Precision { get; set; }

        /// <summary>
        /// Gets or sets the number of decimal places to which numeric values are resolved.
        /// </summary>
        public byte Scale { get; set; }

        /// <summary>
        /// Gets or sets the parameter direction. Defaults to <see cref="ParameterDirection.Input"/>.
        /// </summary>
        public ParameterDirection Direction { get; set; } = ParameterDirection.Input;

        /// <summary>
        /// Gets or sets the SQL Server type name for structured TVP or UDT parameters.
        /// </summary>
        public string? TypeName { get; set; }
    }

    /// <summary>
    /// Enables or disables compile-time Micro-ORM interceptor generation for the annotated scope.
    /// </summary>
    [AttributeUsage(
        AttributeTargets.Assembly | AttributeTargets.Module | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method,
        Inherited = false)]
    public sealed class MorionSqlAotAttribute : Attribute
    {
        /// <summary>
        /// Initializes a new instance of <see cref="MorionSqlAotAttribute"/>.
        /// </summary>
        /// <param name="enabled"><see langword="true"/> to enable source-generated interception; <see langword="false"/> to opt out.</param>
        public MorionSqlAotAttribute(bool enabled = true) => Enabled = enabled;

        /// <summary>
        /// Gets a value indicating whether source-generated Micro-ORM interception is enabled.
        /// </summary>
        public bool Enabled { get; }
    }
}
