using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

internal static class OrmParameterEmitter
{
    internal static ITypeSymbol? ExtractParamArgumentType(IInvocationOperation invOp)
    {
        IArgumentOperation? target = null;
        foreach (IArgumentOperation arg in invOp.Arguments)
        {
            if (arg.Parameter?.Name == "param") { target = arg; break; }
            if (target is null && arg.Parameter?.Type.SpecialType == SpecialType.System_Object) target = arg;
        }
        if (target is null || target.ArgumentKind == ArgumentKind.DefaultValue) return null;
        IOperation expr = target.Value;
        while (expr is IConversionOperation conv && conv.IsImplicit && conv.Type?.SpecialType == SpecialType.System_Object)
            expr = conv.Operand;
        if (expr is IDefaultValueOperation || expr.ConstantValue is { HasValue: true, Value: null }) return null;
        return expr.Type;
    }

    internal static ParamTypeModel? AnalyzeParamType(
        ITypeSymbol type, Compilation compilation, LocationInfo location, out OrmDiagnosticItem? error)
    {
        error = null;
        string display = type.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);

        if (type.SpecialType == SpecialType.System_Object || type.TypeKind == TypeKind.Dynamic)
        {
            error = new OrmDiagnosticItem("MSQL004", location, display,
                "opaque 'object' or 'dynamic' parameter is not supported at compile time; use a strongly-typed object, anonymous type, ValueTuple, SqlDynamicParameters, or IDictionary<string, object?>");
            return null;
        }
        if (!OrmTypeAnalyzer.IsAccessibleFromInterceptors(type, compilation, out string accessReason, allowAnonymousRoot: true))
        {
            error = new OrmDiagnosticItem("MSQL004", location, display, accessReason);
            return null;
        }

        ITypeSymbol unwrapped = SourceGenHelpers.UnwrapNullable(type, out _);
        string nonNullDisplay = unwrapped.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);

        if (IsOrInherits(unwrapped, "Morion.SqlClient.SqlDynamicParameters"))
            return new ParamTypeModel(nonNullDisplay, ParamBindingKind.DynamicParameters, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey(nonNullDisplay), false, EquatableArray<ParamMemberModel>.Empty);
        if (unwrapped is INamedTypeSymbol sn && OrmTypeAnalyzer.GetMetadataFullName(sn) == "Microsoft.Data.SqlClient.SqlParameter")
            return new ParamTypeModel(nonNullDisplay, ParamBindingKind.SingleSqlParameter, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey(nonNullDisplay), false, EquatableArray<ParamMemberModel>.Empty);
        if (OrmTypeAnalyzer.ImplementsEnumerableOf(unwrapped, out ITypeSymbol? elemType) &&
            elemType is INamedTypeSymbol elemNamed && OrmTypeAnalyzer.GetMetadataFullName(elemNamed) == "Microsoft.Data.SqlClient.SqlParameter")
            return new ParamTypeModel(nonNullDisplay, ParamBindingKind.SqlParametersEnumerable, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey(nonNullDisplay), false, EquatableArray<ParamMemberModel>.Empty);
        if (ImplementsStringObjectDictionary(unwrapped))
            return new ParamTypeModel(nonNullDisplay, ParamBindingKind.Dictionary, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey(nonNullDisplay), false, EquatableArray<ParamMemberModel>.Empty);

        if (unwrapped is INamedTypeSymbol anon && anon.IsAnonymousType)
        {
            var members = new List<ParamMemberModel>();
            foreach (IPropertySymbol prop in anon.GetMembers().OfType<IPropertySymbol>())
            {
                if (!TryAnalyzeParamMember(prop, prop.Name, prop.Type, false, false, compilation, location, display, out ParamMemberModel? pm, out error))
                    return null;
                members.Add(pm!.Value);
            }
            return new ParamTypeModel("anon:" + display, ParamBindingKind.AnonymousType, display, OrmTypeAnalyzer.MakeSafeTypeKey("anon_" + display), false, EquatableArray<ParamMemberModel>.FromList(members));
        }

        if (unwrapped is INamedTypeSymbol tupleNamed && tupleNamed.IsTupleType)
        {
            var members = new List<ParamMemberModel>();
            for (int i = 0; i < tupleNamed.TupleElements.Length; i++)
            {
                IFieldSymbol elem = tupleNamed.TupleElements[i];
                string accessName = $"Item{i + 1}";
                if (!TryAnalyzeParamMember(elem, elem.Name, elem.Type, false, true, compilation, location, nonNullDisplay, out ParamMemberModel? pm, out error))
                    return null;
                members.Add(pm!.Value with { MemberName = accessName });
            }
            return new ParamTypeModel("tuple:" + nonNullDisplay, ParamBindingKind.ValueTuple, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey("tuple_" + nonNullDisplay), true, EquatableArray<ParamMemberModel>.FromList(members));
        }

        if (OrmTypeAnalyzer.TryAnalyzeScalar(unwrapped, out _, compilation: compilation) || TryAnalyzeSpecialParamScalar(unwrapped, out _, out _))
        {
            error = new OrmDiagnosticItem("MSQL004", location, display,
                "scalar type cannot be passed directly as 'param'; wrap it in an anonymous object or named parameter type");
            return null;
        }

        if (ImplementsNonGenericEnumerable(unwrapped))
        {
            error = new OrmDiagnosticItem("MSQL004", location, display,
                "collection type cannot be passed directly as 'param'; wrap it in an anonymous object or named parameter type");
            return null;
        }

        if (unwrapped is not INamedTypeSymbol objNamed || objNamed.IsAbstract || objNamed.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            error = new OrmDiagnosticItem("MSQL004", location, display,
                "parameter type must be a supported class, struct, record, anonymous type, ValueTuple, SqlDynamicParameters, SqlParameter, or dictionary");
            return null;
        }

        var objMembers = new Dictionary<string, ParamMemberModel>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (INamedTypeSymbol layer in OrmTypeAnalyzer.GetHierarchyBaseToDerived(objNamed))
        {
            foreach (ISymbol member in layer.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared) continue;
                ITypeSymbol memberType;
                bool writable;
                if (member is IPropertySymbol prop && !prop.IsIndexer)
                {
                    if (OrmTypeAnalyzer.HasEffectiveAttribute(prop, OrmTypeAnalyzer.SqlColumnIgnoreAttr)) { objMembers.Remove(prop.Name); order.Remove(prop.Name); continue; }
                    IMethodSymbol? getter = OrmTypeAnalyzer.GetEffectiveGetter(prop);
                    if (getter is null || !compilation.IsSymbolAccessibleWithin(getter, compilation.Assembly)) { objMembers.Remove(prop.Name); order.Remove(prop.Name); continue; }
                    IMethodSymbol? setter = OrmTypeAnalyzer.GetEffectiveSetter(prop);
                    writable = !objNamed.IsValueType && setter is { IsInitOnly: false } && compilation.IsSymbolAccessibleWithin(setter, compilation.Assembly);
                    memberType = prop.Type;
                }
                else if (member is IFieldSymbol field && !field.IsConst)
                {
                    if (SourceGenHelpers.HasAttribute(field, OrmTypeAnalyzer.SqlColumnIgnoreAttr)) { objMembers.Remove(field.Name); order.Remove(field.Name); continue; }
                    if (!compilation.IsSymbolAccessibleWithin(field, compilation.Assembly)) { objMembers.Remove(field.Name); order.Remove(field.Name); continue; }
                    writable = !objNamed.IsValueType && !field.IsReadOnly;
                    memberType = field.Type;
                }
                else continue;

                if (!TryAnalyzeParamMember(member, member.Name, memberType, writable, objNamed.IsValueType, compilation, location, nonNullDisplay, out ParamMemberModel? pm, out error))
                    return null;
                if (!objMembers.ContainsKey(member.Name)) order.Add(member.Name);
                objMembers[member.Name] = pm!.Value;
            }
        }

        var finalList = new List<ParamMemberModel>(order.Count);
        foreach (string k in order) if (objMembers.TryGetValue(k, out ParamMemberModel pm)) finalList.Add(pm);
        return new ParamTypeModel(nonNullDisplay, ParamBindingKind.Object, nonNullDisplay, OrmTypeAnalyzer.MakeSafeTypeKey(nonNullDisplay), objNamed.IsValueType, EquatableArray<ParamMemberModel>.FromList(finalList));
    }

    private static bool TryAnalyzeParamMember(
        ISymbol memberSymbol, string defaultName, ITypeSymbol memberType, bool writableRefMember, bool parentIsValueType,
        Compilation compilation, LocationInfo location, string ownerDisplay, out ParamMemberModel? model, out OrmDiagnosticItem? error)
    {
        model = null; error = null;
        string cleanName = defaultName.TrimStart('@');
        bool hasDbType = false, hasSize = false, hasPrec = false, hasScale = false, hasDir = false, hasTypeName = false;
        int dbType = 0, size = 0; byte prec = 0, scale = 0;
        ParamDirectionKind dir = ParamDirectionKind.Input;
        string? typeName = null;

        AttributeData? pAttr = OrmTypeAnalyzer.FindEffectiveAttribute(memberSymbol, OrmTypeAnalyzer.SqlParamAttr);
        if (pAttr is not null)
        {
            if (pAttr.ConstructorArguments.Length > 0 && pAttr.ConstructorArguments[0].Value is string cn && !string.IsNullOrWhiteSpace(cn))
                cleanName = cn.Trim().TrimStart('@').Trim();
            foreach (KeyValuePair<string, TypedConstant> kv in pAttr.NamedArguments)
            {
                switch (kv.Key)
                {
                    case "Name": if (kv.Value.Value is string n && !string.IsNullOrWhiteSpace(n)) cleanName = n.Trim().TrimStart('@').Trim(); break;
                    case "DbType": if (kv.Value.Value is int dt) { hasDbType = true; dbType = dt; } break;
                    case "Size": if (kv.Value.Value is int sz) { hasSize = true; size = sz; } break;
                    case "Precision": if (kv.Value.Value is byte pr) { hasPrec = true; prec = pr; } break;
                    case "Scale": if (kv.Value.Value is byte sc) { hasScale = true; scale = sc; } break;
                    case "Direction": if (kv.Value.Value is int dr) { hasDir = true; dir = (ParamDirectionKind)dr; } break;
                    case "TypeName":
                        if (kv.Value.Value is string tn)
                        {
                            hasTypeName = true;
                            if (!string.IsNullOrWhiteSpace(tn)) typeName = tn;
                        }
                        break;
                }
            }
        }

        if (cleanName.Length == 0)
        {
            error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                $"parameter member '{memberSymbol.Name}' specifies an empty SQL parameter name");
            return false;
        }

        if (dir != ParamDirectionKind.Input && !writableRefMember && (parentIsValueType || hasDir))
        {
            error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                $"parameter member '{memberSymbol.Name}' specifies Direction={dir} but cannot be written back (must be a non-init settable property or non-readonly field on a reference type)");
            return false;
        }

        string typeDisplay = memberType.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
        if (!OrmTypeAnalyzer.IsAccessibleFromInterceptors(memberType, compilation, out string memberAccessReason))
        {
            error = new OrmDiagnosticItem("MSQL004", location, ownerDisplay, memberAccessReason);
            return false;
        }
        ITypeSymbol core = SourceGenHelpers.UnwrapNullable(memberType, out bool isNullVal);
        string nonNullFq = core.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
        bool isRef = !memberType.IsValueType;
        bool isNullRef = isRef && memberType.NullableAnnotation == NullableAnnotation.Annotated;

        if (OrmTypeAnalyzer.TryAnalyzeScalar(memberType, out ResultScalarModel? scalarOpt, compilation: compilation) && scalarOpt is { } scalar)
        {
            ParamPropertyKind pKind = scalar.Kind switch
            {
                ScalarKind.SqlVectorFloat or ScalarKind.SqlVectorHalf => ParamPropertyKind.Vector,
                ScalarKind.SqlUdt => ParamPropertyKind.Udt,
                ScalarKind.Enum => hasDbType ? ParamPropertyKind.TypedExplicit : ParamPropertyKind.Enum,
                _ => hasDbType ? ParamPropertyKind.TypedExplicit : ParamPropertyKind.Scalar
            };
            if (pKind == ParamPropertyKind.Vector && (hasDbType || hasSize || hasPrec || hasScale || hasTypeName || !string.IsNullOrWhiteSpace(typeName)))
            {
                error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                    $"vector parameter member '{memberSymbol.Name}' does not support explicit DbType, Size, Precision, Scale, or TypeName");
                return false;
            }
            if (pKind == ParamPropertyKind.Udt && (hasDbType || hasSize || hasPrec || hasScale))
            {
                error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                    $"UDT parameter member '{memberSymbol.Name}' does not support explicit DbType, Size, Precision, or Scale");
                return false;
            }
            string? enumUnder = scalar.Kind == ScalarKind.Enum ? MapEnumUnderlyingForParam(scalar.EnumUnderlyingFq!) : null;
            string? udtName = scalar.Kind == ScalarKind.SqlUdt ? (typeName ?? ResolveUdtSqlName(core as INamedTypeSymbol)) : null;

            model = new ParamMemberModel(
                memberSymbol.Name, cleanName, pKind, scalar.Kind, typeDisplay, nonNullFq, isNullVal, isRef, isNullRef,
                enumUnder, scalar.Kind == ScalarKind.Enum ? scalar : null, udtName, null, typeName, null,
                hasDbType, dbType, hasSize, size, hasPrec, prec, hasScale, scale, hasDir, dir,
                dir != ParamDirectionKind.Input && writableRefMember,
                ParamCoercionKind.None,
                scalar.UdtNullFallback);
            return true;
        }

        if (TryAnalyzeSpecialParamScalar(core, out ScalarKind specialScalarKind, out ParamCoercionKind coercion))
        {
            ParamPropertyKind pKind = hasDbType ? ParamPropertyKind.TypedExplicit : ParamPropertyKind.Scalar;
            model = new ParamMemberModel(
                memberSymbol.Name, cleanName, pKind, specialScalarKind, typeDisplay, nonNullFq, isNullVal, isRef, isNullRef,
                null, null, null, null, typeName, null,
                hasDbType, dbType, hasSize, size, hasPrec, prec, hasScale, scale, hasDir, dir,
                dir != ParamDirectionKind.Input && writableRefMember,
                coercion,
                UdtNullFallbackKind.Default);
            return true;
        }

        List<ITypeSymbol> enumerableElems = OrmTypeAnalyzer.GetEnumerableElementTypes(core);
        if (enumerableElems.Count > 0)
        {
            var tvpMatches = new List<(ITypeSymbol RawElem, INamedTypeSymbol RowSourceType, bool IsNullableElem)>();
            var inListMatches = new List<string>();

            foreach (ITypeSymbol elem in enumerableElems)
            {
                ITypeSymbol unwrappedElem = SourceGenHelpers.UnwrapNullable(elem, out bool isNullableValElem);
                if (unwrappedElem is INamedTypeSymbol elemNamed &&
                    SourceGenHelpers.HasAttribute(elemNamed, OrmTypeAnalyzer.SqlRowSourceAttr))
                {
                    bool isNullableElem = isNullableValElem || elem.NullableAnnotation == NullableAnnotation.Annotated;
                    tvpMatches.Add((elem, elemNamed, isNullableElem));
                }
                else if (TryGetInListElementFq(elem, out string? inElemFq) && inElemFq is not null)
                {
                    if (!inListMatches.Contains(inElemFq))
                    {
                        inListMatches.Add(inElemFq);
                    }
                }
            }

            if (tvpMatches.Count > 1)
            {
                error = new OrmDiagnosticItem("MSQL004", location, ownerDisplay,
                    $"parameter member '{memberSymbol.Name}' of type '{memberType.ToDisplayString()}' implements multiple [SqlRowSource] IEnumerable<T> interfaces (ambiguous TVP element type)");
                return false;
            }

            if (tvpMatches.Count == 1)
            {
                var (rawElem, elemNamed, isNullableElem) = tvpMatches[0];
                if (isNullableElem)
                {
                    error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                        $"TVP parameter member '{memberSymbol.Name}' cannot use nullable element type '{rawElem.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat)}'");
                    return false;
                }
                if (dir != ParamDirectionKind.Input || hasDbType || hasSize || hasPrec || hasScale)
                {
                    error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                        $"TVP parameter member '{memberSymbol.Name}' only supports Direction=Input and does not support explicit DbType, Size, Precision, or Scale");
                    return false;
                }
                if (string.IsNullOrWhiteSpace(typeName))
                {
                    error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                        $"TVP parameter member '{memberSymbol.Name}' of element type '{elemNamed.ToDisplayString()}' must specify [SqlParam(TypeName = \"...\")]");
                    return false;
                }
                if (elemNamed.IsAbstract || elemNamed.IsGenericType || elemNamed.ContainingType is not null ||
                    !compilation.IsSymbolAccessibleWithin(elemNamed, compilation.Assembly))
                {
                    error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                        $"TVP element type '{elemNamed.ToDisplayString()}' is not a valid accessible [SqlRowSource] type");
                    return false;
                }
                string nsPrefix = elemNamed.ContainingNamespace is { IsGlobalNamespace: false } cns
                    ? cns.ToDisplayString(SourceGenHelpers.NamespaceEscapeKeywordsFormat) + "."
                    : string.Empty;
                string extFq = $"global::{nsPrefix}{SourceGenHelpers.MakeSafeIdentifier(elemNamed.Name)}SqlRowSourceExtensions";
                model = new ParamMemberModel(
                    memberSymbol.Name, cleanName, ParamPropertyKind.Tvp, ScalarKind.ByteArray, typeDisplay, nonNullFq, isNullVal, isRef, isNullRef,
                    null, null, null, extFq, typeName, null, false, 0, false, 0, false, 0, false, 0, false, ParamDirectionKind.Input, false);
                return true;
            }

            if (inListMatches.Count > 1)
            {
                error = new OrmDiagnosticItem("MSQL004", location, ownerDisplay,
                    $"parameter member '{memberSymbol.Name}' of type '{memberType.ToDisplayString()}' implements multiple supported IN-list IEnumerable<T> interfaces (ambiguous IN-list element type)");
                return false;
            }

            if (inListMatches.Count == 1)
            {
                if (dir != ParamDirectionKind.Input || hasDbType || hasSize || hasPrec || hasScale || hasTypeName || !string.IsNullOrWhiteSpace(typeName))
                {
                    error = new OrmDiagnosticItem("MSQL006", location, ownerDisplay,
                        $"IN-list parameter member '{memberSymbol.Name}' only supports Direction=Input and does not support explicit DbType, Size, Precision, Scale, or TypeName");
                    return false;
                }
                model = new ParamMemberModel(
                    memberSymbol.Name, cleanName, ParamPropertyKind.InList, ScalarKind.Int32, typeDisplay, nonNullFq, isNullVal, isRef, isNullRef,
                    null, null, null, null, null, inListMatches[0], false, 0, false, 0, false, 0, false, 0, false, ParamDirectionKind.Input, false);
                return true;
            }
        }

        error = new OrmDiagnosticItem("MSQL004", location, ownerDisplay,
            $"parameter member '{memberSymbol.Name}' of type '{memberType.ToDisplayString()}' is not a supported SQL parameter, IN-list, or TVP type");
        return false;
    }

    internal static bool NeedsReadBack(ParamTypeModel? model)
        => model is { } pm && pm.Members.Any(static m => m.CanReadBack);

    internal static bool HasTvp(ParamTypeModel? model)
        => model is { } pm && pm.Members.Any(static m => m.Kind == ParamPropertyKind.Tvp);

    internal static string? BuildBindStatement(string? paramVar, ParamTypeModel? pt, int? paramIdx)
        => paramVar is null || pt is not { } p ? null : p.Kind switch
        {
            ParamBindingKind.DynamicParameters => $"global::Morion.SqlClient.SqlOrmRuntime.BindDynamicParameters(__orm_cmd, {paramVar});",
            ParamBindingKind.SingleSqlParameter => $"global::Morion.SqlClient.SqlOrmRuntime.BindSingleSqlParameter(__orm_cmd, {paramVar});",
            ParamBindingKind.SqlParametersEnumerable => $"global::Morion.SqlClient.SqlOrmRuntime.BindSqlParameters(__orm_cmd, {paramVar});",
            ParamBindingKind.Dictionary => $"global::Morion.SqlClient.SqlOrmRuntime.BindDictionary(__orm_cmd, {paramVar});",
            ParamBindingKind.AnonymousType or ParamBindingKind.ValueTuple or ParamBindingKind.Object => HasTvp(p)
                ? $"if ({paramVar} is not null) Bind_P{paramIdx!.Value}(__orm_cmd, {paramVar}, ref __orm_tvpReaders); else global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(__orm_cmd, 0);"
                : $"if ({paramVar} is not null) Bind_P{paramIdx!.Value}(__orm_cmd, {paramVar}); else global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(__orm_cmd, 0);",
            _ => null
        };

    internal static string BuildReadBackStatement(string? paramVar, ParamTypeModel? pt, int? paramIdx)
        => paramVar is null || pt is not { } p ? string.Empty
        : p.Kind == ParamBindingKind.DynamicParameters ? $"global::Morion.SqlClient.SqlOrmRuntime.ReadBackDynamicParameters(__orm_cmd, {paramVar});"
        : NeedsReadBack(p) ? $"if ({paramVar} is not null) ReadBack_P{paramIdx!.Value}(__orm_cmd, {paramVar});"
        : string.Empty;

    internal static void EmitHelpers(
        StringBuilder sb,
        List<(ParamTypeModel Model, int Index)> paramModels,
        HashSet<int>? unbufferedParamIndices = null,
        Dictionary<string, string>? enumHelpers = null)
    {
        if (paramModels.Any(static p => p.Model.Kind == ParamBindingKind.AnonymousType))
        {
            sb.AppendLine();
            sb.AppendLine("        private static T CastAs<T>(object value, global::System.Func<T> _) => (T)value;");
        }
        if (paramModels.Any(static p => p.Model.Members.Any(static m => m.Coercion is ParamCoercionKind.ReadOnlyMemoryByte or ParamCoercionKind.MemoryByte)))
        {
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static byte[] CoerceRomBytes(global::System.ReadOnlyMemory<byte> value)");
            sb.AppendLine("            => global::System.Runtime.InteropServices.MemoryMarshal.TryGetArray(value, out global::System.ArraySegment<byte> seg) && seg.Array is not null && seg.Offset == 0 && seg.Count == seg.Array.Length ? seg.Array : value.ToArray();");
        }
        if (paramModels.Any(static p => p.Model.Members.Any(static m => m.Coercion == ParamCoercionKind.ArraySegmentByte)))
        {
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static byte[]? CoerceSegBytes(global::System.ArraySegment<byte> seg)");
            sb.AppendLine("            => seg.Array is null ? null : (seg.Offset == 0 && seg.Count == seg.Array.Length ? seg.Array : global::System.MemoryExtensions.AsSpan(seg).ToArray());");
        }
        if (paramModels.Any(static p => p.Model.Members.Any(static m => m.Coercion == ParamCoercionKind.CharArrayToString)))
        {
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static string? CoerceCharArray(char[]? chars) => chars is null ? null : new string(chars);");
        }
        foreach (var (model, idx) in paramModels)
        {
            sb.AppendLine();
            EmitBindMethod(sb, model, idx);
            if (unbufferedParamIndices is not null && unbufferedParamIndices.Contains(idx))
            {
                sb.AppendLine();
                EmitUnbufBindWrapper(sb, model, idx);
            }
            if (NeedsReadBack(model)) { sb.AppendLine(); EmitReadBackMethod(sb, model, idx, enumHelpers); }
        }
    }

    private static void EmitUnbufBindWrapper(StringBuilder sb, ParamTypeModel model, int idx)
    {
        sb.AppendLine($"        private static void BindUnbuf_P{idx}(global::Microsoft.Data.SqlClient.SqlCommand cmd, object? param, ref global::System.Collections.Generic.List<global::System.Data.Common.DbDataReader>? tvpReaders)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (param is null) { global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(cmd, 0); return; }");
        sb.AppendLine(HasTvp(model) ? $"            Bind_P{idx}(cmd, param, ref tvpReaders);" : $"            Bind_P{idx}(cmd, param);");
        sb.AppendLine("        }");
    }

    private static void EmitBindMethod(StringBuilder sb, ParamTypeModel model, int idx)
    {
        if (model.Members.Length <= 8)
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine(HasTvp(model)
            ? $"        private static void Bind_P{idx}(global::Microsoft.Data.SqlClient.SqlCommand cmd, object param, ref global::System.Collections.Generic.List<global::System.Data.Common.DbDataReader>? tvpReaders)"
            : $"        private static void Bind_P{idx}(global::Microsoft.Data.SqlClient.SqlCommand cmd, object param)");
        sb.AppendLine("        {");
        if (model.Members.Length == 0)
        {
            sb.AppendLine("            global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(cmd, 0);");
            sb.AppendLine("        }");
            return;
        }
        if (model.Kind == ParamBindingKind.AnonymousType)
        {
            sb.Append("            var p = CastAs(param, static () => new {");
            for (int i = 0; i < model.Members.Length; i++)
            {
                ParamMemberModel m = model.Members[i];
                if (i > 0) sb.Append(',');
                sb.Append($" {EscapeIdent(m.MemberName)} = default({m.TypeDisplayFq}){(m.IsReferenceType && !m.IsNullableAnnotatedRef ? "!" : "")}");
            }
            sb.AppendLine(" });");
        }
        else sb.AppendLine($"            var p = ({model.TypeDisplayFq})param;");

        sb.AppendLine("            int __orm_slot = 0;");
        foreach (ParamMemberModel m in model.Members)
        {
            string acc = "p." + EscapeIdent(m.MemberName);
            string pNameLit = SourceGenHelpers.EscapeStringLiteral("@" + m.CleanParamName);
            switch (m.Kind)
            {
                case ParamPropertyKind.Tvp:
                    string readerExpr = m.IsNullableValueType
                        ? $"{acc}.HasValue ? {m.TvpExtensionClassFq}.ToSqlDataReader({acc}.Value) : null"
                        : m.IsReferenceType ? $"{acc} is null ? null : {m.TvpExtensionClassFq}.ToSqlDataReader({acc})" : $"{m.TvpExtensionClassFq}.ToSqlDataReader({acc})";
                    sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.SetTvpParam(cmd, __orm_slot++, {pNameLit}, {SourceGenHelpers.EscapeStringLiteral(m.TvpTypeName!)}, {readerExpr}, ref tvpReaders);");
                    break;
                case ParamPropertyKind.InList:
                    string inExpr = m.IsNullableValueType
                        ? $"({acc}.HasValue ? (global::System.Collections.Generic.IEnumerable<{m.InElementFq}>){acc}.Value : null)"
                        : $"(global::System.Collections.Generic.IEnumerable<{m.InElementFq}>?){acc}";
                    sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.ExpandInClause(cmd, ref __orm_slot, {pNameLit}, {inExpr});");
                    break;
                case ParamPropertyKind.Vector:
                    string vecTail = m.HasExplicitDirection && m.Direction != ParamDirectionKind.Input ? $", (global::System.Data.ParameterDirection){(int)m.Direction}" : "";
                    sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.SetVectorParam(cmd, __orm_slot++, {pNameLit}, {acc}{vecTail});");
                    break;
                case ParamPropertyKind.Udt:
                    string udtLit = SourceGenHelpers.EscapeStringLiteral(m.UdtTypeName ?? m.NonNullTypeFq);
                    string udtTail = m.HasExplicitDirection && m.Direction != ParamDirectionKind.Input ? $", (global::System.Data.ParameterDirection){(int)m.Direction}" : "";
                    sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.SetUdtParam(cmd, __orm_slot++, {pNameLit}, {acc}, {udtLit}{udtTail});");
                    break;
                case ParamPropertyKind.TypedExplicit:
                    string tnLit = m.TvpTypeName is not null ? SourceGenHelpers.EscapeStringLiteral(m.TvpTypeName) : "null";
                    string hasScaleArg = m.HasExplicitScale ? ", hasScale: true" : "";
                    sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.SetTypedParam(cmd, __orm_slot++, {pNameLit}, {BuildBoxedTypedExpr(m, acc)}, (global::System.Data.SqlDbType){m.ExplicitDbType}, {(m.HasExplicitSize ? m.ExplicitSize : -1)}, (byte){(m.HasExplicitPrecision ? m.ExplicitPrecision : (byte)0)}, (byte){(m.HasExplicitScale ? m.ExplicitScale : (byte)0)}, (global::System.Data.ParameterDirection){(int)m.Direction}, {tnLit}{hasScaleArg});");
                    break;
                default:
                    EmitSetParamCall(sb, pNameLit, BuildAddParamValueExpr(m, acc), m);
                    break;
            }
        }
        sb.AppendLine("            global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(cmd, __orm_slot);");
        sb.AppendLine("        }");
    }

    private static string BuildBoxedTypedExpr(ParamMemberModel m, string acc)
    {
        if (m.Coercion != ParamCoercionKind.None)
        {
            return m.Coercion switch
            {
                ParamCoercionKind.HalfToFloat => m.IsNullableValueType
                    ? $"({acc}.HasValue ? (object)(float){acc}.Value : null)"
                    : $"(object)(float){acc}",
                ParamCoercionKind.CharArrayToString => $"(object?)CoerceCharArray({acc})",
                ParamCoercionKind.ReadOnlyMemoryByte or ParamCoercionKind.MemoryByte => m.IsNullableValueType
                    ? $"({acc}.HasValue ? (object)CoerceRomBytes({acc}.Value) : null)"
                    : $"(object)CoerceRomBytes({acc})",
                ParamCoercionKind.ArraySegmentByte => m.IsNullableValueType
                    ? $"({acc}.HasValue ? (object?)CoerceSegBytes({acc}.Value) : null)"
                    : $"(object?)CoerceSegBytes({acc})",
                _ => $"(object?){acc}"
            };
        }
        if (m.ScalarKind != ScalarKind.Enum)
        {
            string? cast = m.ScalarKind switch
            {
                ScalarKind.SByte => "short",
                ScalarKind.UInt16 => "int",
                ScalarKind.UInt32 => "long",
                ScalarKind.UInt64 => "decimal",
                _ => null
            };
            if (cast is null) return $"(object?){acc}";
            return m.IsNullableValueType
                ? $"({acc}.HasValue ? (object)(({cast}){acc}.Value) : null)"
                : $"(object)(({cast}){acc})";
        }
        if (m.ExplicitDbType is 3 or 10 or 11 or 12 or 18 or 22)
            return m.IsNullableValueType ? $"(object?)({acc}.HasValue ? {acc}.Value.ToString() : null)" : $"(object?){acc}.ToString()";
        return m.IsNullableValueType
            ? $"({acc}.HasValue ? (object)unchecked(({m.EnumUnderlyingNonNullFq}){acc}.Value) : null)"
            : $"(object)unchecked(({m.EnumUnderlyingNonNullFq}){acc})";
    }

    private static string BuildAddParamValueExpr(ParamMemberModel m, string acc)
    {
        if (m.Coercion != ParamCoercionKind.None)
        {
            return m.Coercion switch
            {
                ParamCoercionKind.HalfToFloat => m.IsNullableValueType
                    ? $"({acc}.HasValue ? (float?)(float){acc}.Value : (float?)null)"
                    : $"(float){acc}",
                ParamCoercionKind.CharArrayToString => $"CoerceCharArray({acc})",
                ParamCoercionKind.ReadOnlyMemoryByte or ParamCoercionKind.MemoryByte => m.IsNullableValueType
                    ? $"({acc}.HasValue ? CoerceRomBytes({acc}.Value) : (byte[]?)null)"
                    : $"CoerceRomBytes({acc})",
                ParamCoercionKind.ArraySegmentByte => m.IsNullableValueType
                    ? $"({acc}.HasValue ? CoerceSegBytes({acc}.Value) : (byte[]?)null)"
                    : $"CoerceSegBytes({acc})",
                _ => acc
            };
        }
        if (m.Kind == ParamPropertyKind.Enum)
        {
            string u = m.EnumUnderlyingNonNullFq!;
            return m.IsNullableValueType
                ? $"({acc}.HasValue ? ({u}?)unchecked(({u}){acc}.Value) : ({u}?)null)"
                : $"unchecked(({u}){acc})";
        }
        string? cast = m.ScalarKind switch { ScalarKind.SByte => "short", ScalarKind.UInt16 => "int", ScalarKind.UInt32 => "long", ScalarKind.UInt64 => "decimal", _ => null };
        if (cast is null) return acc;
        return m.IsNullableValueType ? $"({acc}.HasValue ? ({cast}?)(({cast}){acc}.Value) : ({cast}?)null)" : $"({cast}){acc}";
    }

    private static void EmitSetParamCall(StringBuilder sb, string pNameLit, string valExpr, ParamMemberModel m)
    {
        var args = new StringBuilder();
        if (m.HasExplicitSize && m.ScalarKind is ScalarKind.String or ScalarKind.ByteArray)
            args.Append($", size: {m.ExplicitSize}");
        if (m.HasExplicitPrecision && m.ScalarKind == ScalarKind.Decimal)
            args.Append($", precision: (byte){m.ExplicitPrecision}");
        if (m.HasExplicitScale && m.ScalarKind is ScalarKind.Decimal or ScalarKind.DateTime or ScalarKind.DateTimeOffset or ScalarKind.TimeOnly or ScalarKind.TimeSpan)
            args.Append($", scale: (byte){m.ExplicitScale}, hasScale: true");
        if (m.HasExplicitDirection)
            args.Append($", dir: (global::System.Data.ParameterDirection){(int)m.Direction}");
        sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.SetParam(cmd, __orm_slot++, {pNameLit}, {valExpr}{args});");
    }

    private static void EmitReadBackMethod(StringBuilder sb, ParamTypeModel model, int idx, Dictionary<string, string>? enumHelpers)
    {
        sb.AppendLine($"        private static void ReadBack_P{idx}(global::Microsoft.Data.SqlClient.SqlCommand cmd, object? param)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (param is null) return;");
        sb.AppendLine($"            var p = ({model.TypeDisplayFq})param;");
        sb.AppendLine("            int __pidx;");
        foreach (ParamMemberModel m in model.Members)
        {
            if (!m.CanReadBack) continue;
            string pNameLit = SourceGenHelpers.EscapeStringLiteral("@" + m.CleanParamName);
            string target = "p." + EscapeIdent(m.MemberName);
            sb.AppendLine($"            if ((__pidx = cmd.Parameters.IndexOf({pNameLit})) >= 0)");
            sb.AppendLine("            {");
            if (m.ScalarKind == ScalarKind.Enum)
            {
                sb.AppendLine("                object? __raw = cmd.Parameters[__pidx].Value;");
                if (enumHelpers is not null && enumHelpers.TryGetValue(m.NonNullTypeFq, out string? helperName))
                {
                    sb.AppendLine(m.IsNullableValueType
                        ? $"                {target} = (__raw is null || __raw is global::System.DBNull) ? null : ConvertScalar_{helperName}(__raw);"
                        : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : ConvertScalar_{helperName}(__raw);");
                }
                else
                {
                    sb.AppendLine(m.IsNullableValueType
                        ? $"                {target} = global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{m.TypeDisplayFq}>(__raw);"
                        : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{m.NonNullTypeFq}>(__raw);");
                }
            }
            else if (m.ScalarKind == ScalarKind.SqlUdt && !m.IsNullableValueType && !m.IsNullableAnnotatedRef)
            {
                string udtNull = OrmMaterializerFastEmitter.BuildUdtDbNullExpr(m.NonNullTypeFq, m.UdtNullFallback, "__ur");
                sb.AppendLine("                object? __raw = cmd.Parameters[__pidx].Value;");
                sb.AppendLine($"                {target} = (__raw is null || __raw is global::System.DBNull) ? {udtNull} : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{m.NonNullTypeFq}>(__raw);");
            }
            else if (m.Coercion != ParamCoercionKind.None)
            {
                sb.AppendLine("                object? __raw = cmd.Parameters[__pidx].Value;");
                EmitCoercedReadBack(sb, target, m);
            }
            else
            {
                string bang = m.IsReferenceType && !m.IsNullableAnnotatedRef ? "!" : string.Empty;
                sb.AppendLine($"                {target} = global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{m.TypeDisplayFq}>(cmd.Parameters[__pidx].Value){bang};");
            }
            sb.AppendLine("            }");
        }
        sb.AppendLine("        }");
    }

    private static bool TryAnalyzeSpecialParamScalar(ITypeSymbol core, out ScalarKind scalarKind, out ParamCoercionKind coercion)
    {
        if (core is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Char })
        {
            scalarKind = ScalarKind.String;
            coercion = ParamCoercionKind.CharArrayToString;
            return true;
        }

        if (core is INamedTypeSymbol named)
        {
            string fullMeta = OrmTypeAnalyzer.GetMetadataFullName(named.OriginalDefinition);
            if (fullMeta == "System.Half")
            {
                scalarKind = ScalarKind.Single;
                coercion = ParamCoercionKind.HalfToFloat;
                return true;
            }
            if (named.TypeArguments.Length == 1 && named.TypeArguments[0].SpecialType == SpecialType.System_Byte)
            {
                switch (fullMeta)
                {
                    case "System.ReadOnlyMemory":
                        scalarKind = ScalarKind.ByteArray;
                        coercion = ParamCoercionKind.ReadOnlyMemoryByte;
                        return true;
                    case "System.Memory":
                        scalarKind = ScalarKind.ByteArray;
                        coercion = ParamCoercionKind.MemoryByte;
                        return true;
                    case "System.ArraySegment":
                        scalarKind = ScalarKind.ByteArray;
                        coercion = ParamCoercionKind.ArraySegmentByte;
                        return true;
                }
            }
        }

        scalarKind = default;
        coercion = ParamCoercionKind.None;
        return false;
    }

    private static void EmitCoercedReadBack(StringBuilder sb, string target, ParamMemberModel m)
    {
        switch (m.Coercion)
        {
            case ParamCoercionKind.HalfToFloat:
                sb.AppendLine(m.IsNullableValueType
                    ? $"                {target} = (__raw is null || __raw is global::System.DBNull) ? (global::System.Half?)null : (global::System.Half)global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<float>(__raw);"
                    : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : (global::System.Half)global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<float>(__raw);");
                break;
            case ParamCoercionKind.CharArrayToString:
                string bang = !m.IsNullableAnnotatedRef ? "!" : string.Empty;
                sb.AppendLine($"                {target} = ((__raw is null || __raw is global::System.DBNull) ? null : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<string>(__raw)?.ToCharArray()){bang};");
                break;
            case ParamCoercionKind.ReadOnlyMemoryByte:
                sb.AppendLine(m.IsNullableValueType
                    ? $"                {target} = (__raw is null || __raw is global::System.DBNull) ? (global::System.ReadOnlyMemory<byte>?)null : new global::System.ReadOnlyMemory<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));"
                    : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : new global::System.ReadOnlyMemory<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));");
                break;
            case ParamCoercionKind.MemoryByte:
                sb.AppendLine(m.IsNullableValueType
                    ? $"                {target} = (__raw is null || __raw is global::System.DBNull) ? (global::System.Memory<byte>?)null : new global::System.Memory<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));"
                    : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : new global::System.Memory<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));");
                break;
            case ParamCoercionKind.ArraySegmentByte:
                sb.AppendLine(m.IsNullableValueType
                    ? $"                {target} = (__raw is null || __raw is global::System.DBNull) ? (global::System.ArraySegment<byte>?)null : new global::System.ArraySegment<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));"
                    : $"                {target} = (__raw is null || __raw is global::System.DBNull) ? default : new global::System.ArraySegment<byte>(global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<byte[]>(__raw));");
                break;
        }
    }

    private static bool TryGetInListElementFq(ITypeSymbol elem, out string? inElemFq)
    {
        inElemFq = elem.SpecialType switch
        {
            SpecialType.System_Int32 => "int", SpecialType.System_Int64 => "long", SpecialType.System_Int16 => "short",
            SpecialType.System_Byte => "byte", SpecialType.System_String => "string?", SpecialType.System_Decimal => "decimal",
            _ => elem is INamedTypeSymbol n && OrmTypeAnalyzer.GetMetadataFullName(n) == "System.Guid" ? "global::System.Guid" : null
        };
        return inElemFq is not null;
    }

    private static string MapEnumUnderlyingForParam(string underFq) => underFq switch
    {
        "sbyte" => "short", "ushort" => "int", "uint" => "long", "ulong" => "decimal", _ => underFq
    };

    private static string? ResolveUdtSqlName(INamedTypeSymbol? udt)
    {
        if (udt is null) return null;
        AttributeData? a = SourceGenHelpers.FindAttribute(udt, OrmTypeAnalyzer.SqlUdtAttr)
            ?? SourceGenHelpers.FindAttribute(udt, OrmTypeAnalyzer.SqlUserDefinedTypeAttr);
        if (a is not null)
            foreach (KeyValuePair<string, TypedConstant> kv in a.NamedArguments)
                if (kv.Key is "SqlName" or "Name" && kv.Value.Value is string s && !string.IsNullOrWhiteSpace(s)) return s;
        return udt.Name;
    }

    private static bool ImplementsNonGenericEnumerable(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol) return true;
        if (type is INamedTypeSymbol named)
        {
            if (OrmTypeAnalyzer.GetMetadataFullName(named) == "System.Collections.IEnumerable") return true;
            foreach (INamedTypeSymbol iface in named.AllInterfaces)
                if (OrmTypeAnalyzer.GetMetadataFullName(iface) == "System.Collections.IEnumerable") return true;
        }
        return false;
    }

    private static bool ImplementsStringObjectDictionary(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named) return false;
        return IsStringObjectDictInterface(named) || named.AllInterfaces.Any(IsStringObjectDictInterface);
    }

    private static bool IsStringObjectDictInterface(INamedTypeSymbol iface)
        => iface.IsGenericType && iface.TypeArguments.Length == 2 &&
           iface.TypeArguments[0].SpecialType == SpecialType.System_String &&
           iface.TypeArguments[1].SpecialType == SpecialType.System_Object &&
           OrmTypeAnalyzer.GetMetadataFullName(iface.OriginalDefinition) is "System.Collections.Generic.IDictionary" or "System.Collections.Generic.IReadOnlyDictionary";

    private static bool IsOrInherits(ITypeSymbol type, string metadataFullName)
    {
        for (INamedTypeSymbol? cur = type as INamedTypeSymbol; cur is not null; cur = cur.BaseType)
            if (OrmTypeAnalyzer.GetMetadataFullName(cur) == metadataFullName) return true;
        return false;
    }

    internal static string EscapeIdent(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
