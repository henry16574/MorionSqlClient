using System;
using System.Collections.Generic;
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
        return ((uint)(hash ^ (hash >> 32))).ToString("X8");
    }

    internal static string GetHintFileName(INamedTypeSymbol typeSymbol, string suffix)
    {
        string rawKey = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string full = rawKey
            .Replace("global::", string.Empty)
            .Replace('<', '_')
            .Replace('>', '_')
            .Replace('.', '_')
            .Replace(',', '_')
            .Replace(' ', '_');
        return $"{full}_{ComputeStableHashHex(rawKey)}.{suffix}.g.cs";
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
            if (attr.AttributeClass?.ToDisplayString() == metadataName)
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
            if (attr.AttributeClass?.ToDisplayString() == metadataName)
            {
                return attr;
            }
        }
        return null;
    }
}
