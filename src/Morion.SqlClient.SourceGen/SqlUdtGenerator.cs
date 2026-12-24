using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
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

    private sealed record NativeFieldInfo(string AccessPath, string ReaderMethod, string WriterCast, int ByteSize);

    private sealed record UdtCandidate(
        string FullyQualifiedType,
        string SafeName,
        string SqlName,
        string AssemblyQualifiedName,
        int Format,
        int MaxByteSize,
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
        string fq = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string? ns = typeSymbol.ContainingNamespace is { IsGlobalNamespace: false } cns ? cns.ToDisplayString() : null;
        string fullMeta = string.IsNullOrEmpty(ns) ? typeSymbol.MetadataName : $"{ns}.{typeSymbol.MetadataName}";
        string asmFullName = typeSymbol.ContainingAssembly.Identity.ToString();
        string aqn = $"{fullMeta}, {asmFullName}";

        int format = 2; // Format.UserDefined
        string sqlName = typeSymbol.Name;
        int maxByteSize = isSqlUdtAttr ? 8000 : 0;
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

        if (typeSymbol.IsAbstract || typeSymbol.IsGenericType ||
            typeSymbol.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
        {
            return new UdtCandidate(fq, SourceGenHelpers.MakeSafeIdentifier(fullMeta), sqlName, aqn,
                format, maxByteSize, isFixedLength, isByteOrdered, typeSymbol.IsValueType, false, false, false,
                EquatableArray<NativeFieldInfo>.Empty,
                LocationInfo.FromLocation(ctx.TargetNode.GetLocation()),
                $"UDT '{typeSymbol.ToDisplayString()}' must be a non-abstract, non-generic public or internal class/struct.");
        }

        bool hasNullProp = typeSymbol.GetMembers("Null").OfType<IPropertySymbol>()
            .Any(p => p.IsStatic && p.GetMethod is { DeclaredAccessibility: Accessibility.Public or Accessibility.Internal });
        bool hasCtor = SourceGenHelpers.HasAccessibleParameterlessCtor(typeSymbol);
        bool implBinary = typeSymbol.AllInterfaces.Any(i => i.ToDisplayString() == BinarySerializeIface);

        var nativeFields = EquatableArray<NativeFieldInfo>.Empty;
        string? error = null;

        if (format == 2)
        {
            if (!implBinary)
                error = $"UDT '{typeSymbol.ToDisplayString()}' specifies Format.UserDefined but does not implement {BinarySerializeIface}.";
            else if (!hasCtor)
                error = $"UDT '{typeSymbol.ToDisplayString()}' must have an accessible parameterless constructor for AOT deserialization.";
        }
        else if (format == 1)
        {
            if (!typeSymbol.IsValueType)
            {
                error = $"UDT '{typeSymbol.ToDisplayString()}' specifies Format.Native but is not a struct.";
            }
            else if (!TryCollectNativeFields(typeSymbol, "", out List<NativeFieldInfo> collected, out int nativeSize, out string? fieldErr))
            {
                error = fieldErr;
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

        return new UdtCandidate(fq, SourceGenHelpers.MakeSafeIdentifier(fullMeta), sqlName, aqn,
            format, maxByteSize, isFixedLength, isByteOrdered, typeSymbol.IsValueType,
            hasNullProp, hasCtor, implBinary, nativeFields, diagnosticLocation, error);
    }

    private static bool TryCollectNativeFields(
        INamedTypeSymbol structType,
        string prefix,
        out List<NativeFieldInfo> result,
        out int totalBytes,
        out string? error)
    {
        result = new List<NativeFieldInfo>();
        totalBytes = 0;
        error = null;

        foreach (IFieldSymbol field in structType.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic || field.IsConst || field.IsReadOnly) continue;
            if (field.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' must be public or internal.";
                return false;
            }

            string path = string.IsNullOrEmpty(prefix) ? field.Name : $"{prefix}.{field.Name}";
            if (TryMapPrimitive(field.Type, out string? rMethod, out string? wCast, out int size))
            {
                result.Add(new NativeFieldInfo(path, rMethod!, wCast!, size));
                totalBytes += size;
            }
            else if (field.Type is INamedTypeSymbol nested && nested.IsValueType)
            {
                if (!TryCollectNativeFields(nested, path, out List<NativeFieldInfo> sub, out int subBytes, out error))
                    return false;
                result.AddRange(sub);
                totalBytes += subBytes;
            }
            else
            {
                error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' has unsupported type '{field.Type.ToDisplayString()}'.";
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
                : $"static () => new {udt.FullyQualifiedType}()";
            string getNullExpr = udt.HasNullProperty
                ? $"static () => (object){udt.FullyQualifiedType}.Null"
                : $"static () => (object)new {udt.FullyQualifiedType}()";

            sb.AppendLine($"            global::Morion.SqlClient.SqlUdtRegistry.Register<{udt.FullyQualifiedType}>(");
            sb.AppendLine($"                new global::Morion.SqlClient.SqlUdtRegistration<{udt.FullyQualifiedType}>(");
            sb.AppendLine($"                    new global::Morion.SqlClient.SqlUdtRegistration(");
            sb.AppendLine($"                        typeof({udt.FullyQualifiedType}), {sqlNameLit}, {aqnLit}, (global::Microsoft.SqlServer.Server.Format){udt.Format}, {udt.MaxByteSize}, {(udt.IsFixedLength ? "true" : "false")}, {(udt.IsByteOrdered ? "true" : "false")},");
            sb.AppendLine($"                        {getNullExpr}, Serialize_{udt.SafeName}, Deserialize_{udt.SafeName}, GetSizeInBytes_{udt.SafeName}, SerializeToBytes_{udt.SafeName}, DeserializeFromBytes_{udt.SafeName}),");
            sb.AppendLine($"                    {getNullTypedExpr}, SerializeTyped_{udt.SafeName}, DeserializeTyped_{udt.SafeName}, GetSizeTyped_{udt.SafeName}, DeserializeSpan_{udt.SafeName}, TryWriteSpan_{udt.SafeName}));");
        }

        sb.AppendLine("        }");

        foreach (UdtCandidate udt in valid)
        {
            sb.AppendLine();
            EmitUdtMethods(sb, udt);
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("__MorionSqlClientUdtRegistrations.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

        private static string GetPrimitiveWriteStmt(string readerMethod, string castExpr, string fieldExpr, int offset) => readerMethod switch
        {
            "ReadBoolean" => $"buf[{offset}] = ({fieldExpr}) ? (byte)1 : (byte)0;",
            "ReadByte" => $"buf[{offset}] = (byte)({fieldExpr});",
            "ReadSByte" => $"buf[{offset}] = unchecked((byte)({fieldExpr}));",
            "ReadInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(buf.Slice({offset}, 2), {castExpr}({fieldExpr}));",
            "ReadUInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buf.Slice({offset}, 2), {castExpr}({fieldExpr}));",
            "ReadInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf.Slice({offset}, 4), {castExpr}({fieldExpr}));",
            "ReadUInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice({offset}, 4), {castExpr}({fieldExpr}));",
            "ReadInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf.Slice({offset}, 8), {castExpr}({fieldExpr}));",
            "ReadUInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice({offset}, 8), {castExpr}({fieldExpr}));",
            "ReadSingle" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(buf.Slice({offset}, 4), {castExpr}({fieldExpr}));",
            "ReadDouble" => $"global::System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(buf.Slice({offset}, 8), {castExpr}({fieldExpr}));",
            _ => throw new NotSupportedException(readerMethod),
        };

        private static string GetPrimitiveReadExpr(string readerMethod, int offset) => readerMethod switch
        {
            "ReadBoolean" => $"buf[{offset}] != 0",
            "ReadByte" => $"buf[{offset}]",
            "ReadSByte" => $"unchecked((sbyte)buf[{offset}])",
            "ReadInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(buf.Slice({offset}, 2))",
            "ReadUInt16" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice({offset}, 2))",
            "ReadInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(buf.Slice({offset}, 4))",
            "ReadUInt32" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice({offset}, 4))",
            "ReadInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(buf.Slice({offset}, 8))",
            "ReadUInt64" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice({offset}, 8))",
            "ReadSingle" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(buf.Slice({offset}, 4))",
            "ReadDouble" => $"global::System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(buf.Slice({offset}, 8))",
            _ => throw new NotSupportedException(readerMethod),
        };

        private static void EmitUdtMethods(StringBuilder sb, UdtCandidate udt)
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
            if (udt.IsFixedLength && udt.MaxByteSize > 0)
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
            sb.AppendLine($"        private static void WriteSpan_{udt.SafeName}(in {udt.FullyQualifiedType} typed, global::System.Span<byte> buf)");
            sb.AppendLine("        {");
            int writeOff = 0;
            foreach (NativeFieldInfo f in udt.NativeFields)
            {
                sb.AppendLine($"            {GetPrimitiveWriteStmt(f.ReaderMethod, f.WriterCast, "typed." + f.AccessPath, writeOff)}");
                writeOff += f.ByteSize;
            }
            sb.AppendLine("        }");
            sb.AppendLine($"        private static {udt.FullyQualifiedType} ReadSpan_{udt.SafeName}(global::System.ReadOnlySpan<byte> buf)");
            sb.AppendLine("        {");
            sb.AppendLine($"            var typed = default({udt.FullyQualifiedType});");
            int readOff = 0;
            foreach (NativeFieldInfo f in udt.NativeFields)
            {
                sb.AppendLine($"            typed.{f.AccessPath} = {GetPrimitiveReadExpr(f.ReaderMethod, readOff)};");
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
