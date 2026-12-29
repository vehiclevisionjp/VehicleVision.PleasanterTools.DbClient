namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class HistoryReadTests
{
    [Fact]
    public void 過去版の項目は現行と過去のレコードで許可された場合に限る()
    {
        const string settings = """
            {"ReadColumnAccessControls":[{"ColumnName":"Title","RecordUsers":["Owner","Manager"]},
                                         {"ColumnName":"ClassA","Users":[202],"RecordUsers":["Owner"]}]}
            """;
        var access = new ColumnReadAccess(settings, 202, 0, "[]", 1);

        Assert.True(access.Allows("Title", RecordUser.Owner, RecordUser.Manager));
        Assert.True(access.Allows("Title", RecordUser.Owner, RecordUser.Owner));
        Assert.False(access.Allows("Title", RecordUser.Owner, RecordUser.None));
        Assert.False(access.Allows("Title", RecordUser.None, RecordUser.Manager));
        Assert.True(access.Allows("ClassA", RecordUser.None, RecordUser.None));
    }

    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, '"', "LIMIT @take OFFSET @offset")]
    [InlineData(PleasanterDbms.SqlServer, '"', "OFFSET @offset ROWS FETCH NEXT @take ROWS ONLY")]
    [InlineData(PleasanterDbms.MySql, '`', "LIMIT @take OFFSET @offset")]
    public void 履歴を現行レコードの権限とサイトで絞り込んでからページを取得する(
        PleasanterDbms dbms, char quote, string paging)
    {
        var query = new ReadQuery(dbms, "Qualified.Schema", false);
        var history = query.ForHistory(PleasanterTable.Results, [], individual: true, PleasanterHistoryMode.History);
        var all = query.ForHistory(PleasanterTable.Issues, [], individual: false, PleasanterHistoryMode.NormalAndHistory);

        Assert.Contains($"{quote}ResultId{quote} = @record", history);
        Assert.Contains($"{quote}Qualified.Schema{quote}.{quote}Results_history{quote}", history);
        Assert.Contains($"r.{quote}SiteId{quote} = c.{quote}SiteId{quote}", history);
        Assert.Contains($"r.{quote}Ver{quote} < c.{quote}CurrentVer{quote}", history);
        Assert.Contains("EXISTS (SELECT 1 FROM readable_records)", history);
        Assert.DoesNotContain("UNION ALL", history);
        Assert.Contains("UNION ALL", all);
        Assert.Contains($"r.{quote}Ver{quote} = c.{quote}CurrentVer{quote}", all);
        Assert.Contains(paging, all);
        Assert.DoesNotContain("@after", all);
    }
}
