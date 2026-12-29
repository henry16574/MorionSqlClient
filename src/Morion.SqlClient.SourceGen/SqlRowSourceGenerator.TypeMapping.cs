using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Morion.SqlClient.SourceGen;

public sealed partial class SqlRowSourceGenerator
{
    private const string SqlUdtAttrName = "Morion.SqlClient.SqlUdtAttribute";
    private const string SqlUserDefinedTypeAttrName = "Microsoft.SqlServer.Server.SqlUserDefinedTypeAttribute";
    private const string SqlNullableIfaceName = "System.Data.SqlTypes.INullable";

    private static bool IsUnsupportedRowSourceMemberType(ITypeSymbol type)
    {
        if (type.IsRefLikeType || type is IPointerTypeSymbol or IFunctionPointerTypeSymbol)
        {
            return true;
        }
        if (type is IArrayTypeSymbol arr)
        {
            return IsUnsupportedRowSourceMemberType(arr.ElementType);
        }
        return false;
    }

    private static List<INamedTypeSymbol> GetHierarchyBaseToDerived(INamedTypeSymbol type)
    {
        var list = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? cur = type; cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); cur = cur.BaseType)
            list.Add(cur);
        list.Reverse();
        return list;
    }

    private static IMethodSymbol? GetEffectiveGetter(IPropertySymbol prop)
    {
        for (IPropertySymbol? cur = prop; cur is not null; cur = cur.OverriddenProperty)
            if (cur.GetMethod is not null) return cur.GetMethod;
        return null;
    }

    private static bool HasEffectiveSqlColumnIgnore(IPropertySymbol prop)
    {
        for (IPropertySymbol? cur = prop; cur is not null; cur = cur.OverriddenProperty)
            if (SourceGenHelpers.HasAttribute(cur, SqlColumnIgnoreAttr)) return true;
        return false;
    }

    private static AttributeData? FindEffectiveSqlColumnAttr(ISymbol member, IPropertySymbol? prop)
    {
        AttributeData? direct = SourceGenHelpers.FindAttribute(member, SqlColumnAttr);
        if (direct is not null || prop is null) return direct;
        for (IPropertySymbol? cur = prop.OverriddenProperty; cur is not null; cur = cur.OverriddenProperty)
        {
            AttributeData? inherited = SourceGenHelpers.FindAttribute(cur, SqlColumnAttr);
            if (inherited is not null) return inherited;
        }
        return null;
    }

    private static string GetTypeMetadataFullName(INamedTypeSymbol symbol)
    {
        string ns = SourceGenHelpers.GetUnescapedNamespace(symbol.ContainingNamespace);
        return string.IsNullOrEmpty(ns) ? symbol.Name : $"{ns}.{symbol.Name}";
    }

    private static RowNullCheckKind DetectNullCheckKind(ITypeSymbol coreType, Compilation compilation, bool isUdt)
    {
        if (coreType is not INamedTypeSymbol named)
        {
            return RowNullCheckKind.None;
        }

        bool implementsINullable = GetTypeMetadataFullName(named) == SqlNullableIfaceName;
        if (!implementsINullable)
        {
            foreach (INamedTypeSymbol iface in named.AllInterfaces)
            {
                if (GetTypeMetadataFullName(iface) == SqlNullableIfaceName)
                {
                    implementsINullable = true;
                    break;
                }
            }
        }

        if (!implementsINullable && !isUdt)
        {
            return RowNullCheckKind.None;
        }

        bool hasDirectIsNull = HasAccessibleInstanceIsNullProperty(named, compilation);
        if (hasDirectIsNull)
        {
            return RowNullCheckKind.DirectIsNullProperty;
        }

        return implementsINullable ? RowNullCheckKind.ExplicitINullable : RowNullCheckKind.None;
    }

    private static bool HasAccessibleInstanceIsNullProperty(INamedTypeSymbol typeSymbol, Compilation compilation)
    {
        for (INamedTypeSymbol? cur = typeSymbol;
             cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
             cur = cur.BaseType)
        {
            foreach (ISymbol member in cur.GetMembers("IsNull"))
            {
                if (member is IPropertySymbol { IsStatic: false, IsIndexer: false, GetMethod: { } getter } prop &&
                    prop.Type.SpecialType == SpecialType.System_Boolean &&
                    compilation.IsSymbolAccessibleWithin(prop, compilation.Assembly) &&
                    compilation.IsSymbolAccessibleWithin(getter, compilation.Assembly))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string ResolveUdtSqlTypeName(INamedTypeSymbol udtType, AttributeData attr)
    {
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key is "SqlName" or "Name" && kv.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s;
            }
        }

        return udtType.Name;
    }

    private static (string Name, string DbType, int MaxLen, byte Prec, byte Scale, string Kind, string FieldTypeFq, string? CastPrefix, RowUnwrapKind Unwrap) MapSqlType(
        ITypeSymbol type,
        string nonNullFq)
    {
        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte })
        {
            return ("varbinary", "global::System.Data.SqlDbType.VarBinary", -1, 0, 0, "bytes", nonNullFq, null, RowUnwrapKind.None);
        }

        if (type is INamedTypeSymbol enumNamed && enumNamed.TypeKind == TypeKind.Enum)
        {
            return (enumNamed.EnumUnderlyingType?.SpecialType ?? SpecialType.System_Int32) switch
            {
                SpecialType.System_Byte => ("tinyint", "global::System.Data.SqlDbType.TinyInt", 1, 0, 0, "byte", "byte", "(byte)", RowUnwrapKind.None),
                SpecialType.System_SByte => ("smallint", "global::System.Data.SqlDbType.SmallInt", 2, 0, 0, "short", "short", "(short)(sbyte)", RowUnwrapKind.None),
                SpecialType.System_Int16 => ("smallint", "global::System.Data.SqlDbType.SmallInt", 2, 0, 0, "short", "short", "(short)", RowUnwrapKind.None),
                SpecialType.System_UInt16 => ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", "int", "(int)(ushort)", RowUnwrapKind.None),
                SpecialType.System_Int32 => ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", "int", "(int)", RowUnwrapKind.None),
                SpecialType.System_UInt32 => ("bigint", "global::System.Data.SqlDbType.BigInt", 8, 0, 0, "long", "long", "(long)(uint)", RowUnwrapKind.None),
                SpecialType.System_Int64 => ("bigint", "global::System.Data.SqlDbType.BigInt", 8, 0, 0, "long", "long", "(long)", RowUnwrapKind.None),
                SpecialType.System_UInt64 => ("decimal", "global::System.Data.SqlDbType.Decimal", 17, 20, 0, "decimal", "decimal", "(decimal)(ulong)", RowUnwrapKind.None),
                _ => ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", "int", "(int)", RowUnwrapKind.None)
            };
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                return ("bit", "global::System.Data.SqlDbType.Bit", 1, 0, 0, "bool", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_Byte:
                return ("tinyint", "global::System.Data.SqlDbType.TinyInt", 1, 0, 0, "byte", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_SByte:
                return ("smallint", "global::System.Data.SqlDbType.SmallInt", 2, 0, 0, "short", "short", "(short)", RowUnwrapKind.None);
            case SpecialType.System_Int16:
                return ("smallint", "global::System.Data.SqlDbType.SmallInt", 2, 0, 0, "short", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_UInt16:
                return ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", "int", "(int)", RowUnwrapKind.None);
            case SpecialType.System_Int32:
                return ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_UInt32:
                return ("bigint", "global::System.Data.SqlDbType.BigInt", 8, 0, 0, "long", "long", "(long)", RowUnwrapKind.None);
            case SpecialType.System_Int64:
                return ("bigint", "global::System.Data.SqlDbType.BigInt", 8, 0, 0, "long", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_UInt64:
                return ("decimal", "global::System.Data.SqlDbType.Decimal", 17, 20, 0, "decimal", "decimal", "(decimal)", RowUnwrapKind.None);
            case SpecialType.System_Single:
                return ("real", "global::System.Data.SqlDbType.Real", 4, 0, 0, "float", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_Double:
                return ("float", "global::System.Data.SqlDbType.Float", 8, 0, 0, "double", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_Decimal:
                return ("decimal", "global::System.Data.SqlDbType.Decimal", 17, 28, 6, "decimal", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_Char:
                return ("nchar", "global::System.Data.SqlDbType.NChar", 1, 0, 0, "char", "string", null, RowUnwrapKind.None);
            case SpecialType.System_DateTime:
                return ("datetime2", "global::System.Data.SqlDbType.DateTime2", 8, 0, 7, "DateTime", nonNullFq, null, RowUnwrapKind.None);
            case SpecialType.System_String:
                return ("nvarchar", "global::System.Data.SqlDbType.NVarChar", -1, 0, 0, "string", nonNullFq, null, RowUnwrapKind.None);
        }

        if (type is INamedTypeSymbol named)
        {
            string fullMeta = GetTypeMetadataFullName(named.OriginalDefinition);
            switch (fullMeta)
            {
                case "System.Guid":
                    return ("uniqueidentifier", "global::System.Data.SqlDbType.UniqueIdentifier", 16, 0, 0, "Guid", nonNullFq, null, RowUnwrapKind.None);
                case "System.DateTimeOffset":
                    return ("datetimeoffset", "global::System.Data.SqlDbType.DateTimeOffset", 10, 0, 7, "DateTimeOffset", nonNullFq, null, RowUnwrapKind.None);
                case "System.DateOnly":
                    return ("date", "global::System.Data.SqlDbType.Date", 3, 0, 0, "DateOnly", nonNullFq, null, RowUnwrapKind.None);
                case "System.TimeOnly":
                    return ("time", "global::System.Data.SqlDbType.Time", 5, 0, 7, "TimeOnly", nonNullFq, null, RowUnwrapKind.None);
                case "System.TimeSpan":
                    return ("time", "global::System.Data.SqlDbType.Time", 5, 0, 7, "TimeSpan", nonNullFq, null, RowUnwrapKind.None);
                case "System.Half":
                    return ("real", "global::System.Data.SqlDbType.Real", 4, 0, 0, "float", "float", "(float)", RowUnwrapKind.None);
                case "System.Data.SqlTypes.SqlBoolean":
                    return ("bit", "global::System.Data.SqlDbType.Bit", 1, 0, 0, "bool", "bool", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlByte":
                    return ("tinyint", "global::System.Data.SqlDbType.TinyInt", 1, 0, 0, "byte", "byte", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlInt16":
                    return ("smallint", "global::System.Data.SqlDbType.SmallInt", 2, 0, 0, "short", "short", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlInt32":
                    return ("int", "global::System.Data.SqlDbType.Int", 4, 0, 0, "int", "int", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlInt64":
                    return ("bigint", "global::System.Data.SqlDbType.BigInt", 8, 0, 0, "long", "long", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlSingle":
                    return ("real", "global::System.Data.SqlDbType.Real", 4, 0, 0, "float", "float", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlDouble":
                    return ("float", "global::System.Data.SqlDbType.Float", 8, 0, 0, "double", "double", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlDecimal":
                    return ("decimal", "global::System.Data.SqlDbType.Decimal", 17, 28, 6, "decimal", "decimal", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlMoney":
                    return ("money", "global::System.Data.SqlDbType.Money", 8, 19, 4, "decimal", "decimal", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlDateTime":
                    return ("datetime", "global::System.Data.SqlDbType.DateTime", 8, 0, 0, "DateTime", "global::System.DateTime", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlGuid":
                    return ("uniqueidentifier", "global::System.Data.SqlDbType.UniqueIdentifier", 16, 0, 0, "Guid", "global::System.Guid", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlString":
                    return ("nvarchar", "global::System.Data.SqlDbType.NVarChar", -1, 0, 0, "string", "string", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlChars":
                    return ("nvarchar", "global::System.Data.SqlDbType.NVarChar", -1, 0, 0, "string", "string", null, RowUnwrapKind.SqlCharsValue);
                case "System.Data.SqlTypes.SqlBinary":
                case "System.Data.SqlTypes.SqlBytes":
                    return ("varbinary", "global::System.Data.SqlDbType.VarBinary", -1, 0, 0, "bytes", "byte[]", null, RowUnwrapKind.DotValue);
                case "System.Data.SqlTypes.SqlXml":
                    return ("xml", "global::System.Data.SqlDbType.Xml", -1, 0, 0, "xml", nonNullFq, null, RowUnwrapKind.None);
                case "Microsoft.Data.SqlTypes.SqlJson":
                    return ("json", "global::Microsoft.Data.SqlDbTypeExtensions.Json", -1, 0, 0, "json", nonNullFq, null, RowUnwrapKind.None);
                case "Microsoft.Data.SqlTypes.SqlVector":
                    if (named.TypeArguments.Length == 1)
                    {
                        ITypeSymbol vecElem = named.TypeArguments[0];
                        if (vecElem.SpecialType == SpecialType.System_Single ||
                            (vecElem is INamedTypeSymbol hn && GetTypeMetadataFullName(hn) == "System.Half"))
                        {
                            return ("vector", "global::Microsoft.Data.SqlDbTypeExtensions.Vector", -1, 0, 0, "vector", nonNullFq, null, RowUnwrapKind.None);
                        }
                    }
                    break;
            }

            AttributeData? udtAttr = SourceGenHelpers.FindAttribute(named, SqlUdtAttrName)
                ?? SourceGenHelpers.FindAttribute(named, SqlUserDefinedTypeAttrName);
            if (udtAttr is not null)
            {
                string udtSqlName = ResolveUdtSqlTypeName(named, udtAttr);
                return (udtSqlName, "global::System.Data.SqlDbType.Udt", -1, 0, 0, "udt", nonNullFq, null, RowUnwrapKind.None);
            }
        }

        return ("sql_variant", "global::System.Data.SqlDbType.Variant", 8016, 0, 0, "other", nonNullFq, null, RowUnwrapKind.None);
    }

    private static string FormatTypeOfSafeFq(ITypeSymbol type)
    {
        if (type is IDynamicTypeSymbol || type.TypeKind == TypeKind.Dynamic)
        {
            return "object";
        }
        if (type is IArrayTypeSymbol arr)
        {
            var ranks = new List<string>();
            ITypeSymbol cur = arr;
            while (cur is IArrayTypeSymbol a)
            {
                ranks.Add(a.Rank == 1 ? "[]" : "[" + new string(',', a.Rank - 1) + "]");
                cur = a.ElementType;
            }
            return FormatTypeOfSafeFq(cur) + string.Concat(ranks);
        }
        if (type is INamedTypeSymbol named)
        {
            if (named.IsTupleType && named.TupleUnderlyingType is { } underlyingTuple)
            {
                named = underlyingTuple;
            }
            string prefix;
            if (named.ContainingType is not null)
            {
                prefix = FormatTypeOfSafeFq(named.ContainingType) + ".";
            }
            else if (named.ContainingNamespace is { IsGlobalNamespace: false } ns)
            {
                prefix = "global::" + ns.ToDisplayString(SourceGenHelpers.NamespaceEscapeKeywordsFormat) + ".";
            }
            else
            {
                prefix = "global::";
            }
            string name = prefix + EscapeIdent(named.Name);
            if (named.TypeArguments.Length > 0)
            {
                var args = new string[named.TypeArguments.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    args[i] = FormatTypeOfSafeFq(named.TypeArguments[i]);
                }
                return $"{name}<{string.Join(", ", args)}>";
            }
            return name;
        }
        return type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).TrimEnd('?');
    }

    private static void EmitStringGetter(StringBuilder sb, string ind, RowSourceModel m)
    {
        const string signature = "public override string GetString(int ordinal)";
        const string fallbackExpr = "GetValue(ordinal) is global::System.Data.SqlTypes.SqlXml __sx ? __sx.Value : GetValue(ordinal) is global::Microsoft.Data.SqlTypes.SqlJson __sj ? __sj.Value : (string)GetValue(ordinal)";
        var matches = new List<(int Ordinal, ColumnInfo Col)>();
        for (int i = 0; i < m.Columns.Length; i++)
        {
            if (m.Columns[i].TypeKind is "string" or "xml" or "json" or "char")
                matches.Add((i, m.Columns[i]));
        }
        if (matches.Count == 0)
        {
            sb.AppendLine($"{ind}    {signature} => {fallbackExpr};");
            return;
        }
        sb.AppendLine($"{ind}    {signature}");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        foreach (var (ord, c) in matches)
        {
            string member = EscapeIdent(c.MemberName);
            string rawExpr = BuildNonNullCoreExpr(c, member);
            string expr = c.TypeKind is "xml" or "json"
                ? $"({rawExpr}).Value"
                : c.TypeKind == "char"
                    ? $"({rawExpr}).ToString()"
                    : BuildValueExpr(c, rawExpr, forGetValue: false);
            sb.AppendLine($"{ind}            {ord} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => {fallbackExpr}");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
    }

    private static void EmitDateTimeGetter(StringBuilder sb, string ind, RowSourceModel m)
    {
        const string signature = "public override global::System.DateTime GetDateTime(int ordinal)";
        const string fallbackExpr = "GetValue(ordinal) is global::System.DateOnly __do ? __do.ToDateTime(global::System.TimeOnly.MinValue) : (global::System.DateTime)GetValue(ordinal)";
        var matches = new List<(int Ordinal, ColumnInfo Col)>();
        for (int i = 0; i < m.Columns.Length; i++)
        {
            if (m.Columns[i].TypeKind is "DateTime" or "DateOnly")
                matches.Add((i, m.Columns[i]));
        }
        if (matches.Count == 0)
        {
            sb.AppendLine($"{ind}    {signature} => {fallbackExpr};");
            return;
        }
        sb.AppendLine($"{ind}    {signature}");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        foreach (var (ord, c) in matches)
        {
            string member = EscapeIdent(c.MemberName);
            string rawExpr = BuildNonNullCoreExpr(c, member);
            string valExpr = BuildValueExpr(c, rawExpr, forGetValue: false);
            string expr = c.TypeKind == "DateOnly" ? $"({valExpr}).ToDateTime(global::System.TimeOnly.MinValue)" : valExpr;
            sb.AppendLine($"{ind}            {ord} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => {fallbackExpr}");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
    }

    private static void EmitTimeSpanDirectGetter(StringBuilder sb, string ind, RowSourceModel m)
    {
        const string signature = "global::System.TimeSpan global::Morion.SqlClient.ISqlTypedRowSource.GetTimeSpanDirect(int ordinal)";
        const string fallbackExpr = "GetValue(ordinal) is global::System.TimeOnly __to ? __to.ToTimeSpan() : (global::System.TimeSpan)GetValue(ordinal)";
        var matches = new List<(int Ordinal, ColumnInfo Col)>();
        for (int i = 0; i < m.Columns.Length; i++)
        {
            if (m.Columns[i].TypeKind is "TimeSpan" or "TimeOnly")
                matches.Add((i, m.Columns[i]));
        }
        if (matches.Count == 0)
        {
            sb.AppendLine($"{ind}    {signature} => {fallbackExpr};");
            return;
        }
        sb.AppendLine($"{ind}    {signature}");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        foreach (var (ord, c) in matches)
        {
            string member = EscapeIdent(c.MemberName);
            string rawExpr = BuildNonNullCoreExpr(c, member);
            string expr = c.TypeKind == "TimeOnly" ? $"({rawExpr}).ToTimeSpan()" : rawExpr;
            sb.AppendLine($"{ind}            {ord} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => {fallbackExpr}");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
    }

    private static void EmitBytesDirectGetter(StringBuilder sb, string ind, RowSourceModel m)
    {
        const string signature = "byte[] global::Morion.SqlClient.ISqlTypedRowSource.GetBytesDirect(int ordinal)";
        const string fallbackExpr = "(byte[])GetValue(ordinal)";
        bool hasXml = false;
        bool hasUdt = false;
        var matches = new List<(int Ordinal, ColumnInfo Col)>();
        for (int i = 0; i < m.Columns.Length; i++)
        {
            string k = m.Columns[i].TypeKind;
            if (k is "bytes" or "xml" or "udt")
            {
                if (k == "xml") hasXml = true;
                else if (k == "udt") hasUdt = true;
                matches.Add((i, m.Columns[i]));
            }
        }
        if (matches.Count == 0)
        {
            sb.AppendLine($"{ind}    {signature} => {fallbackExpr};");
            return;
        }
        sb.AppendLine($"{ind}    {signature}");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        foreach (var (ord, c) in matches)
        {
            string member = EscapeIdent(c.MemberName);
            string rawExpr = BuildNonNullCoreExpr(c, member);
            string expr = c.TypeKind switch
            {
                "xml" => $"SerializeSqlXmlBytes({rawExpr})",
                "udt" => $"SerializeUdtBytes<{c.FieldTypeFq}>({rawExpr})",
                _ => BuildValueExpr(c, rawExpr, forGetValue: false)
            };
            sb.AppendLine($"{ind}            {ord} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => {fallbackExpr}");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");

        if (hasXml)
        {
            sb.AppendLine($"{ind}    private static byte[] SerializeSqlXmlBytes(global::System.Data.SqlTypes.SqlXml xml)");
            sb.AppendLine($"{ind}    {{");
            sb.AppendLine($"{ind}        if (xml.IsNull) throw new global::System.Data.SqlTypes.SqlNullValueException();");
            sb.AppendLine($"{ind}        using var ms = new global::System.IO.MemoryStream();");
            sb.AppendLine($"{ind}        var settings = new global::System.Xml.XmlWriterSettings {{ CloseOutput = false, ConformanceLevel = global::System.Xml.ConformanceLevel.Fragment, Encoding = global::System.Text.Encoding.Unicode, OmitXmlDeclaration = true }};");
            sb.AppendLine($"{ind}        using (var xr = xml.CreateReader())");
            sb.AppendLine($"{ind}        using (var xw = global::System.Xml.XmlWriter.Create(ms, settings))");
            sb.AppendLine($"{ind}        {{");
            sb.AppendLine($"{ind}            xr.Read();");
            sb.AppendLine($"{ind}            while (!xr.EOF) xw.WriteNode(xr, true);");
            sb.AppendLine($"{ind}            xw.Flush();");
            sb.AppendLine($"{ind}        }}");
            sb.AppendLine($"{ind}        return ms.ToArray();");
            sb.AppendLine($"{ind}    }}");
        }

        if (hasUdt)
        {
            sb.AppendLine($"{ind}    private static byte[] SerializeUdtBytes<TUdt>(TUdt value)");
            sb.AppendLine($"{ind}    {{");
            sb.AppendLine($"{ind}        if (global::Morion.SqlClient.SqlUdtRegistry.TryGetTyped<TUdt>(out var typedReg) && typedReg is not null)");
            sb.AppendLine($"{ind}        {{");
            sb.AppendLine($"{ind}            int initCap = typedReg.Untyped.MaxByteSize > 0 ? typedReg.Untyped.MaxByteSize : 64;");
            sb.AppendLine($"{ind}            var ms = global::Morion.SqlClient.SqlUdtReusableCodecs.RentWriteStream(initCap);");
            sb.AppendLine($"{ind}            try");
            sb.AppendLine($"{ind}            {{");
            sb.AppendLine($"{ind}                typedReg.SerializeToStream(ms, in value);");
            sb.AppendLine($"{ind}                return ms.ToArray();");
            sb.AppendLine($"{ind}            }}");
            sb.AppendLine($"{ind}            finally");
            sb.AppendLine($"{ind}            {{");
            sb.AppendLine($"{ind}                global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnWriteStream(ms);");
            sb.AppendLine($"{ind}            }}");
            sb.AppendLine($"{ind}        }}");
            sb.AppendLine($"{ind}        var reg = global::Morion.SqlClient.SqlUdtRegistry.GetRequired<TUdt>();");
            sb.AppendLine($"{ind}        if (reg.SerializeToBytes is not null) return reg.SerializeToBytes(value!);");
            sb.AppendLine($"{ind}        using var fallbackMs = new global::System.IO.MemoryStream();");
            sb.AppendLine($"{ind}        reg.Serialize(fallbackMs, value!);");
            sb.AppendLine($"{ind}        return fallbackMs.ToArray();");
            sb.AppendLine($"{ind}    }}");
        }
    }
}
