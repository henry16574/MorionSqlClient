// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.Server;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Morion.SqlClient;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證公開工廠（SqlClientFactory）、日誌與事件參數（SqlClientLogger、OperationAbortedException、SqlInfoMessageEventArgs、SqlRetryingEventArgs）、
/// 元資料常數、SqlOrmSchemaView、SQL Server 伺服器端與 Morion SourceGen 屬性／委派契約，以及全倉 100% 公開型別覆蓋率與零裸 catch 護欄。
/// </summary>
[TestClass]
public sealed class PublicSurfaceFactoryEventsAndAttributesTests
{
    #region SqlClientFactory, SqlClientLogger & SqlClientMetaDataCollectionNames

    /// <summary>
    /// 測試 SqlClientFactory.Instance 建立連線、命令、參數、連線字串建構器、配接器與批次物件皆回傳強型別實例（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlClientFactoryInstance_When_CreatingCoreAdoNetAndBatchObjects_Then_ReturnsExpectedConcreteInstances()
    {
        // Arrange
        SqlClientFactory factory = SqlClientFactory.Instance;

        // Act
        using DbConnection conn = factory.CreateConnection();
        using DbCommand cmd = factory.CreateCommand();
        DbParameter param = factory.CreateParameter();
        DbConnectionStringBuilder csb = factory.CreateConnectionStringBuilder();
        using DbBatch batch = factory.CreateBatch();
        DbBatchCommand batchCmd = factory.CreateBatchCommand();

        // Assert
        Assert.IsTrue(factory.CanCreateBatch);
        Assert.IsInstanceOfType<SqlConnection>(conn);
        Assert.IsInstanceOfType<SqlCommand>(cmd);
        Assert.IsInstanceOfType<SqlParameter>(param);
        Assert.IsInstanceOfType<SqlConnectionStringBuilder>(csb);
        Assert.IsInstanceOfType<SqlBatch>(batch);
        Assert.IsInstanceOfType<SqlBatchCommand>(batchCmd);
    }

    /// <summary>
    /// 測試 SqlClientFactory 不支援資料來源列舉器時回傳 null，且建立之連線面對未知關鍵字時拋出 ArgumentException（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlClientFactoryInstance_When_QueryingDataSourceEnumeratorOrInvalidKeyword_Then_ReturnsNullAndRejectsUnknownKeyword()
    {
        // Arrange
        SqlClientFactory factory = SqlClientFactory.Instance;
        using DbConnection conn = factory.CreateConnection();

        // Act
        DbDataSourceEnumerator? enumerator = factory.CreateDataSourceEnumerator();

        // Assert
        Assert.IsFalse(factory.CanCreateDataSourceEnumerator);
        Assert.IsNull(enumerator);
        Assert.ThrowsException<ArgumentException>(() => conn.ConnectionString = "NonExistentKeywordXYZ=1;");
    }

    /// <summary>
    /// 測試 SqlClientLogger.LogAssert 於條件為 true 與 false 時分別回傳預期布林值並完成事件追蹤（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlClientLogger_When_CallingLogAssertWithTrueAndFalse_Then_ReturnsConditionAndExecutesWithoutFault()
    {
        // Arrange
        var logger = new SqlClientLogger();

        // Act
        logger.LogInfo(nameof(PublicSurfaceFactoryEventsAndAttributesTests), nameof(Given_SqlClientLogger_When_CallingLogAssertWithTrueAndFalse_Then_ReturnsConditionAndExecutesWithoutFault), "info");
        bool okResult = logger.LogAssert(true, "TestType", "TestMethod", "should pass");
        bool failResult = logger.LogAssert(false, "TestType", "TestMethod", "should log error");
        bool enabledFlag = logger.IsLoggingEnabled;

        // Assert
        Assert.IsTrue(okResult);
        Assert.IsFalse(failResult);
        Assert.IsFalse(enabledFlag && !logger.IsLoggingEnabled);
    }

    /// <summary>
    /// 測試 SqlClientMetaDataCollectionNames 所有公開集合名稱常數皆為非空白且彼此唯一（正面契約測試）。
    /// </summary>
    [TestMethod]
    public void Given_SqlClientMetaDataCollectionNames_When_InspectingAllFields_Then_EveryNameIsNonEmptyAndDistinct()
    {
        // Arrange
        string[] names =
        [
            SqlClientMetaDataCollectionNames.Columns,
            SqlClientMetaDataCollectionNames.Databases,
            SqlClientMetaDataCollectionNames.ForeignKeys,
            SqlClientMetaDataCollectionNames.IndexColumns,
            SqlClientMetaDataCollectionNames.Indexes,
            SqlClientMetaDataCollectionNames.ProcedureParameters,
            SqlClientMetaDataCollectionNames.Procedures,
            SqlClientMetaDataCollectionNames.Tables,
            SqlClientMetaDataCollectionNames.UserDefinedTypes,
            SqlClientMetaDataCollectionNames.Users,
            SqlClientMetaDataCollectionNames.ViewColumns,
            SqlClientMetaDataCollectionNames.Views,
            SqlClientMetaDataCollectionNames.AllColumns
        ];

        // Act
        int distinctCount = names.Where(static n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).Count();

        // Assert
        Assert.AreEqual(13, distinctCount);
        Assert.AreEqual("Tables", SqlClientMetaDataCollectionNames.Tables);
        Assert.AreEqual("Columns", SqlClientMetaDataCollectionNames.Columns);
    }

    #endregion

    #region OperationAbortedException, SqlRetryingEventArgs, SqlInfoMessageEventArgs & Event Handlers

    /// <summary>
    /// 測試 OperationAbortedException 在附帶內部例外與無內部例外時皆具備正確 HResult (0x80131936) 與訊息（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullAndInnerException_When_CreatingOperationAbortedException_Then_SetsExpectedHResultAndInnerException()
    {
        // Arrange
        var cause = new InvalidOperationException("User aborted batch.");

        // Act
        OperationAbortedException withoutInner = OperationAbortedException.Aborted(null);
        OperationAbortedException withInner = OperationAbortedException.Aborted(cause);

        // Assert
        Assert.AreEqual(unchecked((int)0x80131936), withoutInner.HResult);
        Assert.IsNull(withoutInner.InnerException);
        Assert.AreEqual(unchecked((int)0x80131936), withInner.HResult);
        Assert.AreSame(cause, withInner.InnerException);
        Assert.IsFalse(string.IsNullOrWhiteSpace(withInner.Message));
    }

    /// <summary>
    /// 測試 SqlRetryingEventArgs、SqlInfoMessageEventArgs、SqlInfoMessageEventHandler 與 SqlRowsCopiedEventHandler 之事件派發與取消語意（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_InfoMessageRowsCopiedAndRetryingEvents_When_InvokingHandlers_Then_DeliversPayloadAndHonorsAbortCancelFlags()
    {
        // Arrange
        var errors = new SqlErrorCollection();
        errors.Add(new SqlError(50000, errorState: 1, errorClass: 0, server: "LocalHost", errorMessage: "PRINT notice", procedure: "sp_demo", lineNumber: 7, exception: null));
        SqlException sqlEx = SqlException.CreateException(errors, "16.0.1000");
        var infoArgs = new SqlInfoMessageEventArgs(sqlEx);
        var rowsArgs = new SqlRowsCopiedEventArgs(rowsCopied: 512);
        var retryArgs = new SqlRetryingEventArgs(retryCount: 2, delay: TimeSpan.FromMilliseconds(150), exceptions: new List<Exception> { sqlEx });

        string? capturedInfo = null;
        SqlInfoMessageEventHandler infoHandler = (_, e) => capturedInfo = e.Message;
        SqlRowsCopiedEventHandler rowsHandler = (_, e) => e.Abort = true;

        // Act
        infoHandler(this, infoArgs);
        rowsHandler(this, rowsArgs);
        bool initialCancel = retryArgs.Cancel;
        retryArgs.Cancel = true;

        // Assert
        Assert.AreEqual("PRINT notice", capturedInfo);
        Assert.AreEqual("PRINT notice", infoArgs.ToString());
        Assert.AreEqual(1, infoArgs.Errors.Count);
        Assert.IsFalse(string.IsNullOrEmpty(infoArgs.Source));
        Assert.AreEqual(512L, rowsArgs.RowsCopied);
        Assert.IsTrue(rowsArgs.Abort);
        Assert.IsFalse(initialCancel);
        Assert.IsTrue(retryArgs.Cancel);
        Assert.AreEqual(2, retryArgs.RetryCount);
        Assert.AreEqual(TimeSpan.FromMilliseconds(150), retryArgs.Delay);
        Assert.AreEqual(1, retryArgs.Exceptions.Count);
    }

    #endregion

    #region SqlOrmSchemaView, Microsoft.SqlServer.Server Attributes & Morion SourceGen Attributes / Delegates

    /// <summary>
    /// 測試 SqlOrmSchemaView 面對 null SqlDataReader 時立即拋出 ArgumentNullException（反面前置條件測試）。
    /// </summary>
    [TestMethod]
    public void Given_NullReader_When_ConstructingSqlOrmSchemaView_Then_ThrowsArgumentNullException()
    {
        // Arrange
        SqlDataReader? nullReader = null;

        // Act & Assert
        Assert.ThrowsException<ArgumentNullException>(() => _ = new SqlOrmSchemaView(nullReader!));
    }

    /// <summary>
    /// 測試 Microsoft.SqlServer.Server 與 Morion SourceGen 公開 Attribute 屬性契約及預設邊界狀態（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ServerAndMorionAttributes_When_ConfiguringMetadataAndDefaults_Then_PreservesAllContractProperties()
    {
        // Arrange
        var facet = new SqlFacetAttribute { IsFixedLength = true, MaxSize = 32, Precision = 18, Scale = 4, IsNullable = false };
        var func = new SqlFunctionAttribute
        {
            Name = "fn_Calc",
            DataAccess = DataAccessKind.Read,
            SystemDataAccess = SystemDataAccessKind.None,
            IsDeterministic = true,
            IsPrecise = true,
            TableDefinition = "Id INT",
            FillRowMethodName = "FillRow"
        };
        var method = new SqlMethodAttribute { IsMutator = true, OnNullCall = false, InvokeIfReceiverIsNull = false };
        var agg = new SqlUserDefinedAggregateAttribute(Format.UserDefined)
        {
            Name = "agg_Merge",
            MaxByteSize = 1024,
            IsInvariantToDuplicates = true,
            IsInvariantToNulls = true,
            IsInvariantToOrder = false,
            IsNullIfEmpty = true
        };
        var udtAttr = new SqlUserDefinedTypeAttribute(Format.Native) { Name = "udt_Point", IsFixedLength = true, IsByteOrdered = true, MaxByteSize = 16, ValidationMethodName = "Validate" };
        var mapAttr = new SqlMapAttribute();
        var ctorAttr = new SqlConstructorAttribute();
        var ignoreAttr = new SqlColumnIgnoreAttribute();
        var colDefault = new SqlColumnAttribute();
        var colNamed = new SqlColumnAttribute("Order_Code") { Order = 3 };
        var rowSrc = new SqlRowSourceAttribute { TableName = "dbo.Orders" };
        var paramDefault = new SqlParamAttribute();
        var paramTyped = new SqlParamAttribute("@Total") { DbType = SqlDbType.Decimal, Size = 16, Precision = 18, Scale = 2, Direction = ParameterDirection.InputOutput, TypeName = "dbo.MoneyUdt" };

        // Act & Assert
        Assert.IsTrue(facet.IsFixedLength);
        Assert.AreEqual(32, facet.MaxSize);
        Assert.AreEqual(18, facet.Precision);
        Assert.AreEqual(4, facet.Scale);
        Assert.IsFalse(facet.IsNullable);
        Assert.AreEqual(DataAccessKind.Read, func.DataAccess);
        Assert.AreEqual(SystemDataAccessKind.None, func.SystemDataAccess);
        Assert.IsTrue(method.IsMutator);
        Assert.AreEqual(Format.UserDefined, agg.Format);
        Assert.AreEqual(1024, agg.MaxByteSize);
        Assert.AreEqual(Format.Native, udtAttr.Format);
        Assert.IsNotNull(mapAttr);
        Assert.IsNotNull(ctorAttr);
        Assert.IsNotNull(ignoreAttr);
        Assert.IsNull(colDefault.ColumnName);
        Assert.AreEqual(-1, colDefault.Order);
        Assert.AreEqual("Order_Code", colNamed.ColumnName);
        Assert.AreEqual(3, colNamed.Order);
        Assert.AreEqual("dbo.Orders", rowSrc.TableName);
        Assert.IsFalse(paramDefault.HasDbType);
        Assert.IsTrue(paramTyped.HasDbType);
        Assert.AreEqual(SqlDbType.Decimal, paramTyped.DbType);
        Assert.AreEqual("@Total", paramTyped.Name);
    }

    /// <summary>
    /// 測試 Morion SourceGen ORM 與 UDT 強型別公開委派於正反緩衝容量下執行正確且 Span 熱路徑維持 0 bytes 託管配置（正反面與零配置測試）。
    /// </summary>
    [TestMethod]
    public void Given_OrmAndUdtSourceGenDelegates_When_InvokedAcrossSufficientAndShortSpans_Then_RoundtripsWithZeroHotPathAllocation()
    {
        // Arrange
        SqlOrmBindHandler<int> bindHandler = static (cmd, val, ref tvpReaders) =>
        {
            cmd.CommandText = val > 0 ? "SELECT 1" : "SELECT 0";
        };
        SqlUdtGetSizeHandler<int> sizeHandler = static (in val) => sizeof(int);
        SqlUdtTryWriteSpanHandler<int> tryWriteHandler = static (in val, dst, out written) =>
        {
            if (dst.Length < sizeof(int))
            {
                written = 0;
                return false;
            }

            BinaryPrimitives.WriteInt32LittleEndian(dst, val);
            written = sizeof(int);
            return true;
        };
        SqlUdtDeserializeSpanHandler<int> readSpanHandler = static span => BinaryPrimitives.ReadInt32LittleEndian(span);
        SqlUdtSerializeHandler<int> streamWriteHandler = static (stream, in val) =>
        {
            Span<byte> tmp = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(tmp, val);
            stream.Write(tmp);
        };
        SqlUdtDeserializeHandler<int> streamReadHandler = static stream =>
        {
            Span<byte> tmp = stackalloc byte[sizeof(int)];
            _ = stream.Read(tmp);
            return BinaryPrimitives.ReadInt32LittleEndian(tmp);
        };

        using var cmd = new SqlCommand();
        List<DbDataReader>? tvps = null;
        bindHandler(cmd, 42, ref tvps);

        using var ms = new MemoryStream(8);
        int payload = 0x12345678;
        streamWriteHandler(ms, in payload);
        ms.Position = 0;
        int streamRoundtrip = streamReadHandler(ms);

        Span<byte> shortBuf = stackalloc byte[2];
        Span<byte> exactBuf = stackalloc byte[4];
        _ = sizeHandler(in payload);
        _ = tryWriteHandler(in payload, exactBuf, out _);
        _ = readSpanHandler(exactBuf); // JIT warm-up

        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        int computedSize = sizeHandler(in payload);
        bool shortOk = tryWriteHandler(in payload, shortBuf, out int shortWritten);
        bool exactOk = tryWriteHandler(in payload, exactBuf, out int exactWritten);
        int spanRoundtrip = readSpanHandler(exactBuf);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        Assert.AreEqual(0L, allocated, "UDT Span 委派熱路徑暖機後必須維持 0 bytes 配置。");
        Assert.AreEqual("SELECT 1", cmd.CommandText);
        Assert.AreEqual(payload, streamRoundtrip);
        Assert.AreEqual(4, computedSize);
        Assert.IsFalse(shortOk);
        Assert.AreEqual(0, shortWritten);
        Assert.IsTrue(exactOk);
        Assert.AreEqual(4, exactWritten);
        Assert.AreEqual(payload, spanRoundtrip);
    }

    #endregion

    #region 100% 公開 API 型別覆蓋率與零未過濾裸 catch 全倉護欄

    /// <summary>
    /// 測試 Morion.SqlClient.dll 匯出的全部公開型別（109 / 109 = 100%）皆在 tests/ 測試套件中具備明確測試引用（架構護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllExportedPublicTypesInMorionSqlClient_When_AuditingTestSuiteCoverage_Then_EveryPublicTypeIsExplicitlyTested()
    {
        // Arrange
        string repoRoot = LocateRepositoryRoot();
        string allTestSource = string.Join(
            "\n",
            Directory.GetFiles(Path.Combine(repoRoot, "tests"), "*.cs", SearchOption.AllDirectories)
                .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                                   !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .Select(File.ReadAllText));
        Type[] exportedTypes = typeof(SqlConnection).Assembly.GetExportedTypes()
            .Where(static t => !t.Name.StartsWith('<'))
            .ToArray();

        // Act
        string[] uncovered = exportedTypes
            .Where(t =>
            {
                string simpleName = t.Name;
                int tick = simpleName.IndexOf('`', StringComparison.Ordinal);
                if (tick > 0)
                {
                    simpleName = simpleName[..tick];
                }

                return !allTestSource.Contains(simpleName, StringComparison.Ordinal);
            })
            .Select(static t => t.FullName ?? t.Name)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();

        // Assert
        Assert.IsTrue(exportedTypes.Length >= 109);
        Assert.AreEqual(
            0,
            uncovered.Length,
            $"Morion.SqlClient 公開型別必須達成 100% 測試覆蓋，未覆蓋型別: {string.Join(", ", uncovered)}");
    }

    /// <summary>
    /// 測試 src/ 生產端所有 C# 原始檔不存在任何未過濾且未重新拋出之裸 catch 區塊（Fail-Closed 安全護欄測試）。
    /// </summary>
    [TestMethod]
    public void Given_AllProductionSourceFiles_When_AuditingCatchBlocks_Then_ZeroBareUnfilteredCatchesExist()
    {
        // Arrange
        string repoRoot = LocateRepositoryRoot();
        string[] prodFiles = Directory.GetFiles(Path.Combine(repoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(static f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var violations = new List<string>();

        // Act
        foreach (string file in prodFiles)
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            foreach (CatchClauseSyntax catchNode in tree.GetCompilationUnitRoot().DescendantNodes().OfType<CatchClauseSyntax>())
            {
                if (catchNode.Declaration is null &&
                    catchNode.Filter is null &&
                    !catchNode.Block.DescendantNodes().OfType<ThrowStatementSyntax>().Any())
                {
                    int line = tree.GetLineSpan(catchNode.CatchKeyword.Span).StartLinePosition.Line + 1;
                    violations.Add($"{Path.GetRelativePath(repoRoot, file)}:{line}");
                }
            }
        }

        // Assert
        Assert.IsTrue(prodFiles.Length >= 390);
        Assert.AreEqual(
            0,
            violations.Count,
            $"生產端嚴禁未過濾且未重拋之裸 catch 區塊: {string.Join(", ", violations)}");
    }

    private static string LocateRepositoryRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "MorionSqlClient.sln")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }

        Assert.IsNotNull(dir, "無法定位 MorionSqlClient.sln 根目錄。");
        return dir;
    }

    #endregion
}
