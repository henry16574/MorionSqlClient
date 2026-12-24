using System;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlTypes;
#if !OFFICIAL_SQLCLIENT
using Morion.SqlClient;
#endif

namespace Morion.SqlClient.Bench;

#if !OFFICIAL_SQLCLIENT
[SqlMap]
#endif
public readonly record struct OrderMetricRow(
#if !OFFICIAL_SQLCLIENT
    [property: SqlColumn(Order = 0)]
#endif
    int OrderId,
#if !OFFICIAL_SQLCLIENT
    [property: SqlColumn(Order = 1)]
#endif
    decimal TotalAmount,
#if !OFFICIAL_SQLCLIENT
    [property: SqlColumn(Order = 2)]
#endif
    bool IsPaid);

#if !OFFICIAL_SQLCLIENT
[SqlMap]
#endif
public sealed class RwCustomerRow
{
#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 0)]
#endif
    public int CustomerId { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 1)]
#endif
    public string Name { get; set; } = string.Empty;

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 2)]
#endif
    public string Region { get; set; } = string.Empty;

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 3)]
#endif
    public decimal CreditLimit { get; set; }
}

#if !OFFICIAL_SQLCLIENT
[SqlMap]
#endif
public sealed class RwOrderLineRow
{
#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 0)]
#endif
    public int OrderId { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 1)]
#endif
    public int CustomerId { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 2)]
#endif
    public decimal Amount { get; set; }

#if !OFFICIAL_SQLCLIENT
    [SqlColumn(Order = 3)]
#endif
    public int Status { get; set; }
}

internal static class RealWorldSetup
{
    internal static async Task SetupExtraTablesAsync(string expCs, string ldbCs)
    {
        await using (var conn = new SqlConnection(expCs))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            const string ddl = @"
                IF OBJECT_ID('dbo.RwTxLog', 'U') IS NULL
                    CREATE TABLE dbo.RwTxLog (
                        Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        WorkerId INT NOT NULL,
                        SeqNo INT NOT NULL,
                        Amount DECIMAL(18,2) NOT NULL,
                        Note NVARCHAR(60) NOT NULL
                    );
                IF OBJECT_ID('dbo.RwBatchTarget', 'U') IS NULL
                    CREATE TABLE dbo.RwBatchTarget (
                        Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                        BatchKey INT NOT NULL,
                        SeqNo INT NOT NULL,
                        Val INT NOT NULL
                    );
                IF OBJECT_ID('dbo.RwCustomers', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.RwCustomers (
                        CustomerId INT NOT NULL PRIMARY KEY,
                        Name NVARCHAR(50) NOT NULL,
                        Region NVARCHAR(20) NOT NULL,
                        CreditLimit DECIMAL(18,2) NOT NULL
                    );
                    DECLARE @c INT = 1;
                    WHILE @c <= 200
                    BEGIN
                        INSERT INTO dbo.RwCustomers VALUES (
                            @c,
                            N'Customer-' + RIGHT(N'0000' + CAST(@c AS NVARCHAR(10)), 4),
                            CASE (@c % 4) WHEN 0 THEN N'NORTH' WHEN 1 THEN N'SOUTH' WHEN 2 THEN N'EAST' ELSE N'WEST' END,
                            CAST(@c * 150.50 AS DECIMAL(18,2))
                        );
                        SET @c += 1;
                    END
                END
                IF OBJECT_ID('dbo.RwOrders', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.RwOrders (
                        OrderId INT NOT NULL PRIMARY KEY,
                        CustomerId INT NOT NULL,
                        Amount DECIMAL(18,2) NOT NULL,
                        Status INT NOT NULL
                    );
                    CREATE INDEX IX_RwOrders_CustomerId ON dbo.RwOrders (CustomerId);
                    DECLARE @o INT = 1;
                    WHILE @o <= 1000
                    BEGIN
                        INSERT INTO dbo.RwOrders VALUES (
                            @o,
                            ((@o - 1) % 200) + 1,
                            CAST(@o * 2.75 AS DECIMAL(18,2)),
                            (@o % 3)
                        );
                        SET @o += 1;
                    END
                END
                IF OBJECT_ID('dbo.RwMarsData', 'U') IS NULL
                BEGIN
                    CREATE TABLE dbo.RwMarsData (
                        Id INT NOT NULL PRIMARY KEY,
                        Payload NVARCHAR(400) NOT NULL
                    );
                    DECLARE @m INT = 1;
                    WHILE @m <= 100
                    BEGIN
                        INSERT INTO dbo.RwMarsData VALUES (
                            @m,
                            REPLICATE(N'M', 380) + RIGHT(N'0000' + CAST(@m AS NVARCHAR(10)), 4)
                        );
                        SET @m += 1;
                    END
                END";
            await using var cmd = new SqlCommand(ddl, conn) { CommandTimeout = 60 };
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

#if !OFFICIAL_SQLCLIENT
        string vecLdbCs = new SqlConnectionStringBuilder(ldbCs) { VectorTypeSupport = SqlVectorTypeSupport.V1 }.ConnectionString;
#else
        string vecLdbCs = ldbCs;
#endif
        await using (var lconn = new SqlConnection(vecLdbCs))
        {
            await lconn.OpenAsync().ConfigureAwait(false);
            const string aiDdl = @"
                IF OBJECT_ID('dbo.RwAi1536', 'U') IS NULL
                    CREATE TABLE dbo.RwAi1536 (
                        Id INT NOT NULL PRIMARY KEY,
                        DocJson JSON NOT NULL,
                        Emb VECTOR(1536) NOT NULL
                    );";
            await using (var ddl = new SqlCommand(aiDdl, lconn))
                await ddl.ExecuteNonQueryAsync().ConfigureAwait(false);

            await using var check = new SqlCommand("SELECT COUNT(*) FROM dbo.RwAi1536;", lconn);
            int existing = Convert.ToInt32(await check.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (existing >= 10)
            {
                return;
            }

            float[] vec = new float[1536];
            for (int i = 1; i <= 10; i++)
            {
                string json = Build2KbJson(i);
                for (int d = 0; d < vec.Length; d++)
                {
                    vec[d] = ((i * 31 + d) % 97) * 0.01f;
                }

                await using var ins = new SqlCommand("INSERT INTO dbo.RwAi1536 VALUES (@id, @j, @v);", lconn);
                ins.Parameters.AddWithValue("@id", i);
                ins.Parameters.Add("@j", SqlDbTypeExtensions.Json).Value = new SqlJson(json);
                ins.Parameters.Add("@v", SqlDbTypeExtensions.Vector).Value = new SqlVector<float>(vec);
                await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
    }

    private static string Build2KbJson(int id)
    {
        var sb = new StringBuilder(2200);
        sb.Append("{\"id\":").Append(id).Append(",\"kind\":\"rw-ai-1536\",\"tags\":[");
        for (int t = 0; t < 16; t++)
        {
            if (t > 0) sb.Append(',');
            sb.Append("\"tag-").Append(id).Append('-').Append(t).Append('"');
        }
        sb.Append("],\"items\":[");
        for (int k = 0; k < 24; k++)
        {
            if (k > 0) sb.Append(',');
            sb.Append("{\"k\":").Append(k).Append(",\"score\":").Append(id * 10 + k).Append(",\"label\":\"embedding-chunk-payload-").Append(k.ToString("D2", CultureInfo.InvariantCulture)).Append("\"}");
        }
        sb.Append("]}");
        return sb.ToString();
    }
}
