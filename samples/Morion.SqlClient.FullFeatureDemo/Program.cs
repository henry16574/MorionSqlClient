using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Morion.SqlClient.FullFeatureDemo;

internal static class Program
{
    private static async Task<int> Main()
    {
        string logDir = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDir);
        string latestLog = Path.Combine(logDir, "full-feature-latest.log");
        string timestampedLog = Path.Combine(logDir, $"full-feature-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        if (File.Exists(latestLog)) File.Delete(latestLog);

        var traceSink = new InMemoryTraceSink();
        using var driverLogger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(traceSink)
            .CreateLogger();

        MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(driverLogger, dispose: false);

        using var reportLogger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(latestLog, outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(timestampedLog, outputTemplate: "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        var report = new ComparisonReport(reportLogger, traceSink, latestLog, timestampedLog);
        report.Info("Morion.SqlClient Full-Feature Verification + Differential Data Comparison Demo");

        string suffix = Guid.NewGuid().ToString("N")[..12];
        string expDb = "MorionSqlDemoExp_" + suffix;
        string ldbDb = "MorionSqlDemoLdb_" + suffix;

        string? configuredExpress = GetNonEmptyEnv("MORION_TEST_EXPRESS_SERVER");
        string? configuredLocalDb = GetNonEmptyEnv("MORION_TEST_LOCALDB_SERVER");
        if (!OperatingSystem.IsWindows() && configuredExpress is null)
        {
            report.Info(
                "Non-Windows execution requires MORION_TEST_EXPRESS_SERVER (and MORION_TEST_SQL_USER / MORION_TEST_SQL_PASSWORD for SQL auth). " +
                "Optionally set MORION_TEST_LOCALDB_SERVER to target a separate SQL Server 2025 instance.");
            return 1;
        }

        string expressServer = configuredExpress ?? @"np:\\.\pipe\sql\query";
        bool shareExpressAsLocalDb = !OperatingSystem.IsWindows() && configuredLocalDb is null;
        string localDbServer = shareExpressAsLocalDb ? expressServer : (configuredLocalDb ?? @"(localdb)\MSSQLLocalDB");
        string effectiveLocalDb = shareExpressAsLocalDb ? expDb : ldbDb;
        bool useTcpBridge = OperatingSystem.IsWindows() && configuredExpress is null;

        string expMasterCs = BuildConnectionString(expressServer, "master");
        string expDbCs = BuildConnectionString(expressServer, expDb);
        string ldbMasterCs = BuildConnectionString(localDbServer, "master");
        string ldbDbCs = BuildConnectionString(localDbServer, effectiveLocalDb);

        try
        {
            await CreateDbAsync(expMasterCs, expDb).ConfigureAwait(false);
            if (!shareExpressAsLocalDb)
            {
                await CreateDbAsync(ldbMasterCs, ldbDb).ConfigureAwait(false);
            }

            await SuitesCoreTransportAndTx.RunAsync(report, expDbCs, expDb, ldbDbCs, useTcpBridge).ConfigureAwait(false);
            await SuitesBulkTvpAndStreams.RunAsync(report, expDbCs).ConfigureAwait(false);
            await SuitesSql2025UdtAndOrm.RunAsync(report, expDbCs, ldbDbCs).ConfigureAwait(false);

            report.PrintFinalScorecard();
            return (report.FailedComparisons == 0 && report.FailedSuites == 0) ? 0 : 1;
        }
        finally
        {
            await DropDbSafeAsync(expMasterCs, expDb).ConfigureAwait(false);
            if (!shareExpressAsLocalDb)
            {
                await DropDbSafeAsync(ldbMasterCs, ldbDb).ConfigureAwait(false);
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

    private static async Task CreateDbAsync(string masterCs, string db)
    {
        await using var c = new SqlConnection(masterCs);
        await c.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand($"CREATE DATABASE [{db}];", c);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task DropDbSafeAsync(string masterCs, string db)
    {
        try
        {
            SqlConnection.ClearAllPools();
            await using var c = new SqlConnection(masterCs);
            await c.OpenAsync().ConfigureAwait(false);
            string sql = $@"
                IF DB_ID(N'{db}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{db}];
                END";
            await using var cmd = new SqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore teardown failure.
        }
    }
}
