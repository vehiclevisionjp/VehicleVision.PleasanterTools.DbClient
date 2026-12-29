namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ReadQueryTests
{
    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "COUNT", '"')]
    [InlineData(PleasanterDbms.SqlServer, "COUNT_BIG", '"')]
    [InlineData(PleasanterDbms.MySql, "COUNT", '`')]
    public void 件数を要求したときだけページ位置を除いた同じ条件でレコードを数える(
        PleasanterDbms dbms, string count, char quote)
    {
        var query = new ReadQuery(dbms, null, readDatabaseTimeZone: true);
        var view = new ViewQuery(dbms, PleasanterTable.Results, new()
        {
            Filters = [new("ClassA", [new(PleasanterFilterOperator.Equal, "対象")])]
        });

        Assert.DoesNotContain($"{count}(DISTINCT", query.For(PleasanterTable.Results));
        Assert.DoesNotContain($"{count}(DISTINCT", query.ForView(PleasanterTable.Results, [], view));

        var columns = $"r.{quote}ResultId{quote}";
        var sql = query.ForView(PleasanterTable.Results, [], view, includeTotalCount: true);
        var start = sql.IndexOf($"{count}(DISTINCT {columns})", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = sql.IndexOf(", page AS (", start, StringComparison.Ordinal);
        var aggregate = sql[start..end];

        Assert.Contains($"(sa.{quote}PermissionMask{quote} & 1) = 1", aggregate);
        Assert.Contains("EXISTS (SELECT 1 FROM view_current)", aggregate);
        Assert.Contains("@viewFilter0", aggregate);
        Assert.DoesNotContain("@after", aggregate);
        Assert.DoesNotContain("@offset", aggregate);
        Assert.DoesNotContain("@take", aggregate);
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, PleasanterTable.Results, "ResultId")]
    [InlineData(PleasanterDbms.SqlServer, PleasanterTable.Issues, "IssueId")]
    [InlineData(PleasanterDbms.MySql, PleasanterTable.Results, "ResultId")]
    public void レコード単位の許可は対象レコードの個別取得だけで使う(
        PleasanterDbms dbms, PleasanterTable table, string id)
    {
        var query = new ReadQuery(dbms, null, readDatabaseTimeZone: true);
        var quote = dbms == PleasanterDbms.MySql ? '`' : '"';
        var recordId = $"r.{quote}{id}{quote}";

        var list = query.For(table);
        var single = query.ForRecord(table, []);

        Assert.Contains($"{recordId} > @after AND (sa.{quote}PermissionMask{quote} & 1) = 1", list);
        Assert.DoesNotContain($"a.{quote}ReferenceId{quote} = {recordId}", list);
        Assert.Contains($"{recordId} = @record", single);
        Assert.Contains($"a.{quote}ReferenceId{quote} = {recordId}", single);
        Assert.Contains($"r.{quote}SiteId{quote} = t.{quote}SiteId{quote}", single);
    }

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
