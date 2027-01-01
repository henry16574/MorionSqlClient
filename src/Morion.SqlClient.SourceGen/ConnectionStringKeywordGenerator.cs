using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Morion.SqlClient.SourceGen;

[Generator(LanguageNames.CSharp)]
public sealed class ConnectionStringKeywordGenerator : IIncrementalGenerator
{
    private const string MarkerAttr = "Microsoft.Data.Common.ConnectionString.SqlConnectionKeywordMapAttribute";

    private readonly record struct KeywordEntry(string EnumName, string KeywordFieldName, string CanonicalLiteral, EquatableArray<string> SynonymFieldNames, bool EmitBuilder = true);

    private readonly record struct KeywordModel(string TargetTypeFq, EquatableArray<KeywordEntry> Entries);

    private static readonly Dictionary<string, string> s_aliasToKeywordField = new(StringComparer.OrdinalIgnoreCase)
    {
        ["App"] = "ApplicationName",
        ["ExtendedProperties"] = "AttachDbFilename",
        ["InitialFileName"] = "AttachDbFilename",
        ["ConnectionTimeout"] = "ConnectTimeout",
        ["Timeout"] = "ConnectTimeout",
        ["Language"] = "CurrentLanguage",
        ["Addr"] = "DataSource",
        ["Address"] = "DataSource",
        ["NetworkAddress"] = "DataSource",
        ["Server"] = "DataSource",
        ["Database"] = "InitialCatalog",
        ["TrustedConnection"] = "IntegratedSecurity",
        ["ConnectionLifetime"] = "LoadBalanceTimeout",
        ["Net"] = "NetworkLibrary",
        ["Network"] = "NetworkLibrary",
        ["Pwd"] = "Password",
        ["Uid"] = "UserId",
        ["User"] = "UserId",
        ["WsId"] = "WorkstationId",
    };

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entries = context.SyntaxProvider.ForAttributeWithMetadataName(
            MarkerAttr,
            static (_, _) => true,
            static (ctx, _) => CollectEntries(ctx.TargetSymbol as INamedTypeSymbol, ctx.SemanticModel.Compilation));

        context.RegisterSourceOutput(entries.Collect(), static (spc, models) =>
        {
            KeywordModel? chosen = null;
            foreach (KeywordModel? candidate in models)
            {
                if (candidate is not { } model || model.Entries.IsEmpty) continue;
                if (chosen is not { } prev || string.CompareOrdinal(model.TargetTypeFq, prev.TargetTypeFq) < 0)
                {
                    chosen = model;
                }
            }
            if (chosen is not { } selected) return;
            EmitBuilderKeywords(spc, selected.Entries);
            EmitOptionsKeywords(spc, selected.Entries);
        });
    }

    private static KeywordModel? CollectEntries(INamedTypeSymbol? targetSymbol, Compilation compilation)
    {
        if (targetSymbol is null) return null;
        INamedTypeSymbol? builderType = compilation.GetTypeByMetadataName("Microsoft.Data.SqlClient.SqlConnectionStringBuilder");
        INamedTypeSymbol? keywordsType = compilation.GetTypeByMetadataName("Microsoft.Data.Common.ConnectionString.DbConnectionStringKeywords");
        INamedTypeSymbol? synonymsType = compilation.GetTypeByMetadataName("Microsoft.Data.Common.ConnectionString.DbConnectionStringSynonyms");
        if (builderType is null || keywordsType is null || synonymsType is null)
            return null;

        INamedTypeSymbol? keywordsEnum = builderType.GetTypeMembers("Keywords").FirstOrDefault();
        if (keywordsEnum is null) return null;

        var keywordFields = keywordsType.GetMembers().OfType<IFieldSymbol>()
            .Where(f => f.IsConst && f.ConstantValue is string)
            .ToDictionary(f => f.Name, f => f, StringComparer.OrdinalIgnoreCase);

        var synonymsByKeyword = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seenLiterals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (IFieldSymbol kw in keywordFields.Values)
        {
            if (kw.ConstantValue is string kwLit)
                seenLiterals.Add(kwLit);
        }
        foreach (IFieldSymbol syn in synonymsType.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst && f.ConstantValue is string))
        {
            string target = s_aliasToKeywordField.TryGetValue(syn.Name, out string? mapped) ? mapped : syn.Name;
            if (!keywordFields.ContainsKey(target)) continue;
            if (!seenLiterals.Add((string)syn.ConstantValue!)) continue;
            if (!synonymsByKeyword.TryGetValue(target, out List<string>? list))
            {
                list = new List<string>();
                synonymsByKeyword[target] = list;
            }
            list.Add(syn.Name);
        }

        var seenKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<KeywordEntry>();
        foreach (IFieldSymbol enumMember in keywordsEnum.GetMembers().OfType<IFieldSymbol>())
        {
            if (!enumMember.HasConstantValue || enumMember.Name == "KeywordsCount") continue;
            if (!keywordFields.TryGetValue(enumMember.Name, out IFieldSymbol? kwField)) continue;
            string literal = (string)kwField.ConstantValue!;
            synonymsByKeyword.TryGetValue(kwField.Name, out List<string>? syns);
            EquatableArray<string> synArr = syns is not null
                ? EquatableArray<string>.FromImmutableArray(syns.OrderBy(s => s, StringComparer.Ordinal).ToImmutableArray())
                : EquatableArray<string>.Empty;
            seenKeywords.Add(kwField.Name);
            result.Add(new KeywordEntry(enumMember.Name, kwField.Name, literal, synArr, EmitBuilder: true));
        }

        // Include NETFRAMEWORK-only unsupported keywords in SqlConnectionOptions so it throws
        // NotSupportedException instead of ArgumentException ("Keyword not supported") on net10.0.
        foreach (string extraKw in new[] { "ConnectionReset", "NetworkLibrary" })
        {
            if (seenKeywords.Contains(extraKw) || !keywordFields.TryGetValue(extraKw, out IFieldSymbol? kwField)) continue;
            string literal = (string)kwField.ConstantValue!;
            synonymsByKeyword.TryGetValue(kwField.Name, out List<string>? syns);
            EquatableArray<string> synArr = syns is not null
                ? EquatableArray<string>.FromImmutableArray(syns.OrderBy(s => s, StringComparer.Ordinal).ToImmutableArray())
                : EquatableArray<string>.Empty;
            result.Add(new KeywordEntry(extraKw, kwField.Name, literal, synArr, EmitBuilder: false));
        }

        return new KeywordModel(
            targetSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            EquatableArray<KeywordEntry>.FromList(result));
    }

    private static void EmitBuilderKeywords(SourceProductionContext spc, EquatableArray<KeywordEntry> entries)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Frozen;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Microsoft.Data.Common.ConnectionString;");
        sb.AppendLine();
        sb.AppendLine("namespace Microsoft.Data.SqlClient");
        sb.AppendLine("{");
        sb.AppendLine("    public sealed partial class SqlConnectionStringBuilder");
        sb.AppendLine("    {");
        sb.AppendLine("        private static string[] CreateValidKeywords()");
        sb.AppendLine("        {");
        sb.AppendLine("            string[] validKeywords = new string[KeywordsCount];");
        foreach (KeywordEntry e in entries)
        {
            if (!e.EmitBuilder) continue;
            sb.AppendLine($"            validKeywords[(int)Keywords.{e.EnumName}] = DbConnectionStringKeywords.{e.KeywordFieldName};");
        }
        sb.AppendLine("            return validKeywords;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        private static FrozenDictionary<string, Keywords> CreateKeywordsDictionary()");
        sb.AppendLine("        {");
        sb.AppendLine("            var pairs = new Dictionary<string, Keywords>(StringComparer.OrdinalIgnoreCase)");
        sb.AppendLine("            {");
        foreach (KeywordEntry e in entries)
        {
            if (!e.EmitBuilder) continue;
            sb.AppendLine($"                {{ DbConnectionStringKeywords.{e.KeywordFieldName}, Keywords.{e.EnumName} }},");
            foreach (string syn in e.SynonymFieldNames)
            {
                sb.AppendLine($"                {{ DbConnectionStringSynonyms.{syn}, Keywords.{e.EnumName} }},");
            }
        }
        sb.AppendLine("            };");
        sb.AppendLine("            return pairs.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("SqlConnectionStringBuilder.KeywordGen.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitOptionsKeywords(SourceProductionContext spc, EquatableArray<KeywordEntry> entries)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Frozen;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Microsoft.Data.Common.ConnectionString;");
        sb.AppendLine();
        sb.AppendLine("namespace Microsoft.Data.SqlClient");
        sb.AppendLine("{");
        sb.AppendLine("    internal sealed partial class SqlConnectionOptions");
        sb.AppendLine("    {");
        sb.AppendLine("        private static FrozenDictionary<string, string> CreateKeywordMap()");
        sb.AppendLine("        {");
        sb.AppendLine("            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);");
        foreach (KeywordEntry e in entries)
        {
            sb.AppendLine($"            map.Add(DbConnectionStringKeywords.{e.KeywordFieldName}, DbConnectionStringKeywords.{e.KeywordFieldName});");
            foreach (string syn in e.SynonymFieldNames)
            {
                sb.AppendLine($"            map.Add(DbConnectionStringSynonyms.{syn}, DbConnectionStringKeywords.{e.KeywordFieldName});");
            }
        }
        sb.AppendLine("            return map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("SqlConnectionOptions.KeywordGen.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }
}
