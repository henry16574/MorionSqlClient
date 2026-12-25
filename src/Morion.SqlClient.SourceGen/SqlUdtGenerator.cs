using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

[Generator(LanguageNames.CSharp)]
public sealed class SqlUdtGenerator : IIncrementalGenerator
{
    private const string SqlUdtAttr = "Morion.SqlClient.SqlUdtAttribute";
    private const string SqlUserDefinedTypeAttr = "Microsoft.SqlServer.Server.SqlUserDefinedTypeAttribute";
    private const string BinarySerializeIface = "Microsoft.SqlServer.Server.IBinarySerialize";

    private static readonly DiagnosticDescriptor UnsupportedUdtDiagnostic = new(
        id: "MSQL001",
        title: "Unsupported SQL UDT configuration for Morion.SqlClient",
        messageFormat: "{0}",
        category: "Morion.SqlClient.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private const int MaxStackAllocBytes = 1024;
    private const string FieldOffsetAttr = "System.Runtime.InteropServices.FieldOffsetAttribute";

    private sealed record NativeFieldStep(
        string OwnerTypeFq,
        string FieldName,
        string FieldTypeFq,
        bool NeedsUnsafeAccessor);

    private sealed record NativeFieldInfo(
        EquatableArray<NativeFieldStep> Steps,
        string ReaderMethod,
        string WriterCast,
        int ByteSize);

    private sealed record UdtCandidate(
        string FullyQualifiedType,
        string SafeName,
        string SqlName,
        string AssemblyQualifiedName,
        int Format,
        int MaxByteSize,
        bool HasExplicitMaxByteSize,
        bool IsFixedLength,
        bool IsByteOrdered,
        bool IsValueType,
        bool HasNullProperty,
        bool HasParameterlessCtor,
        bool ImplementsIBinarySerialize,
        EquatableArray<NativeFieldInfo> NativeFields,
        LocationInfo DiagnosticLocation,
        string? ErrorMessage);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var sqlUdt = context.SyntaxProvider.ForAttributeWithMetadataName(
            SqlUdtAttr,
            static (_, _) => true,
            static (ctx, _) => ExtractCandidate(ctx, isSqlUdtAttr: true));

        var clrUdt = context.SyntaxProvider.ForAttributeWithMetadataName(
            SqlUserDefinedTypeAttr,
            static (_, _) => true,
            static (ctx, _) => ExtractCandidate(ctx, isSqlUdtAttr: false));

        var combined = sqlUdt.Collect().Combine(clrUdt.Collect());
        context.RegisterSourceOutput(combined, static (spc, pair) => Execute(spc, pair.Left, pair.Right));
    }

    private static UdtCandidate? ExtractCandidate(GeneratorAttributeSyntaxContext ctx, bool isSqlUdtAttr)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        AttributeData attr = ctx.Attributes[0];
        Compilation compilation = ctx.SemanticModel.Compilation;
        string fq = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string fullMeta = GetFullMetadataName(typeSymbol);
        string asmFullName = typeSymbol.ContainingAssembly.Identity.ToString();
        string aqn = $"{fullMeta}, {asmFullName}";

        int format = 2; // Format.UserDefined
        string sqlName = typeSymbol.Name;
        int maxByteSize = 0;
        bool isFixedLength = false;
        bool isByteOrdered = false;

        if (!isSqlUdtAttr && attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int ctorFmt)
        {
            format = ctorFmt;
        }

        foreach (KeyValuePair<string, TypedConstant> kv in attr.NamedArguments)
        {
            switch (kv.Key)
            {
                case "SqlName":
                case "Name":
                    if (kv.Value.Value is string s && !string.IsNullOrWhiteSpace(s)) sqlName = s;
                    break;
                case "Format":
                    if (kv.Value.Value is int fmt) format = fmt;
                    break;
                case "MaxByteSize":
                    if (kv.Value.Value is int mbs) maxByteSize = mbs;
                    break;
                case "IsFixedLength":
                    if (kv.Value.Value is bool fl) isFixedLength = fl;
                    break;
                case "IsByteOrdered":
                    if (kv.Value.Value is bool bo) isByteOrdered = bo;
                    break;
            }
        }

        bool hasExplicitMaxByteSize = maxByteSize > 0;
        string safeName = $"{SourceGenHelpers.MakeSafeIdentifier(fullMeta)}_{SourceGenHelpers.ComputeStableHashHex(fullMeta)}";
        if (typeSymbol.IsRefLikeType || typeSymbol.IsAbstract || !IsAccessibleFromGenerated(typeSymbol, compilation))
        {
            return new UdtCandidate(fq, safeName, sqlName, aqn,
                format, maxByteSize, hasExplicitMaxByteSize, isFixedLength, isByteOrdered, typeSymbol.IsValueType, false, false, false,
                EquatableArray<NativeFieldInfo>.Empty,
                LocationInfo.FromLocation(ctx.TargetNode.GetLocation()),
                $"UDT '{typeSymbol.ToDisplayString()}' must be a non-abstract, non-generic, non-ref-struct, non-file-local public or internal class/struct.");
        }

        bool hasNullProp = typeSymbol.GetMembers("Null").OfType<IPropertySymbol>()
            .Any(p => !p.IsIndexer && p.IsStatic && p.GetMethod is not null &&
                      compilation.IsSymbolAccessibleWithin(p.GetMethod, compilation.Assembly) &&
                      SymbolEqualityComparer.Default.Equals(p.Type, typeSymbol) &&
                      p.Type.NullableAnnotation != NullableAnnotation.Annotated);
        bool hasCtor = SourceGenHelpers.HasAccessibleParameterlessCtor(typeSymbol, compilation);
        bool implBinary = typeSymbol.AllInterfaces.Any(i => i.ToDisplayString() == BinarySerializeIface);

        var nativeFields = EquatableArray<NativeFieldInfo>.Empty;
        string? error = null;

        if (format == 2)
        {
            if (isSqlUdtAttr && maxByteSize == 0)
            {
                maxByteSize = 8000;
            }
            if (!implBinary)
                error = $"UDT '{typeSymbol.ToDisplayString()}' specifies Format.UserDefined but does not implement {BinarySerializeIface}.";
            else if (!hasCtor)
                error = $"UDT '{typeSymbol.ToDisplayString()}' must have an accessible parameterless constructor for AOT deserialization.";
            else if (HasUnsatisfiedRequiredMembers(typeSymbol, compilation))
                error = $"Format.UserDefined UDT '{typeSymbol.ToDisplayString()}' declares required members without [SetsRequiredMembers] on its parameterless constructor.";
        }
        else if (format == 1)
        {
            if (!typeSymbol.IsValueType || typeSymbol.TypeKind != TypeKind.Struct)
            {
                error = $"UDT '{typeSymbol.ToDisplayString()}' specifies Format.Native but is not a struct.";
            }
            else if (!TryCollectNativeFields(
                typeSymbol,
                compilation,
                new List<NativeFieldStep>(),
                new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default),
                out List<NativeFieldInfo> collected,
                out int nativeSize,
                out _,
                out string? fieldErr))
            {
                error = fieldErr;
            }
            else if (collected.Count == 0)
            {
                error = $"Format.Native UDT '{typeSymbol.ToDisplayString()}' has no serializable instance fields.";
            }
            else
            {
                nativeFields = EquatableArray<NativeFieldInfo>.FromList(collected);
                if (maxByteSize <= 0) maxByteSize = nativeSize;
            }
        }
        else
        {
            error = $"UDT '{typeSymbol.ToDisplayString()}' uses unsupported Format value ({format}).";
        }

        LocationInfo diagnosticLocation = error is not null
            ? LocationInfo.FromLocation(ctx.TargetNode.GetLocation())
            : default;

        return new UdtCandidate(fq, safeName, sqlName, aqn,
            format, maxByteSize, hasExplicitMaxByteSize, isFixedLength, isByteOrdered, typeSymbol.IsValueType,
            hasNullProp, hasCtor, implBinary, nativeFields, diagnosticLocation, error);
    }

    private static string GetFullMetadataName(INamedTypeSymbol typeSymbol)
    {
        var names = new List<string>();
        for (INamedTypeSymbol? cur = typeSymbol; cur is not null; cur = cur.ContainingType)
        {
            names.Add(cur.MetadataName);
        }
        names.Reverse();
        string typePath = string.Join("+", names);
        string ns = SourceGenHelpers.GetUnescapedNamespace(typeSymbol.ContainingNamespace);
        return string.IsNullOrEmpty(ns) ? typePath : $"{ns}.{typePath}";
    }

    private static bool IsAccessibleFromGenerated(INamedTypeSymbol typeSymbol, Compilation compilation)
    {
        if (!compilation.IsSymbolAccessibleWithin(typeSymbol, compilation.Assembly))
            return false;

        for (INamedTypeSymbol? cur = typeSymbol; cur is not null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal || cur.IsGenericType)
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryCollectNativeFields(
        INamedTypeSymbol structType,
        Compilation compilation,
        List<NativeFieldStep> prefixSteps,
        HashSet<INamedTypeSymbol> visited,
        out List<NativeFieldInfo> result,
        out int totalBytes,
        out int layoutSpanBytes,
        out string? error)
    {
        result = new List<NativeFieldInfo>();
        totalBytes = 0;
        layoutSpanBytes = 0;
        error = null;

        if (!visited.Add(structType))
        {
            error = $"Format.Native UDT '{structType.ToDisplayString()}' has a recursive struct field cycle.";
            return false;
        }

        try
        {
            if (structType.IsRefLikeType)
            {
                error = $"Format.Native UDT '{structType.ToDisplayString()}' cannot use ref struct types.";
                return false;
            }
            if (SourceGenHelpers.HasAttribute(structType, "System.Runtime.CompilerServices.InlineArrayAttribute"))
            {
                error = $"Format.Native UDT '{structType.ToDisplayString()}' does not support [InlineArray] struct types.";
                return false;
            }

            bool isExplicitLayout;
            Dictionary<string, int>? metadataFieldOffsets = null;
            bool isMetadataStruct = structType.DeclaringSyntaxReferences.Length == 0
                || (structType.Locations.Length > 0 && structType.Locations.All(static l => l.IsInMetadata));

            if (isMetadataStruct)
            {
                if (!SourceGenHelpers.TryReadMetadataStructLayout(structType, compilation, out TypeAttributes peLayout, out metadataFieldOffsets))
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' uses metadata struct whose layout cannot be verified.";
                    return false;
                }
                if (peLayout == TypeAttributes.AutoLayout)
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' uses unsupported LayoutKind.Auto.";
                    return false;
                }
                if (peLayout == TypeAttributes.ExplicitLayout)
                {
                    isExplicitLayout = true;
                }
                else if (peLayout == TypeAttributes.SequentialLayout)
                {
                    isExplicitLayout = false;
                }
                else
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' uses unsupported struct layout ({peLayout}).";
                    return false;
                }
            }
            else
            {
                AttributeData? layoutAttr = SourceGenHelpers.FindAttribute(structType, "System.Runtime.InteropServices.StructLayoutAttribute");
                int? layoutKindVal = null;
                if (layoutAttr is not null && layoutAttr.ConstructorArguments.Length > 0)
                {
                    object? rawKind = layoutAttr.ConstructorArguments[0].Value;
                    if (rawKind is int iv) layoutKindVal = iv;
                    else if (rawKind is short sv) layoutKindVal = sv;
                }
                if (layoutKindVal.HasValue)
                {
                    if (layoutKindVal.Value == (int)System.Runtime.InteropServices.LayoutKind.Auto)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' uses unsupported LayoutKind.Auto.";
                        return false;
                    }
                    if (layoutKindVal.Value == (int)System.Runtime.InteropServices.LayoutKind.Explicit)
                    {
                        isExplicitLayout = true;
                    }
                    else if (layoutKindVal.Value == (int)System.Runtime.InteropServices.LayoutKind.Sequential)
                    {
                        isExplicitLayout = false;
                    }
                    else
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' uses unsupported LayoutKind ({layoutKindVal.Value}).";
                        return false;
                    }
                }
                else
                {
                    isExplicitLayout = false;
                }
            }

            var instanceFields = new List<(IFieldSymbol Field, int DeclOrder, int? ExplicitOffset)>();
            int declOrder = 0;
            bool hasAnyExplicitOffset = false;

            foreach (IFieldSymbol field in structType.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic || field.IsConst) continue;
                if (field.IsFixedSizeBuffer)
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' uses an unsupported fixed-size buffer.";
                    return false;
                }
                int? explicitOffset = null;
                if (isMetadataStruct)
                {
                    if (isExplicitLayout)
                    {
                        if (metadataFieldOffsets is not null &&
                            metadataFieldOffsets.TryGetValue(field.Name, out int metaOff) &&
                            metaOff >= 0)
                        {
                            explicitOffset = metaOff;
                            hasAnyExplicitOffset = true;
                        }
                        else
                        {
                            error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' in explicit layout must specify [FieldOffset].";
                            return false;
                        }
                    }
                }
                else
                {
                    AttributeData? offsetAttr = SourceGenHelpers.FindAttribute(field, FieldOffsetAttr);
                    if (offsetAttr is not null && offsetAttr.ConstructorArguments.Length > 0 && offsetAttr.ConstructorArguments[0].Value is int off)
                    {
                        if (off < 0)
                        {
                            error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' specifies a negative [FieldOffset] ({off}).";
                            return false;
                        }
                        explicitOffset = off;
                        hasAnyExplicitOffset = true;
                    }
                    else if (isExplicitLayout)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' in explicit layout must specify [FieldOffset].";
                        return false;
                    }
                }
                instanceFields.Add((field, declOrder++, explicitOffset));
            }

            if (hasAnyExplicitOffset)
            {
                instanceFields.Sort(static (a, b) =>
                {
                    int cmp = (a.ExplicitOffset ?? int.MaxValue).CompareTo(b.ExplicitOffset ?? int.MaxValue);
                    return cmp != 0 ? cmp : a.DeclOrder.CompareTo(b.DeclOrder);
                });
            }

            string ownerFq = structType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            int? prevEndOffset = null;
            int maxExplicitEnd = 0;
            foreach (var (field, _, explicitOffset) in instanceFields)
            {
                bool needsAccessor = field.IsReadOnly
                    || field.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)
                    || field.IsImplicitlyDeclared;
                string fieldTypeFq = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var step = new NativeFieldStep(ownerFq, field.Name, fieldTypeFq, needsAccessor);

                var chain = new List<NativeFieldStep>(prefixSteps.Count + 1);
                chain.AddRange(prefixSteps);
                chain.Add(step);

                int fieldLayoutBytes;
                if (TryMapPrimitive(field.Type, out string? rMethod, out string? wCast, out int size))
                {
                    result.Add(new NativeFieldInfo(EquatableArray<NativeFieldStep>.FromList(chain), rMethod!, wCast!, size));
                    totalBytes += size;
                    fieldLayoutBytes = size;
                }
                else if (field.Type is INamedTypeSymbol nested && nested.TypeKind == TypeKind.Struct)
                {
                    if (IsDisallowedNativeNestedStruct(nested, out string? nestedReason))
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' {nestedReason}";
                        return false;
                    }
                    if (!IsAccessibleFromGenerated(nested, compilation))
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' uses inaccessible or generic struct type '{nested.ToDisplayString()}'.";
                        return false;
                    }
                    if (!TryCollectNativeFields(nested, compilation, chain, visited, out List<NativeFieldInfo> sub, out int subBytes, out int subLayoutSpan, out error))
                        return false;
                    if (sub.Count == 0)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' struct type '{nested.ToDisplayString()}' has no serializable instance fields.";
                        return false;
                    }
                    result.AddRange(sub);
                    totalBytes += subBytes;
                    fieldLayoutBytes = subLayoutSpan;
                }
                else
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' has unsupported type '{field.Type.ToDisplayString()}'.";
                    return false;
                }

                if (isExplicitLayout && explicitOffset.HasValue)
                {
                    if (prevEndOffset.HasValue && explicitOffset.Value < prevEndOffset.Value)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' overlaps a preceding [FieldOffset] field (unions are not supported).";
                        return false;
                    }
                    int endOff = explicitOffset.Value + fieldLayoutBytes;
                    prevEndOffset = endOff;
                    if (endOff > maxExplicitEnd) maxExplicitEnd = endOff;
                }
            }

            layoutSpanBytes = isExplicitLayout ? Math.Max(totalBytes, maxExplicitEnd) : totalBytes;
            return true;
        }
        finally
        {
            visited.Remove(structType);
        }
    }

    private static bool IsDisallowedNativeNestedStruct(INamedTypeSymbol nested, out string? reason)
    {
        if (nested.SpecialType != SpecialType.None)
        {
            reason = $"uses unsupported built-in struct type '{nested.ToDisplayString()}'.";
            return true;
        }
        if (nested.IsRefLikeType)
        {
            reason = $"uses unsupported ref struct type '{nested.ToDisplayString()}'.";
            return true;
        }
        if (SourceGenHelpers.HasAttribute(nested, "System.Runtime.CompilerServices.InlineArrayAttribute"))
        {
            reason = $"uses unsupported [InlineArray] struct type '{nested.ToDisplayString()}'.";
            return true;
        }
        string ns = SourceGenHelpers.GetUnescapedNamespace(nested.ContainingNamespace);
        if (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) ||
            ns == "Microsoft.Data.SqlTypes" || ns.StartsWith("Microsoft.Data.SqlTypes.", StringComparison.Ordinal) ||
            ns == "Microsoft.SqlServer.Server" || ns.StartsWith("Microsoft.SqlServer.Server.", StringComparison.Ordinal))
        {
            reason = $"uses unsupported external runtime struct type '{nested.ToDisplayString()}'.";
            return true;
        }
        foreach (IFieldSymbol f in nested.GetMembers().OfType<IFieldSymbol>())
        {
            if (!f.IsStatic && !f.IsConst && f.Name == "_dummyPrimitive")
            {
                reason = $"uses reference-assembly opaque struct type '{nested.ToDisplayString()}'.";
                return true;
            }
        }
        reason = null;
        return false;
    }

    private static bool HasUnsatisfiedRequiredMembers(INamedTypeSymbol typeSymbol, Compilation compilation)
    {
        bool hasRequired = false;
        for (INamedTypeSymbol? cur = typeSymbol; cur is not null && cur.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); cur = cur.BaseType)
        {
            foreach (ISymbol m in cur.GetMembers())
            {
                if (m is IPropertySymbol p && p.IsRequired) { hasRequired = true; break; }
                if (m is IFieldSymbol f && f.IsRequired) { hasRequired = true; break; }
            }
            if (hasRequired) break;
        }
        if (!hasRequired) return false;

        foreach (IMethodSymbol ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0 &&
                compilation.IsSymbolAccessibleWithin(ctor, compilation.Assembly) &&
                SourceGenHelpers.HasAttribute(ctor, "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute"))
            {
                return false;
            }
        }
        return true;
    }

    private static bool TryMapPrimitive(ITypeSymbol type, out string? readMethod, out string? writeCast, out int size)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: readMethod = "ReadBoolean"; writeCast = "(bool)"; size = 1; return true;
            case SpecialType.System_Byte: readMethod = "ReadByte"; writeCast = "(byte)"; size = 1; return true;
            case SpecialType.System_SByte: readMethod = "ReadSByte"; writeCast = "(sbyte)"; size = 1; return true;
            case SpecialType.System_Int16: readMethod = "ReadInt16"; writeCast = "(short)"; size = 2; return true;
            case SpecialType.System_UInt16: readMethod = "ReadUInt16"; writeCast = "(ushort)"; size = 2; return true;
            case SpecialType.System_Int32: readMethod = "ReadInt32"; writeCast = "(int)"; size = 4; return true;
            case SpecialType.System_UInt32: readMethod = "ReadUInt32"; writeCast = "(uint)"; size = 4; return true;
            case SpecialType.System_Int64: readMethod = "ReadInt64"; writeCast = "(long)"; size = 8; return true;
            case SpecialType.System_UInt64: readMethod = "ReadUInt64"; writeCast = "(ulong)"; size = 8; return true;
            case SpecialType.System_Single: readMethod = "ReadSingle"; writeCast = "(float)"; size = 4; return true;
            case SpecialType.System_Double: readMethod = "ReadDouble"; writeCast = "(double)"; size = 8; return true;
            default: readMethod = null; writeCast = null; size = 0; return false;
        }
    }

    private static void Execute(
        SourceProductionContext spc,
        ImmutableArray<UdtCandidate?> sqlUdts,
        ImmutableArray<UdtCandidate?> clrUdts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = new List<UdtCandidate>();

        foreach (UdtCandidate? item in sqlUdts.Concat(clrUdts))
        {
            if (item is null || !seen.Add(item.FullyQualifiedType)) continue;
            if (item.ErrorMessage is not null)
            {
                spc.ReportDiagnostic(Diagnostic.Create(UnsupportedUdtDiagnostic, item.DiagnosticLocation.ToLocation(), item.ErrorMessage));
                continue;
            }
            valid.Add(item);
        }

        if (valid.Count == 0) return;

        valid.Sort(static (a, b) => string.CompareOrdinal(a.FullyQualifiedType, b.FullyQualifiedType));

        var sb = new StringBuilder(2048);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Morion.SqlClient.Generated");
        sb.AppendLine("{");
        sb.AppendLine("    internal static class __MorionSqlClientUdtRegistrations");
        sb.AppendLine("    {");
        sb.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("        internal static void RegisterAll()");
        sb.AppendLine("        {");

        foreach (UdtCandidate udt in valid)
        {
            string sqlNameLit = SourceGenHelpers.EscapeStringLiteral(udt.SqlName);
            string aqnLit = SourceGenHelpers.EscapeStringLiteral(udt.AssemblyQualifiedName);
            string getNullTypedExpr = udt.HasNullProperty
                ? $"static () => {udt.FullyQualifiedType}.Null"
                : udt.Format == 1
                    ? $"static () => default({udt.FullyQualifiedType})"
                    : $"static () => new {udt.FullyQualifiedType}()";
            string getNullExpr = udt.HasNullProperty
                ? $"static () => (object){udt.FullyQualifiedType}.Null"
                : udt.Format == 1
                    ? $"static () => (object)default({udt.FullyQualifiedType})"
                    : $"static () => (object)new {udt.FullyQualifiedType}()";

            sb.AppendLine($"            global::Morion.SqlClient.SqlUdtRegistry.Register<{udt.FullyQualifiedType}>(");
            sb.AppendLine($"                new global::Morion.SqlClient.SqlUdtRegistration<{udt.FullyQualifiedType}>(");
            sb.AppendLine($"                    new global::Morion.SqlClient.SqlUdtRegistration(");
            sb.AppendLine($"                        typeof({udt.FullyQualifiedType}), {sqlNameLit}, {aqnLit}, (global::Microsoft.SqlServer.Server.Format){udt.Format}, {udt.MaxByteSize}, {(udt.IsFixedLength ? "true" : "false")}, {(udt.IsByteOrdered ? "true" : "false")},");
            sb.AppendLine($"                        {getNullExpr}, Serialize_{udt.SafeName}, Deserialize_{udt.SafeName}, GetSizeInBytes_{udt.SafeName}, SerializeToBytes_{udt.SafeName}, DeserializeFromBytes_{udt.SafeName}),");
            sb.AppendLine($"                    {getNullTypedExpr}, SerializeTyped_{udt.SafeName}, DeserializeTyped_{udt.SafeName}, GetSizeTyped_{udt.SafeName}, DeserializeSpan_{udt.SafeName}, TryWriteSpan_{udt.SafeName}));");
        }

        sb.AppendLine("        }");

        bool hasNativeFloat = false;
        bool hasNativeDouble = false;
        var accessorKeys = new SortedSet<(string OwnerTypeFq, string FieldName, string FieldTypeFq)>();
        foreach (UdtCandidate udt in valid)
        {
            if (udt.Format != 1) continue;
            foreach (NativeFieldInfo field in udt.NativeFields)
            {
                if (field.ReaderMethod == "ReadSingle") hasNativeFloat = true;
                else if (field.ReaderMethod == "ReadDouble") hasNativeDouble = true;
                foreach (NativeFieldStep step in field.Steps)
                {
                    if (step.NeedsUnsafeAccessor)
                        accessorKeys.Add((step.OwnerTypeFq, step.FieldName, step.FieldTypeFq));
                }
            }
        }

        var accessorMap = new Dictionary<(string OwnerTypeFq, string FieldName, string FieldTypeFq), string>(accessorKeys.Count);
        int accessorIdx = 0;
        foreach (var key in accessorKeys)
        {
            string methodName = $"FieldRef_{accessorIdx++}";
            accessorMap[key] = methodName;
            sb.AppendLine();
            sb.AppendLine($"        [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Field, Name = {SourceGenHelpers.EscapeStringLiteral(key.FieldName)})]");
            sb.AppendLine($"        private static extern ref {key.FieldTypeFq} {methodName}(ref {key.OwnerTypeFq} instance);");
        }

        if (hasNativeFloat)
        {
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static void WriteNativeSingle(global::System.Span<byte> dest, float value)");
            sb.AppendLine("        {");
            sb.AppendLine("            uint bits = global::System.BitConverter.SingleToUInt32Bits(value);");
            sb.AppendLine("            uint norm = value < 0f ? ~bits : (bits | 0x80000000u);");
            sb.AppendLine("            global::System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(dest, norm);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static float ReadNativeSingle(global::System.ReadOnlySpan<byte> src)");
            sb.AppendLine("        {");
            sb.AppendLine("            uint norm = global::System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(src);");
            sb.AppendLine("            uint bits = (norm & 0x80000000u) != 0u ? (norm ^ 0x80000000u) : ~norm;");
            sb.AppendLine("            return global::System.BitConverter.UInt32BitsToSingle(bits);");
            sb.AppendLine("        }");
        }

        if (hasNativeDouble)
        {
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static void WriteNativeDouble(global::System.Span<byte> dest, double value)");
            sb.AppendLine("        {");
            sb.AppendLine("            ulong bits = global::System.BitConverter.DoubleToUInt64Bits(value);");
            sb.AppendLine("            ulong norm = value < 0d ? ~bits : (bits | 0x8000000000000000UL);");
            sb.AppendLine("            global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(dest, norm);");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            sb.AppendLine("        private static double ReadNativeDouble(global::System.ReadOnlySpan<byte> src)");
            sb.AppendLine("        {");
            sb.AppendLine("            ulong norm = global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(src);");
            sb.AppendLine("            ulong bits = (norm & 0x8000000000000000UL) != 0UL ? (norm ^ 0x8000000000000000UL) : ~norm;");
            sb.AppendLine("            return global::System.BitConverter.UInt64BitsToDouble(bits);");
            sb.AppendLine("        }");
        }

        foreach (UdtCandidate udt in valid)
        {
            sb.AppendLine();
            EmitUdtMethods(sb, udt, accessorMap);
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("__MorionSqlClientUdtRegistrations.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static string EscapeIdent(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string BuildFieldAccessExpr(
        string rootVar,
        EquatableArray<NativeFieldStep> steps,
        Dictionary<(string OwnerTypeFq, string FieldName, string FieldTypeFq), string> accessorMap)
    {
        string expr = rootVar;
        foreach (NativeFieldStep step in steps)
        {
            if (step.NeedsUnsafeAccessor)
            {
                string methodName = accessorMap[(step.OwnerTypeFq, step.FieldName, step.FieldTypeFq)];
                expr = $"{methodName}(ref {expr})";
            }
            else
            {
                expr = $"{expr}.{EscapeIdent(step.FieldName)}";
            }
        }
        return expr;
    }

    private static string GetPrimitiveWriteStmt(string readerMethod, string castExpr, string fieldExpr, int offset) => readerMethod switch
    {
        "ReadBoolean" => $"buf[{offset}] = ({fieldExpr}) ? (byte)1 : (byte)0;",
        "ReadByte" => $"buf[{offset}] = (byte)({fieldExpr});",
        "ReadSByte" => $"buf[{offset}] = (byte)(unchecked((byte)({fieldExpr})) ^ 0x80);",
        "ReadInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.Slice({offset}, 2), (ushort)(unchecked((ushort)({castExpr}({fieldExpr}))) ^ 0x8000u));",
        "ReadUInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf.Slice({offset}, 2), {castExpr}({fieldExpr}));",
        "ReadInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.Slice({offset}, 4), unchecked((uint)({castExpr}({fieldExpr}))) ^ 0x80000000u);",
        "ReadUInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(buf.Slice({offset}, 4), {castExpr}({fieldExpr}));",
        "ReadInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(buf.Slice({offset}, 8), unchecked((ulong)({castExpr}({fieldExpr}))) ^ 0x8000000000000000UL);",
        "ReadUInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(buf.Slice({offset}, 8), {castExpr}({fieldExpr}));",
        "ReadSingle" => $"WriteNativeSingle(buf.Slice({offset}, 4), {castExpr}({fieldExpr}));",
        "ReadDouble" => $"WriteNativeDouble(buf.Slice({offset}, 8), {castExpr}({fieldExpr}));",
        _ => throw new NotSupportedException(readerMethod),
    };

    private static string GetPrimitiveReadExpr(string readerMethod, int offset) => readerMethod switch
    {
        "ReadBoolean" => $"buf[{offset}] != 0",
        "ReadByte" => $"buf[{offset}]",
        "ReadSByte" => $"unchecked((sbyte)(buf[{offset}] ^ 0x80))",
        "ReadInt16" => $"unchecked((short)(global::System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.Slice({offset}, 2)) ^ 0x8000u))",
        "ReadUInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buf.Slice({offset}, 2))",
        "ReadInt32" => $"unchecked((int)(global::System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.Slice({offset}, 4)) ^ 0x80000000u))",
        "ReadUInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.Slice({offset}, 4))",
        "ReadInt64" => $"unchecked((long)(global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buf.Slice({offset}, 8)) ^ 0x8000000000000000UL))",
        "ReadUInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(buf.Slice({offset}, 8))",
        "ReadSingle" => $"ReadNativeSingle(buf.Slice({offset}, 4))",
        "ReadDouble" => $"ReadNativeDouble(buf.Slice({offset}, 8))",
        _ => throw new NotSupportedException(readerMethod),
    };

    private static void EmitUdtMethods(
        StringBuilder sb,
        UdtCandidate udt,
        Dictionary<(string OwnerTypeFq, string FieldName, string FieldTypeFq), string> accessorMap)
    {
        if (udt.Format == 2)
        {
            int initCap = udt.MaxByteSize > 0 ? udt.MaxByteSize : 64;
            sb.AppendLine($"        private static void SerializeTyped_{udt.SafeName}(global::System.IO.Stream stream, in {udt.FullyQualifiedType} value)");
            sb.AppendLine("        {");
            sb.AppendLine($"            {udt.FullyQualifiedType} local = value;");
            sb.AppendLine("            var bw = global::Morion.SqlClient.SqlUdtReusableCodecs.RentWriter(stream);");
            sb.AppendLine("            try { global::Morion.SqlClient.SqlUdtReusableCodecs.WriteBinary(ref local, bw); }");
            sb.AppendLine("            finally { global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnWriter(bw); }");
            sb.AppendLine("        }");
            sb.AppendLine($"        private static {udt.FullyQualifiedType} DeserializeTyped_{udt.SafeName}(global::System.IO.Stream stream)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var val = new {udt.FullyQualifiedType}();");
            sb.AppendLine("            var br = global::Morion.SqlClient.SqlUdtReusableCodecs.RentStreamReader(stream);");
            sb.AppendLine("            try { global::Morion.SqlClient.SqlUdtReusableCodecs.ReadBinary(ref val, br); }");
            sb.AppendLine("            finally { global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnStreamReader(br); }");
            sb.AppendLine("            return val;");
            sb.AppendLine("        }");
            sb.AppendLine($"        private static {udt.FullyQualifiedType} DeserializeSpan_{udt.SafeName}(global::System.ReadOnlySpan<byte> data)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var val = new {udt.FullyQualifiedType}();");
            sb.AppendLine("            var br = global::Morion.SqlClient.SqlUdtReusableCodecs.RentSpanReader(data);");
            sb.AppendLine("            try { global::Morion.SqlClient.SqlUdtReusableCodecs.ReadBinary(ref val, br); }");
            sb.AppendLine("            finally { global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnReader(br); }");
            sb.AppendLine("            return val;");
            sb.AppendLine("        }");
            sb.AppendLine($"        private static bool TryWriteSpan_{udt.SafeName}(in {udt.FullyQualifiedType} value, global::System.Span<byte> dest, out int bytesWritten)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var ms = global::Morion.SqlClient.SqlUdtReusableCodecs.RentWriteStream({initCap});");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine($"                SerializeTyped_{udt.SafeName}(ms, in value);");
            sb.AppendLine("                var written = ms.WrittenSpan;");
            sb.AppendLine("                if (written.TryCopyTo(dest)) { bytesWritten = written.Length; return true; }");
            sb.AppendLine("                bytesWritten = 0; return false;");
            sb.AppendLine("            }");
            sb.AppendLine("            finally { global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnWriteStream(ms); }");
            sb.AppendLine("        }");
            sb.AppendLine($"        private static int GetSizeTyped_{udt.SafeName}(in {udt.FullyQualifiedType} value)");
            if (udt.IsFixedLength && udt.HasExplicitMaxByteSize)
                sb.AppendLine($"            => {udt.MaxByteSize};");
            else
                sb.AppendLine($"        {{ var cs = global::Morion.SqlClient.SqlUdtReusableCodecs.RentCountingStream(); try {{ SerializeTyped_{udt.SafeName}(cs, in value); return checked((int)cs.Length); }} finally {{ global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnCountingStream(cs); }} }}");
            sb.AppendLine($"        private static void Serialize_{udt.SafeName}(global::System.IO.Stream stream, object instance) {{ var typed = ({udt.FullyQualifiedType})instance; SerializeTyped_{udt.SafeName}(stream, in typed); }}");
            sb.AppendLine($"        private static byte[] SerializeToBytes_{udt.SafeName}(object instance) {{ var ms = global::Morion.SqlClient.SqlUdtReusableCodecs.RentWriteStream({initCap}); try {{ Serialize_{udt.SafeName}(ms, instance); return ms.ToArray(); }} finally {{ global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnWriteStream(ms); }} }}");
            sb.AppendLine($"        private static object Deserialize_{udt.SafeName}(global::System.IO.Stream stream) => DeserializeTyped_{udt.SafeName}(stream);");
            sb.AppendLine($"        private static object DeserializeFromBytes_{udt.SafeName}(byte[] data) {{ var val = new {udt.FullyQualifiedType}(); var br = global::Morion.SqlClient.SqlUdtReusableCodecs.RentReader(data); try {{ global::Morion.SqlClient.SqlUdtReusableCodecs.ReadBinary(ref val, br); }} finally {{ global::Morion.SqlClient.SqlUdtReusableCodecs.ReturnReader(br); }} return val; }}");
            sb.AppendLine($"        private static int GetSizeInBytes_{udt.SafeName}(object instance) {{ var typed = ({udt.FullyQualifiedType})instance; return GetSizeTyped_{udt.SafeName}(in typed); }}");
        }
        else
        {
            int totalBytes = udt.NativeFields.Sum(f => f.ByteSize);
            bool needsMutableRefInWrite = udt.NativeFields.Any(static f => f.Steps.Any(static s => s.NeedsUnsafeAccessor));
            sb.AppendLine($"        private static void WriteSpan_{udt.SafeName}(in {udt.FullyQualifiedType} typed, global::System.Span<byte> buf)");
            sb.AppendLine("        {");
            string writeRoot = "typed";
            if (needsMutableRefInWrite)
            {
                sb.AppendLine($"            ref {udt.FullyQualifiedType} __ref = ref global::System.Runtime.CompilerServices.Unsafe.AsRef(in typed);");
                writeRoot = "__ref";
            }
            int writeOff = 0;
            foreach (NativeFieldInfo f in udt.NativeFields)
            {
                string fieldExpr = BuildFieldAccessExpr(writeRoot, f.Steps, accessorMap);
                sb.AppendLine($"            {GetPrimitiveWriteStmt(f.ReaderMethod, f.WriterCast, fieldExpr, writeOff)}");
                writeOff += f.ByteSize;
            }
            sb.AppendLine("        }");
            sb.AppendLine($"        private static {udt.FullyQualifiedType} ReadSpan_{udt.SafeName}(global::System.ReadOnlySpan<byte> buf)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var typed = default({udt.FullyQualifiedType});");
            int readOff = 0;
            foreach (NativeFieldInfo f in udt.NativeFields)
            {
                string fieldTarget = BuildFieldAccessExpr("typed", f.Steps, accessorMap);
                sb.AppendLine($"            {fieldTarget} = {GetPrimitiveReadExpr(f.ReaderMethod, readOff)};");
                readOff += f.ByteSize;
            }
            sb.AppendLine("            return typed;");
            sb.AppendLine("        }");
            if (totalBytes <= MaxStackAllocBytes)
            {
                sb.AppendLine($"        private static void SerializeTyped_{udt.SafeName}(global::System.IO.Stream stream, in {udt.FullyQualifiedType} value) {{ global::System.Span<byte> buf = stackalloc byte[{totalBytes}]; WriteSpan_{udt.SafeName}(in value, buf); stream.Write(buf); }}");
                sb.AppendLine($"        private static {udt.FullyQualifiedType} DeserializeTyped_{udt.SafeName}(global::System.IO.Stream stream) {{ global::System.Span<byte> buf = stackalloc byte[{totalBytes}]; stream.ReadExactly(buf); return ReadSpan_{udt.SafeName}(buf); }}");
            }
            else
            {
                sb.AppendLine($"        private static void SerializeTyped_{udt.SafeName}(global::System.IO.Stream stream, in {udt.FullyQualifiedType} value) {{ byte[] rented = global::System.Buffers.ArrayPool<byte>.Shared.Rent({totalBytes}); try {{ global::System.Span<byte> buf = new global::System.Span<byte>(rented, 0, {totalBytes}); WriteSpan_{udt.SafeName}(in value, buf); stream.Write(buf); }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: false); }} }}");
                sb.AppendLine($"        private static {udt.FullyQualifiedType} DeserializeTyped_{udt.SafeName}(global::System.IO.Stream stream) {{ byte[] rented = global::System.Buffers.ArrayPool<byte>.Shared.Rent({totalBytes}); try {{ global::System.Span<byte> buf = new global::System.Span<byte>(rented, 0, {totalBytes}); stream.ReadExactly(buf); return ReadSpan_{udt.SafeName}(buf); }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: false); }} }}");
            }
            sb.AppendLine($"        private static {udt.FullyQualifiedType} DeserializeSpan_{udt.SafeName}(global::System.ReadOnlySpan<byte> data) {{ if (data.Length < {totalBytes}) throw new global::System.IO.EndOfStreamException(); return ReadSpan_{udt.SafeName}(data); }}");
            sb.AppendLine($"        private static bool TryWriteSpan_{udt.SafeName}(in {udt.FullyQualifiedType} value, global::System.Span<byte> dest, out int bytesWritten) {{ if (dest.Length < {totalBytes}) {{ bytesWritten = 0; return false; }} WriteSpan_{udt.SafeName}(in value, dest); bytesWritten = {totalBytes}; return true; }}");
            sb.AppendLine($"        private static int GetSizeTyped_{udt.SafeName}(in {udt.FullyQualifiedType} value) => {totalBytes};");
            sb.AppendLine($"        private static void Serialize_{udt.SafeName}(global::System.IO.Stream stream, object instance) {{ var typed = ({udt.FullyQualifiedType})instance; SerializeTyped_{udt.SafeName}(stream, in typed); }}");
            string serializeToBytesBody = totalBytes == 0
                ? "global::System.Array.Empty<byte>()"
                : $"{{ var typed = ({udt.FullyQualifiedType})instance; var arr = global::System.GC.AllocateUninitializedArray<byte>({totalBytes}); WriteSpan_{udt.SafeName}(in typed, arr); return arr; }}";
            sb.AppendLine(totalBytes == 0
                ? $"        private static byte[] SerializeToBytes_{udt.SafeName}(object instance) => {serializeToBytesBody};"
                : $"        private static byte[] SerializeToBytes_{udt.SafeName}(object instance) {serializeToBytesBody}");
            sb.AppendLine($"        private static object Deserialize_{udt.SafeName}(global::System.IO.Stream stream) => DeserializeTyped_{udt.SafeName}(stream);");
            sb.AppendLine($"        private static object DeserializeFromBytes_{udt.SafeName}(byte[] data) => DeserializeSpan_{udt.SafeName}(data);");
            sb.AppendLine($"        private static int GetSizeInBytes_{udt.SafeName}(object instance) => {totalBytes};");
        }
    }
}
