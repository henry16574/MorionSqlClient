using System;
using System.Collections.Generic;
using System.Data;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace Morion.SqlClient.AndroidSmoke;

internal static class AndroidSmokeCoreTransportScenarios
{
    internal static async Task RunLiveCoreTransportAsync(string expressDbCs, string localDbCs, Action<string, bool> log)
    {
        await RunScenario02DirectTcpAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario03TlsMandatoryAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario04TlsUntrustedCertAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario05Sql2025LocalDbAsync(localDbCs, log).ConfigureAwait(false);
        await RunScenario06ConnectionPoolingAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario07CoreCrudAndScalarsAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario08SqlBatchAsync(expressDbCs, log).ConfigureAwait(false);
        await RunScenario09LocalTransactionAsync(expressDbCs, log).ConfigureAwait(false);
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Assertion failed: " + message);
        }
    }

    private static void RequireThrows<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Assertion failed ({message}): expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}", ex);
        }

        throw new InvalidOperationException($"Assertion failed ({message}): expected {typeof(T).Name}, no exception thrown.");
    }

    internal static async Task RunScenario01PlatformAndAlwaysEncryptedAsync(Action<string, bool> log)
    {
        Require(OperatingSystem.IsAndroid(), "Scenario 01: expected OperatingSystem.IsAndroid() == true");

        string[] aeKeywords =
        {
            "Server=localhost;Column Encryption Setting=Enabled;",
            "Server=localhost;Column Encryption Setting=Disabled;",
            "Server=localhost;columnEncryption=Enabled;",
            "Server=localhost;Enclave Attestation Url=https://attest.invalid;",
            "Server=localhost;Attestation Protocol=AAS;",
        };

        foreach (string cs in aeKeywords)
        {
            RequireThrows<NotSupportedException>(() => _ = new SqlConnectionStringBuilder(cs), $"CSB should reject {cs}");
            RequireThrows<ArgumentException>(() => { using var _ = new SqlConnection(cs); }, $"SqlConnection should reject {cs}");
        }

        using (var closed = new SqlConnection("Server=tcp:127.0.0.1,1433;Database=master;"))
        {
            Require(closed.EncryptionInfo.NegotiatedEncryptionMode is null && closed.EncryptionInfo.NegotiatedEncryptionProtocol is null, "Closed connection EncryptionInfo should be empty");
            RequireThrows<NotSupportedException>(() => _ = closed.GetSchema(), "GetSchema should throw NotSupportedException");
        }

        await RequirePlatformUnsupportedAsync(@"Server=(localdb)\MSSQLLocalDB;Database=master;User ID=sa;Password=x;Connect Timeout=2;", "LocalDB").ConfigureAwait(false);
        await RequirePlatformUnsupportedAsync(@"Server=np:\\.\pipe\sql\query;Database=master;User ID=sa;Password=x;Connect Timeout=2;", "NamedPipe").ConfigureAwait(false);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int closedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        try
        {
            await using var conn = new SqlConnection($"Server=tcp:127.0.0.1,{closedPort};Database=master;User ID=sa;Password=x;Encrypt=Optional;TrustServerCertificate=true;Connect Timeout=1;Pooling=false;");
            await conn.OpenAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Scenario 01: expected SqlException for closed local TCP port");
        }
        catch (SqlException)
        {
            // Expected.
        }

        log("[PASS 01] Android platform contract, Always Encrypted rejection, GetSchema, LocalDB/NP guards & closed TCP", false);
    }

    private static async Task RequirePlatformUnsupportedAsync(string cs, string label)
    {
        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Scenario 01: expected PlatformNotSupportedException for {label}");
        }
        catch (PlatformNotSupportedException)
        {
            // Expected directly.
        }
        catch (SqlException ex) when (ex.InnerException is PlatformNotSupportedException)
        {
            // Expected wrapped.
        }
    }

    private static async Task RunScenario02DirectTcpAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT @@VERSION, CONVERT(nvarchar(128), SERVERPROPERTY('Edition')), SUSER_SNAME()", conn);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 02: expected row");
        string ver = r.GetString(0);
        string edition = r.GetString(1);
        string user = r.GetString(2);
        Require(ver.Contains("SQL Server", StringComparison.OrdinalIgnoreCase), "Scenario 02: expected SQL Server version");
        log($"[PASS 02] Direct TCP (SniTcpHandle): Edition='{edition}', User='{user}'", false);
    }

    private static async Task RunScenario03TlsMandatoryAsync(string baseCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(baseCs)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            Pooling = false,
        }.ConnectionString;

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        SqlConnectionEncryptionInfo info = conn.EncryptionInfo;
        Require(info.NegotiatedEncryptionMode == SqlConnectionEncryptionMode.Full, $"Scenario 03: expected Full, got {info.NegotiatedEncryptionMode}");
        Require(info.NegotiatedEncryptionProtocol is not null, "Scenario 03: expected non-null TLS protocol");
        Require(info.NegotiatedCipherSuiteId is not null, "Scenario 03: expected non-null cipher suite");
        using X509Certificate2? cert = info.GetServerCertificate();
        Require(cert is not null, "Scenario 03: expected non-null server certificate");
        log($"[PASS 03] Android TLS Mandatory + EncryptionInfo: Mode={info.NegotiatedEncryptionMode}, Protocol={info.NegotiatedEncryptionProtocol}, Cipher={info.NegotiatedCipherSuiteId}", false);
    }

    private static async Task RunScenario04TlsUntrustedCertAsync(string baseCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(baseCs)
        {
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false,
            Pooling = false,
        }.ConnectionString;

        try
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Scenario 04: expected SqlException for untrusted self-signed cert");
        }
        catch (SqlException ex)
        {
            SqlServerCertificateValidationErrors? errors = ex.EncryptionInfo.ValidationErrors;
            Require(ex.EncryptionInfo.NegotiatedEncryptionMode == SqlConnectionEncryptionMode.Full, $"Scenario 04: expected Full, got {ex.EncryptionInfo.NegotiatedEncryptionMode}");
            Require(errors is not null && errors.Value != SqlServerCertificateValidationErrors.None, $"Scenario 04: expected validation errors, got {errors}");
            using X509Certificate2? cert = ex.EncryptionInfo.GetServerCertificate();
            Require(cert is not null, "Scenario 04: expected presented server certificate on SqlException.EncryptionInfo");
            log($"[PASS 04] Android TLS untrusted cert rejected: Mode={ex.EncryptionInfo.NegotiatedEncryptionMode}, Errors={errors}", false);
        }
    }

    private static async Task RunScenario05Sql2025LocalDbAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new SqlCommand("SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), DB_NAME()", conn);
        await using SqlDataReader r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 05: expected row");
        string pv = r.GetString(0);
        Require(pv.StartsWith("17.", StringComparison.Ordinal), $"Scenario 05: expected SQL Server 2025 (17.x), got '{pv}'");
        log($"[PASS 05] SQL Server 2025 LocalDB over TCP: ProductVersion={pv}, DB={r.GetString(1)}", false);
    }

    private static async Task RunScenario06ConnectionPoolingAsync(string baseCs, Action<string, bool> log)
    {
        string cs = new SqlConnectionStringBuilder(baseCs) { Pooling = true, MaxPoolSize = 10 }.ConnectionString;
        var tasks = new List<Task<int>>();
        for (int i = 0; i < 8; i++)
        {
            int idx = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var conn = new SqlConnection(cs);
                await conn.OpenAsync().ConfigureAwait(false);
                await using var cmd = new SqlCommand("SELECT @v", conn);
                cmd.Parameters.AddWithValue("@v", idx);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
            }));
        }

        int[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        for (int i = 0; i < 8; i++)
        {
            Require(results[i] == i, $"Scenario 06: task {i} mismatch");
        }

        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            SqlConnection.ClearPool(conn);
        }

        SqlConnection.ClearAllPools();
        log("[PASS 06] Connection Pooling (concurrent 8x + ClearPool + ClearAllPools)", false);
    }

    private static async Task RunScenario07CoreCrudAndScalarsAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);

        const string ddlTable = @"
            CREATE TABLE dbo.ScalarTest (
                Id INT IDENTITY(1,1) PRIMARY KEY,
                CBit BIT NOT NULL, CTiny TINYINT NOT NULL, CSmall SMALLINT NOT NULL,
                CInt INT NOT NULL, CBig BIGINT NOT NULL, CReal REAL NOT NULL,
                CFloat FLOAT NOT NULL, CDec DECIMAL(18,4) NOT NULL, CMoney MONEY NOT NULL,
                CGuid UNIQUEIDENTIFIER NOT NULL, CDate DATE NOT NULL, CTime TIME(7) NOT NULL,
                CDt2 DATETIME2(7) NOT NULL, CDto DATETIMEOFFSET(7) NOT NULL,
                CVar VARCHAR(50) NOT NULL, CNVar NVARCHAR(100) NOT NULL,
                CMax NVARCHAR(MAX) NULL, CBin VARBINARY(MAX) NOT NULL
            );";
        const string ddlProc = @"
            CREATE PROCEDURE dbo.EchoAndSum
                @A INT, @B INT, @SumOut INT OUTPUT
            AS
            BEGIN
                SET @SumOut = @A + @B;
                RETURN @A * @B;
            END;";
        await using (var cmd = new SqlCommand(ddlTable, conn)) await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        await using (var cmd = new SqlCommand(ddlProc, conn)) await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        var guid = Guid.NewGuid();
        var dOnly = new DateOnly(2026, 11, 20);
        var tOnly = new TimeOnly(9, 30, 45, 123);
        var dt2 = new DateTime(2026, 11, 20, 9, 30, 45, DateTimeKind.Unspecified);
        var dto = new DateTimeOffset(2026, 11, 20, 9, 30, 45, TimeSpan.FromHours(8));
        byte[] binData = { 1, 2, 3, 254, 255 };

        await using (var ins = new SqlCommand(@"
            INSERT INTO dbo.ScalarTest (CBit,CTiny,CSmall,CInt,CBig,CReal,CFloat,CDec,CMoney,CGuid,CDate,CTime,CDt2,CDto,CVar,CNVar,CMax,CBin)
            OUTPUT INSERTED.Id
            VALUES (@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,@p12,@p13,@p14,@p15,@p16,@p17,@p18)", conn))
        {
            ins.Parameters.Add("@p1", SqlDbType.Bit).Value = true;
            ins.Parameters.Add("@p2", SqlDbType.TinyInt).Value = (byte)200;
            ins.Parameters.Add("@p3", SqlDbType.SmallInt).Value = (short)-1234;
            ins.Parameters.Add("@p4", SqlDbType.Int).Value = 987654;
            ins.Parameters.Add("@p5", SqlDbType.BigInt).Value = 9_000_000_000_001L;
            ins.Parameters.Add("@p6", SqlDbType.Real).Value = 1.5f;
            ins.Parameters.Add("@p7", SqlDbType.Float).Value = 3.14159265;
            SqlParameter pDec = ins.Parameters.Add("@p8", SqlDbType.Decimal); pDec.Precision = 18; pDec.Scale = 4; pDec.Value = 12345.6789m;
            ins.Parameters.Add("@p9", SqlDbType.Money).Value = 99.95m;
            ins.Parameters.Add("@p10", SqlDbType.UniqueIdentifier).Value = guid;
            ins.Parameters.Add("@p11", SqlDbType.Date).Value = dOnly;
            ins.Parameters.Add("@p12", SqlDbType.Time).Value = tOnly;
            ins.Parameters.Add("@p13", SqlDbType.DateTime2).Value = dt2;
            ins.Parameters.Add("@p14", SqlDbType.DateTimeOffset).Value = dto;
            ins.Parameters.Add("@p15", SqlDbType.VarChar, 50).Value = "ascii-val";
            ins.Parameters.Add("@p16", SqlDbType.NVarChar, 100).Value = "蝜?銝剜?皜祈岫";
            ins.Parameters.Add("@p17", SqlDbType.NVarChar, -1).Value = DBNull.Value;
            ins.Parameters.Add("@p18", SqlDbType.VarBinary, -1).Value = binData;
            Require(Convert.ToInt32(await ins.ExecuteScalarAsync().ConfigureAwait(false)) == 1, "Scenario 07: expected Id=1");
        }

        await using (var prep = new SqlCommand("SELECT @a + 1, LEN(@b)", conn))
        {
            prep.Parameters.Add("@a", SqlDbType.Int).Value = 41;
            prep.Parameters.Add("@b", SqlDbType.NVarChar, 50).Value = "prepared";
            await prep.PrepareAsync().ConfigureAwait(false);
            await using SqlDataReader pr = await prep.ExecuteReaderAsync().ConfigureAwait(false);
            Require(await pr.ReadAsync().ConfigureAwait(false) && pr.GetInt32(0) == 42 && pr.GetInt32(1) == 8, "Scenario 07: PrepareAsync mismatch");
        }

        await using (var sel = new SqlCommand("SELECT CBit,CTiny,CSmall,CInt,CBig,CReal,CFloat,CDec,CMoney,CGuid,CDate,CTime,CDt2,CDto,CVar,CNVar,CMax,CBin FROM dbo.ScalarTest", conn))
        await using (SqlDataReader r = await sel.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false), "Scenario 07: expected scalar row");
            Require(r.GetBoolean(0) && r.GetByte(1) == 200 && r.GetInt16(2) == -1234, "Scenario 07: int mismatch");
            Require(r.GetInt32(3) == 987654 && r.GetInt64(4) == 9_000_000_000_001L, "Scenario 07: int32/64 mismatch");
            Require(Math.Abs(r.GetFloat(5) - 1.5f) < 0.0001f && Math.Abs(r.GetDouble(6) - 3.14159265) < 1e-8, "Scenario 07: float mismatch");
            Require(r.GetDecimal(7) == 12345.6789m && r.GetDecimal(8) == 99.95m, "Scenario 07: decimal/money mismatch");
            Require(r.GetGuid(9) == guid, "Scenario 07: guid mismatch");
            Require(r.GetFieldValue<DateOnly>(10) == dOnly && r.GetFieldValue<TimeOnly>(11) == tOnly, "Scenario 07: DateOnly/TimeOnly mismatch");
            Require(r.GetDateTime(12) == dt2 && r.GetDateTimeOffset(13) == dto, "Scenario 07: DateTime2/Dto mismatch");
            Require(r.GetString(14) == "ascii-val" && r.GetString(15) == "蝜?銝剜?皜祈岫", "Scenario 07: string mismatch");
            Require(r.IsDBNull(16) && ((byte[])r.GetValue(17)).Length == 5, "Scenario 07: DBNull/varbinary mismatch");
        }

        await using (var proc = new SqlCommand("dbo.EchoAndSum", conn) { CommandType = CommandType.StoredProcedure })
        {
            proc.Parameters.AddWithValue("@A", 6);
            proc.Parameters.AddWithValue("@B", 7);
            SqlParameter outP = proc.Parameters.Add("@SumOut", SqlDbType.Int); outP.Direction = ParameterDirection.Output;
            SqlParameter retP = proc.Parameters.Add("@Ret", SqlDbType.Int); retP.Direction = ParameterDirection.ReturnValue;
            await proc.ExecuteNonQueryAsync().ConfigureAwait(false);
            Require((int)outP.Value == 13 && (int)retP.Value == 42, "Scenario 07: proc OUTPUT/ReturnValue mismatch");
        }

        log("[PASS 07] Core ADO.NET CRUD, PrepareAsync, all scalar types, Proc OUTPUT & ReturnValue", false);
    }

    private static async Task RunScenario08SqlBatchAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var batch = new SqlBatch(conn);
        var c1 = new SqlBatchCommand("SELECT @x + 10");
        c1.Parameters.Add(new SqlParameter("@x", 5));
        var c2 = new SqlBatchCommand("SELECT @y + 20");
        c2.Parameters.Add(new SqlParameter("@y", 30));
        batch.BatchCommands.Add(c1);
        batch.BatchCommands.Add(c2);

        await using SqlDataReader r = await batch.ExecuteReaderAsync().ConfigureAwait(false);
        Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 15, "Scenario 08: first batch mismatch");
        Require(await r.NextResultAsync().ConfigureAwait(false) && await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 50, "Scenario 08: second batch mismatch");
        log("[PASS 08] SqlBatch & SqlBatchCommand multi-result execution", false);
    }

    private static async Task RunScenario09LocalTransactionAsync(string cs, Action<string, bool> log)
    {
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync().ConfigureAwait(false);
        await using (var ddl = new SqlCommand("CREATE TABLE dbo.TxLog (Val INT NOT NULL);", conn))
        {
            await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await using (SqlTransaction tx = (SqlTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false))
        {
            await using var cmd = new SqlCommand("INSERT INTO dbo.TxLog VALUES (@v)", conn, tx);
            cmd.Parameters.AddWithValue("@v", 100);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            tx.Save("sp1");
            cmd.Parameters["@v"].Value = 200;
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            tx.Rollback("sp1");
            await tx.CommitAsync().ConfigureAwait(false);
        }

        await using (SqlTransaction tx2 = (SqlTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false))
        {
            await using var cmd = new SqlCommand("INSERT INTO dbo.TxLog VALUES (300)", conn, tx2);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            await tx2.RollbackAsync().ConfigureAwait(false);
        }

        await using (var chk = new SqlCommand("SELECT COUNT(*), SUM(Val) FROM dbo.TxLog", conn))
        await using (SqlDataReader r = await chk.ExecuteReaderAsync().ConfigureAwait(false))
        {
            Require(await r.ReadAsync().ConfigureAwait(false) && r.GetInt32(0) == 1 && r.GetInt32(1) == 100, "Scenario 09: transaction mismatch");
        }

        log("[PASS 09] Local SqlTransaction (CommitAsync, Savepoint, RollbackAsync)", false);
    }
}
