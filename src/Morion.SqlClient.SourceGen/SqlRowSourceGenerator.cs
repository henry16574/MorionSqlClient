using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

[Generator(LanguageNames.CSharp)]
public sealed partial class SqlRowSourceGenerator : IIncrementalGenerator
{
    private const string SqlRowSourceAttr = "Morion.SqlClient.SqlRowSourceAttribute";
    private const string SqlColumnAttr = "Morion.SqlClient.SqlColumnAttribute";
    private const string SqlColumnIgnoreAttr = "Morion.SqlClient.SqlColumnIgnoreAttribute";

    private static readonly DiagnosticDescriptor UnsupportedRowSourceDiagnostic = new(
        id: "MSQL002",
        title: "Unsupported [SqlRowSource] configuration for Morion.SqlClient",
        messageFormat: "{0}",
        category: "Morion.SqlClient.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private enum RowNullCheckKind : byte
    {
        None = 0,
        DirectIsNullProperty = 1,
        ExplicitINullable = 2
    }

    private enum RowUnwrapKind : byte
    {
        None = 0,
        DotValue = 1,
        SqlCharsValue = 2
    }

    private sealed record ColumnInfo(
        string MemberName,
        string ColumnName,
        int Order,
        int DeclIndex,
        string FieldTypeFq,
        string SqlTypeName,
        string SqlDbTypeExpr,
        int MaxLength,
        byte Precision,
        byte Scale,
        bool AllowDbNull,
        bool IsNullableValueType,
        bool IsReferenceType,
        bool IsByteArray,
        bool IsString,
        bool IsDecimal,
        string TypeKind,
        string? CastPrefix,
        RowNullCheckKind NullCheck,
        RowUnwrapKind UnwrapKind);

    private sealed record RowSourceModel(
        string HintName,
        string Namespace,
        string AccessibilityKeyword,
        string TypeName,
        string FullyQualifiedType,
        string SafePrefix,
        string? TableName,
        bool IsValueType,
        EquatableArray<ColumnInfo> Columns,
        LocationInfo DiagnosticLocation,
        string? ErrorMessage);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var candidates = context.SyntaxProvider.ForAttributeWithMetadataName(
            SqlRowSourceAttr,
            static (_, _) => true,
            static (ctx, _) => ExtractModel(ctx));

        context.RegisterSourceOutput(candidates.Collect(), static (spc, models) => EmitAll(spc, models));
    }

    private static RowSourceModel? ExtractModel(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
            return null;

        Compilation compilation = ctx.SemanticModel.Compilation;
        AttributeData attr = ctx.Attributes[0];
        string? tableName = null;
        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            if (kv.Key == "TableName" && kv.Value.Value is string tn && !string.IsNullOrWhiteSpace(tn))
                tableName = tn;
        }

        string fq = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string ns = typeSymbol.ContainingNamespace is { IsGlobalNamespace: false } cns
            ? cns.ToDisplayString(SourceGenHelpers.NamespaceEscapeKeywordsFormat)
            : string.Empty;
        string access = typeSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        string safePrefix = SourceGenHelpers.MakeSafeIdentifier(typeSymbol.Name);
        string hint = SourceGenHelpers.GetHintFileName(typeSymbol, "SqlRowSource");

        if (typeSymbol.IsRefLikeType || typeSymbol.IsAbstract || typeSymbol.IsGenericType || typeSymbol.IsFileLocal ||
            typeSymbol.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) ||
            typeSymbol.ContainingType is not null)
        {
            return new RowSourceModel(hint, ns, access, typeSymbol.Name, fq, safePrefix, tableName, typeSymbol.IsValueType,
                EquatableArray<ColumnInfo>.Empty,
                LocationInfo.FromLocation(ctx.TargetNode.GetLocation()),
                $"Type '{typeSymbol.ToDisplayString()}' marked with [SqlRowSource] must be a non-nested, non-abstract, non-generic, non-ref-struct, non-file-local public or internal class/struct.");
        }

        var colMap = new Dictionary<string, ColumnInfo>(StringComparer.Ordinal);
        var colOrder = new List<string>();
        int declIndex = 0;

        foreach (INamedTypeSymbol layer in GetHierarchyBaseToDerived(typeSymbol))
        {
            foreach (ISymbol member in layer.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared) continue;

                ITypeSymbol? memberType = null;
                IPropertySymbol? propSymbol = null;
                if (member is IPropertySymbol prop)
                {
                    if (prop.IsIndexer) continue;
                    if (HasEffectiveSqlColumnIgnore(prop))
                    {
                        colMap.Remove(prop.Name);
                        colOrder.Remove(prop.Name);
                        continue;
                    }
                    IMethodSymbol? getter = GetEffectiveGetter(prop);
                    if (getter is not { DeclaredAccessibility: Accessibility.Public })
                    {
                        colMap.Remove(prop.Name);
                        colOrder.Remove(prop.Name);
                        continue;
                    }
                    memberType = prop.Type;
                    propSymbol = prop;
                }
                else if (member is IFieldSymbol field)
                {
                    if (field.IsConst) continue;
                    if (SourceGenHelpers.HasAttribute(field, SqlColumnIgnoreAttr))
                    {
                        colMap.Remove(field.Name);
                        colOrder.Remove(field.Name);
                        continue;
                    }
                    if (field.DeclaredAccessibility != Accessibility.Public)
                    {
                        colMap.Remove(field.Name);
                        colOrder.Remove(field.Name);
                        continue;
                    }
                    memberType = field.Type;
                }
                else continue;

                string colName = member.Name;
                int order = -1;
                AttributeData? colAttr = FindEffectiveSqlColumnAttr(member, propSymbol);

                if (IsUnsupportedRowSourceMemberType(memberType) || (member is IFieldSymbol fixedField && fixedField.IsFixedSizeBuffer))
                {
                    colMap.Remove(member.Name);
                    colOrder.Remove(member.Name);
                    if (colAttr is not null)
                    {
                        Location memberLoc = member.Locations.Length > 0 && member.Locations[0].IsInSource
                            ? member.Locations[0]
                            : ctx.TargetNode.GetLocation();
                        return new RowSourceModel(hint, ns, access, typeSymbol.Name, fq, safePrefix, tableName, typeSymbol.IsValueType,
                            EquatableArray<ColumnInfo>.Empty,
                            LocationInfo.FromLocation(memberLoc),
                            $"Type '{typeSymbol.ToDisplayString()}' member '{member.Name}' marked with [SqlColumn] has unsupported type '{memberType.ToDisplayString()}'.");
                    }
                    continue;
                }

                if (colAttr is not null)
                {
                    if (colAttr.ConstructorArguments.Length > 0 && colAttr.ConstructorArguments[0].Value is string ctorName && !string.IsNullOrWhiteSpace(ctorName))
                        colName = ctorName;
                    foreach (KeyValuePair<string, TypedConstant> kv in colAttr.NamedArguments)
                    {
                        if (kv.Key == "ColumnName" && kv.Value.Value is string cn && !string.IsNullOrWhiteSpace(cn)) colName = cn;
                        else if (kv.Key == "Order" && kv.Value.Value is int ord) order = ord;
                    }
                }

                ITypeSymbol coreType = SourceGenHelpers.UnwrapNullable(memberType, out bool isNullableVal);
                bool isRef = coreType.IsReferenceType;
                string nonNullFq = FormatTypeOfSafeFq(coreType);
                var (sqlTypeName, sqlDbTypeExpr, maxLen, prec, scale, typeKind, fieldTypeFq, castPrefix, unwrapKind) = MapSqlType(coreType, nonNullFq);
                RowNullCheckKind nullCheck = DetectNullCheckKind(coreType, compilation, isUdt: typeKind == "udt");
                bool allowNull = isNullableVal || isRef || nullCheck != RowNullCheckKind.None;
                bool isBytes = typeKind == "bytes";
                bool isStr = typeKind == "string";
                bool isDec = sqlTypeName == "decimal";

                int assignedDeclIndex;
                if (colMap.TryGetValue(member.Name, out ColumnInfo? existing))
                {
                    assignedDeclIndex = existing.DeclIndex;
                }
                else
                {
                    assignedDeclIndex = declIndex++;
                    colOrder.Add(member.Name);
                }

                colMap[member.Name] = new ColumnInfo(
                    member.Name, colName, order, assignedDeclIndex, fieldTypeFq, sqlTypeName, sqlDbTypeExpr,
                    maxLen, prec, scale, allowNull, isNullableVal, isRef, isBytes, isStr, isDec, typeKind, castPrefix, nullCheck, unwrapKind);
            }
        }

        var cols = new List<ColumnInfo>(colMap.Count);
        foreach (string key in colOrder)
        {
            if (colMap.TryGetValue(key, out ColumnInfo? ci))
                cols.Add(ci);
        }

        if (cols.Count == 0)
        {
            return new RowSourceModel(hint, ns, access, typeSymbol.Name, fq, safePrefix, tableName, typeSymbol.IsValueType,
                EquatableArray<ColumnInfo>.Empty,
                LocationInfo.FromLocation(ctx.TargetNode.GetLocation()),
                $"Type '{typeSymbol.ToDisplayString()}' marked with [SqlRowSource] has no public readable properties or fields.");
        }

        cols.Sort(static (a, b) =>
        {
            int ha = a.Order >= 0 ? 0 : 1;
            int hb = b.Order >= 0 ? 0 : 1;
            int c = ha.CompareTo(hb);
            if (c != 0) return c;
            if (a.Order >= 0 && b.Order >= 0)
            {
                c = a.Order.CompareTo(b.Order);
                if (c != 0) return c;
            }
            return a.DeclIndex.CompareTo(b.DeclIndex);
        });

        return new RowSourceModel(hint, ns, access, typeSymbol.Name, fq, safePrefix, tableName, typeSymbol.IsValueType,
            EquatableArray<ColumnInfo>.FromList(cols), default, null);
    }

    private static string EscapeIdent(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static void EmitAll(SourceProductionContext spc, ImmutableArray<RowSourceModel?> models)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (RowSourceModel? model in models)
        {
            if (model is null || !seen.Add(model.FullyQualifiedType))
            {
                continue;
            }
            Emit(spc, model);
        }
    }

    private static void Emit(SourceProductionContext spc, RowSourceModel? model)
    {
        if (model is null) return;
        if (model.ErrorMessage is not null)
        {
            spc.ReportDiagnostic(Diagnostic.Create(UnsupportedRowSourceDiagnostic, model.DiagnosticLocation.ToLocation(), model.ErrorMessage));
            return;
        }

        string readerName = $"{model.SafePrefix}DataReader";
        string extName = $"{model.SafePrefix}SqlRowSourceExtensions";
        var sb = new StringBuilder(6144);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.AppendLine($"namespace {model.Namespace}");
            sb.AppendLine("{");
        }

        string ind = string.IsNullOrEmpty(model.Namespace) ? "" : "    ";
        EmitReaderClass(sb, ind, model, readerName);
        sb.AppendLine();
        EmitExtensionClass(sb, ind, model, readerName, extName);

        if (!string.IsNullOrEmpty(model.Namespace))
            sb.AppendLine("}");

        spc.AddSource(model.HintName, SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitReaderClass(StringBuilder sb, string ind, RowSourceModel m, string readerName)
    {
        int n = m.Columns.Length;
        string tFq = m.FullyQualifiedType;
        sb.AppendLine($"{ind}{m.AccessibilityKeyword} sealed class {readerName} : global::System.Data.Common.DbDataReader, global::Morion.SqlClient.ISqlTypedRowSource");
        sb.AppendLine($"{ind}{{");
        sb.AppendLine($"{ind}    private static readonly global::System.Threading.Tasks.Task<bool> s_trueTask = global::System.Threading.Tasks.Task.FromResult(true);");
        sb.AppendLine($"{ind}    private static readonly global::System.Threading.Tasks.Task<bool> s_falseTask = global::System.Threading.Tasks.Task.FromResult(false);");
        sb.AppendLine($"{ind}    private readonly global::System.Collections.Generic.List<{tFq}>? _list;");
        sb.AppendLine($"{ind}    private readonly {tFq}[]? _array;");
        sb.AppendLine($"{ind}    private readonly global::System.Collections.Generic.IEnumerator<{tFq}>? _enumerator;");
        sb.AppendLine($"{ind}    private int _index = -1;");
        sb.AppendLine($"{ind}    private {tFq} _current = default!;");
        sb.AppendLine($"{ind}    private {tFq} _peeked = default!;");
        sb.AppendLine($"{ind}    private bool _hasPeeked;");
        sb.AppendLine($"{ind}    private bool _hasRows;");
        sb.AppendLine($"{ind}    private bool _hasRowsKnown;");
        sb.AppendLine($"{ind}    private bool _hasCurrent;");
        sb.AppendLine($"{ind}    private bool _eof;");
        sb.AppendLine($"{ind}    private bool _noMoreResults;");
        sb.AppendLine($"{ind}    private bool _isClosed;");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public {readerName}(global::System.Collections.Generic.IEnumerable<{tFq}> rows)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (rows is null) throw new global::System.ArgumentNullException(nameof(rows));");
        sb.AppendLine($"{ind}        if (rows is {tFq}[] arr) {{ _array = arr; _hasRows = arr.Length > 0; _hasRowsKnown = true; }}");
        sb.AppendLine($"{ind}        else if (rows is global::System.Collections.Generic.List<{tFq}> list) {{ _list = list; _hasRows = list.Count > 0; _hasRowsKnown = true; }}");
        sb.AppendLine($"{ind}        else");
        sb.AppendLine($"{ind}        {{");
        sb.AppendLine($"{ind}            if (rows is global::System.Collections.Generic.ICollection<{tFq}> coll) {{ _hasRows = coll.Count > 0; _hasRowsKnown = true; }}");
        sb.AppendLine($"{ind}            else if (rows is global::System.Collections.Generic.IReadOnlyCollection<{tFq}> roColl) {{ _hasRows = roColl.Count > 0; _hasRowsKnown = true; }}");
        sb.AppendLine($"{ind}            _enumerator = rows.GetEnumerator();");
        sb.AppendLine($"{ind}        }}");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override int Depth => 0;");
        sb.AppendLine($"{ind}    public override int FieldCount => {n};");
        sb.AppendLine($"{ind}    public override bool HasRows");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        get");
        sb.AppendLine($"{ind}        {{");
        sb.AppendLine($"{ind}            if (_isClosed || _noMoreResults) return false;");
        sb.AppendLine($"{ind}            if (_hasRowsKnown) return _hasRows;");
        sb.AppendLine($"{ind}            if (_enumerator!.MoveNext()) {{ _peeked = _enumerator.Current; _hasPeeked = true; _hasRows = true; _hasRowsKnown = true; return true; }}");
        sb.AppendLine($"{ind}            _eof = true; _hasRows = false; _hasRowsKnown = true; return false;");
        sb.AppendLine($"{ind}        }}");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine($"{ind}    public override bool IsClosed => _isClosed;");
        sb.AppendLine($"{ind}    public override int RecordsAffected => -1;");
        sb.AppendLine($"{ind}    public override object this[int ordinal] => GetValue(ordinal);");
        sb.AppendLine($"{ind}    public override object this[string name] => GetValue(GetOrdinal(name));");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override bool Read()");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (_isClosed) throw new global::System.InvalidOperationException(\"Reader is closed.\");");
        sb.AppendLine($"{ind}        if (_eof) {{ _hasCurrent = false; return false; }}");
        sb.AppendLine($"{ind}        if (_array is not null) {{ int next = _index + 1; if ((uint)next < (uint)_array.Length) {{ _index = next; _current = _array[next]; _hasCurrent = true; return true; }} _eof = true; _hasCurrent = false; _current = default!; return false; }}");
        sb.AppendLine($"{ind}        if (_list is not null) {{ int next = _index + 1; if ((uint)next < (uint)_list.Count) {{ _index = next; _current = _list[next]; _hasCurrent = true; return true; }} _eof = true; _hasCurrent = false; _current = default!; return false; }}");
        sb.AppendLine($"{ind}        if (_hasPeeked) {{ _current = _peeked; _peeked = default!; _hasPeeked = false; _hasCurrent = true; return true; }}");
        sb.AppendLine($"{ind}        if (_enumerator!.MoveNext()) {{ _current = _enumerator.Current; _hasCurrent = true; if (!_hasRowsKnown) {{ _hasRows = true; _hasRowsKnown = true; }} return true; }}");
        sb.AppendLine($"{ind}        if (!_hasRowsKnown) {{ _hasRows = false; _hasRowsKnown = true; }}");
        sb.AppendLine($"{ind}        _eof = true; _hasCurrent = false; _current = default!; return false;");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override global::System.Threading.Tasks.Task<bool> ReadAsync(global::System.Threading.CancellationToken cancellationToken)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (cancellationToken.IsCancellationRequested) return global::System.Threading.Tasks.Task.FromCanceled<bool>(cancellationToken);");
        sb.AppendLine($"{ind}        try {{ return Read() ? s_trueTask : s_falseTask; }}");
        sb.AppendLine($"{ind}        catch (global::System.Exception __ex) {{ return global::System.Threading.Tasks.Task.FromException<bool>(__ex); }}");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override bool NextResult()");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (_isClosed) throw new global::System.InvalidOperationException(\"Reader is closed.\");");
        sb.AppendLine($"{ind}        _eof = true; _noMoreResults = true; _hasCurrent = false; _current = default!; _hasPeeked = false; _peeked = default!;");
        sb.AppendLine($"{ind}        return false;");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override global::System.Threading.Tasks.Task<bool> NextResultAsync(global::System.Threading.CancellationToken cancellationToken)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (cancellationToken.IsCancellationRequested) return global::System.Threading.Tasks.Task.FromCanceled<bool>(cancellationToken);");
        sb.AppendLine($"{ind}        try {{ return NextResult() ? s_trueTask : s_falseTask; }}");
        sb.AppendLine($"{ind}        catch (global::System.Exception __ex) {{ return global::System.Threading.Tasks.Task.FromException<bool>(__ex); }}");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override void Close() {{ if (!_isClosed) {{ _isClosed = true; _eof = true; _noMoreResults = true; _hasCurrent = false; _current = default!; _hasPeeked = false; _peeked = default!; _enumerator?.Dispose(); }} }}");
        sb.AppendLine($"{ind}    protected override void Dispose(bool disposing) {{ if (disposing) Close(); }}");
        sb.AppendLine();

        EmitIsDbNull(sb, ind, m);
        EmitGetValue(sb, ind, m);
        EmitMetadataMethods(sb, ind, m);
        EmitTypedGetters(sb, ind, m);
        EmitISqlTypedRowSource(sb, ind, m);
        sb.AppendLine($"{ind}}}");
    }

    private static string BuildValueExpr(ColumnInfo c, string nonNullVar, bool forGetValue)
    {
        string inner = c.UnwrapKind switch
        {
            RowUnwrapKind.DotValue => $"({nonNullVar}).Value",
            RowUnwrapKind.SqlCharsValue => $"({nonNullVar}).ToSqlString().Value",
            _ => forGetValue && c.TypeKind == "char" ? $"({nonNullVar}).ToString()" : nonNullVar
        };
        return c.CastPrefix is not null ? $"unchecked({c.CastPrefix}({inner}))" : inner;
    }

    private static string BuildNonNullCoreExpr(ColumnInfo c, string member)
    {
        if (c.IsNullableValueType)
        {
            return c.NullCheck != RowNullCheckKind.None
                ? $"(_current.{member} ?? throw new global::System.Data.SqlTypes.SqlNullValueException())"
                : $"_current.{member}!.Value";
        }
        if (c.IsReferenceType)
        {
            return c.NullCheck != RowNullCheckKind.None
                ? $"(_current.{member} ?? throw new global::System.Data.SqlTypes.SqlNullValueException())"
                : $"_current.{member}!";
        }
        return $"_current.{member}";
    }

    private static void EmitIsDbNull(StringBuilder sb, string ind, RowSourceModel m)
    {
        int n = m.Columns.Length;
        sb.AppendLine($"{ind}    public override bool IsDBNull(int ordinal)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        for (int i = 0; i < n; i++)
        {
            ColumnInfo c = m.Columns[i];
            string member = EscapeIdent(c.MemberName);
            string expr = c.NullCheck switch
            {
                RowNullCheckKind.DirectIsNullProperty => c.IsNullableValueType || c.IsReferenceType
                    ? $"_current.{member} is not {{ }} __n{i} || __n{i}.IsNull"
                    : $"_current.{member}.IsNull",
                RowNullCheckKind.ExplicitINullable => c.IsNullableValueType || c.IsReferenceType
                    ? $"_current.{member} is not {{ }} __n{i} || ((global::System.Data.SqlTypes.INullable)__n{i}).IsNull"
                    : $"((global::System.Data.SqlTypes.INullable)_current.{member}).IsNull",
                _ => c.IsNullableValueType ? $"!_current.{member}.HasValue"
                    : c.IsReferenceType ? $"_current.{member} is null" : "false"
            };
            sb.AppendLine($"{ind}            {i} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
    }

    private static void EmitGetValue(StringBuilder sb, string ind, RowSourceModel m)
    {
        int n = m.Columns.Length;
        sb.AppendLine($"{ind}    public override object GetValue(int ordinal)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        return ordinal switch");
        sb.AppendLine($"{ind}        {{");
        for (int i = 0; i < n; i++)
        {
            ColumnInfo c = m.Columns[i];
            string member = EscapeIdent(c.MemberName);
            bool hasTransform = c.CastPrefix is not null || c.UnwrapKind != RowUnwrapKind.None || c.TypeKind == "char";
            string expr;
            if (c.NullCheck == RowNullCheckKind.DirectIsNullProperty)
            {
                expr = $"_current.{member} is {{ IsNull: false }} __v{i} ? (object)({BuildValueExpr(c, $"__v{i}", forGetValue: true)}) : global::System.DBNull.Value";
            }
            else if (c.NullCheck == RowNullCheckKind.ExplicitINullable)
            {
                expr = c.IsNullableValueType || c.IsReferenceType
                    ? $"_current.{member} is {{ }} __v{i} && !((global::System.Data.SqlTypes.INullable)__v{i}).IsNull ? (object)({BuildValueExpr(c, $"__v{i}", forGetValue: true)}) : global::System.DBNull.Value"
                    : $"_current.{member} is var __v{i} && !((global::System.Data.SqlTypes.INullable)__v{i}).IsNull ? (object)({BuildValueExpr(c, $"__v{i}", forGetValue: true)}) : global::System.DBNull.Value";
            }
            else if (c.IsNullableValueType || c.IsReferenceType)
            {
                expr = hasTransform
                    ? $"_current.{member} is {{ }} __v{i} ? (object)({BuildValueExpr(c, $"__v{i}", forGetValue: true)}) : global::System.DBNull.Value"
                    : $"(object?)_current.{member} ?? global::System.DBNull.Value";
            }
            else
            {
                expr = $"(object)({BuildValueExpr(c, $"_current.{member}", forGetValue: true)})";
            }
            sb.AppendLine($"{ind}            {i} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override int GetValues(object[] values)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (values is null) throw new global::System.ArgumentNullException(nameof(values));");
        sb.AppendLine($"{ind}        if (!_hasCurrent) throw new global::System.InvalidOperationException(\"No current row.\");");
        sb.AppendLine($"{ind}        int count = global::System.Math.Min(values.Length, {n});");
        sb.AppendLine($"{ind}        for (int i = 0; i < count; i++) values[i] = GetValue(i);");
        sb.AppendLine($"{ind}        return count;");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
    }

    private static void EmitMetadataMethods(StringBuilder sb, string ind, RowSourceModel m)
    {
        int n = m.Columns.Length;
        sb.AppendLine($"{ind}    public override string GetName(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++)
            sb.AppendLine($"{ind}        {i} => {SourceGenHelpers.EscapeStringLiteral(m.Columns[i].ColumnName)},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override int GetOrdinal(string name)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        global::System.ArgumentNullException.ThrowIfNull(name);");
        for (int i = 0; i < n; i++)
            sb.AppendLine($"{ind}        if (string.Equals(name, {SourceGenHelpers.EscapeStringLiteral(m.Columns[i].ColumnName)}, global::System.StringComparison.Ordinal)) return {i};");
        for (int i = 0; i < n; i++)
            sb.AppendLine($"{ind}        if (string.Equals(name, {SourceGenHelpers.EscapeStringLiteral(m.Columns[i].ColumnName)}, global::System.StringComparison.OrdinalIgnoreCase)) return {i};");
        sb.AppendLine($"{ind}        throw new global::System.IndexOutOfRangeException(name);");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    [return: global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties | global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicFields)]");
        sb.AppendLine($"{ind}    public override global::System.Type GetFieldType(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++)
            sb.AppendLine($"{ind}        {i} => typeof({m.Columns[i].FieldTypeFq}),");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override string GetDataTypeName(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++)
            sb.AppendLine($"{ind}        {i} => {SourceGenHelpers.EscapeStringLiteral(m.Columns[i].SqlTypeName)},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public override global::System.Data.DataTable GetSchemaTable()");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        var dt = new global::System.Data.DataTable(\"SchemaTable\") {{ Locale = global::System.Globalization.CultureInfo.InvariantCulture }};");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.ColumnName, typeof(string));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.ColumnOrdinal, typeof(int));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.ColumnSize, typeof(int));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.NumericPrecision, typeof(short));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.NumericScale, typeof(short));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.AllowDBNull, typeof(bool));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.IsKey, typeof(bool));");
        sb.AppendLine($"{ind}        dt.Columns.Add(global::System.Data.Common.SchemaTableColumn.DataType, typeof(object));");
        for (int i = 0; i < n; i++)
        {
            ColumnInfo c = m.Columns[i];
            string precExpr = c.IsDecimal ? $"(object)(short){c.Precision}" : "global::System.DBNull.Value";
            string scaleExpr = c.IsDecimal ? $"(object)(short){c.Scale}" : "global::System.DBNull.Value";
            sb.AppendLine($"{ind}        dt.Rows.Add({SourceGenHelpers.EscapeStringLiteral(c.ColumnName)}, {i}, -1, {precExpr}, {scaleExpr}, {(c.AllowDbNull ? "true" : "false")}, false, typeof({c.FieldTypeFq}));");
        }
        sb.AppendLine($"{ind}        return dt;");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
    }

    private static void EmitTypedSwitchGetter(StringBuilder sb, string ind, string signature, RowSourceModel m, string kind, string fallbackExpr)
    {
        var matches = new List<(int Ordinal, ColumnInfo Col)>();
        for (int i = 0; i < m.Columns.Length; i++)
        {
            if (m.Columns[i].TypeKind == kind)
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
            string expr = BuildValueExpr(c, rawExpr, forGetValue: false);
            sb.AppendLine($"{ind}            {ord} => {expr},");
        }
        sb.AppendLine($"{ind}            _ => {fallbackExpr}");
        sb.AppendLine($"{ind}        }};");
        sb.AppendLine($"{ind}    }}");
    }

    private static void EmitTypedGetters(StringBuilder sb, string ind, RowSourceModel m)
    {
        EmitTypedSwitchGetter(sb, ind, "public override bool GetBoolean(int ordinal)", m, "bool", "(bool)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override byte GetByte(int ordinal)", m, "byte", "(byte)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override char GetChar(int ordinal)", m, "char", "(char)GetValue(ordinal)");
        EmitDateTimeGetter(sb, ind, m);
        EmitTypedSwitchGetter(sb, ind, "public override decimal GetDecimal(int ordinal)", m, "decimal", "(decimal)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override double GetDouble(int ordinal)", m, "double", "(double)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override float GetFloat(int ordinal)", m, "float", "(float)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override global::System.Guid GetGuid(int ordinal)", m, "Guid", "(global::System.Guid)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override short GetInt16(int ordinal)", m, "short", "(short)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override int GetInt32(int ordinal)", m, "int", "(int)GetValue(ordinal)");
        EmitTypedSwitchGetter(sb, ind, "public override long GetInt64(int ordinal)", m, "long", "(long)GetValue(ordinal)");
        EmitStringGetter(sb, ind, m);
        sb.AppendLine($"{ind}    public override global::System.Collections.IEnumerator GetEnumerator() => new global::System.Data.Common.DbEnumerator(this, closeReader: false);");
        sb.AppendLine($"{ind}    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (IsDBNull(ordinal)) throw new global::System.Data.SqlTypes.SqlNullValueException();");
        sb.AppendLine($"{ind}        byte[] data = ((global::Morion.SqlClient.ISqlTypedRowSource)this).GetBytesDirect(ordinal);");
        sb.AppendLine($"{ind}        if (buffer is null) return data.LongLength;");
        sb.AppendLine($"{ind}        if (dataOffset < 0) throw new global::System.ArgumentOutOfRangeException(nameof(dataOffset));");
        sb.AppendLine($"{ind}        if (bufferOffset < 0) throw new global::System.ArgumentOutOfRangeException(nameof(bufferOffset));");
        sb.AppendLine($"{ind}        if (length < 0) throw new global::System.ArgumentOutOfRangeException(nameof(length));");
        sb.AppendLine($"{ind}        if (bufferOffset > buffer.Length || length > buffer.Length - bufferOffset) throw new global::System.ArgumentOutOfRangeException(nameof(length));");
        sb.AppendLine($"{ind}        if (dataOffset >= data.LongLength) return 0;");
        sb.AppendLine($"{ind}        int avail = (int)global::System.Math.Min(length, data.LongLength - dataOffset);");
        sb.AppendLine($"{ind}        if (avail > 0) global::System.Array.Copy(data, (int)dataOffset, buffer, bufferOffset, avail);");
        sb.AppendLine($"{ind}        return avail;");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine($"{ind}    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (IsDBNull(ordinal)) throw new global::System.Data.SqlTypes.SqlNullValueException();");
        sb.AppendLine($"{ind}        string s = GetString(ordinal);");
        sb.AppendLine($"{ind}        if (buffer is null) return s.Length;");
        sb.AppendLine($"{ind}        if (dataOffset < 0) throw new global::System.ArgumentOutOfRangeException(nameof(dataOffset));");
        sb.AppendLine($"{ind}        if (bufferOffset < 0) throw new global::System.ArgumentOutOfRangeException(nameof(bufferOffset));");
        sb.AppendLine($"{ind}        if (length < 0) throw new global::System.ArgumentOutOfRangeException(nameof(length));");
        sb.AppendLine($"{ind}        if (bufferOffset > buffer.Length || length > buffer.Length - bufferOffset) throw new global::System.ArgumentOutOfRangeException(nameof(length));");
        sb.AppendLine($"{ind}        if (dataOffset >= s.Length) return 0;");
        sb.AppendLine($"{ind}        int avail = (int)global::System.Math.Min(length, s.Length - dataOffset);");
        sb.AppendLine($"{ind}        if (avail > 0) s.CopyTo((int)dataOffset, buffer, bufferOffset, avail);");
        sb.AppendLine($"{ind}        return avail;");
        sb.AppendLine($"{ind}    }}");
    }

    private static void EmitISqlTypedRowSource(StringBuilder sb, string ind, RowSourceModel m)
    {
        int n = m.Columns.Length;
        sb.AppendLine();
        sb.AppendLine($"{ind}    int global::Morion.SqlClient.ISqlTypedRowSource.FieldCount => {n};");
        sb.AppendLine($"{ind}    string global::Morion.SqlClient.ISqlTypedRowSource.GetColumnName(int ordinal) => GetName(ordinal);");
        sb.AppendLine($"{ind}    global::System.Data.SqlDbType global::Morion.SqlClient.ISqlTypedRowSource.GetColumnSqlDbType(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++) sb.AppendLine($"{ind}        {i} => {m.Columns[i].SqlDbTypeExpr},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine($"{ind}    int global::Morion.SqlClient.ISqlTypedRowSource.GetColumnMaxLength(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++) sb.AppendLine($"{ind}        {i} => {m.Columns[i].MaxLength},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine($"{ind}    byte global::Morion.SqlClient.ISqlTypedRowSource.GetColumnPrecision(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++) sb.AppendLine($"{ind}        {i} => {m.Columns[i].Precision},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine($"{ind}    byte global::Morion.SqlClient.ISqlTypedRowSource.GetColumnScale(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++) sb.AppendLine($"{ind}        {i} => {m.Columns[i].Scale},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine($"{ind}    bool global::Morion.SqlClient.ISqlTypedRowSource.GetColumnAllowDbNull(int ordinal) => ordinal switch");
        sb.AppendLine($"{ind}    {{");
        for (int i = 0; i < n; i++) sb.AppendLine($"{ind}        {i} => {(m.Columns[i].AllowDbNull ? "true" : "false")},");
        sb.AppendLine($"{ind}        _ => throw new global::System.IndexOutOfRangeException()");
        sb.AppendLine($"{ind}    }};");
        sb.AppendLine($"{ind}    global::System.Type global::Morion.SqlClient.ISqlTypedRowSource.GetColumnFieldType(int ordinal) => GetFieldType(ordinal);");
        sb.AppendLine($"{ind}    bool global::Morion.SqlClient.ISqlTypedRowSource.ReadRow() => Read();");
        sb.AppendLine($"{ind}    bool global::Morion.SqlClient.ISqlTypedRowSource.IsNull(int ordinal) => IsDBNull(ordinal);");
        sb.AppendLine($"{ind}    bool global::Morion.SqlClient.ISqlTypedRowSource.GetBooleanDirect(int ordinal) => GetBoolean(ordinal);");
        sb.AppendLine($"{ind}    byte global::Morion.SqlClient.ISqlTypedRowSource.GetByteDirect(int ordinal) => GetByte(ordinal);");
        sb.AppendLine($"{ind}    short global::Morion.SqlClient.ISqlTypedRowSource.GetInt16Direct(int ordinal) => GetInt16(ordinal);");
        sb.AppendLine($"{ind}    int global::Morion.SqlClient.ISqlTypedRowSource.GetInt32Direct(int ordinal) => GetInt32(ordinal);");
        sb.AppendLine($"{ind}    long global::Morion.SqlClient.ISqlTypedRowSource.GetInt64Direct(int ordinal) => GetInt64(ordinal);");
        sb.AppendLine($"{ind}    float global::Morion.SqlClient.ISqlTypedRowSource.GetFloatDirect(int ordinal) => GetFloat(ordinal);");
        sb.AppendLine($"{ind}    double global::Morion.SqlClient.ISqlTypedRowSource.GetDoubleDirect(int ordinal) => GetDouble(ordinal);");
        sb.AppendLine($"{ind}    decimal global::Morion.SqlClient.ISqlTypedRowSource.GetDecimalDirect(int ordinal) => GetDecimal(ordinal);");
        sb.AppendLine($"{ind}    string global::Morion.SqlClient.ISqlTypedRowSource.GetStringDirect(int ordinal) => GetString(ordinal);");
        sb.AppendLine($"{ind}    global::System.Guid global::Morion.SqlClient.ISqlTypedRowSource.GetGuidDirect(int ordinal) => GetGuid(ordinal);");
        sb.AppendLine($"{ind}    global::System.DateTime global::Morion.SqlClient.ISqlTypedRowSource.GetDateTimeDirect(int ordinal) => GetDateTime(ordinal);");
        EmitTypedSwitchGetter(sb, ind, "global::System.DateTimeOffset global::Morion.SqlClient.ISqlTypedRowSource.GetDateTimeOffsetDirect(int ordinal)", m, "DateTimeOffset", "(global::System.DateTimeOffset)GetValue(ordinal)");
        EmitTimeSpanDirectGetter(sb, ind, m);
        EmitBytesDirectGetter(sb, ind, m);
    }

    private static void EmitExtensionClass(StringBuilder sb, string ind, RowSourceModel m, string readerName, string extName)
    {
        sb.AppendLine($"{ind}{m.AccessibilityKeyword} static class {extName}");
        sb.AppendLine($"{ind}{{");
        sb.AppendLine($"{ind}    public static global::System.Data.Common.DbDataReader ToSqlDataReader(this global::System.Collections.Generic.IEnumerable<{m.FullyQualifiedType}> rows)");
        sb.AppendLine($"{ind}        => new {readerName}(rows);");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public static void WriteToServer(this global::Microsoft.Data.SqlClient.SqlBulkCopy bulkCopy, global::System.Collections.Generic.IEnumerable<{m.FullyQualifiedType}> rows)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (bulkCopy is null) throw new global::System.ArgumentNullException(nameof(bulkCopy));");
        if (m.TableName is not null)
            sb.AppendLine($"{ind}        if (string.IsNullOrEmpty(bulkCopy.DestinationTableName)) bulkCopy.DestinationTableName = {SourceGenHelpers.EscapeStringLiteral(m.TableName)};");
        sb.AppendLine($"{ind}        using var reader = new {readerName}(rows);");
        sb.AppendLine($"{ind}        bulkCopy.WriteToServer(reader);");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine();
        sb.AppendLine($"{ind}    public static async global::System.Threading.Tasks.Task WriteToServerAsync(this global::Microsoft.Data.SqlClient.SqlBulkCopy bulkCopy, global::System.Collections.Generic.IEnumerable<{m.FullyQualifiedType}> rows, global::System.Threading.CancellationToken cancellationToken = default)");
        sb.AppendLine($"{ind}    {{");
        sb.AppendLine($"{ind}        if (bulkCopy is null) throw new global::System.ArgumentNullException(nameof(bulkCopy));");
        if (m.TableName is not null)
            sb.AppendLine($"{ind}        if (string.IsNullOrEmpty(bulkCopy.DestinationTableName)) bulkCopy.DestinationTableName = {SourceGenHelpers.EscapeStringLiteral(m.TableName)};");
        sb.AppendLine($"{ind}        using var reader = new {readerName}(rows);");
        sb.AppendLine($"{ind}        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);");
        sb.AppendLine($"{ind}    }}");
        sb.AppendLine($"{ind}}}");
    }
}
