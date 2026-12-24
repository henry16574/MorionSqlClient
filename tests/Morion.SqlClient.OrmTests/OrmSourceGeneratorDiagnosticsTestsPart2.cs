using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Morion.SqlClient.OrmTests;

public sealed partial class OrmSourceGeneratorDiagnosticsTests
{
    #region MSQL006 (無效 ORM 對應組態)

    /// <summary>驗證 [SqlMap] 套用於開放泛型型別時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlMapOnOpenGenericType_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class GenericBox<T>
            {
                public int Id { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 [SqlMap] 套用於 file-local 型別時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlMapOnFileLocalType_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            file sealed class FileMappedDto
            {
                public int Id { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 [SqlMap] 類別標記多個 [SqlConstructor] 時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_MultipleSqlConstructors_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class MultiCtorDto
            {
                [SqlConstructor] public MultiCtorDto() { }
                [SqlConstructor] public MultiCtorDto(int id) { }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 [SqlConstructor] 標記於私人建構函式時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_PrivateSqlConstructor_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class PrivateCtorDto
            {
                [SqlConstructor] private PrivateCtorDto(int id) { }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 [SqlConstructor] 含有不支援之參數型別時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlConstructorWithUnsupportedParam_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class BadCtorParamDto
            {
                [SqlConstructor] public BadCtorParamDto(Version ver) { }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 [SqlMap] 屬性同時標記 [SqlColumn] 與不支援型別時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_SqlColumnOnUnsupportedMemberType_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlMap]
            public sealed class BadColumnDto
            {
                [SqlColumn("V")]
                public Version? Ver { get; set; }
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 Output 參數設定於 init-only 屬性上時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_OutputDirectionOnInitOnlyProperty_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System.Data;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class ReadOnlyOutParam
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public int Result { get; init; }
            }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn, ReadOnlyOutParam p)
                    => conn.ExecuteAsync("SET @Result = 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證實值型別 struct 參數宣告 Output 方向時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_OutputDirectionOnStructParam_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System.Data;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public struct StructOutParam
            {
                [SqlParam(Direction = ParameterDirection.Output)]
                public int Result { get; set; }
            }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn, StructOutParam p)
                    => conn.ExecuteAsync("SET @Result = 1", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證 TVP 參數成員未指定 [SqlParam(TypeName = ...)] 時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_TvpParamWithoutTypeName_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            [SqlRowSource]
            public sealed class TvpItem { public int Id { get; set; } }

            public sealed class MissingTypeNameParam
            {
                public IEnumerable<TvpItem> Items { get; set; } = Array.Empty<TvpItem>();
            }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn, MissingTypeNameParam p)
                    => conn.ExecuteAsync("SELECT COUNT(*) FROM @Items", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    /// <summary>驗證巢狀 [SqlRowSource] 型別作為 TVP 元素時應回報 MSQL006 錯誤。</summary>
    [TestMethod]
    public void Given_NestedSqlRowSourceInTvpParam_When_Generated_Then_ReportsMsql006Error()
    {
        // Arrange
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            using Microsoft.Data.SqlClient;
            using Morion.SqlClient;

            namespace Sample;

            public sealed class Outer
            {
                [SqlRowSource]
                public sealed class NestedTvpItem { public int Id { get; set; } }
            }

            public sealed class NestedTvpParam
            {
                [SqlParam(TypeName = "dbo.NestedTvp")]
                public IEnumerable<Outer.NestedTvpItem> Items { get; set; } = Array.Empty<Outer.NestedTvpItem>();
            }

            public static class Repo
            {
                public static Task<int> ExecAsync(SqlConnection conn, NestedTvpParam p)
                    => conn.ExecuteAsync("SELECT COUNT(*) FROM @Items", p);
            }
            """;

        // Act
        (_, ImmutableArray<Diagnostic> genDiags, _) = OrmSourceGeneratorTests.RunOrmGenerator(source);

        // Assert
        AssertSingleDiagnostic(genDiags, "MSQL006", DiagnosticSeverity.Error);
    }

    #endregion
}
