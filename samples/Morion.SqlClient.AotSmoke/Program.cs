using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Morion.SqlClient.AotSmoke;

internal static class Program
{
    private static async Task<int> Main()
    {
        var memSink = new InMemorySerilogSink();
        using var serilogLogger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Information)
            .WriteTo.Sink(memSink)
            .CreateLogger();

        MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilogLogger, dispose: false);
        serilogLogger.Information(
            "Morion.SqlClient NativeAOT smoke suite starting on OS={Os}, Arch={Arch}, RID={Rid}, Runtime={Runtime}...",
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture,
            RuntimeInformation.RuntimeIdentifier,
            RuntimeInformation.FrameworkDescription);

        string suffix = Guid.NewGuid().ToString("N")[..12];
        string expressDb = "MorionSqlSmoke_" + suffix;
        string localDb = "MorionSqlSmokeLdb_" + suffix;

        string? configuredExpress = GetNonEmptyEnv("MORION_TEST_EXPRESS_SERVER");
        string? configuredLocalDb = GetNonEmptyEnv("MORION_TEST_LOCALDB_SERVER");
        if (!OperatingSystem.IsWindows() && configuredExpress is null)
        {
            serilogLogger.Error(
                "Non-Windows execution requires MORION_TEST_EXPRESS_SERVER (and MORION_TEST_SQL_USER / MORION_TEST_SQL_PASSWORD for SQL auth). " +
                "Optionally set MORION_TEST_LOCALDB_SERVER to target a separate SQL Server 2025 instance.");
            return 1;
        }

        string expressServer = configuredExpress ?? @"np:\\.\pipe\sql\query";
        bool shareExpressAsLocalDb = !OperatingSystem.IsWindows() && configuredLocalDb is null;
        string localDbServer = shareExpressAsLocalDb ? expressServer : (configuredLocalDb ?? @"(localdb)\MSSQLLocalDB");
        string effectiveLocalDb = shareExpressAsLocalDb ? expressDb : localDb;
        string expressMasterCs = BuildConnectionString(expressServer, "master");
        string expressDbCs = BuildConnectionString(expressServer, expressDb);
        string localMasterCs = BuildConnectionString(localDbServer, "master");
        string localDbCs = BuildConnectionString(localDbServer, effectiveLocalDb);

        try
        {
            await CreateDatabaseAsync(expressMasterCs, expressDb).ConfigureAwait(false);
            if (!shareExpressAsLocalDb)
            {
                await CreateDatabaseAsync(localMasterCs, localDb).ConfigureAwait(false);
            }

            await SmokeCoreTransportScenarios.RunAllAsync(expressDbCs, expressDb, localDbCs).ConfigureAwait(false);
            await SmokeBulkVectorOrmScenarios.RunAllAsync(expressDbCs, localDbCs, memSink).ConfigureAwait(false);

            serilogLogger.Information("ALL 16 NATIVEAOT SMOKE SCENARIOS PASSED.");
            return 0;
        }
        catch (Exception ex)
        {
            serilogLogger.Error(ex, "Smoke suite failed");
            return 1;
        }
        finally
        {
            await DropDatabaseSafeAsync(expressMasterCs, expressDb).ConfigureAwait(false);
            if (!shareExpressAsLocalDb)
            {
                await DropDatabaseSafeAsync(localMasterCs, localDb).ConfigureAwait(false);
            }
        }
    }

    private static string BuildConnectionString(string dataSource, string database)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = database,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            Pooling = false,
        };

        string? user = GetNonEmptyEnv("MORION_TEST_SQL_USER");
        string? password = GetNonEmptyEnv("MORION_TEST_SQL_PASSWORD");
        if (user is not null && password is not null)
        {
            csb.IntegratedSecurity = false;
            csb.UserID = user;
            csb.Password = password;
        }
        else
        {
            csb.IntegratedSecurity = true;
        }

        return csb.ConnectionString;
    }

    private static string? GetNonEmptyEnv(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static async Task CreateDatabaseAsync(string masterCs, string dbName)
    {
        await using var conn = new SqlConnection(masterCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand($"CREATE DATABASE [{dbName}];", conn);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task DropDatabaseSafeAsync(string masterCs, string dbName)
    {
        try
        {
            SqlConnection.ClearAllPools();
            await using var conn = new SqlConnection(masterCs);
            await conn.OpenAsync().ConfigureAwait(false);
            string sql = $@"
                IF DB_ID(N'{dbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{dbName}];
                END";
            await using var cmd = new SqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Cleanup warning for {dbName}: {ex.Message}");
        }
    }
}
