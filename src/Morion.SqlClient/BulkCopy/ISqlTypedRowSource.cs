// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.ComponentModel;
using System.Data;

namespace Morion.SqlClient
{
    /// <summary>
    /// Zero-boxing schema and typed getter contract implemented by
    /// <c>[SqlRowSource]</c> source-generated <c>DbDataReader</c> classes so
    /// <c>SqlBulkCopy</c> and TVP binding bypass <c>GetValue</c> boxing and <c>DataTable</c> schema allocation.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public interface ISqlTypedRowSource
    {
        int FieldCount { get; }
        string GetColumnName(int ordinal);
        SqlDbType GetColumnSqlDbType(int ordinal);
        int GetColumnMaxLength(int ordinal);
        byte GetColumnPrecision(int ordinal);
        byte GetColumnScale(int ordinal);
        bool GetColumnAllowDbNull(int ordinal);
        Type GetColumnFieldType(int ordinal);

        bool ReadRow();
        bool IsNull(int ordinal);

        bool GetBooleanDirect(int ordinal);
        byte GetByteDirect(int ordinal);
        short GetInt16Direct(int ordinal);
        int GetInt32Direct(int ordinal);
        long GetInt64Direct(int ordinal);
        float GetFloatDirect(int ordinal);
        double GetDoubleDirect(int ordinal);
        decimal GetDecimalDirect(int ordinal);
        string GetStringDirect(int ordinal);
        Guid GetGuidDirect(int ordinal);
        DateTime GetDateTimeDirect(int ordinal);
        DateTimeOffset GetDateTimeOffsetDirect(int ordinal);
        TimeSpan GetTimeSpanDirect(int ordinal);
        byte[] GetBytesDirect(int ordinal);
    }
}
