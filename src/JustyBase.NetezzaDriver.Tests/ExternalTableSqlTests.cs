namespace JustyBase.NetezzaDriver.Tests;

/// <summary>
/// Unit tests for the statement classifier that gates external-table
/// transfers. Only a fully parseable statement naming EXTERNAL together with
/// REMOTESOURCE may receive a transfer, and a server-named path must equal a
/// literal path from that statement.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ExternalTableSqlTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SELECT 1")]
    [InlineData("SELECT version()")]
    [InlineData("SELECT * FROM JUST_DATA.ADMIN.DIMDATE")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\file.csv'")]
    [InlineData("SELECT * FROM T USING (REMOTESOURCE 'jdbc')")]
    [InlineData("CREATE EXTERNAL TABLE 'C:\\data\\out.dat' AS SELECT 1")]
    public void OrdinaryAndIncompleteStatements_DoNotAllowTransfers(string? sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
        if (sql is null || !sql.Contains("EXTERNAL", StringComparison.OrdinalIgnoreCase))
            Assert.False(analysis.MatchesPath(@"C:\data\file.csv"));
    }

    [Fact]
    public void LoadStatement_AllowsTransferAndMatchesItsLiteralPath()
    {
        const string sql =
            "INSERT INTO TARGET SELECT * FROM EXTERNAL 'C:\\data\\source.csv' " +
            "USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR 'C:\\data\\logs')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\source.csv"));
        Assert.False(analysis.MatchesPath(@"C:\data\other.csv"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\data\logs"));
    }

    [Fact]
    public void CreateExternalTableStatement_AllowsTransferAndMatchesTargetPath()
    {
        const string sql =
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' " +
            "USING (REMOTESOURCE 'jdbc' DELIMITER '|') AS SELECT * FROM SRC";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\target.dat"));
        Assert.False(analysis.MatchesPath(@"C:\data\another.dat"));
    }

    [Fact]
    public void MultipleExternalPaths_AreAllAccepted()
    {
        const string sql =
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') " +
            "UNION ALL SELECT * FROM EXTERNAL 'C:\\data\\b.csv' USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\a.csv"));
        Assert.True(analysis.MatchesPath(@"C:\data\b.csv"));
        Assert.False(analysis.MatchesPath(@"C:\data\c.csv"));
    }

    [Fact]
    public void DataObjectLiteral_IsAcceptedAsAPath()
    {
        const string sql =
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' " +
            "USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\b.csv'))";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\a.csv"));
        Assert.True(analysis.MatchesLoadPath(@"C:\data\b.csv"));
        Assert.False(analysis.MatchesUnloadPath(@"C:\data\b.csv"));
    }

    [Theory]
    [InlineData("CREATE EXTERNAL TABLE demo_ext SAMEAS emp USING (REMOTESOURCE 'jdbc' DATAOBJECT('/tmp/demo.out') DELIMITER '|')")]
    [InlineData("CREATE EXTERNAL TABLE schema.demo_ext (ID INT, VAL VARCHAR(20)) USING (REMOTESOURCE 'jdbc' DATAOBJECT('/tmp/demo.out'))")]
    [InlineData("CREATE EXTERNAL TABLE \"S\".\"T\" SAMEAS \"EMP\" USING (DATAOBJECT('/tmp/demo.out') REMOTESOURCE 'jdbc')")]
    [InlineData("CREATE EXTERNAL TABLE export_name '/tmp/demo.out' USING (REMOTESOURCE 'jdbc') AS SELECT 1")]
    [InlineData("CREATE EXTERNAL TABLE db.schema.demo_ext (ID INT) USING (DATAOBJECT('/tmp/demo.out') REMOTESOURCE 'jdbc')")]
    public void CreateExternalTableIdentifierAndSameAsForms_AreSupported(string sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesUnloadPath("/tmp/demo.out"));
        Assert.False(analysis.MatchesLoadPath("/tmp/demo.out"));
    }

    [Fact]
    public void ImportWithOptionalNameBeforeLiteral_IsSupported()
    {
        var analysis = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL src_name '/tmp/in.csv' " +
            "USING (REMOTESOURCE 'jdbc' LOGDIR '/tmp/logs')");

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesLoadPath("/tmp/in.csv"));
        Assert.False(analysis.MatchesUnloadPath("/tmp/in.csv"));
        Assert.True(analysis.MatchesLogDirectory("/tmp/logs"));
    }

    [Theory]
    [InlineData("CREATE EXTERNAL TABLE t AS SELECT a FROM x JOIN y USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\secret.dat'))")]
    [InlineData("CREATE EXTERNAL TABLE t extra USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\secret.dat'))")]
    [InlineData("CREATE EXTERNAL TABLE t SAMEAS USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\secret.dat'))")]
    [InlineData("CREATE EXTERNAL TABLE t SAMEAS emp extra USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\secret.dat'))")]
    [InlineData("CREATE EXTERNAL TABLE t.x. USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\secret.dat'))")]
    public void MalformedCreateExternalTablePreamble_DoesNotAuthorizePaths(string sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesUnloadPath(@"C:\data\secret.dat"));
        Assert.False(analysis.MatchesPath(@"C:\data\secret.dat"));
    }

    [Theory]
    [InlineData("SELECT dataobject('C:\\data\\secret.dat') FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc')")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') AND dataobject('C:\\data\\secret.dat')")]
    [InlineData("SELECT * FROM T WHERE external = 'C:\\data\\a.csv' AND remotesource = 1")]
    [InlineData("SELECT dataobject('C:\\data\\secret.dat') FROM T WHERE external = 'x' AND remotesource = 'y'")]
    public void WordsAndFunctionsOutsideTheExternalClause_DoNotAuthorizePaths(string sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.MatchesPath(@"C:\data\secret.dat"));
        if (!sql.Contains("FROM EXTERNAL", StringComparison.OrdinalIgnoreCase))
        {
            Assert.False(analysis.AllowsTransfer);
            Assert.False(analysis.MatchesPath(@"C:\data\a.csv"));
        }
    }

    [Fact]
    public void NestedBlockComment_HidesEverythingInsideIt()
    {
        const string sql =
            "SELECT 1 /* outer /* inner */ FROM EXTERNAL 'C:\\data\\a.csv' " +
            "USING (REMOTESOURCE 'jdbc') */";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesPath(@"C:\data\a.csv"));
    }

    [Fact]
    public void UnterminatedNestedBlockComment_FailsClosed()
    {
        const string sql =
            "SELECT 1 /* /* */ SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesPath(@"C:\data\a.csv"));
    }

    [Fact]
    public void NestedBlockCommentBetweenTokens_IsIgnored()
    {
        const string sql =
            "SELECT * FROM /* outer /* inner */ still outer */ EXTERNAL 'C:\\data\\a.csv' " +
            "USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesLoadPath(@"C:\data\a.csv"));
    }

    [Fact]
    public void Direction_IsBoundToTheStatementKind()
    {
        var load = ExternalTableSql.Analyze(
            "INSERT INTO TARGET SELECT * FROM EXTERNAL 'C:\\data\\source.csv' USING (REMOTESOURCE 'jdbc')");
        var unload = ExternalTableSql.Analyze(
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' USING (REMOTESOURCE 'jdbc') AS SELECT 1");

        Assert.True(load.MatchesLoadPath(@"C:\data\source.csv"));
        Assert.False(load.MatchesUnloadPath(@"C:\data\source.csv"));
        Assert.False(unload.MatchesLoadPath(@"C:\data\target.dat"));
        Assert.True(unload.MatchesUnloadPath(@"C:\data\target.dat"));
    }

    [Fact]
    public void RemotesourceOutsideUsingOptions_DoesNotActivateTheConstruct()
    {
        var analysis = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' WHERE remotesource = 'jdbc'");

        Assert.False(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesPath(@"C:\data\a.csv"));
    }

    [Fact]
    public void LogDirectory_IsMatchedForBothImportAndExportConstructs()
    {
        const string exportWithLogDir =
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' " +
            "USING (REMOTESOURCE 'jdbc' LOGDIR 'C:\\data\\logs') AS SELECT 1";
        const string exportWithoutLogDir =
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' " +
            "USING (REMOTESOURCE 'jdbc') AS SELECT 1";
        const string importWithLogDir =
            "INSERT INTO TARGET SELECT * FROM EXTERNAL 'C:\\data\\source.csv' " +
            "USING (REMOTESOURCE 'jdbc' LOGDIR 'C:\\data\\logs')";
        const string importWithoutLogDir =
            "INSERT INTO TARGET SELECT * FROM EXTERNAL 'C:\\data\\source.csv' " +
            "USING (REMOTESOURCE 'jdbc')";

        var exportDeclared = ExternalTableSql.Analyze(exportWithLogDir);
        var exportUndeclared = ExternalTableSql.Analyze(exportWithoutLogDir);
        var importDeclared = ExternalTableSql.Analyze(importWithLogDir);
        var importUndeclared = ExternalTableSql.Analyze(importWithoutLogDir);

        Assert.True(exportDeclared.AllowsTransfer);
        Assert.True(exportDeclared.MatchesLogDirectory(@"C:\data\logs"));
        Assert.False(exportDeclared.MatchesLogDirectory(@"C:\data\other"));
        Assert.True(exportUndeclared.AllowsTransfer);
        Assert.False(exportUndeclared.MatchesLogDirectory(@"C:\data\logs"));
        Assert.False(exportUndeclared.MatchesLogDirectory(@"C:\anything\at\all"));
        Assert.False(exportUndeclared.MatchesLogDirectory(null));

        Assert.True(importDeclared.AllowsTransfer);
        Assert.True(importDeclared.MatchesLogDirectory(@"C:\data\logs"));
        Assert.False(importDeclared.MatchesLogDirectory(@"C:\data\other"));
        Assert.True(importUndeclared.AllowsTransfer);
        Assert.False(importUndeclared.MatchesLogDirectory(@"C:\anything\at\all"));
        Assert.False(importUndeclared.MatchesLogDirectory(null));
    }

    [Fact]
    public void MultipleLogDirectories_ResolveTheMatchingDeclaredEntry()
    {
        string first = Path.Combine("logs", "first");
        string second = Path.Combine("logs", "second");
        string sql =
            $"SELECT * FROM EXTERNAL 'C:\\data\\a.csv' " +
            $"USING (REMOTESOURCE 'jdbc' LOGDIR '{first}' LOGDIR '{second}')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.TryGetDeclaredLogDirectory(second, out string declaredSecond));
        Assert.Equal(second, declaredSecond);
        Assert.True(analysis.TryGetDeclaredLogDirectory(Path.GetFullPath(second), out string declaredNormalized));
        Assert.Equal(second, declaredNormalized);
        Assert.False(analysis.TryGetDeclaredLogDirectory(Path.Combine("logs", "third"), out _));
        Assert.False(analysis.TryGetDeclaredLogDirectory(null, out _));
    }

    [Fact]
    public void MissingOrUnparseableLogDirectories_NeverResolveADeclaredEntry()
    {
        var withoutLogDir = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc')");
        var unparseable = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc' LOGDIR 'C:\\logs') /* unterminated");

        Assert.False(withoutLogDir.TryGetDeclaredLogDirectory(@"C:\logs", out _));
        Assert.False(unparseable.TryGetDeclaredLogDirectory(@"C:\logs", out _));
    }

    [Fact]
    public void CreateTableAsSelectFromExternal_AuthorizesLoadPathAndLogDirectory()
    {
        const string sql =
            "CREATE TABLE DST AS SELECT * FROM EXTERNAL 'C:\\data\\source.csv' " +
            "(ID INT, VAL VARCHAR(20)) " +
            "USING (REMOTESOURCE 'jdbc' DELIMITER '|' LOGDIR 'C:\\data\\logs' MAXERRORS 10)";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesLoadPath(@"C:\data\source.csv"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\data\logs"));
        Assert.False(analysis.MatchesLogDirectory(@"C:\data\other"));
    }

    [Fact]
    public void CreateExternalTableWithIdentifierTargetAndDataObject_AuthorizesUnloadPath()
    {
        const string sql =
            "CREATE EXTERNAL TABLE MY_EXT " +
            "USING (REMOTESOURCE 'jdbc' DATAOBJECT('C:\\data\\out.dat') LOGDIR 'C:\\data\\logs') " +
            "AS SELECT 1";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesUnloadPath(@"C:\data\out.dat"));
        Assert.False(analysis.MatchesLoadPath(@"C:\data\out.dat"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\data\logs"));
    }

    [Fact]
    public void MixedCreateAndFromExternal_BindsPathsAndLogDirToTheirConstructs()
    {
        const string sql =
            "CREATE EXTERNAL TABLE 'C:\\data\\out.dat' " +
            "USING (REMOTESOURCE 'jdbc' LOGDIR 'C:\\data\\logs') AS " +
            "SELECT * FROM EXTERNAL 'C:\\data\\in.csv' USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesLoadPath(@"C:\data\in.csv"));
        Assert.False(analysis.MatchesUnloadPath(@"C:\data\in.csv"));
        Assert.True(analysis.MatchesUnloadPath(@"C:\data\out.dat"));
        Assert.False(analysis.MatchesLoadPath(@"C:\data\out.dat"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\data\logs"));
    }

    [Fact]
    public void LogDir_AcceptsBareAndEqualsForms()
    {
        var bare = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc' LOGDIR C:\\logs\\nz)");
        var equals = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc' LOGDIR = '/var/log/nz')");

        Assert.True(bare.MatchesLogDirectory(@"C:\logs\nz"));
        Assert.False(bare.MatchesLogDirectory(@"C:\logs\other"));
        Assert.True(equals.MatchesLogDirectory("/var/log/nz"));
        Assert.False(equals.MatchesLogDirectory("/var/log/other"));
    }

    [Fact]
    public void EscapedQuoteInLiteral_IsDecoded()
    {
        const string sql =
            "SELECT * FROM EXTERNAL 'C:\\data\\it''s.csv' USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\it's.csv"));
        Assert.False(analysis.MatchesPath(@"C:\data\its.csv"));
    }

    [Fact]
    public void PathNormalization_MatchesEquivalentForms()
    {
        string declared = Path.Combine("nested", "..", "file.dat");
        string normalized = Path.GetFullPath("file.dat");
        string sql = $"SELECT * FROM EXTERNAL '{declared.Replace("'", "''", StringComparison.Ordinal)}' USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(normalized));
        Assert.True(analysis.MatchesPath(declared));
        Assert.False(analysis.MatchesPath(Path.GetFullPath("other.dat")));
    }

    [Fact]
    public void PathMatching_DoesNotAcceptPrefixOrTrailingText()
    {
        var analysis = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc')");

        Assert.False(analysis.MatchesPath(@"C:\data\a.csv.bak"));
        Assert.False(analysis.MatchesPath(@"C:\data\a.csv\x"));
        Assert.False(analysis.MatchesPath(@"C:\data\"));
        Assert.False(analysis.MatchesPath(""));
    }

    [Fact]
    public void PathMatching_FollowsPlatformCaseRules()
    {
        var analysis = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL 'C:\\Data\\File.CSV' USING (REMOTESOURCE 'jdbc')");

        bool expected = OperatingSystem.IsWindows();
        Assert.Equal(expected, analysis.MatchesPath(@"C:\data\file.csv"));
    }

    [Fact]
    public void MissingPathLiteral_AllowsNoServerPath()
    {
        var analysis = ExternalTableSql.Analyze(
            "SELECT * FROM EXTERNAL source USING (REMOTESOURCE 'jdbc')");

        Assert.True(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesPath("source"));
        Assert.False(analysis.MatchesPath(""));
    }

    [Theory]
    [InlineData("SELECT 'REMOTESOURCE' FROM EXTERNAL 'C:\\data\\a.csv'")]
    [InlineData("SELECT 'EXTERNAL' FROM T USING (REMOTESOURCE 'jdbc')")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' -- REMOTESOURCE 'jdbc'")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' /* REMOTESOURCE 'jdbc' */")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (\"REMOTESOURCE\" 'jdbc')")]
    [InlineData("SELECT $$REMOTESOURCE$$ FROM EXTERNAL 'C:\\data\\a.csv'")]
    public void WordsInsideLiteralsIdentifiersAndComments_DoNotEnableTransfers(string sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
    }

    [Theory]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') /* unterminated")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') 'unterminated")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') \"unterminated")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') $tag$unterminated")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc'")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING REMOTESOURCE 'jdbc'")]
    [InlineData("SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (DELIMITER '|')")]
    public void UnterminatedConstructs_FailClosed(string sql)
    {
        var analysis = ExternalTableSql.Analyze(sql);

        Assert.False(analysis.AllowsTransfer);
        Assert.False(analysis.MatchesPath(@"C:\data\a.csv"));
    }

    [Fact]
    public void CommentsBetweenTokens_AreIgnoredWithoutBreakingTheStatement()
    {
        const string sql =
            "SELECT * FROM /* c1 */ EXTERNAL 'C:\\data\\a.csv' -- c2\n" +
            "USING (REMOTESOURCE 'jdbc' /* c3 */ LOGDIR 'C:\\logs')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\a.csv"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\logs"));
    }

    [Fact]
    public void DollarQuotedLiteral_IsDecodedAsAStringToken()
    {
        const string sql =
            "SELECT * FROM EXTERNAL $tag$C:\\data\\dollar.csv$tag$ USING (REMOTESOURCE 'jdbc')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\dollar.csv"));
    }

    [Fact]
    public void BulkInsertMarker_IsMatchedAsTheOnlyPath()
    {
        const string marker = "NZ_BULK_0123456789abcdef0123456789abcdef";
        string sql =
            $"INSERT INTO TARGET SELECT c0, c1 FROM EXTERNAL '{marker}' (c0 int, c1 varchar(10)) " +
            "USING (REMOTESOURCE 'jdbc' DELIMITER '\\t')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesLoadPath(marker));
        Assert.False(analysis.MatchesPath(@"C:\data\file.csv"));
        Assert.False(analysis.MatchesLogDirectory(@"C:\anything"));
    }
}
