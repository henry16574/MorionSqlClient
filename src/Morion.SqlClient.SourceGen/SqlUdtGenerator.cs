using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

[Generator(LanguageNames.CSharp)]
public sealed partial class SqlUdtGenerator : IIncrementalGenerator
{
    private const string SqlUdtAttr = "Morion.SqlClient.SqlUdtAttribute";
    private const string SqlUserDefinedTypeAttr = "Microsoft.SqlServer.Server.SqlUserDefinedTypeAttribute";
    private const string BinarySerializeIface = "Microsoft.SqlServer.Server.IBinarySerialize";
    private const int YukonMaxByteSize = 8000;
    private const int MaxStackAllocBytes = 1024;

    private static readonly DiagnosticDescriptor UnsupportedUdtDiagnostic = new(
        id: "MSQL001",
        title: "Unsupported SQL UDT configuration for Morion.SqlClient",
        messageFormat: "{0}",
        category: "Morion.SqlClient.SourceGen",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private readonly record struct NativeFieldStep(
        string OwnerTypeFq,
        string FieldName,
        string FieldTypeFq,
        bool NeedsUnsafeAccessor);

    private readonly record struct NativeFieldInfo(
        EquatableArray<NativeFieldStep> Steps,
        string ReaderMethod,
        string WriterCast,
        int ByteSize);

    private readonly record struct UdtCandidate(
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
        bool HasNullMember,
        bool HasParameterlessCtor,
        bool ImplementsIBinarySerialize,
        EquatableArray<NativeFieldInfo> NativeFields,
        LocationInfo DiagnosticLocation,
        string? ErrorMessage);

    private readonly struct OrdinalAccessorKeyComparer : IComparer<(string OwnerTypeFq, string FieldName, string FieldTypeFq)>
    {
        internal static OrdinalAccessorKeyComparer Instance => default;

        public int Compare(
            (string OwnerTypeFq, string FieldName, string FieldTypeFq) x,
            (string OwnerTypeFq, string FieldName, string FieldTypeFq) y)
        {
            int c = string.CompareOrdinal(x.OwnerTypeFq, y.OwnerTypeFq);
            if (c != 0) return c;
            c = string.CompareOrdinal(x.FieldName, y.FieldName);
            return c != 0 ? c : string.CompareOrdinal(x.FieldTypeFq, y.FieldTypeFq);
        }
    }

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
        bool hasMaxByteSizeNamedArg = false;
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
                    if (kv.Value.Value is int mbs)
                    {
                        maxByteSize = mbs;
                        hasMaxByteSizeNamedArg = true;
                    }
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

        bool hasNullMember = SourceGenHelpers.HasAccessibleStaticNullMember(typeSymbol, compilation);
        bool hasCtor = SourceGenHelpers.HasAccessibleParameterlessCtor(typeSymbol, compilation);
        bool implBinary = SourceGenHelpers.ImplementsInterface(typeSymbol, BinarySerializeIface);

        var nativeFields = EquatableArray<NativeFieldInfo>.Empty;
        string? error = null;

        if (format == 2)
        {
            if (isSqlUdtAttr && maxByteSize == 0)
            {
                maxByteSize = YukonMaxByteSize;
            }

            if (maxByteSize < -1 || maxByteSize > YukonMaxByteSize)
                error = $"UDT '{typeSymbol.ToDisplayString()}' specifies invalid MaxByteSize ({maxByteSize}); MaxByteSize must be -1 (MAX) or between 1 and {YukonMaxByteSize}.";
            else if (!isSqlUdtAttr && maxByteSize == 0)
                error = $"Format.UserDefined UDT '{typeSymbol.ToDisplayString()}' marked with [SqlUserDefinedType] must specify a non-zero MaxByteSize (-1 or 1..{YukonMaxByteSize}).";
            else if (!implBinary)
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
            else if (maxByteSize < 0 || maxByteSize > YukonMaxByteSize || (!isSqlUdtAttr && hasMaxByteSizeNamedArg && maxByteSize == 0))
            {
                error = $"Format.Native UDT '{typeSymbol.ToDisplayString()}' specifies invalid MaxByteSize ({maxByteSize}); MaxByteSize must be omitted or between serialized size and {YukonMaxByteSize}.";
            }
            else if (!TryCollectNativeFields(
                typeSymbol,
                compilation,
                new List<NativeFieldStep>(),
                new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default),
                out List<NativeFieldInfo> collected,
                out int nativeSize,
                out _,
                out _,
                out string? fieldErr))
            {
                error = fieldErr;
            }
            else if (collected.Count == 0)
            {
                error = $"Format.Native UDT '{typeSymbol.ToDisplayString()}' has no serializable instance fields.";
            }
            else if (nativeSize > YukonMaxByteSize)
            {
                error = $"Format.Native UDT '{typeSymbol.ToDisplayString()}' serialized size ({nativeSize} bytes) exceeds the {YukonMaxByteSize}-byte SQL Server limit.";
            }
            else if (maxByteSize > 0 && maxByteSize < nativeSize)
            {
                error = $"Format.Native UDT '{typeSymbol.ToDisplayString()}' specifies MaxByteSize ({maxByteSize}) smaller than its serialized size ({nativeSize} bytes).";
            }
            else
            {
                nativeFields = EquatableArray<NativeFieldInfo>.FromList(collected);
                if (maxByteSize == 0) maxByteSize = nativeSize;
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
            hasNullMember, hasCtor, implBinary, nativeFields, diagnosticLocation, error);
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

    private static void Execute(
        SourceProductionContext spc,
        ImmutableArray<UdtCandidate?> sqlUdts,
        ImmutableArray<UdtCandidate?> clrUdts)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = new List<UdtCandidate>();

        foreach (UdtCandidate? candidate in sqlUdts.Concat(clrUdts))
        {
            if (candidate is not { } item || !seen.Add(item.FullyQualifiedType)) continue;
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
            string getNullTypedExpr = udt.HasNullMember
                ? $"static () => {udt.FullyQualifiedType}.Null"
                : udt.Format == 1
                    ? $"static () => default({udt.FullyQualifiedType})"
                    : $"static () => new {udt.FullyQualifiedType}()";
            string getNullExpr = udt.HasNullMember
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
        var accessorKeys = new SortedSet<(string OwnerTypeFq, string FieldName, string FieldTypeFq)>(OrdinalAccessorKeyComparer.Instance);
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

        EmitNativeFloatHelpers(sb, hasNativeFloat, hasNativeDouble);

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
            EmitNativeUdtMethods(sb, udt, accessorMap);
        }
    }
}
