using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

/// <summary>
/// 驗證 ORM Source Generator 針對 <c>MSQL003</c>、<c>MSQL004</c>、<c>MSQL005</c> 與 <c>MSQL006</c> 之所有診斷分支。
/// </summary>
[TestClass]
public sealed partial class OrmSourceGeneratorDiagnosticsTests
{
    private static Diagnostic AssertSingleDiagnostic(ImmutableArray<Diagnostic> diags, string expectedId, DiagnosticSeverity expectedSeverity)
    {
        Diagnostic[] matches = diags.Where(d => d.Id == expectedId).ToArray();
        Assert.AreEqual(1, matches.Length, $"Expected exactly 1 '{expectedId}', got: [{string.Join(", ", diags.Select(d => d.Id))}]");
        Assert.AreEqual(expectedSeverity, matches[0].Severity);
        return matches[0];
    }

    #region MSQL003 (無法編譯期攔截警告)

    /// <summary>驗證呼叫端傳入開放式泛型結果型別參數 T 時應發出 MSQL003 警告。</summary>
    [TestMethod]
    public void Given_OpenGenericResultType_When_Generated_Then_ReportsMsql003Warning()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Task<List<T>> GetAllAsync<T>(SqlConnection conn)
                    => conn.QueryAsync<T>("SELECT 1");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic diag = AssertSingleDiagnostic(genDiags, "MSQL003", DiagnosticSeverity.Warning);
        StringAssert.Contains(diag.GetMessage(), "open generic");
    }

    /// <summary>驗證呼叫端傳入開放式泛型參數物件 TParam 時應發出 MSQL003 警告。</summary>
    [TestMethod]
    public void Given_OpenGenericParamType_When_Generated_Then_ReportsMsql003Warning()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Task<int> ExecAsync<TParam>(SqlConnection conn, TParam p)
                    => conn.ExecuteAsync("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic diag = AssertSingleDiagnostic(genDiags, "MSQL003", DiagnosticSeverity.Warning);
        StringAssert.Contains(diag.GetMessage(), "open generic");
    }

    /// <summary>驗證呼叫位於 Expression Tree Lambda 內而無法取得攔截位置時應發出 MSQL003 警告。</summary>
    [TestMethod]
    public void Given_InvocationInsideExpressionTree_When_Generated_Then_ReportsMsql003Warning()
    {
        // Arrange
        const string source = """
            using System;
            using System.Linq.Expressions;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Expression<Func<SqlConnection, Task<int>>> BuildExpr()
                    => c => c.ExecuteAsync("SELECT 1", null, null, null, null, default);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic diag = AssertSingleDiagnostic(genDiags, "MSQL003", DiagnosticSeverity.Warning);
        StringAssert.Contains(diag.GetMessage(), "cannot be intercepted");
    }

    #endregion

    #region MSQL004 (不支援或不可存取之參數型別)

    /// <summary>驗證參數靜態型別為不透明 object 時應回報 MSQL004 錯誤。</summary>
    [TestMethod]
    public void Given_OpaqueObjectParam_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn, object p)
                    => conn.ExecuteAsync("SELECT 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL004", DiagnosticSeverity.Error);
    }

    /// <summary>驗證參數型別為 file-local 類別時應回報 MSQL004 錯誤。</summary>
    [TestMethod]
    public void Given_FileLocalParamType_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            file sealed class FileParam { public int Id { get; set; } }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn)
                    => conn.ExecuteAsync("SELECT @Id", new FileParam());
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic diag = AssertSingleDiagnostic(genDiags, "MSQL004", DiagnosticSeverity.Error);
        StringAssert.Contains(diag.GetMessage(), "file-local");
    }

    /// <summary>驗證參數型別為私人巢狀類別時應回報 MSQL004 錯誤。</summary>
    [TestMethod]
    public void Given_PrivateNestedParamType_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                private sealed class HiddenParam { public int Id { get; set; } }

                public static Task<int> ExecAsync(SqlConnection conn)
                    => conn.ExecuteAsync("SELECT @Id", new HiddenParam());
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        Diagnostic diag = AssertSingleDiagnostic(genDiags, "MSQL004", DiagnosticSeverity.Error);
        StringAssert.Contains(diag.GetMessage(), "not accessible");
    }

    /// <summary>驗證直接傳入純量 int 作為參數物件時應回報 MSQL004 錯誤。</summary>
    [TestMethod]
    public void Given_PrimitiveIntAsParamObject_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn)
                    => conn.ExecuteAsync("SELECT 1", 42);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL004", DiagnosticSeverity.Error);
    }

    /// <summary>驗證參數類別內含有不支援成員型別（如 Version）時應回報 MSQL004 錯誤。</summary>
    [TestMethod]
    public void Given_ParamMemberWithUnsupportedType_When_Generated_Then_ReportsMsql004Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class BadParam { public Version? Ver { get; set; } }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn)
                    => conn.ExecuteAsync("SELECT 1", new BadParam());
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL004", DiagnosticSeverity.Error);
    }

    #endregion

    #region MSQL005 (不支援或不可存取之結果型別)

    /// <summary>驗證 ExecuteScalarAsync 指定非純量 POCO 時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_NonScalarResultInExecuteScalar_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class Dto { public int Id { get; set; } }

            public static class Repo
            {
                public static Task<Dto?> GetAsync(SqlConnection conn)
                    => conn.ExecuteScalarAsync<Dto>("SELECT 1");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 QueryAsync 使用私人巢狀結果型別時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_PrivateNestedResultType_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                private sealed class SecretDto { public int Id { get; set; } }

                public static Task<List<SecretDto>> GetAsync(SqlConnection conn)
                    => conn.QueryAsync<SecretDto>("SELECT 1 AS Id");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 QueryAsync 使用抽象結果類別時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_AbstractResultType_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public abstract class BaseDto { public int Id { get; set; } }

            public static class Repo
            {
                public static Task<List<BaseDto>> GetAsync(SqlConnection conn)
                    => conn.QueryAsync<BaseDto>("SELECT 1 AS Id");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 ValueTuple 結果內含不支援欄位型別時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_ValueTupleWithUnsupportedElement_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public static class Repo
            {
                public static Task<List<(int Id, Version Ver)>> GetAsync(SqlConnection conn)
                    => conn.QueryAsync<(int Id, Version Ver)>("SELECT 1, 2");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    /// <summary>驗證結果型別無可存取無參數或相容建構函式時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_ResultTypeWithoutUsableConstructor_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class UnconstructibleDto
            {
                private UnconstructibleDto() { }
                public UnconstructibleDto(Version unsupported) { }
            }

            public static class Repo
            {
                public static Task<List<UnconstructibleDto>> GetAsync(SqlConnection conn)
                    => conn.QueryAsync<UnconstructibleDto>("SELECT 1");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    /// <summary>驗證結果型別含有不支援型別之 required 屬性時應回報 MSQL005 錯誤。</summary>
    [TestMethod]
    public void Given_RequiredUnsupportedProperty_When_Generated_Then_ReportsMsql005Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class BadRequiredDto
            {
                public required Version Ver { get; init; }
            }

            public static class Repo
            {
                public static Task<List<BadRequiredDto>> GetAsync(SqlConnection conn)
                    => conn.QueryAsync<BadRequiredDto>("SELECT 1");
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL005", DiagnosticSeverity.Error);
    }

    #endregion
}
