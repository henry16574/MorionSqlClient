using Microsoft.CodeAnalysis;
using Morion.SqlClient.SourceGen;

namespace Morion.SqlClient.SourceGen.Orm;

internal readonly record struct OrmDiagnosticItem(
    string Id,
    LocationInfo Location,
    string Arg0,
    string Arg1);

internal static class OrmDiagnostics
{
    private const string Category = "Morion.SqlClient.SourceGen";

    internal static readonly DiagnosticDescriptor CannotInterceptCall = new(
        id: "MSQL003",
        title: "Call site cannot be intercepted at compile time",
        messageFormat: "Call site '{0}' cannot be intercepted at compile time ({1}); runtime will fall back to SqlRowMapperRegistry",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UnsupportedParameterType = new(
        id: "MSQL004",
        title: "Unsupported or inaccessible ORM parameter type",
        messageFormat: "Parameter type '{0}' is unsupported or inaccessible for Morion.SqlClient ORM: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UnsupportedResultType = new(
        id: "MSQL005",
        title: "Unsupported or inaccessible ORM result type",
        messageFormat: "Result type '{0}' is unsupported or inaccessible for Morion.SqlClient ORM: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor InvalidMappingConfiguration = new(
        id: "MSQL006",
        title: "Invalid Morion.SqlClient ORM mapping configuration",
        messageFormat: "Invalid Morion.SqlClient ORM mapping configuration on '{0}': {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    internal static void Report(SourceProductionContext spc, OrmDiagnosticItem item)
    {
        DiagnosticDescriptor descriptor = item.Id switch
        {
            "MSQL003" => CannotInterceptCall,
            "MSQL004" => UnsupportedParameterType,
            "MSQL005" => UnsupportedResultType,
            _ => InvalidMappingConfiguration
        };

        spc.ReportDiagnostic(Diagnostic.Create(descriptor, item.Location.ToLocation(), item.Arg0, item.Arg1));
    }
}
