namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class SavedQuickFiltersTests
{
    [Theory]
    [InlineData(PleasanterDbms.PostgreSql, "EXTRACT(EPOCH", "CURRENT_TIMESTAMP")]
    [InlineData(PleasanterDbms.SqlServer, "DATEDIFF(second", "GETDATE()")]
    [InlineData(PleasanterDbms.MySql, "TIMEDIFF(", "CURRENT_TIMESTAMP(3)")]
    public void 簡易フィルタと否定を通常の列条件に追加する(PleasanterDbms dbms, string elapsed, string clock)
    {
        const string settings = """
            {"GridColumns":["IssueId"],"UseNegativeFilters":true,"Views":[{"Id":1,"Incomplete":true,
             "Own":true,"Delay":true,"Overdue":true,"NearCompletionTime":true,
             "ColumnFilterNegatives":["ViewFilters_Own","ViewFilters_Delay","ViewFilters_NearCompletionTime"],
             "ColumnFilterHash":{"Status":[100]}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 1, 201, 0, "[]", "UTC",
            new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero), quickFilterOptions: new() { CompletionCode = 800 }));
        var query = new ViewQuery(dbms, PleasanterTable.Issues, saved.Query);
        Assert.Contains("""r."Status" = @viewFilter0""", query.FilterSql);
        Assert.Contains("""r."Status" < @quickCompletionCode""", query.FilterSql);
        Assert.Contains("""r."Manager" <> @quickUser AND r."Owner" <> @quickUser""", query.FilterSql);
        Assert.Contains("""r."CompletionTime" NOT BETWEEN @quickNearStart AND @quickNearEnd""", query.FilterSql);
        Assert.Contains("""r."Status" >= @quickCompletionCode OR r."ProgressRate" >=""", query.FilterSql);
        Assert.Contains($"""r."Status" < @quickCompletionCode AND r."CompletionTime" < {clock}""", query.FilterSql);
        Assert.Contains(elapsed, query.FilterSql);
        var parameters = query.Parameters(TimeZoneInfo.Utc).ToDictionary(item => item.Name, item => item.Value);
        Assert.Equal(800, parameters["@quickCompletionCode"]);
        Assert.Equal(201, parameters["@quickUser"]);
    }

    [Theory]
    [InlineData("Asia/Tokyo", 31, 2)]
    [InlineData("America/Los_Angeles", 30, 1)]
    public void 日付の境界には利用者の暦日とサイトの日数を使う(string userZone, int december, int january)
    {
        const string settings = """
            {"GridColumns":["IssueId"],"NearCompletionTimeBeforeDays":1,"NearCompletionTimeAfterDays":0,
             "Views":[{"Id":1,"NearCompletionTime":true}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 1, 201, 0, "[]", userZone,
            new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero)));
        var view = Assert.IsType<SavedQuickFilters>(saved.Query.QuickFilters);
        var range = view.NearCompletion!.Value;
        Assert.Equal(new DateTime(2026, 12, december), range.Start);
        Assert.Equal(new DateTime(2027, 1, january).AddMilliseconds(-3), range.End);
    }

    [Theory]
    [InlineData("Owner", "Own")]
    [InlineData("Status", "Incomplete")]
    [InlineData("CompletionTime", "Overdue")]
    [InlineData("CreatedTime", "Delay")]
    public void 簡易フィルタにも項目の閲覧権限を適用する(string protectedColumn, string filter)
    {
        var settings = $$"""
            {"GridColumns":["IssueId"],"ReadColumnAccessControls":[{"ColumnName":"{{protectedColumn}}","Users":[201]}],
             "Views":[{"Id":1,"{{filter}}":true}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 1, 202, 0, "[]", "UTC"));
        var view = new ViewQuery(PleasanterDbms.PostgreSql, PleasanterTable.Issues, saved.Query);
        Assert.Throws<ArgumentException>(() => view.Authorize(settings, new(settings, 202, 0, "[]", 1), saved.Grid));
    }

    [Fact]
    public void 結果テーブルには期限の簡易フィルタを適用しない()
    {
        const string settings = """{"GridColumns":["ResultId"],"Views":[{"Id":1,"NearCompletionTime":true,"Delay":true,"Overdue":true}]}""";
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 1, 201, 0, "[]", ""));
        Assert.Null(saved.Query.QuickFilters);
    }
}
