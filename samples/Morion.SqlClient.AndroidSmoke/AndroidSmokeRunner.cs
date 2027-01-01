using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Morion.SqlClient;
using Serilog;
using Serilog.Extensions.Logging;

namespace Morion.SqlClient.AndroidSmoke;

internal static class AndroidSmokeRunner
{
    internal static async Task RunAllAsync(
        string? expressServer,
        string? localDbServer,
        string? sqlUser,
        string? sqlPassword,
        bool skipLive,
        Action<string, bool> log)
    {
        var memSink = new AndroidInMemorySerilogSink();
        using var serilogLogger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(memSink)
            .CreateLogger();
        MorionSqlClientLogging.LoggerFactory = new SerilogLoggerFactory(serilogLogger, dispose: false);

        var sw = Stopwatch.StartNew();
        log(
            $"Morion.SqlClient Android Smoke starting: OS={RuntimeInformation.OSDescription}, " +
            $"Arch={RuntimeInformation.ProcessArchitecture}, RID={RuntimeInformation.RuntimeIdentifier}, " +
            $"Framework={RuntimeInformation.FrameworkDescription}, IsAndroid={OperatingSystem.IsAndroid()}",
            false);

        await AndroidSmokeCoreTransportScenarios.RunScenario01PlatformAndAlwaysEncryptedAsync(log).ConfigureAwait(false);

        if (skipLive || string.IsNullOrWhiteSpace(expressServer))
        {
            log("SKIP_LIVE: live SQL Server scenarios 02-18 skipped (no express server provided or skip_live=1).", false);
            return;
        }

        string effectiveLocalDbServer = string.IsNullOrWhiteSpace(localDbServer) ? expressServer : localDbServer;
        bool shareExpress = string.Equals(expressServer, effectiveLocalDbServer, StringComparison.OrdinalIgnoreCase);

        string suffix = Guid.NewGuid().ToString("N")[..12];
        string expressDb = "MorionSqlAndExp_" + suffix;
        string localDb = shareExpress ? expressDb : "MorionSqlAndLdb_" + suffix;

        string expressMasterCs = BuildConnectionString(expressServer, "master", sqlUser, sqlPassword, pooling: false);
        string expressDbCs = BuildConnectionString(expressServer, expressDb, sqlUser, sqlPassword, pooling: false);
        string localMasterCs = BuildConnectionString(effectiveLocalDbServer, "master", sqlUser, sqlPassword, pooling: false);
        string localDbCs = BuildConnectionString(effectiveLocalDbServer, localDb, sqlUser, sqlPassword, pooling: false);

        bool expressCreated = false;
        bool localCreated = false;
        try
        {
            await CreateDatabaseAsync(expressMasterCs, expressDb).ConfigureAwait(false);
            expressCreated = true;

            if (!shareExpress)
            {
                await CreateDatabaseAsync(localMasterCs, localDb).ConfigureAwait(false);
                localCreated = true;
            }

            await AndroidSmokeCoreTransportScenarios.RunLiveCoreTransportAsync(expressDbCs, localDbCs, log).ConfigureAwait(false);
            await AndroidSmokeBulkVectorOrmScenarios.RunLiveBulkVectorOrmAsync(expressDbCs, localDbCs, memSink, log).ConfigureAwait(false);

            sw.Stop();
            log($"ALL 18 ANDROID SMOKE SCENARIOS PASSED in {sw.ElapsedMilliseconds} ms.", false);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            if (expressCreated)
            {
                await DropDatabaseSafeAsync(expressMasterCs, expressDb, log).ConfigureAwait(false);
            }

            if (localCreated)
            {
                await DropDatabaseSafeAsync(localMasterCs, localDb, log).ConfigureAwait(false);
            }
        }
    }

    private static string BuildConnectionString(
        string dataSource,
        string database,
        string? user,
        string? password,
        bool pooling)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = database,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            Pooling = pooling,
            ConnectTimeout = 15,
        };

        if (!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(password))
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

    private static async Task CreateDatabaseAsync(string masterCs, string dbName)
    {
        await using var conn = new SqlConnection(masterCs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand($"CREATE DATABASE [{dbName}];", conn);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task DropDatabaseSafeAsync(string masterCs, string dbName, Action<string, bool> log)
    {
        try
        {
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
            log($"Cleanup warning for {dbName}: {ex.Message}", true);
        }
    }
}
