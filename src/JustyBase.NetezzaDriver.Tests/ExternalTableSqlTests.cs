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
            "SELECT * FROM EXTERNAL 'C:\\data\\a.csv' USING (REMOTESOURCE 'jdbc') " +
            "DATAOBJECT('C:\\data\\b.csv')";

        var analysis = ExternalTableSql.Analyze(sql);

        Assert.True(analysis.AllowsTransfer);
        Assert.True(analysis.MatchesPath(@"C:\data\a.csv"));
        Assert.True(analysis.MatchesPath(@"C:\data\b.csv"));
    }

    [Fact]
    public void UnloadLogDirectory_IsMatchedOnlyWhenDeclared()
    {
        const string withLogDir =
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' " +
            "USING (REMOTESOURCE 'jdbc' LOGDIR 'C:\\data\\logs') AS SELECT 1";
        const string withoutLogDir =
            "CREATE EXTERNAL TABLE 'C:\\data\\target.dat' " +
            "USING (REMOTESOURCE 'jdbc') AS SELECT 1";

        var declared = ExternalTableSql.Analyze(withLogDir);
        var undeclared = ExternalTableSql.Analyze(withoutLogDir);

        Assert.True(declared.AllowsTransfer);
        Assert.True(declared.MatchesLogDirectory(@"C:\data\logs"));
        Assert.False(declared.MatchesLogDirectory(@"C:\data\other"));
        Assert.True(undeclared.AllowsTransfer);
        Assert.True(undeclared.MatchesLogDirectory(@"C:\anything\at\all"));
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
        Assert.True(analysis.MatchesPath(marker));
        Assert.False(analysis.MatchesPath(@"C:\data\file.csv"));
        Assert.True(analysis.MatchesLogDirectory(@"C:\anything"));
    }
}
