using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

[Generator(LanguageNames.CSharp)]
public sealed class SqlOrmInterceptorGenerator : IIncrementalGenerator
{
    private static readonly HashSet<string> TargetMethodNames = new(StringComparer.Ordinal)
    {
        "Query", "QueryAsync", "QueryUnbufferedAsync",
        "QueryInto", "QueryIntoAsync", "QueryEachAsync", "QueryAggregateAsync",
        "QueryFirst", "QueryFirstAsync", "QueryFirstOrDefault", "QueryFirstOrDefaultAsync",
        "QuerySingle", "QuerySingleAsync", "QuerySingleOrDefault", "QuerySingleOrDefaultAsync",
        "QueryMultiple", "QueryMultipleAsync",
        "Execute", "ExecuteAsync", "ExecuteScalar", "ExecuteScalarAsync",
        "Read", "ReadAsync", "ReadUnbufferedAsync",
        "ReadFirst", "ReadFirstAsync", "ReadFirstOrDefault", "ReadFirstOrDefaultAsync",
        "ReadSingle", "ReadSingleAsync", "ReadSingleOrDefault", "ReadSingleOrDefaultAsync"
    };

    private readonly record struct InterceptorGroupKey(
        string MethodName, CallKind Kind, bool IsAsync, bool IsGridReader, bool HasCancellationToken,
        string ReturnTypeDisplay, string? ElementTypeDisplay, string? AuxTypeDisplay, string? InnerReturnTypeDisplay,
        bool ReturnDefaultNeedsBang, EquatableArray<OrmParameterSignature> SignatureParams,
        string? ResultDedupKey, string? ParamDedupKey);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var callSites = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (node, _) => IsCandidateInvocation(node),
            transform: static (ctx, ct) => TransformCallSite(ctx, ct))
            .Where(static item => item is not null);

        context.RegisterSourceOutput(callSites.Collect(), static (spc, items) => EmitInterceptors(spc, items));

        var sqlMaps = context.SyntaxProvider.ForAttributeWithMetadataName(
            OrmTypeAnalyzer.SqlMapAttr, static (_, _) => true, static (ctx, _) => TransformMapper(ctx, isSqlMap: true));

        var sqlRowSources = context.SyntaxProvider.ForAttributeWithMetadataName(
            OrmTypeAnalyzer.SqlRowSourceAttr, static (_, _) => true, static (ctx, _) => TransformMapper(ctx, isSqlMap: false));

        context.RegisterSourceOutput(sqlMaps.Collect().Combine(sqlRowSources.Collect()),
            static (spc, pair) => OrmMaterializerEmitter.EmitMappersFile(spc, pair.Left, pair.Right));
    }

    private static bool IsCandidateInvocation(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax inv) return false;
        string? name = inv.Expression switch
        {
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax mb => mb.Name.Identifier.ValueText,
            SimpleNameSyntax sn => sn.Identifier.ValueText,
            _ => null
        };
        return name is not null && TargetMethodNames.Contains(name);
    }

    private static CallSiteOutcome? TransformCallSite(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        var inv = (InvocationExpressionSyntax)ctx.Node;
        if (ctx.SemanticModel.GetOperation(inv, ct) is not IInvocationOperation invOp) return null;

        IMethodSymbol methodSymbol = invOp.TargetMethod;
        INamedTypeSymbol? containingType = methodSymbol.ContainingType;
        if (containingType is null || containingType.ContainingType is not null || containingType.Arity != 0 ||
            !SourceGenHelpers.MatchesNamespace(containingType.ContainingNamespace, "Morion.SqlClient"))
            return null;

        bool isGridReader = containingType.Name == "SqlGridReader";
        if (!isGridReader && containingType.Name != "MorionSqlExtensions") return null;
        if (!OrmCallClassifier.TryClassify(isGridReader, methodSymbol, out CallKind kind, out bool isAsync)) return null;

        Compilation compilation = ctx.SemanticModel.Compilation;
        ISymbol? enclosing = ctx.SemanticModel.GetEnclosingSymbol(inv.SpanStart, ct);
        if (IsSelfOrmInternalCall(methodSymbol, enclosing, compilation) || IsSqlAotDisabled(enclosing, methodSymbol))
            return null;

        LocationInfo diagLoc = LocationInfo.FromLocation(GetCallNameLocation(inv));

        if (IsInsideExpressionTree(invOp))
            return new CallSiteOutcome(null, new OrmDiagnosticItem("MSQL003", diagLoc, methodSymbol.Name, "invocation inside an expression tree cannot be intercepted"));

        #pragma warning disable RSEXPERIMENTAL002
        var interceptableLoc = ctx.SemanticModel.GetInterceptableLocation(inv, ct);
        #pragma warning restore RSEXPERIMENTAL002

        if (interceptableLoc is null)
            return new CallSiteOutcome(null, new OrmDiagnosticItem("MSQL003", diagLoc, methodSymbol.Name, "invocation syntax cannot be intercepted"));

        bool needsResultType = kind is not (CallKind.Execute or CallKind.QueryMultiple);
        int expectedTypeArgCount = kind is CallKind.QueryEachState or CallKind.QueryAggregate ? 2 : (needsResultType ? 1 : 0);
        if (needsResultType && methodSymbol.TypeArguments.Length != expectedTypeArgCount) return null;

        for (int ti = 0; ti < methodSymbol.TypeArguments.Length; ti++)
        {
            ITypeSymbol typeArg = methodSymbol.TypeArguments[ti];
            if (typeArg.TypeKind == TypeKind.Error) return null;
            if (OrmTypeAnalyzer.ContainsTypeParameter(typeArg))
                return new CallSiteOutcome(null, new OrmDiagnosticItem("MSQL003", diagLoc, methodSymbol.Name,
                    $"type argument '{typeArg.ToDisplayString()}' is an open generic type parameter"));
        }

        ITypeSymbol? paramTypeSym = !isGridReader ? OrmParameterEmitter.ExtractParamArgumentType(invOp) : null;
        if (paramTypeSym is not null)
        {
            if (paramTypeSym.TypeKind == TypeKind.Error) return null;
            if (OrmTypeAnalyzer.ContainsTypeParameter(paramTypeSym))
                return new CallSiteOutcome(null, new OrmDiagnosticItem("MSQL003", diagLoc, methodSymbol.Name,
                    $"parameter expression of type '{paramTypeSym.ToDisplayString()}' uses an open generic type parameter"));
        }

        ResultTypeModel? resultModel = null;
        string? elemDisplay = null;
        string? auxDisplay = null;
        if (needsResultType)
        {
            ITypeSymbol resTypeSym = methodSymbol.TypeArguments[0];
            elemDisplay = resTypeSym.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
            resultModel = OrmTypeAnalyzer.AnalyzeResultType(
                resTypeSym, compilation, diagLoc, kind == CallKind.ExecuteScalar, false, out OrmDiagnosticItem? resErr);
            if (resErr is not null) return new CallSiteOutcome(null, resErr);
            if (expectedTypeArgCount == 2)
            {
                ITypeSymbol auxSym = methodSymbol.TypeArguments[1];
                if (!OrmTypeAnalyzer.IsAccessibleFromInterceptors(auxSym, compilation, out string auxReason))
                    return new CallSiteOutcome(null, new OrmDiagnosticItem("MSQL003", diagLoc, methodSymbol.Name, auxReason));
                auxDisplay = auxSym.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
            }
        }

        ParamTypeModel? paramModel = null;
        if (paramTypeSym is not null)
        {
            paramModel = OrmParameterEmitter.AnalyzeParamType(paramTypeSym, compilation, diagLoc, out OrmDiagnosticItem? paramErr);
            if (paramErr is not null) return new CallSiteOutcome(null, paramErr);
        }

        var sigParams = ExtractSignatureParams(methodSymbol, out bool hasCt);
        string retDisplay = methodSymbol.ReturnType.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
        ExtractInnerReturnInfo(methodSymbol, out string? innerRetDisplay, out bool retNeedsBang);

        var locModel = new InterceptLocationModel(interceptableLoc.Version, interceptableLoc.Data, interceptableLoc.GetDisplayLocation());
        return new CallSiteOutcome(new CallSiteModel(
            methodSymbol.Name, kind, isAsync, isGridReader, hasCt, retDisplay, elemDisplay, auxDisplay, innerRetDisplay, retNeedsBang,
            sigParams, locModel, resultModel, paramModel), null);
    }

    private static MapperRegistrationModel? TransformMapper(GeneratorAttributeSyntaxContext ctx, bool isSqlMap)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol) return null;
        if (!isSqlMap && typeSymbol.IsGenericType) return null;

        LocationInfo loc = LocationInfo.FromLocation(ctx.TargetNode.GetLocation());
        ResultTypeModel? model = OrmTypeAnalyzer.AnalyzeResultType(
            typeSymbol, ctx.SemanticModel.Compilation, loc, scalarOnly: false, isSqlMapAttribute: isSqlMap, out OrmDiagnosticItem? err);

        if (!isSqlMap && (model is null || err is not null)) return null;
        return new MapperRegistrationModel(model, isSqlMap, err);
    }

    private static void EmitInterceptors(SourceProductionContext spc, ImmutableArray<CallSiteOutcome?> outcomes)
    {
        var valid = new List<CallSiteModel>();
        foreach (CallSiteOutcome? outcome in outcomes)
        {
            if (outcome is not { } item) continue;
            if (item.Diagnostic is { } diag) { OrmDiagnostics.Report(spc, diag); continue; }
            if (item.CallSite is { } site) valid.Add(site);
        }
        if (valid.Count == 0) return;

        var resMap = new Dictionary<string, (ResultTypeModel Model, int Index)>(StringComparer.Ordinal);
        var paramMap = new Dictionary<string, (ParamTypeModel Model, int Index)>(StringComparer.Ordinal);
        var scalarConvEnums = new HashSet<string>(StringComparer.Ordinal);
        var adapterKeys = new HashSet<(string DedupKey, string ElemFq)>();
        var unbufferedParamKeys = new HashSet<string>(StringComparer.Ordinal);
        var unbufFallbackKinds = new HashSet<ParamBindingKind>();
        bool needsUdtScalarAsyncHelper = false;

        foreach (CallSiteModel cs in valid)
        {
            if (cs.IsAsync && cs.Kind == CallKind.ExecuteScalar &&
                cs.ResultType?.Scalar is { Kind: ScalarKind.SqlUdt, IsNullableValueType: false, IsNullableAnnotatedRef: false, UdtNullFallback: UdtNullFallbackKind.StaticNullMember })
            {
                needsUdtScalarAsyncHelper = true;
            }
            if (cs.ResultType is { } rt)
            {
                if (!resMap.ContainsKey(rt.DedupKey)) resMap[rt.DedupKey] = (rt, 0);
                if (OrmAsyncEmitter.NeedsMaterializerAdapter(cs))
                    adapterKeys.Add((rt.DedupKey, cs.ElementTypeDisplay ?? rt.TypeDisplayFq));
            }
            if (cs.ParamType is { } pt)
            {
                if (pt.Kind is ParamBindingKind.AnonymousType or ParamBindingKind.ValueTuple or ParamBindingKind.Object)
                {
                    if (!paramMap.ContainsKey(pt.DedupKey)) paramMap[pt.DedupKey] = (pt, 0);
                    if (cs.Kind == CallKind.QueryUnbuffered) unbufferedParamKeys.Add(pt.DedupKey);
                }
                else if (cs.Kind == CallKind.QueryUnbuffered &&
                         pt.Kind is ParamBindingKind.DynamicParameters or ParamBindingKind.SingleSqlParameter or ParamBindingKind.SqlParametersEnumerable or ParamBindingKind.Dictionary &&
                         OrmAsyncEmitter.FindParam(cs.SignatureParams, "param", "object") is not null)
                {
                    unbufFallbackKinds.Add(pt.Kind);
                }
            }
            if (cs.Kind == CallKind.ExecuteScalar && cs.ResultType?.Scalar is { Kind: ScalarKind.Enum } esc)
                scalarConvEnums.Add(esc.NonNullTypeFq);
        }

        var orderedResults = new List<ResultTypeModel>(resMap.Count);
        foreach (string k in new SortedSet<string>(resMap.Keys, StringComparer.Ordinal))
        {
            ResultTypeModel m = resMap[k].Model;
            resMap[k] = (m, orderedResults.Count);
            orderedResults.Add(m);
        }

        var orderedParams = new List<(ParamTypeModel Model, int Index)>(paramMap.Count);
        var unbufferedParamIndices = new HashSet<int>();
        foreach (string k in new SortedSet<string>(paramMap.Keys, StringComparer.Ordinal))
        {
            ParamTypeModel m = paramMap[k].Model;
            int idx = orderedParams.Count;
            paramMap[k] = (m, idx);
            orderedParams.Add((m, idx));
            if (unbufferedParamKeys.Contains(k)) unbufferedParamIndices.Add(idx);
        }

        var orderedAdapters = OrmAsyncEmitter.BuildAdapterMap(adapterKeys, resMap, out var matNameMap);

        var groups = new Dictionary<InterceptorGroupKey, List<CallSiteModel>>();
        foreach (CallSiteModel cs in valid)
        {
            var key = new InterceptorGroupKey(
                cs.MethodName, cs.Kind, cs.IsAsync, cs.IsGridReader, cs.HasCancellationToken,
                cs.ReturnTypeDisplay, cs.ElementTypeDisplay, cs.AuxTypeDisplay, cs.InnerReturnTypeDisplay, cs.ReturnDefaultNeedsBang,
                cs.SignatureParams, cs.ResultType?.DedupKey, cs.ParamType?.DedupKey);
            if (!groups.TryGetValue(key, out List<CallSiteModel>? list)) { list = new List<CallSiteModel>(); groups[key] = list; }
            list.Add(cs);
        }

        var orderedGroups = new List<List<CallSiteModel>>(groups.Values);
        foreach (List<CallSiteModel> g in orderedGroups) g.Sort(CompareCallSites);
        orderedGroups.Sort(static (a, b) => CompareCallSites(a[0], b[0]));

        foreach (var (pm, _) in orderedParams)
        {
            foreach (ParamMemberModel member in pm.Members)
            {
                if (member.CanReadBack && member.EnumScalar is { Kind: ScalarKind.Enum } esc)
                    scalarConvEnums.Add(esc.NonNullTypeFq);
            }
        }

        Dictionary<string, string> enumHelpers = OrmMaterializerEmitter.CollectEnumHelpers(orderedResults, orderedParams);
        SortedSet<string> udtTypeFqs = OrmMaterializerEmitter.CollectUdtTypes(orderedResults, orderedParams);

        var sb = new StringBuilder(8192);
        sb.AppendLine("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591\n");
        sb.AppendLine("namespace System.Runtime.CompilerServices\n{");
        sb.AppendLine("    [global::System.AttributeUsage(global::System.AttributeTargets.Method, AllowMultiple = true)]");
        sb.AppendLine("    file sealed class InterceptsLocationAttribute(int version, string data) : global::System.Attribute { public int Version { get; } = version; public string Data { get; } = data; }\n}\n");
        sb.AppendLine("namespace Morion.SqlClient.Interceptors\n{\n    internal static class GeneratedSqlInterceptors\n    {");

        for (int i = 0; i < orderedGroups.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            EmitInterceptorMethod(sb, i, orderedGroups[i], resMap, paramMap, matNameMap, enumHelpers);
        }

        OrmMaterializerEmitter.EmitUdtModuleInitializer(sb, "        ", udtTypeFqs);
        OrmMaterializerEmitter.EmitEnumReaderHelpers(sb, "        ", orderedResults, enumHelpers, scalarConvEnums, orderedParams);
        for (int i = 0; i < orderedResults.Count; i++)
            OrmMaterializerEmitter.EmitInterceptorMaterializer(sb, orderedResults[i], i, enumHelpers);
        foreach (var (resIdx, targetFq, matName) in orderedAdapters)
            OrmMaterializerFastEmitter.EmitStructAdapter(sb, orderedResults[resIdx], resIdx, targetFq, matName);
        if (needsUdtScalarAsyncHelper)
            OrmAsyncEmitter.EmitUdtScalarAsyncHelper(sb);
        OrmAsyncEmitter.EmitUnbufferedBindAdapters(sb, unbufFallbackKinds);
        if (orderedParams.Count > 0)
            OrmParameterEmitter.EmitHelpers(sb, orderedParams, unbufferedParamIndices, enumHelpers);

        sb.AppendLine("    }\n}");
        spc.AddSource("Morion.SqlClient.Orm.Interceptors.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitInterceptorMethod(
        StringBuilder sb, int groupIdx, List<CallSiteModel> sites,
        Dictionary<string, (ResultTypeModel Model, int Index)> resMap,
        Dictionary<string, (ParamTypeModel Model, int Index)> paramMap,
        Dictionary<(string DedupKey, string ElemFq), string> matNameMap,
        Dictionary<string, string> enumHelpers)
    {
        CallSiteModel cs = sites[0];
        foreach (CallSiteModel site in sites)
            sb.AppendLine($"        [global::System.Runtime.CompilerServices.InterceptsLocationAttribute({site.InterceptLocation.Version}, {SourceGenHelpers.EscapeStringLiteral(site.InterceptLocation.Data)})] // {site.InterceptLocation.DisplayLocation}");

        sb.Append($"        public static {cs.ReturnTypeDisplay} Intercept_{cs.MethodName}_{groupIdx}(");
        for (int i = 0; i < cs.SignatureParams.Length; i++)
        {
            OrmParameterSignature p = cs.SignatureParams[i];
            if (i > 0) sb.Append(", ");
            if (p.IsThis) sb.Append("this ");
            sb.Append($"{p.RefModifier}{p.TypeDisplay} {p.Name}");
        }
        sb.AppendLine(")\n        {");

        int? resIdx = cs.ResultType is { } rt0 ? resMap[rt0.DedupKey].Index : null;
        int? paramIdx = cs.ParamType is { } pt0 && paramMap.TryGetValue(pt0.DedupKey, out var pe) ? pe.Index : null;
        string? matName = cs.ResultType is { } rt1 && OrmAsyncEmitter.NeedsMaterializerAdapter(cs)
            ? matNameMap[(rt1.DedupKey, cs.ElementTypeDisplay ?? rt1.TypeDisplayFq)]
            : null;

        if (cs.IsAsync)
        {
            if (cs.IsGridReader) OrmAsyncEmitter.EmitAsyncGridReaderBody(sb, cs, resIdx!.Value, matName!);
            else OrmAsyncEmitter.EmitAsyncConnectionBody(sb, cs, resIdx, paramIdx, matName, enumHelpers);
        }
        else if (cs.IsGridReader)
        {
            EmitSyncGridReaderBody(sb, cs, resIdx!.Value);
        }
        else
        {
            EmitSyncConnectionBody(sb, cs, resIdx, paramIdx, enumHelpers);
        }
        sb.AppendLine("        }");
    }

    private static void EmitSyncConnectionBody(
        StringBuilder sb, CallSiteModel cs, int? resIdx, int? paramIdx, Dictionary<string, string> enumHelpers)
    {
        string connVar = cs.SignatureParams[0].Name;
        string sqlVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "sql", "string") ?? "sql";
        string? paramVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "param", "object");
        string txVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "transaction", "SqlTransaction") ?? "null";
        string timeoutVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "commandTimeout", "int") ?? "null";
        string cmdTypeVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "commandType", "CommandType") ?? "null";
        string readBackStmt = OrmParameterEmitter.BuildReadBackStatement(paramVar, cs.ParamType, paramIdx);
        string? bindStmt = OrmParameterEmitter.BuildBindStatement(paramVar, cs.ParamType, paramIdx);
        bool hasTvp = OrmParameterEmitter.HasTvp(cs.ParamType);
        bool hasSlotBinder = paramVar is not null && cs.ParamType?.Kind is ParamBindingKind.AnonymousType or ParamBindingKind.ValueTuple or ParamBindingKind.Object;

        if (cs.Kind == CallKind.QueryIntoList)
        {
            string destVar = OrmAsyncEmitter.FindParam(cs.SignatureParams, "destination", "List") ?? "destination";
            sb.AppendLine($"            global::System.ArgumentNullException.ThrowIfNull({destVar});");
        }
        if (hasTvp)
            sb.AppendLine("            global::System.Collections.Generic.List<global::System.Data.Common.DbDataReader>? __orm_tvpReaders = null;");
        sb.AppendLine("            bool __orm_closeConn = false;");
        sb.AppendLine("            global::Microsoft.Data.SqlClient.SqlCommand? __orm_cmd = null;");
        if (cs.Kind == CallKind.QueryMultiple)
            sb.AppendLine("            global::Microsoft.Data.SqlClient.SqlDataReader? __orm_reader = null;\n            bool __orm_transferred = false;");
        sb.AppendLine("            try\n            {");
        sb.AppendLine($"                __orm_cmd = global::Morion.SqlClient.SqlOrmRuntime.RentCommand({connVar}, {sqlVar}, {txVar}, {timeoutVar}, {cmdTypeVar}, expectSlotBinding: {(hasSlotBinder ? "true" : "false")});");
        if (bindStmt is not null) sb.AppendLine($"                {bindStmt}");
        sb.AppendLine($"                __orm_closeConn = global::Morion.SqlClient.SqlOrmRuntime.EnsureOpen({connVar});");

        if (cs.Kind == CallKind.Execute)
        {
            sb.AppendLine("                int __orm_affected = __orm_cmd.ExecuteNonQuery();");
            if (!string.IsNullOrEmpty(readBackStmt)) sb.AppendLine($"                {readBackStmt}");
            sb.AppendLine("                return __orm_affected;");
        }
        else if (cs.Kind == CallKind.ExecuteScalar)
        {
            sb.AppendLine("                object? __orm_raw = __orm_cmd.ExecuteScalar();");
            if (!string.IsNullOrEmpty(readBackStmt)) sb.AppendLine($"                {readBackStmt}");
            if (cs.ResultType!.Value.Scalar is { Kind: ScalarKind.Enum } esc)
                sb.AppendLine($"                return (__orm_raw is null || __orm_raw is global::System.DBNull) ? {(esc.IsNullableValueType ? $"({esc.NonNullTypeFq}?)null" : "default")} : ConvertScalar_{enumHelpers[esc.NonNullTypeFq]}(__orm_raw);");
            else if (cs.ResultType!.Value.Scalar is { Kind: ScalarKind.SqlUdt, IsNullableValueType: false, IsNullableAnnotatedRef: false } udtSc)
                sb.AppendLine($"                return (__orm_raw is null || __orm_raw is global::System.DBNull) ? {OrmMaterializerFastEmitter.BuildUdtDbNullExpr(udtSc.NonNullTypeFq, udtSc.UdtNullFallback, "__orm_ur")} : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{cs.InnerReturnTypeDisplay}>(__orm_raw){(cs.ReturnDefaultNeedsBang ? "!" : "")};");
            else
                sb.AppendLine($"                return global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{cs.InnerReturnTypeDisplay}>(__orm_raw){(cs.ReturnDefaultNeedsBang ? "!" : "")};");
        }
        else if (cs.Kind == CallKind.QueryMultiple)
        {
            sb.AppendLine("                __orm_reader = __orm_cmd.ExecuteReader();");
            string rbDel = cs.ParamType?.Kind == ParamBindingKind.DynamicParameters ? "global::Morion.SqlClient.SqlOrmRuntime.ReadBackDynamicParameters"
                : (OrmParameterEmitter.NeedsReadBack(cs.ParamType) ? $"ReadBack_P{paramIdx!.Value}" : "null");
            string effParamExpr = rbDel == "null" ? "null" : (paramVar ?? "null");
            string tvpArg = hasTvp ? "__orm_tvpReaders" : "null";
            sb.AppendLine($"                var __orm_grid = global::Morion.SqlClient.SqlOrmRuntime.CreateGridReader(__orm_cmd, __orm_reader, __orm_closeConn, {effParamExpr}, {rbDel}, {tvpArg});");
            sb.AppendLine("                __orm_transferred = true;\n                return __orm_grid;");
        }
        else
        {
            OrmMaterializerEmitter.EmitSyncQueryBody(sb, "                ", cs, resIdx!.Value, readBackStmt);
        }

        string tvpDispose = hasTvp ? " global::Morion.SqlClient.SqlOrmRuntime.DisposeTvpReaders(__orm_tvpReaders);" : "";
        sb.AppendLine("            }\n            finally\n            {");
        sb.AppendLine(cs.Kind == CallKind.QueryMultiple
            ? $"                if (!__orm_transferred) {{ try {{ __orm_reader?.Dispose(); }} finally {{ global::Morion.SqlClient.SqlOrmRuntime.ReturnCommand({connVar}, __orm_cmd);{tvpDispose} if (__orm_closeConn) {connVar}.Close(); }} }}"
            : $"                global::Morion.SqlClient.SqlOrmRuntime.ReturnCommand({connVar}, __orm_cmd);{tvpDispose} if (__orm_closeConn) {connVar}.Close();");
        sb.AppendLine("            }");
    }

    private static void EmitSyncGridReaderBody(StringBuilder sb, CallSiteModel cs, int resIdx)
    {
        string gridVar = cs.SignatureParams[0].Name;
        string elemFq = cs.ElementTypeDisplay ?? cs.ResultType!.Value.TypeDisplayFq;
        string falseAction = cs.Kind switch
        {
            CallKind.GridRead => $"return new global::System.Collections.Generic.List<{elemFq}>();",
            CallKind.GridReadFirst or CallKind.GridReadSingle => "throw new global::System.InvalidOperationException(\"Sequence contains no elements.\");",
            _ => $"return default{(cs.ReturnDefaultNeedsBang ? "!" : "")};"
        };
        sb.AppendLine($"            if (!{gridVar}.AdvanceToNextResult()) {falseAction}");
        sb.AppendLine($"            var __orm_reader = {gridVar}.GetActiveReader();");
        OrmMaterializerEmitter.EmitSyncQueryBody(sb, "            ", cs, resIdx, null);
    }

    private static bool IsSelfOrmInternalCall(IMethodSymbol targetMethod, ISymbol? enclosing, Compilation compilation)
    {
        if (!SymbolEqualityComparer.Default.Equals(targetMethod.ContainingAssembly, compilation.Assembly)) return false;
        INamedTypeSymbol? type = enclosing?.ContainingType ?? enclosing as INamedTypeSymbol;
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.ContainingType)
            if (cur.ContainingType is null && cur.Arity == 0 && cur.Name is "MorionSqlExtensions" or "SqlGridReader" &&
                SourceGenHelpers.MatchesNamespace(cur.ContainingNamespace, "Morion.SqlClient")) return true;
        return false;
    }

    private static bool IsSqlAotDisabled(ISymbol? symbol, IMethodSymbol targetMethod)
    {
        if (TryGetSqlAotEnabled(targetMethod) is bool methodVal) return !methodVal;
        for (ISymbol? cur = symbol; cur is not null && cur is not INamespaceSymbol; cur = cur.ContainingSymbol)
            if (TryGetSqlAotEnabled(cur) is bool scopeVal) return !scopeVal;
        if (symbol?.ContainingModule is { } mod && TryGetSqlAotEnabled(mod) is bool modVal) return !modVal;
        if (symbol?.ContainingAssembly is { } asm && TryGetSqlAotEnabled(asm) is bool asmVal) return !asmVal;
        return false;
    }

    private static bool? TryGetSqlAotEnabled(ISymbol sym)
    {
        AttributeData? attr = SourceGenHelpers.FindAttribute(sym, OrmTypeAnalyzer.SqlAotAttr);
        if (attr is null) return null;
        if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is bool b) return b;
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
            if (kv.Key == "Enabled" && kv.Value.Value is bool nb) return nb;
        return true;
    }

    private static bool IsInsideExpressionTree(IInvocationOperation invOp)
    {
        for (IOperation? cur = invOp.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is IAnonymousFunctionOperation &&
                cur.Parent is IConversionOperation conv &&
                conv.Type is INamedTypeSymbol { TypeKind: TypeKind.Class, ContainingType: null } nt &&
                ((nt.Name == "Expression" && nt.Arity is 0 or 1) || (nt.Name == "LambdaExpression" && nt.Arity == 0)) &&
                SourceGenHelpers.MatchesNamespace(nt.ContainingNamespace, "System.Linq.Expressions"))
            {
                return true;
            }
        }
        return false;
    }

    private static EquatableArray<OrmParameterSignature> ExtractSignatureParams(
        IMethodSymbol methodSymbol, out bool hasCt)
    {
        hasCt = false;
        var list = new List<OrmParameterSignature>();
        if (methodSymbol.ReducedFrom is not null)
        {
            IParameterSymbol first = methodSymbol.ReducedFrom.Parameters[0];
            list.Add(new OrmParameterSignature(first.Type.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat), OrmParameterEmitter.EscapeIdent(first.Name), true, string.Empty));
        }
        else if (!methodSymbol.IsStatic)
        {
            list.Add(new OrmParameterSignature(methodSymbol.ContainingType.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat), "__orm_self", true, string.Empty));
        }
        for (int i = 0; i < methodSymbol.Parameters.Length; i++)
        {
            IParameterSymbol p = methodSymbol.Parameters[i];
            bool isFirstExt = methodSymbol.ReducedFrom is null && methodSymbol.IsStatic && methodSymbol.IsExtensionMethod && i == 0;
            bool isCt = p.Type is INamedTypeSymbol pn && OrmTypeAnalyzer.GetMetadataFullName(pn) == "System.Threading.CancellationToken";
            if (isCt) hasCt = true;
            string refMod = p.RefKind switch { RefKind.In => "in ", RefKind.Out => "out ", RefKind.Ref => "ref ", _ => string.Empty };
            list.Add(new OrmParameterSignature(p.Type.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat), OrmParameterEmitter.EscapeIdent(p.Name), isFirstExt, refMod));
        }
        return EquatableArray<OrmParameterSignature>.FromList(list);
    }

    private static void ExtractInnerReturnInfo(IMethodSymbol methodSymbol, out string? innerRetDisplay, out bool retNeedsBang)
    {
        ITypeSymbol ret = methodSymbol.ReturnType;
        if (ret is INamedTypeSymbol rn && rn.TypeArguments.Length == 1 &&
            OrmTypeAnalyzer.GetMetadataFullName(rn.OriginalDefinition) is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask")
            ret = rn.TypeArguments[0];
        innerRetDisplay = ret.ToDisplayString(OrmTypeAnalyzer.FqNullableFormat);
        retNeedsBang = !ret.IsValueType && ret.NullableAnnotation != NullableAnnotation.Annotated;
    }

    private static Location GetCallNameLocation(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.GetLocation(),
        MemberBindingExpressionSyntax mb => mb.Name.GetLocation(),
        SimpleNameSyntax sn => sn.GetLocation(),
        _ => inv.GetLocation()
    };

    private static int CompareCallSites(CallSiteModel a, CallSiteModel b)
    {
        int c = string.CompareOrdinal(a.InterceptLocation.Data, b.InterceptLocation.Data);
        return c != 0 ? c : string.CompareOrdinal(a.InterceptLocation.DisplayLocation, b.InterceptLocation.DisplayLocation);
    }
}
