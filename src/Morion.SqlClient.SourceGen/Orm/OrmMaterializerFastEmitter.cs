using System;
using System.Collections.Generic;
using System.Text;

namespace Morion.SqlClient.SourceGen.Orm;

internal static class OrmMaterializerFastEmitter
{
    private const string AggressiveInliningAttr = "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]";

    internal static void EmitEnumReaderHelpers(
        StringBuilder sb, string indent, SortedDictionary<string, ResultScalarModel> enumScalars,
        Dictionary<string, string> enumHelperNames, HashSet<string>? scalarConverterEnumFqs,
        HashSet<string>? resultEnumFqs = null)
    {
        foreach (KeyValuePair<string, ResultScalarModel> kv in enumScalars)
        {
            ResultScalarModel e = kv.Value;
            string helperName = enumHelperNames[kv.Key];
            bool isUlong = e.EnumUnderlyingFq == "ulong";
            string underType = isUlong ? "ulong" : "long";
            string numParse = isUlong
                ? "global::System.UInt64.TryParse(__tok, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out part)"
                : "global::System.Int64.TryParse(__tok, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out part)";

            sb.AppendLine();
            sb.AppendLine($"{indent}{AggressiveInliningAttr}");
            sb.AppendLine($"{indent}private static bool TryParseToken_{helperName}(global::System.ReadOnlySpan<char> __tok, out {underType} part)");
            sb.AppendLine($"{indent}{{");
            EmitEnumStringSwitchToNumeric(sb, indent + "    ", e, underType, "__tok");
            sb.AppendLine($"{indent}    return {numParse};");
            sb.AppendLine($"{indent}}}");

            sb.AppendLine();
            sb.AppendLine($"{indent}private static bool TryParseFlags_{helperName}(global::System.ReadOnlySpan<char> __ts, out {underType} combined)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    combined = 0;");
            sb.AppendLine($"{indent}    if (global::System.MemoryExtensions.IndexOf(__ts, ',') < 0) return false;");
            sb.AppendLine($"{indent}    while (true)");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}        int comma = global::System.MemoryExtensions.IndexOf(__ts, ',');");
            sb.AppendLine($"{indent}        global::System.ReadOnlySpan<char> partSpan = global::System.MemoryExtensions.Trim(comma >= 0 ? __ts.Slice(0, comma) : __ts);");
            sb.AppendLine($"{indent}        if (partSpan.IsEmpty || !TryParseToken_{helperName}(partSpan, out {underType} partVal)) return false;");
            sb.AppendLine($"{indent}        combined |= partVal;");
            sb.AppendLine($"{indent}        if (comma < 0) return true;");
            sb.AppendLine($"{indent}        __ts = __ts.Slice(comma + 1);");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}}}");

            if (resultEnumFqs is null || resultEnumFqs.Contains(e.NonNullTypeFq))
            {
                sb.AppendLine();
                sb.AppendLine($"{indent}{AggressiveInliningAttr}");
                sb.AppendLine($"{indent}private static bool Try{helperName}(in global::Morion.SqlClient.SqlOrmRowAccessor accessor, int ord, out {e.NonNullTypeFq} value)");
                sb.AppendLine($"{indent}{{");
                sb.AppendLine(isUlong
                    ? $"{indent}    if (!accessor.TryGetEnumValueUInt64(ord, out string? __s, out ulong __ul, out bool __isStr)) {{ value = default; return false; }}"
                    : $"{indent}    if (!accessor.TryGetEnumValue(ord, out string? __s, out long __l, out bool __isStr)) {{ value = default; return false; }}");
                sb.AppendLine($"{indent}    if (__isStr)");
                sb.AppendLine($"{indent}    {{");
                sb.AppendLine($"{indent}        if (__s is not null)");
                sb.AppendLine($"{indent}        {{");
                sb.AppendLine($"{indent}            global::System.ReadOnlySpan<char> __ts = global::System.MemoryExtensions.Trim(global::System.MemoryExtensions.AsSpan(__s));");
                sb.AppendLine($"{indent}            if (TryParseToken_{helperName}(__ts, out {underType} __single)) {{ value = unchecked(({e.NonNullTypeFq})__single); return true; }}");
                sb.AppendLine($"{indent}            if (TryParseFlags_{helperName}(__ts, out {underType} __flags)) {{ value = unchecked(({e.NonNullTypeFq})__flags); return true; }}");
                sb.AppendLine($"{indent}        }}");
                sb.AppendLine($"{indent}        throw new global::System.ArgumentException($\"Cannot convert string value '{{__s}}' to enum '{e.NonNullTypeFq}'.\");");
                sb.AppendLine($"{indent}    }}");
                sb.AppendLine(isUlong
                    ? $"{indent}    value = unchecked(({e.NonNullTypeFq})__ul); return true;"
                    : $"{indent}    value = unchecked(({e.NonNullTypeFq})__l); return true;");
                sb.AppendLine($"{indent}}}");
            }

            if (scalarConverterEnumFqs is not null && scalarConverterEnumFqs.Contains(e.NonNullTypeFq))
            {
                sb.AppendLine();
                sb.AppendLine($"{indent}private static {e.NonNullTypeFq} ConvertScalar_{helperName}(object? raw)");
                sb.AppendLine($"{indent}{{");
                sb.AppendLine($"{indent}    if (raw is {e.NonNullTypeFq} __ev) return __ev;");
                sb.AppendLine($"{indent}    if (raw is string __s)");
                sb.AppendLine($"{indent}    {{");
                sb.AppendLine($"{indent}        global::System.ReadOnlySpan<char> __ts = global::System.MemoryExtensions.Trim(global::System.MemoryExtensions.AsSpan(__s));");
                sb.AppendLine($"{indent}        if (TryParseToken_{helperName}(__ts, out {underType} __single)) return unchecked(({e.NonNullTypeFq})__single);");
                sb.AppendLine($"{indent}        if (TryParseFlags_{helperName}(__ts, out {underType} __flags)) return unchecked(({e.NonNullTypeFq})__flags);");
                sb.AppendLine($"{indent}        throw new global::System.ArgumentException($\"Cannot convert string value '{{__s}}' to enum '{e.NonNullTypeFq}'.\");");
                sb.AppendLine($"{indent}    }}");
                if (isUlong)
                {
                    sb.AppendLine($"{indent}    return raw switch");
                    sb.AppendLine($"{indent}    {{");
                    sb.AppendLine($"{indent}        ulong __u64 => unchecked(({e.NonNullTypeFq})__u64),");
                    sb.AppendLine($"{indent}        long __i64 => unchecked(({e.NonNullTypeFq})(ulong)__i64),");
                    sb.AppendLine($"{indent}        uint __u32 => unchecked(({e.NonNullTypeFq})(ulong)__u32),");
                    sb.AppendLine($"{indent}        int __i32 => unchecked(({e.NonNullTypeFq})(ulong)__i32),");
                    sb.AppendLine($"{indent}        ushort __u16 => unchecked(({e.NonNullTypeFq})(ulong)__u16),");
                    sb.AppendLine($"{indent}        short __i16 => unchecked(({e.NonNullTypeFq})(ulong)__i16),");
                    sb.AppendLine($"{indent}        byte __u8 => unchecked(({e.NonNullTypeFq})(ulong)__u8),");
                    sb.AppendLine($"{indent}        sbyte __i8 => unchecked(({e.NonNullTypeFq})(ulong)__i8),");
                    sb.AppendLine($"{indent}        decimal __dec => __dec < 0m ? unchecked(({e.NonNullTypeFq})(ulong)(long)__dec) : unchecked(({e.NonNullTypeFq})(ulong)__dec),");
                    sb.AppendLine($"{indent}        bool __b => unchecked(({e.NonNullTypeFq})(__b ? 1UL : 0UL)),");
                    sb.AppendLine($"{indent}        _ => unchecked(({e.NonNullTypeFq})global::System.Convert.ToUInt64(raw, global::System.Globalization.CultureInfo.InvariantCulture))");
                    sb.AppendLine($"{indent}    }};");
                }
                else
                {
                    sb.AppendLine($"{indent}    return raw switch");
                    sb.AppendLine($"{indent}    {{");
                    sb.AppendLine($"{indent}        int __i32 => unchecked(({e.NonNullTypeFq})__i32),");
                    sb.AppendLine($"{indent}        long __i64 => unchecked(({e.NonNullTypeFq})__i64),");
                    sb.AppendLine($"{indent}        short __i16 => unchecked(({e.NonNullTypeFq})__i16),");
                    sb.AppendLine($"{indent}        byte __u8 => unchecked(({e.NonNullTypeFq})__u8),");
                    sb.AppendLine($"{indent}        sbyte __i8 => unchecked(({e.NonNullTypeFq})__i8),");
                    sb.AppendLine($"{indent}        uint __u32 => unchecked(({e.NonNullTypeFq})__u32),");
                    sb.AppendLine($"{indent}        ushort __u16 => unchecked(({e.NonNullTypeFq})__u16),");
                    sb.AppendLine($"{indent}        ulong __u64 => unchecked(({e.NonNullTypeFq})__u64),");
                    sb.AppendLine($"{indent}        decimal __dec => __dec > long.MaxValue ? unchecked(({e.NonNullTypeFq})(ulong)__dec) : unchecked(({e.NonNullTypeFq})(long)__dec),");
                    sb.AppendLine($"{indent}        bool __b => unchecked(({e.NonNullTypeFq})(__b ? 1 : 0)),");
                    sb.AppendLine($"{indent}        _ => unchecked(({e.NonNullTypeFq})global::System.Convert.ToInt64(raw, global::System.Globalization.CultureInfo.InvariantCulture))");
                    sb.AppendLine($"{indent}    }};");
                }
                sb.AppendLine($"{indent}}}");
            }
        }
    }

    private static void EmitEnumStringSwitchToNumeric(StringBuilder sb, string ind, ResultScalarModel e, string underType, string varName)
    {
        if (e.EnumMemberNames.Length == 0) return;
        var byLen = new SortedDictionary<int, List<string>>();
        foreach (string name in e.EnumMemberNames)
        {
            if (!byLen.TryGetValue(name.Length, out List<string>? list)) { list = new List<string>(); byLen[name.Length] = list; }
            list.Add(name);
        }
        sb.AppendLine($"{ind}switch ({varName}.Length)");
        sb.AppendLine($"{ind}{{");
        foreach (KeyValuePair<int, List<string>> kv in byLen)
        {
            sb.AppendLine($"{ind}    case {kv.Key}:");
            foreach (string name in kv.Value)
            {
                sb.AppendLine($"{ind}        if (global::System.MemoryExtensions.Equals({varName}, global::System.MemoryExtensions.AsSpan({SourceGenHelpers.EscapeStringLiteral(name)}), global::System.StringComparison.OrdinalIgnoreCase)) {{ part = unchecked(({underType}){e.NonNullTypeFq}.{OrmParameterEmitter.EscapeIdent(name)}); return true; }}");
            }
            sb.AppendLine($"{ind}        break;");
        }
        sb.AppendLine($"{ind}}}");
    }

    internal static void EmitInterceptorOrdinalsAndResolver(StringBuilder sb, int idx, List<string> cols)
    {
        sb.AppendLine();
        sb.AppendLine($"        private struct Ordinals_R{idx}");
        sb.AppendLine("        {");
        for (int i = 0; i < cols.Count; i++) sb.AppendLine($"            public int _o{i};");
        if (cols.Count == 0)
        {
            sb.AppendLine($"            public static Ordinals_R{idx} Create() => default;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        {AggressiveInliningAttr}");
            sb.AppendLine($"        private static Ordinals_R{idx} ResolveOrdinals_R{idx}(in global::Morion.SqlClient.SqlOrmRowAccessor accessor) => default;");
            return;
        }

        sb.Append($"            public static Ordinals_R{idx} Create() => new() {{ ");
        for (int i = 0; i < cols.Count; i++) { if (i > 0) sb.Append(", "); sb.Append($"_o{i} = -1"); }
        sb.AppendLine(" };");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        private sealed class __SchemaOrd_R{idx}");
        sb.AppendLine("        {");
        sb.AppendLine("            public readonly object Token;");
        sb.AppendLine($"            public readonly Ordinals_R{idx} Ordinals;");
        sb.AppendLine($"            public __SchemaOrd_R{idx}(object token, in Ordinals_R{idx} ordinals) {{ Token = token; Ordinals = ordinals; }}");
        sb.AppendLine("        }");
        sb.AppendLine($"        private static __SchemaOrd_R{idx}? s_schemaOrd_R{idx}_0;");
        sb.AppendLine($"        private static __SchemaOrd_R{idx}? s_schemaOrd_R{idx}_1;");
        sb.AppendLine($"        private static __SchemaOrd_R{idx}? s_schemaOrd_R{idx}_2;");
        sb.AppendLine($"        private static __SchemaOrd_R{idx}? s_schemaOrd_R{idx}_3;");
        sb.AppendLine();
        sb.AppendLine($"        {AggressiveInliningAttr}");
        sb.AppendLine($"        private static Ordinals_R{idx} ResolveOrdinals_R{idx}(in global::Morion.SqlClient.SqlOrmRowAccessor accessor)");
        sb.AppendLine("        {");
        sb.AppendLine("            object? __tok = accessor.ImmutableSchemaToken;");
        sb.AppendLine("            if (__tok is not null)");
        sb.AppendLine("            {");
        sb.AppendLine($"                __SchemaOrd_R{idx}? __c0 = global::System.Threading.Volatile.Read(ref s_schemaOrd_R{idx}_0);");
        sb.AppendLine("                if (__c0 is not null && object.ReferenceEquals(__c0.Token, __tok)) return __c0.Ordinals;");
        sb.AppendLine($"                __SchemaOrd_R{idx}? __c1 = global::System.Threading.Volatile.Read(ref s_schemaOrd_R{idx}_1);");
        sb.AppendLine("                if (__c1 is not null && object.ReferenceEquals(__c1.Token, __tok)) return __c1.Ordinals;");
        sb.AppendLine($"                __SchemaOrd_R{idx}? __c2 = global::System.Threading.Volatile.Read(ref s_schemaOrd_R{idx}_2);");
        sb.AppendLine("                if (__c2 is not null && object.ReferenceEquals(__c2.Token, __tok)) return __c2.Ordinals;");
        sb.AppendLine($"                __SchemaOrd_R{idx}? __c3 = global::System.Threading.Volatile.Read(ref s_schemaOrd_R{idx}_3);");
        sb.AppendLine("                if (__c3 is not null && object.ReferenceEquals(__c3.Token, __tok)) return __c3.Ordinals;");
        sb.AppendLine("            }");
        sb.AppendLine($"            var o = Ordinals_R{idx}.Create();");
        EmitOrdinalExactAndSwitch(sb, "            ", cols, i => $"o._o{i}");
        sb.AppendLine("            if (__tok is not null)");
        sb.AppendLine("            {");
        sb.AppendLine($"                var __entry = new __SchemaOrd_R{idx}(__tok, in o);");
        sb.AppendLine($"                global::System.Threading.Volatile.Write(ref s_schemaOrd_R{idx}_3, s_schemaOrd_R{idx}_2);");
        sb.AppendLine($"                global::System.Threading.Volatile.Write(ref s_schemaOrd_R{idx}_2, s_schemaOrd_R{idx}_1);");
        sb.AppendLine($"                global::System.Threading.Volatile.Write(ref s_schemaOrd_R{idx}_1, s_schemaOrd_R{idx}_0);");
        sb.AppendLine($"                global::System.Threading.Volatile.Write(ref s_schemaOrd_R{idx}_0, __entry);");
        sb.AppendLine("            }");
        sb.AppendLine("            return o;");
        sb.AppendLine("        }");
    }

    internal static void EmitStructAdapter(StringBuilder sb, ResultTypeModel model, int resIdx, string targetTypeFq, string matName)
    {
        bool isObj = model.Kind == ResultShapeKind.Object;
        string ordType = isObj ? $"Ordinals_R{resIdx}" : "global::Morion.SqlClient.SqlOrmNoOrdinals";
        string resolveBody = isObj ? $"ResolveOrdinals_R{resIdx}(in accessor)" : "default";
        string readBody = isObj ? $"Read_R{resIdx}(in accessor, in ordinals)" : $"Read_R{resIdx}(in accessor)";

        sb.AppendLine();
        sb.AppendLine($"        private readonly struct {matName} : global::Morion.SqlClient.ISqlOrmFastMaterializer<{targetTypeFq}, {ordType}>");
        sb.AppendLine("        {");
        sb.AppendLine($"            {AggressiveInliningAttr}");
        sb.AppendLine($"            public {ordType} ResolveOrdinals(in global::Morion.SqlClient.SqlOrmRowAccessor accessor) => {resolveBody};");
        sb.AppendLine($"            {AggressiveInliningAttr}");
        sb.AppendLine($"            public {targetTypeFq} Read(in global::Morion.SqlClient.SqlOrmRowAccessor accessor, in {ordType} ordinals) => {readBody};");
        sb.AppendLine("        }");
    }

    internal static void EmitOrdinalExactAndSwitch(StringBuilder sb, string ind, List<string> cols, Func<int, string> slotExpr)
    {
        if (cols.Count == 0) return;
        sb.AppendLine($"{ind}int fc = accessor.FieldCount;");
        sb.Append($"{ind}if (fc >= {cols.Count}");
        for (int i = 0; i < cols.Count; i++)
            sb.Append($" && string.Equals(accessor.GetName({i}), {SourceGenHelpers.EscapeStringLiteral(cols[i])}, global::System.StringComparison.Ordinal)");
        sb.AppendLine(")");
        sb.AppendLine($"{ind}{{");
        sb.Append($"{ind}    ");
        for (int i = 0; i < cols.Count; i++) sb.Append($"{slotExpr(i)} = {i}; ");
        sb.AppendLine();
        sb.AppendLine($"{ind}}}");
        sb.AppendLine($"{ind}else");
        sb.AppendLine($"{ind}{{");
        sb.Append($"{ind}    bool ");
        for (int i = 0; i < cols.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"__e{i} = false");
        }
        sb.AppendLine(";");

        var byLen = new SortedDictionary<int, List<(int Slot, string Name)>>();
        for (int i = 0; i < cols.Count; i++)
        {
            if (!byLen.TryGetValue(cols[i].Length, out List<(int, string)>? list)) { list = new List<(int, string)>(); byLen[cols[i].Length] = list; }
            list.Add((i, cols[i]));
        }
        sb.AppendLine($"{ind}    for (int i = 0; i < fc; i++)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        string name = accessor.GetName(i);");
        sb.AppendLine($"{ind}        switch (name.Length)");
        sb.AppendLine($"{ind}        {{");
        foreach (KeyValuePair<int, List<(int Slot, string Name)>> kv in byLen)
        {
            sb.AppendLine($"{ind}            case {kv.Key}:");
            for (int j = 0; j < kv.Value.Count; j++)
            {
                var (slot, colName) = kv.Value[j];
                string lit = SourceGenHelpers.EscapeStringLiteral(colName);
                string sExpr = slotExpr(slot);
                sb.AppendLine($"{ind}                if (!__e{slot} && string.Equals(name, {lit}, global::System.StringComparison.OrdinalIgnoreCase)) {{ if (string.Equals(name, {lit}, global::System.StringComparison.Ordinal)) {{ {sExpr} = i; __e{slot} = true; }} else if ({sExpr} < 0) {sExpr} = i; }}");
            }
            sb.AppendLine($"{ind}                break;");
        }
        sb.AppendLine($"{ind}        }}");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine($"{ind}}}");
    }

    internal static void EmitObjectConstructionBody(
        StringBuilder sb, string ind, ResultTypeModel model, Dictionary<string, int> colToSlot,
        Func<int, string> slotExpr, Dictionary<string, string> enumHelperNames)
    {
        int tempIdx = 0;
        sb.Append($"{ind}var __obj = new {model.ConstructTypeDisplayFq ?? model.TypeDisplayFq}(");
        for (int i = 0; i < model.CtorParams.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            CtorParamModel c = model.CtorParams[i];
            sb.Append(c.IsIgnored
                ? (c.DefaultValueExpr ?? "default!")
                : BuildNullableSafeReadExpr(c.Scalar, "__orm_acc", slotExpr(colToSlot[c.ColumnName]), c.HasDefaultValue ? c.DefaultValueExpr : null, true, enumHelperNames, ref tempIdx));
        }
        sb.Append(')');

        if (model.InitAndRequiredMembers.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"{ind}{{");
            for (int i = 0; i < model.InitAndRequiredMembers.Length; i++)
            {
                ResultMemberModel m = model.InitAndRequiredMembers[i];
                string expr = BuildNullableSafeReadExpr(m.Scalar, "__orm_acc", slotExpr(colToSlot[m.ColumnName]), null, true, enumHelperNames, ref tempIdx);
                sb.AppendLine($"{ind}    {OrmParameterEmitter.EscapeIdent(m.MemberName)} = {expr}{(i < model.InitAndRequiredMembers.Length - 1 ? "," : "")}");
            }
            sb.AppendLine($"{ind}}};");
        }
        else sb.AppendLine(";");

        foreach (ResultMemberModel s in model.SettableMembers)
            EmitSettableMember(sb, ind, "__orm_acc", slotExpr(colToSlot[s.ColumnName]), OrmParameterEmitter.EscapeIdent(s.MemberName), s.Scalar, enumHelperNames, ref tempIdx);
        sb.AppendLine($"{ind}return __obj;");
    }

    private static void EmitSettableMember(
        StringBuilder sb, string ind, string accVar, string ord, string ident, ResultScalarModel scalar,
        Dictionary<string, string> enumHelperNames, ref int tempIdx)
    {
        if (scalar.Kind == ScalarKind.Object)
        {
            if (scalar.IsNullableAnnotatedRef)
                sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = !{accVar}.IsDBNull({ord}) ? {accVar}.GetValue({ord}) : null;");
            else if (scalar.IsObliviousRef)
                sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = !{accVar}.IsDBNull({ord}) ? {accVar}.GetValue({ord}) : default!;");
            else
                sb.AppendLine($"{ind}if ({ord} >= 0 && !{accVar}.IsDBNull({ord})) __obj.{ident} = {accVar}.GetValue({ord});");
            return;
        }
        if (scalar.Kind == ScalarKind.SqlUdt)
        {
            string udtVal = $"({scalar.NonNullTypeFq}){accVar}.GetValue({ord})";
            if (scalar.IsNullableValueType || scalar.IsNullableAnnotatedRef)
            {
                sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = !{accVar}.IsDBNull({ord}) ? {udtVal} : ({scalar.NonNullTypeFq}?)null;");
            }
            else
            {
                string udtNull = BuildUdtDbNullExpr(scalar.NonNullTypeFq, scalar.UdtNullFallback, $"__ur{tempIdx++}");
                sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = !{accVar}.IsDBNull({ord}) ? {udtVal} : {udtNull};");
            }
            return;
        }

        string outVar = $"__v{tempIdx++}";
        string tryCall = BuildTryGetCall(scalar, accVar, ord, outVar, enumHelperNames);
        if (scalar.IsNullableValueType || scalar.IsNullableAnnotatedRef)
            sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = {tryCall} ? {outVar} : ({scalar.NonNullTypeFq}?)null;");
        else if (TryGetSentinelNullExpr(scalar.Kind, out string? sentinel))
            sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = {tryCall} ? {outVar} : {sentinel};");
        else if (scalar.IsObliviousRef)
            sb.AppendLine($"{ind}if ({ord} >= 0) __obj.{ident} = {tryCall} ? {outVar} : default!;");
        else
            sb.AppendLine($"{ind}if ({ord} >= 0 && {tryCall}) __obj.{ident} = {outVar};");
    }

    internal static string BuildNullableSafeReadExpr(
        ResultScalarModel scalar, string accVar, string ordExpr, string? explicitFallbackExpr,
        bool checkOrdNonNeg, Dictionary<string, string> enumHelperNames, ref int tempIdx)
    {
        string ordGuard = checkOrdNonNeg ? $"{ordExpr} >= 0 && " : string.Empty;
        if (scalar.Kind == ScalarKind.Object)
        {
            string valExpr = $"{accVar}.GetValue({ordExpr})";
            if (explicitFallbackExpr is not null && checkOrdNonNeg && (scalar.IsNullableAnnotatedRef || scalar.IsObliviousRef))
                return $"({ordExpr} < 0 ? {explicitFallbackExpr} : (!{accVar}.IsDBNull({ordExpr}) ? {valExpr} : {(scalar.IsNullableAnnotatedRef ? "null" : "default!")}))";
            string nullFb = scalar.IsNullableAnnotatedRef ? "null" : "default!";
            string cond = $"{ordGuard}!{accVar}.IsDBNull({ordExpr})";
            return $"({cond} ? {valExpr} : {explicitFallbackExpr ?? nullFb})";
        }
        if (scalar.Kind == ScalarKind.SqlUdt)
        {
            string valExpr = $"({scalar.NonNullTypeFq}){accVar}.GetValue({ordExpr})";
            bool isNullable = scalar.IsNullableValueType || scalar.IsNullableAnnotatedRef;
            string dbNullExpr = isNullable
                ? $"({scalar.NonNullTypeFq}?)null"
                : BuildUdtDbNullExpr(scalar.NonNullTypeFq, scalar.UdtNullFallback, $"__ur{tempIdx++}");
            if (explicitFallbackExpr is not null && checkOrdNonNeg)
                return $"({ordExpr} < 0 ? {explicitFallbackExpr} : (!{accVar}.IsDBNull({ordExpr}) ? {valExpr} : {dbNullExpr}))";
            string cond = $"{ordGuard}!{accVar}.IsDBNull({ordExpr})";
            string fb = explicitFallbackExpr ?? dbNullExpr;
            return $"({cond} ? {valExpr} : {fb})";
        }

        string outVar = $"__v{tempIdx++}";
        string tryCall = BuildTryGetCall(scalar, accVar, ordExpr, outVar, enumHelperNames);
        bool isNullTarget = scalar.IsNullableValueType || scalar.IsNullableAnnotatedRef;
        bool hasSentinel = TryGetSentinelNullExpr(scalar.Kind, out string? sentinel);
        if (explicitFallbackExpr is not null && checkOrdNonNeg && (isNullTarget || hasSentinel || scalar.IsObliviousRef))
        {
            string dbNullVal = isNullTarget ? $"({scalar.NonNullTypeFq}?)null" : (hasSentinel ? sentinel! : "default!");
            return $"({ordExpr} < 0 ? {explicitFallbackExpr} : ({tryCall} ? {outVar} : {dbNullVal}))";
        }
        string fallback = explicitFallbackExpr
            ?? (isNullTarget ? $"({scalar.NonNullTypeFq}?)null"
            : hasSentinel ? sentinel!
            : "default!");
        return $"(({ordGuard}{tryCall}) ? {outVar} : {fallback})";
    }

    internal static string BuildUdtDbNullExpr(string nonNullTypeFq, UdtNullFallbackKind fallbackKind, string regVarName) => fallbackKind switch
    {
        UdtNullFallbackKind.StaticNullMember => $"{nonNullTypeFq}.Null",
        UdtNullFallbackKind.RegistryValueType => $"(global::Morion.SqlClient.SqlUdtRegistry.TryGetTyped<{nonNullTypeFq}>(out var {regVarName}) && {regVarName} is not null ? {regVarName}.GetNullValue() : default)",
        UdtNullFallbackKind.RegistryReferenceINullable => $"(global::Morion.SqlClient.SqlUdtRegistry.TryGetTyped<{nonNullTypeFq}>(out var {regVarName}) && {regVarName} is not null && {regVarName}.GetNullValue() is {{ }} {regVarName}_v && ((global::System.Data.SqlTypes.INullable){regVarName}_v).IsNull ? {regVarName}_v : default!)",
        _ => "default!"
    };

    private static bool TryGetSentinelNullExpr(ScalarKind kind, out string? expr)
    {
        expr = kind switch
        {
            ScalarKind.SqlJson => "global::Microsoft.Data.SqlTypes.SqlJson.Null",
            ScalarKind.SqlXml => "global::System.Data.SqlTypes.SqlXml.Null",
            ScalarKind.SqlVectorFloat => "global::Microsoft.Data.SqlTypes.SqlVector<float>.CreateNull(0)",
            ScalarKind.SqlVectorHalf => "global::Microsoft.Data.SqlTypes.SqlVector<global::System.Half>.CreateNull(0)",
            _ => null
        };
        return expr is not null;
    }

    private static string BuildTryGetCall(
        ResultScalarModel scalar, string accVar, string ordExpr, string outVar, Dictionary<string, string> enumHelperNames) => scalar.Kind switch
    {
        ScalarKind.Bool => $"{accVar}.TryGetBoolean({ordExpr}, out var {outVar})",
        ScalarKind.Byte => $"{accVar}.TryGetByte({ordExpr}, out var {outVar})",
        ScalarKind.SByte => $"{accVar}.TryGetSByte({ordExpr}, out var {outVar})",
        ScalarKind.Int16 => $"{accVar}.TryGetInt16({ordExpr}, out var {outVar})",
        ScalarKind.UInt16 => $"{accVar}.TryGetUInt16({ordExpr}, out var {outVar})",
        ScalarKind.Int32 => $"{accVar}.TryGetInt32({ordExpr}, out var {outVar})",
        ScalarKind.UInt32 => $"{accVar}.TryGetUInt32({ordExpr}, out var {outVar})",
        ScalarKind.Int64 => $"{accVar}.TryGetInt64({ordExpr}, out var {outVar})",
        ScalarKind.UInt64 => $"{accVar}.TryGetUInt64({ordExpr}, out var {outVar})",
        ScalarKind.Single => $"{accVar}.TryGetFloat({ordExpr}, out var {outVar})",
        ScalarKind.Double => $"{accVar}.TryGetDouble({ordExpr}, out var {outVar})",
        ScalarKind.Decimal => $"{accVar}.TryGetDecimal({ordExpr}, out var {outVar})",
        ScalarKind.String => $"{accVar}.TryGetString({ordExpr}, out var {outVar})",
        ScalarKind.Char => $"{accVar}.TryGetChar({ordExpr}, out var {outVar})",
        ScalarKind.Guid => $"{accVar}.TryGetGuid({ordExpr}, out var {outVar})",
        ScalarKind.DateTime => $"{accVar}.TryGetDateTime({ordExpr}, out var {outVar})",
        ScalarKind.DateTimeOffset => $"{accVar}.TryGetDateTimeOffset({ordExpr}, out var {outVar})",
        ScalarKind.DateOnly => $"{accVar}.TryGetDateOnly({ordExpr}, out var {outVar})",
        ScalarKind.TimeOnly => $"{accVar}.TryGetTimeOnly({ordExpr}, out var {outVar})",
        ScalarKind.TimeSpan => $"{accVar}.TryGetTimeSpan({ordExpr}, out var {outVar})",
        ScalarKind.ByteArray => $"{accVar}.TryGetBytes({ordExpr}, out var {outVar})",
        ScalarKind.SqlJson => $"{accVar}.TryGetSqlJson({ordExpr}, out var {outVar})",
        ScalarKind.SqlXml => $"{accVar}.TryGetSqlXml({ordExpr}, out var {outVar})",
        ScalarKind.SqlVectorFloat => $"{accVar}.TryGetVector<float>({ordExpr}, out var {outVar})",
        ScalarKind.SqlVectorHalf => $"{accVar}.TryGetVector<global::System.Half>({ordExpr}, out var {outVar})",
        ScalarKind.Enum => $"Try{enumHelperNames[scalar.NonNullTypeFq]}(in {accVar}, {ordExpr}, out var {outVar})",
        _ => $"{accVar}.TryGetInt32({ordExpr}, out var {outVar})"
    };
}
