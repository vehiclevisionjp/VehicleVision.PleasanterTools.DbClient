namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class ViewQueryTests
{
    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "ILIKE", "%完了!%!_[x]!!%")]
    [InlineData(PleasanterDbms.SqlServer, "LIKE", "%完了!%!_![x]!!%")]
    [InlineData(PleasanterDbms.MySql, "LIKE", "%完了!%!_[x]!!%")]
    public void 文字列の検索値をパラメーターで渡す(PleasanterDbms dbms, string expectedOperator, string expectedValue)
    {
        var query = new ViewQuery(dbms, PleasanterTable.Results, new()
        {
            Filters = [new("ClassA", [new(PleasanterFilterOperator.Contains, "完了%_[x]!")])]
        });

        Assert.Contains($"{expectedOperator} @viewFilter0", query.FilterSql);
        Assert.DoesNotContain("完了", query.FilterSql);
        var parameter = Assert.Single(query.Parameters(TimeZoneInfo.Utc));
        Assert.Equal(expectedValue, parameter.Value);
    }

    [Fact]
    public void レコードごとに読取り権限が変わる列では一覧条件を拒否する()
    {
        const string settings = """
            {"GridColumns":["NumA"],"ReadColumnAccessControls":[{"ColumnName":"NumA","RecordUsers":["Owner"]}]}
            """;
        var query = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Results, new() { Sorts = [new("NumA")] });
        var access = new ColumnReadAccess(settings, 201, 0, "[]", 1);

        Assert.Throws<ArgumentException>(() => query.Authorize(settings, access));
    }

    [Fact]
    public void 指定されたソートの後ろに更新日時とレコードIDを追加する()
    {
        var query = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Issues, new()
        {
            Sorts = [new("CompletionTime"), new("Status", true)]
        });

        Assert.Contains("""r."UpdatedTime" AS "ViewSort2", r."IssueId" AS "ViewSort3" """.TrimEnd(), query.SortProjection);
        Assert.Equal("\"ViewSort0\" ASC, \"ViewSort1\" DESC, \"ViewSort2\" DESC, \"ViewSort3\" DESC", query.OrderBy);
    }
}
