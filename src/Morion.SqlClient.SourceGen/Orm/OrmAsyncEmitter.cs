using System;
using System.Collections.Generic;
using System.Text;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

internal static class OrmAsyncEmitter
{
    internal static bool NeedsMaterializerAdapter(CallSiteModel cs)
        => cs.IsAsync && cs.Kind is CallKind.Query or CallKind.QueryIntoList or CallKind.QueryIntoMemory
            or CallKind.QueryEach or CallKind.QueryEachState or CallKind.QueryAggregate
            or CallKind.QueryFirst or CallKind.QueryFirstOrDefault
            or CallKind.QuerySingle or CallKind.QuerySingleOrDefault or CallKind.QueryUnbuffered
            or CallKind.GridRead or CallKind.GridReadFirst or CallKind.GridReadFirstOrDefault
            or CallKind.GridReadSingle or CallKind.GridReadSingleOrDefault or CallKind.GridReadUnbuffered;

    internal static void EmitUdtScalarAsyncHelper(StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("        private static async global::System.Threading.Tasks.Task<T?> CoerceUdtScalarTaskAsync<T>(global::System.Threading.Tasks.Task<object?> task, T nullSentinel)");
        sb.AppendLine("        {");
        sb.AppendLine("            object? raw = await task.ConfigureAwait(false);");
        sb.AppendLine("            return (raw is null || raw is global::System.DBNull) ? nullSentinel : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<T>(raw);");
        sb.AppendLine("        }");
    }

    internal static void EmitUnbufferedBindAdapters(StringBuilder sb, HashSet<ParamBindingKind> fallbackKinds)
    {
        if (fallbackKinds.Contains(ParamBindingKind.DynamicParameters))
            EmitFallbackWrap(sb, "BindWrap_Dynamic", "BindDynamicParameters");
        if (fallbackKinds.Contains(ParamBindingKind.SingleSqlParameter))
            EmitFallbackWrap(sb, "BindWrap_SingleSqlParam", "BindSingleSqlParameter");
        if (fallbackKinds.Contains(ParamBindingKind.SqlParametersEnumerable))
            EmitFallbackWrap(sb, "BindWrap_SqlParams", "BindSqlParameters");
        if (fallbackKinds.Contains(ParamBindingKind.Dictionary))
            EmitFallbackWrap(sb, "BindWrap_Dict", "BindDictionary");
    }

    private static void EmitFallbackWrap(StringBuilder sb, string methodName, string runtimeMethod)
    {
        sb.AppendLine();
        sb.AppendLine($"        private static void {methodName}(global::Microsoft.Data.SqlClient.SqlCommand cmd, object? param, ref global::System.Collections.Generic.List<global::System.Data.Common.DbDataReader>? _)");
        sb.AppendLine("        {");
        sb.AppendLine($"            if (param is null) {{ global::Morion.SqlClient.SqlOrmRuntime.TrimParameters(cmd, 0); return; }}");
        sb.AppendLine($"            global::Morion.SqlClient.SqlOrmRuntime.{runtimeMethod}(cmd, param);");
        sb.AppendLine("        }");
    }

    internal static void EmitAsyncGridReaderBody(StringBuilder sb, CallSiteModel cs, int resIdx, string matName)
    {
        string gridVar = cs.SignatureParams[0].Name;
        string ctVar = FindCtName(cs.SignatureParams) ?? "default";
        string elemFq = cs.ElementTypeDisplay ?? cs.ResultType!.TypeDisplayFq;
        string ordType = cs.ResultType!.Kind == ResultShapeKind.Object
            ? $"Ordinals_R{resIdx}"
            : "global::Morion.SqlClient.SqlOrmNoOrdinals";

        if (cs.Kind == CallKind.GridReadUnbuffered)
        {
            sb.AppendLine($"            return new global::Morion.SqlClient.SqlOrmGridUnbufferedQuery<{elemFq}, {ordType}, {matName}>({gridVar}, {ctVar});");
            return;
        }

        string retInner = cs.InnerReturnTypeDisplay!;
        if (cs.HasCancellationToken)
            sb.AppendLine($"            if ({ctVar}.IsCancellationRequested) return global::System.Threading.Tasks.Task.FromCanceled<{retInner}>({ctVar});");

        sb.AppendLine("            try");
        sb.AppendLine("            {");
        sb.AppendLine($"                var __orm_advTask = {gridVar}.AdvanceToNextResultAsync({ctVar});");
        sb.AppendLine("                if (__orm_advTask.IsCompletedSuccessfully)");
        sb.AppendLine("                {");

        string emptyStmt = cs.Kind switch
        {
            CallKind.GridRead => $"return global::System.Threading.Tasks.Task.FromResult(new global::System.Collections.Generic.List<{elemFq}>());",
            CallKind.GridReadFirst or CallKind.GridReadSingle => "throw new global::System.InvalidOperationException(\"Sequence contains no elements.\");",
            _ => $"return global::System.Threading.Tasks.Task.FromResult<{retInner}>(default);"
        };
        string finishCall = cs.Kind switch
        {
            CallKind.GridRead => $"FinishGridQueryListSync<{elemFq}, {ordType}, {matName}>({gridVar}, {ctVar})",
            CallKind.GridReadFirst => $"FinishGridQueryOneRequiredSync<{elemFq}, {ordType}, {matName}>({gridVar}, throwIfMultiple: false, {ctVar})",
            CallKind.GridReadSingle => $"FinishGridQueryOneRequiredSync<{elemFq}, {ordType}, {matName}>({gridVar}, throwIfMultiple: true, {ctVar})",
            CallKind.GridReadFirstOrDefault => $"FinishGridQueryOneSync<{elemFq}, {ordType}, {matName}>({gridVar}, throwIfEmpty: false, throwIfMultiple: false, {ctVar})",
            _ => $"FinishGridQueryOneSync<{elemFq}, {ordType}, {matName}>({gridVar}, throwIfEmpty: false, throwIfMultiple: true, {ctVar})"
        };
        string completeCall = cs.Kind switch
        {
            CallKind.GridRead => $"CompleteGridQueryListAsync<{elemFq}, {ordType}, {matName}>({gridVar}, __orm_advTask, {ctVar})",
            CallKind.GridReadFirst => $"CompleteGridQueryOneRequiredAsync<{elemFq}, {ordType}, {matName}>({gridVar}, __orm_advTask, throwIfMultiple: false, {ctVar})",
            CallKind.GridReadSingle => $"CompleteGridQueryOneRequiredAsync<{elemFq}, {ordType}, {matName}>({gridVar}, __orm_advTask, throwIfMultiple: true, {ctVar})",
            CallKind.GridReadFirstOrDefault => $"CompleteGridQueryOneAsync<{elemFq}, {ordType}, {matName}>({gridVar}, __orm_advTask, throwIfEmpty: false, throwIfMultiple: false, {ctVar})",
            _ => $"CompleteGridQueryOneAsync<{elemFq}, {ordType}, {matName}>({gridVar}, __orm_advTask, throwIfEmpty: false, throwIfMultiple: true, {ctVar})"
        };

        sb.AppendLine($"                    if (!__orm_advTask.Result) {emptyStmt}");
        sb.AppendLine($"                    return global::Morion.SqlClient.SqlOrmRuntime.{finishCall};");
        sb.AppendLine("                }");
        sb.AppendLine($"                return global::Morion.SqlClient.SqlOrmRuntime.{completeCall};");
        sb.AppendLine("            }");
        sb.AppendLine("            catch (global::System.Exception __ex)");
        sb.AppendLine("            {");
        sb.AppendLine($"                return global::System.Threading.Tasks.Task.FromException<{retInner}>(__ex);");
        sb.AppendLine("            }");
    }

    internal static void EmitAsyncConnectionBody(
        StringBuilder sb, CallSiteModel cs, int? resIdx, int? paramIdx, string? matName, Dictionary<string, string> enumHelpers)
    {
        string connVar = cs.SignatureParams[0].Name;
        string sqlVar = FindParam(cs.SignatureParams, "sql", "string") ?? "sql";
        string? paramVar = FindParam(cs.SignatureParams, "param", "object");
        string txVar = FindParam(cs.SignatureParams, "transaction", "SqlTransaction") ?? "null";
        string timeoutVar = FindParam(cs.SignatureParams, "commandTimeout", "int") ?? "null";
        string cmdTypeVar = FindParam(cs.SignatureParams, "commandType", "CommandType") ?? "null";
        string ctVar = FindCtName(cs.SignatureParams) ?? "default";

        bool hasTvp = OrmParameterEmitter.HasTvp(cs.ParamType);
        bool hasSlotBinder = paramVar is not null && cs.ParamType?.Kind is ParamBindingKind.AnonymousType or ParamBindingKind.ValueTuple or ParamBindingKind.Object;
        string paramExpr = paramVar ?? "null";
        string readBackDel = ResolveReadBackDelegate(paramVar, cs.ParamType, paramIdx);

        if (cs.Kind == CallKind.QueryUnbuffered)
        {
            string elemFq = cs.ElementTypeDisplay ?? cs.ResultType!.TypeDisplayFq;
            string ordType = cs.ResultType!.Kind == ResultShapeKind.Object
                ? $"Ordinals_R{resIdx!.Value}"
                : "global::Morion.SqlClient.SqlOrmNoOrdinals";
            string bindDel = ResolveUnbufBindDelegate(paramVar, cs.ParamType, paramIdx);
            sb.AppendLine($"            return new global::Morion.SqlClient.SqlOrmUnbufferedQuery<{elemFq}, object?, {ordType}, {matName}>({connVar}, {sqlVar}, {paramExpr}, {txVar}, {timeoutVar}, {cmdTypeVar}, {(hasSlotBinder ? "true" : "false")}, {bindDel}, {readBackDel}, global::System.Data.CommandBehavior.SingleResult, {ctVar});");
            return;
        }

        string retInner = cs.InnerReturnTypeDisplay!;
        string taskFactory = cs.Kind == CallKind.QueryIntoMemory
            ? "global::System.Threading.Tasks.ValueTask"
            : "global::System.Threading.Tasks.Task";
        string tvpArg = hasTvp ? "__orm_tvpReaders" : "null";
        string? bindStmt = OrmParameterEmitter.BuildBindStatement(paramVar, cs.ParamType, paramIdx);

        if (cs.HasCancellationToken)
            sb.AppendLine($"            if ({ctVar}.IsCancellationRequested) return {taskFactory}.FromCanceled<{retInner}>({ctVar});");

        if (hasTvp)
            sb.AppendLine("            global::System.Collections.Generic.List<global::System.Data.Common.DbDataReader>? __orm_tvpReaders = null;");
        sb.AppendLine("            global::Microsoft.Data.SqlClient.SqlCommand? __orm_cmd = null;");
        sb.AppendLine("            bool __orm_handedOff = false;");
        sb.AppendLine("            try");
        sb.AppendLine("            {");
        if (cs.Kind == CallKind.QueryIntoList)
        {
            string destVar = FindParam(cs.SignatureParams, "destination", "List") ?? "destination";
            sb.AppendLine($"                global::System.ArgumentNullException.ThrowIfNull({destVar});");
        }
        else if (cs.Kind is CallKind.QueryEach or CallKind.QueryEachState)
        {
            string onRowVar = FindParam(cs.SignatureParams, "onRow", "Action") ?? "onRow";
            sb.AppendLine($"                global::System.ArgumentNullException.ThrowIfNull({onRowVar});");
        }
        else if (cs.Kind == CallKind.QueryAggregate)
        {
            string accVar = FindParam(cs.SignatureParams, "accumulator", "Func") ?? "accumulator";
            sb.AppendLine($"                global::System.ArgumentNullException.ThrowIfNull({accVar});");
        }
        sb.AppendLine($"                __orm_cmd = global::Morion.SqlClient.SqlOrmRuntime.RentCommand({connVar}, {sqlVar}, {txVar}, {timeoutVar}, {cmdTypeVar}, expectSlotBinding: {(hasSlotBinder ? "true" : "false")});");
        if (bindStmt is not null)
            sb.AppendLine($"                {bindStmt}");

        EmitHotColdAsyncCalls(sb, cs, resIdx, matName, enumHelpers, connVar, paramExpr, readBackDel, tvpArg, ctVar);

        sb.AppendLine("            }");
        sb.AppendLine("            catch (global::System.Exception __ex)");
        sb.AppendLine("            {");
        sb.AppendLine("                if (!__orm_handedOff)");
        sb.AppendLine("                {");
        sb.AppendLine($"                    global::Morion.SqlClient.SqlOrmRuntime.ReturnCommand({connVar}, __orm_cmd);");
        if (hasTvp)
            sb.AppendLine("                    global::Morion.SqlClient.SqlOrmRuntime.DisposeTvpReaders(__orm_tvpReaders);");
        sb.AppendLine("                }");
        sb.AppendLine($"                return {taskFactory}.FromException<{retInner}>(__ex);");
        sb.AppendLine("            }");
    }

    private static void EmitHotColdAsyncCalls(
        StringBuilder sb, CallSiteModel cs, int? resIdx, string? matName, Dictionary<string, string> enumHelpers,
        string connVar, string paramExpr, string readBackDel, string tvpArg, string ctVar)
    {
        string coldCall;
        string execExpr;
        string finishCall;
        string awaitCall;

        string effParamExpr = readBackDel == "null" ? "null" : paramExpr;
        if (cs.Kind == CallKind.Execute)
        {
            coldCall = $"CompleteExecuteAsync<object?>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, true, {ctVar})";
            execExpr = $"__orm_cmd.ExecuteNonQueryAsync({ctVar})";
            finishCall = $"FinishExecuteSync<object?>({connVar}, __orm_cmd, __orm_task.Result, false, {effParamExpr}, {readBackDel}, {tvpArg})";
            awaitCall = $"CompleteExecuteAwaitingAsync<object?>({connVar}, __orm_cmd, __orm_task, false, {effParamExpr}, {readBackDel}, {tvpArg})";
        }
        else if (cs.Kind == CallKind.ExecuteScalar)
        {
            string elemFq = cs.ElementTypeDisplay ?? cs.InnerReturnTypeDisplay!;
            string convTail = BuildScalarConverterArg(cs, enumHelpers);
            execExpr = $"__orm_cmd.ExecuteScalarAsync({ctVar})";
            if (cs.ResultType!.Scalar is { Kind: ScalarKind.SqlUdt, IsNullableValueType: false, IsNullableAnnotatedRef: false, UdtNullFallback: UdtNullFallbackKind.StaticNullMember } udtSc)
            {
                string rawOrNull = $"(__orm_task.Result is null || __orm_task.Result is global::System.DBNull ? (object){udtSc.NonNullTypeFq}.Null : __orm_task.Result)";
                sb.AppendLine($"                if ({connVar}.State != global::System.Data.ConnectionState.Open)");
                sb.AppendLine("                {");
                sb.AppendLine("                    __orm_handedOff = true;");
                sb.AppendLine($"                    return CoerceUdtScalarTaskAsync<{elemFq}>(global::Morion.SqlClient.SqlOrmRuntime.CompleteScalarAsync<object?, object?>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, true, {ctVar}), {udtSc.NonNullTypeFq}.Null);");
                sb.AppendLine("                }");
                sb.AppendLine($"                var __orm_task = {execExpr};");
                sb.AppendLine("                __orm_handedOff = true;");
                sb.AppendLine("                if (__orm_task.IsCompletedSuccessfully)");
                sb.AppendLine($"                    return global::Morion.SqlClient.SqlOrmRuntime.FinishScalarSync<{elemFq}, object?>({connVar}, __orm_cmd, {rawOrNull}, false, {effParamExpr}, {readBackDel}, {tvpArg});");
                sb.AppendLine($"                return CoerceUdtScalarTaskAsync<{elemFq}>(global::Morion.SqlClient.SqlOrmRuntime.CompleteScalarAwaitingAsync<object?, object?>({connVar}, __orm_cmd, __orm_task, false, {effParamExpr}, {readBackDel}, {tvpArg}), {udtSc.NonNullTypeFq}.Null);");
                return;
            }
            coldCall = $"CompleteScalarAsync<{elemFq}, object?>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, true, {ctVar}{convTail})";
            finishCall = $"FinishScalarSync<{elemFq}, object?>({connVar}, __orm_cmd, __orm_task.Result, false, {effParamExpr}, {readBackDel}, {tvpArg}{convTail})";
            awaitCall = $"CompleteScalarAwaitingAsync<{elemFq}, object?>({connVar}, __orm_cmd, __orm_task, false, {effParamExpr}, {readBackDel}, {tvpArg}{convTail})";
        }
        else if (cs.Kind == CallKind.QueryMultiple)
        {
            coldCall = $"CompleteQueryMultipleAsync<object?>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, true, {ctVar})";
            execExpr = $"__orm_cmd.ExecuteReaderAsync({ctVar})";
            finishCall = $"FinishQueryMultipleSync<object?>(__orm_cmd, __orm_task.Result, false, {effParamExpr}, {readBackDel}, {tvpArg})";
            awaitCall = $"CompleteQueryMultipleAwaitingReaderAsync<object?>({connVar}, __orm_cmd, __orm_task, false, {effParamExpr}, {readBackDel}, {tvpArg})";
        }
        else
        {
            string elemFq = cs.ElementTypeDisplay ?? cs.ResultType!.TypeDisplayFq;
            string ordType = cs.ResultType!.Kind == ResultShapeKind.Object
                ? $"Ordinals_R{resIdx!.Value}"
                : "global::Morion.SqlClient.SqlOrmNoOrdinals";
            string behavior = cs.Kind is CallKind.QueryFirst or CallKind.QueryFirstOrDefault
                ? "global::System.Data.CommandBehavior.SingleRow"
                : "global::System.Data.CommandBehavior.SingleResult";
            execExpr = $"global::Morion.SqlClient.SqlOrmRuntime.ExecuteOrmReaderAsync(__orm_cmd, {behavior}, {ctVar})";

            string fusedCall;
            if (cs.Kind == CallKind.Query)
            {
                coldCall = $"CompleteQueryListAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, true, {ctVar})";
                fusedCall = $"StartQueryListFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind == CallKind.QueryIntoList)
            {
                string destVar = FindParam(cs.SignatureParams, "destination", "List") ?? "destination";
                coldCall = $"CompleteQueryIntoListOpenAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {destVar}, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
                fusedCall = $"StartQueryIntoListFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {destVar}, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind == CallKind.QueryIntoMemory)
            {
                string destVar = FindParam(cs.SignatureParams, "destination", "Memory") ?? "destination";
                coldCall = $"CompleteQueryIntoMemoryOpenAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {destVar}, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
                fusedCall = $"StartQueryIntoMemoryFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {destVar}, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind == CallKind.QueryEach)
            {
                string onRowVar = FindParam(cs.SignatureParams, "onRow", "Action") ?? "onRow";
                coldCall = $"CompleteQueryEachOpenAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {onRowVar}, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
                fusedCall = $"StartQueryEachFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {onRowVar}, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind == CallKind.QueryEachState)
            {
                string stateVar = FindParam(cs.SignatureParams, "state", string.Empty) ?? "state";
                string onRowVar = FindParam(cs.SignatureParams, "onRow", "Action") ?? "onRow";
                string stateFq = cs.AuxTypeDisplay!;
                coldCall = $"CompleteQueryEachStateOpenAsync<{elemFq}, {stateFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {stateVar}, {onRowVar}, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
                fusedCall = $"StartQueryEachStateFastAsync<{elemFq}, {stateFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {stateVar}, {onRowVar}, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind == CallKind.QueryAggregate)
            {
                string seedVar = FindParam(cs.SignatureParams, "seed", string.Empty) ?? "seed";
                string accVar = FindParam(cs.SignatureParams, "accumulator", "Func") ?? "accumulator";
                string accFq = cs.AuxTypeDisplay!;
                coldCall = $"CompleteQueryAggregateOpenAsync<{elemFq}, {accFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {seedVar}, {accVar}, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
                fusedCall = $"StartQueryAggregateFastAsync<{elemFq}, {accFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {seedVar}, {accVar}, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {ctVar})";
            }
            else if (cs.Kind is CallKind.QueryFirst or CallKind.QuerySingle)
            {
                string throwMul = cs.Kind == CallKind.QuerySingle ? "true" : "false";
                coldCall = $"CompleteQueryOneRequiredAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {throwMul}, true, {ctVar})";
                fusedCall = $"StartQueryOneRequiredFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, {throwMul}, {ctVar})";
            }
            else
            {
                string throwMul = cs.Kind == CallKind.QuerySingleOrDefault ? "true" : "false";
                coldCall = $"CompleteQueryOneAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, false, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, false, {throwMul}, true, {ctVar})";
                fusedCall = $"StartQueryOneFastAsync<{elemFq}, object?, {ordType}, {matName}>({connVar}, __orm_cmd, {effParamExpr}, {readBackDel}, {tvpArg}, {behavior}, false, {throwMul}, {ctVar})";
            }

            sb.AppendLine($"                if ({connVar}.State != global::System.Data.ConnectionState.Open)");
            sb.AppendLine("                {");
            sb.AppendLine("                    __orm_handedOff = true;");
            sb.AppendLine($"                    return global::Morion.SqlClient.SqlOrmRuntime.{coldCall};");
            sb.AppendLine("                }");
            sb.AppendLine("                __orm_handedOff = true;");
            sb.AppendLine($"                return global::Morion.SqlClient.SqlOrmRuntime.{fusedCall};");
            return;
        }

        sb.AppendLine($"                if ({connVar}.State != global::System.Data.ConnectionState.Open)");
        sb.AppendLine("                {");
        sb.AppendLine("                    __orm_handedOff = true;");
        sb.AppendLine($"                    return global::Morion.SqlClient.SqlOrmRuntime.{coldCall};");
        sb.AppendLine("                }");
        sb.AppendLine($"                var __orm_task = {execExpr};");
        sb.AppendLine("                __orm_handedOff = true;");
        sb.AppendLine("                if (__orm_task.IsCompletedSuccessfully)");
        sb.AppendLine($"                    return global::Morion.SqlClient.SqlOrmRuntime.{finishCall};");
        sb.AppendLine($"                return global::Morion.SqlClient.SqlOrmRuntime.{awaitCall};");
    }

    private static string BuildScalarConverterArg(CallSiteModel cs, Dictionary<string, string> enumHelpers)
    {
        if (cs.ResultType!.Scalar is { Kind: ScalarKind.Enum } esc)
        {
            string enumHelper = enumHelpers[esc.NonNullTypeFq];
            string fallback = esc.IsNullableValueType ? $"({esc.NonNullTypeFq}?)null" : $"default({esc.NonNullTypeFq})";
            return $", static (__r) => (__r is null || __r is global::System.DBNull) ? {fallback} : ConvertScalar_{enumHelper}(__r)";
        }

        if (cs.ResultType!.Scalar is { Kind: ScalarKind.SqlUdt, IsNullableValueType: false, IsNullableAnnotatedRef: false, UdtNullFallback: UdtNullFallbackKind.StaticNullMember } udtSc)
        {
            string elemFq = cs.ElementTypeDisplay ?? cs.InnerReturnTypeDisplay!;
            return $", static (__r) => (__r is null || __r is global::System.DBNull) ? {udtSc.NonNullTypeFq}.Null : global::Morion.SqlClient.SqlOrmRuntime.ConvertScalar<{elemFq}>(__r)";
        }

        return string.Empty;
    }

    private static string ResolveReadBackDelegate(string? paramVar, ParamTypeModel? pt, int? paramIdx)
        => paramVar is null || pt is null ? "null"
        : pt.Kind == ParamBindingKind.DynamicParameters ? "global::Morion.SqlClient.SqlOrmRuntime.ReadBackDynamicParameters"
        : OrmParameterEmitter.NeedsReadBack(pt) ? $"ReadBack_P{paramIdx!.Value}"
        : "null";

    private static string ResolveUnbufBindDelegate(string? paramVar, ParamTypeModel? pt, int? paramIdx)
        => paramVar is null || pt is null ? "null" : pt.Kind switch
        {
            ParamBindingKind.DynamicParameters => "BindWrap_Dynamic",
            ParamBindingKind.SingleSqlParameter => "BindWrap_SingleSqlParam",
            ParamBindingKind.SqlParametersEnumerable => "BindWrap_SqlParams",
            ParamBindingKind.Dictionary => "BindWrap_Dict",
            ParamBindingKind.AnonymousType or ParamBindingKind.ValueTuple or ParamBindingKind.Object => $"BindUnbuf_P{paramIdx!.Value}",
            _ => "null"
        };

    internal static List<(int ResIdx, string TargetFq, string MatName)> BuildAdapterMap(
        HashSet<(string DedupKey, string ElemFq)> adapterKeys,
        Dictionary<string, (ResultTypeModel Model, int Index)> resMap,
        out Dictionary<(string DedupKey, string ElemFq), string> matNameMap)
    {
        var sorted = new List<(string DedupKey, string ElemFq)>(adapterKeys);
        sorted.Sort((a, b) =>
        {
            int c = resMap[a.DedupKey].Index.CompareTo(resMap[b.DedupKey].Index);
            return c != 0 ? c : string.CompareOrdinal(a.ElemFq, b.ElemFq);
        });
        matNameMap = new Dictionary<(string DedupKey, string ElemFq), string>();
        var ordered = new List<(int ResIdx, string TargetFq, string MatName)>(sorted.Count);
        var variantCounts = new Dictionary<int, int>();
        foreach (var (dedupKey, elemFq) in sorted)
        {
            var (rtModel, resIdx) = resMap[dedupKey];
            string matName;
            if (string.Equals(elemFq, rtModel.TypeDisplayFq, StringComparison.Ordinal))
                matName = $"__Mat_R{resIdx}";
            else
            {
                variantCounts.TryGetValue(resIdx, out int n);
                variantCounts[resIdx] = n + 1;
                matName = $"__Mat_R{resIdx}_N{n}";
            }
            matNameMap[(dedupKey, elemFq)] = matName;
            ordered.Add((resIdx, elemFq, matName));
        }
        return ordered;
    }

    internal static string? FindParam(EquatableArray<OrmParameterSignature> ps, string rawName, string typeHint)
    {
        foreach (OrmParameterSignature p in ps) if (p.Name.TrimStart('@') == rawName) return p.Name;
        if (typeHint.Length == 0 || string.Equals(rawName, "param", StringComparison.Ordinal)) return null;
        foreach (OrmParameterSignature p in ps) if (!p.IsThis && p.TypeDisplay.TrimEnd('?').EndsWith(typeHint, StringComparison.Ordinal)) return p.Name;
        return null;
    }

    internal static string? FindCtName(EquatableArray<OrmParameterSignature> ps)
    {
        foreach (OrmParameterSignature p in ps) if (p.TypeDisplay.EndsWith("CancellationToken", StringComparison.Ordinal)) return p.Name;
        return null;
    }
}
