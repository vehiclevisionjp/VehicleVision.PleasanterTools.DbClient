namespace VehicleVision.PleasanterTools.DbClient.Core.Tests;

public sealed class SavedViewTests
{
    [Theory]
    [InlineData(12, 0, "[]", true)]
    [InlineData(21, 7, "[]", true)]
    [InlineData(21, 0, "[5]", true)]
    [InlineData(21, 0, "[]", false)]
    public void 保存済みビューの利用者と組織とグループを照合する(int user, int dept, string groups, bool allowed)
    {
        const string settings = """
            {"GridColumns":["ResultId","Title"],"Views":[{"Id":2,"GridColumns":["NumA"],
                "Users":[12],"Depts":[7],"Groups":[5],"ColumnSorterHash":{"NumA":"desc"}}]}
            """;
        var saved = SavedView.Load(settings, PleasanterTable.Results, 2, user, dept, groups, "UTC");
        Assert.Equal(allowed, saved is not null);
        if (saved is not null)
        {
            Assert.Equal("NumA", Assert.Single(saved.Grid));
            Assert.True(Assert.Single(saved.Query.Sorts).Descending);
        }
    }

    [Fact]
    public void 保存済みビューに表示列がなければサイトの一覧項目を使う()
    {
        const string settings = """{"GridColumns":["ResultId","Title","Status"],"Views":[{"Id":2}]}""";
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Results, 2, 12, 0, "[]", "UTC"));

        Assert.True(saved.Grid.SetEquals(["ResultId", "Title", "Status"]));
        Assert.Equal("Status", Assert.Single(saved.Fields).Name);
        Assert.Null(SavedView.Load(settings, PleasanterTable.Results, 3, 12, 0, "[]", "UTC"));
    }

    [Fact]
    public void 日付条件の固定日時を利用者のタイムゾーンとして扱う()
    {
        const string settings = """
            {"GridColumns":["IssueId"],"Views":[{"Id":3,
                "ColumnFilterHash":{"CompletionTime":"[\"2026/12/22 04:30:00,2026/12/22 10:00:00\"]"}}]}
            """;
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 3, 12, 0, "[]", "Asia/Tokyo"));
        var condition = Assert.Single(Assert.Single(saved.Query.Filters).AnyOf);

        Assert.Equal(PleasanterFilterOperator.Between, condition.Operator);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 4, 30, 0, TimeSpan.FromHours(9)), condition.Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.FromHours(9)), condition.UpperValue);
    }

    [Fact]
    public void 未対応のフィルタを外して取得することを防ぐ()
    {
        const string settings = """{"Views":[{"Id":2,"Search":"テスト"}]}""";

        Assert.Throws<NotSupportedException>(() => SavedView.Load(settings, PleasanterTable.Results, 2, 12, 0, "[]", "UTC"));
    }

    [Theory]
    [InlineData("Today", "Asia/Tokyo", "2026-12-31T15:00:00Z", "2027-01-01T14:59:59Z")]
    [InlineData("Today", "America/Los_Angeles", "2026-12-31T08:00:00Z", "2027-01-01T07:59:59Z")]
    [InlineData("ThisMonth", "America/Los_Angeles", "2026-12-01T08:00:00Z", "2027-01-01T07:59:59Z")]
    [InlineData("ThisMonth", "Asia/Tokyo", "2026-12-31T15:00:00Z", "2027-01-31T14:59:59Z")]
    [InlineData("ThisYear", "America/Los_Angeles", "2026-01-01T08:00:00Z", "2027-01-01T07:59:59Z")]
    public void 年末年始でも利用者の暦で相対日付の範囲を決める(string value, string zone, string lower, string upper)
    {
        var now = new DateTimeOffset(2027, 1, 1, 2, 0, 0, TimeSpan.Zero);
        var condition = RelativeCondition("DateA", value, zone, now);

        Assert.Equal(PleasanterFilterOperator.Between, condition.Operator);
        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    [Theory]
    [InlineData("2026-03-08T17:00:00Z", "2026-03-08T05:00:00Z", "2026-03-09T03:59:59Z")]
    [InlineData("2026-11-01T17:00:00Z", "2026-11-01T04:00:00Z", "2026-11-02T04:59:59Z")]
    public void 夏時間の切替日も両端の時刻を個別に変換する(string now, string lower, string upper)
    {
        var condition = RelativeCondition("DateA", "Today", "America/New_York", Instant(now));

        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    [Theory]
    [InlineData("Ymd", "2026-03-09T04:00:00Z", "2026-03-10T03:59:58Z")]
    [InlineData("Ymdhm", "2026-03-08T05:00:00Z", "2026-03-09T03:59:58Z")]
    public void 完了日時の日付入力設定と期間末の設定を反映する(string format, string lower, string upper)
    {
        var condition = RelativeCondition("CompletionTime", "Today", "America/New_York",
            Instant("2026-03-08T17:00:00Z"), format, minimumTimeMilliseconds: 1001);

        Assert.Equal(Instant(lower), condition.Value);
        Assert.Equal(Instant(upper), condition.UpperValue);
    }

    private static PleasanterFilterValue RelativeCondition(string column, string value, string zone, DateTimeOffset now,
        string editorFormat = "Ymdhm", int minimumTimeMilliseconds = 3)
    {
        var settings = System.Text.Json.JsonSerializer.Serialize(new
        {
            GridColumns = new[] { "IssueId", column },
            Views = new[] { new { Id = 1, ColumnFilterHash = new Dictionary<string, string[]> { [column] = [value] } } },
            Columns = new[] { new { ColumnName = column, EditorFormat = editorFormat } }
        });
        var saved = Assert.IsType<SavedView>(SavedView.Load(settings, PleasanterTable.Issues, 1, 12, 0,
            "[]", zone, now, minimumTimeMilliseconds));
        return Assert.Single(Assert.Single(saved.Query.Filters).AnyOf);
    }

    private static DateTimeOffset Instant(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
