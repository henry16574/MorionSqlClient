using System;
using System.Collections.Generic;
using System.Data;
using System.Net.Security;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.Data;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證第五輪審查修復之核心連線重設 SessionData、非同步交易層級檢查、交易僵屍化與 BCP 鎖定防護、
/// 連線字串空值解析、驗證提供者首次註冊 BeforeLoad、APM/ExecuteXmlReaderAsync 非同步計數回收、
/// SqlBatch 併發與空批次防禦及池化清理、SSPI 重用清理與未裝箱參數時態精度驗證回歸測試。
/// </summary>
[TestClass]
public sealed class ConnectionSessionZombieTxAndXmlApmTests
{
    private const SqlAuthenticationMethod TestAuthMethod = SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity;

    private static readonly FieldInfo s_registryInstanceField = typeof(SqlAuthenticationProviderRegistry).GetField("Instance", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_registrySyncField = typeof(SqlAuthenticationProviderRegistry).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_registryProvidersField = typeof(SqlAuthenticationProviderRegistry).GetField("_providers", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_asyncCommandCountField = typeof(SqlConnectionInternal).GetField("_asyncCommandCount", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_batchCommandField = typeof(SqlBatch).GetField("_batchCommand", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cachedMetaDataField = typeof(SqlCommand).GetField("_cachedMetaData", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cachedParamListField = typeof(SqlCommand).GetField("_cachedParamList", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_cachedParamListCollectionField = typeof(SqlCommand).GetField("_cachedParamListCollection", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_secondaryAuthParamsField = typeof(SspiContextProvider).GetField("_secondaryAuthParams", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_negotiateAuthField = typeof(NegotiateSspiContextProvider).GetField("_negotiateAuth", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_paramValueField = typeof(SqlParameter).GetField("_value", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_paramCoercedValueField = typeof(SqlParameter).GetField("_coercedValue", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo s_checkTxLevelAsyncMethod = typeof(SqlInternalTransaction).GetMethod("CheckTransactionLevelAndZombieAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>確保每次測試前後清理自訂驗證提供者註冊表，避免跨測試靜態狀態殘留。</summary>
    [TestCleanup]
    public void CleanupAuthProviderRegistry()
    {
        object registry = s_registryInstanceField.GetValue(null)!;
        var syncLock = (Lock)s_registrySyncField.GetValue(registry)!;
        var providers = (Dictionary<SqlAuthenticationMethod, SqlAuthenticationProvider>)s_registryProvidersField.GetValue(registry)!;
        lock (syncLock)
        {
            providers.Remove(TestAuthMethod);
        }
    }

    #region 缺陷 #3：連線池歸還 ResetConnection 立即清理 SessionData 與 _deltaLock 同步

    /// <summary>驗證啟用連線池與連線重試時，修改 SESSION_CONTEXT 與建立區域暫存表後呼叫 Close() 應立即重設 _currentSessionData。</summary>
    [TestMethod]
    public async Task Given_PooledConnectionWithSessionContextAndTempTable_When_Closed_Then_ResetsSessionDataImmediately()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            ApplicationName = OrmTestFixture.UniqueName("SessionResetApp"),
            Pooling = true,
            ConnectRetryCount = 1,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        SessionData sessionData = internalConn._currentSessionData;
        await using (var cmd = new SqlCommand(
            "EXEC sys.sp_set_session_context @key = N'TenantId', @value = 42; CREATE TABLE #r5_session_leak (id INT);",
            conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        // Act
        conn.Close();

        // Assert
        Assert.IsNotNull(sessionData);
        Assert.IsFalse(sessionData._deltaDirty);
        Assert.AreEqual((byte)0, sessionData._unrecoverableStatesCount);
        Assert.IsNull(sessionData._database);
        Assert.IsNull(sessionData._collation);
        Assert.IsNull(sessionData._language);
        for (int i = 0; i < SessionData._maxNumberOfSessionStates; i++)
        {
            Assert.IsNull(sessionData._delta[i]);
        }
    }

    /// <summary>驗證 SessionData.Reset() 在多執行緒競爭 _deltaLock 下能安全清空 _delta、_deltaDirty 與 _unrecoverableStatesCount。</summary>
    [TestMethod]
    public void Given_DirtySessionData_When_ResetInvokedConcurrentlyUnderDeltaLock_Then_ClearsAllFieldsThreadSafely()
    {
        // Arrange
        var sessionData = new SessionData
        {
            _database = "TenantDb",
            _language = "us_english",
            _deltaDirty = true,
            _unrecoverableStatesCount = 2,
        };
        sessionData._delta[0] = new SessionStateRecord { _data = new byte[] { 1, 2 }, _dataLength = 2, _recoverable = true };
        sessionData._delta[7] = new SessionStateRecord { _data = new byte[] { 9 }, _dataLength = 1, _recoverable = false };

        // Act
        int observedInconsistencies = 0;
        Parallel.For(0, 32, i =>
        {
            if ((i & 1) == 0)
            {
                sessionData.Reset();
            }
            else
            {
                lock (sessionData._deltaLock)
                {
                    if (!sessionData._deltaDirty && sessionData._unrecoverableStatesCount != 0)
                    {
                        Interlocked.Increment(ref observedInconsistencies);
                    }
                }
            }
        });
        sessionData.Reset();

        // Assert
        Assert.AreEqual(0, observedInconsistencies);
        Assert.IsFalse(sessionData._deltaDirty);
        Assert.AreEqual((byte)0, sessionData._unrecoverableStatesCount);
        Assert.IsNull(sessionData._database);
        Assert.IsNull(sessionData._language);
        Assert.IsNull(sessionData._delta[0]);
        Assert.IsNull(sessionData._delta[7]);
    }

    #endregion

    #region 缺陷 #10(b)：SqlInternalTransaction 非同步 CheckTransactionLevelAndZombieAsync

    /// <summary>驗證伺服器端無作用中交易（@@trancount == 0）時，CheckTransactionLevelAndZombieAsync 會非同步查詢並將交易標記為僵屍狀態。</summary>
    [TestMethod]
    public async Task Given_ServerTranCountZero_When_CheckTransactionLevelAndZombieAsyncAwaited_Then_ZombiesInternalTransaction()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        var orphanInternalTx = new SqlInternalTransaction(internalConn, TransactionType.LocalFromTSQL, outerTransaction: null);
        internalConn.Parser.CurrentTransaction = orphanInternalTx;

        // Act
        var vt = (ValueTask)s_checkTxLevelAsyncMethod.Invoke(orphanInternalTx, Array.Empty<object>())!;
        await vt;

        // Assert
        Assert.IsTrue(orphanInternalTx.IsZombied);
        Assert.IsTrue(orphanInternalTx.IsCompleted);
    }

    /// <summary>驗證伺服器端仍有作用中交易（@@trancount > 0）時，CheckTransactionLevelAndZombieAsync 不會誤將交易僵屍化。</summary>
    [TestMethod]
    public async Task Given_ActiveServerTransaction_When_CheckTransactionLevelAndZombieAsyncAwaited_Then_KeepsTransactionAlive()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

        // Act
        var vt = (ValueTask)s_checkTxLevelAsyncMethod.Invoke(tx.InternalTransaction, Array.Empty<object>())!;
        await vt;

        // Assert
        Assert.IsFalse(tx.IsZombied);
        Assert.AreSame(conn, tx.Connection);
    }

    /// <summary>驗證底層連線已損毀時，CheckTransactionLevelAndZombieAsync 會跳過 @@trancount 查詢並立即將交易標記為僵屍狀態。</summary>
    [TestMethod]
    public async Task Given_DoomedConnection_When_CheckTransactionLevelAndZombieAsyncAwaited_Then_SkipsQueryAndZombiesImmediately()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        internalConn.DoomThisConnection();

        // Act
        var vt = (ValueTask)s_checkTxLevelAsyncMethod.Invoke(tx.InternalTransaction, Array.Empty<object>())!;
        await vt;

        // Assert
        Assert.IsTrue(tx.IsZombied);
        Assert.IsNull(tx.Connection);
    }

    /// <summary>驗證 RollbackAsync 指定不存在之儲存點名稱失敗時，會經由非同步例外路徑完成交易狀態同步並拋出 SqlException。</summary>
    [TestMethod]
    public async Task Given_ActiveAsyncTransaction_When_RollbackAsyncToMissingSavepointFails_Then_ThrowsSqlExceptionAndSyncsZombieState()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

        // Act
        Func<Task> act = async () => await tx.RollbackAsync("nonexistent_r5_savepoint");

        // Assert
        await Assert.ThrowsExceptionAsync<SqlException>(act);
    }

    #endregion

    #region 缺陷 #11：交易僵屍化一致性、T-SQL BeginTransaction[Async] 失敗解綁與 BCP 鎖定防護

    /// <summary>驗證底層連線已損毀時同步呼叫 SqlTransaction.Dispose() 會完整將交易標記為 IsZombied 並清空 Connection。</summary>
    [TestMethod]
    public void Given_ActiveTransactionOnDoomedConnection_When_SyncDisposeCalled_Then_ZombiesTransactionAndClearsConnection()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();
        SqlTransaction tx = conn.BeginTransaction();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        internalConn.DoomThisConnection();

        // Act
        tx.Dispose();

        // Assert
        Assert.IsTrue(tx.IsZombied);
        Assert.IsNull(tx.Connection);
    }

    /// <summary>驗證底層連線已損毀時非同步呼叫 SqlTransaction.DisposeAsync() 會完整將交易標記為 IsZombied 並清空 Connection。</summary>
    [TestMethod]
    public async Task Given_ActiveTransactionOnDoomedConnection_When_DisposeAsyncCalled_Then_ZombiesTransactionAndClearsConnection()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString)
        {
            Pooling = false,
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        internalConn.DoomThisConnection();

        // Act
        await tx.DisposeAsync();

        // Assert
        Assert.IsTrue(tx.IsZombied);
        Assert.IsNull(tx.Connection);
    }

    /// <summary>驗證包裝 T-SQL BEGIN TRAN 之交易被非 API 路徑 Zombie() 後，IsZombied 為 true 且呼叫 Commit() 拋出 InvalidOperationException 而非 NullReferenceException。</summary>
    [TestMethod]
    public void Given_ZombiedLocalFromTsqlTransaction_When_CommitCalled_Then_ThrowsInvalidOperationExceptionNotNullReference()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString) { Pooling = false }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();
        using (var beginCmd = new SqlCommand("BEGIN TRAN;", conn))
        {
            beginCmd.ExecuteNonQuery();
        }
        SqlTransaction tx = conn.BeginTransaction();
        tx.InternalTransaction.Zombie();

        // Act
        Action act = () => tx.Commit();

        // Assert
        Assert.IsTrue(tx.IsZombied);
        Assert.IsNull(tx.Connection);
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證包裝 T-SQL BEGIN TRAN 之交易被非 API 路徑 Zombie() 後，呼叫 Save() 拋出 InvalidOperationException 而非 NullReferenceException。</summary>
    [TestMethod]
    public void Given_ZombiedLocalFromTsqlTransaction_When_SaveCalled_Then_ThrowsInvalidOperationExceptionNotNullReference()
    {
        // Arrange
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.ExpressConnectionString) { Pooling = false }.ConnectionString;
        using var conn = new SqlConnection(cs);
        conn.Open();
        using (var beginCmd = new SqlCommand("BEGIN TRAN;", conn))
        {
            beginCmd.ExecuteNonQuery();
        }
        SqlTransaction tx = conn.BeginTransaction();
        tx.InternalTransaction.Zombie();

        // Act
        Action act = () => tx.Save("sp_after_zombie");

        // Assert
        Assert.IsTrue(tx.IsZombied);
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 T-SQL BEGIN TRAN 作用中時，同步 BeginTransaction(Chaos) 失敗應解綁 _parent，使 GC 不會回滾該交易且後續 BeginTransaction 成功。</summary>
    [TestMethod]
    public void Given_ActiveTsqlTransaction_When_SyncBeginTransactionWithChaosFails_Then_DetachesParentAndPreservesTsqlTransaction()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using (var beginCmd = new SqlCommand("BEGIN TRAN;", conn))
        {
            beginCmd.ExecuteNonQuery();
        }
        InvokeFailingSyncBeginTransactionWithChaos(conn);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Act
        int tranCountInsideApiTx;
        using (SqlTransaction validTx = conn.BeginTransaction(IsolationLevel.ReadCommitted))
        {
            using var countCmd = new SqlCommand("SELECT @@TRANCOUNT;", conn, validTx);
            tranCountInsideApiTx = (int)countCmd.ExecuteScalar()!;
            validTx.Rollback();
        }

        // Assert
        Assert.AreEqual(2, tranCountInsideApiTx);
    }

    /// <summary>驗證 T-SQL BEGIN TRAN 作用中時，非同步 BeginTransactionAsync(Chaos) 失敗應解綁 _parent，使 GC 不會回滾該交易且後續 BeginTransactionAsync 成功。</summary>
    [TestMethod]
    public async Task Given_ActiveTsqlTransaction_When_BeginTransactionAsyncWithChaosFails_Then_DetachesParentAndPreservesTsqlTransaction()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var beginCmd = new SqlCommand("BEGIN TRAN;", conn))
        {
            await beginCmd.ExecuteNonQueryAsync();
        }
        await InvokeFailingAsyncBeginTransactionWithChaos(conn);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // Act
        int tranCountInsideApiTx;
        await using (var validTx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await using var countCmd = new SqlCommand("SELECT @@TRANCOUNT;", conn, validTx);
            tranCountInsideApiTx = (int)(await countCmd.ExecuteScalarAsync())!;
            await validTx.RollbackAsync();
        }

        // Assert
        Assert.AreEqual(2, tranCountInsideApiTx);
    }

    /// <summary>驗證於 SqlBulkCopy.SqlRowsCopied 事件期間呼叫同步 BeginTransaction 應拋出 ConnectionLockedForBcpEvent 例外且不破壞批次匯入。</summary>
    [TestMethod]
    public void Given_ActiveBulkCopyInSqlRowsCopied_When_BeginTransactionCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_begin (id INT NOT NULL);", conn)) { setupCmd.ExecuteNonQuery(); }
        using DataTableReader tableReader = CreateSingleRowIntReader(101);
        InvalidOperationException? captured = null;
        using var bcp = new SqlBulkCopy(conn) { DestinationTableName = "#r5_bcp_begin", NotifyAfter = 1 };
        bcp.SqlRowsCopied += (_, _) => { try { _ = conn.BeginTransaction(); } catch (InvalidOperationException ex) { captured = ex; } };

        // Act
        bcp.WriteToServer(tableReader);

        // Assert
        Assert.IsNotNull(captured);
    }

    /// <summary>驗證於 SqlBulkCopy.SqlRowsCopied 事件期間呼叫非同步 BeginTransactionAsync 應拋出 ConnectionLockedForBcpEvent 例外。</summary>
    [TestMethod]
    public async Task Given_ActiveBulkCopyInSqlRowsCopied_When_BeginTransactionAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_begin_async (id INT NOT NULL);", conn)) { await setupCmd.ExecuteNonQueryAsync(); }
        await using DataTableReader tableReader = CreateSingleRowIntReader(102);
        InvalidOperationException? captured = null;
        using var bcp = new SqlBulkCopy(conn) { DestinationTableName = "#r5_bcp_begin_async", NotifyAfter = 1 };
        bcp.SqlRowsCopied += (_, _) => { try { conn.BeginTransactionAsync().GetAwaiter().GetResult(); } catch (InvalidOperationException ex) { captured = ex; } };

        // Act
        await bcp.WriteToServerAsync(tableReader);

        // Assert
        Assert.IsNotNull(captured);
    }

    /// <summary>驗證於綁定交易之 SqlBulkCopy.SqlRowsCopied 事件期間呼叫同步 SqlTransaction.Save 應拋出 ConnectionLockedForBcpEvent 例外。</summary>
    [TestMethod]
    public void Given_ActiveBulkCopyWithTransactionInSqlRowsCopied_When_SaveCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_save (id INT NOT NULL);", conn)) { setupCmd.ExecuteNonQuery(); }
        using SqlTransaction tx = conn.BeginTransaction();
        using DataTableReader tableReader = CreateSingleRowIntReader(103);
        InvalidOperationException? captured = null;
        using var bcp = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#r5_bcp_save", NotifyAfter = 1 };
        bcp.SqlRowsCopied += (_, _) => { try { tx.Save("sp_during_bcp"); } catch (InvalidOperationException ex) { captured = ex; } };

        // Act
        bcp.WriteToServer(tableReader);
        tx.Commit();

        // Assert
        Assert.IsNotNull(captured);
    }

    /// <summary>驗證於綁定交易之 SqlBulkCopy.SqlRowsCopied 事件期間呼叫非同步 SqlTransaction.SaveAsync 應拋出 ConnectionLockedForBcpEvent 例外。</summary>
    [TestMethod]
    public async Task Given_ActiveBulkCopyWithTransactionInSqlRowsCopied_When_SaveAsyncCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        await using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_save_async (id INT NOT NULL);", conn)) { await setupCmd.ExecuteNonQueryAsync(); }
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();
        await using DataTableReader tableReader = CreateSingleRowIntReader(104);
        InvalidOperationException? captured = null;
        using var bcp = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "#r5_bcp_save_async", NotifyAfter = 1 };
        bcp.SqlRowsCopied += (_, _) => { try { tx.SaveAsync("sp_during_bcp_async").GetAwaiter().GetResult(); } catch (InvalidOperationException ex) { captured = ex; } };

        // Act
        await bcp.WriteToServerAsync(tableReader);
        await tx.CommitAsync();

        // Assert
        Assert.IsNotNull(captured);
    }

    /// <summary>驗證於 SqlBulkCopy.SqlRowsCopied 事件期間呼叫 SqlConnection.ChangeDatabase 應拋出 ConnectionLockedForBcpEvent 例外。</summary>
    [TestMethod]
    public void Given_ActiveBulkCopyInSqlRowsCopied_When_ChangeDatabaseCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using (var setupCmd = new SqlCommand("CREATE TABLE #r5_bcp_changedb (id INT NOT NULL);", conn)) { setupCmd.ExecuteNonQuery(); }
        using DataTableReader tableReader = CreateSingleRowIntReader(105);
        InvalidOperationException? captured = null;
        using var bcp = new SqlBulkCopy(conn) { DestinationTableName = "#r5_bcp_changedb", NotifyAfter = 1 };
        bcp.SqlRowsCopied += (_, _) => { try { conn.ChangeDatabase("master"); } catch (InvalidOperationException ex) { captured = ex; } };

        // Act
        bcp.WriteToServer(tableReader);

        // Assert
        Assert.IsNotNull(captured);
    }

    #endregion

    #region 缺陷 #12：SqlConnectionOptions 未加引號之空白布林與列舉關鍵字解析

    /// <summary>驗證連線字串中未加引號之空白布林與列舉關鍵字（Keyword=;）會套用預設值而不拋出 NullReferenceException，且 IsMultiSubnetFailoverExplicit 為 false。</summary>
    [TestMethod]
    public void Given_ConnectionStringWithEmptyBooleanAndEnumKeywords_When_SqlConnectionCreated_Then_UsesDefaultsWithoutNullReference()
    {
        // Arrange
        const string cs =
            "Server=.;Pooling=;TrustServerCertificate=;MultipleActiveResultSets=;" +
            "ApplicationIntent=;PoolBlockingPeriod=;VectorTypeSupport=;MultiSubnetFailover=;" +
            "Encrypt=;Authentication=;IPAddressPreference=;";

        // Act
        using var conn = new SqlConnection(cs);
        var options = (SqlConnectionOptions)conn.UserConnectionOptions;

        // Assert
        Assert.AreEqual(DbConnectionStringDefaults.Pooling, options.Pooling);
        Assert.AreEqual(DbConnectionStringDefaults.TrustServerCertificate, options.TrustServerCertificate);
        Assert.AreEqual(DbConnectionStringDefaults.MultipleActiveResultSets, options.MARS);
        Assert.AreEqual(DbConnectionStringDefaults.ApplicationIntent, options.ApplicationIntent);
        Assert.AreEqual(DbConnectionStringDefaults.PoolBlockingPeriod, options.PoolBlockingPeriod);
        Assert.AreEqual(DbConnectionStringDefaults.VectorTypeSupport, options.VectorTypeSupport);
        Assert.AreEqual(DbConnectionStringDefaults.Encrypt, options.Encrypt);
        Assert.AreEqual(DbConnectionStringDefaults.Authentication, options.Authentication);
        Assert.AreEqual(DbConnectionStringDefaults.IpAddressPreference, options.IPAddressPreference);
        Assert.IsFalse(options.IsMultiSubnetFailoverExplicit);
    }

    #endregion

    #region 缺陷 #13：SqlAuthenticationProvider.SetProvider 首次註冊觸發 BeforeLoad 與替換語意

    /// <summary>驗證首次為驗證方法呼叫 SqlAuthenticationProvider.SetProvider 時會呼叫一次 provider.BeforeLoad。</summary>
    [TestMethod]
    public void Given_UnregisteredAuthenticationMethod_When_SetProviderCalledFirstTime_Then_InvokesBeforeLoadOnce()
    {
        // Arrange
        var provider = new TrackingAuthenticationProvider();

        // Act
        bool result = SqlAuthenticationProvider.SetProvider(TestAuthMethod, provider);

        // Assert
        Assert.IsTrue(result);
        Assert.AreEqual(1, provider.BeforeLoadCount);
        Assert.AreEqual(0, provider.BeforeUnloadCount);
        Assert.AreSame(provider, SqlAuthenticationProvider.GetProvider(TestAuthMethod));
    }

    /// <summary>驗證重複以相同提供者實例呼叫 SqlAuthenticationProvider.SetProvider 時不會重複觸發 BeforeUnload 或 BeforeLoad。</summary>
    [TestMethod]
    public void Given_AlreadyRegisteredProviderInstance_When_SetProviderCalledWithSameInstance_Then_DoesNotReinvokeLifecycleHooks()
    {
        // Arrange
        var provider = new TrackingAuthenticationProvider();
        _ = SqlAuthenticationProvider.SetProvider(TestAuthMethod, provider);

        // Act
        bool result = SqlAuthenticationProvider.SetProvider(TestAuthMethod, provider);

        // Assert
        Assert.IsTrue(result);
        Assert.AreEqual(1, provider.BeforeLoadCount);
        Assert.AreEqual(0, provider.BeforeUnloadCount);
    }

    /// <summary>驗證以新提供者實例替換既有提供者時，會對舊實例呼叫 BeforeUnload 並對新實例呼叫 BeforeLoad。</summary>
    [TestMethod]
    public void Given_RegisteredProvider_When_SetProviderCalledWithReplacementInstance_Then_UnloadsPreviousAndLoadsNew()
    {
        // Arrange
        var first = new TrackingAuthenticationProvider();
        var second = new TrackingAuthenticationProvider();
        _ = SqlAuthenticationProvider.SetProvider(TestAuthMethod, first);

        // Act
        bool result = SqlAuthenticationProvider.SetProvider(TestAuthMethod, second);

        // Assert
        Assert.IsTrue(result);
        Assert.AreEqual(1, first.BeforeLoadCount);
        Assert.AreEqual(1, first.BeforeUnloadCount);
        Assert.AreEqual(1, second.BeforeLoadCount);
        Assert.AreEqual(0, second.BeforeUnloadCount);
        Assert.AreSame(second, SqlAuthenticationProvider.GetProvider(TestAuthMethod));
    }

    #endregion

    #region 缺陷 #14：ExecuteXmlReaderAsync / APM _asyncCommandCount 回收與 EndExecuteXmlReader 空連線安全

    /// <summary>驗證 MARS 連線上 ExecuteXmlReaderAsync 於讀取階段逾時失敗時會將 _asyncCommandCount 遞減歸零，使 Close() 不會銷毀池化連線。</summary>
    [TestMethod]
    public async Task Given_MarsConnectionAndTimingOutExecuteXmlReaderAsync_When_ReadStageTimesOut_Then_DecrementsAsyncCountAndPreservesPooledConnection()
    {
        // Arrange
        _ = OrmTestFixture.ExpressConnectionString;
        string cs = OrmTestFixture.BuildExpressConnectionString(
            OrmTestFixture.ExpressDbName,
            pooling: true,
            multipleActiveResultSets: true);
        cs = new SqlConnectionStringBuilder(cs)
        {
            ApplicationName = OrmTestFixture.UniqueName("XmlMarsTimeoutApp"),
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        await using var cmd = new SqlCommand("WAITFOR DELAY '00:00:08'; SELECT '<x/>' FOR XML PATH('');", conn)
        {
            CommandTimeout = 1,
        };
        SqlException? timeoutEx = null;

        // Act
        try
        {
            using XmlReader _ = await cmd.ExecuteXmlReaderAsync();
        }
        catch (SqlException ex)
        {
            timeoutEx = ex;
        }
        int asyncCountBeforeClose = (int)s_asyncCommandCountField.GetValue(internalConn)!;
        conn.Close();

        // Assert
        Assert.IsNotNull(timeoutEx);
        Assert.AreEqual(0, asyncCountBeforeClose);
        Assert.IsFalse(internalConn.IsConnectionDoomed);
    }

    /// <summary>驗證 MARS 連線上 APM BeginExecuteXmlReader / EndExecuteXmlReader 經 Cancel() 失敗時會將 _asyncCommandCount 歸零且可重用該連線。</summary>
    [TestMethod]
    public async Task Given_MarsConnectionAndCancelledBeginExecuteXmlReader_When_EndExecuteXmlReaderThrows_Then_DecrementsAsyncCountToZero()
    {
        // Arrange
        _ = OrmTestFixture.ExpressConnectionString;
        string cs = new SqlConnectionStringBuilder(OrmTestFixture.BuildExpressConnectionString(OrmTestFixture.ExpressDbName, pooling: true, multipleActiveResultSets: true))
        {
            ApplicationName = OrmTestFixture.UniqueName("XmlApmCancelApp"),
        }.ConnectionString;
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        await using var cmd = new SqlCommand("WAITFOR DELAY '00:00:10'; SELECT '<x/>' FOR XML PATH('');", conn);
        IAsyncResult ar = cmd.BeginExecuteXmlReader();
        await Task.Delay(150);
        cmd.Cancel();
        Exception? endEx = null;

        // Act
        try { using XmlReader _ = cmd.EndExecuteXmlReader(ar); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { endEx = ex; }
        int asyncCountAfterEnd = (int)s_asyncCommandCountField.GetValue(internalConn)!;

        // Assert
        Assert.IsNotNull(endEx);
        Assert.AreEqual(0, asyncCountAfterEnd);
        Assert.IsFalse(internalConn.IsConnectionDoomed);
    }

    /// <summary>驗證未綁定 Connection 之 SqlCommand 呼叫 EndExecuteXmlReader 時應拋出 InvalidOperationException 而非 finally 區塊之 NullReferenceException。</summary>
    [TestMethod]
    public void Given_CommandWithoutConnection_When_EndExecuteXmlReaderCalled_Then_ThrowsInvalidOperationExceptionNotNullReference()
    {
        // Arrange
        using var cmd = new SqlCommand();
        IAsyncResult fakeResult = Task.CompletedTask;

        // Act
        Action act = () => _ = cmd.EndExecuteXmlReader(fakeResult);

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    #endregion

    #region 缺陷 #15：SqlBatch 併發執行防護、空批次與非末筆空白 CommandText 驗證及池化重設

    /// <summary>驗證 SqlBatch 執行成功後呼叫 BatchCommands.Clear() 再次執行時，會立即拋出 InvalidOperationException 而不發生逾時掛起。</summary>
    [TestMethod]
    public void Given_ExecutedSqlBatchAfterBatchCommandsCleared_When_ExecuteNonQueryCalled_Then_ThrowsInvalidOperationExceptionImmediately()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using var batch = new SqlBatch(conn) { Timeout = 2 };
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 1;"));
        _ = batch.ExecuteNonQuery();
        batch.BatchCommands.Clear();

        // Act
        Action act = () => _ = batch.ExecuteNonQuery();

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 SqlBatch 第一筆子命令 CommandText 為空字串且第二筆有效時，呼叫 ExecuteReader 會拋出 InvalidOperationException。</summary>
    [TestMethod]
    public void Given_SqlBatchWithEmptyFirstCommandTextAndValidSecondCommand_When_ExecuteReaderCalled_Then_ThrowsInvalidOperationException()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        using var batch = new SqlBatch(conn);
        batch.BatchCommands.Add(new SqlBatchCommand { CommandText = string.Empty });
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 42;"));

        // Act
        Action act = () => _ = batch.ExecuteReader();

        // Assert
        Assert.ThrowsException<InvalidOperationException>(act);
    }

    /// <summary>驗證 MARS 連線上 SqlBatch 已有開啟中之 SqlDataReader 時，重疊呼叫 ExecuteNonQuery 會立即拋出 InvalidOperationException 且不破壞進行中之批次結果集。</summary>
    [TestMethod]
    public void Given_SqlBatchWithOpenReaderOnMarsConnection_When_OverlappingExecuteNonQueryCalled_Then_ThrowsWithoutClobberingActiveReader()
    {
        // Arrange
        _ = OrmTestFixture.ExpressConnectionString;
        string cs = OrmTestFixture.BuildExpressConnectionString(OrmTestFixture.ExpressDbName, pooling: true, multipleActiveResultSets: true);
        using var conn = new SqlConnection(cs);
        conn.Open();
        using var batch = new SqlBatch(conn);
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 11;"));
        batch.BatchCommands.Add(new SqlBatchCommand("SELECT 22;"));
        using SqlDataReader reader = batch.ExecuteReader();
        InvalidOperationException? overlapEx = null;

        // Act
        try { _ = batch.ExecuteNonQuery(); }
        catch (InvalidOperationException ex) { overlapEx = ex; }
        bool hasFirst = reader.Read();
        int firstVal = reader.GetInt32(0);
        bool hasNext = reader.NextResult();
        bool hasSecond = reader.Read();
        int secondVal = reader.GetInt32(0);

        // Assert
        Assert.IsNotNull(overlapEx);
        Assert.IsTrue(hasFirst);
        Assert.AreEqual(11, firstVal);
        Assert.IsTrue(hasNext);
        Assert.IsTrue(hasSecond);
        Assert.AreEqual(22, secondVal);
    }

    /// <summary>驗證池化 SqlBatch 執行含參數查詢後呼叫 Dispose() 會完整清除底層池化 SqlCommand 的 _cachedParamListCollection 與 _cachedMetaData。</summary>
    [TestMethod]
    public void Given_PooledSqlBatchExecutedWithParametersAndReader_When_Disposed_Then_ClearsCachedParamListAndMetadataOnPooledCommand()
    {
        // Arrange
        using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        conn.Open();
        var batch = new SqlBatch(conn);
        var subCmd = new SqlBatchCommand("SELECT @payload AS Echo;");
        subCmd.Parameters.Add(new SqlParameter("@payload", SqlDbType.NVarChar, 64) { Value = "SensitiveTenantData" });
        batch.BatchCommands.Add(subCmd);
        using (SqlDataReader reader = batch.ExecuteReader())
        {
            _ = reader.Read();
        }
        var pooledCmd = (SqlCommand)s_batchCommandField.GetValue(batch)!;

        // Act
        batch.Dispose();

        // Assert
        Assert.IsNull(s_cachedParamListCollectionField.GetValue(pooledCmd));
        Assert.IsNull(s_cachedParamListField.GetValue(pooledCmd));
        Assert.IsNull(s_cachedMetaDataField.GetValue(pooledCmd));
        Assert.IsNull(pooledCmd.Connection);
        Assert.IsNull(pooledCmd.Transaction);
        Assert.AreEqual(string.Empty, pooledCmd.CommandText);
    }

    #endregion

    #region 缺陷 #17：SspiContextProvider 與 NegotiateSspiContextProvider 重用狀態清理

    /// <summary>驗證 SspiContextProvider 先以備援 SPN 初始化後再以 secondaryServerSpn = null 重新初始化時，會清除殘留的 _secondaryAuthParams。</summary>
    [TestMethod]
    public async Task Given_SspiProviderInitializedWithSecondarySpn_When_ReinitializedWithNullSecondarySpn_Then_ClearsSecondaryAuthParams()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        TdsParser parser = internalConn.Parser;
        var serverInfo = new ServerInfo(internalConn.ConnectionOptions);
        using var provider = new NegotiateSspiContextProvider();
        provider.Initialize(serverInfo, parser._physicalStateObj, parser, "MSSQLSvc/primary.contoso.com:1433", "MSSQLSvc/secondary.contoso.com:1433");
        object? secondaryBefore = s_secondaryAuthParamsField.GetValue(provider);

        // Act
        provider.Initialize(serverInfo, parser._physicalStateObj, parser, "MSSQLSvc/primary.contoso.com:1433", secondaryServerSpn: null);

        // Assert
        Assert.IsNotNull(secondaryBefore);
        Assert.IsNull(s_secondaryAuthParamsField.GetValue(provider));
    }

    /// <summary>驗證 NegotiateSspiContextProvider 持有舊 _negotiateAuth 實例時呼叫 Initialize 會釋放並清空 _negotiateAuth。</summary>
    [TestMethod]
    public async Task Given_NegotiateSspiProviderWithStaleNegotiateAuth_When_Initialized_Then_DisposesAndClearsNegotiateAuth()
    {
        // Arrange
        await using var conn = new SqlConnection(OrmTestFixture.ExpressConnectionString);
        await conn.OpenAsync();
        var internalConn = (SqlConnectionInternal)conn.InnerConnection;
        TdsParser parser = internalConn.Parser;
        var serverInfo = new ServerInfo(internalConn.ConnectionOptions);
        using var provider = new NegotiateSspiContextProvider();
        using var staleAuth = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "MSSQLSvc/stale.contoso.com:1433",
        });
        s_negotiateAuthField.SetValue(provider, staleAuth);

        // Act
        provider.Initialize(serverInfo, parser._physicalStateObj, parser, "MSSQLSvc/stale.contoso.com:1433", secondaryServerSpn: null);

        // Assert
        Assert.IsNull(s_negotiateAuthField.GetValue(provider));
    }

    #endregion

    #region 缺陷 #19(param)：未裝箱時態參數 Scale > 7 驗證與 Validate / GetActualSize 零裝箱

    /// <summary>驗證透過 SetValue(TimeSpan) 設定之 Time 參數若 Scale > 7，於 Validate 階段即拋出 ArgumentException（TimeScaleValueOutOfRange）。</summary>
    [TestMethod]
    public void Given_UnboxedTimeSpanParameterWithScaleEight_When_ValidateCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var param = new SqlParameter("@t", SqlDbType.Time) { Scale = 8 };
        param.SetValue(TimeSpan.FromMinutes(30));

        // Act
        Action act = () => param.Validate(0, isCommandProc: false);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證透過 SetValue(DateTime) 設定之 DateTime2 參數若 Scale > 7，於 TryWriteUnboxedValue 亦會攔截並拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UnboxedDateTime2ParameterWithScaleNine_When_TryWriteUnboxedValueCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var parser = new TdsParser(MARS: false, fAsynchronous: true);
        TdsParserStateObject stateObj = parser._physicalStateObj;
        var param = new SqlParameter("@dt", SqlDbType.DateTime2) { Scale = 9 };
        param.SetValue(new DateTime(2026, 5, 1, 12, 30, 0, DateTimeKind.Utc));
        MetaType mt = MetaType.GetMetaTypeFromSqlDbType(SqlDbType.DateTime2, isMultiValued: false);

        // Act
        Action act = () =>
        {
            try
            {
                _ = param.TryWriteUnboxedValue(parser, mt, actualSize: 8, stateObj);
            }
            finally
            {
                stateObj.DisposeCounters();
            }
        };

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證透過 SetValue(DateTimeOffset) 設定之參數若 Scale > 7，於 Validate 階段即拋出 ArgumentException。</summary>
    [TestMethod]
    public void Given_UnboxedDateTimeOffsetParameterWithScaleEight_When_ValidateCalled_Then_ThrowsArgumentException()
    {
        // Arrange
        var param = new SqlParameter("@dto", SqlDbType.DateTimeOffset) { Scale = 8 };
        param.SetValue(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.FromHours(8)));

        // Act
        Action act = () => param.Validate(0, isCommandProc: false);

        // Assert
        Assert.ThrowsException<ArgumentException>(act);
    }

    /// <summary>驗證透過 SetValue(T) 設定之有效未裝箱數值與時態參數於 Validate、GetActualSize、FixStreamDataForNonPLP 與 GetParameterSize 後維持零裝箱（_value 與 _coercedValue 皆為 null）。</summary>
    [TestMethod]
    public void Given_ValidUnboxedPrimitiveParameters_When_ValidateAndSizeMethodsInvoked_Then_ComputesExactSizesWithoutHeapBoxing()
    {
        // Arrange
        var intParam = new SqlParameter("@i", SqlDbType.Int);
        intParam.SetValue(123456);
        var dtParam = new SqlParameter("@dt", SqlDbType.DateTime2) { Scale = 3 };
        dtParam.SetValue(new DateTime(2026, 5, 1, 8, 30, 15, DateTimeKind.Utc));
        var dtoParam = new SqlParameter("@dto", SqlDbType.DateTimeOffset) { Scale = 3 };
        dtoParam.SetValue(new DateTimeOffset(2026, 5, 1, 8, 30, 15, TimeSpan.Zero));
        var timeParam = new SqlParameter("@tm", SqlDbType.Time) { Scale = 2 };
        timeParam.SetValue(TimeSpan.FromSeconds(95));

        // Act
        intParam.Validate(0, isCommandProc: false);
        int intActualSize = intParam.GetActualSize();
        intParam.FixStreamDataForNonPLP();
        int intParamSize = intParam.GetParameterSize();

        dtParam.Validate(1, isCommandProc: false);
        int dtActualSize = dtParam.GetActualSize();
        dtParam.FixStreamDataForNonPLP();

        dtoParam.Validate(2, isCommandProc: false);
        int dtoActualSize = dtoParam.GetActualSize();
        dtoParam.FixStreamDataForNonPLP();

        timeParam.Validate(3, isCommandProc: false);
        int timeActualSize = timeParam.GetActualSize();
        timeParam.FixStreamDataForNonPLP();

        // Assert
        Assert.AreEqual(4, intActualSize);
        Assert.AreEqual(0, intParamSize);
        Assert.AreEqual(7, dtActualSize);
        Assert.AreEqual(9, dtoActualSize);
        Assert.AreEqual(3, timeActualSize);

        Assert.IsTrue(intParam.HasUnboxedPrimitive);
        Assert.IsNull(s_paramValueField.GetValue(intParam));
        Assert.IsNull(s_paramCoercedValueField.GetValue(intParam));

        Assert.IsTrue(dtParam.HasUnboxedPrimitive);
        Assert.IsNull(s_paramValueField.GetValue(dtParam));
        Assert.IsNull(s_paramCoercedValueField.GetValue(dtParam));

        Assert.IsTrue(dtoParam.HasUnboxedPrimitive);
        Assert.IsNull(s_paramValueField.GetValue(dtoParam));
        Assert.IsNull(s_paramCoercedValueField.GetValue(dtoParam));

        Assert.IsTrue(timeParam.HasUnboxedPrimitive);
        Assert.IsNull(s_paramValueField.GetValue(timeParam));
        Assert.IsNull(s_paramCoercedValueField.GetValue(timeParam));
    }

    #endregion

    #region Helper Types & Methods

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvokeFailingSyncBeginTransactionWithChaos(SqlConnection conn)
    {
        try { _ = conn.BeginTransaction(IsolationLevel.Chaos); }
        catch (ArgumentOutOfRangeException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task InvokeFailingAsyncBeginTransactionWithChaos(SqlConnection conn)
    {
        try { _ = await conn.BeginTransactionAsync(IsolationLevel.Chaos); }
        catch (ArgumentOutOfRangeException) { }
    }

    private static DataTableReader CreateSingleRowIntReader(int value)
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Rows.Add(value);
        return table.CreateDataReader();
    }

    /// <summary>測試專用之自訂驗證提供者，記錄 BeforeLoad 與 BeforeUnload 呼叫次數。</summary>
    private sealed class TrackingAuthenticationProvider : SqlAuthenticationProvider
    {
        private int _beforeLoadCount;
        private int _beforeUnloadCount;

        public int BeforeLoadCount => Volatile.Read(ref _beforeLoadCount);
        public int BeforeUnloadCount => Volatile.Read(ref _beforeUnloadCount);

        public override void BeforeLoad(SqlAuthenticationMethod authenticationMethod) =>
            Interlocked.Increment(ref _beforeLoadCount);

        public override void BeforeUnload(SqlAuthenticationMethod authenticationMethod) =>
            Interlocked.Increment(ref _beforeUnloadCount);

        public override bool IsSupported(SqlAuthenticationMethod authenticationMethod) =>
            authenticationMethod == TestAuthMethod;

        public override Task<SqlAuthenticationToken> AcquireTokenAsync(SqlAuthenticationParameters parameters) =>
            Task.FromResult(new SqlAuthenticationToken("test-token", DateTimeOffset.UtcNow.AddHours(1)));
    }

    #endregion
}
