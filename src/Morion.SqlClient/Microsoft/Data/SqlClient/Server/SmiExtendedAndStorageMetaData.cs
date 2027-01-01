// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Morion.SqlClient;

namespace Microsoft.Data.SqlClient.Server
{

    // SmiExtendedMetaData
    //
    //  Adds server-specific type extension information to base metadata, but still portable across a specific server.
    //
    internal class SmiExtendedMetaData : SmiMetaData
    {
        private readonly string _name;           // context-dependent identifier, i.e. parameter name for parameters, column name for columns, etc.

        // three-part name for typed xml schema and for udt names
        private readonly string _typeSpecificNamePart1;
        private readonly string _typeSpecificNamePart2;
        private readonly string _typeSpecificNamePart3;

        internal SmiExtendedMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                false,
                null,
                null,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3
            )
        {
        }

        // SMI V200 ctor.
        internal SmiExtendedMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                null,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3
            )
        {
        }

        // SMI V220 ctor.
        internal SmiExtendedMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string udtAssemblyQualifiedName,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3
        )
            : base(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                udtAssemblyQualifiedName,
                isMultiValued,
                fieldMetaData,
                extendedProperties
            )
        {
            Debug.Assert(name == null || MaxNameLength >= name.Length, "Name is too long");

            _name = name;
            _typeSpecificNamePart1 = typeSpecificNamePart1;
            _typeSpecificNamePart2 = typeSpecificNamePart2;
            _typeSpecificNamePart3 = typeSpecificNamePart3;
        }

        internal string Name => _name;

        internal string TypeSpecificNamePart1 => _typeSpecificNamePart1;

        internal string TypeSpecificNamePart2 => _typeSpecificNamePart2;

        internal string TypeSpecificNamePart3 => _typeSpecificNamePart3;

        internal override string TraceString(int indent)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{2}                 Name={0}"
                + "{1}"
                + "{2}TypeSpecificNamePart1='{3}'\n\t"
                + "{2}TypeSpecificNamePart2='{4}'\n\t"
                + "{2}TypeSpecificNamePart3='{5}'\n\t",
                _name ?? "<null>",
                base.TraceString(indent),
                new string(' ', indent),
                TypeSpecificNamePart1 ?? "<null>",
                TypeSpecificNamePart2 ?? "<null>",
                TypeSpecificNamePart3 ?? "<null>"
            );
        }
    }

    // SmiParameterMetaData
    //
    //  MetaData class to send parameter definitions to server.
    //  Sealed because we don't need to derive from it yet.
    internal sealed class SmiParameterMetaData : SmiExtendedMetaData
    {
        private readonly ParameterDirection _direction;

        // SMI V200 ctor.
        internal SmiParameterMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            ParameterDirection direction
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                null,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                direction
            )
        {
        }

        // SMI V220 ctor.
        internal SmiParameterMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string udtAssemblyQualifiedName,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            ParameterDirection direction
        )
            : base(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                udtAssemblyQualifiedName,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3
            )
        {
            Debug.Assert(ParameterDirection.Input == direction
                       || ParameterDirection.Output == direction
                       || ParameterDirection.InputOutput == direction
                       || ParameterDirection.ReturnValue == direction, "Invalid direction: " + direction);
            _direction = direction;
        }

        internal ParameterDirection Direction => _direction;

        internal override string TraceString(int indent)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}"
                + "{1}            Direction={2:g}\n\t",
                base.TraceString(indent),
                new string(' ', indent),
                Direction
            );
        }
    }

    // SmiStorageMetaData
    //
    //  This class represents the addition of storage-level attributes to the hierarchy (i.e. attributes from
    //  underlying table, source variables, or whatever).
    //
    //  Most values use Null (either IsNullable == true or CLR null) to indicate "Not specified" state.  Selection
    //  of which values allow "not specified" determined by backward compatibility.
    //
    //  Maps approximately to TDS' COLMETADATA token with TABNAME and part of COLINFO thrown in.
    internal class SmiStorageMetaData : SmiExtendedMetaData
    {
        // AllowsDBNull is the only value required to be specified.
        private readonly bool _allowsDBNull;  // could the column return nulls? equivalent to TDS's IsNullable bit
        private readonly string _serverName;  // underlying column's server
        private readonly string _catalogName; // underlying column's database
        private readonly string _schemaName;  // underlying column's schema
        private readonly string _tableName;   // underlying column's table
        private readonly string _columnName;  // underlying column's name
        private readonly SqlBoolean _isKey;   // Is this one of a set of key columns that uniquely identify an underlying table?
        private readonly bool _isIdentity;    // Is this from an identity column

        internal SmiStorageMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            bool allowsDBNull,
            string serverName,
            string catalogName,
            string schemaName,
            string tableName,
            string columnName,
            SqlBoolean isKey,
            bool isIdentity
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                false,
                null,
                null,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                allowsDBNull,
                serverName,
                catalogName,
                schemaName,
                tableName,
                columnName,
                isKey,
                isIdentity
            )
        {
        }

        // SMI V200 ctor.
        internal SmiStorageMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            bool allowsDBNull,
            string serverName,
            string catalogName,
            string schemaName,
            string tableName,
            string columnName,
            SqlBoolean isKey,
            bool isIdentity
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                null,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                allowsDBNull,
                serverName,
                catalogName,
                schemaName,
                tableName,
                columnName,
                isKey,
                isIdentity,
                false
            )
        {
        }

        // SMI V220 ctor.
        internal SmiStorageMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string udtAssemblyQualifiedName,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            bool allowsDBNull,
            string serverName,
            string catalogName,
            string schemaName,
            string tableName,
            string columnName,
            SqlBoolean isKey,
            bool isIdentity,
            bool isColumnSet
        )
            : base(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                udtAssemblyQualifiedName,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3
             )
        {
            _allowsDBNull = allowsDBNull;
            _serverName = serverName;
            _catalogName = catalogName;
            _schemaName = schemaName;
            _tableName = tableName;
            _columnName = columnName;
            _isKey = isKey;
            _isIdentity = isIdentity;
        }

        internal bool AllowsDBNull => _allowsDBNull;

        internal string ServerName => _serverName;

        internal string CatalogName => _catalogName;

        internal string SchemaName => _schemaName;

        internal string TableName => _tableName;

        internal string ColumnName => _columnName;

        internal SqlBoolean IsKey => _isKey;

        internal bool IsIdentity => _isIdentity;

        internal override string TraceString(int indent)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}"
                + "{1}         AllowsDBNull={2}\n\t"
                + "{1}           ServerName='{3}'\n\t"
                + "{1}          CatalogName='{4}'\n\t"
                + "{1}           SchemaName='{5}'\n\t"
                + "{1}            TableName='{6}'\n\t"
                + "{1}           ColumnName='{7}'\n\t"
                + "{1}                IsKey={8}\n\t"
                + "{1}           IsIdentity={9}\n\t",
                base.TraceString(indent),
                new string(' ', indent),
                AllowsDBNull,
                ServerName ?? "<null>",
                CatalogName ?? "<null>",
                SchemaName ?? "<null>",
                TableName ?? "<null>",
                ColumnName ?? "<null>",
                IsKey,
                IsIdentity
            );
        }
    }

    // SmiQueryMetaData
    //
    //  Adds Query-specific attributes.
    //  Sealed since we don't need to extend it for now.
    //  Maps to full COLMETADATA + COLINFO + TABNAME tokens on TDS.
    internal sealed class SmiQueryMetaData : SmiStorageMetaData
    {
        private readonly SqlBoolean _isExpression;
        private readonly SqlBoolean _isAliased;
        private readonly SqlBoolean _isHidden;

        // SMI V200 ctor.
        internal SmiQueryMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            bool allowsDBNull,
            string serverName,
            string catalogName,
            string schemaName,
            string tableName,
            string columnName,
            SqlBoolean isKey,
            bool isIdentity,
            bool isReadOnly,
            SqlBoolean isExpression,
            SqlBoolean isAliased,
            SqlBoolean isHidden
        )
            : this(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                null,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                allowsDBNull,
                serverName,
                catalogName,
                schemaName,
                tableName,
                columnName,
                isKey,
                isIdentity,
                false,
                isReadOnly,
                isExpression,
                isAliased,
                isHidden
            )
        {
        }

        // SMI V220 ctor.
        internal SmiQueryMetaData(
            SqlDbType dbType,
            long maxLength,
            byte precision,
            byte scale,
            long localeId,
            SqlCompareOptions compareOptions,
            Type userDefinedType,
            string udtAssemblyQualifiedName,
            bool isMultiValued,
            IList<SmiExtendedMetaData> fieldMetaData,
            SmiMetaDataPropertyCollection extendedProperties,
            string name,
            string typeSpecificNamePart1,
            string typeSpecificNamePart2,
            string typeSpecificNamePart3,
            bool allowsDBNull,
            string serverName,
            string catalogName,
            string schemaName,
            string tableName,
            string columnName,
            SqlBoolean isKey,
            bool isIdentity,
            bool isColumnSet,
            bool isReadOnly,
            SqlBoolean isExpression,
            SqlBoolean isAliased,
            SqlBoolean isHidden
        )
            : base(
                dbType,
                maxLength,
                precision,
                scale,
                localeId,
                compareOptions,
                userDefinedType,
                udtAssemblyQualifiedName,
                isMultiValued,
                fieldMetaData,
                extendedProperties,
                name,
                typeSpecificNamePart1,
                typeSpecificNamePart2,
                typeSpecificNamePart3,
                allowsDBNull,
                serverName,
                catalogName,
                schemaName,
                tableName,
                columnName,
                isKey,
                isIdentity,
                isColumnSet
            )
        {
            _isExpression = isExpression;
            _isAliased = isAliased;
            _isHidden = isHidden;
        }

        internal SqlBoolean IsExpression => _isExpression;

        internal SqlBoolean IsAliased => _isAliased;

        internal SqlBoolean IsHidden => _isHidden;

        internal override string TraceString(int indent)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}"
                + "{1}           IsReadOnly={2}\n\t"
                + "{1}         IsExpression={3}\n\t"
                + "{1}            IsAliased={4}\n\t"
                + "{1}             IsHidden={5}",
                base.TraceString(indent),
                new string(' ', indent),
                AllowsDBNull,
                IsExpression,
                IsAliased,
                IsHidden
            );
        }

    }
}
