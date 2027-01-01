using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

internal static class OrmTypeAnalyzer
{
    internal const string SqlMapAttr = "Morion.SqlClient.SqlMapAttribute";
    internal const string SqlConstructorAttr = "Morion.SqlClient.SqlConstructorAttribute";
    internal const string SqlParamAttr = "Morion.SqlClient.SqlParamAttribute";
    internal const string SqlAotAttr = "Morion.SqlClient.MorionSqlAotAttribute";
    internal const string SqlRowSourceAttr = "Morion.SqlClient.SqlRowSourceAttribute";
    internal const string SqlColumnAttr = "Morion.SqlClient.SqlColumnAttribute";
    internal const string SqlColumnIgnoreAttr = "Morion.SqlClient.SqlColumnIgnoreAttribute";
    internal const string SqlUdtAttr = "Morion.SqlClient.SqlUdtAttribute";
    internal const string SqlUserDefinedTypeAttr = "Microsoft.SqlServer.Server.SqlUserDefinedTypeAttribute";
    private const string SetsRequiredMembersAttr = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";

    internal static readonly SymbolDisplayFormat FqNullableFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier |
            SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    internal static bool ContainsTypeParameter(ITypeSymbol type)
    {
        if (type is ITypeParameterSymbol or IPointerTypeSymbol) return true;
        if (type is IArrayTypeSymbol arr) return ContainsTypeParameter(arr.ElementType);
        if (type is not INamedTypeSymbol named) return false;
        if (named.IsTupleType) return named.TupleElements.Any(e => ContainsTypeParameter(e.Type));
        for (INamedTypeSymbol? cur = named; cur is not null; cur = cur.ContainingType)
            if (cur.TypeArguments.Any(ContainsTypeParameter)) return true;
        return false;
    }

    internal static bool IsAccessibleFromInterceptors(ITypeSymbol type, Compilation compilation, out string reason, bool allowAnonymousRoot = false)
    {
        if (type is IArrayTypeSymbol arr) return IsAccessibleFromInterceptors(arr.ElementType, compilation, out reason);
        if (type is not INamedTypeSymbol named) { reason = $"type '{type.ToDisplayString()}' is not supported"; return false; }
        if (named.IsTupleType)
        {
            foreach (IFieldSymbol elem in named.TupleElements)
                if (!IsAccessibleFromInterceptors(elem.Type, compilation, out reason)) return false;
            reason = string.Empty;
            return true;
        }
        if (named.IsAnonymousType)
        {
            if (!allowAnonymousRoot)
            {
                reason = $"anonymous type '{named.ToDisplayString()}' cannot be referenced in generated interceptor signatures or result types";
                return false;
            }
            foreach (IPropertySymbol prop in named.GetMembers().OfType<IPropertySymbol>())
            {
                if (prop.IsStatic || prop.IsIndexer) continue;
                if (!IsAccessibleFromInterceptors(prop.Type, compilation, out reason)) return false;
            }
            reason = string.Empty;
            return true;
        }
        for (INamedTypeSymbol? cur = named; cur is not null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal) { reason = $"file-local type '{cur.Name}' is inaccessible from generated interceptors"; return false; }
            if (cur.IsAnonymousType)
            {
                reason = $"anonymous type '{cur.ToDisplayString()}' cannot be referenced in generated interceptor signatures";
                return false;
            }
            if (!compilation.IsSymbolAccessibleWithin(cur, compilation.Assembly))
            {
                reason = $"type '{cur.ToDisplayString()}' is not accessible from assembly '{compilation.AssemblyName}'";
                return false;
            }
            foreach (ITypeSymbol arg in cur.TypeArguments)
                if (!IsAccessibleFromInterceptors(arg, compilation, out reason)) return false;
        }
        reason = string.Empty;
        return true;
    }

    internal static bool TryAnalyzeScalar(ITypeSymbol type, out ResultScalarModel? scalar, bool allowObject = false, Compilation? compilation = null)
    {
        ITypeSymbol core = SourceGenHelpers.UnwrapNullable(type, out bool isNullableVal);
        bool isNullableRef = !type.IsValueType && type.NullableAnnotation == NullableAnnotation.Annotated;
        bool isObliviousRef = !type.IsValueType && type.NullableAnnotation == NullableAnnotation.None;
        string nonNullFq = core.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(FqNullableFormat);

        if (allowObject && core.SpecialType == SpecialType.System_Object)
        {
            scalar = new ResultScalarModel(ScalarKind.Object, "object", false, isNullableRef, null, EquatableArray<string>.Empty, isObliviousRef);
            return true;
        }

        ScalarKind? kind = core.SpecialType switch
        {
            SpecialType.System_Boolean => ScalarKind.Bool, SpecialType.System_Byte => ScalarKind.Byte,
            SpecialType.System_SByte => ScalarKind.SByte, SpecialType.System_Int16 => ScalarKind.Int16,
            SpecialType.System_UInt16 => ScalarKind.UInt16, SpecialType.System_Int32 => ScalarKind.Int32,
            SpecialType.System_UInt32 => ScalarKind.UInt32, SpecialType.System_Int64 => ScalarKind.Int64,
            SpecialType.System_UInt64 => ScalarKind.UInt64, SpecialType.System_Single => ScalarKind.Single,
            SpecialType.System_Double => ScalarKind.Double, SpecialType.System_Decimal => ScalarKind.Decimal,
            SpecialType.System_String => ScalarKind.String, SpecialType.System_Char => ScalarKind.Char,
            SpecialType.System_DateTime => ScalarKind.DateTime, _ => null
        };
        if (kind.HasValue)
        {
            scalar = new ResultScalarModel(kind.Value, nonNullFq, isNullableVal, isNullableRef, null, EquatableArray<string>.Empty, isObliviousRef);
            return true;
        }
        if (core is IArrayTypeSymbol arr && arr.Rank == 1 && arr.ElementType.SpecialType == SpecialType.System_Byte)
        {
            scalar = new ResultScalarModel(ScalarKind.ByteArray, "byte[]", false, isNullableRef, null, EquatableArray<string>.Empty, isObliviousRef);
            return true;
        }
        if (core is INamedTypeSymbol named)
        {
            if (named.TypeKind == TypeKind.Enum)
            {
                var names = new List<string>();
                foreach (ISymbol m in named.GetMembers())
                    if (m is IFieldSymbol f && !f.IsImplicitlyDeclared && f.IsConst && f.HasConstantValue) names.Add(f.Name);
                string underFq = named.EnumUnderlyingType?.ToDisplayString(FqNullableFormat) ?? "int";
                scalar = new ResultScalarModel(ScalarKind.Enum, nonNullFq, isNullableVal, false, underFq, EquatableArray<string>.FromList(names));
                return true;
            }
            string fullMeta = GetMetadataFullName(named);
            ScalarKind? wellKnown = fullMeta switch
            {
                "System.Guid" => ScalarKind.Guid, "System.DateTimeOffset" => ScalarKind.DateTimeOffset,
                "System.DateOnly" => ScalarKind.DateOnly, "System.TimeOnly" => ScalarKind.TimeOnly,
                "System.TimeSpan" => ScalarKind.TimeSpan, "Microsoft.Data.SqlTypes.SqlJson" => ScalarKind.SqlJson,
                "System.Data.SqlTypes.SqlXml" => ScalarKind.SqlXml, _ => null
            };
            if (wellKnown.HasValue)
            {
                scalar = new ResultScalarModel(wellKnown.Value, nonNullFq, isNullableVal, isNullableRef, null, EquatableArray<string>.Empty, isObliviousRef);
                return true;
            }
            if (fullMeta == "Microsoft.Data.SqlTypes.SqlVector" && named.TypeArguments.Length == 1)
            {
                ITypeSymbol vecElem = named.TypeArguments[0];
                if (vecElem.SpecialType == SpecialType.System_Single)
                {
                    scalar = new ResultScalarModel(ScalarKind.SqlVectorFloat, nonNullFq, isNullableVal, false, null, EquatableArray<string>.Empty);
                    return true;
                }
                if (vecElem is INamedTypeSymbol hn && GetMetadataFullName(hn) == "System.Half")
                {
                    scalar = new ResultScalarModel(ScalarKind.SqlVectorHalf, nonNullFq, isNullableVal, false, null, EquatableArray<string>.Empty);
                    return true;
                }
            }
            if (SourceGenHelpers.HasAttribute(named, SqlUdtAttr) || SourceGenHelpers.HasAttribute(named, SqlUserDefinedTypeAttr))
            {
                UdtNullFallbackKind udtNullKind;
                if (compilation is not null && SourceGenHelpers.HasAccessibleStaticNullMember(named, compilation))
                {
                    udtNullKind = UdtNullFallbackKind.StaticNullMember;
                }
                else if (named.IsValueType)
                {
                    udtNullKind = UdtNullFallbackKind.RegistryValueType;
                }
                else if (named.AllInterfaces.Any(static i => GetMetadataFullName(i) == "System.Data.SqlTypes.INullable"))
                {
                    udtNullKind = UdtNullFallbackKind.RegistryReferenceINullable;
                }
                else
                {
                    udtNullKind = UdtNullFallbackKind.Default;
                }
                scalar = new ResultScalarModel(ScalarKind.SqlUdt, nonNullFq, isNullableVal, isNullableRef, null, EquatableArray<string>.Empty, isObliviousRef, udtNullKind);
                return true;
            }
        }
        scalar = null;
        return false;
    }

    internal static ResultTypeModel? AnalyzeResultType(
        ITypeSymbol type, Compilation compilation, LocationInfo location, bool scalarOnly, bool isSqlMapAttribute, out OrmDiagnosticItem? error)
    {
        error = null;
        string display = type.ToDisplayString(FqNullableFormat);
        string errId = isSqlMapAttribute ? "MSQL006" : "MSQL005";

        if (!IsAccessibleFromInterceptors(type, compilation, out string accessReason))
        {
            error = new OrmDiagnosticItem(errId, location, display, accessReason);
            return null;
        }
        if (type.IsRefLikeType)
        {
            error = new OrmDiagnosticItem(errId, location, display, "ref struct result types are not supported");
            return null;
        }
        if (TryAnalyzeScalar(type, out ResultScalarModel? scalar, allowObject: true, compilation: compilation))
        {
            return new ResultTypeModel(
                display, display, MakeSafeTypeKey(display), ResultShapeKind.Scalar, scalar,
                EquatableArray<ResultMemberModel>.Empty, EquatableArray<CtorParamModel>.Empty,
                EquatableArray<ResultMemberModel>.Empty, EquatableArray<ResultMemberModel>.Empty, type.IsValueType);
        }
        if (scalarOnly)
        {
            error = new OrmDiagnosticItem(errId, location, display, "ExecuteScalar<T> requires a supported SQL scalar or enum type");
            return null;
        }
        ITypeSymbol coreType = SourceGenHelpers.UnwrapNullable(type, out bool isNullableStruct);
        if (coreType is INamedTypeSymbol tupleNamed && tupleNamed.IsTupleType)
        {
            var elems = new List<ResultMemberModel>(tupleNamed.TupleElements.Length);
            foreach (IFieldSymbol elem in tupleNamed.TupleElements)
            {
                if (!TryAnalyzeScalar(elem.Type, out ResultScalarModel? elemScalar, allowObject: true, compilation: compilation))
                {
                    error = new OrmDiagnosticItem(errId, location, display, $"tuple element '{elem.Name}' of type '{elem.Type.ToDisplayString()}' is not a supported SQL scalar type");
                    return null;
                }
                elems.Add(new ResultMemberModel(elem.Name, elem.Name, true, false, false, elem.Type.ToDisplayString(FqNullableFormat), elemScalar!.Value));
            }
            return new ResultTypeModel(
                display, display, MakeSafeTypeKey(display), ResultShapeKind.Tuple, null,
                EquatableArray<ResultMemberModel>.FromList(elems), EquatableArray<CtorParamModel>.Empty,
                EquatableArray<ResultMemberModel>.Empty, EquatableArray<ResultMemberModel>.Empty, true);
        }
        if (coreType is not INamedTypeSymbol named || named.IsAbstract || named.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            error = new OrmDiagnosticItem(errId, location, display, "result type must be a supported scalar, ValueTuple, or non-abstract class/struct");
            return null;
        }
        if (isSqlMapAttribute && named.IsGenericType)
        {
            error = new OrmDiagnosticItem("MSQL006", location, display, "[SqlMap] cannot be applied to an open generic type");
            return null;
        }
        string nonNullDisplay = named.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(FqNullableFormat);
        string returnDisplay = isNullableStruct ? nonNullDisplay + "?" : nonNullDisplay;
        return AnalyzeObjectResultType(named, returnDisplay, nonNullDisplay, compilation, location, errId, out error);
    }

    private static ResultTypeModel? AnalyzeObjectResultType(
        INamedTypeSymbol named, string returnDisplay, string constructDisplay, Compilation compilation, LocationInfo location, string defaultErrId, out OrmDiagnosticItem? error)
    {
        error = null;
        string nonNullDisplay = constructDisplay;
        var exactMembers = new Dictionary<string, ISymbol>(StringComparer.Ordinal);
        var writableMap = new Dictionary<string, ResultMemberModel>(StringComparer.Ordinal);
        var writableOrder = new List<string>();
        HashSet<string>? exactReadOnlyMembers = null;
        List<string>? ignoredRequiredMembers = null;

        foreach (INamedTypeSymbol layer in GetHierarchyBaseToDerived(named))
        {
            foreach (ISymbol member in layer.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared) continue;
                ITypeSymbol memberType;
                bool isField, isRequired, isInit;
                if (member is IPropertySymbol prop && !prop.IsIndexer)
                {
                    exactMembers[prop.Name] = prop;
                    if (HasEffectiveAttribute(prop, SqlColumnIgnoreAttr))
                    {
                        writableMap.Remove(prop.Name);
                        writableOrder.Remove(prop.Name);
                        exactReadOnlyMembers?.Remove(prop.Name);
                        if (prop.IsRequired)
                        {
                            ignoredRequiredMembers ??= new List<string>();
                            if (!ignoredRequiredMembers.Contains(prop.Name)) ignoredRequiredMembers.Add(prop.Name);
                        }
                        continue;
                    }
                    IMethodSymbol? setter = GetEffectiveSetter(prop);
                    if (setter is null || !compilation.IsSymbolAccessibleWithin(setter, compilation.Assembly))
                    {
                        writableMap.Remove(prop.Name);
                        writableOrder.Remove(prop.Name);
                        if (prop.GetMethod is not null && compilation.IsSymbolAccessibleWithin(prop.GetMethod, compilation.Assembly) && TryAnalyzeScalar(prop.Type, out _, compilation: compilation))
                        {
                            exactReadOnlyMembers ??= new HashSet<string>(StringComparer.Ordinal);
                            exactReadOnlyMembers.Add(prop.Name);
                        }
                        else
                        {
                            exactReadOnlyMembers?.Remove(prop.Name);
                        }
                        continue;
                    }
                    memberType = prop.Type; isField = false; isRequired = prop.IsRequired; isInit = setter.IsInitOnly;
                }
                else if (member is IFieldSymbol field && !field.IsConst)
                {
                    bool fieldAccessible = compilation.IsSymbolAccessibleWithin(field, compilation.Assembly);
                    if (SourceGenHelpers.HasAttribute(field, SqlColumnIgnoreAttr))
                    {
                        writableMap.Remove(field.Name);
                        writableOrder.Remove(field.Name);
                        exactReadOnlyMembers?.Remove(field.Name);
                        if (fieldAccessible)
                            exactMembers[field.Name] = field;
                        else
                            exactMembers.Remove(field.Name);
                        if (field.IsRequired)
                        {
                            ignoredRequiredMembers ??= new List<string>();
                            if (!ignoredRequiredMembers.Contains(field.Name)) ignoredRequiredMembers.Add(field.Name);
                        }
                        continue;
                    }
                    if (!fieldAccessible)
                    {
                        writableMap.Remove(field.Name);
                        writableOrder.Remove(field.Name);
                        exactReadOnlyMembers?.Remove(field.Name);
                        exactMembers.Remove(field.Name);
                        continue;
                    }
                    if (field.IsReadOnly)
                    {
                        writableMap.Remove(field.Name);
                        writableOrder.Remove(field.Name);
                        if (TryAnalyzeScalar(field.Type, out _, compilation: compilation))
                        {
                            exactMembers[field.Name] = field;
                            exactReadOnlyMembers ??= new HashSet<string>(StringComparer.Ordinal);
                            exactReadOnlyMembers.Add(field.Name);
                        }
                        else
                        {
                            exactReadOnlyMembers?.Remove(field.Name);
                            exactMembers.Remove(field.Name);
                        }
                        continue;
                    }
                    memberType = field.Type; isField = true; isRequired = field.IsRequired; isInit = false;
                }
                else continue;

                bool hasColAttr = HasEffectiveAttribute(member, SqlColumnAttr);
                if (!TryAnalyzeScalar(memberType, out ResultScalarModel? scalar, compilation: compilation))
                {
                    writableMap.Remove(member.Name);
                    writableOrder.Remove(member.Name);
                    exactReadOnlyMembers?.Remove(member.Name);
                    if (isField)
                        exactMembers.Remove(member.Name);
                    if (hasColAttr || isRequired)
                    {
                        error = new OrmDiagnosticItem(hasColAttr ? "MSQL006" : defaultErrId, location, nonNullDisplay,
                            $"member '{member.Name}' of type '{memberType.ToDisplayString()}' is not a supported SQL column type");
                        return null;
                    }
                    continue;
                }
                if (isField)
                    exactMembers[member.Name] = member;
                ignoredRequiredMembers?.Remove(member.Name);
                exactReadOnlyMembers?.Remove(member.Name);
                var model = new ResultMemberModel(member.Name, GetColumnName(member, null), isField, isRequired, isInit, memberType.ToDisplayString(FqNullableFormat), scalar!.Value);
                if (!writableMap.ContainsKey(member.Name)) writableOrder.Add(member.Name);
                writableMap[member.Name] = model;
            }
        }

        var memberLookup = new Dictionary<string, ISymbol>(exactMembers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (ISymbol sym in exactMembers.Values)
        {
            if (sym is IPropertySymbol)
            {
                memberLookup[sym.Name] = sym;
            }
        }
        foreach (ISymbol sym in exactMembers.Values)
        {
            if (sym is IFieldSymbol && !memberLookup.ContainsKey(sym.Name))
            {
                memberLookup[sym.Name] = sym;
            }
        }

        HashSet<string>? readOnlyMembers = exactReadOnlyMembers is { Count: > 0 }
            ? new HashSet<string>(exactReadOnlyMembers, StringComparer.OrdinalIgnoreCase)
            : null;

        if (!TrySelectConstructor(named, compilation, writableMap.Count > 0, readOnlyMembers, memberLookup, location, nonNullDisplay, defaultErrId,
                out List<CtorParamModel> ctorParams, out bool setsRequiredMembers, out error))
            return null;

        if (!setsRequiredMembers && ignoredRequiredMembers is { Count: > 0 })
        {
            error = new OrmDiagnosticItem("MSQL006", location, nonNullDisplay,
                $"required member '{ignoredRequiredMembers[0]}' cannot be marked with [SqlColumnIgnore] unless a selected constructor has [SetsRequiredMembers]");
            return null;
        }

        var ctorNames = new HashSet<string>(ctorParams.Select(c => c.ParamName), StringComparer.OrdinalIgnoreCase);
        var initReq = new List<ResultMemberModel>();
        var settable = new List<ResultMemberModel>();
        foreach (string key in writableOrder)
        {
            if (!writableMap.TryGetValue(key, out ResultMemberModel m)) continue;
            bool covered = ctorNames.Contains(m.MemberName);
            if (m.IsRequired || m.IsInitOnly)
            {
                if (!covered || (m.IsRequired && !setsRequiredMembers)) initReq.Add(m);
            }
            else if (!covered) settable.Add(m);
        }

        return new ResultTypeModel(
            returnDisplay, returnDisplay, MakeSafeTypeKey(returnDisplay), ResultShapeKind.Object, null,
            EquatableArray<ResultMemberModel>.Empty, EquatableArray<CtorParamModel>.FromList(ctorParams),
            EquatableArray<ResultMemberModel>.FromList(initReq), EquatableArray<ResultMemberModel>.FromList(settable), named.IsValueType, constructDisplay);
    }

    private static bool TrySelectConstructor(
        INamedTypeSymbol named, Compilation compilation, bool hasWritableMembers, HashSet<string>? readOnlyMembers,
        Dictionary<string, ISymbol> memberLookup,
        LocationInfo location, string display, string defaultErrId,
        out List<CtorParamModel> ctorParams, out bool setsRequiredMembers, out OrmDiagnosticItem? error)
    {
        ctorParams = new List<CtorParamModel>();
        setsRequiredMembers = false;
        error = null;
        var marked = new List<IMethodSymbol>();
        IMethodSymbol? explicitParameterless = null;
        bool hasInaccessibleExplicitParameterless = false;
        var parameterized = new List<IMethodSymbol>();

        foreach (IMethodSymbol ctor in named.InstanceConstructors)
        {
            if (SourceGenHelpers.HasAttribute(ctor, SqlConstructorAttr)) { marked.Add(ctor); continue; }
            if (!compilation.IsSymbolAccessibleWithin(ctor, compilation.Assembly))
            {
                if (!ctor.IsImplicitlyDeclared && ctor.Parameters.Length == 0)
                    hasInaccessibleExplicitParameterless = true;
                continue;
            }
            if (ctor.Parameters.Length == 0)
            {
                if (!ctor.IsImplicitlyDeclared || !named.IsValueType) explicitParameterless = ctor;
            }
            else if (!(named.IsRecord && ctor.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, named)))
                parameterized.Add(ctor);
        }

        if (marked.Count > 1) { error = new OrmDiagnosticItem("MSQL006", location, display, "multiple constructors marked with [SqlConstructor]"); return false; }
        if (marked.Count == 1)
        {
            IMethodSymbol chosen = marked[0];
            if (!compilation.IsSymbolAccessibleWithin(chosen, compilation.Assembly))
            { error = new OrmDiagnosticItem("MSQL006", location, display, "constructor marked with [SqlConstructor] is not accessible"); return false; }
            if (!TryExtractCtorParams(chosen, memberLookup, compilation, out ctorParams, out string? paramErr))
            { error = new OrmDiagnosticItem("MSQL006", location, display, paramErr!); return false; }
            setsRequiredMembers = SourceGenHelpers.HasAttribute(chosen, SetsRequiredMembersAttr);
            return true;
        }
        parameterized.Sort(static (a, b) => b.Parameters.Length.CompareTo(a.Parameters.Length));
        if (explicitParameterless is not null)
        {
            if (!hasWritableMembers && readOnlyMembers is { Count: > 0 })
            {
                foreach (IMethodSymbol cand in parameterized)
                {
                    if (TryExtractCtorParams(cand, memberLookup, compilation, out List<CtorParamModel> extracted, out _))
                    {
                        bool coversReadOnly = false;
                        for (int i = 0; i < extracted.Count; i++)
                        {
                            if (readOnlyMembers.Contains(extracted[i].ParamName))
                            {
                                coversReadOnly = true;
                                break;
                            }
                        }
                        if (coversReadOnly)
                        {
                            ctorParams = extracted;
                            setsRequiredMembers = SourceGenHelpers.HasAttribute(cand, SetsRequiredMembersAttr);
                            return true;
                        }
                    }
                }
            }
            setsRequiredMembers = SourceGenHelpers.HasAttribute(explicitParameterless, SetsRequiredMembersAttr);
            return true;
        }

        bool canUseImplicitStructCtor = named.IsValueType && !hasInaccessibleExplicitParameterless;
        if (canUseImplicitStructCtor && parameterized.Count > 0)
        {
            IMethodSymbol? chosenPrimary = null;
            List<CtorParamModel>? chosenParams = null;
            foreach (IMethodSymbol cand in parameterized)
            {
                bool isPrimaryOrPositional = IsPrimaryOrPositionalStructCtor(named, cand);
                bool hasDefaults = cand.Parameters.Any(static p => p.HasExplicitDefaultValue);
                if (!isPrimaryOrPositional && !hasDefaults)
                {
                    continue;
                }
                if (!TryExtractCtorParams(cand, memberLookup, compilation, out List<CtorParamModel> extracted, out _))
                {
                    continue;
                }
                bool allMatched = true;
                for (int i = 0; i < extracted.Count; i++)
                {
                    if (!extracted[i].IsIgnored && !memberLookup.ContainsKey(extracted[i].ParamName))
                    {
                        allMatched = false;
                        break;
                    }
                }
                if (!allMatched)
                {
                    continue;
                }
                if (isPrimaryOrPositional)
                {
                    chosenPrimary = cand;
                    chosenParams = extracted;
                    break;
                }
                if (chosenPrimary is null)
                {
                    chosenPrimary = cand;
                    chosenParams = extracted;
                }
            }
            if (chosenPrimary is not null && chosenParams is not null)
            {
                ctorParams = chosenParams;
                setsRequiredMembers = SourceGenHelpers.HasAttribute(chosenPrimary, SetsRequiredMembersAttr);
                return true;
            }
        }
        if (canUseImplicitStructCtor && hasWritableMembers && (readOnlyMembers is null || readOnlyMembers.Count == 0))
            return true;

        if (canUseImplicitStructCtor && hasWritableMembers && readOnlyMembers is { Count: > 0 })
        {
            foreach (IMethodSymbol cand in parameterized)
            {
                if (TryExtractCtorParams(cand, memberLookup, compilation, out List<CtorParamModel> extracted, out _))
                {
                    bool coversReadOnly = false;
                    for (int i = 0; i < extracted.Count; i++)
                    {
                        if (readOnlyMembers.Contains(extracted[i].ParamName))
                        {
                            coversReadOnly = true;
                            break;
                        }
                    }
                    if (coversReadOnly)
                    {
                        ctorParams = extracted;
                        setsRequiredMembers = SourceGenHelpers.HasAttribute(cand, SetsRequiredMembersAttr);
                        return true;
                    }
                }
            }
            return true;
        }

        foreach (IMethodSymbol cand in parameterized)
        {
            if (TryExtractCtorParams(cand, memberLookup, compilation, out List<CtorParamModel> extracted, out _))
            {
                ctorParams = extracted;
                setsRequiredMembers = SourceGenHelpers.HasAttribute(cand, SetsRequiredMembersAttr);
                return true;
            }
        }
        if (canUseImplicitStructCtor) return true;
        error = new OrmDiagnosticItem(defaultErrId, location, display, "no accessible parameterless or compatible parameterized constructor found");
        return false;
    }

    private static bool TryExtractCtorParams(
        IMethodSymbol ctor, Dictionary<string, ISymbol> memberLookup, Compilation compilation, out List<CtorParamModel> result, out string? error)
    {
        result = new List<CtorParamModel>(ctor.Parameters.Length);
        error = null;
        foreach (IParameterSymbol p in ctor.Parameters)
        {
            if (p.RefKind != RefKind.None || !TryAnalyzeScalar(p.Type, out ResultScalarModel? scalar, compilation: compilation))
            {
                error = $"constructor parameter '{p.Name}' of type '{p.Type.ToDisplayString()}' is not supported";
                return false;
            }
            memberLookup.TryGetValue(p.Name, out ISymbol? pairedMember);
            bool ignored = SourceGenHelpers.HasAttribute(p, SqlColumnIgnoreAttr)
                || (pairedMember is not null && HasEffectiveAttribute(pairedMember, SqlColumnIgnoreAttr));
            if (ignored && !p.HasExplicitDefaultValue)
            {
                error = $"constructor parameter '{p.Name}' cannot be marked with [SqlColumnIgnore] unless it has an explicit default value";
                return false;
            }
            string? defExpr = p.HasExplicitDefaultValue ? FormatDefaultValue(p) : null;
            result.Add(new CtorParamModel(p.Name, GetColumnName(p, pairedMember), p.Type.ToDisplayString(FqNullableFormat), scalar!.Value, p.HasExplicitDefaultValue, defExpr, ignored));
        }
        return true;
    }

    internal static List<INamedTypeSymbol> GetHierarchyBaseToDerived(INamedTypeSymbol type)
    {
        var list = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? cur = type; cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); cur = cur.BaseType)
            list.Add(cur);
        list.Reverse();
        return list;
    }

    internal static IMethodSymbol? GetEffectiveSetter(IPropertySymbol prop)
    {
        for (IPropertySymbol? cur = prop; cur is not null; cur = cur.OverriddenProperty)
            if (cur.SetMethod is not null) return cur.SetMethod;
        return null;
    }

    private static bool IsPrimaryOrPositionalStructCtor(INamedTypeSymbol named, IMethodSymbol ctor)
    {
        foreach (SyntaxReference ctorRef in ctor.DeclaringSyntaxReferences)
        {
            if (ctorRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax)
            {
                return false;
            }
        }
        foreach (SyntaxReference syntaxRef in named.DeclaringSyntaxReferences)
        {
            SyntaxNode node = syntaxRef.GetSyntax();
            Microsoft.CodeAnalysis.CSharp.Syntax.ParameterListSyntax? paramList = node switch
            {
                Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax s => s.ParameterList,
                Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax r => r.ParameterList,
                _ => null
            };
            if (paramList is { Parameters.Count: > 0 } && paramList.Parameters.Count == ctor.Parameters.Length)
            {
                bool namesMatch = true;
                for (int i = 0; i < paramList.Parameters.Count; i++)
                {
                    if (!string.Equals(paramList.Parameters[i].Identifier.ValueText, ctor.Parameters[i].Name, StringComparison.Ordinal))
                    {
                        namesMatch = false;
                        break;
                    }
                }
                if (namesMatch) return true;
            }
        }
        if (named.DeclaringSyntaxReferences.Length == 0 && named.IsRecord && ctor.Parameters.Length > 0)
        {
            foreach (IParameterSymbol p in ctor.Parameters)
            {
                if (!named.GetMembers(p.Name).OfType<IPropertySymbol>().Any(static pr => !pr.IsStatic))
                {
                    return false;
                }
            }
            return true;
        }
        return false;
    }

    internal static bool HasEffectiveAttribute(ISymbol symbol, string metadataName)
    {
        if (SourceGenHelpers.HasAttribute(symbol, metadataName)) return true;
        if (symbol is IPropertySymbol prop)
        {
            for (IPropertySymbol? cur = prop.OverriddenProperty; cur is not null; cur = cur.OverriddenProperty)
                if (SourceGenHelpers.HasAttribute(cur, metadataName)) return true;
        }
        return false;
    }

    internal static AttributeData? FindEffectiveAttribute(ISymbol symbol, string metadataName)
    {
        AttributeData? direct = SourceGenHelpers.FindAttribute(symbol, metadataName);
        if (direct is not null) return direct;
        if (symbol is IPropertySymbol prop)
        {
            for (IPropertySymbol? cur = prop.OverriddenProperty; cur is not null; cur = cur.OverriddenProperty)
            {
                AttributeData? inherited = SourceGenHelpers.FindAttribute(cur, metadataName);
                if (inherited is not null) return inherited;
            }
        }
        return null;
    }

    internal static IMethodSymbol? GetEffectiveGetter(IPropertySymbol prop)
    {
        for (IPropertySymbol? cur = prop; cur is not null; cur = cur.OverriddenProperty)
            if (cur.GetMethod is not null) return cur.GetMethod;
        return null;
    }

    private static string GetColumnName(ISymbol symbol, ISymbol? pairedMember)
    {
        AttributeData? attr = FindEffectiveAttribute(symbol, SqlColumnAttr)
            ?? (pairedMember is not null ? FindEffectiveAttribute(pairedMember, SqlColumnAttr) : null);
        if (attr is not null)
        {
            if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string ctorName && !string.IsNullOrWhiteSpace(ctorName))
                return ctorName;
            foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
                if (kv.Key == "ColumnName" && kv.Value.Value is string cn && !string.IsNullOrWhiteSpace(cn)) return cn;
        }
        return symbol.Name;
    }

    internal static bool ImplementsEnumerableOf(ITypeSymbol type, out ITypeSymbol? elemType)
    {
        if (type is IArrayTypeSymbol arr)
        {
            if (arr.Rank != 1) { elemType = null; return false; }
            elemType = arr.ElementType;
            return true;
        }
        if (type is INamedTypeSymbol named)
        {
            if (IsIEnumerableOfT(named, out elemType)) return true;
            foreach (INamedTypeSymbol iface in named.AllInterfaces)
                if (IsIEnumerableOfT(iface, out elemType)) return true;
        }
        elemType = null;
        return false;
    }

    internal static List<ITypeSymbol> GetEnumerableElementTypes(ITypeSymbol type)
    {
        var list = new List<ITypeSymbol>();
        if (type is IArrayTypeSymbol arr)
        {
            if (arr.Rank == 1) list.Add(arr.ElementType);
            return list;
        }
        if (type is INamedTypeSymbol named)
        {
            if (IsIEnumerableOfT(named, out ITypeSymbol? selfElem) && selfElem is not null)
                list.Add(selfElem);
            foreach (INamedTypeSymbol iface in named.AllInterfaces)
                if (IsIEnumerableOfT(iface, out ITypeSymbol? ifaceElem) && ifaceElem is not null)
                    list.Add(ifaceElem);
        }
        return list;
    }

    private static bool IsIEnumerableOfT(INamedTypeSymbol iface, out ITypeSymbol? elemType)
    {
        if (iface.IsGenericType && iface.TypeArguments.Length == 1 && GetMetadataFullName(iface.OriginalDefinition) == "System.Collections.Generic.IEnumerable")
        { elemType = iface.TypeArguments[0]; return true; }
        elemType = null;
        return false;
    }

    internal static string GetMetadataFullName(INamedTypeSymbol symbol)
    {
        string ns = SourceGenHelpers.GetUnescapedNamespace(symbol.ContainingNamespace);
        return string.IsNullOrEmpty(ns) ? symbol.Name : $"{ns}.{symbol.Name}";
    }

    internal static string MakeSafeTypeKey(string display)
        => SourceGenHelpers.MakeSafeIdentifier(display.Replace("global::", string.Empty));

    private static string FormatDefaultValue(IParameterSymbol p)
    {
        object? val = p.ExplicitDefaultValue;
        ITypeSymbol coreType = SourceGenHelpers.UnwrapNullable(p.Type, out bool isNullableVal);
        if (val is null)
        {
            if (isNullableVal) return $"({coreType.ToDisplayString(FqNullableFormat)}?)null";
            return p.Type.IsValueType
                ? $"default({p.Type.ToDisplayString(FqNullableFormat)})"
                : (p.Type.NullableAnnotation == NullableAnnotation.Annotated ? $"({p.Type.ToDisplayString(FqNullableFormat)})null" : "default!");
        }
        if (coreType.TypeKind == TypeKind.Enum)
        {
            string rawLit = val switch
            {
                long el => el.ToString(CultureInfo.InvariantCulture) + "L",
                ulong eul => eul.ToString(CultureInfo.InvariantCulture) + "UL",
                uint eui => eui.ToString(CultureInfo.InvariantCulture) + "U",
                _ => Convert.ToString(val, CultureInfo.InvariantCulture) ?? "0"
            };
            string enumFq = coreType.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(FqNullableFormat);
            string castExpr = $"unchecked(({enumFq})({rawLit}))";
            return isNullableVal ? $"({enumFq}?)({castExpr})" : castExpr;
        }
        if (val is bool b) return b ? "true" : "false";
        if (val is string s) return SourceGenHelpers.EscapeStringLiteral(s);
        if (val is char c) return SymbolDisplay.FormatLiteral(c, quote: true);
        if (val is byte by) return $"(byte){by.ToString(CultureInfo.InvariantCulture)}";
        if (val is sbyte sb) return $"(sbyte)({sb.ToString(CultureInfo.InvariantCulture)})";
        if (val is short sh) return $"(short)({sh.ToString(CultureInfo.InvariantCulture)})";
        if (val is ushort ush) return $"(ushort){ush.ToString(CultureInfo.InvariantCulture)}";
        if (val is float f) return float.IsNaN(f) ? "float.NaN" : float.IsPositiveInfinity(f) ? "float.PositiveInfinity" : float.IsNegativeInfinity(f) ? "float.NegativeInfinity" : f.ToString("R", CultureInfo.InvariantCulture) + "f";
        if (val is double d) return double.IsNaN(d) ? "double.NaN" : double.IsPositiveInfinity(d) ? "double.PositiveInfinity" : double.IsNegativeInfinity(d) ? "double.NegativeInfinity" : d.ToString("R", CultureInfo.InvariantCulture) + "d";
        if (val is decimal m) return m.ToString(CultureInfo.InvariantCulture) + "m";
        if (val is long l) return l.ToString(CultureInfo.InvariantCulture) + "L";
        if (val is ulong ul) return ul.ToString(CultureInfo.InvariantCulture) + "UL";
        if (val is uint ui) return ui.ToString(CultureInfo.InvariantCulture) + "U";
        return Convert.ToString(val, CultureInfo.InvariantCulture) ?? "default";
    }
}
