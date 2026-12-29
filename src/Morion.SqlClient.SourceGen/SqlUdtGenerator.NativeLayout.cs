using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Morion.SqlClient.SourceGen;

public sealed partial class SqlUdtGenerator
{
    private const string FieldOffsetAttr = "System.Runtime.InteropServices.FieldOffsetAttribute";

    private static bool TryCollectNativeFields(
        INamedTypeSymbol structType,
        Compilation compilation,
        List<NativeFieldStep> prefixSteps,
        HashSet<INamedTypeSymbol> visited,
        out List<NativeFieldInfo> result,
        out int totalBytes,
        out int layoutSpanBytes,
        out int naturalAlignment,
        out string? error)
    {
        result = new List<NativeFieldInfo>();
        totalBytes = 0;
        layoutSpanBytes = 0;
        naturalAlignment = 1;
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
            int layoutPack = 0;
            int declaredLayoutSize = 0;
            Dictionary<string, int>? metadataFieldOffsets = null;
            bool isMetadataStruct = structType.DeclaringSyntaxReferences.Length == 0
                || (structType.Locations.Length > 0 && structType.Locations.All(static l => l.IsInMetadata));

            if (isMetadataStruct)
            {
                if (!SourceGenHelpers.TryReadMetadataStructLayout(
                    structType, compilation, out TypeAttributes peLayout, out metadataFieldOffsets, out layoutPack, out declaredLayoutSize))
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
                if (layoutAttr is not null)
                {
                    if (layoutAttr.ConstructorArguments.Length > 0)
                    {
                        object? rawKind = layoutAttr.ConstructorArguments[0].Value;
                        if (rawKind is int iv) layoutKindVal = iv;
                        else if (rawKind is short sv) layoutKindVal = sv;
                    }
                    foreach (KeyValuePair<string, TypedConstant> kv in layoutAttr.NamedArguments)
                    {
                        if (kv.Key == "Pack" && kv.Value.Value is int pk) layoutPack = pk;
                        else if (kv.Key == "Size" && kv.Value.Value is int sz) declaredLayoutSize = sz;
                    }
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
            int effectivePack = layoutPack > 0 ? layoutPack : int.MaxValue;
            int structAlign = 1;
            int seqOffset = 0;
            int? prevEndOffset = null;
            int maxExplicitEnd = 0;

            foreach (var (field, _, explicitOffset) in instanceFields)
            {
                bool needsAccessor = field.IsReadOnly
                    || !compilation.IsSymbolAccessibleWithin(field, compilation.Assembly)
                    || field.IsImplicitlyDeclared;
                string fieldTypeFq = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var step = new NativeFieldStep(ownerFq, field.Name, fieldTypeFq, needsAccessor);

                var chain = new List<NativeFieldStep>(prefixSteps.Count + 1);
                chain.AddRange(prefixSteps);
                chain.Add(step);

                int fieldLayoutBytes;
                int childAlign;
                if (TryMapPrimitive(field.Type, out string? rMethod, out string? wCast, out int size))
                {
                    if (size > int.MaxValue - totalBytes)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native payload size.";
                        return false;
                    }
                    result.Add(new NativeFieldInfo(EquatableArray<NativeFieldStep>.FromList(chain), rMethod!, wCast!, size));
                    totalBytes += size;
                    fieldLayoutBytes = size;
                    childAlign = size;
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
                    if (!TryCollectNativeFields(nested, compilation, chain, visited, out List<NativeFieldInfo> sub, out int subBytes, out int subLayoutSpan, out int subAlign, out error))
                        return false;
                    if (sub.Count == 0)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' struct type '{nested.ToDisplayString()}' has no serializable instance fields.";
                        return false;
                    }
                    result.AddRange(sub);
                    if (subBytes > int.MaxValue - totalBytes)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native payload size.";
                        return false;
                    }
                    totalBytes += subBytes;
                    fieldLayoutBytes = subLayoutSpan;
                    childAlign = subAlign;
                }
                else
                {
                    error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' has unsupported type '{field.Type.ToDisplayString()}'.";
                    return false;
                }

                int fieldAlign = Math.Min(Math.Max(1, childAlign), effectivePack);
                if (fieldAlign > structAlign) structAlign = fieldAlign;

                if (isExplicitLayout && explicitOffset.HasValue)
                {
                    if (prevEndOffset.HasValue && explicitOffset.Value < prevEndOffset.Value)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' overlaps a preceding [FieldOffset] field (unions are not supported).";
                        return false;
                    }
                    if (explicitOffset.Value > int.MaxValue - fieldLayoutBytes)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' field '{field.Name}' specifies an out-of-range [FieldOffset] ({explicitOffset.Value}).";
                        return false;
                    }
                    int endOff = explicitOffset.Value + fieldLayoutBytes;
                    prevEndOffset = endOff;
                    if (endOff > maxExplicitEnd) maxExplicitEnd = endOff;
                }
                else
                {
                    int rem = seqOffset % fieldAlign;
                    if (rem != 0)
                    {
                        int pad = fieldAlign - rem;
                        if (pad > int.MaxValue - seqOffset)
                        {
                            error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native layout size.";
                            return false;
                        }
                        seqOffset += pad;
                    }
                    if (fieldLayoutBytes > int.MaxValue - seqOffset)
                    {
                        error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native layout size.";
                        return false;
                    }
                    seqOffset += fieldLayoutBytes;
                }
            }

            naturalAlignment = structAlign;
            if (isExplicitLayout)
            {
                int span = maxExplicitEnd;
                if (declaredLayoutSize > 0)
                {
                    if (declaredLayoutSize > span) span = declaredLayoutSize;
                }
                else if (structAlign > 1)
                {
                    int rem = span % structAlign;
                    if (rem != 0)
                    {
                        int pad = structAlign - rem;
                        if (pad > int.MaxValue - span)
                        {
                            error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native layout size.";
                            return false;
                        }
                        span += pad;
                    }
                }
                layoutSpanBytes = Math.Max(1, span);
            }
            else
            {
                if (structAlign > 1)
                {
                    int rem = seqOffset % structAlign;
                    if (rem != 0)
                    {
                        int pad = structAlign - rem;
                        if (pad > int.MaxValue - seqOffset)
                        {
                            error = $"Format.Native UDT '{structType.ToDisplayString()}' exceeds maximum supported native layout size.";
                            return false;
                        }
                        seqOffset += pad;
                    }
                }
                if (declaredLayoutSize > seqOffset) seqOffset = declaredLayoutSize;
                layoutSpanBytes = Math.Max(1, seqOffset);
            }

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

    private static void EmitNativeFloatHelpers(StringBuilder sb, bool hasNativeFloat, bool hasNativeDouble)
    {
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
    }

    private static void EmitNativeUdtMethods(
        StringBuilder sb,
        UdtCandidate udt,
        Dictionary<(string OwnerTypeFq, string FieldName, string FieldTypeFq), string> accessorMap)
    {
        int totalBytes = udt.NativeFields.Sum(static f => f.ByteSize);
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
