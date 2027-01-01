using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

[Generator(LanguageNames.CSharp)]
public sealed class TypeDispatchGenerator : IIncrementalGenerator
{
    private const string MarkerAttr = "Morion.SqlClient.Internal.SqlTypeDispatchTargetAttribute";

    private readonly record struct DispatchEntry(string TypeOfExpr, string ValueExpr);

    private readonly record struct DispatchModel(
        string TargetTypeFq,
        EquatableArray<DispatchEntry> MetaTypes,
        EquatableArray<DispatchEntry> NullValues,
        bool HasMetaTable,
        bool HasMetaSudt);

    private static readonly (string TypeFq, string MetaField)[] s_metaTypeSpecs =
    {
        ("global::System.Guid", "s_metaUniqueId"),
        ("object", "s_metaVariant"),
        ("global::System.Data.SqlTypes.SqlBinary", "MetaVarBinary"),
        ("global::System.Data.SqlTypes.SqlBoolean", "s_metaBit"),
        ("global::System.Data.SqlTypes.SqlByte", "s_metaTinyInt"),
        ("global::System.Data.SqlTypes.SqlBytes", "MetaVarBinary"),
        ("global::System.Data.SqlTypes.SqlChars", "MetaNVarChar"),
        ("global::System.Data.SqlTypes.SqlDateTime", "s_metaDateTime"),
        ("global::System.Data.SqlTypes.SqlDouble", "s_metaFloat"),
        ("global::System.Data.SqlTypes.SqlGuid", "s_metaUniqueId"),
        ("global::System.Data.SqlTypes.SqlInt16", "s_metaSmallInt"),
        ("global::System.Data.SqlTypes.SqlInt32", "s_metaInt"),
        ("global::System.Data.SqlTypes.SqlInt64", "s_metaBigInt"),
        ("global::System.Data.SqlTypes.SqlMoney", "s_metaMoney"),
        ("global::System.Data.SqlTypes.SqlDecimal", "MetaDecimal"),
        ("global::System.Data.SqlTypes.SqlSingle", "s_metaReal"),
        ("global::System.Data.SqlTypes.SqlXml", "MetaXml"),
        ("global::Microsoft.Data.SqlTypes.SqlJson", "s_MetaJson"),
        ("global::Microsoft.Data.SqlTypes.SqlVector<float>", "s_MetaVector"),
        ("global::Microsoft.Data.SqlTypes.SqlVector<global::System.Half>", "s_MetaVector"),
        ("global::System.Data.DataTable", "s_metaTable"),
        ("global::System.Data.Common.DbDataReader", "s_metaTable"),
        ("global::Microsoft.Data.SqlClient.Server.SqlDataRecord", "s_metaSUDT"),
        ("global::System.Collections.Generic.IEnumerable<global::Microsoft.Data.SqlClient.Server.SqlDataRecord>", "s_metaTable"),
        ("global::System.Collections.Generic.IEnumerable<global::System.Data.Common.DbDataRecord>", "s_metaTable"),
        ("global::System.TimeSpan", "MetaTime"),
        ("global::System.DateTimeOffset", "MetaDateTimeOffset"),
        ("global::System.DateOnly", "s_metaDate"),
        ("global::System.TimeOnly", "MetaTime"),
    };

    private static readonly (string TypeFq, string NullExpr)[] s_nullValueSpecs =
    {
        ("global::System.Data.SqlTypes.SqlSingle", "global::System.Data.SqlTypes.SqlSingle.Null"),
        ("global::System.Data.SqlTypes.SqlString", "global::System.Data.SqlTypes.SqlString.Null"),
        ("global::System.Data.SqlTypes.SqlDouble", "global::System.Data.SqlTypes.SqlDouble.Null"),
        ("global::System.Data.SqlTypes.SqlBinary", "global::System.Data.SqlTypes.SqlBinary.Null"),
        ("global::System.Data.SqlTypes.SqlGuid", "global::System.Data.SqlTypes.SqlGuid.Null"),
        ("global::System.Data.SqlTypes.SqlBoolean", "global::System.Data.SqlTypes.SqlBoolean.Null"),
        ("global::System.Data.SqlTypes.SqlByte", "global::System.Data.SqlTypes.SqlByte.Null"),
        ("global::System.Data.SqlTypes.SqlInt16", "global::System.Data.SqlTypes.SqlInt16.Null"),
        ("global::System.Data.SqlTypes.SqlInt32", "global::System.Data.SqlTypes.SqlInt32.Null"),
        ("global::System.Data.SqlTypes.SqlInt64", "global::System.Data.SqlTypes.SqlInt64.Null"),
        ("global::System.Data.SqlTypes.SqlDecimal", "global::System.Data.SqlTypes.SqlDecimal.Null"),
        ("global::System.Data.SqlTypes.SqlDateTime", "global::System.Data.SqlTypes.SqlDateTime.Null"),
        ("global::System.Data.SqlTypes.SqlMoney", "global::System.Data.SqlTypes.SqlMoney.Null"),
        ("global::System.Data.SqlTypes.SqlXml", "global::System.Data.SqlTypes.SqlXml.Null"),
        ("global::Microsoft.Data.SqlTypes.SqlJson", "global::Microsoft.Data.SqlTypes.SqlJson.Null"),
        ("global::System.Data.SqlTypes.SqlBytes", "global::System.Data.SqlTypes.SqlBytes.Null"),
        ("global::System.Data.SqlTypes.SqlChars", "global::System.Data.SqlTypes.SqlChars.Null"),
        ("object", "global::System.DBNull.Value"),
        ("string", "global::System.DBNull.Value"),
        ("global::System.Data.DataTable", "global::System.DBNull.Value"),
        ("global::System.Data.Common.DbDataReader", "global::System.DBNull.Value"),
        ("global::Microsoft.Data.SqlClient.Server.SqlDataRecord", "global::System.DBNull.Value"),
        ("global::System.Collections.Generic.IEnumerable<global::Microsoft.Data.SqlClient.Server.SqlDataRecord>", "global::System.DBNull.Value"),
        ("global::System.Collections.Generic.IEnumerable<global::System.Data.Common.DbDataRecord>", "global::System.DBNull.Value"),
        ("global::System.DateTime", "global::System.DBNull.Value"),
        ("global::System.TimeSpan", "global::System.DBNull.Value"),
        ("global::System.DateTimeOffset", "global::System.DBNull.Value"),
        ("global::System.DateOnly", "global::System.DBNull.Value"),
        ("global::System.TimeOnly", "global::System.DBNull.Value"),
    };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var model = context.SyntaxProvider.ForAttributeWithMetadataName(
            MarkerAttr,
            static (_, _) => true,
            static (ctx, _) => Collect(ctx.TargetSymbol as INamedTypeSymbol));

        context.RegisterSourceOutput(model.Collect(), static (spc, models) =>
        {
            DispatchModel? chosen = null;
            foreach (DispatchModel? candidate in models)
            {
                if (candidate is not { } m) continue;
                if (chosen is not { } prev || string.CompareOrdinal(m.TargetTypeFq, prev.TargetTypeFq) < 0)
                {
                    chosen = m;
                }
            }
            if (chosen is { } selected)
            {
                Emit(spc, selected);
            }
        });
    }

    private static DispatchModel? Collect(INamedTypeSymbol? metaTypeSymbol)
    {
        if (metaTypeSymbol is null) return null;
        var fieldNames = new HashSet<string>(metaTypeSymbol.GetMembers().OfType<IFieldSymbol>().Select(f => f.Name));

        var metas = new List<DispatchEntry>();
        foreach (var (typeFq, field) in s_metaTypeSpecs)
        {
            if (fieldNames.Contains(field))
                metas.Add(new DispatchEntry(typeFq, field));
        }

        var nulls = new List<DispatchEntry>(s_nullValueSpecs.Length);
        foreach (var (typeFq, nullExpr) in s_nullValueSpecs)
        {
            nulls.Add(new DispatchEntry(typeFq, nullExpr));
        }

        return new DispatchModel(
            metaTypeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            EquatableArray<DispatchEntry>.FromList(metas),
            EquatableArray<DispatchEntry>.FromList(nulls),
            fieldNames.Contains("s_metaTable"),
            fieldNames.Contains("s_metaSUDT"));
    }

    private static void Emit(SourceProductionContext spc, DispatchModel model)
    {

        var sb = new StringBuilder(3072);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Frozen;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine();
        sb.AppendLine("namespace Microsoft.Data.SqlClient");
        sb.AppendLine("{");
        sb.AppendLine("    internal sealed partial class MetaType");
        sb.AppendLine("    {");
        sb.AppendLine("        private static readonly FrozenDictionary<RuntimeTypeHandle, MetaType> s_generatedTypeDispatch =");
        sb.AppendLine("            new Dictionary<RuntimeTypeHandle, MetaType>");
        sb.AppendLine("            {");
        foreach (DispatchEntry e in model.MetaTypes)
        {
            sb.AppendLine($"                {{ typeof({e.TypeOfExpr}).TypeHandle, {e.ValueExpr} }},");
        }
        sb.AppendLine("            }.ToFrozenDictionary();");
        sb.AppendLine();
        sb.AppendLine("        private static readonly FrozenDictionary<RuntimeTypeHandle, object> s_generatedNullSqlValues =");
        sb.AppendLine("            new Dictionary<RuntimeTypeHandle, object>");
        sb.AppendLine("            {");
        foreach (DispatchEntry e in model.NullValues)
        {
            sb.AppendLine($"                {{ typeof({e.TypeOfExpr}).TypeHandle, {e.ValueExpr} }},");
        }
        sb.AppendLine("            }.ToFrozenDictionary();");
        sb.AppendLine();
        sb.AppendLine("        private static bool TryGetDispatchMetaType(Type dataType, out MetaType metaType)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (s_generatedTypeDispatch.TryGetValue(dataType.TypeHandle, out metaType))");
        sb.AppendLine("            {");
        sb.AppendLine("                return true;");
        sb.AppendLine("            }");
        if (model.HasMetaTable)
        {
            sb.AppendLine("            if (typeof(global::System.Data.DataTable).IsAssignableFrom(dataType) ||");
            sb.AppendLine("                typeof(global::System.Data.Common.DbDataReader).IsAssignableFrom(dataType) ||");
            sb.AppendLine("                typeof(global::System.Collections.Generic.IEnumerable<global::Microsoft.Data.SqlClient.Server.SqlDataRecord>).IsAssignableFrom(dataType) ||");
            sb.AppendLine("                typeof(global::System.Collections.Generic.IEnumerable<global::System.Data.Common.DbDataRecord>).IsAssignableFrom(dataType))");
            sb.AppendLine("            {");
            sb.AppendLine("                metaType = s_metaTable;");
            sb.AppendLine("                return true;");
            sb.AppendLine("            }");
        }
        if (model.HasMetaSudt)
        {
            sb.AppendLine("            if (typeof(global::Microsoft.Data.SqlClient.Server.SqlDataRecord).IsAssignableFrom(dataType))");
            sb.AppendLine("            {");
            sb.AppendLine("                metaType = s_metaSUDT;");
            sb.AppendLine("                return true;");
            sb.AppendLine("            }");
        }
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        private static bool TryGetDispatchNullSqlValue(Type sqlType, out object nullValue) =>");
        sb.AppendLine("            s_generatedNullSqlValues.TryGetValue(sqlType.TypeHandle, out nullValue);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("MetaType.TypeDispatch.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }
}
