extern alias OfficialClient;

using System;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OfficialSql = OfficialClient::Microsoft.Data.SqlClient;

namespace Morion.SqlClient.OracleTests;

/// <summary>
/// 提供測試組件層級之暫存資料庫建立與清理夾具（同時涵蓋 SQL 2022 Express 與 SQL 2025 LocalDB）。
/// </summary>
[TestClass]
public static class OracleTestFixture
{
    private static readonly string s_suffix = Guid.NewGuid().ToString("N")[..12];

    private static bool s_expressDbCreated;
    private static string? s_expressServer;
    private static int s_expressMajorVersion;
    private static string? s_expressSkipReason;
    private static Exception? s_expressInitError;

    private static bool s_localDbCreated;
    private static string? s_localDbServer;
    private static bool s_localDbSharesExpress;
    private static int s_localDbMajorVersion;
    private static string? s_localDbSkipReason;
    private static Exception? s_localDbInitError;

    internal static string ExpressDbName { get; } = "MorionSqlOracleExp_" + s_suffix;
    internal static string LocalDbName { get; } = "MorionSqlOracleLdb_" + s_suffix;

    private static string EffectiveLocalDbName => s_localDbSharesExpress ? ExpressDbName : LocalDbName;

    internal static bool ShouldSkipLiveTests
    {
        get
        {
            string? value = GetNonEmptyEnv("MORION_TEST_SKIP_LIVE");
            return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static string ExpressMasterConnectionString
    {
        get
        {
            EnsureExpressReady();
            return BuildConnectionString(s_expressServer!, "master", pooling: false);
        }
    }

    internal static string ExpressConnectionString
    {
        get
        {
            EnsureExpressReady();
            return BuildConnectionString(s_expressServer!, ExpressDbName, pooling: true);
        }
    }

    internal static string LocalDbMasterConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            return BuildConnectionString(s_localDbServer!, "master", pooling: false);
        }
    }

    internal static string LocalDbConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            return BuildConnectionString(s_localDbServer!, EffectiveLocalDbName, pooling: true);
        }
    }

    internal static string Sql2025ConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            if (s_localDbMajorVersion < 17)
            {
                Assert.Inconclusive($"SQL Server 2025 (major version >= 17) required; current target reports major version {s_localDbMajorVersion}.");
            }

            return BuildConnectionString(s_localDbServer!, EffectiveLocalDbName, pooling: true);
        }
    }

    internal static string? ResolveServerTarget(
        bool isWindows,
        string? configuredServer,
        string windowsDefaultServer,
        string? nonWindowsFallbackServer = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredServer))
        {
            return configuredServer.Trim();
        }

        if (isWindows)
        {
            return windowsDefaultServer;
        }

        return string.IsNullOrWhiteSpace(nonWindowsFallbackServer) ? null : nonWindowsFallbackServer.Trim();
    }

    private static string BuildConnectionString(string dataSource, string database, bool pooling)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = database,
            Encrypt = SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = true,
            Pooling = pooling,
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

    private static void EnsureExpressReady()
    {
        if (s_expressInitError is not null)
        {
            Assert.Fail($"SQL Server Express test fixture initialization failed: {s_expressInitError}");
        }

        if (s_expressSkipReason is not null)
        {
            Assert.Inconclusive(s_expressSkipReason);
        }

        if (!s_expressDbCreated || s_expressServer is null)
        {
            Assert.Inconclusive("SQL Server Express test database was not initialized.");
        }
    }

    private static void EnsureLocalDbReady()
    {
        if (s_localDbInitError is not null)
        {
            Assert.Fail($"SQL Server LocalDB test fixture initialization failed: {s_localDbInitError}");
        }

        if (s_localDbSkipReason is not null)
        {
            Assert.Inconclusive(s_localDbSkipReason);
        }

        if (!s_localDbCreated || s_localDbServer is null)
        {
            Assert.Inconclusive("SQL Server LocalDB test database was not initialized.");
        }
    }

    /// <summary>
    /// 初始化測試暫存資料庫；非 Windows 環境未指定伺服器或設定 MORION_TEST_SKIP_LIVE=1 時，不拋出例外以便純單元測試正常執行。
    /// </summary>
    [AssemblyInitialize]
    public static void AssemblyInitialize(TestContext _)
    {
        s_expressDbCreated = false;
        s_expressServer = null;
        s_expressMajorVersion = 0;
        s_expressSkipReason = null;
        s_expressInitError = null;

        s_localDbCreated = false;
        s_localDbServer = null;
        s_localDbSharesExpress = false;
        s_localDbMajorVersion = 0;
        s_localDbSkipReason = null;
        s_localDbInitError = null;

        if (ShouldSkipLiveTests)
        {
            const string reason = "Live SQL Server tests skipped because MORION_TEST_SKIP_LIVE is enabled.";
            s_expressSkipReason = reason;
            s_localDbSkipReason = reason;
            return;
        }

        s_expressServer = ResolveServerTarget(
            OperatingSystem.IsWindows(),
            GetNonEmptyEnv("MORION_TEST_EXPRESS_SERVER"),
            @"np:\\.\pipe\sql\query");

        if (s_expressServer is null)
        {
            s_expressSkipReason = "Live SQL Server Express tests skipped on non-Windows: set MORION_TEST_EXPRESS_SERVER (and MORION_TEST_SQL_USER / MORION_TEST_SQL_PASSWORD for SQL auth).";
        }
        else
        {
            try
            {
                string expressMasterCs = BuildConnectionString(s_expressServer, "master", pooling: false);
                CreateDatabaseAndProbe(expressMasterCs, ExpressDbName, out s_expressMajorVersion);
                s_expressDbCreated = true;
            }
            catch (Exception ex)
            {
                s_expressInitError = ex;
            }
        }

        string? localDbConfigured = GetNonEmptyEnv("MORION_TEST_LOCALDB_SERVER");
        if (!OperatingSystem.IsWindows() && localDbConfigured is null)
        {
            if (s_expressDbCreated)
            {
                s_localDbSharesExpress = true;
                s_localDbServer = s_expressServer;
                s_localDbMajorVersion = s_expressMajorVersion;
                s_localDbCreated = true;
            }
            else if (s_expressInitError is not null)
            {
                s_localDbInitError = s_expressInitError;
            }
            else
            {
                s_localDbSkipReason = "Live SQL Server LocalDB tests skipped on non-Windows: set MORION_TEST_LOCALDB_SERVER or MORION_TEST_EXPRESS_SERVER (and MORION_TEST_SQL_USER / MORION_TEST_SQL_PASSWORD for SQL auth).";
            }

            return;
        }

        s_localDbServer = ResolveServerTarget(
            OperatingSystem.IsWindows(),
            localDbConfigured,
            @"(localdb)\MSSQLLocalDB");

        if (s_localDbServer is null)
        {
            s_localDbSkipReason = "Live SQL Server LocalDB tests skipped on non-Windows: set MORION_TEST_LOCALDB_SERVER.";
            return;
        }

        try
        {
            string localDbMasterCs = BuildConnectionString(s_localDbServer, "master", pooling: false);
            CreateDatabaseAndProbe(localDbMasterCs, LocalDbName, out s_localDbMajorVersion);
            s_localDbCreated = true;
        }
        catch (Exception ex)
        {
            s_localDbInitError = ex;
        }
    }

    /// <summary>
    /// 清理所有暫存測試資料庫與連線池。
    /// </summary>
    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        SqlConnection.ClearAllPools();
        OfficialSql.SqlConnection.ClearAllPools();
        if (s_expressDbCreated && s_expressServer is not null)
        {
            DropDatabaseSafe(BuildConnectionString(s_expressServer, "master", pooling: false), ExpressDbName);
        }

        if (s_localDbCreated && !s_localDbSharesExpress && s_localDbServer is not null)
        {
            DropDatabaseSafe(BuildConnectionString(s_localDbServer, "master", pooling: false), LocalDbName);
        }
    }

    private static void CreateDatabaseAndProbe(string masterCs, string dbName, out int majorVersion)
    {
        using var conn = new SqlConnection(masterCs);
        conn.Open();
        using (var cmd = new SqlCommand($"CREATE DATABASE [{dbName}];", conn))
        {
            cmd.ExecuteNonQuery();
        }

        using var verCmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT);", conn);
        object? raw = verCmd.ExecuteScalar();
        majorVersion = raw is int v ? v : Convert.ToInt32(raw, CultureInfo.InvariantCulture);
    }

    private static void DropDatabaseSafe(string masterCs, string dbName)
    {
        try
        {
            using var conn = new SqlConnection(masterCs);
            conn.Open();
            string sql = $@"
                IF DB_ID(N'{dbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{dbName}];
                END";
            using var cmd = new SqlCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }
        catch
        {
            // Ignore cleanup errors during test teardown.
        }
    }
}
