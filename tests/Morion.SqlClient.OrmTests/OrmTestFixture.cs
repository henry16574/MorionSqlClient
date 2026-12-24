using System;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 提供 ORM 整合測試組件層級之暫存資料庫建立與清理夾具（涵蓋 SQL 2022 Express 與 SQL 2025 LocalDB）。
/// </summary>
[TestClass]
public static class OrmTestFixture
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
    private static bool s_localDbDisablesTls;
    private static string? s_localDbSkipReason;
    private static Exception? s_localDbInitError;

    internal static string ExpressDbName { get; } = "MorionSqlOrmExp_" + s_suffix;
    internal static string LocalDbName { get; } = "MorionSqlOrmLdb_" + s_suffix;

    private static string EffectiveLocalDbName => s_localDbSharesExpress ? ExpressDbName : LocalDbName;

    internal static bool UsesCustomExpressServer =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MORION_TEST_EXPRESS_SERVER"));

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
            return BuildExpressConnectionString("master", pooling: false);
        }
    }

    internal static string ExpressConnectionString
    {
        get
        {
            EnsureExpressReady();
            return BuildExpressConnectionString(ExpressDbName, pooling: true);
        }
    }

    internal static string LocalDbMasterConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            return BuildLocalDbConnectionString("master", pooling: false);
        }
    }

    internal static string LocalDbConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            return BuildLocalDbConnectionString(EffectiveLocalDbName, pooling: true);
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

            return BuildLocalDbConnectionString(EffectiveLocalDbName, pooling: true);
        }
    }

    internal static string Sql2025VectorConnectionString =>
        new SqlConnectionStringBuilder(Sql2025ConnectionString)
        {
            VectorTypeSupport = SqlVectorTypeSupport.V1,
        }.ConnectionString;

    internal static string LocalDbVectorConnectionString => Sql2025VectorConnectionString;

    internal static string NonTlsLocalDbConnectionString
    {
        get
        {
            EnsureLocalDbReady();
            if (!s_localDbDisablesTls)
            {
                Assert.Inconclusive("Target server negotiates TLS even with Encrypt=Mandatory; non-TLS LocalDB mode is not active.");
            }

            return BuildLocalDbConnectionString(EffectiveLocalDbName, pooling: true);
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

    internal static string BuildExpressConnectionString(
        string database,
        bool pooling,
        SqlConnectionEncryptOption? encrypt = null,
        bool trustServerCertificate = true,
        bool multipleActiveResultSets = false,
        int? connectTimeout = null) =>
        BuildConnectionString(
            s_expressServer ?? ResolveServerTarget(OperatingSystem.IsWindows(), GetNonEmptyEnv("MORION_TEST_EXPRESS_SERVER"), @"np:\\.\pipe\sql\query")
                ?? throw new InvalidOperationException("MORION_TEST_EXPRESS_SERVER is not configured."),
            database,
            pooling,
            encrypt ?? SqlConnectionEncryptOption.Optional,
            trustServerCertificate,
            multipleActiveResultSets,
            connectTimeout);

    internal static string BuildLocalDbConnectionString(
        string database,
        bool pooling,
        SqlConnectionEncryptOption? encrypt = null,
        bool trustServerCertificate = true) =>
        BuildConnectionString(
            s_localDbServer ?? ResolveServerTarget(OperatingSystem.IsWindows(), GetNonEmptyEnv("MORION_TEST_LOCALDB_SERVER"), @"(localdb)\MSSQLLocalDB")
                ?? throw new InvalidOperationException("MORION_TEST_LOCALDB_SERVER is not configured."),
            database,
            pooling,
            encrypt ?? SqlConnectionEncryptOption.Optional,
            trustServerCertificate,
            multipleActiveResultSets: false,
            connectTimeout: null);

    internal static (IAsyncDisposable? Bridge, string ConnectionString) AcquireTcpExpress(
        SqlConnectionEncryptOption encrypt,
        bool multipleActiveResultSets = false)
    {
        EnsureExpressReady();
        if (UsesCustomExpressServer)
        {
            return (null, BuildExpressConnectionString(
                "master",
                pooling: false,
                encrypt: encrypt,
                trustServerCertificate: true,
                multipleActiveResultSets: multipleActiveResultSets,
                connectTimeout: 10));
        }

        TcpNamedPipeBridge bridge = TcpNamedPipeBridge.Start(@"sql\query");
        string cs = new SqlConnectionStringBuilder
        {
            DataSource = $"tcp:127.0.0.1,{bridge.Port}",
            InitialCatalog = "master",
            IntegratedSecurity = true,
            Encrypt = encrypt,
            TrustServerCertificate = true,
            MultipleActiveResultSets = multipleActiveResultSets,
            Pooling = false,
            ConnectTimeout = 10,
        }.ConnectionString;
        return (bridge, cs);
    }

    private static string BuildConnectionString(
        string dataSource,
        string database,
        bool pooling,
        SqlConnectionEncryptOption encrypt,
        bool trustServerCertificate,
        bool multipleActiveResultSets,
        int? connectTimeout)
    {
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = dataSource,
            InitialCatalog = database,
            Encrypt = encrypt,
            TrustServerCertificate = trustServerCertificate,
            Pooling = pooling,
            MultipleActiveResultSets = multipleActiveResultSets,
        };
        if (connectTimeout.HasValue)
        {
            csb.ConnectTimeout = connectTimeout.Value;
        }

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
    /// 初始化 ORM 整合測試所需的 SQL 2022 Express 與 SQL 2025 LocalDB 暫存資料庫；
    /// 非 Windows 環境未指定伺服器或設定 MORION_TEST_SKIP_LIVE=1 時，不拋出例外以便純單元測試正常執行。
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
        s_localDbDisablesTls = false;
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
                string expressMasterCs = BuildExpressConnectionString("master", pooling: false);
                CreateDatabaseAndProbe(expressMasterCs, ExpressDbName, out s_expressMajorVersion, out bool _);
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
                s_localDbDisablesTls = ProbeDisablesTls(BuildLocalDbConnectionString(EffectiveLocalDbName, pooling: false));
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
            string localDbMasterCs = BuildLocalDbConnectionString("master", pooling: false);
            CreateDatabaseAndProbe(localDbMasterCs, LocalDbName, out s_localDbMajorVersion, out s_localDbDisablesTls);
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
        if (s_expressDbCreated && s_expressServer is not null)
        {
            DropDatabaseSafe(BuildExpressConnectionString("master", pooling: false), ExpressDbName);
        }

        if (s_localDbCreated && !s_localDbSharesExpress && s_localDbServer is not null)
        {
            DropDatabaseSafe(BuildLocalDbConnectionString("master", pooling: false), LocalDbName);
        }
    }

    internal static string UniqueName(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 9, 40)];

    private static void CreateDatabaseAndProbe(string masterCs, string dbName, out int majorVersion, out bool disablesTls)
    {
        using (var conn = new SqlConnection(masterCs))
        {
            conn.Open();
            using (var cmd = new SqlCommand($"CREATE DATABASE [{dbName}];", conn))
            {
                cmd.ExecuteNonQuery();
            }

            using (var verCmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS INT);", conn))
            {
                object? raw = verCmd.ExecuteScalar();
                majorVersion = raw is int v ? v : Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        disablesTls = ProbeDisablesTls(masterCs);
    }

    private static bool ProbeDisablesTls(string baseCs)
    {
        string cs = new SqlConnectionStringBuilder(baseCs)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString;

        try
        {
            using var conn = new SqlConnection(cs);
            conn.Open();
            return conn.EncryptionInfo.NegotiatedEncryptionMode == SqlConnectionEncryptionMode.None;
        }
        catch
        {
            return false;
        }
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
            // 測試收尾階段忽略清理例外。
        }
    }
}
