// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證公開資料分類模型（DataClassification）、驗證例外／初始器（SqlAuthentication*）、
/// 認證封裝（SqlCredential、SspiAuthenticationParameters）及公開列舉（RegisteredApplication、SqlConnectionOverrides）之正反面契約。
/// </summary>
[TestClass]
public sealed class PublicSurfaceDataClassificationAndAuthTests
{
    private sealed class TestableAuthenticationInitializer : SqlAuthenticationInitializer
    {
        private readonly bool _failOnInit;

        public TestableAuthenticationInitializer(bool failOnInit)
        {
            _failOnInit = failOnInit;
        }

        public int InitializeCallCount { get; private set; }

        public override void Initialize()
        {
            InitializeCallCount++;
            if (_failOnInit)
            {
                throw new InvalidOperationException("Initializer fault.");
            }
        }
    }

    private sealed class TestableAuthenticationProviderException : SqlAuthenticationProviderException
    {
        public TestableAuthenticationProviderException(string message, Exception? causedBy = null)
            : base(message, causedBy)
        {
        }

        public TestableAuthenticationProviderException(
            SqlAuthenticationMethod method,
            string failureCode,
            bool shouldRetry,
            int retryPeriod,
            string message,
            Exception? causedBy = null)
            : base(method, failureCode, shouldRetry, retryPeriod, message, causedBy)
        {
        }
    }

    #region DataClassification (Label / InformationType / SensitivityProperty / ColumnSensitivity / SensitivityClassification / SensitivityRank)

    /// <summary>
    /// 測試資料分類標籤、資訊類型、欄位敏感度與整批敏感度分類建構後，唯讀集合與等級皆精確保留（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidLabelsInfoTypesAndColumns_When_ConstructingSensitivityClassification_Then_ExposesExpectedReadOnlyHierarchy()
    {
        // Arrange
        var label = new Label("Confidential", "LBL-01");
        var infoType = new InformationType("Financial", "INF-09");
        var prop = new SensitivityProperty(label, infoType, SensitivityRank.CRITICAL);
        var colSensitivity = new ColumnSensitivity(new List<SensitivityProperty> { prop });

        // Act
        var classification = new SensitivityClassification(
            new List<Label> { label },
            new List<InformationType> { infoType },
            new List<ColumnSensitivity> { colSensitivity },
            SensitivityRank.CRITICAL);

        // Assert
        Assert.AreEqual("Confidential", classification.Labels[0].Name);
        Assert.AreEqual("LBL-01", classification.Labels[0].Id);
        Assert.AreEqual("Financial", classification.InformationTypes[0].Name);
        Assert.AreEqual("INF-09", classification.InformationTypes[0].Id);
        Assert.AreEqual(SensitivityRank.CRITICAL, classification.SensitivityRank);
        Assert.AreEqual(1, classification.ColumnSensitivities.Count);
        Assert.AreSame(prop, classification.ColumnSensitivities[0].SensitivityProperties[0]);
        Assert.AreEqual(SensitivityRank.CRITICAL, prop.SensitivityRank);
    }

    /// <summary>
    /// 測試當傳入空集合時退回 NOT_DEFINED 與空唯讀集合，而傳入 null 清單時立即拋出 ArgumentNullException（反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_DefaultRankEmptyListsAndNullList_When_ConstructingSensitivityModels_Then_DefaultsEmptyAndRejectsNullList()
    {
        // Arrange
        var emptyLabel = new Label(string.Empty, string.Empty);
        var emptyInfo = new InformationType(string.Empty, string.Empty);

        // Act
        var defaultProp = new SensitivityProperty(emptyLabel, emptyInfo);
        var emptyClassification = new SensitivityClassification(
            Array.Empty<Label>(),
            Array.Empty<InformationType>(),
            Array.Empty<ColumnSensitivity>());

        // Assert
        Assert.AreEqual(SensitivityRank.NOT_DEFINED, defaultProp.SensitivityRank);
        Assert.AreEqual(-1, (int)SensitivityRank.NOT_DEFINED);
        Assert.AreEqual(0, (int)SensitivityRank.NONE);
        Assert.AreEqual(40, (int)SensitivityRank.CRITICAL);
        Assert.AreEqual(0, emptyClassification.Labels.Count);
        Assert.AreEqual(0, emptyClassification.InformationTypes.Count);
        Assert.AreEqual(0, emptyClassification.ColumnSensitivities.Count);
        Assert.AreEqual(SensitivityRank.NOT_DEFINED, emptyClassification.SensitivityRank);
        Assert.ThrowsException<ArgumentNullException>(() => new SensitivityClassification(null!, Array.Empty<InformationType>(), Array.Empty<ColumnSensitivity>()));
    }

    #endregion

    #region SqlCredential & SspiAuthenticationParameters

    /// <summary>
    /// 測試使用唯讀 SecureString 與有效使用者識別碼建立 SqlCredential 時，應成功保留 UserId 與 Password（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_ValidUserIdAndReadOnlySecureString_When_ConstructingSqlCredential_Then_PreservesUserIdAndPassword()
    {
        // Arrange
        using var secret = new SecureString();
        secret.AppendChar('S');
        secret.AppendChar('3');
        secret.AppendChar('c');
        secret.MakeReadOnly();

        // Act
        var credential = new SqlCredential("app_svc_user", secret);

        // Assert
        Assert.AreEqual("app_svc_user", credential.UserId);
        Assert.AreSame(secret, credential.Password);
    }

    /// <summary>
    /// 測試當 SecureString 未設為唯讀、參數為 null 或超過 128 字元上限時，SqlCredential 應立即拋出對應例外（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_MutableOrNullPasswordOrOversizedUserId_When_ConstructingSqlCredential_Then_ThrowsExpectedException()
    {
        // Arrange
        using var mutableSecret = new SecureString();
        mutableSecret.AppendChar('X');
        using var readOnlySecret = new SecureString();
        readOnlySecret.AppendChar('Y');
        readOnlySecret.MakeReadOnly();
        string oversizedUser = new('u', 129);

        // Act & Assert
        Assert.ThrowsException<ArgumentNullException>(() => new SqlCredential(null!, readOnlySecret));
        Assert.ThrowsException<ArgumentNullException>(() => new SqlCredential("valid", null!));
        Assert.ThrowsException<ArgumentException>(() => new SqlCredential("valid", mutableSecret));
        Assert.ThrowsException<ArgumentException>(() => new SqlCredential(oversizedUser, readOnlySecret));
    }

    /// <summary>
    /// 測試 SspiAuthenticationParameters 在完整欄位與選用預設 null 欄位下皆能正確封裝認證參數（正反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_FullAndMinimalArguments_When_ConstructingSspiAuthenticationParameters_Then_PopulatesPropertiesAccurately()
    {
        // Arrange
        const string server = "sqlhost.contoso.local";
        const string spn = "MSSQLSvc/sqlhost.contoso.local:1433";

        // Act
        var full = new SspiAuthenticationParameters(server, spn, "kerbUser", "AppDb", "Secret!");
        var minimal = new SspiAuthenticationParameters(server, spn);

        // Assert
        Assert.AreEqual(server, full.ServerName);
        Assert.AreEqual(spn, full.Resource);
        Assert.AreEqual("kerbUser", full.UserId);
        Assert.AreEqual("AppDb", full.DatabaseName);
        Assert.AreEqual("Secret!", full.Password);
        Assert.IsNull(minimal.UserId);
        Assert.IsNull(minimal.DatabaseName);
        Assert.IsNull(minimal.Password);
    }

    #endregion

    #region SqlAuthenticationInitializer, SqlAuthenticationProviderException & Public Enums

    /// <summary>
    /// 測試 SqlAuthenticationInitializer 衍生實作於正常初始化與失敗路徑下的行為（正反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_CustomAuthenticationInitializer_When_InitializeCalledOnHealthyAndFaultingInstances_Then_TracksCallsAndPropagatesFault()
    {
        // Arrange
        var healthy = new TestableAuthenticationInitializer(failOnInit: false);
        var faulting = new TestableAuthenticationInitializer(failOnInit: true);

        // Act
        healthy.Initialize();

        // Assert
        Assert.AreEqual(1, healthy.InitializeCallCount);
        Assert.ThrowsException<InvalidOperationException>(() => faulting.Initialize());
        Assert.AreEqual(1, faulting.InitializeCallCount);
    }

    /// <summary>
    /// 測試 SqlAuthenticationProviderException 於可重試正週期下保留 RetryPeriod 與格式化字串（正面測試）。
    /// </summary>
    [TestMethod]
    public void Given_RetryableAuthFailureWithPositivePeriod_When_ConstructingProviderException_Then_ExposesMetadataAndFormattedToString()
    {
        // Arrange
        var inner = new TimeoutException("Token endpoint timed out.");

        // Act
        var ex = new TestableAuthenticationProviderException(
            SqlAuthenticationMethod.ActiveDirectoryInteractive,
            failureCode: "AADSTS50059",
            shouldRetry: true,
            retryPeriod: 15,
            message: "Transient token error.",
            causedBy: inner);
        string text = ex.ToString();

        // Assert
        Assert.AreEqual(SqlAuthenticationMethod.ActiveDirectoryInteractive, ex.Method);
        Assert.AreEqual("AADSTS50059", ex.FailureCode);
        Assert.IsTrue(ex.ShouldRetry);
        Assert.AreEqual(15, ex.RetryPeriod);
        Assert.AreSame(inner, ex.InnerException);
        StringAssert.Contains(text, "FailureCode=AADSTS50059");
        StringAssert.Contains(text, "RetryPeriod=15");
    }

    /// <summary>
    /// 測試 SqlAuthenticationProviderException 於預設建構子或負數 RetryPeriod / shouldRetry=false 時將 RetryPeriod 夾限歸零（反面測試）。
    /// </summary>
    [TestMethod]
    public void Given_NonRetryableOrNegativeRetryPeriod_When_ConstructingProviderException_Then_ClampsRetryPeriodToZeroAndDefaultsUnknown()
    {
        // Arrange & Act
        var basic = new TestableAuthenticationProviderException("Unknown auth error.");
        var negativePeriod = new TestableAuthenticationProviderException(
            SqlAuthenticationMethod.ActiveDirectoryDefault,
            failureCode: "ERR_DENIED",
            shouldRetry: true,
            retryPeriod: -30,
            message: "Negative period.");
        var disabledRetry = new TestableAuthenticationProviderException(
            SqlAuthenticationMethod.ActiveDirectoryServicePrincipal,
            failureCode: "ERR_FATAL",
            shouldRetry: false,
            retryPeriod: 60,
            message: "No retry.");

        // Assert
        Assert.AreEqual(SqlAuthenticationMethod.NotSpecified, basic.Method);
        Assert.AreEqual("Unknown", basic.FailureCode);
        Assert.IsFalse(basic.ShouldRetry);
        Assert.AreEqual(0, basic.RetryPeriod);
        Assert.AreEqual(0, negativePeriod.RetryPeriod);
        Assert.AreEqual(0, disabledRetry.RetryPeriod);
    }

    /// <summary>
    /// 測試 RegisteredApplication 與 SqlConnectionOverrides 列舉常數值及旗標組合語意與公開契約完全一致（正反面邊界測試）。
    /// </summary>
    [TestMethod]
    public void Given_RegisteredApplicationAndConnectionOverridesEnums_When_InspectingValuesAndFlags_Then_MatchesPublicWireContract()
    {
        // Arrange
        SqlConnectionOverrides combined = SqlConnectionOverrides.None | SqlConnectionOverrides.OpenWithoutRetry;

        // Act
        bool hasOpenWithoutRetry = combined.HasFlag(SqlConnectionOverrides.OpenWithoutRetry);
        bool isDefinedOutOfBounds = Enum.IsDefined(typeof(RegisteredApplication), (ushort)999);

        // Assert
        Assert.IsTrue(hasOpenWithoutRetry);
        Assert.AreEqual(0, (int)SqlConnectionOverrides.None);
        Assert.AreEqual(1, (int)SqlConnectionOverrides.OpenWithoutRetry);
        Assert.AreEqual((ushort)0, (ushort)RegisteredApplication.Unknown);
        Assert.AreEqual((ushort)1, (ushort)RegisteredApplication.EntityFrameworkCore);
        Assert.AreEqual((ushort)2, (ushort)RegisteredApplication.SemanticKernel);
        Assert.AreEqual((ushort)13, (ushort)RegisteredApplication.DataApiBuilder);
        Assert.IsFalse(isDefinedOutOfBounds);
    }

    #endregion
}
