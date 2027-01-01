using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen.Orm;

internal static class OrmMaterializerEmitter
{
    private const string AggressiveInliningAttr = "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]";

    private static SortedDictionary<string, ResultScalarModel> CollectEnumScalars(
        IEnumerable<ResultTypeModel> models,
        IEnumerable<(ParamTypeModel Model, int Index)>? paramModels,
        out HashSet<string> resultEnumFqs)
    {
        var scalars = new SortedDictionary<string, ResultScalarModel>(StringComparer.Ordinal);
        resultEnumFqs = new HashSet<string>(StringComparer.Ordinal);
        foreach (ResultTypeModel m in models)
        {
            if (m.Scalar is { Kind: ScalarKind.Enum } sc) { scalars[sc.NonNullTypeFq] = sc; resultEnumFqs.Add(sc.NonNullTypeFq); }
            foreach (ResultMemberModel t in m.TupleElements)
                if (t.Scalar.Kind == ScalarKind.Enum) { scalars[t.Scalar.NonNullTypeFq] = t.Scalar; resultEnumFqs.Add(t.Scalar.NonNullTypeFq); }
            foreach (CtorParamModel c in m.CtorParams)
                if (c.Scalar.Kind == ScalarKind.Enum) { scalars[c.Scalar.NonNullTypeFq] = c.Scalar; resultEnumFqs.Add(c.Scalar.NonNullTypeFq); }
            foreach (ResultMemberModel r in m.InitAndRequiredMembers)
                if (r.Scalar.Kind == ScalarKind.Enum) { scalars[r.Scalar.NonNullTypeFq] = r.Scalar; resultEnumFqs.Add(r.Scalar.NonNullTypeFq); }
            foreach (ResultMemberModel s in m.SettableMembers)
                if (s.Scalar.Kind == ScalarKind.Enum) { scalars[s.Scalar.NonNullTypeFq] = s.Scalar; resultEnumFqs.Add(s.Scalar.NonNullTypeFq); }
        }
        if (paramModels is not null)
        {
            foreach (var (pm, _) in paramModels)
            {
                foreach (ParamMemberModel member in pm.Members)
                {
                    if (member.CanReadBack && member.EnumScalar is { Kind: ScalarKind.Enum } psc && !scalars.ContainsKey(psc.NonNullTypeFq))
                        scalars[psc.NonNullTypeFq] = psc;
                }
            }
        }
        return scalars;
    }

    internal static Dictionary<string, string> CollectEnumHelpers(
        IEnumerable<ResultTypeModel> models,
        IEnumerable<(ParamTypeModel Model, int Index)>? paramModels = null)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        int idx = 0;
        foreach (string fq in CollectEnumScalars(models, paramModels, out _).Keys)
            map[fq] = $"ReadEnum_E{idx++}";
        return map;
    }

    internal static SortedSet<string> CollectUdtTypes(
        IEnumerable<ResultTypeModel> models,
        IEnumerable<(ParamTypeModel Model, int Index)>? paramModels = null)
    {
        var udts = new SortedSet<string>(StringComparer.Ordinal);
        foreach (ResultTypeModel m in models)
        {
            if (m.Scalar is { Kind: ScalarKind.SqlUdt } sc) udts.Add(sc.NonNullTypeFq);
            foreach (ResultMemberModel t in m.TupleElements)
                if (t.Scalar.Kind == ScalarKind.SqlUdt) udts.Add(t.Scalar.NonNullTypeFq);
            foreach (CtorParamModel c in m.CtorParams)
                if (!c.IsIgnored && c.Scalar.Kind == ScalarKind.SqlUdt) udts.Add(c.Scalar.NonNullTypeFq);
            foreach (ResultMemberModel r in m.InitAndRequiredMembers)
                if (r.Scalar.Kind == ScalarKind.SqlUdt) udts.Add(r.Scalar.NonNullTypeFq);
            foreach (ResultMemberModel s in m.SettableMembers)
                if (s.Scalar.Kind == ScalarKind.SqlUdt) udts.Add(s.Scalar.NonNullTypeFq);
        }
        if (paramModels is not null)
        {
            foreach (var (pm, _) in paramModels)
            {
                foreach (ParamMemberModel member in pm.Members)
                {
                    if (member.Kind == ParamPropertyKind.Udt || member.ScalarKind == ScalarKind.SqlUdt)
                        udts.Add(member.NonNullTypeFq);
                }
            }
        }
        return udts;
    }

    internal static void EmitUdtModuleInitializer(StringBuilder sb, string indent, SortedSet<string> udtTypeFqs)
    {
        if (udtTypeFqs.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine($"{indent}[global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine($"{indent}internal static void EnsureUdtModulesInitialized()");
        sb.AppendLine($"{indent}{{");
        foreach (string udtFq in udtTypeFqs)
        {
            sb.AppendLine($"{indent}    global::System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof({udtFq}).Module.ModuleHandle);");
        }
        sb.AppendLine($"{indent}}}");
    }

    internal static void EmitMappersFile(
        SourceProductionContext spc,
        ImmutableArray<MapperRegistrationModel?> sqlMaps,
        ImmutableArray<MapperRegistrationModel?> sqlRowSources)
    {
        var byKey = new SortedDictionary<string, ResultTypeModel>(StringComparer.Ordinal);
        foreach (MapperRegistrationModel? candidate in sqlMaps)
        {
            if (candidate is not { } m) continue;
            if (m.Diagnostic is { } diag) { OrmDiagnostics.Report(spc, diag); continue; }
            if (m.ResultType is { } rt) byKey[rt.DedupKey] = rt;
        }
        foreach (MapperRegistrationModel? m in sqlRowSources)
        {
            if (m?.ResultType is { } rt && !byKey.ContainsKey(rt.DedupKey))
                byKey[rt.DedupKey] = rt;
        }
        if (byKey.Count == 0) return;

        var models = new List<ResultTypeModel>(byKey.Values);
        Dictionary<string, string> enumHelpers = CollectEnumHelpers(models);
        SortedSet<string> udtTypeFqs = CollectUdtTypes(models);

        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine();
        sb.AppendLine("namespace Morion.SqlClient.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    internal static class __MorionSqlClientOrmMappers");
        sb.AppendLine("    {");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        internal static void RegisterAll()");
        sb.AppendLine("        {");
        for (int i = 0; i < models.Count; i++)
            sb.AppendLine($"            global::Morion.SqlClient.SqlRowMapperRegistry.Register<{models[i].TypeDisplayFq}>(new __Mapper_{i}());");
        sb.AppendLine("        }");
        EmitUdtModuleInitializer(sb, "        ", udtTypeFqs);
        EmitEnumReaderHelpers(sb, "        ", models, enumHelpers, null);
        for (int i = 0; i < models.Count; i++)
            EmitRegistryMapperClass(sb, models[i], i, enumHelpers);
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("Morion.SqlClient.Orm.Mappers.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    internal static void EmitEnumReaderHelpers(
        StringBuilder sb, string indent, IEnumerable<ResultTypeModel> models,
        Dictionary<string, string> enumHelperNames, HashSet<string>? scalarConverterEnumFqs,
        IEnumerable<(ParamTypeModel Model, int Index)>? paramModels = null)
    {
        SortedDictionary<string, ResultScalarModel> scalars = CollectEnumScalars(models, paramModels, out HashSet<string> resultEnumFqs);
        OrmMaterializerFastEmitter.EmitEnumReaderHelpers(sb, indent, scalars, enumHelperNames, scalarConverterEnumFqs, resultEnumFqs);
    }

    internal static void EmitInterceptorMaterializer(
        StringBuilder sb, ResultTypeModel model, int idx, Dictionary<string, string> enumHelperNames)
    {
        if (model.Kind == ResultShapeKind.Scalar)
        {
            int tempIdx = 0;
            sb.AppendLine();
            sb.AppendLine($"        {AggressiveInliningAttr}");
            sb.AppendLine($"        private static {model.TypeDisplayFq} Read_R{idx}(in global::Morion.SqlClient.SqlOrmRowAccessor __orm_acc)");
            sb.AppendLine($"            => {OrmMaterializerFastEmitter.BuildNullableSafeReadExpr(model.Scalar!.Value, "__orm_acc", "0", null, false, enumHelperNames, ref tempIdx)};");
            return;
        }
        if (model.Kind == ResultShapeKind.Tuple)
        {
            int tempIdx = 0;
            sb.AppendLine();
            sb.AppendLine($"        {AggressiveInliningAttr}");
            sb.AppendLine($"        private static {model.TypeDisplayFq} Read_R{idx}(in global::Morion.SqlClient.SqlOrmRowAccessor __orm_acc)");
            sb.Append("            => (");
            for (int i = 0; i < model.TupleElements.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(OrmMaterializerFastEmitter.BuildNullableSafeReadExpr(model.TupleElements[i].Scalar, "__orm_acc", i.ToString(System.Globalization.CultureInfo.InvariantCulture), null, false, enumHelperNames, ref tempIdx));
            }
            sb.AppendLine(");");
            return;
        }

        List<string> cols = CollectDistinctColumns(model, out Dictionary<string, int> colToSlot);
        OrmMaterializerFastEmitter.EmitInterceptorOrdinalsAndResolver(sb, idx, cols);
        sb.AppendLine();
        sb.AppendLine($"        {AggressiveInliningAttr}");
        sb.AppendLine($"        private static {model.TypeDisplayFq} Read_R{idx}(in global::Morion.SqlClient.SqlOrmRowAccessor __orm_acc, in Ordinals_R{idx} o)");
        sb.AppendLine("        {");
        OrmMaterializerFastEmitter.EmitObjectConstructionBody(sb, "            ", model, colToSlot, i => $"o._o{i}", enumHelperNames);
        sb.AppendLine("        }");
    }

    private static void EmitRegistryMapperClass(
        StringBuilder sb, ResultTypeModel model, int idx, Dictionary<string, string> enumHelperNames)
    {
        sb.AppendLine();
        sb.AppendLine($"        private sealed class __Mapper_{idx} : global::Morion.SqlClient.ISqlRowMaterializer<{model.TypeDisplayFq}>");
        sb.AppendLine("        {");
        if (model.Kind != ResultShapeKind.Object)
        {
            int tempIdx = 0;
            sb.AppendLine("            public int[] ResolveOrdinals(global::Microsoft.Data.SqlClient.SqlDataReader reader) => global::System.Array.Empty<int>();");
            sb.AppendLine($"            public {model.TypeDisplayFq} Read(global::Microsoft.Data.SqlClient.SqlDataReader reader, int[] ordinals)");
            sb.AppendLine("            {");
            sb.AppendLine("                var __orm_acc = new global::Morion.SqlClient.SqlOrmRowAccessor(reader);");
            if (model.Kind == ResultShapeKind.Scalar)
                sb.AppendLine($"                return {OrmMaterializerFastEmitter.BuildNullableSafeReadExpr(model.Scalar!.Value, "__orm_acc", "0", null, false, enumHelperNames, ref tempIdx)};");
            else
            {
                sb.Append("                return (");
                for (int i = 0; i < model.TupleElements.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(OrmMaterializerFastEmitter.BuildNullableSafeReadExpr(model.TupleElements[i].Scalar, "__orm_acc", i.ToString(System.Globalization.CultureInfo.InvariantCulture), null, false, enumHelperNames, ref tempIdx));
                }
                sb.AppendLine(");");
            }
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            return;
        }

        List<string> cols = CollectDistinctColumns(model, out Dictionary<string, int> colToSlot);
        sb.AppendLine("            private sealed class CachedOrd { public readonly object Token; public readonly int[] Ordinals; public CachedOrd(object t, int[] o) { Token = t; Ordinals = o; } }");
        sb.AppendLine("            private CachedOrd? _cachedOrd;");
        sb.AppendLine("            public int[] ResolveOrdinals(global::Microsoft.Data.SqlClient.SqlDataReader reader)");
        sb.AppendLine("            {");
        if (cols.Count == 0) sb.AppendLine("                return global::System.Array.Empty<int>();");
        else
        {
            sb.AppendLine("                var accessor = new global::Morion.SqlClient.SqlOrmRowAccessor(reader);");
            sb.AppendLine("                object? tok = accessor.ImmutableSchemaToken;");
            sb.AppendLine("                if (tok is not null)");
            sb.AppendLine("                {");
            sb.AppendLine("                    CachedOrd? cached = global::System.Threading.Volatile.Read(ref _cachedOrd);");
            sb.AppendLine("                    if (cached is not null && object.ReferenceEquals(cached.Token, tok)) return cached.Ordinals;");
            sb.AppendLine("                }");
            sb.Append("                int[] o = new int[] { ");
            for (int i = 0; i < cols.Count; i++) { if (i > 0) sb.Append(", "); sb.Append("-1"); }
            sb.AppendLine(" };");
            OrmMaterializerFastEmitter.EmitOrdinalExactAndSwitch(sb, "                ", cols, i => $"o[{i}]");
            sb.AppendLine("                if (tok is not null) global::System.Threading.Volatile.Write(ref _cachedOrd, new CachedOrd(tok, o));");
            sb.AppendLine("                return o;");
        }
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine($"            public {model.TypeDisplayFq} Read(global::Microsoft.Data.SqlClient.SqlDataReader reader, int[] ordinals)");
        sb.AppendLine("            {");
        sb.AppendLine("                var __orm_acc = new global::Morion.SqlClient.SqlOrmRowAccessor(reader);");
        OrmMaterializerFastEmitter.EmitObjectConstructionBody(sb, "                ", model, colToSlot, i => $"ordinals[{i}]", enumHelperNames);
        sb.AppendLine("            }");
        sb.AppendLine("        }");
    }

    private static List<string> CollectDistinctColumns(ResultTypeModel model, out Dictionary<string, int> colToSlot)
    {
        var cols = new List<string>();
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        void AddCol(string colName) { if (!map.ContainsKey(colName)) { map[colName] = cols.Count; cols.Add(colName); } }
        foreach (CtorParamModel c in model.CtorParams) if (!c.IsIgnored) AddCol(c.ColumnName);
        foreach (ResultMemberModel r in model.InitAndRequiredMembers) AddCol(r.ColumnName);
        foreach (ResultMemberModel s in model.SettableMembers) AddCol(s.ColumnName);
        colToSlot = map;
        return cols;
    }

    internal static void EmitSyncQueryBody(
        StringBuilder sb, string ind, CallSiteModel cs, int resIdx, string? readBackStmt)
    {
        ResultTypeModel rt = cs.ResultType!.Value;
        bool isObj = rt.Kind == ResultShapeKind.Object;
        string readRow = isObj ? $"Read_R{resIdx}(in __orm_acc, in __orm_ord)" : $"Read_R{resIdx}(in __orm_acc)";
        bool singleRow = cs.Kind is CallKind.QueryFirst or CallKind.QueryFirstOrDefault;
        string execReader = singleRow
            ? "__orm_cmd.ExecuteReader(global::System.Data.CommandBehavior.SingleRow)"
            : (cs.Kind is CallKind.QueryIntoSpan or CallKind.QueryIntoList
                ? "__orm_cmd.ExecuteReader(global::System.Data.CommandBehavior.SingleResult)"
                : "__orm_cmd.ExecuteReader()");
        bool isList = cs.Kind is CallKind.Query or CallKind.GridRead;
        bool isIntoSpan = cs.Kind == CallKind.QueryIntoSpan;
        bool isIntoList = cs.Kind == CallKind.QueryIntoList;
        string? destVar = (isIntoSpan || isIntoList)
            ? (OrmAsyncEmitter.FindParam(cs.SignatureParams, "destination", isIntoSpan ? "Span" : "List") ?? "destination")
            : null;

        if (isList) sb.AppendLine($"{ind}var __orm_list = new global::System.Collections.Generic.List<{cs.ElementTypeDisplay ?? rt.TypeDisplayFq}>();");
        else if (isIntoSpan || isIntoList) sb.AppendLine($"{ind}int __orm_written = 0;");
        else sb.AppendLine($"{ind}{cs.InnerReturnTypeDisplay ?? rt.TypeDisplayFq} __orm_result;");

        string bodyInd = cs.IsGridReader ? ind : ind + "    ";
        if (!cs.IsGridReader) { sb.AppendLine($"{ind}using (var __orm_reader = {execReader})"); sb.AppendLine($"{ind}{{"); }

        sb.AppendLine($"{bodyInd}if (__orm_reader.Read())");
        sb.AppendLine($"{bodyInd}{{");
        sb.AppendLine($"{bodyInd}    var __orm_acc = new global::Morion.SqlClient.SqlOrmRowAccessor(__orm_reader);");
        if (isObj) sb.AppendLine($"{bodyInd}    var __orm_ord = ResolveOrdinals_R{resIdx}(in __orm_acc);");

        if (isList)
        {
            sb.AppendLine($"{bodyInd}    do {{ __orm_list.Add({readRow}); }} while (__orm_reader.Read());");
            sb.AppendLine($"{bodyInd}}}");
        }
        else if (isIntoSpan)
        {
            sb.AppendLine($"{bodyInd}    do");
            sb.AppendLine($"{bodyInd}    {{");
            sb.AppendLine($"{bodyInd}        if ((uint)__orm_written >= (uint){destVar}.Length) global::Morion.SqlClient.SqlOrmRuntime.ThrowDestinationTooShort(nameof({destVar}));");
            sb.AppendLine($"{bodyInd}        {destVar}[__orm_written] = {readRow};");
            sb.AppendLine($"{bodyInd}        __orm_written = checked(__orm_written + 1);");
            sb.AppendLine($"{bodyInd}    }} while (__orm_reader.Read());");
            sb.AppendLine($"{bodyInd}}}");
        }
        else if (isIntoList)
        {
            sb.AppendLine($"{bodyInd}    do {{ {destVar}.Add({readRow}); __orm_written = checked(__orm_written + 1); }} while (__orm_reader.Read());");
            sb.AppendLine($"{bodyInd}}}");
        }
        else
        {
            bool throwEmpty = cs.Kind is CallKind.QueryFirst or CallKind.QuerySingle or CallKind.GridReadFirst or CallKind.GridReadSingle;
            bool checkMulti = cs.Kind is CallKind.QuerySingle or CallKind.QuerySingleOrDefault or CallKind.GridReadSingle or CallKind.GridReadSingleOrDefault;
            sb.AppendLine($"{bodyInd}    __orm_result = {readRow};");
            if (checkMulti) sb.AppendLine($"{bodyInd}    if (__orm_reader.Read()) throw new global::System.InvalidOperationException(\"Sequence contains more than one element.\");");
            sb.AppendLine($"{bodyInd}}}");
            sb.AppendLine(throwEmpty
                ? $"{bodyInd}else throw new global::System.InvalidOperationException(\"Sequence contains no elements.\");"
                : $"{bodyInd}else __orm_result = default{(cs.ReturnDefaultNeedsBang ? "!" : "")};");
        }

        if (!cs.IsGridReader) sb.AppendLine($"{ind}}}");
        if (!string.IsNullOrEmpty(readBackStmt)) sb.AppendLine($"{ind}{readBackStmt}");
        sb.AppendLine(isList ? $"{ind}return __orm_list;" : (isIntoSpan || isIntoList ? $"{ind}return __orm_written;" : $"{ind}return __orm_result;"));
    }
}
