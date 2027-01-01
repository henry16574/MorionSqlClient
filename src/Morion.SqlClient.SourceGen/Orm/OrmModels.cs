using System;
using Microsoft.CodeAnalysis;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

internal enum CallKind
{
    Query,
    QueryUnbuffered,
    QueryIntoList,
    QueryIntoSpan,
    QueryIntoMemory,
    QueryEach,
    QueryEachState,
    QueryAggregate,
    QueryFirst,
    QueryFirstOrDefault,
    QuerySingle,
    QuerySingleOrDefault,
    QueryMultiple,
    Execute,
    ExecuteScalar,
    GridRead,
    GridReadUnbuffered,
    GridReadFirst,
    GridReadFirstOrDefault,
    GridReadSingle,
    GridReadSingleOrDefault
}

internal enum ScalarKind
{
    Bool,
    Byte,
    SByte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Single,
    Double,
    Decimal,
    String,
    Char,
    Guid,
    DateTime,
    DateTimeOffset,
    DateOnly,
    TimeOnly,
    TimeSpan,
    ByteArray,
    SqlJson,
    SqlXml,
    SqlVectorFloat,
    SqlVectorHalf,
    Enum,
    SqlUdt,
    Object
}

internal enum ResultShapeKind
{
    None,
    Scalar,
    Tuple,
    Object
}

internal enum ParamBindingKind
{
    None,
    DynamicParameters,
    SingleSqlParameter,
    SqlParametersEnumerable,
    Dictionary,
    AnonymousType,
    ValueTuple,
    Object
}

internal enum ParamPropertyKind
{
    Scalar,
    Enum,
    Vector,
    Udt,
    Tvp,
    InList,
    TypedExplicit
}

internal enum ParamDirectionKind
{
    Input = 1,
    Output = 2,
    InputOutput = 3,
    ReturnValue = 6
}

internal enum ParamCoercionKind : byte
{
    None = 0,
    HalfToFloat = 1,
    CharArrayToString = 2,
    ReadOnlyMemoryByte = 3,
    MemoryByte = 4,
    ArraySegmentByte = 5
}

internal enum UdtNullFallbackKind : byte
{
    Default = 0,
    StaticNullMember = 1,
    RegistryValueType = 2,
    RegistryReferenceINullable = 3
}

internal readonly record struct InterceptLocationModel(
    int Version,
    string Data,
    string DisplayLocation);

internal readonly record struct OrmParameterSignature(
    string TypeDisplay,
    string Name,
    bool IsThis,
    string RefModifier);

internal readonly record struct ResultScalarModel(
    ScalarKind Kind,
    string NonNullTypeFq,
    bool IsNullableValueType,
    bool IsNullableAnnotatedRef,
    string? EnumUnderlyingFq,
    EquatableArray<string> EnumMemberNames,
    bool IsObliviousRef = false,
    UdtNullFallbackKind UdtNullFallback = UdtNullFallbackKind.Default);

internal readonly record struct ResultMemberModel(
    string MemberName,
    string ColumnName,
    bool IsField,
    bool IsRequired,
    bool IsInitOnly,
    string TypeDisplayFq,
    ResultScalarModel Scalar);

internal readonly record struct CtorParamModel(
    string ParamName,
    string ColumnName,
    string TypeDisplayFq,
    ResultScalarModel Scalar,
    bool HasDefaultValue,
    string? DefaultValueExpr,
    bool IsIgnored);

internal readonly record struct ResultTypeModel(
    string DedupKey,
    string TypeDisplayFq,
    string SafeTypeName,
    ResultShapeKind Kind,
    ResultScalarModel? Scalar,
    EquatableArray<ResultMemberModel> TupleElements,
    EquatableArray<CtorParamModel> CtorParams,
    EquatableArray<ResultMemberModel> InitAndRequiredMembers,
    EquatableArray<ResultMemberModel> SettableMembers,
    bool IsValueType,
    string? ConstructTypeDisplayFq = null);

internal readonly record struct ParamMemberModel(
    string MemberName,
    string CleanParamName,
    ParamPropertyKind Kind,
    ScalarKind ScalarKind,
    string TypeDisplayFq,
    string NonNullTypeFq,
    bool IsNullableValueType,
    bool IsReferenceType,
    bool IsNullableAnnotatedRef,
    string? EnumUnderlyingNonNullFq,
    ResultScalarModel? EnumScalar,
    string? UdtTypeName,
    string? TvpExtensionClassFq,
    string? TvpTypeName,
    string? InElementFq,
    bool HasExplicitDbType,
    int ExplicitDbType,
    bool HasExplicitSize,
    int ExplicitSize,
    bool HasExplicitPrecision,
    byte ExplicitPrecision,
    bool HasExplicitScale,
    byte ExplicitScale,
    bool HasExplicitDirection,
    ParamDirectionKind Direction,
    bool CanReadBack,
    ParamCoercionKind Coercion = ParamCoercionKind.None,
    UdtNullFallbackKind UdtNullFallback = UdtNullFallbackKind.Default);

internal readonly record struct ParamTypeModel(
    string DedupKey,
    ParamBindingKind Kind,
    string TypeDisplayFq,
    string SafeName,
    bool IsValueType,
    EquatableArray<ParamMemberModel> Members);

internal readonly record struct CallSiteModel(
    string MethodName,
    CallKind Kind,
    bool IsAsync,
    bool IsGridReader,
    bool HasCancellationToken,
    string ReturnTypeDisplay,
    string? ElementTypeDisplay,
    string? AuxTypeDisplay,
    string? InnerReturnTypeDisplay,
    bool ReturnDefaultNeedsBang,
    EquatableArray<OrmParameterSignature> SignatureParams,
    InterceptLocationModel InterceptLocation,
    ResultTypeModel? ResultType,
    ParamTypeModel? ParamType);

internal readonly record struct CallSiteOutcome(
    CallSiteModel? CallSite,
    OrmDiagnosticItem? Diagnostic);

internal readonly record struct MapperRegistrationModel(
    ResultTypeModel? ResultType,
    bool IsFromSqlMap,
    OrmDiagnosticItem? Diagnostic);

internal static class OrmCallClassifier
{
    internal static bool TryClassify(bool isGridReader, IMethodSymbol methodSymbol, out CallKind kind, out bool isAsync)
    {
        string name = methodSymbol.Name;
        isAsync = name.EndsWith("Async", StringComparison.Ordinal);

        if (!isGridReader)
        {
            if (name is "QueryInto" or "QueryIntoAsync")
            {
                if (TryClassifyDestinationKind(methodSymbol, isAsync, out kind))
                {
                    return true;
                }
                return false;
            }
            if (name == "QueryEachAsync")
            {
                if (methodSymbol.TypeArguments.Length == 1) { kind = CallKind.QueryEach; return true; }
                if (methodSymbol.TypeArguments.Length == 2) { kind = CallKind.QueryEachState; return true; }
                kind = default;
                return false;
            }
            if (name == "QueryAggregateAsync")
            {
                if (methodSymbol.TypeArguments.Length == 2) { kind = CallKind.QueryAggregate; return true; }
                kind = default;
                return false;
            }
        }

        (kind, bool valid) = (isGridReader, name) switch
        {
            (false, "Query" or "QueryAsync") => (CallKind.Query, true),
            (false, "QueryUnbufferedAsync") => (CallKind.QueryUnbuffered, true),
            (false, "QueryFirst" or "QueryFirstAsync") => (CallKind.QueryFirst, true),
            (false, "QueryFirstOrDefault" or "QueryFirstOrDefaultAsync") => (CallKind.QueryFirstOrDefault, true),
            (false, "QuerySingle" or "QuerySingleAsync") => (CallKind.QuerySingle, true),
            (false, "QuerySingleOrDefault" or "QuerySingleOrDefaultAsync") => (CallKind.QuerySingleOrDefault, true),
            (false, "QueryMultiple" or "QueryMultipleAsync") => (CallKind.QueryMultiple, true),
            (false, "Execute" or "ExecuteAsync") => (CallKind.Execute, true),
            (false, "ExecuteScalar" or "ExecuteScalarAsync") => (CallKind.ExecuteScalar, true),
            (true, "Read" or "ReadAsync") => (CallKind.GridRead, true),
            (true, "ReadUnbufferedAsync") => (CallKind.GridReadUnbuffered, true),
            (true, "ReadFirst" or "ReadFirstAsync") => (CallKind.GridReadFirst, true),
            (true, "ReadFirstOrDefault" or "ReadFirstOrDefaultAsync") => (CallKind.GridReadFirstOrDefault, true),
            (true, "ReadSingle" or "ReadSingleAsync") => (CallKind.GridReadSingle, true),
            (true, "ReadSingleOrDefault" or "ReadSingleOrDefaultAsync") => (CallKind.GridReadSingleOrDefault, true),
            _ => (default(CallKind), false)
        };
        return valid;
    }

    private static bool TryClassifyDestinationKind(IMethodSymbol methodSymbol, bool isAsync, out CallKind kind)
    {
        foreach (IParameterSymbol p in methodSymbol.Parameters)
        {
            if (p.Name == "destination" && p.Type is INamedTypeSymbol nt)
            {
                string fullName = OrmTypeAnalyzer.GetMetadataFullName(nt.OriginalDefinition);
                if (fullName == "System.Collections.Generic.List")
                {
                    kind = CallKind.QueryIntoList;
                    return true;
                }
                if (!isAsync && fullName == "System.Span")
                {
                    kind = CallKind.QueryIntoSpan;
                    return true;
                }
                if (isAsync && fullName == "System.Memory")
                {
                    kind = CallKind.QueryIntoMemory;
                    return true;
                }
            }
        }
        kind = default;
        return false;
    }
}
