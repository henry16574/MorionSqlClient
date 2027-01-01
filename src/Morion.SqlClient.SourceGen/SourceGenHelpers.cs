using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Morion.SqlClient.SourceGen;

internal static class SourceGenHelpers
{
    internal static readonly SymbolDisplayFormat NamespaceEscapeKeywordsFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    internal static string EscapeStringLiteral(string value)
    {
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                case '\u0085': sb.Append("\\u0085"); break;
                case '\u2028': sb.Append("\\u2028"); break;
                case '\u2029': sb.Append("\\u2029"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    internal static string MakeSafeIdentifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        }
        return sb.Length == 0 || char.IsDigit(sb[0]) ? "_" + sb : sb.ToString();
    }

    internal static string ComputeStableHashHex(string value)
    {
        // Deterministic 64-bit FNV-1a truncated to 8 hex chars to prevent identifier / hint-name collisions.
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < value.Length; i++)
        {
            hash ^= value[i];
            hash *= 1099511628211UL;
        }
        return ((uint)(hash ^ (hash >> 32))).ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static string GetHintFileName(INamedTypeSymbol typeSymbol, string suffix)
    {
        string rawKey = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string full = MakeSafeIdentifier(rawKey.Replace("global::", string.Empty));
        return $"{full}_{ComputeStableHashHex(rawKey)}.{suffix}.g.cs";
    }

    internal static string GetUnescapedNamespace(INamespaceSymbol? ns)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        for (INamespaceSymbol? cur = ns; cur is not null && !cur.IsGlobalNamespace; cur = cur.ContainingNamespace)
        {
            parts.Add(cur.MetadataName);
        }
        parts.Reverse();
        return string.Join(".", parts);
    }

    internal static bool HasAccessibleParameterlessCtor(INamedTypeSymbol typeSymbol, Compilation compilation)
    {
        if (typeSymbol.IsValueType)
        {
            foreach (IMethodSymbol ctor in typeSymbol.InstanceConstructors)
            {
                if (!ctor.IsImplicitlyDeclared && ctor.Parameters.Length == 0)
                {
                    return compilation.IsSymbolAccessibleWithin(ctor, compilation.Assembly);
                }
            }
            return true;
        }

        foreach (IMethodSymbol ctor in typeSymbol.InstanceConstructors)
        {
            if (ctor.Parameters.Length == 0 &&
                compilation.IsSymbolAccessibleWithin(ctor, compilation.Assembly))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasAccessibleStaticNullMember(INamedTypeSymbol typeSymbol, Compilation compilation)
    {
        ITypeSymbol target = typeSymbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        foreach (ISymbol member in typeSymbol.GetMembers("Null"))
        {
            if (!member.IsStatic)
            {
                continue;
            }

            if (member is IPropertySymbol { IsIndexer: false, GetMethod: { } getter } prop &&
                prop.Type.NullableAnnotation != NullableAnnotation.Annotated &&
                compilation.IsSymbolAccessibleWithin(prop, compilation.Assembly) &&
                compilation.IsSymbolAccessibleWithin(getter, compilation.Assembly) &&
                SymbolEqualityComparer.Default.Equals(prop.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), target))
            {
                return true;
            }

            if (member is IFieldSymbol field &&
                field.Type.NullableAnnotation != NullableAnnotation.Annotated &&
                compilation.IsSymbolAccessibleWithin(field, compilation.Assembly) &&
                SymbolEqualityComparer.Default.Equals(field.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), target))
            {
                return true;
            }
        }

        return false;
    }

    internal static ITypeSymbol UnwrapNullable(ITypeSymbol typeSymbol, out bool isNullableValueType)
    {
        if (typeSymbol is INamedTypeSymbol named &&
            named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            named.TypeArguments.Length == 1)
        {
            isNullableValueType = true;
            return named.TypeArguments[0];
        }

        isNullableValueType = false;
        return typeSymbol;
    }

    internal static bool HasAttribute(ISymbol symbol, string metadataName)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (MatchesMetadataName(attr.AttributeClass, metadataName))
            {
                return true;
            }
        }
        return false;
    }

    internal static AttributeData? FindAttribute(ISymbol symbol, string metadataName)
    {
        foreach (AttributeData attr in symbol.GetAttributes())
        {
            if (MatchesMetadataName(attr.AttributeClass, metadataName))
            {
                return attr;
            }
        }
        return null;
    }

    internal static bool ImplementsInterface(INamedTypeSymbol? typeSymbol, string interfaceMetadataName)
        => typeSymbol is not null && ContainsInterface(typeSymbol.AllInterfaces, interfaceMetadataName);

    internal static bool ContainsInterface(ImmutableArray<INamedTypeSymbol> interfaces, string interfaceMetadataName)
    {
        if (interfaces.IsDefaultOrEmpty)
        {
            return false;
        }

        for (int i = 0; i < interfaces.Length; i++)
        {
            if (MatchesMetadataName(interfaces[i], interfaceMetadataName))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesNamespace(INamespaceSymbol? ns, string expectedNamespace)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return expectedNamespace.Length == 0;
        }

        int end = expectedNamespace.Length;
        for (INamespaceSymbol? cur = ns; cur is not null && !cur.IsGlobalNamespace; cur = cur.ContainingNamespace)
        {
            if (!ReferenceEquals(cur, ns))
            {
                if (end == 0 || expectedNamespace[end - 1] != '.')
                {
                    return false;
                }
                end--;
            }

            string nsPart = cur.Name;
            if (nsPart.Length == 0 || end < nsPart.Length)
            {
                return false;
            }

            int start = end - nsPart.Length;
            if (string.CompareOrdinal(expectedNamespace, start, nsPart, 0, nsPart.Length) != 0)
            {
                return false;
            }
            end = start;
        }

        return end == 0;
    }

    internal static bool MatchesMetadataName(INamedTypeSymbol? typeSymbol, string metadataName)
    {
        if (typeSymbol is null)
        {
            return false;
        }

        // Walk containing types and namespaces backwards to match metadataName without allocating ToDisplayString().
        int end = metadataName.Length;
        for (INamedTypeSymbol? cur = typeSymbol; cur is not null; cur = cur.ContainingType)
        {
            if (cur.Arity != 0)
            {
                return false;
            }
            string part = cur.Name;
            if (part.Length == 0 || end < part.Length)
            {
                return false;
            }
            int start = end - part.Length;
            if (string.CompareOrdinal(metadataName, start, part, 0, part.Length) != 0)
            {
                return false;
            }
            if (cur.ContainingType is not null)
            {
                if (start == 0 || metadataName[start - 1] != '.')
                {
                    return false;
                }
                end = start - 1;
            }
            else
            {
                end = start;
            }
        }

        for (INamespaceSymbol? ns = typeSymbol.ContainingNamespace; ns is not null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
        {
            if (end == 0 || metadataName[end - 1] != '.')
            {
                return false;
            }
            end--;
            string nsPart = ns.Name;
            if (nsPart.Length == 0 || end < nsPart.Length)
            {
                return false;
            }
            int start = end - nsPart.Length;
            if (string.CompareOrdinal(metadataName, start, nsPart, 0, nsPart.Length) != 0)
            {
                return false;
            }
            end = start;
        }

        return end == 0;
    }

    internal static bool TryReadMetadataStructLayout(
        INamedTypeSymbol structType,
        Compilation compilation,
        out TypeAttributes layoutKind,
        out Dictionary<string, int>? fieldOffsets,
        out int packingSize,
        out int classSize)
    {
        layoutKind = default;
        fieldOffsets = null;
        packingSize = 0;
        classSize = 0;

        MetadataReference? metaRef = compilation.GetMetadataReference(structType.ContainingAssembly);
        if (metaRef is PortableExecutableReference peRef)
        {
            return TryReadMetadataFromReference(peRef, structType, out layoutKind, out fieldOffsets, out packingSize, out classSize);
        }

        if (metaRef is null && SymbolEqualityComparer.Default.Equals(structType.ContainingAssembly, compilation.Assembly))
        {
            foreach (MetadataReference r in compilation.References)
            {
                if (r is PortableExecutableReference modRef &&
                    modRef.Properties.Kind == MetadataImageKind.Module &&
                    TryReadMetadataFromReference(modRef, structType, out layoutKind, out fieldOffsets, out packingSize, out classSize))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadMetadataFromReference(
        PortableExecutableReference peRef,
        INamedTypeSymbol structType,
        out TypeAttributes layoutKind,
        out Dictionary<string, int>? fieldOffsets,
        out int packingSize,
        out int classSize)
    {
        layoutKind = default;
        fieldOffsets = null;
        packingSize = 0;
        classSize = 0;

        try
        {
            Metadata metadata = peRef.GetMetadata();
            if (metadata is AssemblyMetadata asmMetadata)
            {
                foreach (ModuleMetadata module in asmMetadata.GetModules())
                {
                    if (TryReadMetadataFromModule(module, structType, out layoutKind, out fieldOffsets, out packingSize, out classSize))
                    {
                        return true;
                    }
                }
            }
            else if (metadata is ModuleMetadata modMetadata)
            {
                return TryReadMetadataFromModule(modMetadata, structType, out layoutKind, out fieldOffsets, out packingSize, out classSize);
            }
        }
        catch (Exception)
        {
            return false;
        }

        return false;
    }

    private static bool TryReadMetadataFromModule(
        ModuleMetadata module,
        INamedTypeSymbol structType,
        out TypeAttributes layoutKind,
        out Dictionary<string, int>? fieldOffsets,
        out int packingSize,
        out int classSize)
    {
        layoutKind = default;
        fieldOffsets = null;
        packingSize = 0;
        classSize = 0;

        MetadataReader reader = module.GetMetadataReader();
        if (!TryFindMetadataTypeDefinition(reader, structType, out TypeDefinition targetTd))
        {
            return false;
        }

        layoutKind = targetTd.Attributes & TypeAttributes.LayoutMask;
        TypeLayout layout = targetTd.GetLayout();
        packingSize = layout.PackingSize;
        classSize = layout.Size;
        if (layoutKind == TypeAttributes.ExplicitLayout)
        {
            var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (FieldDefinitionHandle fdh in targetTd.GetFields())
            {
                FieldDefinition fd = reader.GetFieldDefinition(fdh);
                if ((fd.Attributes & (FieldAttributes.Static | FieldAttributes.Literal)) != 0)
                {
                    continue;
                }
                string fieldName = reader.GetString(fd.Name);
                int offset = fd.GetOffset();
                if (offsets.ContainsKey(fieldName))
                {
                    return false;
                }
                offsets[fieldName] = offset;
            }
            fieldOffsets = offsets;
        }

        return true;
    }

    private static bool TryFindMetadataTypeDefinition(
        MetadataReader reader,
        INamedTypeSymbol structType,
        out TypeDefinition targetTd)
    {
        var typeChain = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? cur = structType; cur is not null; cur = cur.ContainingType)
        {
            typeChain.Add(cur);
        }
        typeChain.Reverse();

        INamedTypeSymbol topLevel = typeChain[0];
        string expectedNamespace = GetUnescapedNamespace(topLevel.ContainingNamespace);
        string topName = topLevel.MetadataName;

        bool foundTop = false;
        TypeDefinition current = default;
        foreach (TypeDefinitionHandle tdh in reader.TypeDefinitions)
        {
            TypeDefinition td = reader.GetTypeDefinition(tdh);
            if (td.IsNested)
            {
                continue;
            }
            if (!reader.StringComparer.Equals(td.Name, topName))
            {
                continue;
            }
            bool nsMatches = expectedNamespace.Length == 0
                ? td.Namespace.IsNil || reader.StringComparer.Equals(td.Namespace, string.Empty)
                : !td.Namespace.IsNil && reader.StringComparer.Equals(td.Namespace, expectedNamespace);
            if (!nsMatches)
            {
                continue;
            }
            current = td;
            foundTop = true;
            break;
        }

        if (!foundTop)
        {
            targetTd = default;
            return false;
        }

        for (int i = 1; i < typeChain.Count; i++)
        {
            string nestedName = typeChain[i].MetadataName;
            bool foundNested = false;
            foreach (TypeDefinitionHandle nestedHandle in current.GetNestedTypes())
            {
                TypeDefinition nestedTd = reader.GetTypeDefinition(nestedHandle);
                if (reader.StringComparer.Equals(nestedTd.Name, nestedName))
                {
                    current = nestedTd;
                    foundNested = true;
                    break;
                }
            }
            if (!foundNested)
            {
                targetTd = default;
                return false;
            }
        }

        targetTd = current;
        return true;
    }
}
