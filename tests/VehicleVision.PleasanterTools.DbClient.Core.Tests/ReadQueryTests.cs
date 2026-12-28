namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ReadQueryTests
{
    [Theory]
    [InlineData(PleasanterTable.Results, "Results")]
    [InlineData(PleasanterTable.Issues, "Issues")]
    public void PostgreSqlのドット付きスキーマを単一の識別子にする(PleasanterTable table, string name)
    {
        var query = new ReadQuery(PleasanterDbms.PostgreSql, "Implem.Pleasanter", readDatabaseTimeZone: true);

        Assert.Equal("Implem.Pleasanter", query.Schema);
        Assert.Contains($"\"Implem.Pleasanter\".\"{name}\"", query.For(table));
    }

    [Theory]
    [InlineData("bad schema")]
    [InlineData("bad\"schema")]
    [InlineData("bad`schema")]
    public void 引用符や空白を含むスキーマ名を拒否する(string schema)
    {
        Assert.Throws<ArgumentException>(() => new ReadQuery(PleasanterDbms.PostgreSql, schema, true));
    }

    [Theory]
    [InlineData(PleasanterTable.Issues)]
    [InlineData(PleasanterTable.Results)]
    public void SqlServerの検索バッチは接続の引用符設定を使う(PleasanterTable table)
    {
        var query = new ReadQuery(PleasanterDbms.SqlServer, null, readDatabaseTimeZone: true);
        var sql = query.For(table, [ExtendedColumn.Parse("NumA")]);

        Assert.DoesNotContain("SET QUOTED_IDENTIFIER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("is_read_committed_snapshot_on = 1", sql);
        Assert.Contains("SET TRANSACTION ISOLATION LEVEL READ COMMITTED", sql);
    }
}
