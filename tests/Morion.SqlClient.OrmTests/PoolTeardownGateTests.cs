// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.ConnectionPool;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 <see cref="WaitHandleDbConnectionPool"/>、<see cref="PoolPruningGuard"/> 與
/// <see cref="BlockingPeriodErrorState"/> 之引用計數安全卸載閘門、記憶體排序、
/// 並行競態與熱路徑零配置契約（完全離線，無需 SQL Server）。
/// </summary>
[TestClass]
public sealed class PoolTeardownGateTests
{
    private const string TestConnectionString = "Server=.;Integrated Security=false;User ID=u;Password=p;";

    private static readonly FieldInfo s_pruningGuardField =
        typeof(WaitHandleDbConnectionPool).GetField("_pruningGuard", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_guardStateField =
        typeof(PoolPruningGuard).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_pendingOpensField =
        typeof(WaitHandleDbConnectionPool).GetField("_pendingOpens", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_cleanupTimerField =
        typeof(WaitHandleDbConnectionPool).GetField("_cleanupTimer", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo s_kernelPoolWaitersField =
        typeof(WaitHandleDbConnectionPool).GetField("_kernelPoolWaiters", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo s_queuePoolCreateRequestMethod =
        typeof(WaitHandleDbConnectionPool).GetMethod("QueuePoolCreateRequest", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo s_terminateStasisMethod =
        typeof(DbConnectionInternal).GetMethod("TerminateStasis", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo s_destroyObjectMethod =
        typeof(WaitHandleDbConnectionPool).GetMethod("DestroyObject", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>
    /// 測試閒置連線池在尚未呼叫 Startup 前執行 Shutdown（模擬樂觀建立後遭淘汰之連線池），應同步釋放全部資源。
    /// </summary>
    [TestMethod]
    public void Given_IdlePoolBeforeStartup_When_ShutdownCalled_Then_ResourcesDisposedSynchronously()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 4);

        // Act
        pool.Shutdown();

        // Assert
        Assert.IsFalse(pool.IsRunning);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試存在活躍 PoolPruningGuard.Lease 時執行 Shutdown，應延後釋放直到最後一個 Lease 歸還。
    /// </summary>
    [TestMethod]
    public void Given_ActiveGuardLease_When_ShutdownThenReleaseLease_Then_TeardownDeferredUntilLeaseDisposed()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 4);
        var guard = (PoolPruningGuard)s_pruningGuardField.GetValue(pool)!;
        PoolPruningGuard.Lease lease = guard.TryEnter();
        pool.Shutdown();
        bool disposedWhileHeld = pool.IsResourcesDisposed;

        // Act
        lease.Dispose();

        // Assert
        Assert.IsFalse(disposedWhileHeld);
        Assert.IsTrue(guard.IsClosedAndDrained);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試閒置連線池執行 TryPrune 成功時，應停止接受准入並同步釋放全部原生等待控制代碼與錯誤狀態。
    /// </summary>
    [TestMethod]
    public void Given_IdlePool_When_TryPruneSucceeds_Then_PoolClosesAndDisposesResources()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 4);

        // Act
        bool pruned = pool.TryPrune();

        // Assert
        Assert.IsTrue(pruned);
        Assert.IsFalse(pool.IsRunning);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試存在活躍 Lease 時呼叫 TryPrune，應拒絕淘汰且不得釋放任何資源（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_PoolWithActiveLease_When_TryPruneCalled_Then_ReturnsFalseAndKeepsResourcesAlive()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 4);
        var guard = (PoolPruningGuard)s_pruningGuardField.GetValue(pool)!;
        using PoolPruningGuard.Lease lease = guard.TryEnter();

        // Act
        bool pruned = pool.TryPrune();

        // Assert
        Assert.IsFalse(pruned);
        Assert.IsTrue(pool.IsRunning);
        Assert.IsFalse(pool.IsResourcesDisposed);
        Assert.IsFalse(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試尚有借出連線時執行 Shutdown，應保留資源直到該連線歸還並於 DeactivateObject 銷毀完成後卸載。
    /// </summary>
    [TestMethod]
    public void Given_CheckedOutConnection_When_ShutdownThenReturnConnection_Then_TeardownWaitsForReturn()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        bool got = pool.TryGetConnection(owner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn);
        pool.Shutdown();
        bool disposedBeforeReturn = pool.IsResourcesDisposed;

        // Act
        pool.ReturnInternalConnection(conn, owner);

        // Assert
        Assert.IsTrue(got);
        Assert.IsNotNull(conn);
        Assert.IsFalse(disposedBeforeReturn);
        Assert.AreEqual(0, pool.Count);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試 DestroyObject 移除 _objectList 並使 Count 歸零後仍阻塞於 obj.Dispose() 時，閘門必須延後釋放直到 finally 完成。
    /// </summary>
    [TestMethod]
    public void Given_SlowDestroyObjectInProgressAfterCountZero_When_ShutdownRuns_Then_TeardownWaitsForDestroyFinally()
    {
        // Arrange
        using var disposeEntered = new ManualResetEventSlim(false);
        using var releaseDispose = new ManualResetEventSlim(false);
        var factory = new TestableSqlConnectionFactory(onDispose: () =>
        {
            disposeEntered.Set();
            releaseDispose.Wait(TimeSpan.FromSeconds(10));
        });
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        pool.TryGetConnection(owner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn);
        ((FakePooledConnection)conn).MarkDoomed();
        Task returnTask = Task.Run(() => pool.ReturnInternalConnection(conn, owner));
        bool entered = disposeEntered.Wait(TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedWhileInDestroy = pool.IsResourcesDisposed;
        int countWhileInDestroy = pool.Count;
        releaseDispose.Set();
        bool finished = returnTask.Wait(TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(entered);
        Assert.IsTrue(finished);
        Assert.AreEqual(0, countWhileInDestroy);
        Assert.IsFalse(disposedWhileInDestroy);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試 ReplaceConnection 進行期間執行 Shutdown，應等待 ReplaceConnection 之 Lease 釋放且舊新連線皆銷毀後才卸載。
    /// </summary>
    [TestMethod]
    public void Given_ReplaceConnectionBlockedInFactory_When_ShutdownRuns_Then_TeardownDeferredUntilReplacementCompletes()
    {
        // Arrange
        using var secondCreateEntered = new ManualResetEventSlim(false);
        using var releaseSecondCreate = new ManualResetEventSlim(false);
        int createCount = 0;
        var factory = new TestableSqlConnectionFactory(onCreate: () =>
        {
            if (Interlocked.Increment(ref createCount) == 2)
            {
                secondCreateEntered.Set();
                releaseSecondCreate.Wait(TimeSpan.FromSeconds(10));
            }
        });
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        pool.TryGetConnection(owner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal firstConn);
        Task<DbConnectionInternal> replaceTask = Task.Run(() => pool.ReplaceConnection(owner, firstConn, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5))));
        bool entered = secondCreateEntered.Wait(TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedDuringReplace = pool.IsResourcesDisposed;
        releaseSecondCreate.Set();
        DbConnectionInternal replacement = replaceTask.GetAwaiter().GetResult();
        bool disposedBeforeReturn = pool.IsResourcesDisposed;
        pool.ReturnInternalConnection(replacement, owner);

        // Assert
        Assert.IsTrue(entered);
        Assert.IsFalse(disposedDuringReplace);
        Assert.IsFalse(disposedBeforeReturn);
        Assert.IsTrue(pool.IsResourcesDisposed);
    }

    /// <summary>
    /// 測試背景 PoolCreateRequest 執行期間觸發 Shutdown，應等待背景建立完成並直接銷毀新連線後才卸載。
    /// </summary>
    [TestMethod]
    public void Given_PoolCreateRequestInFlight_When_ShutdownRuns_Then_TeardownDeferredUntilCreateRequestExits()
    {
        // Arrange
        using var createEntered = new ManualResetEventSlim(false);
        using var releaseCreate = new ManualResetEventSlim(false);
        var factory = new TestableSqlConnectionFactory(onCreate: () =>
        {
            createEntered.Set();
            releaseCreate.Wait(TimeSpan.FromSeconds(10));
        });
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2, minPoolSize: 1);
        s_queuePoolCreateRequestMethod.Invoke(pool, null);
        bool entered = createEntered.Wait(TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedDuringCreate = pool.IsResourcesDisposed;
        releaseCreate.Set();
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(entered);
        Assert.IsFalse(disposedDuringCreate);
        Assert.IsTrue(drained);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試 CleanupCallback 正在銷毀逾期連線時執行 Shutdown，應由 Guard Lease 保護且不得提早卸載。
    /// </summary>
    [TestMethod]
    public void Given_CleanupCallbackInFlight_When_ShutdownRuns_Then_TeardownDeferredUntilCallbackReturns()
    {
        // Arrange
        using var disposeEntered = new ManualResetEventSlim(false);
        using var releaseDispose = new ManualResetEventSlim(false);
        var factory = new TestableSqlConnectionFactory(onDispose: () =>
        {
            disposeEntered.Set();
            releaseDispose.Wait(TimeSpan.FromSeconds(10));
        });
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2, minPoolSize: 0, idleTimeoutMs: 1000);
        var owner = new SqlConnection();
        pool.TryGetConnection(owner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn);
        pool.ReturnInternalConnection(conn, owner);
        pool.CleanupCallback(null);
        // Wait for the PoolCreateRequest queued synchronously by the aging sweep above to release its lease.
        var guard = (PoolPruningGuard)s_pruningGuardField.GetValue(pool)!;
        bool priorCreateDrained = SpinWait.SpinUntil(() => (int)s_guardStateField.GetValue(guard)! == 0, TimeSpan.FromSeconds(5));
        Task cleanupTask = Task.Run(() => pool.CleanupCallback(null));
        bool entered = disposeEntered.Wait(TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedDuringCleanup = pool.IsResourcesDisposed;
        releaseDispose.Set();
        bool finished = cleanupTask.Wait(TimeSpan.FromSeconds(5));
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(priorCreateDrained);
        Assert.IsTrue(entered);
        Assert.IsTrue(finished);
        Assert.IsFalse(disposedDuringCleanup);
        Assert.IsTrue(drained);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
    }

    /// <summary>
    /// 測試 CleanupCallback 搬移 _stackNew 期間連線遭 Clear 標記為不可池化並配合 Shutdown 時，
    /// 不得觸發 Debug.Assert 亦不得將連線遺留在 _stackOld，最終應完成卸載。
    /// </summary>
    [TestMethod]
    public void Given_IdleConnectionMarkedDoNotPoolBeforeCleanupAging_When_CleanupCallbackAndShutdownRun_Then_RetiresWithoutAssertOrStranding()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2, minPoolSize: 0, idleTimeoutMs: 1000);
        var owner = new SqlConnection();
        pool.TryGetConnection(owner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn);
        pool.ReturnInternalConnection(conn, owner);
        ((FakePooledConnection)conn).MarkDoNotPool();
        var guard = (PoolPruningGuard)s_pruningGuardField.GetValue(pool)!;

        // Act
        pool.CleanupCallback(null);
        bool priorCreateDrained = SpinWait.SpinUntil(() => (int)s_guardStateField.GetValue(guard)! == 0, TimeSpan.FromSeconds(5));
        pool.Shutdown();
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(priorCreateDrained);
        Assert.IsTrue(drained);
        Assert.AreEqual(0, pool.Count);
        Assert.AreEqual(0, pool.IdleCount);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試已關閉之連線池呼叫 Startup，不得建立或洩漏 _cleanupTimer。
    /// </summary>
    [TestMethod]
    public void Given_ShutdownPool_When_StartupCalled_Then_DoesNotCreateCleanupTimer()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        pool.Shutdown();

        // Act
        pool.Startup();

        // Assert
        Assert.IsNull(s_cleanupTimerField.GetValue(pool));
        Assert.IsTrue(pool.IsResourcesDisposed);
    }

    /// <summary>
    /// 測試 _pendingOpens 佇列仍留有已被 TryAbandon 釋放 Lease 之墓碑項目時，閘門仍必須完成卸載並清空墓碑。
    /// </summary>
    [TestMethod]
    public void Given_AbandonedTombstoneInPendingOpens_When_ShutdownCalled_Then_DisposesResourcesAndDrainsTombstone()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 1);
        var guard = (PoolPruningGuard)s_pruningGuardField.GetValue(pool)!;
        var pendingOpens = (ConcurrentQueue<WaitHandleDbConnectionPool.PendingGetConnection>)s_pendingOpensField.GetValue(pool)!;
        PoolPruningGuard.Lease lease = guard.TryEnter();
        var tcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tombstone = new WaitHandleDbConnectionPool.PendingGetConnection(
            Timeout.Infinite,
            new SqlConnection(),
            tcs,
            TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)),
            lease);
        pendingOpens.Enqueue(tombstone);
        bool abandoned = tombstone.TryAbandon();

        // Act
        pool.Shutdown();

        // Assert
        Assert.IsTrue(abandoned);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pendingOpens.IsEmpty);
    }

    /// <summary>
    /// 測試飽和池有排隊非同步開啟請求時執行 Shutdown，工作執行緒應完成交付並於連線歸還後安全卸載。
    /// </summary>
    [TestMethod]
    public void Given_QueuedPendingOpenWithLiveWorker_When_ShutdownAndHolderReturned_Then_WorkerDrainsAndPoolDisposes()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 1);
        var holderOwner = new SqlConnection();
        pool.TryGetConnection(holderOwner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal holder);
        var waiterOwner = new SqlConnection();
        var tcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool completedSync = pool.TryGetConnection(waiterOwner, tcs, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out _);

        // Act
        pool.Shutdown();
        bool disposedWhileHeld = pool.IsResourcesDisposed;
        pool.ReturnInternalConnection(holder, holderOwner);
        bool waiterCompleted = tcs.Task.Wait(TimeSpan.FromSeconds(5));
        if (waiterCompleted && tcs.Task.Status == TaskStatus.RanToCompletion)
        {
            pool.ReturnInternalConnection(tcs.Task.Result, waiterOwner);
        }
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsFalse(completedSync);
        Assert.IsFalse(disposedWhileHeld);
        Assert.IsTrue(waiterCompleted);
        Assert.IsTrue(drained);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試同步等待者停泊於核心 WaitHandle.WaitAny 時執行 Shutdown，應保留控制代碼直到等待者取得並歸還連線後才卸載。
    /// </summary>
    [TestMethod]
    public void Given_SyncWaitAnyWaiterParked_When_ShutdownAndHolderReturned_Then_WaiterCompletesAndPoolDisposes()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 1);
        var holderOwner = new SqlConnection();
        pool.TryGetConnection(holderOwner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal holder);
        var waiterOwner = new SqlConnection();
        bool waiterObtained = false;
        Exception? waiterError = null;
        Task waiterTask = Task.Run(() =>
        {
            try
            {
                if (pool.TryGetConnection(waiterOwner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn) && conn != null)
                {
                    waiterObtained = true;
                    pool.ReturnInternalConnection(conn, waiterOwner);
                }
            }
            catch (Exception ex)
            {
                waiterError = ex;
            }
        });
        bool parked = SpinWait.SpinUntil(() => (int)s_kernelPoolWaitersField.GetValue(pool)! == 1, TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedWhileParked = pool.IsResourcesDisposed;
        pool.ReturnInternalConnection(holder, holderOwner);
        bool waiterFinished = waiterTask.Wait(TimeSpan.FromSeconds(5));
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(parked);
        Assert.IsFalse(disposedWhileParked);
        Assert.IsTrue(waiterFinished);
        Assert.IsNull(waiterError);
        Assert.IsTrue(waiterObtained);
        Assert.IsTrue(drained);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試飽和池中 HandleSaturatedPendingHead 原地逾時釋放非隊首項目 Lease 後執行 Shutdown，
    /// 應於隊首完成並歸還後順利卸載且清空 _pendingOpens 墓碑。
    /// </summary>
    [TestMethod]
    public void Given_SaturatedPendingOpensWithExpiredNonHead_When_ShutdownAndHolderReturned_Then_TombstoneDrainedAndPoolDisposes()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 1);
        var pendingOpens = (ConcurrentQueue<WaitHandleDbConnectionPool.PendingGetConnection>)s_pendingOpensField.GetValue(pool)!;
        var holderOwner = new SqlConnection();
        pool.TryGetConnection(holderOwner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(10)), out DbConnectionInternal holder);
        var headOwner = new SqlConnection();
        var headTcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.TryGetConnection(headOwner, headTcs, TimeoutTimer.StartNew(TimeSpan.FromSeconds(30)), out _);
        var expiringOwner = new SqlConnection();
        var expiringTcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.TryGetConnection(expiringOwner, expiringTcs, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(30)), out _);
        bool expiredInPlace = SpinWait.SpinUntil(() => expiringTcs.Task.IsFaulted, TimeSpan.FromSeconds(5));

        // Act
        pool.Shutdown();
        bool disposedWhileHeld = pool.IsResourcesDisposed;
        pool.ReturnInternalConnection(holder, holderOwner);
        bool headCompleted = headTcs.Task.Wait(TimeSpan.FromSeconds(5));
        if (headCompleted && headTcs.Task.Status == TaskStatus.RanToCompletion)
        {
            pool.ReturnInternalConnection(headTcs.Task.Result, headOwner);
        }
        bool drained = SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5));

        // Assert
        Assert.IsTrue(expiredInPlace);
        Assert.IsTrue(expiringTcs.Task.IsFaulted);
        Assert.IsFalse(disposedWhileHeld);
        Assert.IsTrue(headCompleted);
        Assert.IsTrue(drained);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
        Assert.IsTrue(pendingOpens.IsEmpty);
    }

    /// <summary>
    /// 測試根交易連線進入 Stasis 時即使執行 Shutdown 仍應保持閘門開啟，直到 Stasis 結束並銷毀後才卸載。
    /// </summary>
    [TestMethod]
    public void Given_TransactionRootConnectionInStasis_When_ShutdownThenTerminateStasisAndDestroy_Then_TeardownDeferredUntilDestroyed()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory(isTransactionRoot: true);
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        pool.TryGetConnection(owner, taskCompletionSource: null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(5)), out DbConnectionInternal conn);
        pool.Shutdown();
        pool.ReturnInternalConnection(conn, owner);
        bool inStasis = conn.IsTxRootWaitingForTxEnd;
        bool disposedWhileInStasis = pool.IsResourcesDisposed;

        // Act
        s_terminateStasisMethod.Invoke(conn, [false]);
        s_destroyObjectMethod.Invoke(pool, [conn]);

        // Assert
        Assert.IsTrue(inStasis);
        Assert.IsFalse(disposedWhileInStasis);
        Assert.AreEqual(0, pool.Count);
        Assert.IsTrue(pool.IsResourcesDisposed);
        Assert.IsTrue(pool.IsWaitHandlesDisposed);
        Assert.IsTrue(pool.IsErrorStateDisposed);
    }

    /// <summary>
    /// 測試已完成資源卸載之連線池再次呼叫 Clear、Shutdown、TryPrune、Startup、TryGetConnection* 與 ReplaceConnection，皆應具冪等性且不得拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_DisposedPool_When_PostDisposeApiMethodsCalled_Then_AllRemainIdempotentWithoutThrowing()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        pool.Shutdown();
        bool disposedBeforeAct = pool.IsResourcesDisposed;
        bool pruned = true;
        bool imm = true;
        DbConnectionInternal? immConn = null;
        bool get = false;
        DbConnectionInternal? getConn = null;
        DbConnectionInternal? rep = null;
        Exception? caught = null;

        // Act
        try
        {
            pool.Clear();
            pool.Shutdown();
            pruned = pool.TryPrune();
            pool.Startup();
            imm = pool.TryGetConnectionImmediate(owner, TimeoutTimer.StartNew(TimeSpan.FromSeconds(1)), out immConn);
            get = pool.TryGetConnection(owner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(1)), out getConn);
            rep = pool.ReplaceConnection(owner, null, TimeoutTimer.StartNew(TimeSpan.FromSeconds(1)));
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        // Assert
        Assert.IsTrue(disposedBeforeAct);
        Assert.IsNull(caught);
        Assert.IsFalse(pruned);
        Assert.IsFalse(imm);
        Assert.IsNull(immConn);
        Assert.IsTrue(get);
        Assert.IsNull(getConn);
        Assert.IsNull(rep);
        Assert.IsFalse(pool.IsRunning);
        Assert.IsFalse(pool.ErrorOccurred);
        Assert.AreEqual(0, pool.Count);
        Assert.AreEqual(0, pool.IdleCount);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState 呼叫 Dispose 後再呼叫 Enter，不得復活錯誤狀態或建立新的計時器。
    /// </summary>
    [TestMethod]
    public void Given_DisposedBlockingPeriodErrorState_When_EnterCalled_Then_DoesNotSetErrorOrCreateTimer()
    {
        // Arrange
        using var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        var state = new BlockingPeriodErrorState(ownerPoolId: 10, errorEvent, timeProvider);
        state.Dispose();
        state.Dispose();

        // Act
        state.Enter(new InvalidOperationException("post-dispose"));

        // Assert
        Assert.IsTrue(state.IsDisposed);
        Assert.IsFalse(state.HasError);
        Assert.IsFalse(state.TryGetActiveError(out Exception? err));
        Assert.IsNull(err);
        Assert.AreEqual(0, timeProvider.CreatedTimers.Count);
        Assert.IsFalse(errorEvent.WaitOne(0));
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState 處於阻斷期時執行 Dispose，先前建立之計時器回呼延遲觸發不得存取已釋放之 errorEvent 或拋出例外。
    /// </summary>
    [TestMethod]
    public void Given_ActiveBlockingPeriodErrorStateDisposed_When_OldTimerFiresAndClearCalled_Then_SafelyIgnored()
    {
        // Arrange
        var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        var state = new BlockingPeriodErrorState(ownerPoolId: 11, errorEvent, timeProvider);
        state.Enter(new InvalidOperationException("active-before-dispose"));
        ManualTimer armedTimer = timeProvider.CreatedTimers[0];
        state.Dispose();
        errorEvent.Dispose();
        Exception? caught = null;

        // Act
        try
        {
            armedTimer.Fire();
            state.Clear();
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        // Assert
        Assert.IsNull(caught);
        Assert.IsTrue(state.IsDisposed);
        Assert.IsTrue(armedTimer.IsDisposed);
        Assert.IsFalse(state.HasError);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState 尚未 Dispose 但外部 errorEvent 已釋放時，ExitCallback 應捕獲 ObjectDisposedException 且完成狀態清除。
    /// </summary>
    [TestMethod]
    public void Given_ExternalErrorEventDisposed_When_ExitCallbackFires_Then_SwallowsObjectDisposedAndClearsError()
    {
        // Arrange
        var errorEvent = new ManualResetEvent(false);
        var timeProvider = new ManualTimeProvider();
        using var state = new BlockingPeriodErrorState(ownerPoolId: 12, errorEvent, timeProvider);
        state.Enter(new InvalidOperationException("transient"));
        ManualTimer timer = timeProvider.CreatedTimers[0];
        errorEvent.Dispose();

        // Act
        timer.Fire();

        // Assert
        Assert.IsFalse(state.HasError);
        Assert.IsTrue(timer.IsDisposed);
    }

    /// <summary>
    /// 測試熱路徑 TryGetConnectionImmediate 在暖機完成後，穩態配置必須嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedPoolWithIdleConnection_When_TryGetConnectionImmediate_Then_AllocatesZeroBytes()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        TimeoutTimer timeout = TimeoutTimer.StartNew(TimeSpan.FromSeconds(30));
        pool.TryGetConnection(owner, null, timeout, out DbConnectionInternal seeded);
        pool.ReturnInternalConnection(seeded, owner);
        pool.TryGetConnectionImmediate(owner, timeout, out DbConnectionInternal warmed);
        pool.ReturnInternalConnection(warmed, owner);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool obtained = pool.TryGetConnectionImmediate(owner, timeout, out DbConnectionInternal conn);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        pool.ReturnInternalConnection(conn, owner);
        pool.Shutdown();

        // Assert
        Assert.IsTrue(obtained);
        Assert.IsNotNull(conn);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試熱路徑 TryGetConnection 與 ReturnInternalConnection 搭配在暖機完成後，穩態配置必須嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_WarmedPoolWithIdleConnection_When_TryGetAndReturnConnection_Then_AllocatesZeroBytes()
    {
        // Arrange
        var factory = new TestableSqlConnectionFactory();
        WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2);
        var owner = new SqlConnection();
        TimeoutTimer timeout = TimeoutTimer.StartNew(TimeSpan.FromSeconds(30));
        pool.TryGetConnection(owner, null, timeout, out DbConnectionInternal seeded);
        pool.ReturnInternalConnection(seeded, owner);
        pool.TryGetConnection(owner, null, timeout, out DbConnectionInternal warmed);
        pool.ReturnInternalConnection(warmed, owner);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool obtained = pool.TryGetConnection(owner, null, timeout, out DbConnectionInternal conn);
        pool.ReturnInternalConnection(conn, owner);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        pool.Shutdown();

        // Assert
        Assert.IsTrue(obtained);
        Assert.IsNotNull(conn);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState.TryGetActiveError 與 Clear 在非阻斷穩態下配置嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_InactiveBlockingPeriodErrorState_When_TryGetActiveErrorAndClear_Then_AllocatesZeroBytes()
    {
        // Arrange
        using var state = new BlockingPeriodErrorState(ownerPoolId: 13);
        _ = state.TryGetActiveError(out _);
        state.Clear();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool hasActive = state.TryGetActiveError(out Exception? err);
        state.Clear();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(hasActive);
        Assert.IsNull(err);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試 BlockingPeriodErrorState.TryGetActiveError 與 Clear 在已釋放狀態下配置嚴格為 0 位元組。
    /// </summary>
    [TestMethod]
    public void Given_DisposedBlockingPeriodErrorState_When_TryGetActiveErrorAndClear_Then_AllocatesZeroBytes()
    {
        // Arrange
        var state = new BlockingPeriodErrorState(ownerPoolId: 14);
        _ = state.TryGetActiveError(out _);
        state.Clear();
        state.Dispose();

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool hasAfterDispose = state.TryGetActiveError(out Exception? err);
        state.Clear();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.IsFalse(hasAfterDispose);
        Assert.IsNull(err);
        Assert.AreEqual(0L, allocated);
    }

    /// <summary>
    /// 測試高併發下交替執行借出、歸還、非同步排隊、CleanupCallback、Clear 與 Shutdown，
    /// 不得產生任何 ObjectDisposedException 或未處理例外，且每座連線池最終皆完整卸載。
    /// </summary>
    [TestMethod]
    public void Given_ConcurrentPoolActorsAndShutdown_When_StressExecutedAcrossMultiplePools_Then_NoExceptionsAndAllPoolsDisposed()
    {
        // Arrange
        var errors = new ConcurrentQueue<Exception>();
        const int PoolCount = 24;
        var pools = new List<WaitHandleDbConnectionPool>(PoolCount);
        int undrainedPools = 0;

        // Act
        for (int i = 0; i < PoolCount; i++)
        {
            var factory = new TestableSqlConnectionFactory();
            WaitHandleDbConnectionPool pool = CreatePool(factory, maxPoolSize: 2, minPoolSize: 1);
            pools.Add(pool);
            pool.Startup();

            using var start = new ManualResetEventSlim(false);
            var tasks = new List<Task>(5);
            for (int w = 0; w < 2; w++)
            {
                tasks.Add(Task.Run(() =>
                {
                    var owner = new SqlConnection();
                    start.Wait();
                    for (int iter = 0; iter < 10; iter++)
                    {
                        try
                        {
                            if (pool.TryGetConnection(owner, null, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(50)), out DbConnectionInternal conn) && conn != null)
                            {
                                pool.ReturnInternalConnection(conn, owner);
                            }
                        }
                        catch (Exception ex) { errors.Enqueue(ex); }
                    }
                }));
            }
            tasks.Add(Task.Run(() =>
            {
                var owner = new SqlConnection();
                start.Wait();
                for (int iter = 0; iter < 5; iter++)
                {
                    try
                    {
                        var tcs = new TaskCompletionSource<DbConnectionInternal>(TaskCreationOptions.RunContinuationsAsynchronously);
                        bool sync = pool.TryGetConnection(owner, tcs, TimeoutTimer.StartNew(TimeSpan.FromMilliseconds(30)), out DbConnectionInternal conn);
                        if (sync && conn != null)
                        {
                            pool.ReturnInternalConnection(conn, owner);
                        }
                        else if (!sync && tcs.Task.Wait(TimeSpan.FromMilliseconds(100)) && tcs.Task.Status == TaskStatus.RanToCompletion && tcs.Task.Result != null)
                        {
                            pool.ReturnInternalConnection(tcs.Task.Result, owner);
                        }
                    }
                    catch (AggregateException) { }
                    catch (Exception ex) { errors.Enqueue(ex); }
                }
            }));
            tasks.Add(Task.Run(() =>
            {
                start.Wait();
                try { pool.CleanupCallback(null); }
                catch (Exception ex) { errors.Enqueue(ex); }
            }));
            tasks.Add(Task.Run(() =>
            {
                start.Wait();
                try { Thread.SpinWait(100); pool.Shutdown(); pool.Clear(); }
                catch (Exception ex) { errors.Enqueue(ex); }
            }));

            start.Set();
            Task.WaitAll(tasks.ToArray());
            pool.Shutdown();
            pool.Clear();
            if (!SpinWait.SpinUntil(() => pool.IsResourcesDisposed, TimeSpan.FromSeconds(5)))
            {
                undrainedPools++;
            }
        }

        // Assert
        Assert.AreEqual(0, undrainedPools);
        Assert.IsTrue(errors.IsEmpty, $"Unexpected exceptions: {string.Join(" | ", errors)}");
        foreach (WaitHandleDbConnectionPool pool in pools)
        {
            Assert.IsTrue(pool.IsResourcesDisposed);
            Assert.IsTrue(pool.IsWaitHandlesDisposed);
            Assert.IsTrue(pool.IsErrorStateDisposed);
            Assert.AreEqual(0, pool.Count);
        }
    }

    private static WaitHandleDbConnectionPool CreatePool(
        TestableSqlConnectionFactory factory,
        int maxPoolSize,
        int minPoolSize = 0,
        int idleTimeoutMs = 0)
    {
        var options = new SqlConnectionOptions(TestConnectionString);
        var key = new ConnectionPoolKey(TestConnectionString, null, null, null, null);
        var groupOptions = new DbConnectionPoolGroupOptions(
            poolByIdentity: false,
            minPoolSize: minPoolSize,
            maxPoolSize: maxPoolSize,
            creationTimeout: 5000,
            loadBalanceTimeout: 0,
            hasTransactionAffinity: false,
            idleTimeout: idleTimeoutMs);
        var group = new DbConnectionPoolGroup(options, key, groupOptions);
        return new WaitHandleDbConnectionPool(factory, group, DbConnectionPoolIdentity.NoIdentity, null);
    }

    private sealed class TestableSqlConnectionFactory(
        Action? onCreate = null,
        Action? onDispose = null,
        bool isTransactionRoot = false)
        : SqlConnectionFactory(TimeSpan.FromHours(1), TimeSpan.FromHours(1))
    {
        protected override DbConnectionInternal CreateConnection(
            SqlConnectionOptions options,
            ConnectionPoolKey poolKey,
            DbConnectionPoolGroupProviderInfo poolGroupProviderInfo,
            IDbConnectionPool pool,
            DbConnection owningConnection,
            TimeoutTimer timeout)
        {
            onCreate?.Invoke();
            return new FakePooledConnection(onDispose, isTransactionRoot);
        }
    }

    private sealed class FakePooledConnection(Action? onDispose, bool isTransactionRoot) : DbConnectionInternal
    {
        public override string ServerVersion => "16.0.0";
        internal override bool IsTransactionRoot => isTransactionRoot;
        public void MarkDoomed() => DoomThisConnection();
        public void MarkDoNotPool() => DoNotPoolThisConnection();
        public override DbTransaction BeginTransaction(System.Data.IsolationLevel il) => throw new NotSupportedException();
        public override void EnlistTransaction(Transaction transaction) { }
        internal override void ResetConnection() { }
        protected override void Activate(Transaction transaction, TimeoutTimer timeout) { }
        protected override void Deactivate() { }
        public override void Dispose() { onDispose?.Invoke(); base.Dispose(); }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public List<ManualTimer> CreatedTimers { get; } = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            CreatedTimers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool IsDisposed { get; private set; }
        public bool Change(TimeSpan dueTime, TimeSpan period) => !IsDisposed;
        public void Fire() => callback(state);
        public void Dispose() => IsDisposed = true;
        public ValueTask DisposeAsync() { IsDisposed = true; return ValueTask.CompletedTask; }
    }
}
